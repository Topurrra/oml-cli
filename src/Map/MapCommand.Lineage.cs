using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Cli;

namespace OmlCli.Map;

static partial class MapCommand
{
    // A link in the data: where a value comes from and where it goes, as Service Studio sees it in the flows.
    internal sealed record Link(string From, string To, string Via);

    static readonly Regex NodeRef =
        new(@"\b([A-Za-z_][A-Za-z0-9_]*)((?:\.[A-Za-z_][A-Za-z0-9_]*)+)", RegexOptions.CultureInvariant);

    static readonly Regex Bare =
        new(@"(?<![\w.""])([A-Za-z_][A-Za-z0-9_]*)(?![\w.(""])", RegexOptions.CultureInvariant);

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
            var restNodes = calls.Where(c => S(c["type"]) == "rest")
                .ToDictionary(c => S(c["node"]), c => S(c["api"]) + "." + S(c["target"]),
                    StringComparer.OrdinalIgnoreCase);
            var actionNodes = calls.Where(c => S(c["type"]) == "action")
                .GroupBy(c => S(c["node"]), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => $"action:{S(g.First()["module"])}.{S(g.First()["target"])}",
                    StringComparer.OrdinalIgnoreCase);
            // Nodes whose output is records of an entity: aggregates (List.Current.<Entity>.<Attr>) and entity Get
            // actions (Record.<Entity>.<Attr>).
            var entityNodes = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in Each(flow["reads"])) entityNodes[S(r["node"])] = Strings(r["entities"]).ToArray();
            foreach (var c in calls.Where(c => S(c["type"]) == "entity" && S(c["op"]) == "get"))
                entityNodes[S(c["node"])] = [S(c["entity"])];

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
                var target = S(c["type"]) == "rest" ? $"api:{S(c["api"])}.{S(c["target"])}"
                    : $"action:{S(c["module"])}.{S(c["target"])}";
                foreach (var (param, value) in (c["args"] as JsonObject) ?? [])
                    foreach (var source in Sources(S(value)))
                        raw.Add(new Link(source, $"{target}.in:{param}", via));
            }
            // Entity writes: the record passed to Create/Update, and what was assigned into it.
            foreach (var c in calls.Where(c => S(c["type"]) == "entity"
                && S(c["op"]) is "create" or "update" or "createOrUpdate"))
            {
                var entity = S(c["entity"]);
                var record = S((c["args"] as JsonObject)?["Source"]);
                if (record.Length == 0) continue;
                foreach (var a in Each(flow["assigns"]))
                {
                    var to = S(a["to"]);
                    if (!to.StartsWith(record + ".", StringComparison.OrdinalIgnoreCase)) continue;
                    var attribute = to.Split('.')[^1];
                    foreach (var source in Sources(S(a["value"])))
                        raw.Add(new Link(source, $"entity:{entity}.{attribute}", via));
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

    // Replaces action ends with what they carry, by path prefix: a caller reading Wrapper.Customer.CustomerId reads
    // what the wrapper assigned to Customer (api:CrmApi.GetClient.out:Response) plus .CustomerId. Four passes reach
    // through wrappers of wrappers. Only links between APIs and entities are kept. Each pass looks the partner links up
    // by path (an index of every dotted prefix), not by scanning every link for every link: that scan was quadratic and
    // hung `map data`, `map api` and `mock` on maps of about 100 modules.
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
            var byTo = all.Where(k => k.To.StartsWith("action:", StringComparison.Ordinal))
                .ToLookup(k => k.To, StringComparer.OrdinalIgnoreCase);
            var byFromPrefix = all.Where(k => k.From.StartsWith("action:", StringComparison.Ordinal))
                .SelectMany(k => Prefixes(k.From).Select(p => (p, k)))
                    .ToLookup(x => x.p, x => x.k, StringComparer.OrdinalIgnoreCase);
            var fresh = new List<Link>();
            void Add(Link link)
            {
                if (seen.Add((link.From.ToLowerInvariant(), link.To.ToLowerInvariant()))) fresh.Add(link);
            }
            foreach (var l in all)
            {
                if (l.From.StartsWith("action:", StringComparison.Ordinal) && l.From.Contains(".out:"))
                    foreach (var prefix in Prefixes(l.From))
                        foreach (var k in byTo[prefix])
                            Add(new Link(k.From + l.From[k.To.Length..], l.To, k.Via + " -> " + l.Via));
                if (l.To.StartsWith("action:", StringComparison.Ordinal) && l.To.Contains(".in:"))
                    foreach (var k in byFromPrefix[l.To])
                        Add(new Link(l.From + k.From[l.To.Length..], k.To, l.Via + " -> " + k.Via));
            }
            if (fresh.Count == 0) break;
            all.AddRange(fresh);
        }
        return all.Where(l => !l.From.StartsWith("action:", StringComparison.Ordinal)
            && !l.To.StartsWith("action:", StringComparison.Ordinal)).ToList();
    }

    static List<Link> Links(Map map) => Links(map.Flows.Select(f => (f.Module, f.Flow)));

    // For oml map mock: the facts of every module and the resolved links; a CommandException says why the map cannot be
    // read.
    internal sealed record Facts(string Project, List<JsonObject> Modules, List<Link> Links);

    internal static Facts LoadFacts(string? project)
    {
        var map = Load(project);
        return new Facts(map.Project, map.Facts, Links(map));
    }

    static int Data(Map map, string entity)
    {
        var writers =
            map.Flows.SelectMany(f => Each(f.Flow["calls"])
                .Where(c => S(c["type"]) == "entity" && Is(S(c["entity"]), entity) && S(c["op"]) != "get")
            .Select(c => (JsonNode)new JsonObject { ["flow"] = f.Id, ["op"] = S(c["op"]) })).ToArray();
        var readers =
            map.Flows.Where(f => Each(f.Flow["reads"]).Any(r => Strings(r["entities"]).Any(e => Is(e, entity)))
                || Each(f.Flow["calls"])
                    .Any(c => S(c["type"]) == "entity" && Is(S(c["entity"]), entity) && S(c["op"]) == "get"))
            .Select(f => (JsonNode)JsonValue.Create(f.Id)!).ToArray();
        var launches =
            map.Facts.SelectMany(f => Each(f["processes"]).Where(p => Is(S(p["launchOn"]?["entity"]), entity))
            .Select(p =>
                (JsonNode)new JsonObject
                {
                    ["process"] = S(p["name"]),
                    ["module"] = S(f["name"]),
                    ["on"] = S(p["launchOn"]?["event"])
                })).ToArray();
        var links = Links(map);
        var prefix = $"entity:{entity}.";
        var into = links.Where(l => l.To.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(l =>
                (JsonNode)new JsonObject { ["attribute"] = l.To[prefix.Length..], ["from"] = l.From, ["via"] = l.Via })
                .ToArray();
        var outOf = links.Where(l => l.From.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(l =>
                (JsonNode)new JsonObject { ["attribute"] = l.From[prefix.Length..], ["to"] = l.To, ["via"] = l.Via })
                .ToArray();
        var definedIn = map.Facts.Where(f => Each(f["entities"]).Any(e => Is(S(e["name"]), entity)))
            .Select(f => S(f["name"])).ToArray();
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

    static int Api(Map map, string text)
    {
        var (apiName, method) = Split(text);
        var defs = map.Facts.SelectMany(f => Each(f["restConsumed"])
            .Where(a => apiName is null || Is(S(a["name"]), apiName))
            .SelectMany(a => Methods(a).Where(m => Is(S(m["name"]), method))
                .Select(m => (module: S(f["name"]), api: S(a["name"]), method: m)))).ToList();
        if (defs.Count == 0 && Exposed(map, text) is { } exposed) return exposed;
        if (defs.Count == 0)
        {
            // An API's name instead of one of its methods: name the methods to use.
            var methods = map.Facts.SelectMany(f => Each(f["restConsumed"])).Where(a => Is(S(a["name"]), text))
                .SelectMany(a => Methods(a).Select(m => S(a["name"]) + "." + S(m["name"])))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (methods.Count > 0)
                throw new CommandException(
                    $"'{text}' is a consumed REST API, not a method. Its methods: {string.Join(", ", methods)}.", 1,
                    $"oml map api {methods[0]}");
            throw new CommandException($"No REST method named '{text}' in the map, consumed or exposed.", 1,
                "Use Api.Method, such as CrmApi.GetClient. List them: oml map brief");
        }
        if (defs.Count > 1 && defs.Select(d => d.api).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            throw new CommandException(
                $"'{text}' is a method of several APIs: {string.Join(", ", defs.Select(d => d.api + "." + method).Distinct())}.",
                2, "Write it as Api.Method.");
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
            ["calledBy"] =
                new JsonArray(
                    callers.Select(c =>
                        (JsonNode)new JsonObject
                        {
                            ["flow"] = c.flow.Id,
                            ["args"] = InInputOrder(c.call["args"], d.method["inputs"])
                        }).ToArray()),
            ["inputsFrom"] =
                new JsonArray(links.Where(l => l.To.StartsWith(key + ".in:", StringComparison.OrdinalIgnoreCase))
                .Select(l =>
                    (JsonNode)new JsonObject
                    {
                        ["input"] = l.To[(key.Length + 4)..],
                        ["from"] = l.From,
                        ["via"] = l.Via
                    }).ToArray()),
            ["outputsTo"] =
                new JsonArray(links.Where(l => l.From.StartsWith(key + ".out:", StringComparison.OrdinalIgnoreCase))
                .Select(l =>
                    (JsonNode)new JsonObject
                    {
                        ["output"] = l.From[(key.Length + 5)..],
                        ["to"] = l.To,
                        ["via"] = l.Via
                    }).ToArray()),
            ["chain"] = Chain(map, links, key),
        };
        return Print(map, body);
    }

    // A call's arguments in the method's input order, then by name (maps built before 2.4.0 stored them in the model's
    // changing order).
    static JsonObject? InInputOrder(JsonNode? args, JsonNode? inputs)
    {
        if (args is not JsonObject given) return null;
        var order = Each(inputs).Select(i => S(i["name"])).ToList();
        int At(string name) => order.FindIndex(n => Is(n, name)) is var i and >= 0 ? i : int.MaxValue;
        return new JsonObject(given.OrderBy(p => At(p.Key)).ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
    }

    // An EXPOSED REST method (or API) by name: the module that exposes it, verb and url, the flow that implements it
    // and what that flow calls, and the consumed methods in the map with the same verb and url. Null when nothing
    // matches.
    static int? Exposed(Map map, string text)
    {
        var (apiName, method) = Split(text);
        var all = map.Facts.SelectMany(f => Each(f["restExposed"])
            .SelectMany(a => Methods(a).Select(m => (module: S(f["name"]), api: S(a["name"]), method: m)))).ToList();
        var hits = all.Where(x => apiName is null ? Is(S(x.method["name"]), method) : Is(x.api, apiName)
            && Is(S(x.method["name"]), method)).ToList();
        if (hits.Count == 0)
        {
            var methods = all.Where(x => Is(x.api, text)).Select(x => x.api + "." + S(x.method["name"]))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (methods.Count == 0) return null;
            throw new CommandException(
                $"'{text}' is a REST API exposed by {all.First(x => Is(x.api, text)).module}, not a method. Its methods: {Few(methods)}.",
                1, $"oml map api {methods[0]}");
        }
        if (hits.Select(h => h.module + "." + h.api).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            throw new CommandException(
                $"'{text}' is a method of several exposed APIs: {Few(hits.Select(h => $"{h.api}.{S(h.method["name"])} ({h.module})").Distinct())}.",
                2, "Write it as Api.Method.");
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
        foreach (var target in Each(flow?.Flow["calls"])
            .Where(c => S(c["type"]) == "action" && !S(c["module"]).StartsWith('(')).Take(2))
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
            ["calls"] = new JsonArray(
                (Each(flow?.Flow["calls"])
                    .Select(c => S(c["type"]) == "entity" ? $"{S(c["entity"])} {S(c["op"])}" : S(c["type"]) == "rest"
                        ? $"{S(c["api"])}.{S(c["target"])} (REST)" : $"{S(c["module"])}.{S(c["target"])}")
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(s => (JsonNode)JsonValue.Create(s)!)).ToArray()),
            ["sameVerbAndUrlConsumedBy"] =
                new JsonArray(consumers.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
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
                if (l.To.StartsWith("api:", StringComparison.Ordinal))
                {
                    var next = l.To[..l.To.IndexOf(".in:", StringComparison.Ordinal)];
                    steps.Add(new JsonObject { ["from"] = l.From, ["to"] = l.To, ["via"] = l.Via });
                    if (seen.Add(next)) frontier.Enqueue(next);
                    continue;
                }
                // Into an entity: the processes launched on it, and every API that reads that attribute.
                var entityAttr = l.To["entity:".Length..];
                var entity = entityAttr.Split('.')[0];
                var launches =
                    map.Facts.SelectMany(f => Each(f["processes"]).Where(p => Is(S(p["launchOn"]?["entity"]), entity))
                        .Select(p => S(p["name"]) + " (on " + S(p["launchOn"]?["event"]) + ")")).ToArray();
                steps.Add(new JsonObject
                {
                    ["from"] = l.From,
                    ["to"] = l.To,
                    ["via"] = l.Via,
                    ["launches"] = launches.Length == 0 ? null
                    : new JsonArray(launches.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray())
                });
                foreach (var read in links.Where(r => Is(r.From, l.To)
                    && r.To.StartsWith("api:", StringComparison.Ordinal)))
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
