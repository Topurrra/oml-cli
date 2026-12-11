using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OmlMemory.Models;

namespace OmlMemory.Storage;

/// <summary>
/// Crash-safe, variable-length SHA-256 hash-chained append-only WAL (<c>memory.wal</c>)
/// removing the 850-byte legacy truncation limits while supporting automatic import from <c>memory.log</c>.
/// </summary>
public sealed partial class MemoryWalStore
{
    private static readonly byte[] Magic = "OMLMEMW1"u8.ToArray();
    private const uint FormatVersion = 1;
    private const int HeaderBytes = 12; // 8-byte magic + 4-byte LE version
    private const int HashBytes = 16;

    public string RootDir { get; }
    public string MemoryDir { get; }
    public string WalPath { get; }
    public string LockPath { get; }
    public string SnapshotPath => Path.Combine(MemoryDir, "memory.snap");
    public string GraphPath => Path.Combine(MemoryDir, "memory.graph");
    public long CurrentLength => File.Exists(WalPath) ? new FileInfo(WalPath).Length : 0;
    public long CurrentMtimeTicks => File.Exists(WalPath) ? File.GetLastWriteTimeUtc(WalPath).Ticks : 0;

    /// <summary>Length and last-write ticks of the WAL (0, 0 when missing) from one file-system query.</summary>
    internal void CurrentStat(out long length, out long mtimeTicks)
    {
        var info = new FileInfo(WalPath);
        if (!info.Exists)
        {
            length = 0;
            mtimeTicks = 0;
            return;
        }

        length = info.Length;
        mtimeTicks = info.LastWriteTimeUtc.Ticks;
    }

    public string SealPath => Path.Combine(MemoryDir, "memory.seal");

    // WAL seal. A 64-byte sidecar the engine rewrites after each of ITS OWN successful WAL writes, under
    // the same WAL lock the append used: "OMLSEAL1", WAL length, WAL last-write ticks (UTC), offset of the last frame,
    // hash of the last frame, then the first 16 bytes of SHA256 over those 48 bytes.
    //
    // Threat model. The snapshot trusts the WAL prefix it covered. When the WAL has grown since the snapshot, only the
    // tail is scanned, so an in-place same-size edit of an EARLIER frame made after the snapshot went unseen: the
    // boundary-frame hash cannot see it (an editor who changes a middle frame without recomputing the chain leaves
    // every stored hash, the boundary frame's included, intact; only rehashing that middle frame shows it) and the
    // growth changes the mtime anyway. The seal tells "the growth was ours" from "someone else touched the file": the
    // WAL's length and mtime equal the seal exactly only if nothing but this engine (or another engine, which seals
    // under the same lock) wrote since. Anything else (no seal, unreadable or torn seal, length or mtime different)
    // means a full verified scan, reported like any other bad frame, and the snapshot and seal are rebuilt from the
    // verified state.
    // A crash between append and seal leaves a mismatch: the next open scans fully once (safe, slower once).
    // Out of scope: an attacker who also forges the mtime and the seal.
    // The seal is overwritten in place (one 64-byte write, no flush, no rename): a torn write fails its checksum and
    // is "no seal", which is the safe case, and in-place keeps the cost of Add to one small write.
    internal const int SealBytes = 64;
    private static readonly byte[] SealMagic = "OMLSEAL1"u8.ToArray();

    internal readonly record struct WalSeal(long Length, long MtimeTicks, long LastFrameOffset, byte[] LastHash);

    internal bool TryReadSeal(out WalSeal seal)
    {
        seal = default;
        try
        {
            using var h = File.OpenHandle(
                SealPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.RandomAccess);
            if (RandomAccess.GetLength(h) != SealBytes)
            {
                return false;
            }

            Span<byte> b = stackalloc byte[SealBytes];
            if (RandomAccess.Read(h, b, 0) != SealBytes || !b[..8].SequenceEqual(SealMagic))
            {
                return false;
            }

            Span<byte> sum = stackalloc byte[32];
            SHA256.HashData(b[..48], sum);
            if (!sum[..16].SequenceEqual(b.Slice(48, 16)))
            {
                return false;
            }

            seal = new WalSeal(
                BinaryPrimitives.ReadInt64LittleEndian(b.Slice(8, 8)),
                BinaryPrimitives.ReadInt64LittleEndian(b.Slice(16, 8)),
                BinaryPrimitives.ReadInt64LittleEndian(b.Slice(24, 8)),
                b.Slice(32, 16).ToArray());
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Best effort: a failed write leaves a seal that no longer matches the WAL, which only costs one full scan.
    /// </summary>
    internal void WriteSeal(long length, long mtimeTicks, long lastFrameOffset, ReadOnlySpan<byte> lastHash)
    {
        if (lastHash.Length != HashBytes)
        {
            return;
        }

        try
        {
            Span<byte> b = stackalloc byte[SealBytes];
            b.Clear();
            SealMagic.CopyTo(b);
            BinaryPrimitives.WriteInt64LittleEndian(b.Slice(8, 8), length);
            BinaryPrimitives.WriteInt64LittleEndian(b.Slice(16, 8), mtimeTicks);
            BinaryPrimitives.WriteInt64LittleEndian(b.Slice(24, 8), lastFrameOffset);
            lastHash.CopyTo(b.Slice(32, 16));
            Span<byte> sum = stackalloc byte[32];
            SHA256.HashData(b[..48], sum);
            sum[..16].CopyTo(b.Slice(48, 16));
            using var h = File.OpenHandle(
                SealPath,
                FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.None);
            RandomAccess.Write(h, b, 0);

            // A longer foreign or old file at this path would otherwise keep its tail, fail the size check on
            // every open and force a full scan each time.
            if (RandomAccess.GetLength(h) != SealBytes)
            {
                RandomAccess.SetLength(h, SealBytes);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the seal is optional
    }

    private MemoryWalStore(string rootDir)
    {
        RootDir = Path.GetFullPath(rootDir);
        MemoryDir = Path.Combine(RootDir, ".oml", "memory");
        WalPath = Path.Combine(MemoryDir, "memory.wal");
        LockPath = Path.Combine(MemoryDir, ".wal.lock");
    }

    public static string WalPathOf(string folder) =>
        Path.Combine(Path.GetFullPath(folder), ".oml", "memory", "memory.wal");

    public static MemoryWalStore? Open(string folder) =>
        File.Exists(WalPathOf(folder)) ? new MemoryWalStore(folder) : null;

    public static MemoryWalStore Create(string folder)
    {
        var store = new MemoryWalStore(folder);
        Directory.CreateDirectory(store.MemoryDir);
        if (!File.Exists(store.WalPath))
        {
            using var fs = new FileStream(store.WalPath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
            Span<byte> hdr = stackalloc byte[HeaderBytes];
            Magic.CopyTo(hdr);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[8..], FormatVersion);
            fs.Write(hdr);
            fs.Flush(true);
        }

        return store;
    }

    public static MemoryWalStore OpenOrCreate(string folder, out int importedFromLegacy)
    {
        if (Open(folder) is { } existing)
        {
            importedFromLegacy = 0;
            return existing;
        }

        importedFromLegacy = 0;

        if (LegacyMemoryStore.Open(folder) is { } legacy)
        {
            var (records, problems, total, _) = legacy.Scan();
            if (total > 0)
            {
                try
                {
                    InstallAtomically(folder, LegacyToWalRecords(records, problems, total), overwrite: false);
                    importedFromLegacy = records.Count;
                }
                catch (MemoryException)
                    when (Open(folder) is not null)
                { } // another process imported first: use its WAL

                return Open(folder) ?? Create(folder);
            }
        }

        return Create(folder);
    }

    public T WithLock<T>(Func<T> body)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        FileStream? held = null;
        while (held is null)
        {
            try
            {
                held = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException e) when (e is not DirectoryNotFoundException && DateTime.UtcNow < until)
            {
                Thread.Sleep(15);
            }
            catch (IOException e) when (e is not DirectoryNotFoundException)
            {
                throw new MemoryException(
                    "Another memory command holds the WAL lock and did not finish in 30 seconds.",
                    1,
                    "Run the command again.");
            }
        }

        using (held) return body();
    }
}
