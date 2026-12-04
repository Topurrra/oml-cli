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
    public long CurrentLength => File.Exists(WalPath) ? new FileInfo(WalPath).Length : 0;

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

        var wal = Create(folder);
        importedFromLegacy = 0;

        if (LegacyMemoryStore.Open(folder) is { } legacy)
        {
            var (records, _, _, _) = legacy.Scan();
            if (records.Count > 0)
            {
                var prev = new byte[HashBytes];
                wal.AppendBatch(records, ref prev);
                importedFromLegacy = records.Count;
            }
        }

        return wal;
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
                throw new MemoryException("Another memory command holds the WAL lock and did not finish in 30 seconds.", 1, "Run the command again.");
            }
        }

        using (held) return body();
    }

    public (List<MemoryRecord> Records, List<(int Seq, string Reason)> Problems, int Total, long TailBytes, byte[] LastHash) Scan()
    {
        var records = new List<MemoryRecord>();
        var problems = new List<(int Seq, string Reason)>();
        var prevHash = new byte[HashBytes];

        if (!File.Exists(WalPath))
        {
            return (records, problems, 0, 0, prevHash);
        }

        var buf = File.ReadAllBytes(WalPath);
        if (buf.Length < HeaderBytes || !buf.AsSpan(0, 8).SequenceEqual(Magic))
        {
            problems.Add((0, "unreadable WAL header"));
            return (records, problems, 0, buf.Length, prevHash);
        }

        var ver = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8, 4));
        if (ver != FormatVersion)
        {
            problems.Add((0, $"unsupported WAL version {ver}"));
            return (records, problems, 0, buf.Length - HeaderBytes, prevHash);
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
        return (records, problems, expectedSeq, tailBytes, prevHash);
    }

    public (List<MemoryRecord> Records, List<(int Seq, string Reason)> Problems, int EndSeq, long TailBytes, byte[] LastHash, long ValidEndOffset) ScanFrom(
        long startOffset,
        int startSeq,
        ReadOnlySpan<byte> startPrevHash)
    {
        var records = new List<MemoryRecord>();
        var problems = new List<(int Seq, string Reason)>();
        var prevHash = startPrevHash.Length == HashBytes ? startPrevHash.ToArray() : new byte[HashBytes];

        if (!File.Exists(WalPath))
        {
            return (records, problems, startSeq, 0, prevHash, 0);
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
            return (records, problems, startSeq, 0, prevHash, startOffset);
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
        return (records, problems, expectedSeq, tailBytes, prevHash, startOffset + pos);

        (List<MemoryRecord>, List<(int Seq, string Reason)>, int, long, byte[], long) ScanFullForTailCompat()
        {
            var full = Scan();
            return (full.Records, full.Problems, full.Total, full.TailBytes, full.LastHash, totalLen - full.TailBytes);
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
        if (prevHash.Length != HashBytes)
        {
            throw new ArgumentException($"Previous hash must be {HashBytes} bytes.", nameof(prevHash));
        }

        var payload = EncodePayload(record);
        var chainHash = ComputeChainHash(prevHash, payload);
        record.Hash = ToHex(chainHash);

        var frame = BuildFrame(payload, chainHash);
        using var fs = new FileStream(WalPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        fs.Seek(0, SeekOrigin.End);
        fs.Write(frame);
        fs.Flush(flushToDisk);
        return chainHash;
    }

    public void AppendBatch(IReadOnlyList<MemoryRecord> records, ref byte[] prevHash, bool flushToDisk = true)
    {
        if (records.Count == 0) return;
        if (prevHash.Length != HashBytes)
        {
            throw new ArgumentException($"Previous hash must be {HashBytes} bytes.", nameof(prevHash));
        }

        using var fs = new FileStream(WalPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 65536);
        fs.Seek(0, SeekOrigin.End);

        foreach (var r in records)
        {
            var payload = EncodePayload(r);
            var chainHash = ComputeChainHash(prevHash, payload);
            r.Hash = ToHex(chainHash);
            var frame = BuildFrame(payload, chainHash);
            fs.Write(frame);
            prevHash = chainHash;
        }

        fs.Flush(flushToDisk);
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
        w.Flush();
        return ms.ToArray();
    }

    internal static MemoryRecord DecodePayload(ReadOnlySpan<byte> payload)
    {
        using var ms = new MemoryStream(payload.ToArray());
        using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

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
        var entities = new string[entCount];
        for (var i = 0; i < entCount; i++) entities[i] = r.ReadString();

        var tagCount = r.ReadInt32();
        if (tagCount < 0 || tagCount > 10_000) throw new InvalidDataException("Invalid tags count.");
        var tags = new string[tagCount];
        for (var i = 0; i < tagCount; i++) tags[i] = r.ReadString();

        DateTime? validFrom = r.ReadBoolean() ? new DateTime(r.ReadInt64(), DateTimeKind.Utc) : null;
        DateTime? validUntil = r.ReadBoolean() ? new DateTime(r.ReadInt64(), DateTimeKind.Utc) : null;

        var text = r.ReadString();
        var why = r.ReadString();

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
        };
    }

    private static string ToHex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(bytes).ToLowerInvariant();
}
