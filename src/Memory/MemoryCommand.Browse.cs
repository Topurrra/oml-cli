using System.Text;
using OmlCli.Cli;
using OmlCli.Evolve;


namespace OmlCli.Memory;

static partial class MemoryCommand
{
    static string Status(MemRecord r, MemState s)
    {
        if (s.Replaced.TryGetValue(r.Seq, out var by)) return by.ByKind == MemoryFormat.Retract ? "retracted"
            : "superseded";
        if (r.Kind == MemoryFormat.Retract) return "retraction";
        if (s.Archived.Contains(r.Seq)) return "archived";
        var now = DateTime.UtcNow;
        return r.From is { } f && f > now ? "not yet valid" : r.Until is { } u && u <= now ? "expired" : "live";
    }

    static int List(string[] args)
    {
        var o = Parse(args, ["--module", "--kind", "--top", "--dir"], ["--all"]);
        var (folder, module) = Where(o);
        var kind = CheckKind(o);
        var top = ParseTop(o, int.MaxValue, MaxList);   // no --top: every record
        var store = OpenStore(folder);
        var result = new Dictionary<string, object?> { ["notice"] = Notice };
        List<MemRecord> pool;
        MemState state;
        if (o.Has("--all"))
        {
            var (records, problems, total, _) = store.Scan();
            state = new MemState
            {
                Total = total,
                Bad = problems.Count,
                FirstBad = problems.Count > 0 ? problems[0].Id
                : -1
            };
            state.Archived = MemoryRetention.Archived(store);
            foreach (var r in records) if (r.Sup >= 0) state.Replaced[r.Sup] = (r.Seq, r.Kind);
            pool = Filtered(records, module, kind);
        }
        else
        {
            state = store.Load(useIndex: true);
            pool = Filtered(state.LiveNow(), module, kind);
        }
        var shown = pool.OrderByDescending(r => r.Seq).Take(top).ToList();
        result["total"] = pool.Count;
        // From the usage log: how often recall returned the record and how the next commands went, and stale records.
        var (use, logStart) = Usage(folder);
        object? Use(MemRecord r) => use.GetValueOrDefault(r.Seq) is { } u
            ? new
            {
                recalled = u.Recalled,
                helped = u.Helped,
                failed = u.Failed,
                neverHelped = u.Recalled >= 5
                && u.Helped == 0 ? true : (bool?)null
            } : null;
        bool? IsStale(MemRecord r) => Evidence.Stale(r, use.GetValueOrDefault(r.Seq), logStart, Evidence.Now) ? true
            : null;
        result["records"] = shown.Select(r => o.Has("--all")
            ? (object)new
            {
                id = r.Seq,
                kind = r.Kind,
                module = Opt(M(r.Module)),
                date = MemStore.Date(r.Ts),
                status = Status(r, state),
                text = MemorySecrets.Mask(r.Text),
                use = Use(r),
                stale = IsStale(r)
            }
            : new
            {
                id = r.Seq,
                kind = r.Kind,
                module = Opt(M(r.Module)),
                date = MemStore.Date(r.Ts),
                status = (string?)null,
                text = MemorySecrets.Mask(r.Text),
                use = Use(r),
                stale = IsStale(r)
            }).ToArray();
        if (pool.Count > shown.Count)
            result["hint"] =
            $"{pool.Count - shown.Count} more. Use --top N, or --module and --kind to narrow the list.";
        if (TamperWarning(state) is { } warning) result["warning"] = warning;
        Print(result);
        return 0;
    }

    static int Show(string[] args)
    {
        var o = Parse(args, ["--dir", "--module"], []);
        if (o.Words.Count != 1) throw new CommandException("Give one record id.", 2, "Usage: oml memory show <id>");
        var (folder, module) = Where(o);
        var store = OpenStore(folder);
        var id = ParseId(o.Words[0]);
        var r = ScopedRecord(store, id, module);
        var state = store.Load(useIndex: true);
        var intact = store.IsIntact(id);
        Print(new
        {
            notice = Notice,
            id = r.Seq,
            logicalId = store.LogicalId(r),
            revision = store.Revision(r),
            status = Status(r, state),
            kind = r.Kind,
            module = Opt(M(r.Module)),
            elements = MA(r.Elements),
            tags = MA(r.Tags),
            text = MemorySecrets.Mask(r.Text),
            why = Opt(MemorySecrets.Mask(r.Why)),
            conf = r.Conf,
            src = M(r.Src),
            method = M(r.Method),
            ts = r.Ts,
            validFrom = r.From is { } f ? MemoryFormat.Iso(f) : null,
            validUntil = r.Until is { } u ? MemoryFormat.Iso(u) : null,
            replaces = r.Sup >= 0 ? r.Sup : (int?)null,
            replacedBy = state.Replaced.TryGetValue(id, out var by) ? by.By : (int?)null,
            warning = intact ? null
                : "The hash of this record does not match the chain: it was changed outside oml. Run: oml memory doctor",
        });
        return 0;
    }

    static MemRecord ScopedRecord(MemStore store, int id, string? module)
    {
        var r = Need(store, id);
        if (module is not null && !module.Equals(r.Module, StringComparison.OrdinalIgnoreCase))
            throw new CommandException($"Record {id} does not belong to the requested module.", 1);
        return r;
    }

    static int History(string[] args)
    {
        var o = Parse(args, ["--dir", "--module", "--top"], []);
        if (o.Words.Count != 1) throw new CommandException("Give one record id.", 2, "Usage: oml memory history <id>");
        var (folder, module) = Where(o);
        var store = OpenStore(folder);
        var id = ParseId(o.Words[0]);
        var start = ScopedRecord(store, id, module);
        var limit = ParseTop(o, MaxTop, MaxList);
        var state = store.Load(useIndex: true);
        var root = store.LogicalId(start);
        var latest = start;
        while (state.Replaced.TryGetValue(latest.Seq, out var next))
        {
            if (next.By <= latest.Seq || latest.Kind == MemoryFormat.Retract)
                throw new CommandException("Invalid memory history. Run 'oml memory doctor'.", 1);
            latest = Need(store, next.By);
        }
        var chain = new List<MemRecord>();
        var truncated = false;
        for (var cur = latest; ; cur = Need(store, cur.Sup))
        {
            if (module is null || module.Equals(cur.Module, StringComparison.OrdinalIgnoreCase))
            {
                if (chain.Count == limit) { truncated = true; break; }
                chain.Add(cur);
            }
            if (cur.Sup < 0) break;
        }
        chain.Reverse();
        Print(new
        {
            notice = Notice,
            id,
            logicalId = root,
            truncated,
            history = chain.Select(r =>
                new
                {
                    id = r.Seq,
                    revision = store.Revision(r),
                    kind = r.Kind,
                    date = MemStore.Date(r.Ts),
                    status = Status(r, state),
                    text = MemorySecrets.Mask(r.Text)
                }).ToArray(),
        });
        return 0;
    }

    static int Retract(string[] args)
    {
        var o = Parse(args, ["--why", "--dir", "--module", "--src", "--revision"], []);
        if (o.Words.Count != 1)
            throw new CommandException("Give one record id.", 2, "Usage: oml memory retract <id> --why \"<reason>\"");
        var why = MemoryFormat.Sanitize(o.Get("--why") ?? "");
        if (why.Length == 0)
            throw new CommandException("--why is required: say why the record is no longer true.", 2,
                "Usage: oml memory retract <id> --why \"<reason>\"");
        var src = MemoryFormat.Sanitize(o.Get("--src") ?? "agent").Replace(" ", "-").Replace(",", "-");
        try
        {
            var size = MemoryFormat.Bytes(why);
            if (size > MemoryFormat.TextMax)
                throw new CommandException($"--why is {size} bytes; the limit is {MemoryFormat.TextMax}.", 2);
            var srcSize = MemoryFormat.Bytes(src);
            if (srcSize > MemoryFormat.SrcMax)
                throw new CommandException(
                    $"--src is {srcSize} bytes; the limit is {MemoryFormat.SrcMax}. Use a short agent name.", 2);
        }
        catch (EncoderFallbackException)
        {
            throw new CommandException(
                "--why or --src holds a character that cannot be stored (an unpaired surrogate).", 2);
        }
        if (MemorySecrets.Find(why) is { } secret)
            throw new CommandException(
                $"--why holds what looks like a secret ({secret}). Nothing was written. Do not store keys or tokens.",
                2);
        var (folder, module) = Where(o);
        var id = ParseId(o.Words[0]);
        var store = OpenStore(folder);
        var target = store.WithWriteLock(() => ScopedRecord(store, id, module));
        if (o.Get("--revision") is { } revision) store.RequireCurrent(id, revision);
        if (target.Kind == MemoryFormat.Retract) throw new CommandException($"Record {id} is a retraction already.", 1);
        var state = store.Load(useIndex: true);
        if (state.Archived.Contains(id))
            throw new CommandException($"Restore archived record {id} before retracting it.", 1);
        if (state.Replaced.TryGetValue(id, out var by))
            throw new CommandException(
                $"Record {id} is already {(by.ByKind == MemoryFormat.Retract ? "retracted" : "superseded")} by record {by.By}.",
                1, $"See: oml memory history {id}");
        var record = store.Retract(id, why, src, out var repaired);
        Print(new { id = record.Seq, retracted = id, text = why, repaired = Repaired(repaired) });
        return 0;
    }

    // The record with this number; or why it is not shown: it failed its check (it was changed outside oml), or there
    // is none.
    static MemRecord Need(MemStore store, int id) =>
        store.ReadAt(id) ?? throw (store.Scan().Problems.FirstOrDefault(p => p.Id == id) is { } problem
            ? new CommandException($"Record {id} failed its check and is not shown: {problem.What}.", 1,
                "Run: oml memory doctor")
            : new CommandException($"No record {id}. The store has {store.Count} records.", 1,
                "List them with: oml memory list --all"));
}
