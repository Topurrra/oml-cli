using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OmlCli.Evolve;
using OmlCli.Shared;

namespace OmlCli.Memory;

// What the usage log says about the records, without reading the log whole on every `oml memory recall` / `list`.
//
// The log grows with use (20 MB, then one older file), and the answer only changes at its end: a recall is judged by
// the next work commands of its session, within 30 minutes. So a small cache next to the log (<log>.memuse) keeps the
// counts of every recall that is settled (older than 30 minutes before the log's last line) and the byte offset where
// the unsettled lines start. A call reads only the lines from that offset, adds their counts to the cached ones, and
// moves the cache forward when something settled. The cache is a pure copy of the log: it is rebuilt from the log when
// it is missing, damaged, of another version, or when the log was replaced (rotated, truncated, another head line).
// Nothing in it is a secret: ids, counts, times and hashed project keys.
//
// Counts are kept per project: a recall line holds a hash of the project folder ("proj"), and a record's use in project
// A is not counted in project B. Lines written before that (no "proj") count in every project, as they did.
static class MemoryUsage
{
    const int Version = 1;

    // The use per record id for this project, the time of the log's first line, and how the answer was found (for
    // tests).
    internal static (Dictionary<int, Evidence.Use> Use, DateTime? LogStart, string How) Of(string projectFolder)
    {
        var files = Evidence.DefaultFiles();
        if (files.Count == 0) return ([], null, "no log");
        var log = files[^1];
        var key = UsageLog.ProjectKey(projectFolder);
        var older = files.Count > 1 ? files[0] : null;
        try { return Compute(log, older, key); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ([], null, "unreadable"); }
    }

    static string CachePath(string log) => log + ".memuse";

    sealed class Cache
    {
        public string Head = "";
        public long Offset;
        public DateTime? LogStart;
        public Dictionary<string, Dictionary<int, Evidence.Use>> Settled = new(StringComparer.Ordinal);
    }

    static (Dictionary<int, Evidence.Use>, DateTime?, string) Compute(string log, string? older, string key)
    {
        var head = ReadHead(log, out var fileLength);
        var cache = head is null ? null : LoadCache(log, head, fileLength);
        var how = cache is null ? "rebuilt" : "incremental";
        var from = cache?.Offset ?? 0;
        var offsetRows = new List<(UsageLog.Row Row, long Offset)>();
        if (cache is null && older is not null && File.Exists(older))
            foreach (var r in UsageLog.Read(older)) if (r.Cmd != "batch") offsetRows.Add((r, -1));
        foreach (var (row, offset) in Lines(ReadFrom(log, from), from)) if (row.Cmd != "batch")
            offsetRows.Add((row, offset));
        cache ??= new Cache { Head = head ?? "" };
        // Time order, as Evidence.Load does (a stable sort: lines of one moment keep the order of the file).
        var ordered = offsetRows.OrderBy(x => x.Row.Ts).ToList();
        var rows = UsageLog.Sessions(ordered.Select(x => x.Row).ToList());
        if (rows.Count == 0)
            return (Evidence.Merge(Bucket(cache.Settled, ""), Bucket(cache.Settled, key)), cache.LogStart, how);
        cache.LogStart ??= rows[0].Ts;
        string Proj(UsageLog.Row r) => r.Proj ?? "";
        var total = Merge(cache.Settled, Evidence.UsefulnessBy(rows, Proj));
        var result = (Evidence.Merge(Bucket(total, ""), Bucket(total, key)), cache.LogStart, how);

        // Move the cache forward: everything older than 30 minutes before the last line is settled.
        if (head is null) return result;
        var cut = rows[^1].Ts - UsageLog.SessionGap;
        var firstOpen = ordered.FindIndex(x => x.Row.Ts >= cut);
        if (firstOpen < 0 || ordered[firstOpen].Offset < 0) return result;
        var newOffset = ordered[firstOpen].Offset;
        if (how == "incremental" && newOffset == cache.Offset) return result;
        cache.Settled = Merge(cache.Settled, Evidence.UsefulnessBy(rows, Proj, before: cut));
        cache.Offset = newOffset;
        SaveCache(log, cache);
        return result;
    }

    static Dictionary<int,
        Evidence.Use>? Bucket(Dictionary<string, Dictionary<int, Evidence.Use>> all, string key) =>
        all.GetValueOrDefault(key);

    static Dictionary<string, Dictionary<int,
        Evidence.Use>> Merge(Dictionary<string, Dictionary<int, Evidence.Use>> a, Dictionary<string, Dictionary<int,
            Evidence.Use>> b)
    {
        var sum = new Dictionary<string, Dictionary<int, Evidence.Use>>(StringComparer.Ordinal);
        foreach (var k in a.Keys.Concat(b.Keys).Distinct(StringComparer.Ordinal))
            sum[k] = Evidence.Merge(a.GetValueOrDefault(k), b.GetValueOrDefault(k));
        return sum;
    }

    // The log's bytes from `from` to its end (at least `from` bytes long when it still is; empty when it got shorter).
    static byte[] ReadFrom(string file, long from)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        if (length <= from) return [];
        var all = new byte[length - from];
        stream.Seek(from, SeekOrigin.Begin);
        stream.ReadExactly(all);
        return all;
    }

    // The complete lines of bytes read from file offset `from`, each with the offset where it starts (a last line
    // without its newline is still being written: left for the next call).
    static IEnumerable<(UsageLog.Row Row, long Offset)> Lines(byte[] bytes, long from)
    {
        var start = 0;
        while (start < bytes.Length)
        {
            var end = Array.IndexOf(bytes, (byte)'\n', start);
            if (end < 0) yield break;
            var text = Encoding.UTF8.GetString(bytes, start, end - start).TrimEnd('\r');
            if (text.Length > 0 && UsageLog.ParseLine(text, 0) is { } row) yield return (row, from + start);
            start = end + 1;
        }
    }

    // A hash of the first line: another one means the file is not the one the cache was made from. Null while that line
    // is unfinished. Also gives the file's length.
    static string? ReadHead(string file, out long length)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        length = stream.Length;
        var buffer = new byte[8192];
        var n = stream.Read(buffer, 0, buffer.Length);
        var end = Array.IndexOf(buffer, (byte)'\n', 0, n);
        return end < 0 ? null : Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, end))).ToLowerInvariant();
    }

    static Cache? LoadCache(string log, string head, long logLength)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(CachePath(log))) is not JsonObject o
                || o["v"]?.GetValue<int>() != Version || o["head"]?.GetValue<string>() != head) return null;
            var offset = o["offset"]?.GetValue<long>() ?? -1;
            if (offset < 0 || offset > logLength) return null;
            var cache = new Cache { Head = head, Offset = offset };
            if (o["start"]?.GetValue<string>() is { } s)
                cache.LogStart =
                DateTime.Parse(s, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
            foreach (var (bucket, ids) in (JsonObject)o["use"]!)
            {
                var use = new Dictionary<int, Evidence.Use>();
                foreach (var (id, v) in (JsonObject)ids!)
                {
                    var a = (JsonArray)v!;
                    use[int.Parse(id, CultureInfo.InvariantCulture)] =
                        new Evidence.Use(a[0]!.GetValue<int>(), a[1]!.GetValue<int>(), a[2]!.GetValue<int>(),
                            new DateTime(a[3]!.GetValue<long>(), DateTimeKind.Utc));
                }
                cache.Settled[bucket] = use;
            }
            return cache;
        }
        catch (Exception e)
            when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                or InvalidOperationException
            or InvalidCastException or NullReferenceException or FormatException or ArgumentException
                or OverflowException or IndexOutOfRangeException or KeyNotFoundException)
        {
            return null;   // missing or damaged: rebuilt from the log
        }
    }

    // Written whole to a file of its own and moved over the old one, so a reader never sees half of it, and two writers
    // (two commands at once) leave one complete copy: both hold the same facts. A cache that cannot be written is
    // skipped.
    static void SaveCache(string log, Cache cache)
    {
        var temp = CachePath(log) + "." + Environment.ProcessId + ".tmp";
        try
        {
            var use = new JsonObject();
            foreach (var (bucket, ids) in cache.Settled)
            {
                var o = new JsonObject();
                foreach (var (id, u) in ids) o[id.ToString(CultureInfo.InvariantCulture)] =
                    new JsonArray(u.Recalled, u.Helped, u.Failed, u.LastRecalled.Ticks);
                use[bucket] = o;
            }
            var root = new JsonObject
            {
                ["v"] = Version,
                ["head"] = cache.Head,
                ["offset"] = cache.Offset,
                ["start"] = cache.LogStart?.ToString("o", CultureInfo.InvariantCulture),
                ["use"] = use,
            };
            File.WriteAllText(temp, root.ToJsonString());
            File.Move(temp, CachePath(log), overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            BestEffort.DeleteFile(temp);
        }
    }
}
