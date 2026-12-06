using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;

namespace OmlSearch.Index;

/// <summary>
/// Deterministic, parallel multi-core builder producing compressed OML2 binary segment files.
/// Sequential and parallel execution produce byte-for-byte identical output.
/// </summary>
public static class ParallelSegmentBuilder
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
    /// body groups, then the four groups (<see cref="BitPack"/>). Deltas are doc - previous doc - 1, as in the varint blocks.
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
        var total = 4 + BitPack.PackedBytes(bd) + BitPack.PackedBytes(bt) + BitPack.PackedBytes(bk) + BitPack.PackedBytes(bb);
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
    /// <paramref name="maxBytes"/> (a file over 2 GB cannot be opened as one span): throws <see cref="SegmentTooLargeException"/>.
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
        var parts = BuildParts(docs, options, signatureKey, maxDegreeOfParallelism, SegmentHeader.PositionTableVersion);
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
                try { File.Delete(temp); } catch { /* ignore */ }
            }
        }
    }

    /// <summary>A built segment would be larger than the file size the caller allows.</summary>
    public sealed class SegmentTooLargeException(long totalBytes) : Exception($"Segment file would be {totalBytes} bytes")
    {
        public long TotalBytes { get; } = totalBytes;
    }

    public static byte[] BuildBytes(
        IReadOnlyList<SearchDocument> docs,
        SearchOptions? options = null,
        string? signatureKey = null,
        int? maxDegreeOfParallelism = null) =>
        BuildBytes(docs, options, signatureKey, maxDegreeOfParallelism, SegmentHeader.PositionTableVersion);

    /// <summary>
    /// Internal: <paramref name="formatVersion"/> is the highest version to write (compatibility tests): 2 writes the legacy
    /// SymSpell layout, 3 and 4 exactly those versions, 5 v5 when <see cref="SearchOptions.BitpackPostings"/> is on and v4
    /// when it is off, 6 (the public default) also v6 when <see cref="SearchOptions.PositionTable"/> is on.
    /// </summary>
    internal static byte[] BuildBytes(
        IReadOnlyList<SearchDocument> docs,
        SearchOptions? options,
        string? signatureKey,
        int? maxDegreeOfParallelism,
        int formatVersion) =>
        AssembleBytes(BuildParts(docs, options, signatureKey, maxDegreeOfParallelism, formatVersion));

    private static SegmentParts BuildParts(
        IReadOnlyList<SearchDocument> docs,
        SearchOptions? options,
        string? signatureKey,
        int? maxDegreeOfParallelism,
        int formatVersion)
    {
        ArgumentNullException.ThrowIfNull(docs);
        options ??= new SearchOptions();

        var effectiveDocs = ExpandDocs(docs, options);
        var docCount = effectiveDocs.Count;

        // v2/v3 segments never carried script handling, so keep them exactly as they were.
        var mode = formatVersion >= 4 ? options.Analyzer : AnalyzerMode.None;
        var hasMetadata = formatVersion >= 4 && effectiveDocs.Any(static d => d.Metadata.Count > 0);
        var hasLex = formatVersion >= 4 && effectiveDocs.Any(static d => d.LexicalKeys.Length > 0);
        var compressBody = formatVersion >= 4 && options.CompressStoredText;
        var dop = maxDegreeOfParallelism is { } m && m > 0
            ? m
            : Math.Min(Environment.ProcessorCount, Math.Max(1, docCount / 256));

        if (docCount == 0 || dop == 1)
        {
            dop = 1;
        }

        var shardCount = docCount == 0 ? 1 : Math.Min(dop, docCount);
        var shards = new ShardResult[shardCount];
        var chunkSize = docCount == 0 ? 0 : (docCount + shardCount - 1) / shardCount;

        if (shardCount == 1)
        {
            shards[0] = BuildShard(0, effectiveDocs, 0, docCount, options, mode, hasMetadata, hasLex, compressBody);
        }
        else
        {
            Parallel.For(0, shardCount, s =>
            {
                var start = s * chunkSize;
                var count = Math.Min(chunkSize, docCount - start);
                shards[s] = count > 0
                    ? BuildShard(s, effectiveDocs, start, count, options, mode, hasMetadata, hasLex, compressBody)
                    : EmptyShard(s, start);
            });
        }

        // Compute exact global field averages
        double totalTitle = 0, totalKeys = 0, totalBody = 0;
        for (var s = 0; s < shardCount; s++)
        {
            var sh = shards[s];
            for (var i = 0; i < sh.Count; i++)
            {
                totalTitle += sh.LenTitle[i];
                totalKeys += sh.LenKeys[i];
                totalBody += sh.LenBody[i];
            }
        }

        var avgTitle = docCount == 0 ? 1.0 : Math.Max(1.0, totalTitle / docCount);
        var avgKeys = docCount == 0 ? 1.0 : Math.Max(1.0, totalKeys / docCount);
        var avgBody = docCount == 0 ? 1.0 : Math.Max(1.0, totalBody / docCount);

        // Merge terms deterministically (sorted Ordinal) as zero-copy shard slice lists
        var mergedTerms = new Dictionary<string, List<List<ShardPosting>>>(StringComparer.Ordinal);
        var mergedVocab = new Dictionary<string, (string Term, int Count)>(StringComparer.Ordinal);
        var mergedExact = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        for (var s = 0; s < shardCount; s++)
        {
            var sh = shards[s];
            foreach (var (term, builder) in sh.Terms)
            {
                if (!mergedTerms.TryGetValue(term, out var list))
                {
                    mergedTerms[term] = list = new List<List<ShardPosting>>(shardCount);
                }

                list.Add(builder.Postings);
            }

            foreach (var (raw, info) in sh.Vocab)
            {
                if (mergedVocab.TryGetValue(raw, out var prev))
                {
                    mergedVocab[raw] = (prev.Term, prev.Count + info.Count);
                }
                else
                {
                    mergedVocab[raw] = info;
                }
            }

            foreach (var (exactKey, docIds) in sh.Exact)
            {
                if (!mergedExact.TryGetValue(exactKey, out var list))
                {
                    mergedExact[exactKey] = list = new List<int>(docIds.Count);
                }

                list.AddRange(docIds);
            }
        }

        var sortedTerms = mergedTerms.Keys.Order(StringComparer.Ordinal).ToArray();
        var termToId = new Dictionary<string, int>(sortedTerms.Length, StringComparer.Ordinal);
        for (var i = 0; i < sortedTerms.Length; i++) termToId[sortedTerms[i]] = i;

        var sortedVocab = mergedVocab.Keys.Order(StringComparer.Ordinal).ToArray();
        var sortedExact = mergedExact.Keys.Order(StringComparer.Ordinal).ToArray();

        // Gather DocMeta + DocBlob
        var docMeta = new byte[docCount * 24];
        using var docBlobStream = new MemoryStream(Math.Max(256, docCount * 128));
        for (var s = 0; s < shardCount; s++)
        {
            var sh = shards[s];
            for (var i = 0; i < sh.Count; i++)
            {
                var d = sh.StartDoc + i;
                var metaOff = d * 24;
                var blob = sh.Blobs[i];
                var blobOff = docBlobStream.Position;
                docBlobStream.Write(blob);

                BinaryPrimitives.WriteInt64LittleEndian(docMeta.AsSpan(metaOff), blobOff);
                BinaryPrimitives.WriteInt32LittleEndian(docMeta.AsSpan(metaOff + 8), blob.Length);
                BinaryPrimitives.WriteInt32LittleEndian(docMeta.AsSpan(metaOff + 12), sh.LenTitle[i]);
                BinaryPrimitives.WriteInt32LittleEndian(docMeta.AsSpan(metaOff + 16), sh.LenKeys[i]);
                BinaryPrimitives.WriteInt32LittleEndian(docMeta.AsSpan(metaOff + 20), sh.LenBody[i]);
            }
        }

        // Flatten lengths by DocId for quick BlockMax calculation
        var allLenT = new int[docCount];
        var allLenK = new int[docCount];
        var allLenB = new int[docCount];
        for (var s = 0; s < shardCount; s++)
        {
            var sh = shards[s];
            if (sh.Count == 0) continue;
            Array.Copy(sh.LenTitle, 0, allLenT, sh.StartDoc, sh.Count);
            Array.Copy(sh.LenKeys, 0, allLenK, sh.StartDoc, sh.Count);
            Array.Copy(sh.LenBody, 0, allLenB, sh.StartDoc, sh.Count);
        }

        // Encode TermDict + parallel TermMeta/BlockIndex/Postings per term
        var termDictIndex = new byte[sortedTerms.Length * 8];
        using var termDictBytes = new MemoryStream(sortedTerms.Length * 12);
        var termMeta = new byte[sortedTerms.Length * 24];

        var wT = options.TitleWeight;
        var wK = options.KeysWeight;
        var wB = options.BodyWeight;
        var k1 = options.K1;
        var bT = options.TitleB;
        var bK = options.KeysB;
        var bB = options.BodyB;

        Span<byte> scratch8 = stackalloc byte[8];
        for (var tid = 0; tid < sortedTerms.Length; tid++)
        {
            var termUtf8 = Encoding.UTF8.GetBytes(sortedTerms[tid]);
            var uOff = (int)termDictBytes.Position;
            termDictBytes.Write(termUtf8);

            BinaryPrimitives.WriteInt32LittleEndian(scratch8, uOff);
            BinaryPrimitives.WriteInt32LittleEndian(scratch8[4..], termUtf8.Length);
            scratch8.CopyTo(termDictIndex.AsSpan(tid * 8));
        }

        var encodedTerms = new (int Df, float TermMax, int BlockCount, byte[] BlockIdxBytes, byte[] PostingsBytes)[sortedTerms.Length];
        var bitpack = formatVersion >= SegmentHeader.BitpackVersion && options.BitpackPostings;
        var posTable = formatVersion >= SegmentHeader.PositionTableVersion && options.PositionTable;

        void EncodeSingleTerm(int tid)
        {
            var slices = mergedTerms[sortedTerms[tid]];
            var df = 0;
            for (var si = 0; si < slices.Count; si++) df += slices[si].Count;

            var flat = df <= 128 ? null : new List<ShardPosting>(df);
            List<ShardPosting> ordered;
            if (slices.Count == 1)
            {
                ordered = slices[0];
            }
            else
            {
                flat ??= new List<ShardPosting>(df);
                for (var si = 0; si < slices.Count; si++) flat.AddRange(slices[si]);
                ordered = flat;
            }

            var idf = Math.Log(1.0 + (docCount - df + 0.5) / (df + 0.5));
            var blockCount = (df + SegmentHeader.BlockSize - 1) / SegmentHeader.BlockSize;
            var blockIdxBuf = new byte[blockCount * 16];
            var pWriter = new ArrayBufferWriter<byte>(Math.Max(64, df * 6));
            float termMaxScore = 0;
            ArrayBufferWriter<byte>? posScratch = null;
            var posEnds = posTable && df >= SegmentHeader.PositionTableMinDocs ? new uint[SegmentHeader.BlockSize] : [];

            for (var bi = 0; bi < blockCount; bi++)
            {
                var startIdx = bi * SegmentHeader.BlockSize;
                var cnt = Math.Min(SegmentHeader.BlockSize, df - startIdx);
                var relBlockOff = pWriter.WrittenCount;

                pWriter.GetSpan(1)[0] = (byte)cnt;
                pWriter.Advance(1);

                var prevDocId = -1;
                double blockMaxDouble = 0;
                var packBlock = bitpack && cnt == SegmentHeader.BlockSize;
                if (packBlock)
                {
                    WritePackedBlock(pWriter, ordered, startIdx);
                }

                for (var j = 0; j < cnt; j++)
                {
                    var p = ordered[startIdx + j];
                    if (!packBlock)
                    {
                        var delta = p.DocId - prevDocId - 1;
                        prevDocId = p.DocId;
                        Varint.WriteUInt32(pWriter, (uint)delta);

                        if (p.TfTitle < 4 && p.TfKeys < 4 && p.TfBody < 15)
                        {
                            pWriter.GetSpan(1)[0] = (byte)((p.TfTitle << 6) | (p.TfKeys << 4) | p.TfBody);
                            pWriter.Advance(1);
                        }
                        else
                        {
                            pWriter.GetSpan(1)[0] = 0xFF;
                            pWriter.Advance(1);
                            Varint.WriteUInt32(pWriter, (uint)p.TfTitle);
                            Varint.WriteUInt32(pWriter, (uint)p.TfKeys);
                            Varint.WriteUInt32(pWriter, (uint)p.TfBody);
                        }
                    }

                    double x = 0;
                    if (p.TfTitle > 0) x += wT * p.TfTitle / (1.0 - bT + bT * allLenT[p.DocId] / avgTitle);
                    if (p.TfKeys > 0) x += wK * p.TfKeys / (1.0 - bK + bK * allLenK[p.DocId] / avgKeys);
                    if (p.TfBody > 0) x += wB * p.TfBody / (1.0 - bB + bB * allLenB[p.DocId] / avgBody);
                    var docScore = idf * x / (k1 + x);
                    if (docScore > blockMaxDouble) blockMaxDouble = docScore;
                }

                var tableBlock = posTable && cnt >= SegmentHeader.PositionTableMinDocs;
                var posWriter = pWriter;
                if (tableBlock)
                {
                    posScratch ??= new ArrayBufferWriter<byte>(1024);
                    posScratch.ResetWrittenCount();
                    posWriter = posScratch;
                }

                for (var j = 0; j < cnt; j++)
                {
                    var p = ordered[startIdx + j];
                    Varint.WriteUInt32(posWriter, (uint)p.PosCount);
                    if (p.PosCount > 0)
                    {
                        var pool = shards[p.ShardIdx].PositionPool;
                        var prevPos = 0;
                        var endPos = p.PosStart + p.PosCount;
                        for (var pi = p.PosStart; pi < endPos; pi++)
                        {
                            var cur = pool[pi];
                            Varint.WriteUInt32(posWriter, (uint)(cur - prevPos));
                            prevPos = cur;
                        }
                    }

                    if (tableBlock)
                    {
                        posEnds[j] = (uint)posScratch!.WrittenCount;
                    }
                }

                if (tableBlock)
                {
                    WritePositionTable(pWriter, posEnds.AsSpan(0, cnt), PositionTableShift);
                    posScratch!.WrittenSpan.CopyTo(pWriter.GetSpan(posScratch.WrittenCount));
                    pWriter.Advance(posScratch.WrittenCount);
                }

                var blockLen = pWriter.WrittenCount - relBlockOff;
                var blockMaxFloat = (float)(blockMaxDouble + 1e-6);
                if (blockMaxFloat > termMaxScore) termMaxScore = blockMaxFloat;

                var lastDocId = ordered[startIdx + cnt - 1].DocId;
                var biSpan = blockIdxBuf.AsSpan(bi * 16);
                BinaryPrimitives.WriteInt32LittleEndian(biSpan, lastDocId);
                BinaryPrimitives.WriteSingleLittleEndian(biSpan[4..], blockMaxFloat);
                BinaryPrimitives.WriteInt32LittleEndian(biSpan[8..], relBlockOff);
                BinaryPrimitives.WriteInt32LittleEndian(biSpan[12..], blockLen);
            }

            encodedTerms[tid] = (df, termMaxScore, blockCount, blockIdxBuf, pWriter.WrittenSpan.ToArray());
        }

        if (dop == 1 || sortedTerms.Length <= 16)
        {
            for (var tid = 0; tid < sortedTerms.Length; tid++) EncodeSingleTerm(tid);
        }
        else
        {
            Parallel.For(0, sortedTerms.Length, new ParallelOptions { MaxDegreeOfParallelism = dop }, EncodeSingleTerm);
        }

        var totalBlocksSize = 0;
        var totalPostingsSize = 0;
        for (var tid = 0; tid < sortedTerms.Length; tid++)
        {
            totalBlocksSize += encodedTerms[tid].BlockIdxBytes.Length;
            totalPostingsSize += encodedTerms[tid].PostingsBytes.Length;
        }

        var blockIndexWriter = new ArrayBufferWriter<byte>(Math.Max(1024, totalBlocksSize));
        var postingsWriter = new ArrayBufferWriter<byte>(Math.Max(4096, totalPostingsSize));
        var totalBlocksWritten = 0;
        Span<byte> scratch24 = stackalloc byte[24];

        for (var tid = 0; tid < sortedTerms.Length; tid++)
        {
            var et = encodedTerms[tid];
            var termStartBlock = totalBlocksWritten;
            long termPostingsBaseOffset = postingsWriter.WrittenCount;

            blockIndexWriter.Write(et.BlockIdxBytes);
            postingsWriter.Write(et.PostingsBytes);
            totalBlocksWritten += et.BlockCount;

            BinaryPrimitives.WriteInt32LittleEndian(scratch24, et.Df);
            BinaryPrimitives.WriteSingleLittleEndian(scratch24[4..], et.TermMax);
            BinaryPrimitives.WriteInt32LittleEndian(scratch24[8..], termStartBlock);
            BinaryPrimitives.WriteInt32LittleEndian(scratch24[12..], et.BlockCount);
            BinaryPrimitives.WriteInt64LittleEndian(scratch24[16..], termPostingsBaseOffset);
            scratch24.CopyTo(termMeta.AsSpan(tid * 24));
        }

        // Encode ExactDict + ExactPostings
        var exactIndex = new byte[sortedExact.Length * 16];
        using var exactBytes = new MemoryStream(sortedExact.Length * 16);
        var exactPostingsWriter = new ArrayBufferWriter<byte>(Math.Max(256, sortedExact.Length * 8));
        var exactPostingIntCount = 0;

        for (var i = 0; i < sortedExact.Length; i++)
        {
            var key = sortedExact[i];
            var utf8 = Encoding.UTF8.GetBytes(key);
            var uOff = (int)exactBytes.Position;
            exactBytes.Write(utf8);

            var docIds = mergedExact[key];
            var pOff = exactPostingIntCount;
            var span = exactPostingsWriter.GetSpan(docIds.Count * 4);
            for (var j = 0; j < docIds.Count; j++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(span[(j * 4)..], docIds[j]);
            }
            exactPostingsWriter.Advance(docIds.Count * 4);
            exactPostingIntCount += docIds.Count;

            var entry = exactIndex.AsSpan(i * 16);
            BinaryPrimitives.WriteInt32LittleEndian(entry, uOff);
            BinaryPrimitives.WriteInt32LittleEndian(entry[4..], utf8.Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], pOff);
            BinaryPrimitives.WriteInt32LittleEndian(entry[12..], docIds.Count);
        }

        // Encode Vocab + build SymSpell delete index deterministically
        var vocabIndex = new byte[sortedVocab.Length * 16];
        using var vocabBytes = new MemoryStream(sortedVocab.Length * 12);
        var vocabCounts = new int[sortedVocab.Length];
        var symEligible = new List<int>(sortedVocab.Length);

        for (var vid = 0; vid < sortedVocab.Length; vid++)
        {
            var raw = sortedVocab[vid];
            var utf8 = Encoding.UTF8.GetBytes(raw);
            var uOff = (int)vocabBytes.Position;
            vocabBytes.Write(utf8);

            var (term, count) = mergedVocab[raw];
            vocabCounts[vid] = count;
            var termId = termToId.GetValueOrDefault(term, -1);

            var entry = vocabIndex.AsSpan(vid * 16);
            BinaryPrimitives.WriteInt32LittleEndian(entry, uOff);
            BinaryPrimitives.WriteInt32LittleEndian(entry[4..], utf8.Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], termId);
            BinaryPrimitives.WriteInt32LittleEndian(entry[12..], count);

            if (SymTableBuilder.IsEligible(termId, raw))
            {
                symEligible.Add(vid);
            }
        }

        // The SymSpell delete table is the biggest part of the index; a host that does not want it stored (or wants
        // typo tolerance off) skips it, and a reader can build the identical table on first use (SymTableBuilder).
        var legacy = formatVersion == 2;
        var storeSym = formatVersion < 4 || options.BuildSymSpellTable;
        // Without a table the section holds an empty one (zero buckets, an 8-byte directory), a valid table that older
        // readers open and find no typo candidates in.
        var symTable = SymTableBuilder.Build(sortedVocab, vocabCounts, storeSym ? symEligible : [], maxDegreeOfParallelism, legacy);
        var symBucketCount = symTable.BucketCount;
        var symDirBits = symTable.DirBits;
        var symBucketsBytes = symTable.Buckets;

        var sigBytes = string.IsNullOrEmpty(signatureKey) ? [] : Encoding.UTF8.GetBytes(signatureKey);

        // Optional Phase 2 quantized Int8 document embeddings (parallelized across CPU cores)
        byte[] vectorDataBytes = [];
        byte[] vectorModelBytes = [];
        var vectorDim = 0;
        var vectorQuantType = 0;
        if (options.Embedder is { } embedder)
        {
            vectorDim = embedder.Dimensions;
            vectorQuantType = 1;
            vectorModelBytes = string.IsNullOrEmpty(embedder.ModelId) ? [] : Encoding.UTF8.GetBytes(embedder.ModelId);
            if (docCount > 0 && vectorDim > 0)
            {
                var rowStride = 4 + vectorDim;
                vectorDataBytes = new byte[docCount * rowStride];
                var embedDop = maxDegreeOfParallelism is { } m2 && m2 > 0 ? m2 : Environment.ProcessorCount;

                if (embedDop == 1 || docCount < 32)
                {
                    var floatBuf = new float[vectorDim];
                    var sbyteBuf = new sbyte[vectorDim];
                    for (var d = 0; d < docCount; d++)
                    {
                        EmbedSingleDoc(effectiveDocs[d], embedder, floatBuf, sbyteBuf, vectorDataBytes.AsSpan(d * rowStride, rowStride));
                    }
                }
                else
                {
                    Parallel.For(
                        0,
                        docCount,
                        new ParallelOptions { MaxDegreeOfParallelism = embedDop },
                        () => (FloatBuf: new float[vectorDim], SByteBuf: new sbyte[vectorDim]),
                        (d, _, local) =>
                        {
                            EmbedSingleDoc(effectiveDocs[d], embedder, local.FloatBuf, local.SByteBuf, vectorDataBytes.AsSpan(d * rowStride, rowStride));
                            return local;
                        },
                        static _ => { });
                }
            }
        }

        // Assemble final contiguous segment bytes
        ReadOnlyMemory<byte>[] payloads =
        [
            docMeta,
            docBlobStream.GetBuffer().AsMemory(0, (int)docBlobStream.Length),
            termDictIndex,
            termDictBytes.GetBuffer().AsMemory(0, (int)termDictBytes.Length),
            termMeta,
            blockIndexWriter.WrittenMemory,
            postingsWriter.WrittenMemory,
            exactIndex,
            exactBytes.GetBuffer().AsMemory(0, (int)exactBytes.Length),
            exactPostingsWriter.WrittenMemory,
            vocabIndex,
            vocabBytes.GetBuffer().AsMemory(0, (int)vocabBytes.Length),
            symBucketsBytes,
            symTable.Pool,
            sigBytes,
        ];

        var sections = new SectionSlice[SegmentHeader.SectionCount];
        long cursor = SegmentHeader.HeaderBytes;
        for (var i = 0; i < SegmentHeader.SectionCount; i++)
        {
            var len = payloads[i].Length;
            sections[i] = new SectionSlice(cursor, len);
            cursor += len;
        }

        var vectorDataSlice = new SectionSlice(cursor, vectorDataBytes.Length);
        cursor += vectorDataBytes.Length;
        var vectorModelSlice = new SectionSlice(cursor, vectorModelBytes.Length);
        cursor += vectorModelBytes.Length;

        var flags = SegmentHeader.FlagHasPositions
                    | (options.Normalize ? SegmentHeader.FlagNormalize : 0)
                    | (options.Fields ? SegmentHeader.FlagFields : 0)
                    | (options.GlossaryDocs ? SegmentHeader.FlagGlossaryExpanded : 0)
                    | (vectorDim > 0 ? SegmentHeader.FlagHasVectors : 0)
                    | ((mode & AnalyzerMode.Scripts) != 0 ? SegmentHeader.FlagScripts : 0)
                    | ((mode & AnalyzerMode.FoldDiacritics) != 0 ? SegmentHeader.FlagFoldDiacritics : 0)
                    | (hasMetadata ? SegmentHeader.FlagHasMetadata : 0)
                    | (hasLex ? SegmentHeader.FlagHasLexicalKeys : 0)
                    | (storeSym ? 0 : SegmentHeader.FlagNoSymTable)
                    | (compressBody ? SegmentHeader.FlagCompressedBody : 0)
                    | (bitpack ? SegmentHeader.FlagBitpackedPostings : 0)
                    | (posTable ? SegmentHeader.FlagPositionTable : 0);

        var header = new SegmentHeader
        {
            MagicValue = SegmentHeader.Magic,
            Version = legacy ? 2 : posTable ? SegmentHeader.PositionTableVersion : bitpack ? SegmentHeader.BitpackVersion : Math.Min(formatVersion, SegmentHeader.FormatVersion),
            Flags = flags,
            DocCount = docCount,
            TermCount = sortedTerms.Length,
            VocabCount = sortedVocab.Length,
            ExactKeyCount = sortedExact.Length,
            SymBucketCount = symBucketCount,
            SymDirBits = symDirBits,
            AvgLenTitle = avgTitle,
            AvgLenKeys = avgKeys,
            AvgLenBody = avgBody,
            BuildTitleWeight = wT,
            BuildKeysWeight = wK,
            BuildBodyWeight = wB,
            BuildK1 = k1,
            BuildTitleB = bT,
            BuildKeysB = bK,
            BuildBodyB = bB,
            Sections = sections,
            VectorDim = vectorDim,
            VectorQuantType = vectorQuantType,
            VectorData = vectorDataSlice,
            VectorModelId = vectorModelSlice,
        };

        return new SegmentParts(header, payloads, vectorDataBytes, vectorModelBytes, cursor);
    }

    /// <summary>
    /// A built segment before it is laid out: the header and the section payloads in file order (sections, then vector
    /// data, then the vector model id). <see cref="BuildBytes(IReadOnlyList{SearchDocument}, SearchOptions?, string?, int?)"/>
    /// copies them into one array; <see cref="BuildToFile"/> writes them one after the other, so the file is never held
    /// a second time in memory and may be larger than an array can be.
    /// </summary>
    private sealed record SegmentParts(
        SegmentHeader Header,
        ReadOnlyMemory<byte>[] Payloads,
        byte[] VectorData,
        byte[] VectorModel,
        long TotalBytes);

    private static byte[] AssembleBytes(SegmentParts p)
    {
        if (p.TotalBytes > Array.MaxLength)
        {
            throw new InvalidOperationException(
                $"The index would be {p.TotalBytes / 1048576} MB, more than one in-memory index can hold (about 2 GB). " +
                "Write it to a file with ParallelSegmentBuilder.BuildToFile, or split it: IncrementalSearchStore.AppendDocuments " +
                "(omlsearch index <folder> --out <directory>) builds several segments of bounded size.");
        }

        var output = new byte[p.TotalBytes];
        p.Header.WriteTo(output);
        for (var i = 0; i < SegmentHeader.SectionCount; i++)
        {
            if (p.Payloads[i].Length > 0)
            {
                p.Payloads[i].Span.CopyTo(output.AsSpan((int)p.Header.Sections[i].Offset));
            }
        }

        if (p.VectorData.Length > 0)
        {
            p.VectorData.AsSpan().CopyTo(output.AsSpan((int)p.Header.VectorData.Offset));
        }

        if (p.VectorModel.Length > 0)
        {
            p.VectorModel.AsSpan().CopyTo(output.AsSpan((int)p.Header.VectorModelId.Offset));
        }

        return output;
    }

    private static void WriteParts(SegmentParts p, Stream stream)
    {
        var head = new byte[SegmentHeader.HeaderBytes];
        p.Header.WriteTo(head);
        stream.Write(head);
        // Sections are laid out back to back in this order (see the cursor loop in BuildParts).
        for (var i = 0; i < SegmentHeader.SectionCount; i++)
        {
            stream.Write(p.Payloads[i].Span);
        }

        stream.Write(p.VectorData);
        stream.Write(p.VectorModel);
    }

    private static void EmbedSingleDoc(
        SearchDocument doc,
        ITextEmbedder embedder,
        float[] floatBuf,
        sbyte[] sbyteBuf,
        Span<byte> destRow)
    {
        var text = doc.Title;
        if (doc.Keys.Length > 0) text = text + " " + doc.Keys;
        if (doc.Body.Length > 0)
        {
            var bodySlice = doc.Body.Length > 1500 ? doc.Body[..1500] : doc.Body;
            text = text + " " + bodySlice;
        }

        embedder.Embed(text.AsSpan(), floatBuf);
        var scale = SimdVectorMath.QuantizeInt8(floatBuf, sbyteBuf);
        BinaryPrimitives.WriteSingleLittleEndian(destRow, scale);
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(sbyteBuf.AsSpan()).CopyTo(destRow[4..]);
    }

    private static IReadOnlyList<SearchDocument> ExpandDocs(IReadOnlyList<SearchDocument> docs, SearchOptions options)
    {
        if (!options.GlossaryDocs || options.DomainPack.Concepts.Count == 0)
        {
            return docs;
        }

        var targets = docs
            .GroupBy(static d => d.Id, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.Ordinal);
        var glossary = options.DomainPack.BuildGlossaryDocuments(targets);
        if (glossary.Count == 0)
        {
            return docs;
        }

        var combined = new List<SearchDocument>(docs.Count + glossary.Count);
        combined.AddRange(docs);
        combined.AddRange(glossary);
        return combined;
    }

    private static ShardResult EmptyShard(int shardIdx, int start) => new()
    {
        ShardIdx = shardIdx,
        StartDoc = start,
        Count = 0,
        Blobs = [],
        LenTitle = [],
        LenKeys = [],
        LenBody = [],
        Terms = new Dictionary<string, TermPostingBuilder>(StringComparer.Ordinal),
        Vocab = new Dictionary<string, (string, int)>(StringComparer.Ordinal),
        Exact = new Dictionary<string, List<int>>(StringComparer.Ordinal),
        PositionPool = [],
    };

    private static ShardResult BuildShard(
        int shardIdx,
        IReadOnlyList<SearchDocument> docs,
        int start,
        int count,
        SearchOptions options,
        AnalyzerMode mode,
        bool hasMetadata,
        bool hasLex,
        bool compressBody)
    {
        var blobs = new byte[count][];
        var lenTitle = new int[count];
        var lenKeys = new int[count];
        var lenBody = new int[count];
        var terms = new Dictionary<string, TermPostingBuilder>(StringComparer.Ordinal);
        var vocab = new Dictionary<string, (string Term, int Count)>(StringComparer.Ordinal);
        var exact = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var positionPool = new List<int>(count * 16);

        var blobWriter = new ArrayBufferWriter<byte>(512);
        var docTermData = new Dictionary<string, DocTermAccum>(64, StringComparer.Ordinal);
        var accumPool = new Stack<DocTermAccum>(64);

        for (var i = 0; i < count; i++)
        {
            var docId = start + i;
            var doc = docs[docId];

            blobWriter.Clear();
            EncodeDocBlob(blobWriter, doc, hasMetadata, hasLex, compressBody);
            blobs[i] = blobWriter.WrittenSpan.ToArray();

            string f0 = options.Fields ? doc.Title : doc.Title + "\n" + doc.IndexedKeys + "\n" + doc.Body;
            string f1 = options.Fields ? doc.IndexedKeys : "";
            string f2 = options.Fields ? doc.Body : "";

            lenTitle[i] = TokenizeField(f0, 0, 0, options.Normalize, mode, docTermData, accumPool, vocab);
            lenKeys[i] = TokenizeField(f1, 1, 1_000_000, options.Normalize, mode, docTermData, accumPool, vocab);
            lenBody[i] = TokenizeField(f2, 2, 2_000_000, options.Normalize, mode, docTermData, accumPool, vocab);

            foreach (var (term, acc) in docTermData)
            {
                if (!terms.TryGetValue(term, out var builder))
                {
                    terms[term] = builder = new TermPostingBuilder();
                }

                var posStart = positionPool.Count;
                var posCount = acc.Positions.Count;
                if (posCount > 0)
                {
                    positionPool.AddRange(acc.Positions);
                }

                builder.Postings.Add(new ShardPosting(docId, acc.TfT, acc.TfK, acc.TfB, shardIdx, posStart, posCount));
                acc.Reset();
                accumPool.Push(acc);
            }

            docTermData.Clear();

            var exactCandidates = (doc.TitleIsName ? doc.Names.Append(doc.Title) : doc.Names)
                .Select(n => TextAnalyzer.Norm(n, mode))
                .Where(static n => n.Length > 0)
                .SelectMany(n => new[] { n, TextAnalyzer.Stem(n, mode) })
                .Distinct(StringComparer.Ordinal);

            foreach (var key in exactCandidates)
            {
                if (!exact.TryGetValue(key, out var list))
                {
                    exact[key] = list = [];
                }

                list.Add(docId);
            }
        }

        return new ShardResult
        {
            ShardIdx = shardIdx,
            StartDoc = start,
            Count = count,
            Blobs = blobs,
            LenTitle = lenTitle,
            LenKeys = lenKeys,
            LenBody = lenBody,
            Terms = terms,
            Vocab = vocab,
            Exact = exact,
            PositionPool = positionPool,
        };
    }

    private sealed class DocTermAccum
    {
        public int TfT;
        public int TfK;
        public int TfB;
        public readonly List<int> Positions = new(4);

        public void Reset()
        {
            TfT = 0;
            TfK = 0;
            TfB = 0;
            Positions.Clear();
        }
    }

    private static int TokenizeField(
        string text,
        int fieldIndex,
        int basePos,
        bool normalize,
        AnalyzerMode mode,
        Dictionary<string, DocTermAccum> docTermData,
        Stack<DocTermAccum> accumPool,
        Dictionary<string, (string Term, int Count)> vocab)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var tokenCount = 0;
        var pos = basePos;

        void Record(string raw, string term, int position)
        {
            tokenCount++;
            if (vocab.TryGetValue(raw, out var prev))
            {
                vocab[raw] = (prev.Term, prev.Count + 1);
            }
            else
            {
                vocab[raw] = (term, 1);
            }

            if (!docTermData.TryGetValue(term, out var acc))
            {
                acc = accumPool.Count > 0 ? accumPool.Pop() : new DocTermAccum();
                docTermData[term] = acc;
            }

            switch (fieldIndex)
            {
                case 0: acc.TfT++; break;
                case 1: acc.TfK++; break;
                default: acc.TfB++; break;
            }

            if (acc.Positions.Count < MaxStoredPositionsPerDocTerm)
            {
                if (acc.Positions.Count == 0 || position > acc.Positions[^1])
                {
                    acc.Positions.Add(position);
                }
            }
        }

        if (!normalize)
        {
            var sb = new StringBuilder();
            foreach (var c in text)
            {
                if (char.IsLetterOrDigit(c))
                {
                    sb.Append(char.ToLowerInvariant(c));
                }
                else if (sb.Length > 0)
                {
                    var s = sb.ToString();
                    Record(s, s, pos++);
                    sb.Clear();
                }
            }

            if (sb.Length > 0)
            {
                var s = sb.ToString();
                Record(s, s, pos++);
            }

            return tokenCount;
        }

        foreach (var word in TextAnalyzer.Words(text, mode))
        {
            var parts = TextAnalyzer.Parts(word);
            var firstPartPos = pos;
            var emittedParts = 0;

            foreach (var part in parts)
            {
                var lower = TextAnalyzer.Lower(part, mode);
                if (!TextAnalyzer.IsStopWord(lower))
                {
                    Record(lower, TextAnalyzer.Stem(lower, mode), pos++);
                    emittedParts++;
                }
            }

            if (parts.Count > 1)
            {
                var joined = TextAnalyzer.Norm(word, mode);
                Record(joined, TextAnalyzer.Stem(joined, mode), emittedParts > 0 ? firstPartPos : pos++);
            }
        }

        return tokenCount;
    }

    /// <summary>Stored bodies shorter than this are kept raw: a compressed frame would not pay for its tag.</summary>
    private const int MinCompressedBodyBytes = 64;

    private const byte BodyRaw = 0;
    private const byte BodyCompressedTag = 1;

    /// <summary>
    /// Compressed-body form (segment flag <see cref="SegmentHeader.FlagCompressedBody"/>): the usual length-prefixed
    /// field, whose bytes are empty for an empty body, else a tag (0 raw UTF-8, 1 Deflate), then for Deflate the raw
    /// UTF-8 length as a varint and the raw Deflate stream. A body that does not shrink is stored raw.
    /// </summary>
    private static void WriteBodyCompressed(ArrayBufferWriter<byte> w, string body)
    {
        if (string.IsNullOrEmpty(body))
        {
            Varint.WriteUInt32(w, 0);
            return;
        }

        var raw = Encoding.UTF8.GetBytes(body);
        if (raw.Length >= MinCompressedBodyBytes)
        {
            var frame = BodyCodec.Compress(raw);
            var lenPrefix = new ArrayBufferWriter<byte>(8);
            Varint.WriteUInt32(lenPrefix, (uint)raw.Length);
            var total = 1 + lenPrefix.WrittenCount + frame.Length;
            if (total < 1 + raw.Length)
            {
                Varint.WriteUInt32(w, (uint)total);
                var span = w.GetSpan(total);
                span[0] = BodyCompressedTag;
                lenPrefix.WrittenSpan.CopyTo(span[1..]);
                frame.AsSpan().CopyTo(span[(1 + lenPrefix.WrittenCount)..]);
                w.Advance(total);
                return;
            }
        }

        Varint.WriteUInt32(w, (uint)(1 + raw.Length));
        var s = w.GetSpan(1 + raw.Length);
        s[0] = BodyRaw;
        raw.CopyTo(s[1..]);
        w.Advance(1 + raw.Length);
    }

    private static string ReadBodyCompressed(ReadOnlySpan<byte> blob, ref int off)
    {
        var len = (int)Varint.ReadUInt32(blob, ref off);
        if (len == 0) return "";
        var field = blob.Slice(off, len);
        off += len;
        if (field[0] == BodyRaw) return Encoding.UTF8.GetString(field[1..]);
        var p = 1;
        var rawLen = (int)Varint.ReadUInt32(field, ref p);
        var rented = ArrayPool<byte>.Shared.Rent(rawLen);
        try
        {
            if (!BodyCodec.TryDecompress(field[p..], rented, rawLen))
            {
                throw new InvalidDataException("Corrupt compressed document body.");
            }

            return Encoding.UTF8.GetString(rented, 0, rawLen);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void EncodeDocBlob(ArrayBufferWriter<byte> w, SearchDocument doc, bool hasMetadata, bool hasLex, bool compressBody = false)
    {
        WriteStr(w, doc.Id);
        WriteStr(w, doc.Kind);
        WriteStr(w, doc.Title);
        WriteStr(w, doc.Open);
        WriteStr(w, doc.Keys);
        if (compressBody) WriteBodyCompressed(w, doc.Body);
        else WriteStr(w, doc.Body);
        WriteStr(w, doc.Shown);
        WriteStr(w, doc.Parent ?? "");
        w.GetSpan(1)[0] = doc.TitleIsName ? (byte)1 : (byte)0;
        w.Advance(1);

        Varint.WriteUInt32(w, (uint)doc.Names.Length);
        foreach (var n in doc.Names) WriteStr(w, n);

        Varint.WriteUInt32(w, (uint)doc.Tags.Length);
        foreach (var t in doc.Tags) WriteStr(w, t);

        var ticksSpan = w.GetSpan(8);
        BinaryPrimitives.WriteInt64LittleEndian(ticksSpan, doc.TimestampUtc?.UtcTicks ?? -1L);
        w.Advance(8);

        // v4 optional trailer: count, then (key, value) pairs sorted by key (deterministic). Absent when empty, so a
        // document without metadata encodes to exactly the v3 bytes.
        if (hasLex)
        {
            // With lexical keys the trailer is always present: metadata count (may be 0), pairs, then the string.
            var n = hasMetadata ? doc.Metadata.Count : 0;
            Varint.WriteUInt32(w, (uint)n);
            if (n > 0)
            {
                foreach (var kv in doc.Metadata.Select(static kv => (Key: kv.Key.ToLowerInvariant(), kv.Value)).OrderBy(static p => p.Key, StringComparer.Ordinal))
                {
                    WriteStr(w, kv.Key);
                    WriteStr(w, kv.Value ?? "");
                }
            }

            WriteStr(w, doc.LexicalKeys);
        }
        else if (hasMetadata && doc.Metadata.Count > 0)
        {
            var pairs = doc.Metadata
                .Select(static kv => (Key: kv.Key.ToLowerInvariant(), kv.Value))
                .OrderBy(static p => p.Key, StringComparer.Ordinal)
                .ToArray();
            Varint.WriteUInt32(w, (uint)pairs.Length);
            foreach (var (key, value) in pairs)
            {
                WriteStr(w, key);
                WriteStr(w, value ?? "");
            }
        }
    }

    private static int PeekLength(ReadOnlySpan<byte> blob, int off) => (int)Varint.ReadUInt32(blob, ref off);

    private static void SkipStr(ReadOnlySpan<byte> blob, ref int off)
    {
        var len = (int)Varint.ReadUInt32(blob, ref off);
        off += len;
    }

    /// <summary>Offset of the optional metadata trailer (just past the timestamp), without decoding any text.</summary>
    private static int MetadataOffset(ReadOnlySpan<byte> blob)
    {
        var off = 0;
        for (var i = 0; i < 8; i++) SkipStr(blob, ref off);
        off++; // TitleIsName
        var n = (int)Varint.ReadUInt32(blob, ref off);
        for (var i = 0; i < n; i++) SkipStr(blob, ref off);
        n = (int)Varint.ReadUInt32(blob, ref off);
        for (var i = 0; i < n; i++) SkipStr(blob, ref off);
        return off + 8;
    }

    /// <summary>Reads only the metadata of a stored document blob (no title/body strings are allocated).</summary>
    internal static IReadOnlyDictionary<string, string> DecodeMetadata(ReadOnlySpan<byte> blob)
    {
        var off = MetadataOffset(blob);
        return ReadMetadata(blob, off);
    }

    /// <summary>Reads one metadata value by (lower-case) key without materializing the others.</summary>
    internal static string? DecodeMetadataValue(ReadOnlySpan<byte> blob, ReadOnlySpan<byte> keyUtf8)
    {
        var off = MetadataOffset(blob);
        if (off >= blob.Length) return null;
        var count = (int)Varint.ReadUInt32(blob, ref off);
        for (var i = 0; i < count; i++)
        {
            var kl = (int)Varint.ReadUInt32(blob, ref off);
            var match = blob.Slice(off, kl).SequenceEqual(keyUtf8);
            off += kl;
            if (match) return ReadStr(blob, ref off);
            SkipStr(blob, ref off);
        }

        return null;
    }

    private static IReadOnlyDictionary<string, string> ReadMetadata(ReadOnlySpan<byte> blob, int off)
    {
        if (off >= blob.Length) return SearchDocument.EmptyMetadata;
        var count = (int)Varint.ReadUInt32(blob, ref off);
        var dict = new Dictionary<string, string>(count, StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var k = ReadStr(blob, ref off);
            dict[k] = ReadStr(blob, ref off);
        }

        return dict;
    }

    private static void WriteStr(ArrayBufferWriter<byte> w, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            Varint.WriteUInt32(w, 0);
            return;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        var tmp = maxBytes <= 512 ? stackalloc byte[512] : new byte[maxBytes];
        var len = Encoding.UTF8.GetBytes(value, tmp);
        Varint.WriteUInt32(w, (uint)len);
        tmp[..len].CopyTo(w.GetSpan(len));
        w.Advance(len);
    }

    /// <summary>Bodies of at least this many stored bytes are decoded on first read when the caller asks for it.</summary>
    internal const int LazyBodyMinBytes = 256;

    internal static SearchDocument DecodeDocBlob(ReadOnlySpan<byte> blob, bool hasLex = false, bool compressedBody = false, bool skipBody = false, bool lazyBody = false)
    {
        var off = 0;
        var id = ReadStr(blob, ref off);
        var kind = ReadStr(blob, ref off);
        var title = ReadStr(blob, ref off);
        var open = ReadStr(blob, ref off);
        var keys = ReadStr(blob, ref off);
        string body;
        Func<string>? pendingBody = null;
        if (skipBody)
        {
            // Metadata-only readers (kind, tag filters, facets): never inflate a body they do not read.
            SkipStr(blob, ref off);
            body = "";
        }
        else if (lazyBody && PeekLength(blob, off) >= LazyBodyMinBytes)
        {
            // Search hits: keep a copy of the stored bytes (no tie to the index) and decode them when Body is read.
            var start = off;
            SkipStr(blob, ref off);
            var stored = blob[start..off].ToArray();
            pendingBody = compressedBody
                ? () => { var o = 0; return ReadBodyCompressed(stored, ref o); }
                : () => { var o = 0; return ReadStr(stored, ref o); };
            body = "";
        }
        else
        {
            body = compressedBody ? ReadBodyCompressed(blob, ref off) : ReadStr(blob, ref off);
        }
        var shown = ReadStr(blob, ref off);
        var parent = ReadStr(blob, ref off);
        var titleIsName = blob[off++] != 0;

        var nameCount = (int)Varint.ReadUInt32(blob, ref off);
        var names = nameCount == 0 ? [] : new string[nameCount];
        for (var i = 0; i < nameCount; i++) names[i] = ReadStr(blob, ref off);

        var tagCount = (int)Varint.ReadUInt32(blob, ref off);
        var tags = tagCount == 0 ? [] : new string[tagCount];
        for (var i = 0; i < tagCount; i++) tags[i] = ReadStr(blob, ref off);

        var ticks = BinaryPrimitives.ReadInt64LittleEndian(blob[off..]);
        DateTimeOffset? ts = ticks < 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        IReadOnlyDictionary<string, string> metadata;
        var lexKeys = "";
        if (hasLex)
        {
            var moff = off + 8;
            var count = (int)Varint.ReadUInt32(blob, ref moff);
            if (count == 0)
            {
                metadata = SearchDocument.EmptyMetadata;
            }
            else
            {
                var dict = new Dictionary<string, string>(count, StringComparer.Ordinal);
                for (var i = 0; i < count; i++)
                {
                    var k = ReadStr(blob, ref moff);
                    dict[k] = ReadStr(blob, ref moff);
                }

                metadata = dict;
            }

            lexKeys = ReadStr(blob, ref moff);
        }
        else
        {
            metadata = ReadMetadata(blob, off + 8);
        }

        return new SearchDocument
        {
            Id = id,
            Kind = kind,
            Title = title,
            Open = open,
            Keys = keys,
            LexicalKeys = lexKeys,
            Body = body,
            PendingBody = pendingBody,
            Shown = shown,
            Parent = parent.Length == 0 ? null : parent,
            TitleIsName = titleIsName,
            Names = names,
            Tags = tags,
            TimestampUtc = ts,
            Metadata = metadata,
        };
    }

    private static string ReadStr(ReadOnlySpan<byte> blob, ref int off)
    {
        var len = (int)Varint.ReadUInt32(blob, ref off);
        if (len == 0) return "";
        var s = Encoding.UTF8.GetString(blob.Slice(off, len));
        off += len;
        return s;
    }
}
