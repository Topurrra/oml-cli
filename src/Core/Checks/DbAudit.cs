#if !OML_READONLY
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Core.Authoring;
using OmlCli.Core.Commands;
using OmlCli.Shared;
using OmlCli.Shared.Terminal;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.Logic.Aggregates;
using OutSystems.Model.Logic.Nodes;
using OutSystems.Model.Types;
using OutSystems.Model.UI;

namespace OmlCli.Core.Checks;

// `oml db-audit`: Database & Performance Guardian.
// Detects missing indexes, direct & transitive N+1 loops, unbounded queries, and risky FK delete rules.
// `AnalyzeModules` is also reused directly by `oml docs-site` with zero duplicate code.
static class DbAudit
{
    static readonly Regex SqlClauseRef =
        new(@"\{([A-Za-z_]\w*)\}\.\[([A-Za-z_]\w*)\]", RegexOptions.CultureInvariant);
    static readonly Regex AggAttrRef =
        new(@"\b([A-Za-z_]\w*)\.([A-Za-z_]\w*)\b", RegexOptions.CultureInvariant);
    static readonly Regex SqlClauseSection =
        new(@"\b(?:WHERE|JOIN|ON|ORDER\s+BY)\b[\s\S]*?(?=\b(?:GROUP\s+BY|HAVING|UNION|EXCEPT|INTERSECT)\b|;|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex RowLimit =
        new(@"\b(TOP|LIMIT|ROWNUM|FETCH\s+(FIRST|NEXT))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex SingleRowCount =
        new(@"^\s*SELECT\s+(?:COUNT|COUNT_BIG|SUM|MIN|MAX|AVG)\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex GroupBy =
        new(@"\bGROUP\s+BY\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex IdEqFilter =
        new(@"\.\s*Id\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal sealed record EntityInfo(
        string Module,
        string Name,
        HashSet<string> Attributes,
        HashSet<string> IndexedColumns);

    internal sealed record ActionDbInfo(string Module, string Action, bool DirectDb, List<string> Calls);

    internal sealed record Finding(
        string Kind,
        string Severity,
        string Module,
        string Element,
        string Title,
        string Detail,
        string Fix);

    internal static List<IObjectSignature> OwnObjects(IESpace m)
    {
        var result = new List<IObjectSignature>();
        var seen = new HashSet<IObjectSignature>();
        var pending = new Stack<IObjectSignature>(((IObjectSignature)m).Children);
        while (pending.TryPop(out var o))
        {
            if (o is IReference || !seen.Add(o)) continue;
            result.Add(o);
            foreach (var c in o.Children) pending.Push(c);
        }
        return result;
    }

    public sealed class Collector
    {
        readonly Dictionary<string, EntityInfo> entities = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, List<(string Entity, string Attr, string Caller, string Reason)>> attrUsages =
            new(StringComparer.OrdinalIgnoreCase);
        readonly List<Finding> findings = [];
        readonly List<ActionDbInfo> actionGraph = [];
        readonly List<(string Module, string Action, string LoopName, string NodeName, string Kind, string Target)> loopCalls = [];

        static string EntKey(string mod, string ent) => $"{mod}.{ent}";

        public void Visit(IESpace m, string application)
        {
            var mod = Model.NameOf(m) ?? "";
            var localEntities = new Dictionary<string, EntityInfo>(StringComparer.OrdinalIgnoreCase);

            // 1. Entities, indexed columns & risky delete rules
            foreach (var e in m.Entities.OfType<IEntity>())
            {
                var kind = Reflect.Get(e, "EntityKind")?.ToString() ?? "";
                if (kind is "Static" or "Client") continue;
                var attrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var indexed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Id" };

                foreach (var ix in EntityIndexes.Indexes(e))
                    foreach (var col in EntityIndexes.Columns(ix))
                        indexed.Add(col);

                foreach (var attr in e.Attributes)
                {
                    attrs.Add(attr.Name);
                    if (attr.DataType is IIdentifierType)
                    {
                        var rule = Reflect.Get(attr, "DeleteRule")?.ToString() ?? "";
                        if (rule is "Delete" or "Ignore")
                        {
                            findings.Add(new(
                                "risky-delete-rule",
                                "medium",
                                mod,
                                $"{e.Name}.{attr.Name}",
                                rule == "Delete" ? "Cascade delete rule" : "Ignore delete rule (orphan risk)",
                                $"{e.Name}.{attr.Name} uses DeleteRule={rule}, which can {(rule == "Delete" ? "cascade-delete related records unintentionally" : "leave orphan foreign-key references")}.",
                                "Switch DeleteRule to Protect unless cascade/orphan behavior is explicitly required."));
                        }
                    }
                }

                var info = new EntityInfo(mod, e.Name, attrs, indexed);
                localEntities[e.Name] = info;
                entities[EntKey(mod, e.Name)] = info;
            }

            void RecordRef(string entityName, string attrName, string caller, string reason)
            {
                if (!localEntities.TryGetValue(entityName, out var info)) return;
                if (!info.Attributes.Contains(attrName)) return;
                if (info.IndexedColumns.Contains(attrName)) return;
                var key = $"{info.Module}|{info.Name}|{attrName}";
                if (!attrUsages.TryGetValue(key, out var list))
                    attrUsages[key] = list = [];
                list.Add((info.Name, attrName, caller, reason));
            }

            void ScanAggExpr(string expr, string caller, string reason)
            {
                if (string.IsNullOrWhiteSpace(expr)) return;
                foreach (Match mt in AggAttrRef.Matches(expr))
                    RecordRef(mt.Groups[1].Value, mt.Groups[2].Value, caller, reason);
            }

            void ScanSql(ISQLNode sql, string caller)
            {
                var stmt = sql.Statement ?? "";
                if (string.IsNullOrWhiteSpace(stmt)) return;
                foreach (Match sec in SqlClauseSection.Matches(stmt))
                    foreach (Match mt in SqlClauseRef.Matches(sec.Value))
                        RecordRef(mt.Groups[1].Value, mt.Groups[2].Value, caller, "SQL");

                var max = sql.MaxRecords?.Text?.Trim() ?? "";
                if (max.Length == 0 && stmt.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                    && !RowLimit.IsMatch(stmt) && !(SingleRowCount.IsMatch(stmt) && !GroupBy.IsMatch(stmt)))
                {
                    findings.Add(new(
                        "unbounded-query",
                        "medium",
                        mod,
                        caller,
                        "Unbounded SQL SELECT query",
                        $"{caller} runs a SELECT query without MaxRecords, TOP, LIMIT, or FETCH.",
                        "Set MaxRecords or add a row limit in SQL."));
                }
            }

            // 2. Walk screens/aggregates/SQL and action flows
            var all = OwnObjects(m);
            foreach (var agg in all.OfType<IAggregate>())
            {
                var ownerName = agg.Parent is not null ? Model.NameOf(agg.Parent) ?? "" : "";
                var caller = string.IsNullOrEmpty(ownerName) ? agg.Name : $"{ownerName}.{agg.Name}";
                var filters = new List<string>();
                if (Reflect.Get(agg, "Filters") is System.Collections.IEnumerable aggFilters)
                    foreach (var f in aggFilters)
                        if (Reflect.Get(f, "Condition") is IExpression fc && fc.Text is { Length: > 0 } ftxt)
                            filters.Add(ftxt);
                foreach (var f in filters) ScanAggExpr(f, caller, "Filter");
                if (Reflect.Get(agg, "Joins") is System.Collections.IEnumerable aggJoins)
                    foreach (var j in aggJoins)
                        if (Reflect.Get(j, "Condition") is IExpression jc && jc.Text is { Length: > 0 } jtxt)
                            ScanAggExpr(jtxt, caller, "Join");
                if (Reflect.Get(agg, "Sorts") is System.Collections.IEnumerable aggSorts)
                    foreach (var s in aggSorts)
                        if (Reflect.Get(s, "Attribute") is IExpression sa && sa.Text is { Length: > 0 } stxt)
                            ScanAggExpr(stxt, caller, "Sort");

                var max = agg.MaxRecords?.Text?.Trim() ?? "";
                var singleId = filters.Any(f => IdEqFilter.IsMatch(f));
                if (max.Length == 0 && !singleId)
                {
                    findings.Add(new(
                        "unbounded-query",
                        "medium",
                        mod,
                        caller,
                        "Unbounded Aggregate",
                        $"{caller} has no MaxRecords limit.",
                        "Set MaxRecords (e.g. 50) or filter by primary Id for single-row lookups."));
                }
            }

            foreach (var sql in all.OfType<ISQLNode>())
            {
                var ownerName = sql.Parent is not null ? Model.NameOf(sql.Parent) ?? "" : "";
                var caller = string.IsNullOrEmpty(ownerName) ? Model.NameOf(sql) ?? "SQL" : $"{ownerName}.{Model.NameOf(sql) ?? "SQL"}";
                ScanSql(sql, caller);
            }

            // 3. Collect action DB footprint and loop calls for direct + transitive N+1 detection
            foreach (var action in m.ServerActions)
            {
                var nodes = Reflect.Get(action, "Nodes") as System.Collections.IEnumerable;
                if (nodes is null) continue;
                var list = nodes.Cast<object>().ToList();
                var directDb = false;
                var calls = new List<string>();
                foreach (var n in list)
                {
                    if (n is IAggregateNode || n is ISQLNode) { directDb = true; continue; }
                    if (n is IExecuteServerActionNode exec && exec.Action is { } called)
                    {
                        var cname = Model.NameOf(called) ?? "";
                        var cOwner = called.Parent is not null ? Model.NameOf(called.Parent) ?? "" : "";
                        if (cOwner.Length > 0 && (cname.StartsWith("Create", StringComparison.Ordinal)
                            || cname.StartsWith("Update", StringComparison.Ordinal)
                            || cname.StartsWith("Delete", StringComparison.Ordinal)
                            || cname.StartsWith("Get", StringComparison.Ordinal)))
                        {
                            // Could be an entity action
                            if (localEntities.ContainsKey(cOwner)
                                || cname.StartsWith("Get", StringComparison.Ordinal) && called.GetType().Name.Contains("Entity", StringComparison.OrdinalIgnoreCase))
                                directDb = true;
                        }
                        if (cname.Length > 0) calls.Add(cname);
                    }
                }
                actionGraph.Add(new(mod, action.Name, directDb, calls.Distinct(StringComparer.OrdinalIgnoreCase).ToList()));

                // Walk ForEach bodies inside this action
                foreach (var loop in list.OfType<IForEachNode>())
                {
                    var loopName = Model.NameOf(loop) ?? "ForEach";
                    var seen = new HashSet<object>();
                    var stack = new Stack<object>();
                    if (Reflect.Get(loop, "CycleTarget") is { } bodyStart) stack.Push(bodyStart);
                    while (stack.Count > 0)
                    {
                        var cur = stack.Pop();
                        if (ReferenceEquals(cur, loop) || !seen.Add(cur)) continue;
                        if (cur is IAggregateNode || cur is ISQLNode)
                        {
                            loopCalls.Add((mod, action.Name, loopName, Model.NameOf(cur) ?? "Query", "direct", Model.NameOf(cur) ?? "Query"));
                        }
                        else if (cur is IExecuteServerActionNode exec && exec.Action is { } called)
                        {
                            var cname = Model.NameOf(called) ?? "";
                            var cParent = called.Parent is not null ? Model.NameOf(called.Parent) ?? "" : "";
                            if (localEntities.ContainsKey(cParent))
                                loopCalls.Add((mod, action.Name, loopName, cname, "entity-action", $"{cParent}.{cname}"));
                            else if (cname.Length > 0)
                                loopCalls.Add((mod, action.Name, loopName, cname, "call", cname));
                        }
                        if (Reflect.Get(cur, "Target") is { } t) stack.Push(t);
                        if (Reflect.Get(cur, "TrueTarget") is { } tt) stack.Push(tt);
                        if (Reflect.Get(cur, "FalseTarget") is { } ft) stack.Push(ft);
                    }
                }
            }
        }

        public JsonObject BuildReport(IReadOnlyList<string> sources, double elapsedSeconds)
        {
            // Consolidate missing indexes
            var indexRecs = new JsonArray();
            foreach (var (_, list) in attrUsages.OrderByDescending(kv => kv.Value.Count).ThenBy(kv => kv.Key, StringComparer.Ordinal))
            {
                var first = list[0];
                var parts = attrUsages.First(kv => ReferenceEquals(kv.Value, list)).Key.Split('|');
                var mod = parts[0];
                var callers = list.Select(x => x.Caller).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase).ToList();
                var reasons = list.Select(x => x.Reason).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                var sev = callers.Count >= 2 ? "high" : "medium";
                var idxName = $"IX_{first.Entity}_{first.Attr}";
                findings.Add(new(
                    "missing-index",
                    sev,
                    mod,
                    $"{first.Entity}.{first.Attr}",
                    $"Missing index on {first.Entity}.{first.Attr}",
                    $"Used in {string.Join("/", reasons)} across {callers.Count} query site(s): {string.Join(", ", callers.Take(5))}{(callers.Count > 5 ? "…" : "")}.",
                    $"Add index {idxName} ({first.Attr}) on entity {first.Entity}."));
                indexRecs.Add(new JsonObject
                {
                    ["module"] = mod,
                    ["entity"] = first.Entity,
                    ["attribute"] = first.Attr,
                    ["suggestedName"] = idxName,
                    ["usages"] = list.Count,
                    ["querySites"] = callers.Count,
                    ["reasons"] = new JsonArray(reasons.Select(r => (JsonNode?)r).ToArray()),
                    ["callers"] = new JsonArray(callers.Take(8).Select(c => (JsonNode?)c).ToArray()),
                });
            }

            // Compute transitive DB-reaching Server Actions (up to depth 4)
            var byAction = actionGraph
                .GroupBy(a => a.Action, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            string? DbChain(string actionName, int depth, HashSet<string> visiting)
            {
                if (depth > 4 || !visiting.Add(actionName)) return null;
                if (byAction.TryGetValue(actionName, out var defs))
                {
                    if (defs.Any(d => d.DirectDb)) return actionName;
                    foreach (var d in defs)
                        foreach (var next in d.Calls)
                            if (DbChain(next, depth + 1, visiting) is { } tail)
                                return $"{actionName} → {tail}";
                }
                visiting.Remove(actionName);
                return null;
            }

            foreach (var lc in loopCalls)
            {
                if (lc.Kind is "direct" or "entity-action")
                {
                    findings.Add(new(
                        "n-plus-one",
                        "high",
                        lc.Module,
                        $"{lc.Action}/{lc.LoopName}",
                        "N+1 database call inside loop",
                        $"{lc.Action} executes {lc.Target} directly inside loop {lc.LoopName}.",
                        "Batch-fetch before the loop with a single Aggregate/JOIN or bulk SQL."));
                }
                else if (DbChain(lc.Target, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase)) is { } chain)
                {
                    findings.Add(new(
                        "n-plus-one",
                        "high",
                        lc.Module,
                        $"{lc.Action}/{lc.LoopName}",
                        "Hidden N+1 query via helper action",
                        $"{lc.Action} calls {lc.Target} inside loop {lc.LoopName}; call chain hits DB: {chain}.",
                        "Fetch required records once outside the loop and pass them into the helper action."));
                }
            }

            var ordered = findings
                .GroupBy(f => (f.Kind, f.Module, f.Element, f.Title))
                .Select(g => g.First())
                .OrderBy(f => f.Severity switch { "high" => 0, "medium" => 1, _ => 2 })
                .ThenBy(f => f.Kind, StringComparer.Ordinal)
                .ThenBy(f => f.Module, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.Element, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var summary = new JsonObject
            {
                ["findings"] = ordered.Count,
                ["high"] = ordered.Count(f => f.Severity == "high"),
                ["medium"] = ordered.Count(f => f.Severity == "medium"),
                ["missingIndexes"] = ordered.Count(f => f.Kind == "missing-index"),
                ["nPlusOne"] = ordered.Count(f => f.Kind == "n-plus-one"),
                ["unboundedQueries"] = ordered.Count(f => f.Kind == "unbounded-query"),
                ["riskyDeleteRules"] = ordered.Count(f => f.Kind == "risky-delete-rule"),
                ["entities"] = entities.Count,
            };

            return new JsonObject
            {
                ["schema"] = 1,
                ["generatedAt"] = DateTimeOffset.UtcNow.ToString("O"),
                ["omlVersion"] = typeof(Cli).Assembly.GetName().Version?.ToString(3),
                ["sources"] = new JsonArray(sources.Select(s => (JsonNode?)s).ToArray()),
                ["summary"] = summary,
                ["indexRecommendations"] = indexRecs,
                ["findings"] = new JsonArray(ordered.Select(f => (JsonNode?)new JsonObject
                {
                    ["kind"] = f.Kind,
                    ["severity"] = f.Severity,
                    ["module"] = f.Module,
                    ["element"] = f.Element,
                    ["title"] = f.Title,
                    ["detail"] = f.Detail,
                    ["fix"] = f.Fix,
                }).ToArray()),
                ["elapsedSeconds"] = Math.Round(elapsedSeconds, 3),
            };
        }
    }

    public static int Run(List<string> args)
    {
        var watch = Stopwatch.StartNew();
        var sources = new List<string>();
        var apps = new List<string>();
        string? html = null, jsonPath = null, mdPath = null;
        var force = false;
        var all = false;

        for (var i = 1; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--force") { force = true; continue; }
            if (a == "--all") { all = true; continue; }
            if (a == "--in" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) { sources.Add(args[++i]); continue; }
            if (a == "--app" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) { apps.Add(args[++i]); continue; }
            if (a == "--out" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) { html = Path.GetFullPath(args[++i]); continue; }
            if (a == "--json" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) { jsonPath = Path.GetFullPath(args[++i]); continue; }
            if (a == "--md" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) { mdPath = Path.GetFullPath(args[++i]); continue; }
            if (!a.StartsWith("--", StringComparison.Ordinal)) { sources.Add(a); continue; }
            throw new CliError("db-audit accepts --in <folder|file.oml|file.oap>, --app <Name>, --out <file.html>, --json <file.json>, --md <file.md>, --all, --force.", 2);
        }
        if (sources.Count == 0)
            throw new CliError("db-audit requires --in <folder|file.oml|file.oap> (or a path argument).", 2);

        void EnsureWritable(string? path)
        {
            if (path is null) return;
            if (!force && (File.Exists(path) || Directory.Exists(path)))
                throw new CliError($"Output already exists: {path}. Use a new path or add --force.", 2);
        }
        EnsureWritable(html);
        EnsureWritable(jsonPath);
        EnsureWritable(mdPath);

        var collector = new Collector();
        Architecture.Read(sources, apps, null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            (m, app) => collector.Visit(m, app));
        var doc = collector.BuildReport(sources, watch.Elapsed.TotalSeconds);

        if (html is not null)
        {
            var page = CheckPage.Embed(doc.ToJsonString(), "OmlCli.DbAudit.template.html", "/*__DB_AUDIT_JSON__*/");
            WriteFile(html, page);
        }
        if (jsonPath is not null) WriteFile(jsonPath, doc.ToJsonString(JsonOutput.EscapedIndented));
        if (mdPath is not null) WriteFile(mdPath, ToMarkdown(doc));

        var rawFindings = doc["findings"]!.AsArray();
        var outNode = new JsonObject
        {
            ["summary"] = doc["summary"]!.DeepClone(),
            ["indexRecommendations"] = doc["indexRecommendations"]!.DeepClone(),
            ["elapsedSeconds"] = doc["elapsedSeconds"]!.DeepClone(),
        };
        if (!all && !JsonOutput.Pretty && rawFindings.Count > 12)
        {
            var groups = new JsonArray();
            foreach (var g in rawFindings
                .OfType<JsonObject>()
                .GroupBy(f => f["kind"]?.GetValue<string>() ?? "other", StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count()))
            {
                var items = g.ToList();
                var samples = new JsonArray(items.Take(3).Select(x => x.DeepClone()).ToArray());
                groups.Add(new JsonObject
                {
                    ["kind"] = g.Key,
                    ["severity"] = items[0]["severity"]?.DeepClone(),
                    ["count"] = items.Count,
                    ["samples"] = samples,
                    ["more"] = Math.Max(0, items.Count - 3),
                });
            }
            outNode["findingGroups"] = groups;
            outNode["hint"] = "Grouped by kind to save tokens; pass --all for every finding.";
        }
        else
        {
            outNode["findings"] = rawFindings.DeepClone();
        }
        if (html is not null) outNode["html"] = html;
        if (jsonPath is not null) outNode["json"] = jsonPath;
        if (mdPath is not null) outNode["md"] = mdPath;
        TerminalOutput.PrintNode(outNode);
        return 0;
    }

    static void WriteFile(string path, string content)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    static string ToMarkdown(JsonObject d)
    {
        var sb = new StringBuilder();
        var s = d["summary"]!.AsObject();
        sb.AppendLine("# Database & Performance Audit").AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"**Findings:** {s["findings"]} ({s["high"]} high, {s["medium"]} medium) · " +
                      $"**Missing indexes:** {s["missingIndexes"]} · **N+1 loops:** {s["nPlusOne"]} · " +
                      $"**Unbounded:** {s["unboundedQueries"]} · **Risky delete rules:** {s["riskyDeleteRules"]}").AppendLine();
        sb.AppendLine("| Severity | Kind | Module | Element | Finding | Fix |");
        sb.AppendLine("|---|---|---|---|---|---|");
        foreach (var f in d["findings"]!.AsArray().OfType<JsonObject>())
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {f["severity"]} | {f["kind"]} | {f["module"]} | {f["element"]} | {f["title"]} | {f["fix"]} |");
        return sb.ToString();
    }
}
#endif
