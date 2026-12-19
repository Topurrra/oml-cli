using System.Text.Json.Nodes;
using OmlCli.Cli;
using OmlCli.Docs;

namespace OmlCli.Map;

static partial class MapCommand
{
    // One module as overview and brief show it: layer, kind and what it holds ("4 entities, 18 server actions").
    static JsonObject ModuleLine(JsonObject m)
    {
        var c = m["counts"];
        var parts = new List<string>();
        void Add(string label, JsonNode? n) { if (n?.GetValue<int>() is > 0 and var v) parts.Add($"{v} {label}"); }
        Add("entities", c?["entities"]); Add("screens", c?["screens"]); Add("server actions", c?["serverActions"]);
        Add("service actions", c?["serviceActions"]);
        Add("processes", c?["processes"]); Add("timers", c?["timers"]); Add("consumed APIs", c?["restConsumed"]);
        Add("exposed APIs", c?["restExposed"]);
        return new JsonObject
        {
            ["name"] = S(m["name"]),
            ["layer"] = S(m["layer"]),
            ["kind"] = S(m["kind"]),
            ["holds"] = string.Join(", ", parts)
        };
    }

    static int Overview(Map map)
    {
        var apps = map.Modules.GroupBy(m => S(m["application"]), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (JsonNode)new JsonObject
            {
                ["application"] = g.Key,
                ["modules"] =
                    new JsonArray(g.OrderBy(m => S(m["name"]), StringComparer.OrdinalIgnoreCase)
                        .Select(m => (JsonNode)ModuleLine(m)).ToArray()),
            }).ToArray();
        var apis = map.Facts.SelectMany(f => Each(f["restConsumed"]).Select(a => (JsonNode)new JsonObject
        {
            ["api"] = S(a["name"]),
            ["module"] = S(f["name"]),
            ["baseUrl"] = S(a["baseUrl"]),
            ["methods"] = Each(a["methods"]).Count(),
        })).ToArray();
        return Print(map, new JsonObject
        {
            ["applications"] = new JsonArray(apps),
            ["consumedApis"] = new JsonArray(apis),
            ["totals"] = new JsonObject
            {
                ["applications"] = apps.Length,
                ["modules"] = map.Modules.Count,
                ["flows"] = map.Flows.Count,
                ["processes"] = map.Facts.Sum(f => Each(f["processes"]).Count()),
                ["apiMethods"] = map.Facts.Sum(f => Each(f["restConsumed"]).Sum(a => Each(a["methods"]).Count()))
            },
            ["next"] =
                "oml map brief (the whole picture) | uses <element> | impact <element> | data <Entity> | api <RestMethod>",
        });
    }

    // Brief: the project picture in one call

    // Every item, as a JSON array.
    static JsonArray All(IEnumerable<string> items) =>
        new JsonArray(items.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());

    // A list inside one line or one entry: "a, b, c".
    static string Few(IEnumerable<string> items) => string.Join(", ", items);

    static string Quote(string arg) => arg.Contains(' ') ? $"\"{arg}\"" : arg;

    // A path from the current folder when it is below it, else the full path; forward slashes, which every shell takes.
    static string Here(string path)
    {
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, path);
        return Quote(
            (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative)
            .Replace('\\', '/'));
    }

    // The module file a module command opens, or <Module>.oml when the map read the module from a package only.
    static string FileOf(Map map, string module) => map.Files.TryGetValue(module, out var file) ? Here(file) : module
        + ".oml";

    // Who writes and who reads each entity, keyed Module.Entity.
    sealed record EntityUse(
        List<(string module, string name, bool isStatic)> Shown,
        Dictionary<string, Dictionary<string, SortedSet<string>>> Writes,   // Module.Entity -> flow -> ops
        Dictionary<string, SortedSet<string>> Reads);

    static string EntityKey(string module, string entity) => module + "." + entity;

    static int Brief(Map map, string? only)
    {
        var facts = BriefFacts(map, only);
        var inScope = facts.Select(f => S(f["name"])).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var flows = map.Flows.Where(f => inScope.Contains(f.Module)).ToList();
        var next = new List<string>();

        var apps = BriefApplications(map, inScope);
        var publicFlows = PublicFlowCallers(map, flows);
        var entry = BriefEntryPoints(map, facts, flows, publicFlows, next);

        var use = BriefEntityUse(map, inScope);
        var data = BriefData(use);
        var notice = BriefNotice(map, inScope, use, publicFlows, out var neverWritten, out var neverRead);
        var consumed = BriefConsumed(map, facts, next);

        BriefNext(map, only, facts, publicFlows, neverWritten, neverRead, use, next);
        var nextList = next.Distinct(StringComparer.Ordinal).ToList();
        // The check line stays even when the entry points fill the list.
        var keep = nextList.Where(n => n.StartsWith("oml check", StringComparison.Ordinal)).ToList();
        nextList = nextList.Where(n => !n.StartsWith("oml check", StringComparison.Ordinal)).Take(8 - keep.Count)
            .Concat(keep).ToList();

        var body = new JsonObject
        {
            ["scope"] = only is null ? "project" : "module " + S(facts[0]["name"]),
            ["applications"] = new JsonArray(apps),
            ["entryPoints"] = entry,
            ["data"] = data,
            ["notice"] = notice,
            ["consumedApis"] = All(consumed),
            ["next"] = new JsonArray(nextList.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
        };
        AddBriefNotes(body, only, facts, apps);
        return Print(map, body);
    }

    static List<JsonObject> BriefFacts(Map map, string? only)
    {
        var facts = map.Facts;
        if (only is not null)
        {
            facts = map.Facts.Where(f => Is(S(f["name"]), only)).ToList();
            if (facts.Count == 0)
                throw new CommandException(
                    $"No module named '{only}' in the map. Its modules: {Few(map.Facts.Select(f => S(f["name"])).Order(StringComparer.OrdinalIgnoreCase))}.",
                    1, "oml map brief (the whole project)");
        }
        return facts;
    }

    // Applications and their modules.
    static JsonNode[] BriefApplications(Map map, HashSet<string> inScope) =>
        map.Modules.Where(m => inScope.Contains(S(m["name"])))
            .GroupBy(m => S(m["application"]), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (JsonNode)new JsonObject
            {
                ["name"] = g.Key,
                ["modules"] =
                    new JsonArray(g.OrderBy(m => S(m["name"]), StringComparer.OrdinalIgnoreCase)
                        .Select(m => (JsonNode)ModuleLine(m)).ToArray()),
            }).ToArray();

    // Public actions and who calls them from other modules: call nodes, functions in expressions, JavaScript $actions.
    static List<(FlowRef flow, List<string> callers)> PublicFlowCallers(Map map, List<FlowRef> flows) =>
        flows.Where(f => f.Flow["public"]?.GetValue<bool>() == true && !f.Path.Contains('/'))
            .Select(f =>
                (flow: f, callers: CallersOf(map, f.Module, f.Path, exact: true).Where(c => RunsAction(c.call))
                    .Select(c => c.flow.Module).ToList())).ToList();

    // Entry points: exposed REST methods and the flow behind each, timers, processes, screens and blocks, public
    // actions.
    static JsonObject BriefEntryPoints(Map map, List<JsonObject> facts, List<FlowRef> flows,
        List<(FlowRef flow, List<string> callers)> publicFlows, List<string> next)
    {
        var rest = new List<string>();
        foreach (var f in facts)
        {
            var m = S(f["name"]);
            foreach (var api in Each(f["restExposed"]))
                foreach (var meth in Methods(api))
                {
                    var path = S(api["name"]) + "/" + S(meth["name"]);
                    var flow = map.Flows.FirstOrDefault(x => Is(x.Module, m) && Is(x.Path, path));
                    rest.Add(
                        $"{m}.{S(api["name"])}.{S(meth["name"])} {S(meth["verb"])} {S(meth["url"])} -> {(flow is null ? "(its flow does nothing the map records)" : flow.Id)}");
                    if (flow is not null) next.Add($"oml flow {FileOf(map, m)} {Quote(path)}");
                }
        }
        var timers = new List<string>();
        foreach (var f in facts)
        {
            var scheduler = S(f["name"]);
            foreach (var t in Each(f["timers"]))
            {
                var producer = TimerActionModule(scheduler, t);
                var action = S(t["action"]);
                var target = Is(scheduler, producer) ? action : producer + "." + action;
                var schedule = S(t["schedule"]) is { Length: > 0 } s ? $" ({s})" : "";
                timers.Add($"{scheduler}.{S(t["name"])} -> {target}{schedule}");
                next.Add($"oml flow {FileOf(map, producer)} {Quote(action)}");
            }
        }
        var processes = facts.SelectMany(f => Each(f["processes"]).Select(p => $"{S(f["name"])}.{S(p["name"])}" +
            (p["launchOn"] is JsonObject on ? $" (launched on {S(on["entity"])} {S(on["event"])})"
                : " (launched by a Launch call)"))).ToList();
        var processNames = facts.SelectMany(f => Each(f["processes"]).Select(p => S(f["name"]) + "/" + S(p["name"])))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Screen and block actions: Module/UIFlow/Screen/Action. The map does not tell a screen from a block.
        var ui = flows.Where(f => f.Path.Split('/') is { Length: >= 3 } parts
            && !S(f.Flow["kind"]).StartsWith("RestService", StringComparison.Ordinal)
            && !processNames.Contains(f.Module + "/" + parts[0]))
            .GroupBy(f => f.Module + "/" + f.Path[..f.Path.LastIndexOf('/')], StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => $"{g.Key}: {Few(g.Select(f => Leaf(f.Path)))}").ToList();
        var calledPublic =
            publicFlows.Select(p => (p.flow, others: p.callers.Where(c => !Is(c, p.flow.Module)).ToList()))
            .Where(p => p.others.Count > 0)
            .OrderByDescending(p => p.others.Count).ThenBy(p => p.flow.Id, StringComparer.OrdinalIgnoreCase)
            .Select(p =>
                $"{p.flow.Module}.{p.flow.Path} <- {p.others.Count} call(s) from {Few(p.others.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))}")
                .ToList();

        var entry = new JsonObject();
        if (rest.Count > 0) entry["restExposed"] = All(rest);
        if (timers.Count > 0) entry["timers"] = All(timers);
        if (processes.Count > 0) entry["processes"] = All(processes);
        if (ui.Count > 0) entry["ui"] = All(ui);
        if (calledPublic.Count > 0) entry["publicActions"] = All(calledPublic);
        if (entry.Count == 0)
            entry["none"] = "No exposed REST method, timer, process, screen action or called public action in the map.";
        return entry;
    }

    // Data: per entity, who writes and who reads it. A read names only the entity: it is the reading module's own
    // entity when it has one, else every module's that defines it.
    static EntityUse BriefEntityUse(Map map, HashSet<string> inScope)
    {
        var defined =
            map.Facts.SelectMany(f => Each(f["entities"])
                .Select(e =>
                    (module: S(f["name"]), name: S(e["name"]), isStatic: e["static"]?.GetValue<bool>() == true)))
                    .ToList();
        var definers = defined.ToLookup(d => d.name, d => d.module, StringComparer.OrdinalIgnoreCase);
        var writes = new Dictionary<string, Dictionary<string, SortedSet<string>>>(StringComparer.OrdinalIgnoreCase);
        var reads = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> Owners(string flowModule, string entity) =>
            definers[entity].Any(d => Is(d, flowModule)) ? new[] { flowModule } : definers[entity];
        foreach (var f in map.Flows)
        {
            foreach (var c in Each(f.Flow["calls"]).Where(c => S(c["type"]) == "entity"))
            {
                var entity = S(c["entity"]);
                var owners = definers[entity].Any(d => Is(d, S(c["module"]))) ? new[] { S(c["module"]) }
                    : Owners(f.Module, entity);
                foreach (var o in owners)
                    if (S(c["op"]) == "get") AddReader(reads, EntityKey(o, entity), f.Id);
                    else
                    {
                        if (!writes.TryGetValue(EntityKey(o, entity), out var byFlow))
                            writes[EntityKey(o, entity)] = byFlow = new(StringComparer.OrdinalIgnoreCase);
                        if (!byFlow.TryGetValue(f.Id, out var ops)) byFlow[f.Id] = ops = new(StringComparer.Ordinal);
                        ops.Add(S(c["op"]));
                    }
            }
            foreach (var entity in Each(f.Flow["reads"]).SelectMany(r => Strings(r["entities"]))
                .Distinct(StringComparer.OrdinalIgnoreCase))
                foreach (var o in Owners(f.Module, entity)) AddReader(reads, EntityKey(o, entity), f.Id);
        }
        var shown = defined.Where(d => inScope.Contains(d.module))
            .OrderBy(d => d.module, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.name, StringComparer.OrdinalIgnoreCase).ToList();
        return new EntityUse(shown, writes, reads);
    }

    static void AddReader(Dictionary<string, SortedSet<string>> into, string key, string flow)
    {
        if (!into.TryGetValue(key, out var set)) into[key] = set = new(StringComparer.OrdinalIgnoreCase);
        set.Add(flow);
    }

    static JsonObject BriefData(EntityUse use)
    {
        var data = new JsonObject();
        foreach (var d in use.Shown)
        {
            var key = EntityKey(d.module, d.name);
            var o = new JsonObject();
            if (d.isStatic) o["static"] = true;
            var w = use.Writes.GetValueOrDefault(key)?.Select(x => $"{x.Key} ({string.Join(", ", x.Value)})").ToList()
                ?? [];
            var r = use.Reads.GetValueOrDefault(key)?.ToList() ?? [];
            o["writtenBy"] = new JsonArray(w.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
            o["readBy"] = new JsonArray(r.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
            data[key] = o;
        }
        return data;
    }

    // Notice: what a reader would want to know first.
    static JsonObject BriefNotice(Map map, HashSet<string> inScope, EntityUse use,
        List<(FlowRef flow, List<string> callers)> publicFlows, out List<string> neverWritten,
        out List<string> neverRead)
    {
        var shown = use.Shown;
        neverWritten =
            shown.Where(d => !d.isStatic && use.Reads.ContainsKey(EntityKey(d.module, d.name))
                && !use.Writes.ContainsKey(EntityKey(d.module, d.name))).Select(d => EntityKey(d.module, d.name))
                .ToList();
        neverRead = shown.Where(d => use.Writes.ContainsKey(EntityKey(d.module, d.name))
            && !use.Reads.ContainsKey(EntityKey(d.module, d.name))).Select(d => EntityKey(d.module, d.name)).ToList();
        var unusedEntities =
            shown.Where(d => !d.isStatic && !use.Writes.ContainsKey(EntityKey(d.module, d.name))
                && !use.Reads.ContainsKey(EntityKey(d.module, d.name))).Select(d => EntityKey(d.module, d.name))
                .ToList();
        var unusedPublic = publicFlows.Where(p => p.callers.Count == 0).Select(p => $"{p.flow.Module}.{p.flow.Path}")
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        // A name defined in two or more modules: top-level actions, entities and structures.
        var names = map.Facts.SelectMany(f =>
            Each(f["entities"]).Select(e => (name: S(e["name"]), module: S(f["name"]), kind: "Entity"))
            .Concat(Each(f["structures"]).Select(s => (name: S(s["name"]), module: S(f["name"]), kind: "Structure")))
            .Concat(Each(f["flows"]).Where(x => !S(x["path"]).Contains('/'))
                .Select(x => (name: S(x["path"]), module: S(f["name"]), kind: S(x["kind"])))));
        var sameName = names.GroupBy(n => n.name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(n => n.module).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1
                && g.Any(n => inScope.Contains(n.module)))
            .OrderBy(g => g.Any(n => n.kind == "Structure") ? 2 : g.Any(n => n.kind == "Entity") ? 1 : 0)
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
                $"{g.Key} ({string.Join(", ", g.Select(n => n.kind).Distinct())}): {string.Join(", ", g.Select(n => n.module).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))}")
                .ToList();
        var notice = new JsonObject
        {
            ["neverWritten"] = All(neverWritten),
            ["neverRead"] = All(neverRead),
            ["sameNameInSeveralModules"] = All(sameName),
        };
        if (unusedEntities.Count > 0) notice["neitherReadNorWritten"] = All(unusedEntities);
        if (unusedPublic.Count > 0) notice["unusedPublic"] = All(unusedPublic);
        notice["note"] =
            "Flows only: screen and block aggregates are not in the map, and writers outside the map (another application, a bootstrap, by hand) are unknown. Static entities are not listed in neverWritten.";
        return notice;
    }

    // Consumed REST methods with their callers.
    static List<string> BriefConsumed(Map map, List<JsonObject> facts, List<string> next)
    {
        var consumed = new List<string>();
        foreach (var f in facts)
            foreach (var api in Each(f["restConsumed"]))
                foreach (var meth in Methods(api))
                {
                    var m = S(f["name"]);
                    var callers =
                        map.Flows.Where(x => Is(x.Module, m)
                            && Each(x.Flow["calls"])
                            .Any(c => S(c["type"]) == "rest" && Is(S(c["api"]), S(api["name"]))
                                && Is(S(c["target"]), S(meth["name"])))).Select(x => x.Id).ToList();
                    consumed.Add(
                        $"{m}.{S(api["name"])}.{S(meth["name"])} {S(meth["verb"])} {S(meth["url"])} <- {(callers.Count == 0 ? "(no caller)" : Few(callers))}");
                    if (consumed.Count == 1) next.Add($"oml map api {S(api["name"])}.{S(meth["name"])}");
                }
        return consumed;
    }

    // Next: the entry points first, then the data worth a look, then the check.
    static void BriefNext(Map map, string? only, List<JsonObject> facts,
        List<(FlowRef flow, List<string> callers)> publicFlows,
        List<string> neverWritten, List<string> neverRead, EntityUse use, List<string> next)
    {
        if (publicFlows.Where(p => p.callers.Any(c => !Is(c, p.flow.Module))).OrderByDescending(p => p.callers.Count)
            .FirstOrDefault() is { flow: not null } top)
            next.Add($"oml map impact {top.flow.Module}.{top.flow.Path}");
        if (neverWritten.Concat(neverRead).FirstOrDefault() is { } odd)
            next.Add($"oml map data {odd[(odd.IndexOf('.') + 1)..]}");
        else if (use.Shown.FirstOrDefault() is { name.Length: > 0 } first) next.Add($"oml map data {first.name}");
        if (only is null && Strings(map.Info["inputs"]).FirstOrDefault() is { } input)
            next.Add($"oml check --in {Here(input)}");
        else if (only is not null) next.Add($"oml check {FileOf(map, S(facts[0]["name"]))}");
    }

    // docs.folders: the top 2 notes about this module (or about the applications) when the user set note folders;
    // nothing otherwise.
    static void AddBriefNotes(JsonObject body, string? only, List<JsonObject> facts, JsonNode[] apps)
    {
        var noteWarnings = new List<string>();
        var noteQuery = only is not null ? S(facts[0]["name"])
            : string.Join(" ", apps.Select(a => ((JsonObject)a)["name"]!.GetValue<string>()).Take(3));
        if (DocNotes.Top(noteQuery, 2, noteWarnings) is { } noteHits) body["notes"] = noteHits;
        if (noteWarnings.Count > 0)
            body["notesWarning"] = new JsonArray(noteWarnings.Select(w => (JsonNode)JsonValue.Create(w)!).ToArray());
    }
}
