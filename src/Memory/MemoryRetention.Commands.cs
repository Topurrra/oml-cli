using OmlCli.Cli;
using OmlCli.Evolve;

namespace OmlCli.Memory;

static partial class MemoryCommand
{
    static int Retention(string verb, string[] args)
    {
        if (verb == "retention")
        {
            var preview = Parse(args, ["--dir", "--module", "--top"], ["--archived"]);
            if (preview.Words.Count != 0) throw new CommandException("Use --module or --archived to filter retention.", 2);
            var (folder, module) = Where(preview);
            var limit = ParseTop(preview, MaxTop, MaxTop);
            Print(ReviewRetention(OpenStore(folder), module, limit, preview.Has("--archived")));
            return 0;
        }
        var change = verb is "archive" or "restore";
        var o = Parse(args, change ? ["--dir", "--revision", "--why"] : ["--dir", "--revision"], []);
        if (o.Words.Count != 1) throw new CommandException("Give one record id.", 2);
        var id = ParseId(o.Words[0]);
        var revision = o.Get("--revision");
        var reason = MemoryFormat.Sanitize(o.Get("--why") ?? "");
        if (change && (reason.Length == 0 || MemoryFormat.Bytes(reason) > MemoryFormat.WhyMax))
            throw new CommandException("Give a short reason with --why (up to 200 UTF-8 bytes).", 2);
        if (change) CheckFields("", reason, null, [], [], "");
        var store = OpenStore(Where(o).Folder);
        object Run()
        {
            var r = store.RequireCurrent(id, revision ?? (verb == "usage" ? store.Revision(Need(store, id)) : null));
            var rows = MemoryRetention.Read(store);
            var row = EntryFor(store, r, rows);
            var (uses, _, how) = MemoryUsage.Of(store.Folder);
            var use = uses.GetValueOrDefault(id);
            var linked = MemoryLinks.LinkedIds(store);
            var updated = row;
            switch (verb)
            {
                case "confirm":
                    if (row.Archived) throw new CommandException("Restore this record before confirming use.", 2);
                    var now = Evidence.Now;
                    var hour = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc);
                    if (row.Last is null || hour > row.Last)
                        updated = row with { Last = hour, Confirmed = Math.Min(ushort.MaxValue, row.Confirmed + 1) };
                    break;
                case "archive":
                    var protection = MemoryRetention.Protection(r, row, use, linked);
                    if (protection is not null || how == "unreadable")
                        throw new CommandException($"Cannot archive #{id}: {protection ?? "unreadable usage log"}.", 2);
                    updated = row with { Archived = true };
                    break;
                case "restore":
                    if (!row.Archived) throw new CommandException($"#{id} is not archived.", 2);
                    updated = row with { Archived = false };
                    break;
            }
            if (updated != row)
            {
                if (updated is { Confirmed: 0, Archived: false }) rows.Remove(id);
                else rows[id] = updated;
                MemoryRetention.Save(store, rows);
            }
            return new
            {
                id,
                revision = row.Revision,
                changed = updated != row,
                archived = updated.Archived,
                confirmed = updated.Confirmed,
                lastConfirmed = updated.Last,
                recalled = use?.Recalled ?? 0,
                inferredHelped = use?.Helped ?? 0,
                failed = use?.Failed ?? 0,
                lastRecalled = use?.LastRecalled,
                helped = Math.Max(updated.Confirmed, use?.Helped ?? 0),
                adaptiveFactor = MemoryRetention.Temporary(r) && !linked.Contains(id)
                    ? MemoryRetention.Factor(updated, use) : 1,
                why = change ? M(reason) : null
            };
        }
        Print(verb == "usage" ? Run() : store.WithWriteLock(Run));
        return 0;
    }

    static MemoryRetention.Entry EntryFor(MemStore store, MemRecord r, Dictionary<int, MemoryRetention.Entry> rows)
    {
        var revision = store.Revision(r);
        return rows.TryGetValue(r.Seq, out var row) && row.Revision == revision ? row : new(revision);
    }

    static object ReviewRetention(MemStore store, string? module, int top, bool archived)
    {
        var rows = MemoryRetention.Read(store);
        var (uses, _, how) = MemoryUsage.Of(store.Folder);
        var linked = MemoryLinks.LinkedIds(store);
        var state = store.Load(useIndex: false);
        var pool = archived
            ? rows.Where(x => x.Value.Archived && !state.Replaced.ContainsKey(x.Key))
                .Select(x => store.ReadAt(x.Key)).OfType<MemRecord>()
            : state.LiveNow();
        var items = new List<object>(top);
        int total = 0, eligible = 0;
        foreach (var r in pool.OrderByDescending(x => x.Seq))
        {
            if (module is not null && !module.Equals(r.Module, StringComparison.OrdinalIgnoreCase)) continue;
            var row = EntryFor(store, r, rows);
            if (row.Archived != archived) continue;
            var use = uses.GetValueOrDefault(r.Seq);
            var reason = MemoryRetention.Protection(r, row, use, linked)
                ?? (how == "unreadable" ? "unreadable usage log" : null);
            total++;
            if (reason is null) eligible++;
            if (items.Count == top && (reason is not null || eligible > top)) continue;
            var item = new
            {
                id = r.Seq,
                revision = row.Revision,
                module = M(r.Module),
                kind = r.Kind,
                eligible = reason is null,
                reason,
                lastRecalled = use?.LastRecalled,
                lastConfirmed = row.Last
            };
            if (items.Count == top) items.RemoveAt(top - 1);
            if (reason is null) items.Insert(eligible - 1, item);
            else items.Add(item);
        }
        return new { archived, total, eligible, items };
    }
}
