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
public sealed class MemoryWalStore
{
    private static readonly byte[] Magic = "OMLMEMW1"u8.ToArray();
    private const uint FormatVersion = 1;
    private const int HeaderBytes = 12; // 8-byte magic + 4-byte LE version
    private const int HashBytes = 16;

    public readonly string RootDir;
    public readonly string MemoryDir;
    public readonly string WalPath;
    public readonly string LockPath;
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

    // WAL seal (item 45). A 64-byte sidecar the engine rewrites after each of ITS OWN successful WAL writes, under
    // the same WAL lock the append used: "OMLSEAL1", WAL length, WAL last-write ticks (UTC), offset of the last frame,
    // hash of the last frame, then the first 16 bytes of SHA256 over those 48 bytes.
    //
    // Threat model. The snapshot trusts the WAL prefix it covered. When the WAL has grown since the snapshot, only the
    // tail is scanned, so an in-place same-size edit of an EARLIER frame made after the snapshot went unseen: the
    // boundary-frame hash cannot see it (an editor who changes a middle frame without recomputing the chain leaves every
    // stored hash, the boundary frame's included, intact; only rehashing that middle frame shows it) and the growth
    // changes the mtime anyway. The seal tells "the growth was ours" from "someone else touched the file": the WAL's
    // length and mtime equal the seal exactly only if nothing but this engine (or another engine, which seals under the
    // same lock) wrote since. Anything else (no seal, unreadable or torn seal, length or mtime different) means a full
    // verified scan, reported like any other bad frame, and the snapshot and seal are rebuilt from the verified state.
    // A crash between append and seal leaves a mismatch: the next open scans fully once (safe, slower once).
    // Out of scope, like the mtime check of item A: an attacker who also forges the mtime and the seal.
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
            using var h = File.OpenHandle(SealPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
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

    /// <summary>Best effort: a failed write leaves a seal that no longer matches the WAL, which only costs one full scan.</summary>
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
            using var h = File.OpenHandle(SealPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, FileOptions.None);
            RandomAccess.Write(h, b, 0);

            // A longer foreign or old file at this path would otherwise keep its tail, fail the size check on
            // every open and force a full scan each time.
            if (RandomAccess.GetLength(h) != SealBytes)
            {
                RandomAccess.SetLength(h, SealBytes);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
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
                catch (MemoryException) when (Open(folder) is not null)
                {
                    // another process finished the same import first: use its WAL
                }

                return Open(folder) ?? Create(folder);
            }
        }

        return Create(folder);
    }

    /// <summary>
    /// Prepares the memory folder (no WAL is created) so the lock file can be taken before a WAL exists.
    /// </summary>
    internal static MemoryWalStore Prepare(string folder)
    {
        var store = new MemoryWalStore(folder);
        Directory.CreateDirectory(store.MemoryDir);
        return store;
    }

    /// <summary>
    /// Writes a complete hash-chained WAL for <paramref name="records"/> to a temp file in the same folder,
    /// flushes it to disk and moves it into place atomically, holding the WAL lock. Either no memory.wal
    /// or a complete one exists afterwards; a second concurrent import fails with a clear error.
    /// </summary>
    internal static void InstallAtomically(string folder, IReadOnlyList<MemoryRecord> records, bool overwrite)
    {
        var store = Prepare(folder);
        store.WithLock(() =>
        {
            if (File.Exists(store.WalPath) && !overwrite)
            {
                throw new MemoryException($"WAL store already exists at '{store.WalPath}'.", 1, "Another import may have just finished. Open it as it is, or pass overwriteExistingWal: true to replace it.");
            }

            var temp = store.WalPath + ".import-" + Guid.NewGuid().ToString("N")[..12] + ".tmp";
            try
            {
                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 65536))
                {
                    var hdr = new byte[HeaderBytes];
                    Magic.CopyTo(hdr, 0);
                    BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8), FormatVersion);
                    fs.Write(hdr);
                    var prev = new byte[HashBytes];
                    foreach (var r in records)
                    {
                        var payload = EncodePayload(r);
                        var chainHash = ComputeChainHash(prev, payload);
                        r.Hash = ToHex(chainHash);
                        fs.Write(BuildFrame(payload, chainHash));
                        prev = chainHash;
                    }

                    fs.Flush(true);
                }

                if (overwrite)
                {
                    // Stale caches go first: a crash after this point leaves the old WAL with no cache, which is rebuilt.
                    if (File.Exists(store.SnapshotPath)) File.Delete(store.SnapshotPath);
                    if (File.Exists(store.GraphPath)) File.Delete(store.GraphPath);
                    if (File.Exists(store.SealPath)) File.Delete(store.SealPath);
                    var searchDir = Path.Combine(store.MemoryDir, "search");
                    if (Directory.Exists(searchDir)) Directory.Delete(searchDir, recursive: true);
                }

                try
                {
                    File.Move(temp, store.WalPath, overwrite);
                }
                catch (IOException) when (!overwrite && File.Exists(store.WalPath))
                {
                    throw new MemoryException($"WAL store already exists at '{store.WalPath}'.", 1, "Another import may have just finished. Open it as it is, or pass overwriteExistingWal: true to replace it.");
                }
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try { File.Delete(temp); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // Best effort: a leftover temp file is harmless.
                    }
                }
            }

            return 0;
        });
    }

    /// <summary>
    /// Turns a legacy scan into WAL records for every place 0..total-1: readable records keep their number,
    /// every unreadable one (also trailing ones) becomes a non-live tombstone that says why.
    /// </summary>
    internal static List<MemoryRecord> LegacyToWalRecords(List<MemoryRecord> records, List<LegacyMemoryStore.Problem> problems, int total)
    {
        var bySeq = new Dictionary<int, MemoryRecord>(records.Count);
        foreach (var r in records) bySeq[r.Seq] = r;
        var reasons = new Dictionary<int, string>();
        foreach (var p in problems) reasons.TryAdd(p.Id, p.What);

        var fallbackTs = records.Count > 0 ? records[0].TimestampUtc : LegacyLogFormat.NowIso();
        var lastTs = fallbackTs;
        var result = new List<MemoryRecord>(total);
        for (var i = 0; i < total; i++)
        {
            if (bySeq.TryGetValue(i, out var rec))
            {
                result.Add(rec);
                lastTs = rec.TimestampUtc;
                continue;
            }

            var what = reasons.TryGetValue(i, out var w) ? w.Replace('\r', ' ').Replace('\n', ' ') : "unreadable";
            result.Add(new MemoryRecord
            {
                Seq = i,
                TimestampUtc = lastTs,
                Kind = MemoryKinds.Retract,
                Confidence = 0,
                Supersedes = -1,
                Source = "import",
                Method = LegacyTombstoneMethod,
                Text = $"Legacy record #{i} omitted (failed integrity check)",
                Why = $"legacy record {i} failed its integrity check: {what}",
            });
        }

        return result;
    }

    /// <summary>Method value of a placeholder written for an unreadable legacy record.</summary>
    internal const string LegacyTombstoneMethod = "legacy-corrupt";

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
                throw new MemoryException("Another memory command holds the WAL lock and did not finish in 30 seconds.", 1, "Run the command again.");
            }
        }

        using (held) return body();
    }

    public (List<MemoryRecord> Records, List<(int Seq, string Reason)> Problems, int Total, long TailBytes, byte[] LastHash) Scan()
    {
        var d = ScanDetailed();
        return (d.Records, d.Problems, d.Total, d.TailBytes, d.LastHash);
    }

    internal (List<MemoryRecord> Records, List<(int Seq, string Reason)> Problems, int Total, long TailBytes, byte[] LastHash, long LastFrameOffset, byte[] PrevOfLastHash, int FramesRead) ScanDetailed()
    {
        var records = new List<MemoryRecord>();
        var problems = new List<(int Seq, string Reason)>();
        var prevHash = new byte[HashBytes];
        var prevOfLastHash = new byte[HashBytes];
        long lastFrameOffset = -1;
        var framesRead = 0;

        if (!File.Exists(WalPath))
        {
            return (records, problems, 0, 0, prevHash, lastFrameOffset, prevOfLastHash, framesRead);
        }

        var buf = File.ReadAllBytes(WalPath);
        if (buf.Length < HeaderBytes || !buf.AsSpan(0, 8).SequenceEqual(Magic))
        {
            problems.Add((0, "unreadable WAL header"));
            return (records, problems, 0, buf.Length, prevHash, lastFrameOffset, prevOfLastHash, framesRead);
        }

        var ver = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8, 4));
        if (ver != FormatVersion)
        {
            problems.Add((0, $"unsupported WAL version {ver}"));
            return (records, problems, 0, buf.Length - HeaderBytes, prevHash, lastFrameOffset, prevOfLastHash, framesRead);
        }

        var pos = HeaderBytes;
        var expectedSeq = 0;

        while (pos + 4 <= buf.Length)
        {
            var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos, 4));
            var frameLenLong = 4L + payloadLen + HashBytes + 4L;
            if (payloadLen == 0 || payloadLen > 16 * 1024 * 1024 || pos + frameLenLong > buf.Length)
            {
                // Incomplete / torn frame at tail
                break;
            }

            var payloadSpan = buf.AsSpan(pos + 4, (int)payloadLen);
            var storedHash = buf.AsSpan(pos + 4 + (int)payloadLen, HashBytes);
            var trailerLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos + 4 + (int)payloadLen + HashBytes, 4));

            if (trailerLen != payloadLen)
            {
                break;
            }

            lastFrameOffset = pos;
            prevOfLastHash = (byte[])prevHash.Clone();
            framesRead++;

            var computedHash = ComputeChainHash(prevHash, payloadSpan);
            MemoryRecord? record;
            try
            {
                record = DecodePayload(payloadSpan);
                record.Hash = ToHex(storedHash);
            }
            catch (Exception ex)
            {
                problems.Add((expectedSeq, "unreadable WAL frame: " + ex.Message));
                prevHash = storedHash.ToArray();
                pos += (int)frameLenLong;
                expectedSeq++;
                continue;
            }

            if (record.Seq != expectedSeq)
            {
                problems.Add((expectedSeq, $"the record number is {record.Seq}, but this is place {expectedSeq} (reordered or removed)"));
            }
            else if (!computedHash.AsSpan().SequenceEqual(storedHash))
            {
                problems.Add((expectedSeq, "the WAL hash does not match (tampered or corrupted externally)"));
            }
            else if (record.Supersedes >= expectedSeq)
            {
                problems.Add((expectedSeq, "it replaces a record that does not come before it"));
            }
            else
            {
                records.Add(record);
            }

            prevHash = storedHash.ToArray();
            pos += (int)frameLenLong;
            expectedSeq++;
        }

        long tailBytes = buf.Length - pos;
        return (records, problems, expectedSeq, tailBytes, prevHash, lastFrameOffset, prevOfLastHash, framesRead);
    }

    public (List<MemoryRecord> Records, List<(int Seq, string Reason)> Problems, int EndSeq, long TailBytes, byte[] LastHash, long ValidEndOffset) ScanFrom(
        long startOffset,
        int startSeq,
        ReadOnlySpan<byte> startPrevHash)
    {
        var d = ScanFromDetailed(startOffset, startSeq, startPrevHash);
        return (d.Records, d.Problems, d.EndSeq, d.TailBytes, d.LastHash, d.ValidEndOffset);
    }

    internal (List<MemoryRecord> Records, List<(int Seq, string Reason)> Problems, int EndSeq, long TailBytes, byte[] LastHash, long ValidEndOffset, long LastFrameOffset, byte[] PrevOfLastHash, int FramesRead) ScanFromDetailed(
        long startOffset,
        int startSeq,
        ReadOnlySpan<byte> startPrevHash)
    {
        var records = new List<MemoryRecord>();
        var problems = new List<(int Seq, string Reason)>();
        var prevHash = startPrevHash.Length == HashBytes ? startPrevHash.ToArray() : new byte[HashBytes];
        var prevOfLastHash = new byte[HashBytes];
        long lastFrameOffset = -1;
        var framesRead = 0;

        if (!File.Exists(WalPath))
        {
            return (records, problems, startSeq, 0, prevHash, 0, lastFrameOffset, prevOfLastHash, framesRead);
        }

        using var fs = new FileStream(WalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var totalLen = fs.Length;
        if (startOffset < HeaderBytes || startOffset > totalLen)
        {
            return ScanFullForTailCompat();
        }

        var rem = (int)(totalLen - startOffset);
        if (rem == 0)
        {
            return (records, problems, startSeq, 0, prevHash, startOffset, lastFrameOffset, prevOfLastHash, framesRead);
        }

        fs.Seek(startOffset, SeekOrigin.Begin);
        var buf = new byte[rem];
        fs.ReadExactly(buf);

        var pos = 0;
        var expectedSeq = startSeq;
        while (pos + 4 <= buf.Length)
        {
            var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos, 4));
            var frameLenLong = 4L + payloadLen + HashBytes + 4L;
            if (payloadLen == 0 || payloadLen > 16 * 1024 * 1024 || pos + frameLenLong > buf.Length)
            {
                break;
            }

            var payloadSpan = buf.AsSpan(pos + 4, (int)payloadLen);
            var storedHash = buf.AsSpan(pos + 4 + (int)payloadLen, HashBytes);
            var trailerLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos + 4 + (int)payloadLen + HashBytes, 4));
            if (trailerLen != payloadLen)
            {
                break;
            }

            lastFrameOffset = startOffset + pos;
            prevOfLastHash = (byte[])prevHash.Clone();
            framesRead++;

            var computedHash = ComputeChainHash(prevHash, payloadSpan);
            MemoryRecord? record;
            try
            {
                record = DecodePayload(payloadSpan);
                record.Hash = ToHex(storedHash);
            }
            catch (Exception ex)
            {
                problems.Add((expectedSeq, "unreadable WAL frame: " + ex.Message));
                prevHash = storedHash.ToArray();
                pos += (int)frameLenLong;
                expectedSeq++;
                continue;
            }

            if (record.Seq != expectedSeq)
            {
                problems.Add((expectedSeq, $"the record number is {record.Seq}, but this is place {expectedSeq} (reordered or removed)"));
            }
            else if (!computedHash.AsSpan().SequenceEqual(storedHash))
            {
                problems.Add((expectedSeq, "the WAL hash does not match (tampered or corrupted externally)"));
            }
            else if (record.Supersedes >= expectedSeq)
            {
                problems.Add((expectedSeq, "it replaces a record that does not come before it"));
            }
            else
            {
                records.Add(record);
            }

            prevHash = storedHash.ToArray();
            pos += (int)frameLenLong;
            expectedSeq++;
        }

        long tailBytes = buf.Length - pos;
        return (records, problems, expectedSeq, tailBytes, prevHash, startOffset + pos, lastFrameOffset, prevOfLastHash, framesRead);

        (List<MemoryRecord>, List<(int Seq, string Reason)>, int, long, byte[], long, long, byte[], int) ScanFullForTailCompat()
        {
            var full = ScanDetailed();
            return (full.Records, full.Problems, full.Total, full.TailBytes, full.LastHash, totalLen - full.TailBytes, full.LastFrameOffset, full.PrevOfLastHash, full.FramesRead);
        }
    }

    private static void ReadAtExactly(Microsoft.Win32.SafeHandles.SafeFileHandle handle, Span<byte> destination, long offset)
    {
        while (!destination.IsEmpty)
        {
            var n = RandomAccess.Read(handle, destination, offset);
            if (n <= 0) throw new EndOfStreamException();
            destination = destination[n..];
            offset += n;
        }
    }

    internal bool VerifyFrameAt(
        long frameOffset,
        long expectedEndOffset,
        int expectedLastSeq,
        ReadOnlySpan<byte> expectedPrevHash,
        ReadOnlySpan<byte> expectedHash,
        out int framesRead)
    {
        framesRead = 0;
        if (frameOffset < 0)
        {
            if (!File.Exists(WalPath))
            {
                return false;
            }

            Span<byte> zeroHash = stackalloc byte[HashBytes];
            zeroHash.Clear();
            return expectedEndOffset == HeaderBytes
                && expectedLastSeq < 0
                && CurrentLength >= HeaderBytes
                && expectedHash.Length == HashBytes
                && expectedHash.SequenceEqual(zeroHash);
        }

        if (frameOffset < HeaderBytes || expectedPrevHash.Length != HashBytes || expectedHash.Length != HashBytes)
        {
            return false;
        }

        try
        {
            // A missing file throws here and is reported as "not verified", as File.Exists did before.
            using var fs = File.OpenHandle(WalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
            if (expectedEndOffset > RandomAccess.GetLength(fs) || frameOffset + 4 > expectedEndOffset)
            {
                return false;
            }

            Span<byte> lenBuf = stackalloc byte[4];
            ReadAtExactly(fs, lenBuf, frameOffset);
            var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
            var frameLenLong = 4L + payloadLen + HashBytes + 4L;
            if (payloadLen == 0 || payloadLen > 16 * 1024 * 1024 || frameOffset + frameLenLong != expectedEndOffset)
            {
                return false;
            }

            var rest = new byte[payloadLen + HashBytes + 4];
            ReadAtExactly(fs, rest, frameOffset + 4);
            framesRead = 1;

            var payloadSpan = rest.AsSpan(0, (int)payloadLen);
            var storedHash = rest.AsSpan((int)payloadLen, HashBytes);
            var trailerLen = BinaryPrimitives.ReadUInt32LittleEndian(rest.AsSpan((int)payloadLen + HashBytes, 4));
            if (trailerLen != payloadLen || !storedHash.SequenceEqual(expectedHash))
            {
                return false;
            }

            // SHA256(prevHash || payload)[..16], the same chain hash as ComputeChainHash, in one one-shot call.
            var chained = new byte[HashBytes + payloadSpan.Length];
            expectedPrevHash.CopyTo(chained);
            payloadSpan.CopyTo(chained.AsSpan(HashBytes));
            Span<byte> full = stackalloc byte[32];
            SHA256.HashData(chained, full);
            if (!full[..HashBytes].SequenceEqual(storedHash))
            {
                return false;
            }

            if (expectedLastSeq >= 0)
            {
                var rec = DecodePayload(payloadSpan);
                if (rec.Seq != expectedLastSeq)
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            // Broad on purpose: any decode or read failure means the last frame is not valid, and the caller treats that as a torn tail.
            return false;
        }
    }

    public (long Bytes, string SavedTo)? RepairTail()
    {
        if (!File.Exists(WalPath)) return null;

        var buf = File.ReadAllBytes(WalPath);
        if (buf.Length < HeaderBytes || !buf.AsSpan(0, 8).SequenceEqual(Magic))
        {
            return null;
        }

        var pos = HeaderBytes;
        while (pos + 4 <= buf.Length)
        {
            var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos, 4));
            var frameLenLong = 4L + payloadLen + HashBytes + 4L;
            if (payloadLen == 0 || payloadLen > 16 * 1024 * 1024 || pos + frameLenLong > buf.Length)
            {
                break;
            }

            var trailerLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos + 4 + (int)payloadLen + HashBytes, 4));
            if (trailerLen != payloadLen)
            {
                break;
            }

            pos += (int)frameLenLong;
        }

        var extra = buf.Length - pos;
        if (extra <= 0) return null;

        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        var saved = WalPath + ".torn-" + stamp;
        for (var n = 2; File.Exists(saved); n++) saved = WalPath + ".torn-" + stamp + "-" + n;
        File.WriteAllBytes(saved, buf.AsSpan(pos).ToArray());

        using var f = new FileStream(WalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        f.SetLength(pos);
        f.Flush(true);
        return (extra, saved);
    }

    public string[] TornFiles() => Directory.Exists(MemoryDir)
        ? Directory.GetFiles(MemoryDir, "memory.wal.torn-*")
            .Select(Path.GetFileName)
            .OfType<string>()
            .Order(StringComparer.Ordinal)
            .ToArray()
        : [];

    public byte[] Append(MemoryRecord record, ReadOnlySpan<byte> prevHash, bool flushToDisk = false)
    {
        var (chainHash, _, _) = AppendTracked(record, prevHash, flushToDisk);
        return chainHash;
    }

    internal (byte[] ChainHash, long FrameOffset, byte[] PrevHash) AppendTracked(MemoryRecord record, ReadOnlySpan<byte> prevHash, bool flushToDisk = false)
    {
        if (prevHash.Length != HashBytes)
        {
            throw new ArgumentException($"Previous hash must be {HashBytes} bytes.", nameof(prevHash));
        }

        var prevCopy = prevHash.ToArray();
        var payload = EncodePayload(record);
        var chainHash = ComputeChainHash(prevCopy, payload);
        record.Hash = ToHex(chainHash);

        var frame = BuildFrame(payload, chainHash);
        using var fs = new FileStream(WalPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var frameOffset = fs.Seek(0, SeekOrigin.End);
        fs.Write(frame);
        fs.Flush(flushToDisk);
        return (chainHash, frameOffset, prevCopy);
    }

    public void AppendBatch(IReadOnlyList<MemoryRecord> records, ref byte[] prevHash, bool flushToDisk = true)
    {
        _ = AppendBatchTracked(records, ref prevHash, flushToDisk);
    }

    internal (long LastFrameOffset, byte[] PrevOfLastHash) AppendBatchTracked(IReadOnlyList<MemoryRecord> records, ref byte[] prevHash, bool flushToDisk = true)
    {
        long lastFrameOffset = -1;
        var prevOfLastHash = new byte[HashBytes];
        if (records.Count == 0) return (lastFrameOffset, prevOfLastHash);
        if (prevHash.Length != HashBytes)
        {
            throw new ArgumentException($"Previous hash must be {HashBytes} bytes.", nameof(prevHash));
        }

        using var fs = new FileStream(WalPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 65536);
        var pos = fs.Seek(0, SeekOrigin.End);

        foreach (var r in records)
        {
            var payload = EncodePayload(r);
            var chainHash = ComputeChainHash(prevHash, payload);
            r.Hash = ToHex(chainHash);
            var frame = BuildFrame(payload, chainHash);
            lastFrameOffset = pos;
            prevOfLastHash = (byte[])prevHash.Clone();
            fs.Write(frame);
            pos += frame.Length;
            prevHash = chainHash;
        }

        fs.Flush(flushToDisk);
        return (lastFrameOffset, prevOfLastHash);
    }

    private static byte[] BuildFrame(byte[] payload, byte[] chainHash)
    {
        var frame = new byte[4 + payload.Length + HashBytes + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), (uint)payload.Length);
        payload.CopyTo(frame, 4);
        chainHash.CopyTo(frame, 4 + payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4 + payload.Length + HashBytes, 4), (uint)payload.Length);
        return frame;
    }

    private static byte[] ComputeChainHash(ReadOnlySpan<byte> prevHash, ReadOnlySpan<byte> payload)
    {
        using var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        inc.AppendData(prevHash);
        inc.AppendData(payload);
        Span<byte> full = stackalloc byte[32];
        inc.GetHashAndReset(full);
        return full[..HashBytes].ToArray();
    }

    internal static byte[] EncodePayload(MemoryRecord r)
    {
        using var ms = new MemoryStream(256);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        w.Write(r.Seq);
        w.Write(r.TimestampUtc);
        w.Write(r.Kind);
        w.Write(r.Confidence);
        w.Write(r.Supersedes);
        w.Write(r.Source);
        w.Write(r.Method);
        w.Write(r.Scope);
        w.Write((byte)r.ScopeTier);

        w.Write(r.Entities.Length);
        foreach (var e in r.Entities) w.Write(e);

        w.Write(r.Tags.Length);
        foreach (var t in r.Tags) w.Write(t);

        w.Write(r.ValidFrom.HasValue);
        if (r.ValidFrom.HasValue) w.Write(r.ValidFrom.Value.ToUniversalTime().Ticks);

        w.Write(r.ValidUntil.HasValue);
        if (r.ValidUntil.HasValue) w.Write(r.ValidUntil.Value.ToUniversalTime().Ticks);

        w.Write(r.Text);
        w.Write(r.Why);

        // Optional trailer (added after format version 1 shipped, no version bump needed): the explicit
        // stable id, written only when set. Frames without it are byte-identical to the old format, and
        // old readers stop after Why, so both directions stay compatible.
        if (r.StableId.Length > 0) w.Write(r.StableId);
        w.Flush();
        return ms.ToArray();
    }

    internal static MemoryRecord DecodePayload(ReadOnlySpan<byte> payload)
    {
        var r = new SpanBinaryReader(payload);

        var seq = r.ReadInt32();
        var ts = r.ReadString();
        var kind = r.ReadString();
        var conf = r.ReadInt32();
        var sup = r.ReadInt32();
        var src = r.ReadString();
        var method = r.ReadString();
        var scope = r.ReadString();
        var tier = (MemoryScopeTier)r.ReadByte();

        var entCount = r.ReadInt32();
        if (entCount < 0 || entCount > 10_000) throw new InvalidDataException("Invalid entities count.");
        var entities = entCount == 0 ? [] : new string[entCount];
        for (var i = 0; i < entCount; i++) entities[i] = r.ReadString();

        var tagCount = r.ReadInt32();
        if (tagCount < 0 || tagCount > 10_000) throw new InvalidDataException("Invalid tags count.");
        var tags = tagCount == 0 ? [] : new string[tagCount];
        for (var i = 0; i < tagCount; i++) tags[i] = r.ReadString();

        DateTime? validFrom = r.ReadBoolean() ? new DateTime(r.ReadInt64(), DateTimeKind.Utc) : null;
        DateTime? validUntil = r.ReadBoolean() ? new DateTime(r.ReadInt64(), DateTimeKind.Utc) : null;

        var text = r.ReadString();
        var why = r.ReadString();
        var stableId = r.AtEnd ? "" : r.ReadString();

        return new MemoryRecord
        {
            Seq = seq,
            TimestampUtc = ts,
            Kind = kind,
            Confidence = conf,
            Supersedes = sup,
            Source = src,
            Method = method,
            Scope = scope,
            ScopeTier = tier,
            Entities = entities,
            Tags = tags,
            ValidFrom = validFrom,
            ValidUntil = validUntil,
            Text = text,
            Why = why,
            StableId = stableId,
        };
    }

    private ref struct SpanBinaryReader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _data = data;
        private int _pos = 0;

        public readonly bool AtEnd => _pos >= _data.Length;

        public int ReadInt32()
        {
            if (_pos + 4 > _data.Length) throw new EndOfStreamException();
            var val = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(_pos, 4));
            _pos += 4;
            return val;
        }

        public long ReadInt64()
        {
            if (_pos + 8 > _data.Length) throw new EndOfStreamException();
            var val = BinaryPrimitives.ReadInt64LittleEndian(_data.Slice(_pos, 8));
            _pos += 8;
            return val;
        }

        public byte ReadByte()
        {
            if (_pos >= _data.Length) throw new EndOfStreamException();
            return _data[_pos++];
        }

        public bool ReadBoolean() => ReadByte() != 0;

        public string ReadString()
        {
            var len = Read7BitEncodedInt();
            if (len < 0 || _pos + len > _data.Length) throw new EndOfStreamException();
            if (len == 0) return "";
            var s = Encoding.UTF8.GetString(_data.Slice(_pos, len));
            _pos += len;
            return s;
        }

        private int Read7BitEncodedInt()
        {
            uint result = 0;
            byte b;
            for (var shift = 0; shift < 35; shift += 7)
            {
                b = ReadByte();
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return checked((int)result);
            }

            throw new FormatException("Invalid 7-bit encoded integer.");
        }
    }

    private static string ToHex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(bytes).ToLowerInvariant();
}
