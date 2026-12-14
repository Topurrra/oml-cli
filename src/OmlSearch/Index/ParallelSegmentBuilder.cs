using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Index;

/// <summary>
/// Deterministic, parallel multi-core builder producing compressed OML2 binary segment files.
/// Sequential and parallel execution produce byte-for-byte identical output.
/// </summary>
public static partial class ParallelSegmentBuilder
{
    private const int MaxStoredPositionsPerDocTerm = 64;

    private readonly record struct ShardPosting(
        int DocId,
        int TfTitle,
        int TfKeys,
        int TfBody,
        int ShardIdx,
        int PosStart,
        int PosCount);

    /// <summary>
    /// The doc/frequency part of a full bitpacked block (after its count byte): widths of the delta, title, keys and
    /// body groups, then the four groups (<see cref="BitPack"/>). Deltas are doc - previous doc - 1, as in the varint
    /// blocks.
    /// </summary>
    private static void WritePackedBlock(ArrayBufferWriter<byte> w, List<ShardPosting> ordered, int startIdx)
    {
        Span<uint> deltas = stackalloc uint[BitPack.Count];
        Span<uint> tfT = stackalloc uint[BitPack.Count];
        Span<uint> tfK = stackalloc uint[BitPack.Count];
        Span<uint> tfB = stackalloc uint[BitPack.Count];
        var prev = -1;
        for (var j = 0; j < BitPack.Count; j++)
        {
            var p = ordered[startIdx + j];
            deltas[j] = (uint)(p.DocId - prev - 1);
            prev = p.DocId;
            tfT[j] = (uint)p.TfTitle;
            tfK[j] = (uint)p.TfKeys;
            tfB[j] = (uint)p.TfBody;
        }

        var bd = BitPack.BitsNeeded(deltas);
        var bt = BitPack.BitsNeeded(tfT);
        var bk = BitPack.BitsNeeded(tfK);
        var bb = BitPack.BitsNeeded(tfB);
        var total = 4 + BitPack.PackedBytes(bd) + BitPack.PackedBytes(bt) + BitPack.PackedBytes(bk)
            + BitPack.PackedBytes(bb);
        var span = w.GetSpan(total);
        span[0] = (byte)bd;
        span[1] = (byte)bt;
        span[2] = (byte)bk;
        span[3] = (byte)bb;
        var at = 4;
        BitPack.Pack(deltas, bd, span[at..]);
        at += BitPack.PackedBytes(bd);
        BitPack.Pack(tfT, bt, span[at..]);
        at += BitPack.PackedBytes(bt);
        BitPack.Pack(tfK, bk, span[at..]);
        at += BitPack.PackedBytes(bk);
        BitPack.Pack(tfB, bb, span[at..]);
        w.Advance(total);
    }

    /// <summary>
    /// Tests and benchmarks: log2 of the postings per v6 position table entry (0 = one entry per posting). Readers take
    /// the value from each table, so any value written stays readable.
    /// </summary>
    internal static int PositionTableShift = SegmentHeader.DefaultPositionTableShift;

    /// <summary>
    /// The v6 position table of a block (<see cref="SegmentHeader.FlagPositionTable"/>): the width byte, the shift byte
    /// <c>s</c>, then for every group of <c>2^s</c> postings the end offset of the group's last posting's positions in
    /// that many bits, packed LSB first one after another, padded to whole bytes. <paramref name="ends"/> holds the end
    /// offset of every posting.
    /// </summary>
    internal static void WritePositionTable(IBufferWriter<byte> w, ReadOnlySpan<uint> ends, int shift)
    {
        var bits = ends.Length == 0 ? 0 : 32 - System.Numerics.BitOperations.LeadingZeroCount(ends[^1]);
        var entries = (ends.Length + (1 << shift) - 1) >> shift;
        var bytes = (int)(((long)entries * bits + 7) / 8);
        var span = w.GetSpan(2 + bytes);
        span[0] = (byte)bits;
        span[1] = (byte)shift;
        var table = span.Slice(2, bytes);
        table.Clear();
        long bit = 0;
        for (var j = 0; j < entries; j++)
        {
            var v = ends[Math.Min((j + 1) << shift, ends.Length) - 1];
            for (var k = 0; k < bits; k++, bit++)
            {
                if (((v >> k) & 1) != 0)
                {
                    table[(int)(bit >> 3)] |= (byte)(1 << (int)(bit & 7));
                }
            }
        }

        w.Advance(2 + bytes);
    }

    private sealed class TermPostingBuilder
    {
        // Most terms occur in one or two documents of a shard: start small (capacity 16 cost ~165 MB on SciFact).
        public readonly List<ShardPosting> Postings = new(2);
    }

    private sealed class ShardResult
    {
        public required int ShardIdx;
        public required int StartDoc;
        public required int Count;
        public required byte[][] Blobs;
        public required int[] LenTitle;
        public required int[] LenKeys;
        public required int[] LenBody;
        public required Dictionary<string, TermPostingBuilder> Terms;
        public required Dictionary<string, (string Term, int Count)> Vocab;
        public required Dictionary<string, List<int>> Exact;
        public required List<int> PositionPool;
    }

    public static void BuildToFile(
        IReadOnlyList<SearchDocument> docs,
        string path,
        SearchOptions? options = null,
        string? signatureKey = null,
        int? maxDegreeOfParallelism = null) =>
        BuildToFileLimited(docs, path, options, signatureKey, maxDegreeOfParallelism, long.MaxValue);

    /// <summary>
    /// <see cref="BuildToFile"/> that refuses, before writing anything, a segment whose file would be larger than
    /// <paramref name="maxBytes"/> (a file over 2 GB cannot be opened as one span): throws
    /// <see cref="SegmentTooLargeException"/>.
    /// </summary>
    public static void BuildToFileLimited(
        IReadOnlyList<SearchDocument> docs,
        string path,
        SearchOptions? options,
        string? signatureKey,
        int? maxDegreeOfParallelism,
        long maxBytes)
    {
        ArgumentNullException.ThrowIfNull(path);
        var parts = BuildParts(docs, options, signatureKey, maxDegreeOfParallelism, SegmentHeader.MaxReadableVersion);
        if (parts.TotalBytes > maxBytes)
        {
            throw new SegmentTooLargeException(parts.TotalBytes);
        }

        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                WriteParts(parts, fs);
            }

            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                BestEffortFile.Delete(temp);
            }
        }
    }

    /// <summary>A built segment would be larger than the file size the caller allows.</summary>
    public sealed class SegmentTooLargeException(long totalBytes)
        : Exception($"Segment file would be {totalBytes} bytes")
    {
        public long TotalBytes { get; } = totalBytes;
    }

    public static byte[] BuildBytes(
        IReadOnlyList<SearchDocument> docs,
        SearchOptions? options = null,
        string? signatureKey = null,
        int? maxDegreeOfParallelism = null) =>
        BuildBytes(docs, options, signatureKey, maxDegreeOfParallelism, SegmentHeader.MaxReadableVersion);

    /// <summary>
    /// Internal: <paramref name="formatVersion"/> is the highest version to write (compatibility tests):
    /// 2 writes the legacy SymSpell layout, 3 and 4 exactly those versions, 5 v5 when
    /// <see cref="SearchOptions.BitpackPostings"/> is on and v4 when it is off, 6 (the public default) also v6 when
    /// <see cref="SearchOptions.PositionTable"/> is on.
    /// </summary>
    internal static byte[] BuildBytes(
        IReadOnlyList<SearchDocument> docs,
        SearchOptions? options,
        string? signatureKey,
        int? maxDegreeOfParallelism,
        int formatVersion) =>
        AssembleBytes(BuildParts(docs, options, signatureKey, maxDegreeOfParallelism, formatVersion));

}
