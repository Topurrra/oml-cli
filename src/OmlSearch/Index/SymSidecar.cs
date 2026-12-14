using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using OmlSearch.Storage;

namespace OmlSearch.Index;

/// <summary>
/// Cache file (<c>index.oml2.sym</c>) for the SymSpell table that a reader builds on first use, so the next process
/// loads
/// it instead of building it again. It is only a cache and never trusted blindly: a missing, stale, truncated or
/// damaged
/// file is ignored and rebuilt; a read-only folder just means nothing is written; deleting it loses nothing.
/// Layout (version 2): magic, version, bucket count, dir bits, buckets length, pool length, 64-bit key, 64-bit checksum
/// of
/// buckets and pool, buckets, pool. The key (a hash of the index header, the vocabulary sections and the index length)
/// ties the file to the exact index it came from; the checksum catches a damaged body. Version 1 files are rebuilt.
/// </summary>
internal static class SymSidecar
{
    private const uint Magic = 0x4D595353; // "SSYM"
    private const int Version = 2;
    private const int HeaderBytes = 40;

    public static string PathFor(string indexPath) => indexPath + ".sym";

    /// <summary>The identity of the index the cache belongs to: its header (counts, flags, section table), vocabulary
    /// and length.</summary>
    public static ulong KeyOf(
        ReadOnlySpan<byte> indexHeader, ReadOnlySpan<byte> vocabIndex, ReadOnlySpan<byte> vocabBytes, long indexLength)
    {
        var h = Hash64(indexHeader, 0x5359_4D31UL);
        h = Hash64(vocabIndex, h);
        h = Hash64(vocabBytes, h);
        return Mix(h ^ (ulong)indexLength);
    }

    /// <summary>
    /// A fast non-cryptographic 64-bit hash (four multiply-rotate lanes over 8-byte words, then the tail), for change
    /// and
    /// damage detection only; far cheaper than the table build it saves.
    /// </summary>
    internal static ulong Hash64(ReadOnlySpan<byte> data, ulong seed)
    {
        const ulong p1 = 0x9E3779B185EBCA87UL, p2 = 0xC2B2AE3D27D4EB4FUL;
        ulong a = seed + p1, b = seed ^ p2, c = seed - p1, d = ~seed;
        var words = MemoryMarshal.Cast<byte, ulong>(data);
        var i = 0;
        for (; i + 4 <= words.Length; i += 4)
        {
            a = BitOperations.RotateLeft(a + Le(words[i]) * p2, 31) * p1;
            b = BitOperations.RotateLeft(b + Le(words[i + 1]) * p2, 31) * p1;
            c = BitOperations.RotateLeft(c + Le(words[i + 2]) * p2, 31) * p1;
            d = BitOperations.RotateLeft(d + Le(words[i + 3]) * p2, 31) * p1;
        }

        var h = BitOperations.RotateLeft(a, 1) + BitOperations.RotateLeft(b, 7) + BitOperations.RotateLeft(
            c, 12) + BitOperations.RotateLeft(d, 18);
        for (; i < words.Length; i++) h = BitOperations.RotateLeft(h ^ (Le(words[i]) * p2), 27) * p1;
        foreach (var x in data[(words.Length * 8)..]) h = BitOperations.RotateLeft(h ^ (x * p1), 11) * p2;
        return Mix(h ^ (ulong)data.Length);
    }

    private static ulong Le(ulong v) => BitConverter.IsLittleEndian ? v : BinaryPrimitives.ReverseEndianness(v);

    private static ulong Mix(ulong h)
    {
        h ^= h >> 33;
        h *= 0xFF51AFD7ED558CCDUL;
        h ^= h >> 33;
        h *= 0xC4CEB9FE1A85EC53UL;
        return h ^ (h >> 33);
    }

    private static ulong Checksum(ReadOnlySpan<byte> buckets, ReadOnlySpan<byte> pool) =>
        Hash64(pool, Hash64(buckets, 0x53_594D_43UL));

    /// <summary>
    /// Maps the cache file and checks it whole (header, key, lengths, checksum, value ranges) before using it. The
    /// table
    /// then stays in the mapped file (page cache, shared and evictable), not in the managed heap; the caller disposes
    /// <see cref="SymTable.Mapped"/> with the index. Null when the file is missing or fails any check.
    /// </summary>
    /// <param name="vocabCount">Vocabulary size of the index: every inline word id must be below it.</param>
    public static SymTable? TryLoad(string sidecarPath, ulong key, int vocabCount)
    {
        MmapBuffer? map = null;
        try
        {
            if (!File.Exists(sidecarPath)) return null;
            map = MmapBuffer.OpenFile(sidecarPath);
            if (map.Length < HeaderBytes || map.Length > int.MaxValue) return Fail(map);
            var s = map.Span;
            if (BinaryPrimitives.ReadUInt32LittleEndian(s) != Magic
                || BinaryPrimitives.ReadInt32LittleEndian(s[4..]) != Version) return Fail(map);
            var count = BinaryPrimitives.ReadInt32LittleEndian(s[8..]);
            var dirBits = BinaryPrimitives.ReadInt32LittleEndian(s[12..]);
            var bucketsLen = BinaryPrimitives.ReadInt32LittleEndian(s[16..]);
            var poolLen = BinaryPrimitives.ReadInt32LittleEndian(s[20..]);
            if (BinaryPrimitives.ReadUInt64LittleEndian(s[24..]) != key) return Fail(map);
            if (count <= 0 || dirBits < 0 || dirBits > SymLayout.MaxDirBits || bucketsLen < 0 || poolLen < 0
                || poolLen % 4 != 0) return Fail(map);
            if (bucketsLen != SymLayout.BucketsBytes(count, dirBits)
                || (long)HeaderBytes + bucketsLen + poolLen != map.Length) return Fail(map);
            var buckets = s.Slice(HeaderBytes, bucketsLen);
            var pool = s.Slice(HeaderBytes + bucketsLen, poolLen);
            if (BinaryPrimitives.ReadUInt64LittleEndian(s[32..]) != Checksum(buckets, pool)) return Fail(map);
            if (!ValuesInRange(buckets, count, dirBits, poolLen / 4, vocabCount)) return Fail(map);
            return new SymTable
            {
                Buckets = [],
                Pool = ReadOnlyMemory<byte>.Empty,
                BucketCount = count,
                DirBits = dirBits,
                Mapped = map,
                MappedBucketsOffset = HeaderBytes,
                MappedBucketsLength = bucketsLen,
                MappedPoolOffset = HeaderBytes + bucketsLen,
                MappedPoolLength = poolLen,
            };
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                or OutOfMemoryException)
        {
            map?.Dispose();
            return null;
        }
    }

    private static SymTable? Fail(MmapBuffer map)
    {
        map.Dispose();
        return null;
    }

    /// <summary>Directory entries ascending and within the buckets; inline word ids below the vocabulary size; pool
    /// references inside the pool.</summary>
    private static bool ValuesInRange(ReadOnlySpan<byte> buckets, int count, int dirBits, int poolInts, int vocabCount)
    {
        var dirLen = (1 << dirBits) + 1;
        var prev = 0;
        for (var i = 0; i < dirLen; i++)
        {
            var e = BinaryPrimitives.ReadInt32LittleEndian(buckets[(i * 4)..]);
            if (e < prev || e > count) return false;
            prev = e;
        }

        var vals = MemoryMarshal.Cast<byte, uint>(buckets.Slice(dirLen * 4, count * 4));
        var bad = 0u;
        foreach (var raw in vals)
        {
            var v = BitConverter.IsLittleEndian ? raw : BinaryPrimitives.ReverseEndianness(raw);
            // Branch-free: a pool reference must point inside the pool, an inline word id inside the vocabulary.
            var isPool = v >> 31;
            var limit = isPool != 0 ? (uint)poolInts : (uint)vocabCount;
            bad |= (v & ~SymLayout.PoolFlag) >= limit ? 1u : 0u;
        }

        return bad == 0;
    }

    /// <summary>Best effort: written to a unique temporary name and renamed, so a reader never sees half a file. False
    /// when nothing was written.</summary>
    public static bool TrySave(string sidecarPath, ulong key, SymTable table)
    {
        var tmp = sidecarPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var header = new byte[HeaderBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), Version);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), table.BucketCount);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), table.DirBits);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), table.Buckets.Length);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(20), table.Pool.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(24), key);
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(32), Checksum(table.Buckets, table.Pool.Span));
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(header);
                fs.Write(table.Buckets);
                fs.Write(table.Pool.Span);
            }

            // No flush to disk: a file cut short by a crash fails the length or checksum check and is rebuilt.

            File.Move(tmp, sidecarPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or System.Security.SecurityException)
        {
            // Read-only folder, another process holding the file (mapped), a full disk: the cache is optional.
            try { File.Delete(tmp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return false;
        }
    }
}
