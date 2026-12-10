using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli;

// `oml map ...` queries: short answers from an application map that `oml map build` (Core) wrote, without loading a
// module or Service Studio. brief, overview, uses, impact, data, api and list. The project comes from --project, else from
// .oml/map.json in the current folder (written by map build), else the only map there is.
static partial class MapCommand
{
    sealed class MapException(string message, int code = 2, string? hint = null) : Exception(message)
    {
        public int Code { get; } = code;
        public string? Hint { get; } = hint;
    }

    public static int Run(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is "--help" or "-h" or "help") { Console.WriteLine(CliUsage.For("map")); return args.Length == 0 ? 2 : 0; }
            // impact takes more: several elements, --change, --versions, --html (the plain report for people).
            if (args[0] == "impact") return ImpactCommand(args[1..]);
            var (words, project, module) = Options(args[1..], args[0]);
            if (module is not null && args[0] != "brief") throw new MapException("--module is for oml map brief only.", 2, "Run 'oml map brief --module <Name>'.");
            return args[0] switch
            {
                "list" => List(),
                "overview" => Overview(Load(project)),
                "brief" => words.Count == 0 ? Brief(Load(project), module) : throw new MapException("Usage: oml map brief [--module <Name>] [--project <name>]", 2),
                "uses" => Uses(Load(project), One(words, "uses <element>")),
                "data" => Data(Load(project), One(words, "data <Entity>")),
                "api" => Api(Load(project), One(words, "api <RestMethod>")),
                "selftest" => SelfTest(),   // hidden: the link tracing on a large synthetic map (tests/map-check.ps1)
                _ => throw new MapException($"Unknown map command '{args[0]}'.", 2, "Run 'oml map --help'."),
            };
        }
        catch (MapException e)
        {
            TerminalOutput.PrintObject(new { error = e.Message, hint = e.Hint });
            return e.Code;
        }
    }

    static (List<string> words, string? project, string? module) Options(string[] args, string sub)
    {
        var words = new List<string>();
        string? project = null, module = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--project" && i + 1 < args.Length) project = args[++i].ToLowerInvariant();
            else if (args[i] == "--module" && i + 1 < args.Length) module = args[++i];
            else if (args[i].StartsWith("--")) throw new MapException(CliUsage.UnknownOption("map " + sub, args[i]), 2, "Run 'oml map --help'.");
            else words.Add(args[i]);
        }
        return (words, project, module);
    }

    static string One(List<string> words, string usage) =>
        words.Count == 1 ? words[0] : throw new MapException($"Usage: oml map {usage} [--project <name>]", 2);

    internal static string Root => Locations.Maps;

    // The names of the maps under Root (each folder with a project.json), in order.
    internal static List<string> MapNames() => Directory.Exists(Root)
        ? Directory.EnumerateDirectories(Root).Where(d => File.Exists(Path.Combine(d, "project.json"))).Select(d => Path.GetFileName(d)).Order(StringComparer.OrdinalIgnoreCase).ToList()
        : [];

    // Every map's modules, read once for a whole oml studio uses (with no --project, a producer several maps hold is ambiguous):
    // the modules each map's facts hold, and the files under a map's sources/ that could not be read (that map may hold a
    // producer too, so the answer names them instead of leaving them out).
    internal sealed class Holdings
    {
        public readonly Dictionary<string, HashSet<string>> Modules = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<(string Map, string Problem)> Unreadable = [];
        public List<string> Holding(string module) => Modules.Where(m => m.Value.Contains(module)).Select(m => m.Key).Order(StringComparer.OrdinalIgnoreCase).ToList();
        public List<string> UnreadMaps(string? except) => Unreadable.Select(u => u.Map).Where(m => except is null || !Is(m, except)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static Holdings ReadHoldings()
    {
        var holdings = new Holdings();
        foreach (var name in MapNames())
        {
            var modules = holdings.Modules[name] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sources = Path.Combine(Root, name, "sources");
            if (!Directory.Exists(sources)) continue;
            foreach (var file in Directory.EnumerateFiles(sources, "*.json"))
            {
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(file))?["facts"] is JsonArray facts)
                        foreach (var f in facts.OfType<JsonObject>()) if (S(f["name"]) is { Length: > 0 } module) modules.Add(module);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                { holdings.Unreadable.Add((name, $"{file}: {e.Message}")); }
            }
        }
        return holdings;
    }

    static int List()
    {
        var maps = Directory.Exists(Root) ? Directory.EnumerateDirectories(Root).Where(d => File.Exists(Path.Combine(d, "project.json"))).Order(StringComparer.OrdinalIgnoreCase)
            .Select(d => JsonNode.Parse(File.ReadAllText(Path.Combine(d, "project.json")))!.AsObject())
            .Select(p => (JsonNode)new JsonObject { ["project"] = p["project"]?.DeepClone(), ["files"] = p["files"]?.DeepClone(), ["builtAt"] = p["builtAt"]?.DeepClone(), ["inputs"] = p["inputs"]?.DeepClone() }).ToArray() : [];
        var output = new JsonObject { ["folder"] = Root, ["maps"] = new JsonArray(maps) };
        if (maps.Length == 0) output["hint"] = "No map yet. Build one: oml map build <project> --in <folder of the project's .oap files>";
        TerminalOutput.PrintNode(output);
        return 0;
    }

    // ---- the map in memory ----

    sealed record FlowRef(string Module, string App, JsonObject Flow)
    {
        public string Path => Flow["path"]!.GetValue<string>();
        public string Id => Module + "/" + Path;
    }

    sealed class Map
    {
        public required string Project;
        public required JsonObject Info;
        public List<JsonObject> Modules = [];            // architecture snapshots (layer, kind, counts), own modules only
        public List<JsonObject> Facts = [];              // MapBuild facts, one per module
        public List<JsonObject> Edges = [];
        public List<FlowRef> Flows = [];
        public List<FlowRef> Uses = [];                  // otherUses: the screens, blocks and module elements that use an action outside the flows
        public List<string> Stale = [];
        public List<string> Missing = [];
        public List<string> Old = [];                    // inputs read by an older map schema: they lack calls the queries need
        public List<string> Repeated = [];               // a module also found in another input (the newest input is used)
        public Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase);   // module -> an .oml input that holds it
        public Dictionary<string, JsonObject> SourceOf = new(StringComparer.OrdinalIgnoreCase);   // module -> the input file's record its facts come from
    }

    static Map Load(string? project)
    {
        if (project is null)
        {
            var here = Path.Combine(Environment.CurrentDirectory, ".oml", "map.json");
            if (File.Exists(here)) project = JsonNode.Parse(File.ReadAllText(here))?["project"]?.GetValue<string>();
            else if (Directory.Exists(Root) && Directory.GetDirectories(Root).Where(d => File.Exists(Path.Combine(d, "project.json"))).ToList() is { Count: 1 } only)
                project = Path.GetFileName(only[0]);
        }
        if (project is null) throw new MapException("Which project? This folder has no .oml/map.json.", 2, "Give --project <name>, or list the maps: oml map list");
        var folder = Path.Combine(Root, project);
        var projectFile = Path.Combine(folder, "project.json");
        if (!File.Exists(projectFile))
        {
            // The maps there are: the closest names, else every one, so a misspelt --project gets the right name (oml map list too).
            var names = MapNames();
            var close = StudioBridge.Closest(project, names).Where(n => !n.Equals(project, StringComparison.OrdinalIgnoreCase)).ToArray();
            throw new MapException($"No map named '{project}'." + (close.Length > 0 ? $" Closest: {string.Join(", ", close)}." : names.Count > 0 ? $" Maps: {string.Join(", ", names)}." : " There is no map yet."), 1,
                close.Length > 0 ? $"Give --project {close[0]} (oml map list lists the maps), or build it: oml map build {project} --in <folder of the project's .oap files>"
                : names.Count > 0 ? $"Give --project with one of them (oml map list), or build it: oml map build {project} --in <folder of the project's .oap files>"
                : $"Build it: oml map build {project} --in <folder of the project's .oap files>");
        }
        var map = new Map { Project = project, Info = JsonNode.Parse(File.ReadAllText(projectFile))!.AsObject() };
        var modules = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        // Ordered by the input's path, not by the source file's name (a hash of that path): every answer then lists
        // modules in the same order on every machine and folder.
        var docs = Directory.EnumerateFiles(Path.Combine(folder, "sources"), "*.json")
            .Select(f => JsonNode.Parse(File.ReadAllText(f))!.AsObject())
            .OrderBy(d => d["file"]?.GetValue<string>() ?? "", StringComparer.OrdinalIgnoreCase).ToList();
        // One module in two inputs (an .oap and the same module extracted or pulled next to it) counts once: the facts of
        // the newest input win, so the map neither repeats the module nor fails on it. A lone .oml knows no application;
        // the winner then keeps the application another input names. Only copies that differ are reported.
        var owner = new Dictionary<string, (JsonObject Doc, JsonObject Fact)>(StringComparer.OrdinalIgnoreCase);
        var application = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);
        static bool Known(JsonNode? app) => S(app) is { Length: > 0 } a && a != "(no application)";
        foreach (var doc in docs)
            foreach (var f in doc["facts"]!.AsArray().OfType<JsonObject>())
            {
                var name = S(f["name"]);
                if (Known(f["application"])) application.TryAdd(name, f["application"]!);
                if (!owner.TryGetValue(name, out var have) || (doc["mtime"]?.GetValue<long>() ?? 0) > (have.Doc["mtime"]?.GetValue<long>() ?? 0))
                    owner[name] = (doc, f);
            }
        foreach (var (name, (_, fact)) in owner)
            if (!Known(fact["application"]) && application.TryGetValue(name, out var app)) fact["application"] = app.DeepClone();
        // Order-insensitive: a package and its extracted modules list the same facts in another order (maps built before 2.2.2).
        static string Content(JsonObject f) => Canonical(new JsonObject(f.Where(p => p.Key != "application").Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))));
        var edges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in docs)
        {
            var input = doc["file"]!.GetValue<string>();
            if (!File.Exists(input)) map.Missing.Add(input);
            else if (new FileInfo(input) is var fi && (fi.Length != doc["size"]?.GetValue<long>() || fi.LastWriteTimeUtc.Ticks != doc["mtime"]?.GetValue<long>())) map.Stale.Add(input);
            // A file oml map build read with an older schema (MapBuild.Schema) lacks function or $actions calls (3), the
            // paths of calls to screen and block actions (4) or the uses outside the flows (5): its facts are used, and
            // every answer says to rebuild (map build reads such files again). The same rule as oml doctor's map line
            // (OtherSchemaThan, Doctor.cs).
            if (OtherSchemaThan(S(doc["schema"]))) map.Old.Add(input);
            foreach (var m in doc["modules"]!.AsArray().OfType<JsonObject>())
            {
                var name = m["name"]!.GetValue<string>();
                // An own module wins over the same module seen from outside (a reference of another input), and of two own
                // copies the one of the newest input (the facts' owner) wins.
                var own = m["external"]?.GetValue<bool>() != true;
                if (!modules.TryGetValue(name, out var have) || have["external"]?.GetValue<bool>() == true
                    || own && owner.TryGetValue(name, out var o) && ReferenceEquals(o.Doc, doc)) modules[name] = m;
            }
            map.Edges.AddRange(doc["edges"]!.AsArray().OfType<JsonObject>().Where(e => edges.Add(e.ToJsonString())));
            foreach (var f in doc["facts"]!.AsArray().OfType<JsonObject>())
            {
                var won = owner[S(f["name"])];
                // The file a module command can open: the facts' own input when it is an .oml, else another .oml that holds it.
                if (input.EndsWith(".oml", StringComparison.OrdinalIgnoreCase) && (ReferenceEquals(won.Fact, f) || !map.Files.ContainsKey(S(f["name"]))))
                    map.Files[S(f["name"])] = input;
                if (!ReferenceEquals(won.Fact, f))
                {
                    if (Content(f) != Content(won.Fact))
                        map.Repeated.Add($"{S(f["name"])} ({Path.GetFileName(input)}; read from the newer {Path.GetFileName(won.Doc["file"]!.GetValue<string>())})");
                    continue;
                }
                map.Facts.Add(f);
                map.SourceOf[S(f["name"])] = doc;
                foreach (var flow in f["flows"]!.AsArray().OfType<JsonObject>())
                    map.Flows.Add(new FlowRef(f["name"]!.GetValue<string>(), f["application"]?.GetValue<string>() ?? "", flow));
                foreach (var use in Each(f["otherUses"]))
                    map.Uses.Add(new FlowRef(f["name"]!.GetValue<string>(), f["application"]?.GetValue<string>() ?? "", use));
            }
        }
        foreach (var (name, m) in modules)
            if (!Known(m["application"]) && application.TryGetValue(name, out var app)) m["application"] = app.DeepClone();
        map.Modules = modules.Values.Where(m => m["external"]?.GetValue<bool>() != true).ToList();
        return map;
    }

    // Canonical JSON text: object keys sorted, array items sorted by their own canonical text.
    static string Canonical(JsonNode? n) => n switch
    {
        JsonObject o => "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => JsonValue.Create(p.Key)!.ToJsonString() + ":" + Canonical(p.Value))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Canonical).Order(StringComparer.Ordinal)) + "]",
        null => "null",
        _ => n.ToJsonString(),
    };

    // The schema oml map build writes (MapBuild.Schema in Core).
    const string MapSchema = "5";

    // Calls that run or name another action: a call node, a function in an expression (in a flow, or on a screen or
    // block), a JavaScript node's $actions, a property or node that names it.
    static bool RunsAction(JsonObject call) => S(call["type"]) is "action" or "function" or "javascript" or "expression" or "reference";

    static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static IEnumerable<JsonObject> Each(JsonNode? array) => (array as JsonArray)?.OfType<JsonObject>() ?? [];
    // An API's methods by name: maps built before 2.4.0 stored them in the model's changing order.
    static IEnumerable<JsonObject> Methods(JsonNode? api) => Each(api?["methods"]).OrderBy(m => S(m["name"]), StringComparer.Ordinal).ThenBy(m => m.ToJsonString(), StringComparer.Ordinal);
    static IEnumerable<string> Strings(JsonNode? array) => (array as JsonArray)?.Select(S).Where(s => s.Length > 0) ?? [];

    // A name the person typed: Element or Module.Element.
    static (string? module, string name) Split(string text)
    {
        var dot = text.IndexOf('.');
        return dot > 0 ? (text[..dot], text[(dot + 1)..]) : (null, text);
    }

    static JsonObject Freshness(Map map)
    {
        var o = new JsonObject { ["project"] = map.Project, ["builtAt"] = map.Info["builtAt"]?.DeepClone() };
        if (map.Stale.Count + map.Missing.Count > 0)
            o["stale"] = $"{map.Stale.Count} input file(s) changed and {map.Missing.Count} are gone since the map was built. Run: oml map build {map.Project}";
        if (map.Old.Count > 0)
            o["stale"] = (o["stale"] is null ? "" : S(o["stale"]) + " ")
                + $"{map.Old.Count} input file(s) were read by an older oml: their calls may leave out actions used as functions in expressions, $actions calls of JavaScript nodes, which screen or block action a call runs (so same-named screen actions look like one action), and uses outside the flows (screen and block expressions, properties). Run: oml map build {map.Project}";
        if (map.Repeated.Count > 0)
            o["repeated"] = $"{map.Repeated.Count} module(s) differ between inputs; the newest input is used: {string.Join(", ", map.Repeated)}";
        return o;
    }

    static int Print(Map map, JsonObject body)
    {
        var output = Freshness(map);
        foreach (var (k, v) in body) output[k] = v?.DeepClone();
        TerminalOutput.PrintNode(output);
        return 0;
    }

    // ---- overview ----

    // One module as overview and brief show it: layer, kind and what it holds ("4 entities, 18 server actions").
    static JsonObject ModuleLine(JsonObject m)
    {
        var c = m["counts"];
        var parts = new List<string>();
        void Add(string label, JsonNode? n) { if (n?.GetValue<int>() is > 0 and var v) parts.Add($"{v} {label}"); }
        Add("entities", c?["entities"]); Add("screens", c?["screens"]); Add("server actions", c?["serverActions"]); Add("service actions", c?["serviceActions"]);
        Add("processes", c?["processes"]); Add("timers", c?["timers"]); Add("consumed APIs", c?["restConsumed"]); Add("exposed APIs", c?["restExposed"]);
        return new JsonObject { ["name"] = S(m["name"]), ["layer"] = S(m["layer"]), ["kind"] = S(m["kind"]), ["holds"] = string.Join(", ", parts) };
    }

    static int Overview(Map map)
    {
        var apps = map.Modules.GroupBy(m => S(m["application"]), StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (JsonNode)new JsonObject
            {
                ["application"] = g.Key,
                ["modules"] = new JsonArray(g.OrderBy(m => S(m["name"]), StringComparer.OrdinalIgnoreCase).Select(m => (JsonNode)ModuleLine(m)).ToArray()),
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
            ["next"] = "oml map brief (the whole picture) | uses <element> | impact <element> | data <Entity> | api <RestMethod>",
        });
    }

    // ---- brief: the project picture in one call ----

    // Every item, as a JSON array.
    static JsonArray All(IEnumerable<string> items) => new JsonArray(items.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());

    // A list inside one line or one entry: "a, b, c".
    static string Few(IEnumerable<string> items) => string.Join(", ", items);

    static string Quote(string arg) => arg.Contains(' ') ? $"\"{arg}\"" : arg;

    // A path from the current folder when it is below it, else the full path; forward slashes, which every shell takes.
    static string Here(string path)
    {
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, path);
        return Quote((relative.StartsWith("..") || Path.IsPathRooted(relative) ? path : relative).Replace('\\', '/'));
    }

    // The module file a module command opens, or <Module>.oml when the map read the module from a package only.
    static string FileOf(Map map, string module) => map.Files.TryGetValue(module, out var file) ? Here(file) : module + ".oml";

    static int Brief(Map map, string? only)
    {
        var facts = map.Facts;
        if (only is not null)
        {
            facts = map.Facts.Where(f => Is(S(f["name"]), only)).ToList();
            if (facts.Count == 0)
                throw new MapException($"No module named '{only}' in the map. Its modules: {Few(map.Facts.Select(f => S(f["name"])).Order(StringComparer.OrdinalIgnoreCase))}.", 1, "oml map brief (the whole project)");
        }
        var inScope = facts.Select(f => S(f["name"])).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var flows = map.Flows.Where(f => inScope.Contains(f.Module)).ToList();
        var next = new List<string>();

        // Applications and their modules.
        var apps = map.Modules.Where(m => inScope.Contains(S(m["name"]))).GroupBy(m => S(m["application"]), StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (JsonNode)new JsonObject
            {
                ["name"] = g.Key,
                ["modules"] = new JsonArray(g.OrderBy(m => S(m["name"]), StringComparer.OrdinalIgnoreCase).Select(m => (JsonNode)ModuleLine(m)).ToArray()),
            }).ToArray();

        // Entry points: exposed REST methods and the flow behind each, timers, processes, screens and blocks, public actions.
        var rest = new List<string>();
        foreach (var f in facts)
        {
            var m = S(f["name"]);
            foreach (var api in Each(f["restExposed"]))
                foreach (var meth in Methods(api))
                {
                    var path = S(api["name"]) + "/" + S(meth["name"]);
                    var flow = map.Flows.FirstOrDefault(x => Is(x.Module, m) && Is(x.Path, path));
                    rest.Add($"{m}.{S(api["name"])}.{S(meth["name"])} {S(meth["verb"])} {S(meth["url"])} -> {(flow is null ? "(its flow does nothing the map records)" : flow.Id)}");
                    if (flow is not null) next.Add($"oml flow {FileOf(map, m)} {Quote(path)}");
                }
        }
        var timers = facts.SelectMany(f => Each(f["timers"]).Select(t => (module: S(f["name"]), t))).ToList();
        foreach (var (m, t) in timers) next.Add($"oml flow {FileOf(map, m)} {Quote(S(t["action"]))}");
        var processes = facts.SelectMany(f => Each(f["processes"]).Select(p => $"{S(f["name"])}.{S(p["name"])}" +
            (p["launchOn"] is JsonObject on ? $" (launched on {S(on["entity"])} {S(on["event"])})" : " (launched by a Launch call)"))).ToList();
        var processNames = facts.SelectMany(f => Each(f["processes"]).Select(p => S(f["name"]) + "/" + S(p["name"]))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Screen and block actions: Module/UIFlow/Screen/Action. The map does not tell a screen from a block.
        var ui = flows.Where(f => f.Path.Split('/') is { Length: >= 3 } parts && !S(f.Flow["kind"]).StartsWith("RestService") && !processNames.Contains(f.Module + "/" + parts[0]))
            .GroupBy(f => f.Module + "/" + f.Path[..f.Path.LastIndexOf('/')], StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => $"{g.Key}: {Few(g.Select(f => Leaf(f.Path)))}").ToList();
        // Public actions and who calls them from other modules: call nodes, functions in expressions, JavaScript $actions.
        var publicFlows = flows.Where(f => f.Flow["public"]?.GetValue<bool>() == true && !f.Path.Contains('/'))
            .Select(f => (flow: f, callers: CallersOf(map, f.Module, f.Path, exact: true).Where(c => RunsAction(c.call)).Select(c => c.flow.Module).ToList())).ToList();
        var calledPublic = publicFlows.Select(p => (p.flow, others: p.callers.Where(c => !Is(c, p.flow.Module)).ToList())).Where(p => p.others.Count > 0)
            .OrderByDescending(p => p.others.Count).ThenBy(p => p.flow.Id, StringComparer.OrdinalIgnoreCase)
            .Select(p => $"{p.flow.Module}.{p.flow.Path} <- {p.others.Count} call(s) from {Few(p.others.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))}").ToList();
        var unusedPublic = publicFlows.Where(p => p.callers.Count == 0).Select(p => $"{p.flow.Module}.{p.flow.Path}").Order(StringComparer.OrdinalIgnoreCase).ToList();

        var entry = new JsonObject();
        if (rest.Count > 0) entry["restExposed"] = All(rest);
        if (timers.Count > 0) entry["timers"] = All(timers.Select(x => $"{x.module}.{S(x.t["name"])} -> {S(x.t["action"])}" + (S(x.t["schedule"]) is { Length: > 0 } s ? $" ({s})" : "")));
        if (processes.Count > 0) entry["processes"] = All(processes);
        if (ui.Count > 0) entry["ui"] = All(ui);
        if (calledPublic.Count > 0) entry["publicActions"] = All(calledPublic);
        if (entry.Count == 0) entry["none"] = "No exposed REST method, timer, process, screen action or called public action in the map.";

        // Data: per entity, who writes and who reads it. A read names only the entity: it is the reading module's own
        // entity when it has one, else every module's that defines it.
        var defined = map.Facts.SelectMany(f => Each(f["entities"]).Select(e => (module: S(f["name"]), name: S(e["name"]), isStatic: e["static"]?.GetValue<bool>() == true))).ToList();
        var definers = defined.ToLookup(d => d.name, d => d.module, StringComparer.OrdinalIgnoreCase);
        var writes = new Dictionary<string, Dictionary<string, SortedSet<string>>>(StringComparer.OrdinalIgnoreCase);   // Module.Entity -> flow -> ops
        var reads = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        string Key(string module, string entity) => module + "." + entity;
        IEnumerable<string> Owners(string flowModule, string entity) =>
            definers[entity].Any(d => Is(d, flowModule)) ? new[] { flowModule } : definers[entity];
        foreach (var f in map.Flows)
        {
            foreach (var c in Each(f.Flow["calls"]).Where(c => S(c["type"]) == "entity"))
            {
                var entity = S(c["entity"]);
                var owners = definers[entity].Any(d => Is(d, S(c["module"]))) ? new[] { S(c["module"]) } : Owners(f.Module, entity);
                foreach (var o in owners)
                    if (S(c["op"]) == "get") Add(reads, Key(o, entity), f.Id);
                    else
                    {
                        if (!writes.TryGetValue(Key(o, entity), out var byFlow)) writes[Key(o, entity)] = byFlow = new(StringComparer.OrdinalIgnoreCase);
                        if (!byFlow.TryGetValue(f.Id, out var ops)) byFlow[f.Id] = ops = new(StringComparer.Ordinal);
                        ops.Add(S(c["op"]));
                    }
            }
            foreach (var entity in Each(f.Flow["reads"]).SelectMany(r => Strings(r["entities"])).Distinct(StringComparer.OrdinalIgnoreCase))
                foreach (var o in Owners(f.Module, entity)) Add(reads, Key(o, entity), f.Id);
        }
        static void Add(Dictionary<string, SortedSet<string>> into, string key, string flow)
        {
            if (!into.TryGetValue(key, out var set)) into[key] = set = new(StringComparer.OrdinalIgnoreCase);
            set.Add(flow);
        }
        var data = new JsonObject();
        var shown = defined.Where(d => inScope.Contains(d.module)).OrderBy(d => d.module, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.name, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var d in shown)
        {
            var key = Key(d.module, d.name);
            var o = new JsonObject();
            if (d.isStatic) o["static"] = true;
            var w = writes.GetValueOrDefault(key)?.Select(x => $"{x.Key} ({string.Join(", ", x.Value)})").ToList() ?? [];
            var r = reads.GetValueOrDefault(key)?.ToList() ?? [];
            o["writtenBy"] = new JsonArray(w.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
            o["readBy"] = new JsonArray(r.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
            data[key] = o;
        }

        // Notice: what a reader would want to know first.
        var neverWritten = shown.Where(d => !d.isStatic && reads.ContainsKey(Key(d.module, d.name)) && !writes.ContainsKey(Key(d.module, d.name))).Select(d => Key(d.module, d.name)).ToList();
        var neverRead = shown.Where(d => writes.ContainsKey(Key(d.module, d.name)) && !reads.ContainsKey(Key(d.module, d.name))).Select(d => Key(d.module, d.name)).ToList();
        var unusedEntities = shown.Where(d => !d.isStatic && !writes.ContainsKey(Key(d.module, d.name)) && !reads.ContainsKey(Key(d.module, d.name))).Select(d => Key(d.module, d.name)).ToList();
        // A name defined in two or more modules: top-level actions, entities and structures.
        var names = map.Facts.SelectMany(f =>
            Each(f["entities"]).Select(e => (name: S(e["name"]), module: S(f["name"]), kind: "Entity"))
            .Concat(Each(f["structures"]).Select(s => (name: S(s["name"]), module: S(f["name"]), kind: "Structure")))
            .Concat(Each(f["flows"]).Where(x => !S(x["path"]).Contains('/')).Select(x => (name: S(x["path"]), module: S(f["name"]), kind: S(x["kind"])))));
        var sameName = names.GroupBy(n => n.name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(n => n.module).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1 && g.Any(n => inScope.Contains(n.module)))
            .OrderBy(g => g.Any(n => n.kind == "Structure") ? 2 : g.Any(n => n.kind == "Entity") ? 1 : 0).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => $"{g.Key} ({string.Join(", ", g.Select(n => n.kind).Distinct())}): {string.Join(", ", g.Select(n => n.module).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))}").ToList();
        var notice = new JsonObject
        {
            ["neverWritten"] = All(neverWritten),
            ["neverRead"] = All(neverRead),
            ["sameNameInSeveralModules"] = All(sameName),
        };
        if (unusedEntities.Count > 0) notice["neitherReadNorWritten"] = All(unusedEntities);
        if (unusedPublic.Count > 0) notice["unusedPublic"] = All(unusedPublic);
        notice["note"] = "Flows only: screen and block aggregates are not in the map, and writers outside the map (another application, a bootstrap, by hand) are unknown. Static entities are not listed in neverWritten.";

        // Consumed REST methods with their callers.
        var consumed = new List<string>();
        foreach (var f in facts)
            foreach (var api in Each(f["restConsumed"]))
                foreach (var meth in Methods(api))
                {
                    var m = S(f["name"]);
                    var callers = map.Flows.Where(x => Is(x.Module, m) && Each(x.Flow["calls"]).Any(c => S(c["type"]) == "rest" && Is(S(c["api"]), S(api["name"])) && Is(S(c["target"]), S(meth["name"])))).Select(x => x.Id).ToList();
                    consumed.Add($"{m}.{S(api["name"])}.{S(meth["name"])} {S(meth["verb"])} {S(meth["url"])} <- {(callers.Count == 0 ? "(no caller)" : Few(callers))}");
                    if (consumed.Count == 1) next.Add($"oml map api {S(api["name"])}.{S(meth["name"])}");
                }

        // Next: the entry points first, then the data worth a look, then the check.
        if (publicFlows.Where(p => p.callers.Any(c => !Is(c, p.flow.Module))).OrderByDescending(p => p.callers.Count).FirstOrDefault() is { flow: not null } top)
            next.Add($"oml map impact {top.flow.Module}.{top.flow.Path}");
        if (neverWritten.Concat(neverRead).FirstOrDefault() is { } odd) next.Add($"oml map data {odd[(odd.IndexOf('.') + 1)..]}");
        else if (shown.FirstOrDefault() is { name.Length: > 0 } first) next.Add($"oml map data {first.name}");
        if (only is null && Strings(map.Info["inputs"]).FirstOrDefault() is { } input) next.Add($"oml check --in {Here(input)}");
        else if (only is not null) next.Add($"oml check {FileOf(map, S(facts[0]["name"]))}");
        var nextList = next.Distinct(StringComparer.Ordinal).ToList();
        // The check line stays even when the entry points fill the list.
        var keep = nextList.Where(n => n.StartsWith("oml check")).ToList();
        nextList = nextList.Where(n => !n.StartsWith("oml check")).Take(8 - keep.Count).Concat(keep).ToList();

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
        // docs.folders: the top 2 notes about this module (or about the applications) when the user set note folders; nothing otherwise.
        var noteWarnings = new List<string>();
        var noteQuery = only is not null ? S(facts[0]["name"]) : string.Join(" ", apps.Select(a => ((JsonObject)a)["name"]!.GetValue<string>()).Take(3));
        if (DocNotes.Top(noteQuery, 2, noteWarnings) is { } noteHits) body["notes"] = noteHits;
        if (noteWarnings.Count > 0) body["notesWarning"] = new JsonArray(noteWarnings.Select(w => (JsonNode)JsonValue.Create(w)!).ToArray());
        return Print(map, body);
    }

    // ---- uses and impact ----

    // Flows that call the element (an action, entity action, REST method or process launch). A call to a screen's or
    // block's own action holds that action's path: a name with a slash (MainFlow/Home/Refresh) matches only calls to that
    // path. A plain name matches by name; exact (the name of one module-level flow, as brief and impact ask) leaves out
    // the calls to screen actions, whose names repeat across screens.
    // The holders of uses outside the flows (screens, blocks) are callers too.
    static List<(FlowRef flow, JsonObject call)> CallersOf(Map map, string? module, string name, bool exact = false) =>
        map.Flows.Concat(map.Uses).SelectMany(f => Each(f.Flow["calls"]).Where(c => (module is null || Is(S(c["module"]), module) || Is(S(c["api"]), module))
            && (name.Contains('/') ? Is(S(c["path"]), name) : Is(S(c["target"]), name) && !(exact && S(c["path"]).Length > 0))).Select(c => (f, c))).ToList();

    static List<JsonObject> Definitions(Map map, string? module, string name)
    {
        var found = new List<JsonObject>();
        foreach (var f in map.Facts.Where(f => module is null || Is(S(f["name"]), module) || Each(f["restConsumed"]).Any(a => Is(S(a["name"]), module))))
        {
            var m = S(f["name"]);
            foreach (var e in Each(f["entities"]).Where(e => Is(S(e["name"]), name))) found.Add(new JsonObject { ["kind"] = "Entity", ["module"] = m, ["public"] = e["public"]?.DeepClone() });
            // A structure's public as the facts give it (map build writes it); a map built without it keeps the key out (not known).
            foreach (var s in Each(f["structures"]).Where(s => Is(S(s["name"]), name)))
            {
                var row = new JsonObject { ["kind"] = "Structure", ["module"] = m };
                if (s is JsonObject so && so.ContainsKey("public")) row["public"] = so["public"]?.DeepClone();
                found.Add(row);
            }
            foreach (var p in Each(f["processes"]).Where(p => Is(S(p["name"]), name))) found.Add(new JsonObject { ["kind"] = "Process", ["module"] = m });
            foreach (var t in Each(f["timers"]).Where(t => Is(S(t["name"]), name))) found.Add(new JsonObject { ["kind"] = "Timer", ["module"] = m, ["action"] = S(t["action"]) });
            foreach (var a in Each(f["restConsumed"]))
                foreach (var meth in Each(a["methods"]).Where(x => Is(S(x["name"]), name)))
                    found.Add(new JsonObject { ["kind"] = "REST method", ["module"] = m, ["api"] = S(a["name"]), ["verb"] = S(meth["verb"]), ["url"] = S(meth["url"]) });
            foreach (var flow in map.Flows.Where(x => Is(x.Module, m) && Is(x.Path, name)))
                found.Add(new JsonObject { ["kind"] = S(flow.Flow["kind"]), ["module"] = m, ["public"] = flow.Flow["public"]?.DeepClone() });
        }
        return found;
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
            // Whether the map holds the producer at all (its own uses are only known then; an action with nothing in its
            // flow has no flow in the map, so an empty definedIn alone does not say it), and the timers that run it.
            var (module, name) = Split(text);
            if (module is not null) answer["producerMapped"] = map.Facts.Any(f => Is(S(f["name"]), module));
            // A producer the map does not hold because its file could not be read (map build keeps each failed file and why, a
            // module OutSystems protects say): pulling it again and rebuilding would fail the same way.
            if (module is not null && !map.Facts.Any(f => Is(S(f["name"]), module))
                && Each(map.Info["failed"]).FirstOrDefault(x => Is(S(x["module"]), module) || Is(Path.GetFileNameWithoutExtension(S(x["file"])), module)) is { } failedInput)
                answer["producerUnreadable"] = new JsonObject { ["file"] = S(failedInput["file"]), ["reason"] = S(failedInput["reason"]) };
            // Whether the map's copy of the producer has the action (a copy older than the action lacks it). Left out when
            // the facts list no actions (a map an older oml built): then it is not known.
            if (module is not null && map.Facts.Where(f => Is(S(f["name"]), module)).Select(f => f["actions"]).OfType<JsonArray>().ToList() is { Count: > 0 } lists)
                answer["producerHas"] = lists.Any(l => Each(l).Any(a => Is(S(a["name"]), name)));
            // Which version of the producer the map's copy is (null: no manifest says), for oml studio uses to compare with
            // the environment's latest: a copy older than it may lack uses added since.
            if (module is not null && map.SourceOf.TryGetValue(module, out var source))
            {
                var (version, folder) = PulledVersion(S(source["file"]), S(source["sha256"]));
                answer["producerCopy"] = new JsonObject { ["file"] = S(source["file"]), ["version"] = version, ["pulledInto"] = folder };
            }
            // The timers of every module: one may run a referenced action (actionModule; a map without it: the timer's own module's).
            var timers = map.Facts
                .SelectMany(f => Each(f["timers"]).Where(t => Is(S(t["action"]), name) && (module is null || Is(S(t["actionModule"]) is { Length: > 0 } owner ? owner : S(f["name"]), module)))
                    .Select(t => (JsonNode)new JsonObject { ["timer"] = S(t["name"]), ["module"] = S(f["name"]) }))
                .ToArray();
            if (timers.Length > 0) answer["startedBy"] = new JsonArray(timers);
            // Modules where the model could not say who uses the element: its uses there are unknown.
            var unread = map.Facts.Where(f => Strings(f["usesUnread"]).Any(a => module is null ? a.EndsWith("." + name, StringComparison.OrdinalIgnoreCase) : Is(a, module + "." + name)))
                .Select(f => (JsonNode)JsonValue.Create(S(f["name"]))!).ToArray();
            if (unread.Length > 0) answer["usesUnread"] = new JsonArray(unread);
            return (answer, null);
        }
        catch (MapException e) { return (null, e.Message + (e.Hint is { Length: > 0 } hint ? " " + hint : "")); }
    }

    // The environment version of a map input: the version the oml-studio.json manifest (oml studio pull --app or --all, in
    // the file's folder or the two above it) gives the file, when its entry has the bytes the map read; folder is the
    // manifest's. Null when no manifest says (a module pulled by name, an .oap, a file changed since its pull).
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
                if (JsonNode.Parse(StudioBridge.ReadShared(manifest))?["modules"] is not JsonObject modules) return (null, null);
                foreach (var (_, entry) in modules)
                    if (entry is JsonObject e && S(e["file"]) is { Length: > 0 } rel && string.Equals(Path.GetFullPath(Path.Combine(dir, rel)), full, StringComparison.OrdinalIgnoreCase))
                        return Is(S(e["sha256"]), sha256) && sha256.Length > 0 && e["version"] is JsonValue v && v.TryGetValue<int>(out var n) ? (n, dir) : (null, dir);
                return (null, dir);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException) { }
        return (null, null);
    }

    // One caller as uses lists it; a call that is not a call node says how the flow uses the action. outside: the use is
    // one of the module's uses outside the flows (otherUses: a screen or block, a property), not a flow's.
    static JsonObject CalledBy(FlowRef flow, JsonObject call, bool outside = false)
    {
        var o = new JsonObject { ["flow"] = flow.Id, ["application"] = flow.App, ["node"] = S(call["node"]) };
        if (outside) o["outside"] = true;
        // A call to a screen's or block's own action names which one: screens repeat names like Refresh.
        if (S(call["path"]) is { Length: > 0 } path) o["calls"] = S(call["module"]) + "/" + path;
        if (S(call["type"]) == "function") o["use"] = "function: used in an expression of node " + S(call["node"]);
        else if (S(call["type"]) == "javascript") o["use"] = $"javascript: node {S(call["node"])} uses $actions.{S(call["target"])}";
        else if (S(call["type"]) == "expression") o["use"] = $"expression: an expression of {flow.Id}" + (S(call["node"]) is { Length: > 0 } part ? $" ({part})" : "") + " uses it, outside any flow";
        else if (S(call["type"]) == "reference") o["use"] = $"reference: {flow.Id}" + (S(call["node"]) is { Length: > 0 } by ? $" names it ({by})" : " names it");
        return o;
    }

    static JsonObject UsesBody(Map map, string text, bool exact = false)
    {
        var (module, name) = Split(text);
        var defined = Definitions(map, module, name);
        var callers = CallersOf(map, module, name, exact);
        var outside = new HashSet<object>(map.Uses, ReferenceEqualityComparer.Instance);
        var referencedBy = map.Edges.Where(e => Each(e["elements"]).Any(x => Is(S(x["name"]), name)) && (module is null || Is(S(e["to"]), module)))
            .Select(e => S(e["from"])).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var readers = map.Flows.Where(f => Each(f.Flow["reads"]).Any(r => Strings(r["entities"]).Any(e => Is(e, name)))).Select(f => f.Id).Distinct().ToArray();
        var body = new JsonObject
        {
            ["element"] = text,
            ["definedIn"] = new JsonArray(defined.Select(d => (JsonNode)d).ToArray()),
            ["calledBy"] = new JsonArray(callers.Select(c => (JsonNode)CalledBy(c.flow, c.call, outside.Contains(c.flow))).ToArray()),
            ["readBy"] = readers.Length == 0 ? null : new JsonArray(readers.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
            ["referencedBy"] = new JsonArray(referencedBy.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
        };
        if (defined.Count == 0 && callers.Count == 0 && referencedBy.Length == 0) body["hint"] = $"Nothing named '{text}' in the map. Names are exact (letters case ignored); use Module.Element to pick one module.";
        return body;
    }

    // Everything that runs the element, up through callers (flows calling flows), processes launched on what it writes,
    // and what starts those flows (timers, process activities, launches). Depth 5.
    // The trace behind impact: every flow that runs the element (depth 1: it calls, reads or writes it; parts: also the
    // flows inside it, a screen's own actions), the processes launched on it as an entity, and the timers that start the
    // affected flows. The JSON answer and the plain report (MapImpactReport.cs) both read it.
    sealed record Trace(Dictionary<string, (FlowRef flow, int depth, string via)> Affected, List<JsonObject> Launched, List<JsonObject> Starters);

    static Trace TraceImpact(Map map, string? module, string name, string text, string? partsOf = null)
    {
        var affected = new Dictionary<string, (FlowRef flow, int depth, string via)>(StringComparer.OrdinalIgnoreCase);
        // A flow found on the way is asked for by its path (exact): a screen action only through calls to that screen's
        // action, a module action never through calls to same-named screen actions.
        var queue = new Queue<(string? module, string name, int depth, string via, bool exact)>();
        queue.Enqueue((module, partsOf ?? name, 0, text, false));
        // The element itself, by a plain name: in a module where the name is a module-level flow (M.Refresh), only calls
        // to that flow, never calls to same-named screen or block actions (they hold a path). Elsewhere (an entity, a
        // name only screen actions have, a module without such a flow when no module is given) every call by that name.
        var moduleLevel = partsOf is null && !name.Contains('/')
            ? map.Flows.Where(f => Is(f.Path, name) && (module is null || Is(f.Module, module))).Select(f => f.Module).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        // An entity: every flow that writes or reads it is affected, and the processes launched on it.
        var launched = new List<JsonObject>();
        foreach (var f in map.Facts)
            foreach (var p in Each(f["processes"]).Where(p => Is(S(p["launchOn"]?["entity"]), name)))
                launched.Add(new JsonObject { ["process"] = S(p["name"]), ["module"] = S(f["name"]), ["on"] = S(p["launchOn"]?["event"]) });
        foreach (var f in map.Flows.Where(f => Each(f.Flow["calls"]).Any(c => Is(S(c["entity"]), name)) || Each(f.Flow["reads"]).Any(r => Strings(r["entities"]).Any(e => Is(e, name)))))
            if (affected.TryAdd(f.Id, (f, 1, "uses entity " + name))) queue.Enqueue((f.Module, f.Path, 1, f.Id, true));
        // A screen, block, flow or process by its path: the flows inside it are part of the change.
        if (partsOf is not null)
            foreach (var f in map.Flows.Where(f => (module is null || Is(f.Module, module)) && f.Path.StartsWith(partsOf + "/", StringComparison.OrdinalIgnoreCase)))
                if (affected.TryAdd(f.Id, (f, 1, "part of " + partsOf))) queue.Enqueue((f.Module, f.Path, 1, f.Id, true));
        while (queue.TryDequeue(out var item))
        {
            if (item.depth >= 5) continue;
            foreach (var (flow, call) in CallersOf(map, item.module, item.name, item.exact))
                if (!(item.depth == 0 && S(call["path"]).Length > 0 && moduleLevel.Contains(S(call["module"])))
                    && affected.TryAdd(flow.Id, (flow, item.depth + 1, item.via)))
                    queue.Enqueue((flow.Module, flow.Path, item.depth + 1, flow.Id, true));
        }
        // What starts the affected flows: timers on them, process activities that call them.
        var starters = new List<JsonObject>();
        foreach (var f in map.Facts)
            foreach (var t in Each(f["timers"]).Where(t => affected.Values.Any(a => Is(a.flow.Module, S(f["name"])) && Is(a.flow.Path, S(t["action"])))))
                starters.Add(new JsonObject { ["timer"] = S(t["name"]), ["module"] = S(f["name"]), ["runs"] = S(t["action"]) });
        return new Trace(affected, launched, starters);
    }

    static int Impact(Map map, string text)
    {
        var (module, name) = Split(text);
        var (affected, launched, starters) = TraceImpact(map, module, name, text);
        var body = new JsonObject
        {
            ["element"] = text,
            ["affected"] = new JsonArray(affected.Values.OrderBy(a => a.depth).ThenBy(a => a.flow.Id, StringComparer.OrdinalIgnoreCase)
                .Select(a => (JsonNode)new JsonObject { ["flow"] = a.flow.Id, ["application"] = a.flow.App, ["kind"] = S(a.flow.Flow["kind"]), ["public"] = a.flow.Flow["public"]?.DeepClone(), ["depth"] = a.depth, ["via"] = a.via }).ToArray()),
            ["processesLaunchedOn"] = launched.Count == 0 ? null : new JsonArray(launched.Select(l => (JsonNode)l).ToArray()),
            ["timers"] = starters.Count == 0 ? null : new JsonArray(starters.Select(s => (JsonNode)s).ToArray()),
            ["modules"] = new JsonArray(affected.Values.Select(a => a.flow.Module).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(m => (JsonNode)JsonValue.Create(m)!).ToArray()),
            ["referencedBy"] = new JsonArray(map.Edges.Where(e => Each(e["elements"]).Any(x => Is(S(x["name"]), name)) && (module is null || Is(S(e["to"]), module)))
                .Select(e => S(e["from"])).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(m => (JsonNode)JsonValue.Create(m)!).ToArray()),
        };
        if (affected.Count == 0 && launched.Count == 0) body["hint"] = $"No flow in the map calls, reads or writes '{text}'. Screens and blocks that only show it (a screen aggregate, a type) are not traced.";
        return Print(map, body);
    }

    static string Leaf(string path) => path[(path.LastIndexOf('/') + 1)..];

    // ---- data lineage ----

    // A link in the data: where a value comes from and where it goes, as Service Studio sees it in the flows.
    internal sealed record Link(string From, string To, string Via);

    static readonly Regex NodeRef = new(@"\b([A-Za-z_][A-Za-z0-9_]*)((?:\.[A-Za-z_][A-Za-z0-9_]*)+)", RegexOptions.CultureInvariant);

    static readonly Regex Bare = new(@"(?<![\w.""])([A-Za-z_][A-Za-z0-9_]*)(?![\w.(""])", RegexOptions.CultureInvariant);

    // Every link of every flow:
    //   api:Api.Method.out:<path>   -> entity:<Entity>.<Attribute>   (assigned to a record that a Create/Update saves)
    //   entity:<Entity>.<Attribute> -> api:Api.Method.in:<Param>     (an aggregate or Get result passed to the call)
    //   api:...out                  -> api:...in                     (one call's output passed to the next)
    // A wrapper action in between (an integration module's server action that calls the API) is followed through: its
    // outputs and inputs are action:Module.Action.out:/in: ends, and the last step replaces them with what they carry.
    internal static List<Link> Links(IEnumerable<(string module, JsonObject flow)> flows)
    {
        var raw = new List<Link>();
        foreach (var (module, flow) in flows)
        {
            var path = S(flow["path"]);
            var via = module + "/" + path;
            var self = $"action:{module}.{Leaf(path)}";
            var inputs = Strings(flow["inputs"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var outputs = Strings(flow["outputs"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var calls = Each(flow["calls"]).ToList();
            var restNodes = calls.Where(c => S(c["type"]) == "rest").ToDictionary(c => S(c["node"]), c => S(c["api"]) + "." + S(c["target"]), StringComparer.OrdinalIgnoreCase);
            var actionNodes = calls.Where(c => S(c["type"]) == "action").GroupBy(c => S(c["node"]), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => $"action:{S(g.First()["module"])}.{S(g.First()["target"])}", StringComparer.OrdinalIgnoreCase);
            // Nodes whose output is records of an entity: aggregates (List.Current.<Entity>.<Attr>) and entity Get actions (Record.<Entity>.<Attr>).
            var entityNodes = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in Each(flow["reads"])) entityNodes[S(r["node"])] = Strings(r["entities"]).ToArray();
            foreach (var c in calls.Where(c => S(c["type"]) == "entity" && S(c["op"]) == "get")) entityNodes[S(c["node"])] = [S(c["entity"])];

            IEnumerable<string> Sources(string expression)
            {
                foreach (Match m in NodeRef.Matches(expression))
                {
                    var (node, rest) = (m.Groups[1].Value, m.Groups[2].Value.TrimStart('.'));
                    if (restNodes.TryGetValue(node, out var api)) yield return $"api:{api}.out:{rest}";
                    else if (actionNodes.TryGetValue(node, out var action)) yield return $"{action}.out:{rest}";
                    else if (inputs.Contains(node)) yield return $"{self}.in:{node}.{rest}";
                    else if (entityNodes.TryGetValue(node, out var entities))
                    {
                        var parts = rest.Split('.');
                        var at = Array.FindIndex(parts, p => entities.Contains(p, StringComparer.OrdinalIgnoreCase));
                        if (at >= 0 && at + 1 < parts.Length) yield return $"entity:{parts[at]}.{parts[at + 1]}";
                    }
                }
                foreach (Match m in Bare.Matches(expression))
                    if (inputs.Contains(m.Value)) yield return $"{self}.in:{m.Value}";
            }
            // Calls: arguments that come from an API output, an entity attribute or this action's own inputs.
            foreach (var c in calls.Where(c => S(c["type"]) is "rest" or "action"))
            {
                var target = S(c["type"]) == "rest" ? $"api:{S(c["api"])}.{S(c["target"])}" : $"action:{S(c["module"])}.{S(c["target"])}";
                foreach (var (param, value) in (c["args"] as JsonObject) ?? [])
                    foreach (var source in Sources(S(value)))
                        raw.Add(new Link(source, $"{target}.in:{param}", via));
            }
            // Entity writes: the record passed to Create/Update, and what was assigned into it.
            foreach (var c in calls.Where(c => S(c["type"]) == "entity" && S(c["op"]) is "create" or "update" or "createOrUpdate"))
            {
                var entity = S(c["entity"]);
                var record = S((c["args"] as JsonObject)?["Source"]);
                if (record.Length == 0) continue;
                foreach (var a in Each(flow["assigns"]))
                {
                    var to = S(a["to"]);
                    if (!to.StartsWith(record + ".", StringComparison.OrdinalIgnoreCase)) continue;
                    var attribute = to.Split('.')[^1];
                    foreach (var source in Sources(S(a["value"]))) raw.Add(new Link(source, $"entity:{entity}.{attribute}", via));
                }
            }
            // This action's outputs: what was assigned to them.
            foreach (var a in Each(flow["assigns"]))
            {
                var to = S(a["to"]);
                if (!outputs.Contains(to.Split('.')[0])) continue;
                foreach (var source in Sources(S(a["value"]))) raw.Add(new Link(source, $"{self}.out:{to}", via));
            }
        }
        return Resolve(raw);
    }

    // Replaces action ends with what they carry, by path prefix: a caller reading Wrapper.Customer.CustomerId reads what
    // the wrapper assigned to Customer (api:CrmApi.GetClient.out:Response) plus .CustomerId. Four passes reach through
    // wrappers of wrappers. Only links between APIs and entities are kept.
    // Each pass looks the partner links up by path (an index of every dotted prefix), not by scanning every link for
    // every link: that scan was quadratic and hung `map data`, `map api` and `mock` on maps of about 100 modules.
    static List<Link> Resolve(List<Link> raw)
    {
        var all = new List<Link>(raw);
        var seen = new HashSet<(string, string)>(all.Select(l => (l.From.ToLowerInvariant(), l.To.ToLowerInvariant())));
        // The path itself and every prefix that ends before a dot: Under(path, prefix) holds exactly for these.
        static IEnumerable<string> Prefixes(string path)
        {
            yield return path;
            for (var i = path.Length - 1; i > 0; i--) if (path[i] == '.') yield return path[..i];
        }
        for (var pass = 0; pass < 4; pass++)
        {
            // Action ends by exact path: k.To for outputs read by callers, k.From prefixes for inputs passed on.
            var byTo = all.Where(k => k.To.StartsWith("action:")).ToLookup(k => k.To, StringComparer.OrdinalIgnoreCase);
            var byFromPrefix = all.Where(k => k.From.StartsWith("action:"))
                .SelectMany(k => Prefixes(k.From).Select(p => (p, k))).ToLookup(x => x.p, x => x.k, StringComparer.OrdinalIgnoreCase);
            var fresh = new List<Link>();
            void Add(Link link) { if (seen.Add((link.From.ToLowerInvariant(), link.To.ToLowerInvariant()))) fresh.Add(link); }
            foreach (var l in all)
            {
                if (l.From.StartsWith("action:") && l.From.Contains(".out:"))
                    foreach (var prefix in Prefixes(l.From))
                        foreach (var k in byTo[prefix])
                            Add(new Link(k.From + l.From[k.To.Length..], l.To, k.Via + " -> " + l.Via));
                if (l.To.StartsWith("action:") && l.To.Contains(".in:"))
                    foreach (var k in byFromPrefix[l.To])
                        Add(new Link(l.From + k.From[l.To.Length..], k.To, l.Via + " -> " + k.Via));
            }
            if (fresh.Count == 0) break;
            all.AddRange(fresh);
        }
        return all.Where(l => !l.From.StartsWith("action:") && !l.To.StartsWith("action:")).ToList();
    }

    static List<Link> Links(Map map) => Links(map.Flows.Select(f => (f.Module, f.Flow)));

    // For the self-test: 5000 wrapper actions over a REST method and 5000 callers that save the wrapper's output in an
    // entity. Every chain must resolve (api out -> entity attribute), and fast: the old scan took minutes on such maps.
    static int SelfTest()
    {
        var failures = new List<string>();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        LinksSelfTest(failures);
        TerminalOutput.PrintObject(new { ok = failures.Count == 0, ms = watch.ElapsedMilliseconds, failures });
        return failures.Count == 0 ? 0 : 1;
    }

    internal static void LinksSelfTest(List<string> failures)
    {
        const int n = 5000;
        var flows = new List<(string, JsonObject)>();
        for (var i = 0; i < n; i++)
        {
            flows.Add(($"IS{i}", (JsonObject)JsonNode.Parse($$"""
                { "path": "W{{i}}", "outputs": ["Out"],
                  "calls": [{ "type": "rest", "node": "R", "api": "Api{{i}}", "target": "Get", "args": {} }],
                  "assigns": [{ "to": "Out", "value": "R.Response" }] }
                """)!));
            flows.Add(($"Core{i}", (JsonObject)JsonNode.Parse($$"""
                { "path": "C{{i}}",
                  "calls": [{ "type": "action", "node": "A", "module": "IS{{i}}", "target": "W{{i}}", "args": {} },
                            { "type": "entity", "node": "Save", "entity": "E{{i}}", "op": "create", "args": { "Source": "Rec" } }],
                  "assigns": [{ "to": "Rec.Name", "value": "A.Out.Name" }] }
                """)!));
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var links = Links(flows);
        watch.Stop();
        var resolved = links.Count(l => l.From.StartsWith("api:Api", StringComparison.Ordinal) && l.From.EndsWith(".Get.out:Response.Name", StringComparison.Ordinal) && l.To.StartsWith("entity:E", StringComparison.Ordinal));
        if (resolved != n) failures.Add($"map links: {resolved} of {n} wrapper chains resolved");
        if (watch.Elapsed.TotalSeconds > 5) failures.Add($"map links: {2 * n} flows took {watch.Elapsed.TotalSeconds:0.0} s");
    }

    // For oml map mock: the facts of every module and the resolved links, or why the map cannot be read.
    internal sealed class MapLoadException(string message, int code, string? hint) : Exception(message)
    {
        public int Code { get; } = code;
        public string? Hint { get; } = hint;
    }
    internal sealed record Facts(string Project, List<JsonObject> Modules, List<Link> Links);

    internal static Facts LoadFacts(string? project)
    {
        try { var map = Load(project); return new Facts(map.Project, map.Facts, Links(map)); }
        catch (MapException e) { throw new MapLoadException(e.Message, e.Code, e.Hint); }
    }

    static int Data(Map map, string entity)
    {
        var writers = map.Flows.SelectMany(f => Each(f.Flow["calls"]).Where(c => S(c["type"]) == "entity" && Is(S(c["entity"]), entity) && S(c["op"]) != "get")
            .Select(c => (JsonNode)new JsonObject { ["flow"] = f.Id, ["op"] = S(c["op"]) })).ToArray();
        var readers = map.Flows.Where(f => Each(f.Flow["reads"]).Any(r => Strings(r["entities"]).Any(e => Is(e, entity)))
                || Each(f.Flow["calls"]).Any(c => S(c["type"]) == "entity" && Is(S(c["entity"]), entity) && S(c["op"]) == "get"))
            .Select(f => (JsonNode)JsonValue.Create(f.Id)!).ToArray();
        var launches = map.Facts.SelectMany(f => Each(f["processes"]).Where(p => Is(S(p["launchOn"]?["entity"]), entity))
            .Select(p => (JsonNode)new JsonObject { ["process"] = S(p["name"]), ["module"] = S(f["name"]), ["on"] = S(p["launchOn"]?["event"]) })).ToArray();
        var links = Links(map);
        var prefix = $"entity:{entity}.";
        var into = links.Where(l => l.To.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(l => (JsonNode)new JsonObject { ["attribute"] = l.To[prefix.Length..], ["from"] = l.From, ["via"] = l.Via }).ToArray();
        var outOf = links.Where(l => l.From.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(l => (JsonNode)new JsonObject { ["attribute"] = l.From[prefix.Length..], ["to"] = l.To, ["via"] = l.Via }).ToArray();
        var definedIn = map.Facts.Where(f => Each(f["entities"]).Any(e => Is(S(e["name"]), entity))).Select(f => S(f["name"])).ToArray();
        var body = new JsonObject
        {
            ["entity"] = entity,
            ["definedIn"] = new JsonArray(definedIn.Select(d => (JsonNode)JsonValue.Create(d)!).ToArray()),
            ["writtenBy"] = new JsonArray(writers),
            ["readBy"] = new JsonArray(readers),
            ["launches"] = new JsonArray(launches),
            ["valuesFrom"] = new JsonArray(into),
            ["valuesTo"] = new JsonArray(outOf),
        };
        if (definedIn.Length == 0) body["hint"] = $"No entity named '{entity}' in the map.";
        return Print(map, body);
    }

    // ---- an API method and its chain ----

    static int Api(Map map, string text)
    {
        var (apiName, method) = Split(text);
        var defs = map.Facts.SelectMany(f => Each(f["restConsumed"]).Where(a => apiName is null || Is(S(a["name"]), apiName))
            .SelectMany(a => Methods(a).Where(m => Is(S(m["name"]), method)).Select(m => (module: S(f["name"]), api: S(a["name"]), method: m)))).ToList();
        if (defs.Count == 0 && Exposed(map, text) is { } exposed) return exposed;
        if (defs.Count == 0)
        {
            // An API's name instead of one of its methods: name the methods to use.
            var methods = map.Facts.SelectMany(f => Each(f["restConsumed"])).Where(a => Is(S(a["name"]), text))
                .SelectMany(a => Methods(a).Select(m => S(a["name"]) + "." + S(m["name"]))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (methods.Count > 0) throw new MapException($"'{text}' is a consumed REST API, not a method. Its methods: {string.Join(", ", methods)}.", 1, $"oml map api {methods[0]}");
            throw new MapException($"No REST method named '{text}' in the map, consumed or exposed.", 1, "Use Api.Method, such as CrmApi.GetClient. List them: oml map brief");
        }
        if (defs.Count > 1 && defs.Select(d => d.api).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            throw new MapException($"'{text}' is a method of several APIs: {string.Join(", ", defs.Select(d => d.api + "." + method).Distinct())}.", 2, "Write it as Api.Method.");
        var d = defs[0];
        var key = $"api:{d.api}.{S(d.method["name"])}";
        var links = Links(map);
        var callers = CallersOf(map, d.api, S(d.method["name"]));
        var body = new JsonObject
        {
            ["api"] = d.api,
            ["method"] = S(d.method["name"]),
            ["module"] = d.module,
            ["verb"] = S(d.method["verb"]),
            ["url"] = S(d.method["url"]),
            ["inputs"] = d.method["inputs"]?.DeepClone(),
            ["outputs"] = d.method["outputs"]?.DeepClone(),
            ["hasSample"] = d.method["sampleResponse"] is not null,
            ["calledBy"] = new JsonArray(callers.Select(c => (JsonNode)new JsonObject { ["flow"] = c.flow.Id, ["args"] = InInputOrder(c.call["args"], d.method["inputs"]) }).ToArray()),
            ["inputsFrom"] = new JsonArray(links.Where(l => l.To.StartsWith(key + ".in:", StringComparison.OrdinalIgnoreCase))
                .Select(l => (JsonNode)new JsonObject { ["input"] = l.To[(key.Length + 4)..], ["from"] = l.From, ["via"] = l.Via }).ToArray()),
            ["outputsTo"] = new JsonArray(links.Where(l => l.From.StartsWith(key + ".out:", StringComparison.OrdinalIgnoreCase))
                .Select(l => (JsonNode)new JsonObject { ["output"] = l.From[(key.Length + 5)..], ["to"] = l.To, ["via"] = l.Via }).ToArray()),
            ["chain"] = Chain(map, links, key),
        };
        return Print(map, body);
    }

    // A call's arguments in the method's input order, then by name (maps built before 2.4.0 stored them in the model's changing order).
    static JsonObject? InInputOrder(JsonNode? args, JsonNode? inputs)
    {
        if (args is not JsonObject given) return null;
        var order = Each(inputs).Select(i => S(i["name"])).ToList();
        int At(string name) => order.FindIndex(n => Is(n, name)) is var i and >= 0 ? i : int.MaxValue;
        return new JsonObject(given.OrderBy(p => At(p.Key)).ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
    }

    // An EXPOSED REST method (or API) by name: the module that exposes it, verb and url, the flow that implements it and
    // what that flow calls, and the consumed methods in the map with the same verb and url. Null when nothing matches.
    static int? Exposed(Map map, string text)
    {
        var (apiName, method) = Split(text);
        var all = map.Facts.SelectMany(f => Each(f["restExposed"]).SelectMany(a => Methods(a).Select(m => (module: S(f["name"]), api: S(a["name"]), method: m)))).ToList();
        var hits = all.Where(x => apiName is null ? Is(S(x.method["name"]), method) : Is(x.api, apiName) && Is(S(x.method["name"]), method)).ToList();
        if (hits.Count == 0)
        {
            var methods = all.Where(x => Is(x.api, text)).Select(x => x.api + "." + S(x.method["name"])).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (methods.Count == 0) return null;
            throw new MapException($"'{text}' is a REST API exposed by {all.First(x => Is(x.api, text)).module}, not a method. Its methods: {Few(methods)}.", 1, $"oml map api {methods[0]}");
        }
        if (hits.Select(h => h.module + "." + h.api).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            throw new MapException($"'{text}' is a method of several exposed APIs: {Few(hits.Select(h => $"{h.api}.{S(h.method["name"])} ({h.module})").Distinct())}.", 2, "Write it as Api.Method.");
        var d = hits[0];
        var name = S(d.method["name"]);
        var path = d.api + "/" + name;
        var flow = map.Flows.FirstOrDefault(x => Is(x.Module, d.module) && Is(x.Path, path));
        var verb = S(d.method["verb"]);
        var url = S(d.method["url"]);
        var consumers = map.Facts.SelectMany(f => Each(f["restConsumed"]).SelectMany(a => Methods(a)
            .Where(m => Is(S(m["verb"]), verb) && url.Length > 0 && Is(S(m["url"]), url))
            .Select(m => $"{S(f["name"])}.{S(a["name"])}.{S(m["name"])} ({S(a["baseUrl"])}{S(m["url"])})"))).ToList();
        var next = new List<string>();
        if (flow is not null) next.Add($"oml flow {FileOf(map, d.module)} {Quote(path)}");
        next.Add($"oml map brief --module {d.module}");
        foreach (var target in Each(flow?.Flow["calls"]).Where(c => S(c["type"]) == "action" && !S(c["module"]).StartsWith('(')).Take(2))
            next.Add($"oml map impact {S(target["module"])}.{S(target["target"])}");
        return Print(map, new JsonObject
        {
            ["api"] = d.api,
            ["method"] = name,
            ["exposed"] = true,
            ["module"] = d.module,
            ["verb"] = verb,
            ["url"] = url,
            ["implementedBy"] = flow?.Id ?? $"{d.module}/{path} (the map holds no call, aggregate or assignment of it)",
            ["calls"] = new JsonArray((Each(flow?.Flow["calls"]).Select(c => S(c["type"]) == "entity" ? $"{S(c["entity"])} {S(c["op"])}" : S(c["type"]) == "rest" ? $"{S(c["api"])}.{S(c["target"])} (REST)" : $"{S(c["module"])}.{S(c["target"])}")
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(s => (JsonNode)JsonValue.Create(s)!)).ToArray()),
            ["sameVerbAndUrlConsumedBy"] = new JsonArray(consumers.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
            ["next"] = new JsonArray(next.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
        });
    }

    // The APIs that run after this one, following its outputs into entities, the processes launched on those entities,
    // and the APIs whose inputs read those entity attributes. Each step names how it continues.
    static JsonArray Chain(Map map, List<Link> links, string start)
    {
        var steps = new JsonArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { start };
        var frontier = new Queue<string>([start]);
        while (frontier.TryDequeue(out var api) && steps.Count < 50)
        {
            foreach (var l in links.Where(l => l.From.StartsWith(api + ".out:", StringComparison.OrdinalIgnoreCase)))
            {
                if (l.To.StartsWith("api:"))
                {
                    var next = l.To[..l.To.IndexOf(".in:", StringComparison.Ordinal)];
                    steps.Add(new JsonObject { ["from"] = l.From, ["to"] = l.To, ["via"] = l.Via });
                    if (seen.Add(next)) frontier.Enqueue(next);
                    continue;
                }
                // Into an entity: the processes launched on it, and every API that reads that attribute.
                var entityAttr = l.To["entity:".Length..];
                var entity = entityAttr.Split('.')[0];
                var launches = map.Facts.SelectMany(f => Each(f["processes"]).Where(p => Is(S(p["launchOn"]?["entity"]), entity)).Select(p => S(p["name"]) + " (on " + S(p["launchOn"]?["event"]) + ")")).ToArray();
                steps.Add(new JsonObject { ["from"] = l.From, ["to"] = l.To, ["via"] = l.Via, ["launches"] = launches.Length == 0 ? null : new JsonArray(launches.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()) });
                foreach (var read in links.Where(r => Is(r.From, l.To) && r.To.StartsWith("api:")))
                {
                    var next = read.To[..read.To.IndexOf(".in:", StringComparison.Ordinal)];
                    steps.Add(new JsonObject { ["from"] = read.From, ["to"] = read.To, ["via"] = read.Via });
                    if (seen.Add(next)) frontier.Enqueue(next);
                }
            }
        }
        return steps;
    }
}
