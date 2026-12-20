using System.Globalization;
using OmlCli.Cli;
using OmlCli.Evolve;

namespace OmlCli.Memory;

// Explicit confirmations and archive flags belong to a single revision. A repaired
// WAL may reuse a sequence number. Never apply its previous occupant's state.
static class MemoryRetention
{
    internal sealed record Entry(string Revision, int Confirmed = 0, DateTime? Last = null, bool Archived = false);
    static string FileOf(MemStore store) => Path.Combine(store.Dir, "retention.v1");

    internal static Dictionary<int, Entry> Read(MemStore store)
    {
        var rows = MemorySidecar.Read<Dictionary<int, Entry>>(FileOf(store));
        foreach (var (seq, row) in rows)
            if (seq < 0 || row is null || string.IsNullOrWhiteSpace(row.Revision)
                || row.Confirmed is < 0 or > ushort.MaxValue || (row.Confirmed == 0) != (row.Last is null)
                || row.Last is { } at && (at.Kind != DateTimeKind.Utc || at.Ticks % TimeSpan.TicksPerHour != 0))
                throw MemorySidecar.Damaged(FileOf(store));
        return rows;
    }

    internal static void Save(MemStore store, Dictionary<int, Entry> rows) =>
        MemorySidecar.Save(FileOf(store), rows);

    static bool Matches(MemStore store, int seq, Entry row) =>
        store.ReadAt(seq) is { } r && store.Revision(r) == row.Revision;

    internal static HashSet<int> Archived(MemStore store)
    {
        if (!File.Exists(FileOf(store))) return [];
        return Read(store).Where(x => x.Value.Archived && Matches(store, x.Key, x.Value))
            .Select(x => x.Key).ToHashSet();
    }

    internal static object? Doctor(MemStore store)
    {
        if (!File.Exists(FileOf(store))) return null;
        try
        {
            var rows = Read(store);
            var replaced = store.Scan().Records.Where(r => r.Sup >= 0).Select(r => r.Sup).ToHashSet();
            var now = DateTime.UtcNow;
            bool Current(int id, Entry entry) => !replaced.Contains(id) && store.ReadAt(id) is { } r
                && r.Kind != MemoryFormat.Retract && !(r.From > now || r.Until <= now)
                && store.Revision(r) == entry.Revision;
            var current = rows.Where(x => Current(x.Key, x.Value)).ToArray();
            return new
            {
                entries = rows.Count,
                archived = current.Count(x => x.Value.Archived),
                stale = rows.Count - current.Length
            };
        }
        catch (CommandException e) { return new { error = e.Message }; }
    }

    internal static bool Temporary(MemRecord r) => r.Kind == "log" && r.Src == "agent" && r.Sup < 0
        && r.Tags is ["ephemeral"] && r.Elements.Length == 0 && r.Why.Length == 0
        && r.From is null && r.Until is null;

    internal static string? Protection(MemRecord r, Entry row, Evidence.Use? use, HashSet<int> linked)
    {
        if (row.Archived) return "archived";
        if (linked.Contains(r.Seq)) return "linked";
        if (!Temporary(r)) return "protected";
        var cutoff = new DateTime(Math.Max(TimeSpan.TicksPerHour, Evidence.Now.Ticks - 90 * TimeSpan.TicksPerDay), DateTimeKind.Utc);
        if (!DateTime.TryParse(r.Ts, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var created)
            || created >= cutoff) return "recent";
        if (row.Last >= cutoff.AddHours(-1) || use?.LastRecalled >= cutoff) return "recent use";
        return null;
    }

    // A successful session and a confirmation may be the same event. Without
    // matching event IDs, only confirmations beyond inferred successes add weight.
    internal static double Factor(Entry row, Evidence.Use? use)
    {
        var extra = row.Confirmed - (use?.Helped ?? 0);
        if (extra <= 0 || row.Last is not { } last || row.Archived) return 1;
        var days = Math.Max(0, (Evidence.Now - last).TotalDays);
        return 1 + (extra == 1 ? .03 : .05) * Math.Pow(.5, days / 30);
    }

    internal static Dictionary<int, double> Adaptive(MemStore store, IEnumerable<MemRecord> hits,
        Dictionary<int, Evidence.Use> use)
    {
        var rows = Read(store);
        if (rows.Count == 0) return [];
        var linked = MemoryLinks.LinkedIds(store);
        var result = new Dictionary<int, double>();
        foreach (var r in hits)
            if (Temporary(r) && !linked.Contains(r.Seq) && rows.TryGetValue(r.Seq, out var row)
                && store.Revision(r) == row.Revision)
                result[r.Seq] = Factor(row, use.GetValueOrDefault(r.Seq));
        return result;
    }
}
