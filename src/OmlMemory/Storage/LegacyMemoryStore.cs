using System.Globalization;
using System.Text;
using OmlMemory.Models;

namespace OmlMemory.Storage;

internal sealed class LegacyMemoryState
{
    public List<MemoryRecord> Candidates = [];
    public Dictionary<int, (int By, string ByKind)> Replaced = [];
    public int Total;
    public int Peak;
    public int Bad;
    public int FirstBad = -1;
    public string IndexStatus = "off";

    public List<MemoryRecord> LiveNow()
    {
        var now = DateTime.UtcNow;
        return Candidates
            .Where(r => (r.ValidFrom is null || r.ValidFrom <= now) && (r.ValidUntil is null || now < r.ValidUntil))
            .ToList();
    }
}

/// <summary>
/// Thread-safe append-only manager for fixed-width hash-chained memory.log + memory.idx cache.
/// </summary>
internal sealed class LegacyMemoryStore
{
    public readonly string RootDir;
    public readonly string MemoryDir;
    public readonly string LogPath;
    public readonly string LockPath;
    public readonly string IndexPath;

    private LegacyMemoryStore(string rootDir)
    {
        RootDir = Path.GetFullPath(rootDir);
        MemoryDir = Path.Combine(RootDir, ".oml", "memory");
        LogPath = Path.Combine(MemoryDir, "memory.log");
        LockPath = Path.Combine(MemoryDir, ".lock");
        IndexPath = Path.Combine(MemoryDir, "memory.idx");
    }

    public static string LogPathOf(string folder) =>
        Path.Combine(Path.GetFullPath(folder), ".oml", "memory", "memory.log");

    public static LegacyMemoryStore? Open(string folder) =>
        File.Exists(LogPathOf(folder)) ? new LegacyMemoryStore(folder) : null;

    public static LegacyMemoryStore Create(string folder)
    {
        var store = new LegacyMemoryStore(folder);
        Directory.CreateDirectory(store.MemoryDir);
        using (new FileStream(store.LogPath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite)) { }
        return store;
    }

    public long Length => new FileInfo(LogPath).Length;
    public int Count => (int)(Length / LegacyLogFormat.RecordBytes);

    private byte[] ReadBytes()
    {
        using var f = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buf = new byte[f.Length];
        f.ReadExactly(buf);
        return buf;
    }

    public MemoryRecord? ReadAt(int seq)
    {
        if (seq < 0 || (seq + 1L) * LegacyLogFormat.RecordBytes > Length) return null;
        using var f = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        f.Seek((long)seq * LegacyLogFormat.RecordBytes, SeekOrigin.Begin);
        var buf = new byte[LegacyLogFormat.RecordBytes];
        f.ReadExactly(buf);
        var r = LegacyLogFormat.Unpack(buf, 0, out _);
        return r is not null && r.Seq == seq ? r : null;
    }

    public bool IsIntact(int seq)
    {
        if (seq < 0 || (seq + 1L) * LegacyLogFormat.RecordBytes > Length) return false;
        using var f = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var first = Math.Max(0, seq - 1);
        f.Seek((long)first * LegacyLogFormat.RecordBytes, SeekOrigin.Begin);
        var buf = new byte[(seq - first + 1) * LegacyLogFormat.RecordBytes];
        f.ReadExactly(buf);
        var start = (seq - first) * LegacyLogFormat.RecordBytes;
        var previous = seq == 0 ? LegacyLogFormat.NoHash : LegacyLogFormat.RawHash(buf, 0);
        var r = LegacyLogFormat.Unpack(buf, start, out _);
        return previous is not null && r is not null && r.Seq == seq
            && LegacyLogFormat.Recompute(previous, buf, start) == r.Hash;
    }

    public sealed record Problem(int Id, string What);

    public (List<MemoryRecord> Records, List<Problem> Problems, int Total, long TailBytes) Scan() =>
        ScanBytes(ReadBytes());

    public static (List<MemoryRecord> Records, List<Problem> Problems, int Total, long TailBytes) ScanBytes(byte[] buf)
    {
        var total = buf.Length / LegacyLogFormat.RecordBytes;
        var records = new List<MemoryRecord>(total);
        var problems = new List<Problem>();
        var previous = LegacyLogFormat.NoHash;

        for (var i = 0; i < total; i++)
        {
            var start = i * LegacyLogFormat.RecordBytes;
            var r = LegacyLogFormat.Unpack(buf, start, out var error);
            if (r is null)
            {
                problems.Add(new Problem(i, "unreadable: " + error));
                previous = LegacyLogFormat.RawHash(buf, start) ?? previous;
                continue;
            }

            var want = LegacyLogFormat.Recompute(previous, buf, start);
            previous = r.Hash;
            if (r.Seq != i)
                problems.Add(new Problem(
                    i,
                    $"the record number is {r.Seq}, but this is place {i} (a record was removed, moved or renumbered)"));
            else if (want != r.Hash)
                problems.Add(new Problem(
                    i,
                    "the hash does not match (this record, or the one before it, was changed externally)"));
            else if (r.Supersedes >= i)
                problems.Add(new Problem(i, "it replaces a record that does not come before it"));
            else
                records.Add(r);
        }

        return (records, problems, total, buf.Length % LegacyLogFormat.RecordBytes);
    }

    internal static LegacyMemoryState Resolve(List<MemoryRecord> records, int total, int bad, int firstBad)
    {
        var state = new LegacyMemoryState { Total = total, Bad = bad, FirstBad = firstBad };
        foreach (var r in records)
        {
            if (r.Supersedes >= 0) state.Replaced[r.Supersedes] = (r.Seq, r.Kind);
        }

        state.Candidates = records
            .Where(r => r.Kind != MemoryKinds.Retract && !state.Replaced.ContainsKey(r.Seq))
            .ToList();
        return state;
    }

    public LegacyMemoryState Load(bool useIndex)
    {
        if (useIndex && LegacyBinaryCache.TryRead(this) is { } cached)
        {
            cached.IndexStatus = "hit";
            return cached;
        }

        var info = new FileInfo(LogPath);
        var ticks = info.LastWriteTimeUtc.Ticks;
        var remembered = useIndex ? LegacyBinaryCache.Remembered(this) : null;
        var buf = ReadBytes();
        var (records, problems, total, _) = ScanBytes(buf);
        var state = Resolve(records, total, problems.Count, problems.Count > 0 ? problems[0].Id : -1);
        state.Peak = Math.Max(total, remembered?.Peak ?? 0);
        state.IndexStatus = "off";

        if (useIndex)
        {
            state.IndexStatus = "rebuilt";
            LegacyBinaryCache.TryWrite(this, state, buf.Length, ticks);
        }

        return state;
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
                    "Another memory command holds the lock and did not finish in 30 seconds.",
                    1,
                    "Run the command again.");
            }
        }

        using (held) return body();
    }

    public (long Bytes, string SavedTo)? RepairTail()
    {
        var length = Length;
        var extra = length % LegacyLogFormat.RecordBytes;
        if (extra == 0) return null;

        var whole = length - extra;
        if (whole > 0 && ReadAt((int)(whole / LegacyLogFormat.RecordBytes) - 1) is null)
        {
            throw new MemoryException(
                $"memory.log ends with {extra} stray bytes, and the last whole record is not readable, so the file was edited externally.",
                1,
                "Run 'doctor'. Restore memory.log from a backup, or move it away and re-init.");
        }

        var tail = new byte[extra];
        using var f = new FileStream(
            LogPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);
        f.Seek(whole, SeekOrigin.Begin);
        f.ReadExactly(tail);

        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        var saved = LogPath + ".torn-" + stamp;
        for (var n = 2; File.Exists(saved); n++) saved = LogPath + ".torn-" + stamp + "-" + n;
        File.WriteAllBytes(saved, tail);

        f.SetLength(whole);
        f.Flush(true);
        return (extra, saved);
    }

    public string[] TornFiles() => Directory.Exists(MemoryDir)
        ? Directory.GetFiles(MemoryDir, "memory.log.torn-*")
            .Select(Path.GetFileName)
            .OfType<string>()
            .Order(StringComparer.Ordinal)
            .ToArray()
        : [];

    public string LastHash()
    {
        var n = Count;
        if (n == 0) return LegacyLogFormat.NoHash;
        return ReadAt(n - 1)?.Hash ?? throw new MemoryException(
            $"The last record (#{n - 1}) is not readable, so the chain cannot continue.",
            1,
            "Run 'doctor'.");
    }

    public void Append(MemoryRecord r)
    {
        var bytes = LegacyLogFormat.Pack(r, LastHash());
        using var f = new FileStream(LogPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        f.Seek(0, SeekOrigin.End);
        f.Write(bytes);
        f.Flush(true);
    }

    public static string DateOnly(string ts) => ts.Length >= 10 ? ts[..10] : ts;
}

internal static class LegacyBinaryCache
{
    private const string Magic = "OMLMEMIDX2";

    private static (long Length, long Ticks, string LastHash) KeyOf(LegacyMemoryStore store)
    {
        var info = new FileInfo(store.LogPath);
        var n = (int)(info.Length / LegacyLogFormat.RecordBytes);
        return (info.Length, info.LastWriteTimeUtc.Ticks, n == 0 ? "" : store.ReadAt(n - 1)?.Hash ?? "?");
    }

    public static LegacyMemoryState? TryRead(LegacyMemoryStore store)
    {
        try
        {
            if (!File.Exists(store.IndexPath)) return null;
            using var f = new FileStream(
                store.IndexPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var r = new BinaryReader(f, Encoding.UTF8);
            if (r.ReadString() != Magic) return null;

            var (length, ticks, last) = (r.ReadInt64(), r.ReadInt64(), r.ReadString());
            if (KeyOf(store) != (length, ticks, last)) return null;

            var state = new LegacyMemoryState
            {
                Total = r.ReadInt32(),
                Peak = r.ReadInt32(),
                Bad = r.ReadInt32(),
                FirstBad = r.ReadInt32(),
            };

            var replaced = r.ReadInt32();
            if (replaced < 0 || replaced > f.Length) return null;
            for (var i = 0; i < replaced; i++) state.Replaced[r.ReadInt32()] = (r.ReadInt32(), r.ReadString());

            var count = r.ReadInt32();
            if (count < 0 || count > f.Length) return null;
            state.Candidates = new List<MemoryRecord>(count);
            for (var i = 0; i < count; i++) state.Candidates.Add(ReadRecord(r));

            return r.ReadString() == Magic ? state : null;
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or InvalidDataException
            or FormatException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static (int Total, int Peak)? Remembered(LegacyMemoryStore store)
    {
        try
        {
            if (!File.Exists(store.IndexPath)) return null;
            using var f = new FileStream(
                store.IndexPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var r = new BinaryReader(f, Encoding.UTF8);
            if (r.ReadString() != Magic) return null;
            r.ReadInt64(); r.ReadInt64(); r.ReadString();
            return (r.ReadInt32(), r.ReadInt32());
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or InvalidDataException
            or FormatException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void TryWrite(LegacyMemoryStore store, LegacyMemoryState state, long length, long ticks)
    {
        var temp = store.IndexPath + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
        try
        {
            var last = state.Total == 0 ? "" : store.ReadAt(state.Total - 1)?.Hash ?? "?";
            using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var w = new BinaryWriter(f, Encoding.UTF8))
            {
                w.Write(Magic);
                w.Write(length); w.Write(ticks); w.Write(last);
                w.Write(state.Total); w.Write(Math.Max(state.Peak, state.Total));
                w.Write(state.Bad); w.Write(state.FirstBad);
                w.Write(state.Replaced.Count);
                foreach (var (target, (by, kind)) in state.Replaced)
                {
                    w.Write(target); w.Write(by); w.Write(kind);
                }

                w.Write(state.Candidates.Count);
                foreach (var rec in state.Candidates) WriteRecord(w, rec);
                w.Write(Magic);
            }

            File.Move(temp, store.IndexPath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            BestEffort.DeleteFile(temp);
        }
    }

    private static void WriteRecord(BinaryWriter w, MemoryRecord r)
    {
        w.Write(r.Seq); w.Write(r.TimestampUtc); w.Write(r.Kind); w.Write((byte)r.Confidence);
        w.Write(r.Supersedes); w.Write(r.Source); w.Write(r.Method);
        w.Write(string.Join(',', r.Tags)); w.Write(r.ValidFrom?.Ticks ?? 0L); w.Write(r.ValidUntil?.Ticks ?? 0L);
        w.Write(r.Scope); w.Write(string.Join(',', r.Entities)); w.Write(r.Hash); w.Write(r.Text); w.Write(r.Why);
    }

    private static MemoryRecord ReadRecord(BinaryReader r)
    {
        var rec = new MemoryRecord
        {
            Seq = r.ReadInt32(),
            TimestampUtc = r.ReadString(),
            Kind = r.ReadString(),
            Confidence = r.ReadByte(),
            Supersedes = r.ReadInt32(),
            Source = r.ReadString(),
            Method = r.ReadString(),
        };
        rec.Tags = Split(r.ReadString());
        var (from, until) = (r.ReadInt64(), r.ReadInt64());
        rec.ValidFrom = from == 0 ? null : new DateTime(from, DateTimeKind.Utc);
        rec.ValidUntil = until == 0 ? null : new DateTime(until, DateTimeKind.Utc);
        rec.Scope = r.ReadString();
        rec.Entities = Split(r.ReadString());
        (rec.Hash, rec.Text, rec.Why) = (r.ReadString(), r.ReadString(), r.ReadString());
        return rec;
    }

    private static string[] Split(string s) => s.Length == 0 ? [] : s.Split(',');
}
