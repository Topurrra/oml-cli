using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.CodeHost;

// The tools a program can call, from each connector's own list (codemode_runtime/catalog.py, in the parts oml's
// programs use): resolve a path, search by word overlap, describe a tool or a namespace, list them all. Every text is
// whole (oml's never-cut patches of catalog.py are the behaviour here). Helper functions and snippets are not listed by
// search() under this host; describe("snippet:NAME") and run(NAME) work.
internal sealed class Catalog(Host host)
{
    public sealed record Entry(
        string Path,
        string Connector,
        string Name,
        string Original,
        string OriginalPath,
        string Description,
        JsonNode? InputSchema,
        JsonNode? OutputSchema);

    public static int DefaultLimit(string query) => Tokens(query).Count > 0 ? 10 : 50;

    Dictionary<string, Entry> Load(string connector)
    {
        var c = host.Connectors[connector];
        if (c.EnsureStartedAsync().GetAwaiter().GetResult() is { } why)
            throw new Gateway.ToolFail(
                "ConnectorUnavailable",
                $"the {connector} server is not available: {why}",
                "Check the connector's command in the config, or run: oml code doctor.");
        var entries = new Dictionary<string, Entry>();
        foreach (var t in c.Tools)
        {
            var original = PyJson.Str(t["name"]) ?? "";
            var name = McpConnector.Sanitize(original);
            entries[name] =
                new Entry(
                    connector + "." + name,
                    connector,
                    name,
                    original,
                    connector + "." + original,
                    PyJson.Str(t["description"]) ?? "",
                    t["inputSchema"],
                    t["outputSchema"]);
        }
        return entries;
    }

    public Entry Resolve(string path)
    {
        var dot = path.IndexOf('.');
        var connector = dot < 0 ? path : path[..dot];
        var tool = dot < 0 ? "" : path[(dot + 1)..];
        if (!host.Connectors.ContainsKey(connector))
            throw new Gateway.ToolFail(
                "UnknownTool",
                $"no namespace '{connector}'. Namespaces: {(host.Connectors.Count == 0 ? "(none)" : string.Join(", ", host.Connectors.Keys.Order(StringComparer.Ordinal)))}. Use search() to find tools.");
        var entries = Load(connector);
        if (entries.TryGetValue(tool, out var entry)) return entry;
        var close = Close(tool, entries.Keys).ToList();
        foreach (var e in entries.Values) if (e.Original == tool && !close.Contains(e.Name)) close.Insert(0, e.Name);
        var named = string.Join(", ", close.Select(c => connector + "." + c));
        throw new Gateway.ToolFail(
            "UnknownTool",
            $"no tool '{tool}' in '{connector}'.{(close.Count > 0 ? $" Did you mean: {named}?" : "")} Use search() to find tools.",
            close.Count > 0 ? $"Use one of: {named}. Or use search() to find tools."
                : $"Use search('{tool}') to find tools in '{connector}'.");
    }

    // difflib.get_close_matches(n=3, cutoff=0.5), by the same ratio.
    static IEnumerable<string> Close(string word, IEnumerable<string> options) =>
        options.Select(o => (o, Ratio(word, o))).Where(x => x.Item2 >= 0.5).OrderByDescending(x => x.Item2).Take(3)
            .Select(x => x.o);

    static double Ratio(string a, string b)
    {
        if (a.Length + b.Length == 0) return 1;
        var m = Matches(a, b);
        return 2.0 * m / (a.Length + b.Length);
    }

    static int Matches(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        int bestI = 0, bestJ = 0, best = 0;
        var len = new int[a.Length + 1, b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                if (a[i - 1] == b[j - 1] && (len[i, j] = len[i - 1, j - 1] + 1) > best)
                {
                    best = len[i, j];
                    bestI = i;
                    bestJ = j;
                }
        if (best == 0) return 0;
        return best + Matches(a[..(bestI - best)], b[..(bestJ - best)]) + Matches(a[bestI..], b[bestJ..]);
    }

    public string Signature(string path)
    {
        try { var e = Resolve(path); return Signature(e.Path, e.InputSchema, e.OutputSchema); }
        catch (Gateway.ToolFail) { return path + "(**args: Any) -> Any"; }
    }

    static readonly Dictionary<string, string> Primitives = new()
    {
        ["string"] = "str",
        ["integer"] = "int",
        ["number"] = "float",
        ["boolean"] = "bool",
        ["null"] = "None"
    };
    static readonly Regex ParamName = new("^[A-Za-z_][A-Za-z0-9_]*$");

    static string TypeOf(JsonNode? schema, int depth = 0)
    {
        if (depth > 6 || schema is not JsonObject s) return "Any";
        if (s["enum"] is JsonArray { Count: > 0 } en)
            return "Literal[" + string.Join(
                ", ", en.Select(v => PyJson.Str(v) is { } t ? "'" + t + "'" : v?.ToJsonString() ?? "None")) + "]";
        foreach (var key in new[] { "anyOf", "oneOf" })
            if (s[key] is JsonArray { Count: > 0 } options)
                return string.Join(" | ", options.Select(o => TypeOf(o, depth + 1)).Distinct());
        var kind =
            PyJson.Str(s["type"]) ?? (s["properties"] is not null ? "object" : s["items"] is not null ? "array" : null);
        return kind switch
        {
            "array" => "list[" + TypeOf(s["items"], depth + 1) + "]",
            "object" => s["additionalProperties"] is JsonObject extra && s["properties"] is null
                ? "dict[str, " + TypeOf(extra, depth + 1) + "]" : "dict",
            null => "Any",
            _ => Primitives.GetValueOrDefault(kind, "Any"),
        };
    }

    // schema_sig.signature(), every parameter (oml's patch: no cap).
    public static string Signature(string path, JsonNode? input, JsonNode? output)
    {
        var returns = output is JsonObject ? TypeOf(output) : "Any";
        if (input is not JsonObject schema) return $"{path}(**args: Any) -> {returns}";
        var props = schema["properties"] as JsonObject ?? new JsonObject();
        var required = (schema["required"] as JsonArray ?? []).Select(PyJson.Str).OfType<string>().ToList();
        var order = props.Select(p => p.Key).Where(required.Contains).ToList();
        order.AddRange(required.Where(r => !props.ContainsKey(r) && !order.Contains(r)));
        order.AddRange(props.Select(p => p.Key).Where(n => !required.Contains(n)));
        if (order.Count == 0)
        {
            var open =
                !(schema["additionalProperties"] is JsonValue ap && ap.TryGetValue<bool>(out var b) && !b)
                && !schema.ContainsKey("properties");
            return $"{path}({(open ? "**args: Any" : "")}) -> {returns}";
        }
        var named = new List<string>();
        var odd = new List<string>();
        foreach (var name in order)
        {
            var kind = props.ContainsKey(name) ? TypeOf(props[name], 1) : "Any";
            if (!ParamName.IsMatch(name)) odd.Add($"'{name}': {kind}");
            else if (required.Contains(name)) named.Add($"{name}: {kind}");
            else named.Add($"{name}: {kind} = {Default(props[name])}");
        }
        if (odd.Count > 0) named.Add("**{" + string.Join(", ", odd) + "}");
        return $"{path}({string.Join(", ", named)}) -> {returns}";
    }

    static string Default(JsonNode? prop) => prop is JsonObject p && p.ContainsKey("default")
        ? p["default"] switch
        {
            null => "None",
            var v when PyJson.IsString(v, out var s) => "'" + s + "'",
            JsonValue v when v.TryGetValue<bool>(out var b) => b ? "True" : "False",
            var v => v.ToJsonString()
        }
        : "...";

    static List<string> Tokens(string text)
    {
        text = Regex.Replace(text, "([a-z0-9])([A-Z])", "$1 $2");
        text = Regex.Replace(text, "([A-Z]+)([A-Z][a-z])", "$1 $2");
        return Regex.Matches(text.ToLowerInvariant(), "[a-z0-9]+").Select(m => m.Value).ToList();
    }

    static bool Related(string a, string b) => Math.Min(a.Length, b.Length) >= 3 && (a.Contains(b) || b.Contains(a));

    static int Score(List<string> wanted, HashSet<string> name, HashSet<string> text)
    {
        var score = 0;
        foreach (var token in wanted)
        {
            if (name.Contains(token)) score += 4;
            else if (name.Any(t => Related(token, t)))
            {
                score += 3;
                if (name.Any(t => t.StartsWith(token, StringComparison.Ordinal))) score += 1;
            }
            else if (text.Contains(token)) score += 2;
            else if (text.Any(t => Related(token, t))) score += 1;
        }
        return score;
    }

    static string Summary(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    JsonObject Hit(Entry e, bool full, bool detail)
    {
        var hit = new JsonObject
        {
            ["path"] = e.Path,
            ["signature"] = Signature(e.Path, e.InputSchema, e.OutputSchema),
            ["description"] = full ? e.Description : Summary(e.Description),
            ["policy"] = host.Policy.Decide(e.Path, null, e.OriginalPath).Action,
        };
        if (detail && CompactParams(e.InputSchema) is { Count: > 0 } p) hit["params"] = p;
        return hit;
    }

    static JsonObject CompactParams(JsonNode? schema)
    {
        var output = new JsonObject();
        if (schema is not JsonObject s || s["properties"] is not JsonObject props) return output;
        var required = (s["required"] as JsonArray ?? []).Select(PyJson.Str).ToHashSet();
        foreach (var (name, prop) in props)
        {
            if (prop is not JsonObject p)
            {
                output[name] = required.Contains(name) ? "required" : "optional";
                continue;
            }
            var parts = new List<string>();
            if (required.Contains(name)) parts.Add("required");
            if (p["enum"] is JsonArray { Count: > 0 } en)
                parts.Add(
                    "enum=" + string.Join(
                        "|", en.Select(v => PyJson.Str(v) is { } t ? "'" + t + "'" : v?.ToJsonString())));
            if (Summary(PyJson.Str(p["description"]) ?? "") is { Length: > 0 } d) parts.Add(d);
            output[name] = parts.Count > 0 ? string.Join("; ", parts) : PyJson.Str(p["type"]) ?? "any";
        }
        return output;
    }

    public (JsonArray Hits, int Total) Search(string query, int limit, string? ns, bool describe, bool full = false)
    {
        limit = Math.Max(1, limit);
        var wanted = Tokens(query);
        var rows = new List<(int Score, string Key, int Index, JsonObject Hit)>();
        if (ns == "helpers" && !host.Connectors.ContainsKey("helpers"))
        {
            foreach (var (score, hit) in HelperHits(wanted)) rows.Add((score, "", rows.Count, hit));
            rows.Sort((a, b) => a.Score != b.Score ? b.Score.CompareTo(a.Score) : a.Index.CompareTo(b.Index));
        }
        else if (ns is not null)
        {
            if (!host.Connectors.ContainsKey(ns))
                throw new Gateway.ToolFail(
                    "UnknownTool",
                    $"no namespace '{ns}'. Namespaces: {string.Join(", ", host.Connectors.Keys.Order(StringComparer.Ordinal))}.");
            foreach (var e in Load(ns).Values) Add(e);
            rows.Sort((a, b) => a.Score != b.Score ? b.Score.CompareTo(a.Score) : a.Index.CompareTo(b.Index));
        }
        else
        {
            foreach (var c in host.Connectors.Keys)
                try { foreach (var e in Load(c).Values) Add(e); }
                catch (Gateway.ToolFail) { } // an unavailable server lists nothing here; calling it says why
            foreach (var snippet in Snippets())
            {
                var name = PyJson.Str(snippet["name"]) ?? "";
                var description = PyJson.Str(snippet["description"]) ?? "";
                var score = Score(wanted, Tokens(name).ToHashSet(), Tokens(description).ToHashSet());
                if (score > 0 || wanted.Count == 0)
                    rows.Add(
                        (
                            score,
                            "~" + name,
                            rows.Count,
                            new JsonObject
                            {
                                ["path"] = "snippet:" + name,
                                ["signature"] = $"run('{name}', **args)",
                                ["description"] = full ? description : Summary(description),
                                ["policy"] = "allow"
                            }));
            }
            foreach (var (score, hit) in HelperHits(wanted)) rows.Add(
                (score, "~~" + PyJson.Str(hit["path"]), rows.Count, hit));
            rows.Sort((a, b) => a.Score != b.Score ? b.Score.CompareTo(a.Score) : string.CompareOrdinal(a.Key, b.Key));
        }
        return (new JsonArray(rows.Take(limit).Select(r => (JsonNode?)r.Hit).ToArray()), rows.Count);

        void Add(Entry e)
        {
            var text = Tokens(e.Description).ToHashSet();
            if (e.InputSchema?["properties"] is JsonObject props) foreach (var p in props.Take(40))
                text.UnionWith(Tokens(p.Key));
            var score = Score(wanted, Tokens(e.Path).ToHashSet(), text);
            if (score > 0 || wanted.Count == 0) rows.Add((score, e.Path, rows.Count, Hit(e, full, describe)));
        }
    }

    IEnumerable<JsonObject> Snippets()
    {
        var dir = Path.Combine(host.Home, "snippets");
        if (!Directory.Exists(dir)) yield break;
        foreach (var file in Directory.GetFiles(dir, "*.json").Order(StringComparer.Ordinal))
            if (PyJson.Parse(File.ReadAllText(file)) is JsonObject o) yield return o;
    }

    // helpers.describe_helpers, read without running them: each module's docstring and its public functions.
    static readonly Regex Def =
        new(
            @"^def ([A-Za-z_][A-Za-z0-9_]*)\((.*?)\):[^\n]*\n(?:[ \t]+(?:""""""(.*?)""""""|'''(.*?)'''))?",
            RegexOptions.Multiline | RegexOptions.Singleline);
    static readonly Regex ModuleDoc =
        new(@"\A(?:\s*#[^\n]*\n)*\s*(?:""""""(.*?)""""""|'''(.*?)''')", RegexOptions.Singleline);

    List<JsonObject> HelperModules()
    {
        var modules = new List<JsonObject>();
        foreach (var (name, source) in host.CurrentHelpers().OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var text = PyJson.Str(source) ?? "";
            var doc =
                ModuleDoc.Match(text) is { Success: true } m
                ? Summary(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : "";
            var functions = new JsonArray();
            foreach (Match f in Def.Matches(text))
            {
                if (f.Groups[1].Value.StartsWith('_')) continue;
                var fdoc = f.Groups[3].Success ? f.Groups[3].Value : f.Groups[4].Success ? f.Groups[4].Value : "";
                functions.Add(
                    new JsonObject
                    {
                        ["name"] = f.Groups[1].Value,
                        ["signature"] =
                            $"helpers.{name}.{f.Groups[1].Value}({string.Join(" ", f.Groups[2].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))})",
                        ["doc"] = Summary(fdoc)
                    });
            }
            modules.Add(new JsonObject { ["module"] = name, ["doc"] = doc, ["functions"] = functions });
        }
        return modules;
    }

    List<(int Score, JsonObject Hit)> HelperHits(List<string> wanted)
    {
        var hits = new List<(int, JsonObject)>();
        foreach (var module in HelperModules())
            foreach (var f in module["functions"] as JsonArray ?? [])
            {
                var signature = PyJson.Str(f!["signature"]) ?? "";
                var path = signature.Split('(')[0];
                var doc = PyJson.Str(f["doc"]) ?? "";
                var score =
                    Score(wanted, Tokens(path).ToHashSet(), Tokens(doc + " " + PyJson.Str(module["doc"])).ToHashSet());
                if (score > 0 || wanted.Count == 0)
                    hits.Add(
                        (
                            score,
                            new JsonObject
                            {
                                ["path"] = path,
                                ["signature"] = signature,
                                ["description"] = doc,
                                ["policy"] = "helper"
                            }));
            }
        return hits;
    }

    JsonObject DescribeHelper(string target)
    {
        var modules = HelperModules().ToDictionary(m => PyJson.Str(m["module"])!);
        var rest = target.Contains('.') ? target[(target.IndexOf('.') + 1)..] : "";
        var name = rest.Split('.')[0];
        var function = rest.Contains('.') ? rest[(rest.IndexOf('.') + 1)..] : "";
        if (name.Length == 0)
            return new JsonObject
            {
                ["kind"] = "helpers",
                ["modules"] = new JsonArray(modules.Values.Select(m => (JsonNode?)new JsonObject
                {
                    ["module"] = m["module"]?.DeepClone(),
                    ["doc"] = m["doc"]?.DeepClone(),
                    ["functions"] =
                        new JsonArray(
                            (m["functions"] as JsonArray ?? []).Select(f => (JsonNode?)PyJson.Str(f!["signature"]))
                                .ToArray()),
                }).ToArray())
            };
        if (!modules.TryGetValue(name, out var module))
            throw new Gateway.ToolFail(
                "UnknownTool",
                $"no helper module '{name}'. This project has: {(modules.Count == 0 ? "none" : string.Join(", ", modules.Keys.Order(StringComparer.Ordinal)))}.");
        if (function.Length == 0)
        {
            var o = new JsonObject { ["kind"] = "helper-module" };
            foreach (var (k, v) in module) o[k] = v?.DeepClone();
            return o;
        }
        foreach (var f in module["functions"] as JsonArray ?? [])
            if (PyJson.Str(f!["name"]) == function)
                return new JsonObject
                {
                    ["kind"] = "helper",
                    ["path"] = $"helpers.{name}.{function}",
                    ["signature"] = f["signature"]?.DeepClone(),
                    ["description"] = f["doc"]?.DeepClone(),
                    ["policy"] =
                        "A helper runs in the sandbox with the program. Each tool call it makes is decided by the policy, one by one.",
                };
        throw new Gateway.ToolFail(
            "UnknownTool",
            $"helpers.{name} has no function '{function}'. It has: {string.Join(", ", (module["functions"] as JsonArray ?? []).Select(f => PyJson.Str(f!["name"])))}.");
    }

    public JsonObject Describe(string target, bool compact)
    {
        if ((target == "helpers" || target.StartsWith("helpers.", StringComparison.Ordinal))
            && !host.Connectors.ContainsKey("helpers")) return DescribeHelper(target);
        if (target.StartsWith("snippet:", StringComparison.Ordinal))
        {
            var snippet = Stores.GetSnippet(host.Home, target["snippet:".Length..]);
            var o = new JsonObject { ["kind"] = "snippet" };
            foreach (var (k, v) in snippet) o[k] = v?.DeepClone();
            return o;
        }
        if (!target.Contains('.'))
        {
            if (!host.Connectors.ContainsKey(target))
                throw new Gateway.ToolFail(
                    "UnknownTool",
                    $"no namespace '{target}'. Namespaces: {string.Join(", ", host.Connectors.Keys.Order(StringComparer.Ordinal))}.");
            var entries = Load(target);
            return new JsonObject
            {
                ["kind"] = "namespace",
                ["namespace"] = target,
                ["tools"] =
                    new JsonArray(
                        entries.Values.Select(e => (JsonNode?)Signature(e.Path, e.InputSchema, e.OutputSchema))
                            .ToArray()),
                ["toolCount"] = entries.Count,
            };
        }
        var entry = Resolve(target);
        var output = new JsonObject
        {
            ["kind"] = "tool",
            ["path"] = entry.Path,
            ["signature"] = Signature(entry.Path, entry.InputSchema, entry.OutputSchema),
            ["description"] = compact ? Summary(entry.Description) : entry.Description,
            ["policy"] = host.Policy.Decide(entry.Path, null, entry.OriginalPath).Action,
        };
        if (compact) { if (CompactParams(entry.InputSchema) is { Count: > 0 } p) output["params"] = p; }
        else output["inputSchema"] = entry.InputSchema?.DeepClone();
        if (host.Policy.DependsOnArgs(entry.Path)) output["policyDependsOnArguments"] = true;
        if (entry.OutputSchema is not null && !compact) output["outputSchema"] = entry.OutputSchema.DeepClone();
        return output;
    }

    public JsonObject DescribeMany(List<string> targets, bool compact)
    {
        var output = new JsonObject();
        foreach (var t in targets)
        {
            try { output[t] = Describe(t, compact); }
            catch (Gateway.ToolFail f) { output[t] = new JsonObject { ["error"] = f.Error() }; }
        }
        return output;
    }

    public JsonArray List(string? ns)
    {
        var output = new JsonArray();
        foreach (var c in ns is null ? host.Connectors.Keys.ToList() : [ns])
        {
            if (!host.Connectors.ContainsKey(c)) throw new Gateway.ToolFail("UnknownTool", $"no namespace '{c}'.");
            foreach (var e in Load(c).Values)
            {
                var props = (e.InputSchema?["properties"] as JsonObject)?.Select(p => (JsonNode?)p.Key).ToArray() ?? [];
                var req =
                    (e.InputSchema?["required"] as JsonArray)?.Select(r => (JsonNode?)PyJson.Str(r)).ToArray() ?? [];
                output.Add(new JsonObject
                {
                    ["path"] = e.Path,
                    ["connector"] = e.Connector,
                    ["name"] = e.Name,
                    ["policy"] = host.Policy.Decide(e.Path, null, e.OriginalPath).Action,
                    ["params"] = new JsonArray(props),
                    ["required"] = new JsonArray(req),
                    ["description"] = Summary(e.Description),
                });
            }
        }
        return output;
    }
}
