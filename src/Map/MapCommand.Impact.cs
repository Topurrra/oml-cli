using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Cli;
using OmlCli.Studio;

namespace OmlCli.Map;

static partial class MapCommand
{
    // Flows that call the element (an action, entity action, REST method or process launch). A call to a screen's or
    // block's own action holds that action's path: a name with a slash (MainFlow/Home/Refresh) matches only calls to
    // that path. A plain name matches by name; exact (the name of one module-level flow, as brief and impact ask)
    // leaves out the calls to screen actions, whose names repeat across screens. The holders of uses outside the flows
    // (screens, blocks) are callers too.
    static List<(FlowRef flow, JsonObject call)> CallersOf(Map map, string? module, string name, bool exact = false)
    {
        // Only repeated exact lookups (public actions and impact traversal) need an index.
        // Keep the initial name search broad, including screen actions with that name.
        var byPath = name.Contains('/');
        var candidates = exact
            ? (map.ExactCallers ??= Calls(map).ToLookup(c =>
                S(c.call["path"]) is { Length: > 0 } path ? path : S(c.call["target"]),
                StringComparer.OrdinalIgnoreCase))[name]
            : Calls(map);
        var result = new List<(FlowRef, JsonObject)>();
        foreach (var (flow, call) in candidates)
        {
            if (module is not null && !Is(S(call["module"]), module) && !Is(S(call["api"]), module)) continue;
            if (byPath ? Is(S(call["path"]), name)
                : Is(S(call["target"]), name) && !(exact && S(call["path"]).Length > 0))
                result.Add((flow, call));
        }
        return result;
    }

    static IEnumerable<(FlowRef flow, JsonObject call)> Calls(Map map)
    {
        foreach (var flow in map.Flows.Concat(map.Uses))
            foreach (var call in Each(flow.Flow["calls"]))
                yield return (flow, call);
    }

    static List<JsonObject> Definitions(Map map, string? module, string name)
    {
        var found = new List<JsonObject>();
        foreach (var f in map.Facts)
        {
            var m = S(f["name"]);
            var apis = Each(f["restConsumed"]);
            // A qualifier can name a consumed API instead of the module that consumes it.
            if (module is not null && !Is(m, module))
            {
                AddMethods(m, apis.Where(a => Is(S(a["name"]), module)));
                continue;
            }
            foreach (var e in Each(f["entities"]).Where(e => Is(S(e["name"]), name)))
                found.Add(new JsonObject
                {
                    ["kind"] = "Entity",
                    ["module"] = m,
                    ["public"] = e["public"]?.DeepClone()
                });
            // A structure's public as the facts give it (map build writes it); a map built without it keeps the key out
            // (not known).
            foreach (var s in Each(f["structures"]).Where(s => Is(S(s["name"]), name)))
            {
                var row = new JsonObject { ["kind"] = "Structure", ["module"] = m };
                if (s is JsonObject so && so.ContainsKey("public")) row["public"] = so["public"]?.DeepClone();
                found.Add(row);
            }
            foreach (var p in Each(f["processes"]).Where(p => Is(S(p["name"]), name)))
                found.Add(new JsonObject { ["kind"] = "Process", ["module"] = m });
            foreach (var t in Each(f["timers"]).Where(t => Is(S(t["name"]), name)))
            {
                var row = new JsonObject { ["kind"] = "Timer", ["module"] = m, ["action"] = S(t["action"]) };
                var producer = TimerActionModule(m, t);
                if (!Is(m, producer)) row["actionModule"] = producer;
                found.Add(row);
            }
            AddMethods(m, apis);
            foreach (var flow in map.Flows.Where(x => Is(x.Module, m) && Is(x.Path, name)))
                found.Add(new JsonObject
                {
                    ["kind"] = S(flow.Flow["kind"]),
                    ["module"] = m,
                    ["public"] = flow.Flow["public"]?.DeepClone()
                });
        }
        return found;

        void AddMethods(string owner, IEnumerable<JsonObject> apis)
        {
            foreach (var a in apis)
                foreach (var meth in Each(a["methods"]).Where(x => Is(S(x["name"]), name)))
                    found.Add(new JsonObject
                    {
                        ["kind"] = "REST method",
                        ["module"] = owner,
                        ["api"] = S(a["name"]),
                        ["verb"] = S(meth["verb"]),
                        ["url"] = S(meth["url"])
                    });
        }
    }

    static int Uses(Map map, string text) => Print(map, UsesBody(map, text));

    // oml studio uses: the map half of an element's references and uses, as data. Problem says why there is no map.
    internal static (JsonObject? Answer, string? Problem) UsesFor(string? project, string text, bool exact = false)
    {
        try
        {
            var map = Load(project);
            var answer = Freshness(map);
            foreach (var (k, v) in UsesBody(map, text, exact)) answer[k] = v?.DeepClone();
            // Whether the map holds the producer at all (its own uses are only known then; an action with nothing in
            // its flow has no flow in the map, so an empty definedIn alone does not say it), and the timers that run
            // it.
            var (module, name) = Split(text);
            if (module is not null) answer["producerMapped"] = map.Facts.Any(f => Is(S(f["name"]), module));
            // A producer the map does not hold because its file could not be read (map build keeps each failed file and
            // why, a module OutSystems protects say): pulling it again and rebuilding would fail the same way.
            if (module is not null && !map.Facts.Any(f => Is(S(f["name"]), module))
                && Each(map.Info["failed"])
                    .FirstOrDefault(x => Is(S(x["module"]), module)
                        || Is(Path.GetFileNameWithoutExtension(S(x["file"])), module)) is { } failedInput)
                answer["producerUnreadable"] =
                    new JsonObject { ["file"] = S(failedInput["file"]), ["reason"] = S(failedInput["reason"]) };
            // Whether the map's copy of the producer has the action (a copy older than the action lacks it). Left out
            // when the facts list no actions (a map an older oml built): then it is not known.
            if (module is not null
                && map.Facts.Where(f => Is(S(f["name"]), module)).Select(f => f["actions"]).OfType<JsonArray>()
                .ToList() is { Count: > 0 } lists)
                answer["producerHas"] = lists.Any(l => Each(l).Any(a => Is(S(a["name"]), name)));
            // Which version of the producer the map's copy is (null: no manifest says), for oml studio uses to compare
            // with the environment's latest: a copy older than it may lack uses added since.
            if (module is not null && map.SourceOf.TryGetValue(module, out var source))
            {
                var (version, folder) = PulledVersion(S(source["file"]), S(source["sha256"]));
                answer["producerCopy"] =
                    new JsonObject { ["file"] = S(source["file"]), ["version"] = version, ["pulledInto"] = folder };
            }
            var timers = map.Facts
                .SelectMany(f => Each(f["timers"])
                    .Where(t => Is(S(t["action"]), name)
                        && (module is null || Is(TimerActionModule(S(f["name"]), t), module)))
                    .Select(t => (JsonNode)new JsonObject { ["timer"] = S(t["name"]), ["module"] = S(f["name"]) }))
                .ToArray();
            if (timers.Length > 0) answer["startedBy"] = new JsonArray(timers);
            // Modules where the model could not say who uses the element: its uses there are unknown.
            var unread =
                map.Facts.Where(f => Strings(f["usesUnread"])
                    .Any(a => module is null ? a.EndsWith("." + name, StringComparison.OrdinalIgnoreCase)
                        : Is(a, module + "." + name)))
                .Select(f => (JsonNode)JsonValue.Create(S(f["name"]))!).ToArray();
            if (unread.Length > 0) answer["usesUnread"] = new JsonArray(unread);
            return (answer, null);
        }
        catch (CommandException e) { return (null, e.Message + (e.Hint is { Length: > 0 } hint ? " " + hint : "")); }
    }

    // The environment version of a map input: the version the oml-studio.json manifest (oml studio pull --app or --all,
    // in the file's folder or the two above it) gives the file, when its entry has the bytes the map read; folder is
    // the manifest's. Null when no manifest says (a module pulled by name, an .oap, a file changed since its pull).
    internal static (int? Version, string? Folder) PulledVersion(string file, string sha256)
    {
        try
        {
            var full = Path.GetFullPath(file);
            var dir = Path.GetDirectoryName(full);
            for (var level = 0; level < 3 && dir is not null; level++, dir = Path.GetDirectoryName(dir))
            {
                var manifest = Path.Combine(dir, StudioBridge.ManifestName);
                if (!File.Exists(manifest)) continue;
                if (JsonNode.Parse(StudioBridge.ReadShared(manifest))?["modules"] is not JsonObject modules)
                    return (null, null);
                foreach (var (_, entry) in modules)
                    if (entry is JsonObject e && S(e["file"]) is { Length: > 0 } rel
                        && string.Equals(Path.GetFullPath(Path.Combine(dir, rel)), full,
                            StringComparison.OrdinalIgnoreCase))
                        return Is(S(e["sha256"]), sha256) && sha256.Length > 0 && e["version"] is JsonValue v
                            && v.TryGetValue<int>(out var n) ? (n, dir) : (null, dir);
                return (null, dir);
            }
        }
        catch (Exception e)
            when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException
                or InvalidOperationException or NotSupportedException)
        {
            /* an unreadable manifest: the version is unknown */
        }
        return (null, null);
    }

    // One caller as uses lists it; a call that is not a call node says how the flow uses the action. outside: the use
    // is one of the module's uses outside the flows (otherUses: a screen or block, a property), not a flow's.
    static JsonObject CalledBy(FlowRef flow, JsonObject call, bool outside = false)
    {
        var o = new JsonObject { ["flow"] = flow.Id, ["application"] = flow.App, ["node"] = S(call["node"]) };
        if (outside) o["outside"] = true;
        // A call to a screen's or block's own action names which one: screens repeat names like Refresh.
        if (S(call["path"]) is { Length: > 0 } path) o["calls"] = S(call["module"]) + "/" + path;
        if (S(call["type"]) == "function") o["use"] = "function: used in an expression of node " + S(call["node"]);
        else if (S(call["type"]) == "javascript")
            o["use"] = $"javascript: node {S(call["node"])} uses $actions.{S(call["target"])}";
        else if (S(call["type"]) == "expression") o["use"] = $"expression: an expression of {flow.Id}"
            + (S(call["node"]) is { Length: > 0 } part ? $" ({part})" : "") + " uses it, outside any flow";
        else if (S(call["type"]) == "reference") o["use"] = $"reference: {flow.Id}"
            + (S(call["node"]) is { Length: > 0 } by ? $" names it ({by})" : " names it");
        return o;
    }

    static JsonObject UsesBody(Map map, string text, bool exact = false)
    {
        var (module, name) = Split(text);
        var defined = Definitions(map, module, name);
        var callers = CallersOf(map, module, name, exact);
        var outside = new HashSet<object>(map.Uses, ReferenceEqualityComparer.Instance);
        var referencedBy =
            map.Edges.Where(e => Each(e["elements"]).Any(x => Is(S(x["name"]), name))
                && (module is null || Is(S(e["to"]), module)))
            .Select(e => S(e["from"])).Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var readers = map.Flows.Where(f => Each(f.Flow["reads"]).Any(r => Strings(r["entities"]).Any(e => Is(e, name))))
            .Select(f => f.Id).Distinct().ToArray();
        var body = new JsonObject
        {
            ["element"] = text,
            ["definedIn"] = new JsonArray(defined.Select(d => (JsonNode)d).ToArray()),
            ["calledBy"] =
                new JsonArray(callers.Select(c => (JsonNode)CalledBy(c.flow, c.call, outside.Contains(c.flow)))
                    .ToArray()),
            ["readBy"] = readers.Length == 0 ? null
                : new JsonArray(readers.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
            ["referencedBy"] = new JsonArray(referencedBy.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
        };
        AddUntracked(map, body, module, name);
        if (defined.Count == 0 && callers.Count == 0 && referencedBy.Length == 0 && body["tracked"] is null)
            body["hint"] =
            $"Nothing named '{text}' in the map. Names are exact (letters case ignored); use Module.Element to pick one module.";
        return body;
    }

    // Older maps omit actionModule. The timer belongs to the scheduling module even when its action does not.
    static string TimerActionModule(string timerModule, JsonObject timer) =>
        S(timer["actionModule"]) is { Length: > 0 } owner ? owner : timerModule;

    static bool TimerRuns(string producer, string action, string? module, string name, string? partsOf) =>
        partsOf is null && Is(action, name) && (module is null || Is(producer, module));

    // Everything that runs the element, up through callers (flows calling flows), processes launched on what it writes,
    // and what starts those flows (timers, process activities, launches). Depth 5.
    // The trace behind impact: every flow that runs the element (depth 1: it calls, reads or writes it; parts: also the
    // flows inside it, a screen's own actions), the processes launched on it as an entity, and the timers that start
    // the affected flows. The JSON answer and the plain report (MapImpactReport.cs) both read it.
    sealed record Trace(Dictionary<string, (FlowRef flow, int depth, string via)> Affected, List<JsonObject> Launched,
        List<JsonObject> Starters);

    static Trace TraceImpact(Map map, string? module, string name, string text, string? partsOf = null)
    {
        var affected = new Dictionary<string, (FlowRef flow, int depth, string via)>(StringComparer.OrdinalIgnoreCase);
        // A flow found on the way is asked for by its path (exact): a screen action only through calls to that screen's
        // action, a module action never through calls to same-named screen actions.
        var queue = new Queue<(string? module, string name, int depth, string via, bool exact)>();
        queue.Enqueue((module, partsOf ?? name, 0, text, false));
        // The element itself, by a plain name: in a module where the name is a module-level flow (M.Refresh), only
        // calls to that flow, never calls to same-named screen or block actions (they hold a path). Elsewhere (an
        // entity, a name only screen actions have, a module without such a flow when no module is given) every call by
        // that name.
        var moduleLevel = partsOf is null && !name.Contains('/')
            ? map.Flows.Where(f => Is(f.Path, name) && (module is null || Is(f.Module, module))).Select(f => f.Module)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        // An entity: every flow that writes or reads it is affected, and the processes launched on it.
        var launched = new List<JsonObject>();
        foreach (var f in map.Facts)
            foreach (var p in Each(f["processes"]).Where(p => Is(S(p["launchOn"]?["entity"]), name)))
                launched.Add(
                    new JsonObject
                    {
                        ["process"] = S(p["name"]),
                        ["module"] = S(f["name"]),
                        ["on"] = S(p["launchOn"]?["event"])
                    });
        foreach (var f in map.Flows.Where(f => Each(f.Flow["calls"]).Any(c => Is(S(c["entity"]), name))
            || Each(f.Flow["reads"]).Any(r => Strings(r["entities"]).Any(e => Is(e, name)))))
            if (affected.TryAdd(f.Id, (f, 1, "uses entity " + name))) queue.Enqueue((f.Module, f.Path, 1, f.Id, true));
        // A screen, block, flow or process by its path: the flows inside it are part of the change.
        if (partsOf is not null)
            foreach (var f in map.Flows.Where(f => (module is null || Is(f.Module, module))
                && f.Path.StartsWith(partsOf + "/", StringComparison.OrdinalIgnoreCase)))
                if (affected.TryAdd(f.Id, (f, 1, "part of " + partsOf)))
                    queue.Enqueue((f.Module, f.Path, 1, f.Id, true));
        while (queue.TryDequeue(out var item))
        {
            if (item.depth >= 5) continue;
            foreach (var (flow, call) in CallersOf(map, item.module, item.name, item.exact))
                if (!(item.depth == 0 && S(call["path"]).Length > 0 && moduleLevel.Contains(S(call["module"])))
                    && affected.TryAdd(flow.Id, (flow, item.depth + 1, item.via)))
                    queue.Enqueue((flow.Module, flow.Path, item.depth + 1, flow.Id, true));
        }
        // A timer can run the changed action directly or start a flow that reaches it.
        var starters = new List<JsonObject>();
        foreach (var f in map.Facts)
        {
            var scheduler = S(f["name"]);
            foreach (var t in Each(f["timers"]))
            {
                var producer = TimerActionModule(scheduler, t);
                var action = S(t["action"]);
                if (!TimerRuns(producer, action, module, name, partsOf)
                    && !affected.ContainsKey(producer + "/" + action)) continue;
                var starter = new JsonObject { ["timer"] = S(t["name"]), ["module"] = scheduler, ["runs"] = action };
                if (!Is(scheduler, producer)) starter["actionModule"] = producer;
                starters.Add(starter);
            }
        }
        return new Trace(affected, launched, starters);
    }

    static int Impact(Map map, string text)
    {
        var (module, name) = Split(text);
        var (affected, launched, starters) = TraceImpact(map, module, name, text);
        var body = new JsonObject
        {
            ["element"] = text,
            ["affected"] =
                new JsonArray(affected.Values.OrderBy(a => a.depth)
                    .ThenBy(a => a.flow.Id, StringComparer.OrdinalIgnoreCase)
                .Select(a =>
                    (JsonNode)new JsonObject
                    {
                        ["flow"] = a.flow.Id,
                        ["application"] = a.flow.App,
                        ["kind"] = S(a.flow.Flow["kind"]),
                        ["public"] = a.flow.Flow["public"]?.DeepClone(),
                        ["depth"] = a.depth,
                        ["via"] = a.via
                    }).ToArray()),
            ["processesLaunchedOn"] = launched.Count == 0 ? null
                : new JsonArray(launched.Select(l => (JsonNode)l).ToArray()),
            ["timers"] = starters.Count == 0 ? null : new JsonArray(starters.Select(s => (JsonNode)s).ToArray()),
            ["modules"] =
                new JsonArray(affected.Values.Select(a => a.flow.Module).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase).Select(m => (JsonNode)JsonValue.Create(m)!).ToArray()),
            ["referencedBy"] =
                new JsonArray(
                    map.Edges.Where(e => Each(e["elements"]).Any(x => Is(S(x["name"]), name))
                        && (module is null || Is(S(e["to"]), module)))
                .Select(e => S(e["from"])).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase).Select(m => (JsonNode)JsonValue.Create(m)!).ToArray()),
        };
        if (affected.Count == 0 && launched.Count == 0 && starters.Count == 0)
            body["hint"] =
            $"No flow in the map calls, reads or writes '{text}'. Screens and blocks that only show it (a screen aggregate, a type) are not traced.";
        AddUntracked(map, body, module, name);
        return Print(map, body);
    }

    // The map records calls between flows, reads (aggregates) and launches. It does not record where an entity, an
    // attribute or a structure is used inside a flow (assignments, arguments, local variables of its type), so an empty
    // answer for one of them does not mean unused. The kinds that decide it: Entity and Structure in Definitions, and
    // Entity.Attribute (the first part names an entity or structure, not a module).
    static string? UntrackedKind(Map map, string? module, string name)
    {
        var defined = Definitions(map, module, name);
        if (defined.Count > 0)
            return defined.Select(d => S(d["kind"])).FirstOrDefault(k => k is "Entity" or "Structure")
                is { } kind ? kind.ToLowerInvariant() : null;
        if (module is not null && !map.Facts.Any(f => Is(S(f["name"]), module))
            && Definitions(map, null, module).Any(d => S(d["kind"]) is "Entity" or "Structure"))
            return "attribute";
        return null;
    }

    // Additive, only for the kinds the map does not track inside flows. The sites come from the defining module's own
    // file (SitesInModules): usedIn lists them, tracked is true and source is "module". When that cannot run, tracked
    // is false with a reason and the note.
    static void AddUntracked(Map map, JsonObject body, string? module, string name)
    {
        if (UntrackedKind(map, module, name) is not { } kind) return;
        var (rows, reason) = SitesInModules(map, module, name, kind);
        if (rows is not null)
        {
            body["usedIn"] = new JsonArray(rows.ToArray());
            body["tracked"] = true;
            body["source"] = "module";
            // Other modules that use a public element are in referencedBy; their own sites are not walked.
            if (body["referencedBy"] is JsonArray { Count: > 0 })
                body["scope"] =
                    "usedIn covers the module that defines it only; the modules in referencedBy use it too, and their sites are not listed.";
            return;
        }
        body["tracked"] = false;
        body["reason"] = reason;
        body["note"] =
            $"The map does not record uses of a(n) {kind} inside the action flows of a module (assignments, arguments, local variables), so an empty or short answer does not mean it is unused. Use Service Studio's getReferrers with the module open, or oml find <module.oml> {name} --text for uses inside the module.";
    }

    static string Leaf(string path) => path[(path.LastIndexOf('/') + 1)..];
}
