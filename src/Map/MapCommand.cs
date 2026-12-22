using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Cli;
using OmlCli.Shared.Terminal;
using OmlCli.Studio;

namespace OmlCli.Map;

// `oml map ...` queries: short answers from an application map that `oml map build` (Core) wrote, without loading a
// module or Service Studio. brief, overview, uses, impact, data, api and list. The project comes from --project, else
// from .oml/map.json in the current folder (written by map build), else the only map there is.
static partial class MapCommand
{
    public static int Run(string[] args) => Run(args, null);

    internal static int Run(string[] args, Action<Snapshot>? onLoad)
    {
        return CommandRunner.Run(() =>
        {
            if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
            {
                Console.WriteLine(CliUsage.For("map"));
                return args.Length == 0 ? 2 : 0;
            }
            // impact takes more: several elements, --change, --versions, --html (the plain report for people).
            if (args[0] == "impact") return ImpactCommand(args[1..]);
#if !OML_READONLY
            if (args[0] == "mock") return MockCommand.Run(args[1..]);
#endif
            var (words, project, module) = Options(args[1..], args[0]);
            if (module is not null && args[0] != "brief")
                throw new CommandException("--module is for oml map brief only.", 2,
                    "Run 'oml map brief --module <Name>'.");
            return args[0] switch
            {
                "list" => List(),
                "overview" => Overview(Load(project)),
                "brief" => words.Count == 0 ? Brief(Load(project, onLoad), module)
                    : throw new CommandException("Usage: oml map brief [--module <Name>] [--project <name>]", 2),
                "uses" => Uses(Load(project), One(words, "uses <element>")),
                "data" => Data(Load(project), One(words, "data <Entity>")),
                "api" => Api(Load(project), One(words, "api <RestMethod>")),
                _ => throw new CommandException($"Unknown map command '{args[0]}'.", 2, "Run 'oml map --help'."),
            };
        });
    }

    static (List<string> words, string? project, string? module) Options(string[] args, string sub)
    {
        var read = OptionReader.Read(
            args, ["--project", "--module"], [], "Run 'oml map --help'.",
            unknown: a => CliUsage.UnknownOption("map " + sub, a), incompleteIsUnknown: true);
        return (read.Words, read.Get("--project")?.ToLowerInvariant(), read.Get("--module"));
    }

    static string One(List<string> words, string usage) =>
        words.Count == 1 ? words[0] : throw new CommandException($"Usage: oml map {usage} [--project <name>]", 2);

    internal static string Root => Locations.Maps;

    // The names of the maps under Root (each folder with a project.json), in order.
    internal static List<string> MapNames() => Directory.Exists(Root)
        ? Directory.EnumerateDirectories(Root).Where(d => File.Exists(Path.Combine(d, "project.json")))
            .Select(d => Path.GetFileName(d)).Order(StringComparer.OrdinalIgnoreCase).ToList()
        : [];

    // Every map's modules, read once for a whole oml studio uses (with no --project, a producer several maps hold is
    // ambiguous): the modules each map's facts hold, and the files under a map's sources/ that could not be read (that
    // map may hold a producer too, so the answer names them instead of leaving them out).
    internal sealed class Holdings
    {
        public readonly Dictionary<string, HashSet<string>> Modules = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<(string Map, string Problem)> Unreadable = [];
        public List<string> Holding(string module) => Modules.Where(m => m.Value.Contains(module)).Select(m => m.Key)
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        public List<string> UnreadMaps(string? except) => Unreadable.Select(u => u.Map)
            .Where(m => except is null || !Is(m, except)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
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
                        foreach (var f in facts.OfType<JsonObject>()) if (S(f["name"]) is { Length: > 0 } module)
                            modules.Add(module);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                { holdings.Unreadable.Add((name, $"{file}: {e.Message}")); }
            }
        }
        return holdings;
    }

    static int List()
    {
        var maps = Directory.Exists(Root)
            ? Directory.EnumerateDirectories(Root).Where(d => File.Exists(Path.Combine(d, "project.json")))
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(d => JsonNode.Parse(File.ReadAllText(Path.Combine(d, "project.json")))!.AsObject())
            .Select(p =>
                (JsonNode)new JsonObject
                {
                    ["project"] = p["project"]?.DeepClone(),
                    ["files"] = p["files"]?.DeepClone(),
                    ["builtAt"] = p["builtAt"]?.DeepClone(),
                    ["inputs"] = p["inputs"]?.DeepClone()
                }).ToArray() : [];
        var output = new JsonObject { ["folder"] = Root, ["maps"] = new JsonArray(maps) };
        if (maps.Length == 0)
            output["hint"] = "No map yet. Build one: oml map build <project> --in <folder of the project's .oap files>";
        TerminalOutput.PrintNode(output);
        return 0;
    }

    sealed record FlowRef(string Module, string App, JsonObject Flow)
    {
        public string Path => Flow["path"]!.GetValue<string>();
        public string Id => Module + "/" + Path;
    }

    sealed class Map
    {
        public required string Project;
        public required JsonObject Info;
        public List<JsonObject> Modules = []; // architecture snapshots (layer, kind, counts), own modules only
        public List<JsonObject> Facts = [];              // MapBuild facts, one per module
        public List<JsonObject> Edges = [];
        public List<FlowRef> Flows = [];
        public ILookup<string, (FlowRef flow, JsonObject call)>? ExactCallers;
        public List<FlowRef> Uses = []; // otherUses: the screens, blocks and module elements that use an action outside
        // the flows
        public List<string> Stale = [];
        public List<string> Missing = [];
        public List<string> Old = []; // inputs read by an older map schema: they lack calls the queries need
        public List<string> Repeated = []; // a module also found in another input (the newest input is used)
        public Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase); // module -> an .oml input that
        // holds it
        public Dictionary<string, JsonObject> SourceOf = new(StringComparer.OrdinalIgnoreCase); // module -> the input
        // file's record its facts come from
    }

    internal sealed record Snapshot(string Project, JsonObject Info, IEnumerable<JsonObject> Sources);

    static Map Load(string? project, Action<Snapshot>? onLoad = null)
    {
        var (name, folder) = ResolveMapFolder(project);
        var map = new Map
        {
            Project = name,
            Info = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "project.json")))!.AsObject()
        };
        var modules = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        // Ordered by the input's path, not by the source file's name (a hash of that path): every answer then lists
        // modules in the same order on every machine and folder.
        var files = Directory.EnumerateFiles(Path.Combine(folder, "sources"), "*.json");
        // Context reads edges in source filename order, while brief ranks inputs by the original module path.
        var sources = onLoad is null ? null : new SortedDictionary<string, JsonObject>(StringComparer.Ordinal);
        var docs = files.Select(f =>
            {
                var doc = JsonNode.Parse(File.ReadAllText(f))!.AsObject();
                sources?.Add(f, doc);
                return doc;
            })
            .OrderBy(d => d["file"]?.GetValue<string>() ?? "", StringComparer.OrdinalIgnoreCase).ToList();
        if (sources is not null) onLoad!(new Snapshot(name, map.Info, sources.Values));
        var (owner, application) = PickFactOwners(docs);
        AddSources(map, docs, owner, modules);
        foreach (var (moduleName, m) in modules)
            if (!KnownApplication(m["application"]) && application.TryGetValue(moduleName, out var app))
                m["application"] = app.DeepClone();
        map.Modules = modules.Values.Where(m => m["external"]?.GetValue<bool>() != true).ToList();
        return map;
    }

    static bool KnownApplication(JsonNode? app) => S(app) is { Length: > 0 } a && a != "(no application)";

    // Order-insensitive: a package and its extracted modules list the same facts in another order (older maps
    // did too).
    static string FactContent(JsonObject f) =>
        Canonical(new JsonObject(f.Where(p => p.Key != "application")
            .Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))));

    // The project name (the one folder when none is given) and its map folder; a missing map is an error with the
    // closest names.
    static (string Project, string Folder) ResolveMapFolder(string? project)
    {
        if (project is null)
        {
            var here = Path.Combine(Environment.CurrentDirectory, ".oml", "map.json");
            if (File.Exists(here)) project = JsonNode.Parse(File.ReadAllText(here))?["project"]?.GetValue<string>();
            else if (Directory.Exists(Root)
                && Directory.GetDirectories(Root).Where(d => File.Exists(Path.Combine(d, "project.json")))
                .ToList() is { Count: 1 } only)
                project = Path.GetFileName(only[0]);
        }
        if (project is null)
            throw new CommandException("Which project? This folder has no .oml/map.json.", 2,
                "Give --project <name>, or list the maps: oml map list");
        var folder = Path.Combine(Root, project);
        var projectFile = Path.Combine(folder, "project.json");
        if (!File.Exists(projectFile))
        {
            // The maps there are: the closest names, else every one, so a misspelt --project gets the right name (oml
            // map list too).
            var names = MapNames();
            var close = StudioBridge.Closest(project, names)
                .Where(n => !n.Equals(project, StringComparison.OrdinalIgnoreCase)).ToArray();
            throw new CommandException($"No map named '{project}'."
                + (close.Length > 0 ? $" Closest: {string.Join(", ", close)}." : names.Count > 0
                    ? $" Maps: {string.Join(", ", names)}." : " There is no map yet."), 1,
                close.Length > 0
                    ? $"Give --project {close[0]} (oml map list lists the maps), or build it: oml map build {project} --in <folder of the project's .oap files>"
                : names.Count > 0
                    ? $"Give --project with one of them (oml map list), or build it: oml map build {project} --in <folder of the project's .oap files>"
                : $"Build it: oml map build {project} --in <folder of the project's .oap files>");
        }
        return (project, folder);
    }

    // The facts' owner per module and the application each module is known by.
    static (Dictionary<string, (JsonObject Doc, JsonObject Fact)> Owner, Dictionary<string,
        JsonNode> Application) PickFactOwners(List<JsonObject> docs)
    {
        // One module in two inputs (an .oap and the same module extracted or pulled next to it) counts once: the facts
        // of the newest input win, so the map neither repeats the module nor fails on it. A lone .oml knows no
        // application; the winner then keeps the application another input names. Only copies that differ are reported.
        var owner = new Dictionary<string, (JsonObject Doc, JsonObject Fact)>(StringComparer.OrdinalIgnoreCase);
        var application = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in docs)
            foreach (var f in doc["facts"]!.AsArray().OfType<JsonObject>())
            {
                var name = S(f["name"]);
                if (KnownApplication(f["application"])) application.TryAdd(name, f["application"]!);
                if (!owner.TryGetValue(name, out var have)
                    || (doc["mtime"]?.GetValue<long>() ?? 0) > (have.Doc["mtime"]?.GetValue<long>() ?? 0))
                    owner[name] = (doc, f);
            }
        foreach (var (name, (_, fact)) in owner)
            if (!KnownApplication(fact["application"]) && application.TryGetValue(name, out var app))
                fact["application"] = app.DeepClone();
        return (owner, application);
    }

    // Reads every source document into the map: stale and missing inputs, modules, edges, and the facts each module's
    // owner holds.
    static void AddSources(Map map, List<JsonObject> docs, Dictionary<string, (JsonObject Doc, JsonObject Fact)> owner,
        Dictionary<string, JsonObject> modules)
    {
        var edges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in docs)
        {
            var input = doc["file"]!.GetValue<string>();
            if (!File.Exists(input)) map.Missing.Add(input);
            else if (new FileInfo(input) is var fi
                && (fi.Length != doc["size"]?.GetValue<long>()
                    || fi.LastWriteTimeUtc.Ticks != doc["mtime"]?.GetValue<long>())) map.Stale.Add(input);
            // A file oml map build read with an older schema (MapBuild.Schema) lacks function or $actions calls (3),
            // the paths of calls to screen and block actions (4) or the uses outside the flows (5): its facts are used,
            // and every answer says to rebuild (map build reads such files again). The same rule as oml doctor's map
            // line (OtherSchemaThan, Doctor.cs).
            if (OtherSchemaThan(S(doc["schema"]))) map.Old.Add(input);
            foreach (var m in doc["modules"]!.AsArray().OfType<JsonObject>())
            {
                var name = m["name"]!.GetValue<string>();
                // An own module wins over the same module seen from outside (a reference of another input), and of two
                // own copies the one of the newest input (the facts' owner) wins.
                var own = m["external"]?.GetValue<bool>() != true;
                if (!modules.TryGetValue(name, out var have) || have["external"]?.GetValue<bool>() == true
                    || own && owner.TryGetValue(name, out var o) && ReferenceEquals(o.Doc, doc)) modules[name] = m;
            }
            foreach (var edge in doc["edges"]!.AsArray().OfType<JsonObject>())
            {
                // Only the chosen copy can describe a module's dependencies. Keep edges with no matching facts.
                if (owner.TryGetValue(S(edge["from"]), out var source) && !ReferenceEquals(source.Doc, doc)) continue;
                if (edges.Add(edge.ToJsonString())) map.Edges.Add(edge);
            }
            foreach (var f in doc["facts"]!.AsArray().OfType<JsonObject>())
            {
                var won = owner[S(f["name"])];
                // The file a module command can open: the facts' own input when it is an .oml, else another .oml that
                // holds it.
                if (input.EndsWith(".oml", StringComparison.OrdinalIgnoreCase)
                    && (ReferenceEquals(won.Fact, f) || !map.Files.ContainsKey(S(f["name"]))))
                    map.Files[S(f["name"])] = input;
                if (!ReferenceEquals(won.Fact, f))
                {
                    if (FactContent(f) != FactContent(won.Fact))
                        map.Repeated.Add(
                            $"{S(f["name"])} ({Path.GetFileName(input)}; read from the newer {Path.GetFileName(won.Doc["file"]!.GetValue<string>())})");
                    continue;
                }
                map.Facts.Add(f);
                map.SourceOf[S(f["name"])] = doc;
                foreach (var flow in f["flows"]!.AsArray().OfType<JsonObject>())
                    map.Flows.Add(
                        new FlowRef(f["name"]!.GetValue<string>(), f["application"]?.GetValue<string>() ?? "", flow));
                foreach (var use in Each(f["otherUses"]))
                    map.Uses.Add(
                        new FlowRef(f["name"]!.GetValue<string>(), f["application"]?.GetValue<string>() ?? "", use));
            }
        }
    }

    // Canonical JSON text: object keys sorted, array items sorted by their own canonical text.
    static string Canonical(JsonNode? n) => n switch
    {
        JsonObject o => "{"
            + string.Join(",",
                o.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => JsonValue.Create(p.Key)!.ToJsonString() + ":" + Canonical(p.Value))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Canonical).Order(StringComparer.Ordinal)) + "]",
        null => "null",
        _ => n.ToJsonString(),
    };

    // The schema oml map build writes (MapBuild.Schema in Core).
    const string MapSchema = "5";

    // Calls that run or name another action: a call node, a function in an expression (in a flow, or on a screen or
    // block), a JavaScript node's $actions, a property or node that names it.
    static bool RunsAction(JsonObject call) =>
        S(call["type"]) is "action" or "function" or "javascript" or "expression" or "reference";

    static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static IEnumerable<JsonObject> Each(JsonNode? array) => (array as JsonArray)?.OfType<JsonObject>() ?? [];
    // An API's methods by name: older maps stored them in the model's changing order.
    static IEnumerable<JsonObject> Methods(JsonNode? api) => Each(api?["methods"])
        .OrderBy(m => S(m["name"]), StringComparer.Ordinal).ThenBy(m => m.ToJsonString(), StringComparer.Ordinal);
    static IEnumerable<string> Strings(JsonNode? array) => (array as JsonArray)?.Select(S).Where(s => s.Length > 0)
        ?? [];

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
            o["stale"] =
                $"{map.Stale.Count} input file(s) changed and {map.Missing.Count} are gone since the map was built. Run: oml map build {map.Project}";
        if (map.Old.Count > 0)
            o["stale"] = (o["stale"] is null ? "" : S(o["stale"]) + " ")
                + $"{map.Old.Count} input file(s) were read by an older oml: their calls may leave out actions used as functions in expressions, $actions calls of JavaScript nodes, which screen or block action a call runs (so same-named screen actions look like one action), and uses outside the flows (screen and block expressions, properties). Run: oml map build {map.Project}";
        if (map.Repeated.Count > 0)
            o["repeated"] =
                $"{map.Repeated.Count} module(s) differ between inputs; the newest input is used: {string.Join(", ", map.Repeated)}";
        return o;
    }

    static int Print(Map map, JsonObject body)
    {
        var output = Freshness(map);
        foreach (var (k, v) in body) output[k] = v?.DeepClone();
        TerminalOutput.PrintNode(output);
        return 0;
    }

}
