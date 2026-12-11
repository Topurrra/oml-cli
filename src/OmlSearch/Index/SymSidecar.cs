using System.Buffers.Binary;
using OmlSearch.Storage;

namespace OmlSearch.Index;

/// <summary>
/// Optional cache file (<c>index.oml2.sym</c>) for the SymSpell table that a reader builds on first use, so the next
/// process loads it instead of building it again. It is only a cache: a missing, stale, truncated or unreadable file
/// is ignored and rebuilt; a read-only folder just means nothing is written; deleting it loses nothing.
/// Layout: magic, version, bucket count, dir bits, buckets length, pool length, 64-bit key, buckets, pool.
/// The key (FNV-1a over the vocabulary sections plus the index length) ties the file to the exact index it came from.
/// </summary>
internal static class SymSidecar
{
    private const uint Magic = 0x4D595353; // "SSYM"
    private const int Version = 1;
    private const int HeaderBytes = 32;

    public static string PathFor(string indexPath) => indexPath + ".sym";

    public static ulong KeyOf(ReadOnlySpan<byte> vocabIndex, ReadOnlySpan<byte> vocabBytes, long indexLength)
    {
        var h = 14695981039346656037UL;
        foreach (var b in vocabIndex) h = (h ^ b) * 1099511628211UL;
        foreach (var b in vocabBytes) h = (h ^ b) * 1099511628211UL;
        h = (h ^ (ulong)indexLength) * 1099511628211UL;
        return h;
    }

    public static SymTable? TryLoad(string sidecarPath, ulong key)
    {
        try
        {
            var all = File.ReadAllBytes(sidecarPath);
            if (all.Length < HeaderBytes) return null;
            var s = all.AsSpan();
            if (BinaryPrimitives.ReadUInt32LittleEndian(s) != Magic
                || BinaryPrimitives.ReadInt32LittleEndian(s[4..]) != Version) return null;
            var count = BinaryPrimitives.ReadInt32LittleEndian(s[8..]);
            var dirBits = BinaryPrimitives.ReadInt32LittleEndian(s[12..]);
            var bucketsLen = BinaryPrimitives.ReadInt32LittleEndian(s[16..]);
            var poolLen = BinaryPrimitives.ReadInt32LittleEndian(s[20..]);
            if (BinaryPrimitives.ReadUInt64LittleEndian(s[24..]) != key) return null;
            if (count <= 0 || dirBits < 0 || dirBits > SymLayout.MaxDirBits || poolLen < 0
                || poolLen % 4 != 0) return null;
            if (bucketsLen != SymLayout.BucketsBytes(count, dirBits)
                || (long)HeaderBytes + bucketsLen + poolLen != all.Length) return null;
            return new SymTable
            {
                Buckets = all.AsSpan(HeaderBytes, bucketsLen).ToArray(),
                Pool = all.AsMemory(HeaderBytes + bucketsLen, poolLen),
                BucketCount = count,
                DirBits = dirBits,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Best effort: written to a unique temporary name and renamed, so a reader never sees half a file.
    /// </summary>
    public static void TrySave(string sidecarPath, ulong key, SymTable table)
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
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(header);
                fs.Write(table.Buckets);
                fs.Write(table.Pool.Span);
            }

            File.Move(tmp, sidecarPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or System.Security.SecurityException)
        {
            // Read-only folder, a concurrent reader holding the file, a full disk: the cache is optional.
            BestEffortFile.Delete(tmp);
        }
    }
}
