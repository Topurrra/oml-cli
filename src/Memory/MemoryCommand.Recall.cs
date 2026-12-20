using OmlCli.Cli;
using OmlCli.Docs;
using OmlCli.Evolve;
using OmlCli.Shared.Search;


namespace OmlCli.Memory;

static partial class MemoryCommand
{
    internal static List<MemRecord> Filtered(IEnumerable<MemRecord> live, string? module, string? kind) =>
        live.Where(r =>
            (module is null || r.Module.Length == 0
                || string.Equals(r.Module, module, StringComparison.OrdinalIgnoreCase)) && (kind is null
                || r.Kind == kind)).ToList();

    static string? CheckKind(ParsedOptions o)
    {
        var kind = o.Get("--kind")?.ToLowerInvariant();
        if (kind is not null && !MemoryFormat.Kinds.Contains(kind))
            throw new CommandException($"--kind must be one of: {string.Join(", ", MemoryFormat.Kinds)}.", 2);
        return kind;
    }

    static object Brief(MemRecord r, bool withWhy = true) => new
    {
        id = r.Seq,
        kind = r.Kind,
        module = Opt(M(r.Module)),
        elements = MA(r.Elements),
        date = MemStore.Date(r.Ts),
        text = MemorySecrets.Mask(r.Text),
        why = withWhy ? Opt(MemorySecrets.Mask(r.Why)) : null,
    };

    static string? TamperWarning(MemState s) => s.Bad == 0 ? null
        : $"{s.Bad} record(s) failed the hash check and are not shown (the first is #{s.FirstBad}). memory.log was changed outside oml. Run: oml memory doctor";

    // The ranked records for a question, from the engine's persistent index (BM25F over text, module, elements, kind
    // and tags, then the entity graph, recency and confidence; an older record that a newer one contradicts is folded
    // into `overrides`). The live records of the module (and the repo-wide ones) are searched. Shared with `oml memory
    // bench`.
    internal static (List<(MemRecord Record, double Score)> Hits, bool Weak, int Searched, Dictionary<int,
        int[]> Overrides) RecallRaw(MemStore store, MemState state, string? module, string? kind, string query, int top)
    {
        var (hits, weak, searched, _, overrides) = RecallScored(store, state, module, kind, query, top);
        return (hits, weak, searched, overrides);
    }

    // The same, with the coverage of the best hit (the share of the question's words it holds), for `bench --quality`.
    internal static (List<(MemRecord Record, double Score)> Hits, bool Weak, int Searched, double Coverage,
        Dictionary<int, int[]> Overrides) RecallScored(MemStore store, MemState state, string? module, string? kind,
        string query, int top)
    {
        var pool = Filtered(state.LiveNow(), module, kind);
        var none = new Dictionary<int, int[]>();
        if (pool.Count == 0) return ([], false, 0, 0, none);
        var result = store.Use(e => e.RecallFiltered(query, module, kind, Math.Clamp(top, 1, MaxTop), false, state.Archived));
        var hits = result.Hits.Select(h => (MemStore.Of(h.Record), h.Score)).ToList();
        var overrides = result.Hits.Where(h => h.Overrides.Length > 0)
            .ToDictionary(h => h.Record.Seq, h => h.Overrides);
        var coverage = 0.0;
        if (hits.Count > 0)
        {
            // The share of the question's own words that the best hit holds (text, module, elements, kind, tags,
            // reason).
            var own = SearchText.Terms(query).ToHashSet(StringComparer.Ordinal);
            var best = hits[0].Item1;
            var held = SearchText.Terms(
                string.Join(' ',
                    new[] { best.Text, best.Why, best.Module, best.Kind }.Concat(best.Elements).Concat(best.Tags)))
                    .ToHashSet(StringComparer.Ordinal);
            coverage = own.Count == 0 ? 0 : own.Count(held.Contains) / (double)own.Count;
        }
        return (hits, result.Weak, pool.Count, coverage, overrides);
    }

    // The search options of the ephemeral indexes (dream's pairs, the benchmark): those of `oml doc --search` with the
    // OutSystems pack, words only.
    internal static readonly OmlSearch.Models.SearchOptions RecallOptions =
        new() { DomainPack = OmlSearch.Adapters.OutSystems.OutSystemsDomainPack.Instance, ParseOperators = false };

    // What the usage log says about the records: use per id, and the time of its first line. Empty without a log.
    // Counted per project (the folder of the store) and read from the log's cache, not the whole log (MemoryUsage).
    static (Dictionary<int, Evidence.Use> Use, DateTime? LogStart) Usage(string folder)
    {
        var (use, logStart, _) = MemoryUsage.Of(folder);
        return (use, logStart);
    }

    // Two records about the same scope: the same module, or one of them repo-wide.
    static bool SameScope(MemRecord a, MemRecord b) => a.Module.Length == 0 || b.Module.Length == 0
        || string.Equals(a.Module, b.Module, StringComparison.OrdinalIgnoreCase);

    // The search hits, ranked again with what the log says: the score times the record's usefulness factor, stale
    // records left out, and of two live records that contradict each other only the newer one (the older one is named
    // in `overrides`). Nothing is written: the old record stays live until someone retracts it.
    internal static (List<(MemRecord Record, double Score, int[] Overrides)> Hits,
        int Stale) Learned(List<(MemRecord Record, double Score)> hits,
        Dictionary<int, Evidence.Use> use, DateTime? logStart, bool includeStale, int top, Dictionary<int,
            int[]>? folded = null)
    {
        var now = Evidence.Now;
        var stale = 0;
        var ranked = new List<(MemRecord Record, double Score)>();
        foreach (var (record, score) in hits)
        {
            var u = use.GetValueOrDefault(record.Seq);
            if (!includeStale && Evidence.Stale(record, u, logStart, now)) { stale++; continue; }
            ranked.Add((record, score * Evidence.Factor(u)));
        }
        var kept = new List<(MemRecord Record, double Score, List<int> Overrides)>();
        foreach (var h in ranked.OrderByDescending(x => x.Record.Seq))
        {
            var newer = kept.FirstOrDefault(k => SameScope(k.Record, h.Record)
                && OmlMemory.Contradiction.LexicalContradictionDetector.Instance.WindowsOverlap(k.Record.From,
                    k.Record.Until, h.Record.From, h.Record.Until)
                && OmlMemory.Contradiction.LexicalContradictionDetector.Instance.Classify(k.Record.Text, h.Record.Text)
                    == OmlMemory.Contradiction.ContradictionRelation.Contradiction);
            if (newer.Record is not null) { newer.Overrides.Add(h.Record.Seq); continue; }
            kept.Add((h.Record, h.Score, folded is not null && folded.TryGetValue(h.Record.Seq, out var already)
                ? [.. already] : []));
        }
        return (kept.OrderByDescending(k => k.Score).ThenByDescending(k => k.Record.Seq).Take(top)
            .Select(k => (k.Record, k.Score, k.Overrides.ToArray())).ToList(), stale);
    }

    static int Recall(string[] args)
    {
        var o = Parse(args, ["--module", "--kind", "--top", "--dir", "--intent"],
            ["--no-index", "--include-stale", "--exact-module", "--adaptive", "--explain"]);
        var query = o.Text;
        if (query.Length == 0)
            throw new CommandException("Give the question in words.", 2,
                "Usage: oml memory recall \"<question>\" [--module <Name>] [--top N]");
        var (folder, module) = Where(o);
        var exact = o.Has("--exact-module");
        if (exact && string.IsNullOrWhiteSpace(module))
            throw new CommandException("--exact-module requires --module <Name>.", 2);
        var intent = o.Get("--intent")?.Trim().ToLowerInvariant();
        if (intent is not (null or "auto" or "general" or "why" or "when" or "entity"))
            throw new CommandException("--intent must be auto, general, why, when or entity.", 2);
        var kind = CheckKind(o);
        var top = ParseTop(o, DefaultTop, MaxTop);
        var store = OpenStore(folder);
        // No scan of the whole file here: the engine verifies the file when it opens (a snapshot is trusted only when
        // the file is as the engine sealed it; any other change is read whole and every record that fails its check is
        // dropped), and it returns only records it holds as intact, the count of those that failed, and the live traps
        // of the module. A wider pool than asked, so usefulness and newer records can change the order.
        var wide = Math.Min(top * 3, MaxTop);
        var archived = MemoryRetention.Archived(store);
        var engineResult = store.Use(e => e.RecallFiltered(query, module, kind, wide, exact, archived));
        bool Visible(int seq, string scope) => (!exact || scope.Length != 0) && !archived.Contains(seq);
        var raw = engineResult.Hits.Select(h => (MemStore.Of(h.Record), h.Score)).ToList();
        var folded = engineResult.Hits.Where(h => h.Overrides.Length > 0)
            .ToDictionary(h => h.Record.Seq, h => h.Overrides);
        var weak = engineResult.Weak;
        var searched = engineResult.TotalSearched;
        UsageLog.ProjectFolder = folder;   // the recall's log line says which project it served
        var (use, logStart) = Usage(folder);
        var includeStale = o.Has("--include-stale");
        var (hits, stale) = Learned(raw, use, logStart, includeStale, wide, folded);
        var result = new Dictionary<string,
            object?>
        { ["notice"] = Notice, ["query"] = query, ["searched"] = searched };
        if (module is not null) result["module"] = module;
        if (exact) result["exactModule"] = true;
        if (intent is not null || o.Has("--adaptive") || o.Has("--explain"))
            RankRecall(store, query, intent, o.Has("--adaptive"), o.Has("--explain"), hits, raw,
                top, ref weak, result, use);
        if (hits.Count > top) hits.RemoveRange(top, hits.Count - top);
        result["hits"] = hits.Select(h => h.Overrides.Length == 0 ? Brief(h.Record) : (object)new
        {
            id = h.Record.Seq,
            kind = h.Record.Kind,
            module = Opt(M(h.Record.Module)),
            elements = MA(h.Record.Elements),
            date = MemStore.Date(h.Record.Ts),
            text = MemorySecrets.Mask(h.Record.Text),
            why = Opt(MemorySecrets.Mask(h.Record.Why)),
            overrides = h.Overrides,
        }).ToArray();
        // Known traps come back on every recall, even when the question does not match them: the newest few of the
        // module.
        if (kind is null or "trap")
        {
            var shown = hits.Select(h => h.Record.Seq).Concat(hits.SelectMany(h => h.Overrides)).ToHashSet();
            bool Fresh(MemRecord t) => Visible(t.Seq, t.Module) && !shown.Contains(t.Seq)
                && (includeStale || !Evidence.Stale(t, use.GetValueOrDefault(t.Seq), logStart, Evidence.Now));
            // The engine's newest live traps of the module, as oml's. When some of them are stale, older ones may take
            // their place: only then are all the live traps of the module read.
            var traps = engineResult.Traps.Select(MemStore.Of).Where(Fresh).Take(TrapsShown).ToList();
            if ((traps.Count < TrapsShown && engineResult.Traps.Count >= TrapsShown)
                || engineResult.Hits.Any(h => h.Record.Kind == "trap" && !shown.Contains(h.Record.Seq)))
                traps = store.Use(e => e.List(module, "trap", false, int.MaxValue)).Select(x => MemStore.Of(x.Record))
                    .Where(Fresh).OrderByDescending(t => t.Seq).Take(TrapsShown).ToList();
            if (traps.Count > 0) result["traps"] = traps.Select(t => Brief(t)).ToArray();
        }
        result["write"] = Write;
        if (stale > 0) result["stale"] = stale;
        if (hits.Any(h => h.Overrides.Length > 0))
            result["overrides"] =
                $"A newer record contradicts an older one, so only the newer is shown. If the older is no longer true, retract it: oml memory retract {hits.First(h => h.Overrides.Length > 0).Overrides[0]} --why \"replaced by {hits.First(h => h.Overrides.Length > 0).Record.Seq}\"";
        if (hits.Count == 0) result["hint"] = stale > 0
            ? $"Only records nobody recalled for {Evidence.StaleDays} days match. Add --include-stale to see them."
            : searched == 0 ? "No live record" + (module is null ? "." : $" for {module}. Try without --module.")
                : "No record matches. Do not assume the project has no rule on this: go on with the safest option and say what you assumed.";
        else if (weak)
        {
            result["weak"] = true;
            result["hint"] = "Weak match: do not rely on it. Rephrase with the module or element name.";
        }
        // The engine counted the records that failed their check when it opened (and says so in its result).
        // A store with no live record returns early without that count: only then is the file scanned, to keep the
        // warning.
        if (engineResult.Warning is { } engineWarning) result["warning"] = engineWarning
            + " memory.log was changed outside oml. Run: oml memory doctor";
        else if (engineResult.TotalSearched == 0 && hits.Count == 0
            && TamperWarning(store.Load(useIndex: false)) is { } scanWarning) result["warning"] = scanWarning;
        if (EndOfDayNudge(store, store.Count) is { } nudge) result["endOfDay"] = nudge;
        // docs.folders: the top 2 notes of the user's folders for the question (read only); nothing is added when no
        // folder is set.
        var noteWarnings = new List<string>();
        if (!exact && DocNotes.Top(query, 2, noteWarnings, folder) is { } noteHits) result["notes"] = noteHits;
        if (noteWarnings.Count > 0) result["notesWarning"] = noteWarnings;
        Print(result);
        return 0;
    }
}
