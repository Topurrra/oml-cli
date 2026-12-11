using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class Migrate
{
    // The old module's static entities with their records, as inspect gives them (identifier, attribute -> value
    // expression).
    internal static Dictionary<string, IReadOnlyList<(string Id, IReadOnlyDictionary<string, string> Values)>>
        StaticRecords(JsonNode? inspect) =>
        (inspect?["staticEntities"] as JsonArray ?? []).OfType<JsonObject>().Where(e => S(e, "name") is not null)
            .ToDictionary(
                e => S(e, "name")!,
                e =>
                    (IReadOnlyList<(string, IReadOnlyDictionary<string, string>)>)(e["records"] as JsonArray ?? [])
                        .OfType<JsonObject>()
                .Where(rec => S(rec, "identifier") is not null)
                .Select(
                    rec =>
                        (S(
                            rec,
                            "identifier")!, (IReadOnlyDictionary<string, string>)(rec["values"] as JsonObject ?? [])
                                .Where(kv => kv.Value is JsonValue)
                    .ToDictionary(kv => kv.Key, kv => kv.Value!.ToString(), StringComparer.OrdinalIgnoreCase)))
                        .ToList(), StringComparer.OrdinalIgnoreCase);

    // The old module's entities with their special attributes, as inspect gives them (a Combo Box's Source Entity
    // becomes an aggregate of it).
    internal static Dictionary<string, ScreenTranslator.EntityInfo> EntityInfos(JsonNode? inspect) =>
        Rows(inspect, "entities").Where(e => S(e, "name") is not null)
            .GroupBy(e => S(e, "name")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g =>
                    new ScreenTranslator.EntityInfo(
                        S(g.First(), "kind") == "StaticEntity",
                        S(g.First(), "identifier") ?? "Id",
                S(g.First(), "labelAttribute"), S(g.First(), "orderByAttribute"), S(g.First(), "isActiveAttribute")),
                    StringComparer.OrdinalIgnoreCase);

    // The server actions the translated screens call and their outputs: the old module's server and service actions
    // (copied, same name) and the entity wrappers (in the old module: Create and CreateOrUpdate return the new Id).
    internal static Dictionary<string, IReadOnlyDictionary<string, string>> ServerOutputs(JsonNode? inspect, Result r)
    {
        var map = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in new[] { "serverActions", "serviceActions" })
            foreach (var a in (inspect?[key] as JsonArray ?? []).OfType<JsonObject>())
                if (S(a, "name") is { } n && !r.WrapperMap.ContainsValue(n))
                    map[n] = (a["outputs"] as JsonArray ?? []).OfType<JsonObject>().Where(o => S(o, "name") is not null)
                        .ToDictionary(
                            o => S(o, "name")!, o => S(o, "type") ?? "Text", StringComparer.OrdinalIgnoreCase);
        foreach (var (entityAction, wrapper) in r.WrapperMap)
        {
            var entity =
                r.EntityNames.OrderByDescending(e => e.Length)
                    .FirstOrDefault(
                        e => entityAction.EndsWith(e, StringComparison.Ordinal) && entityAction.Length > e.Length);
            var returnsId = entityAction.StartsWith("Create", StringComparison.Ordinal);
            map[$"{r.OldName}.{wrapper}"] = returnsId && entity is not null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Id"] = entity + " Identifier"
                } : new Dictionary<string, string>();
        }
        return map;
    }

    // What an OnException action did, in a few words per handler ("AllExceptions: navigate to InternalError").
    internal static string HandlerSummary(JsonObject export)
    {
        var nodes = ((export["flow"] as JsonObject)?["nodes"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var byName =
            nodes.Where(n => S(n, "name") is not null).GroupBy(n => S(n, "name")!)
                .ToDictionary(g => g.Key, g => g.First());
        var parts = new List<string>();
        foreach (var h in nodes.Where(n => S(n, "kind") == "exceptionHandler"))
        {
            var steps = new List<string>();
            for (var (next, guard) =
                (S(h, "next"), 0); next is not null && next != "End" && byName.TryGetValue(next, out var n)
                && guard < 12; next = S(n, "next"), guard++)
                steps.Add(S(n, "kind") switch
                {
                    "destination" => "navigate to " + S(n, "screen"),
                    "execute" => "call " + (S(n, "action") ?? S(n, "_ref")),
                    "raiseException" => "raise " + S(n, "exception"),
                    var k => k ?? "node",
                });
            parts.Add($"{S(h, "exception")}: {(steps.Count > 0 ? string.Join(", ", steps) : "nothing")}");
        }
        return parts.Count > 0 ? string.Join("; ", parts) : "no exception handler";
    }

    // The old module's UI flow OnException actions (inspect uiFlows), translated like screen actions into entries of
    // the spec's onException. A flow of the same name that already has one in the template keeps the template's
    // (Reactive templates handle sign-in and errors there, and apply would reuse a same-named one without the old
    // nodes): a note says what the old one did. One that cannot be translated, or that navigates to a screen the new
    // module will not have, is a note too: a wrong handler is worse than the module's global one.
    internal static List<JsonObject> OnExceptionHandlers(
        List<string> notes,
        JsonNode? inspect,
        JsonNode? template,
        List<Item> items,
        Func<IReadOnlyList<string>, IReadOnlyDictionary<string, JsonObject>> export, ScreenTranslator.Context context)
    {
        var result = new List<JsonObject>();
        var old =
            Rows(inspect, "uiFlows").Where(f => S(f, "name") is not null && S(f, "onException") is not null)
                .Select(f => (flow: S(f, "name")!, name: S(f, "onException")!)).ToList();
        if (old.Count == 0) return result;
        var taken = Rows(template, "uiFlows").Where(f => S(f, "name") is not null && S(f, "onException") is not null)
            .GroupBy(f => S(f, "name")!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => S(g.First(), "onException")!, StringComparer.OrdinalIgnoreCase);
        var screens =
            items.Where(i => i.S.Kind == "Screen" && i.Spec is not null).Select(i => S(i.Spec!, "name"))
                .Concat(Rows(template, "screens").Select(x => S(x, "name")))
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var exported = export(old.Select(h => $"{h.flow}/{h.name}").ToList());
        foreach (var (flow, name) in old)
        {
            var e = exported.GetValueOrDefault($"{flow}/{name}") ?? new JsonObject
            {
                ["error"] = "no result from oml export"
            };
            var did = S(e, "error") is { } err ? $"(oml export could not read it: {err})" : HandlerSummary(e);
            if (taken.TryGetValue(flow, out var theirs))
            {
                notes.Add(
                    $"The template's {flow}/{theirs} stays the exception handler of {flow}. The old {flow}/{name} did: {did}. If it did more than the template's (logging, a special screen), add that to {theirs} by hand.");
                continue;
            }
            var t = ScreenTranslator.TranslateOnException(e, context);
            if (t.Spec is null)
            {
                notes.Add(
                    $"The old {flow}/{name} was not translated ({string.Join(" ", t.Todo).TrimEnd('.')}); it did: {did}. Build the OnException of {flow} by hand.");
                continue;
            }
            var missing =
                ((t.Spec["nodes"] as JsonArray) ?? []).OfType<JsonObject>().Where(n => S(n, "kind") == "destination")
                    .Select(n => S(n, "screen")).OfType<string>()
                .Where(sc => !screens.Contains(sc)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (missing.Count > 0)
            {
                notes.Add(
                    $"The old {flow}/{name} navigates to {string.Join(", ", missing)}, which the new module will not have, so it is not added: {did}. Add the screen, or point the handler at one the new module has.");
                continue;
            }
            notes.AddRange(t.Todo);
            result.Add(t.Spec);
        }
        return result;
    }

    // The old module's server functions (inspect marks them function: true).
    internal static HashSet<string> ServerFunctionNames(JsonNode? inspect) =>
        Rows(inspect, "serverActions")
            .Where(a => a["function"] is JsonValue f && f.GetValueKind() == System.Text.Json.JsonValueKind.True)
            .Select(a => S(a, "name")).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    // The answer of `oml export <old> ServerAction:A ServerAction:B ...` by name (one name gives an object, several an
    // array); a missing one is an error.
    internal static Dictionary<string, JsonObject> ExportActions(JsonNode? output, IReadOnlyList<string> names)
    {
        var entries =
            output is JsonArray arr && arr.Count == names.Count ? arr.ToArray() : names.Count == 1
            && output is JsonObject ? [output] : null;
        var map = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < names.Count; i++)
            map[names[i]] = entries?[i] as JsonObject ?? new JsonObject { ["error"] = "no result from oml export" };
        return map;
    }

    static readonly HashSet<string> ClientFunctionKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "assign",
        "if",
        "switch",
        "foreach",
        "comment",
        "execute"
    };
    static readonly string[] FlowNameKeys =
        ["kind", "name", "next", "true", "false", "cycle", "otherwise", "action", "_path", "_ref", "type"];

    // Every expression text of an exported node (assignment targets too), not its names and connectors.
    static IEnumerable<string> NodeTexts(JsonNode? n, string? key = null)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var (k, v) in o)
                {
                    if (FlowNameKeys.Contains(k)) continue;
                    if (k == "assign" && v is JsonObject map) foreach (var (target, _) in map) yield return target;
                    foreach (var t in NodeTexts(v, k)) yield return t;
                }
                break;
            case JsonArray a: foreach (var x in a) foreach (var t in NodeTexts(x, key)) yield return t; break;
            case JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String:
                yield return v.ToString();
                break;
        }
    }

    static readonly System.Text.RegularExpressions.Regex FunctionCall =
        new(@"(?<![\w.])([A-Za-z_]\w*)\s*\(", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    static readonly System.Text.RegularExpressions.Regex ServerOnly =
        new(
            @"(?<![\w.])(Site\.\w+|Session\.\w+|Check\w+Role\s*\()",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // Server functions that screens call in the browser. A Reactive screen runs there and cannot call a server
    // function, so each one becomes a client function of the same name, as Service Studio's converter does, when its
    // flow can run in the browser: Assign, If, Switch, For Each, comments and calls of other functions copied the same
    // way, and no Site property, session variable or role check. (The converter puts a mock body in the others; a mock
    // returns wrong values without a word, so here they are a Todo instead.) The functions they call are exported too.
    // Returns the copies, and why for each function that is not copied.
    internal static (List<JsonObject> Copies, Dictionary<string, string> Refused) ClientFunctions(
        IEnumerable<string> wanted,
        Func<IReadOnlyList<string>, IReadOnlyDictionary<string, JsonObject>> export, IReadOnlySet<string> functions)
    {
        var exported = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        var callees = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var queue = wanted.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        for (var round = 0; queue.Count > 0 && round < 20; round++)
        {
            var got = export(queue);
            queue = [];
            foreach (var (fn, e) in got)
            {
                exported[fn] = e;
                var nodes = (e["flow"] as JsonObject)?["nodes"] as JsonArray ?? [];
                var called =
                    nodes.OfType<JsonObject>().Where(n => S(n, "kind") == "execute").Select(n => S(n, "action"))
                        .OfType<string>()
                    .Concat(NodeTexts(nodes).SelectMany(t => FunctionCall.Matches(t).Select(m => m.Groups[1].Value)))
                    .Where(functions.Contains).Distinct(StringComparer.OrdinalIgnoreCase)
                        .Where(c => !c.Equals(fn, StringComparison.OrdinalIgnoreCase)).ToList();
                callees[fn] = called;
                foreach (var c in called)
                    if (!exported.ContainsKey(c) && !got.ContainsKey(c)
                        && !queue.Contains(c, StringComparer.OrdinalIgnoreCase)) queue.Add(c);
            }
        }
        var refused = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fn, e) in exported)
        {
            if (S(e, "error") is { } err) { refused[fn] = $"oml export could not read it: {err}"; continue; }
            var flow = e["flow"] as JsonObject;
            if (flow?["complete"] is not JsonValue c || c.GetValueKind() != System.Text.Json.JsonValueKind.True)
            {
                refused[fn] =
                    "its flow could not be read completely"
                    + ((flow?["unsupported"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault() is { } u
                    ? $" ({S(u, "why")})" : "");
                continue;
            }
            var nodes = (flow["nodes"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            if (nodes.FirstOrDefault(n => !ClientFunctionKinds.Contains(S(n, "kind") ?? "")) is { } bad)
            {
                refused[fn] = $"its {S(bad, "kind")} node {S(bad, "name")} runs on the server";
                continue;
            }
            if (nodes.FirstOrDefault(
                n => S(n, "kind") == "execute" && !functions.Contains(S(n, "action") ?? "")) is { } call)
            {
                refused[fn] = $"it calls the server action {S(call, "action") ?? S(call, "_ref")}";
                continue;
            }
            if (NodeTexts(new JsonArray(nodes.Select(n => (JsonNode?)n.DeepClone()).ToArray()))
                .Select(t => ServerOnly.Match(t)).FirstOrDefault(m => m.Success) is { } so)
            { refused[fn] = $"it reads {so.Value.TrimEnd('(', ' ')}, which only the server has"; continue; }
        }
        // A function that calls one that is not copied is not copied either.
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (fn, called) in callees)
                if (!refused.ContainsKey(fn) && called.FirstOrDefault(refused.ContainsKey) is { } no)
                {
                    refused[fn] = $"it calls {no}, which is not copied ({refused[no]})";
                    changed = true;
                }
        }
        var copies = new List<JsonObject>();
        foreach (var (fn, e) in exported.Where(kv => !refused.ContainsKey(kv.Key))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var o = new JsonObject
            {
                ["name"] = S(e, "name") ?? fn,
                ["function"] = true,
                ["description"] =
                    $"The server function {S(e, "name") ?? fn}, copied for the browser: a Reactive screen cannot call a server function (oml migrate)."
            };
            foreach (var key in new[] { "inputs", "outputs", "locals" }) if (e[key] is JsonArray { Count: > 0 } vars)
                o[key] = vars.DeepClone();
            var flow = new JsonArray();
            foreach (var n in ((e["flow"] as JsonObject)!["nodes"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var copy = (JsonObject)n.DeepClone();
                copy.Remove("_path"); copy.Remove("_ref");
                flow.Add(copy);
            }
            o["flow"] = flow;
            copies.Add(o);
        }
        return (copies, refused);
    }
}
