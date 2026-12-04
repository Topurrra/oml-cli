using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.CodeHost;

// The policy as the Python runtime decides it (codemode_runtime/policy.py): deny, then ask, then allow, then the
// default; a rule is a glob over "connector.tool" (fnmatchcase: case matters, * crosses dots), or an object that also
// constrains arguments ({"tool": "oml.gated", "args": {"args.0": "lifetime"}}). OmlCodeMode 0add4d1's PolicyEngine has
// Python's order and case now, and decides as Python on plain rules, but its argument rules see top-level keys only (not
// args.0), its * stops at a line end, a non-string value is matched as raw text, and it has no [seq] or observe mode: on
// oml's rules for commands that are off it asks where Python denies. So oml decides here and hands the runtime the
// decision itself (see Gateway.Classify): the runtime's own engine then only maps that decision to allow, pause or deny.
internal sealed class PyPolicy
{
    internal sealed record Rule(string Tool, (string Path, string Glob)[] Args)
    {
        public bool Matches(IEnumerable<string> names, JsonNode? args)
        {
            if (!names.Any(n => Glob(n, Tool))) return false;
            foreach (var (path, pattern) in Args)
                if (!PyJson.Lookup(args, path, out var value) || !Glob(ArgText(value), pattern)) return false;
            return true;
        }

        public string Label => Args.Length == 0 ? Tool : Tool + " " + PyJson.Dumps(ArgsObject(), sortKeys: true);

        public JsonObject ArgsObject()
        {
            var o = new JsonObject();
            foreach (var (p, g) in Args) o[p] = g;
            return o;
        }

        public JsonNode ToJson() => Args.Length == 0 ? JsonValue.Create(Tool)! : new JsonObject { ["tool"] = Tool, ["args"] = ArgsObject() };
    }

    public sealed record Decision(string Action, string Rule, bool Enforced)
    {
        public string Effective => Enforced ? Action : "allow";
    }

    public string Mode { get; }
    public string Default { get; }
    public Rule[] Allow { get; }
    public Rule[] Ask { get; }
    public Rule[] Deny { get; }

    PyPolicy(string mode, string @default, Rule[] allow, Rule[] ask, Rule[] deny) { Mode = mode; Default = @default; Allow = allow; Ask = ask; Deny = deny; }

    public static PyPolicy From(JsonObject? raw)
    {
        raw ??= new JsonObject();
        var unknown = raw.Select(p => p.Key).Where(k => k is not ("mode" or "default" or "allow" or "ask" or "deny")).ToList();
        if (unknown.Count > 0) throw new HostError("ConfigError", "unknown policy key(s): " + string.Join(", ", unknown), "Valid keys: allow, ask, default, deny, mode", 2);
        var mode = PyJson.Str(raw["mode"]) ?? "enforce";
        if (mode is not ("enforce" or "observe")) throw new HostError("ConfigError", $"policy.mode must be one of enforce, observe, got '{mode}'", null, 2);
        var def = PyJson.Str(raw["default"]) ?? "ask";
        if (def is not ("allow" or "ask" or "deny")) throw new HostError("ConfigError", $"policy.default must be one of allow, ask, deny, got '{def}'", null, 2);
        Rule[] List(string key)
        {
            if (raw[key] is null) return [];
            if (raw[key] is not JsonArray arr) throw new HostError("ConfigError", $"policy.{key} must be a list of rules", null, 2);
            return arr.Select(r => ParseRule(r, "policy." + key)).ToArray();
        }
        return new PyPolicy(mode, def, List("allow"), List("ask"), List("deny"));
    }

    static Rule ParseRule(JsonNode? raw, string where)
    {
        if (PyJson.IsString(raw, out var tool) && tool.Length > 0) return new Rule(tool, []);
        if (raw is not JsonObject obj) throw new HostError("ConfigError", $"{where} must be a list of rules; {raw?.ToJsonString()} is not one", null, 2);
        var bad = obj.Select(p => p.Key).Where(k => k is not ("tool" or "args")).ToList();
        if (bad.Count > 0) throw new HostError("ConfigError", $"unknown key(s) in a {where} rule: {string.Join(", ", bad.Order(StringComparer.Ordinal))}", null, 2);
        var glob = PyJson.Str(obj["tool"]);
        if (string.IsNullOrEmpty(glob)) throw new HostError("ConfigError", $"a {where} rule needs a \"tool\" pattern", null, 2);
        var args = new List<(string, string)>();
        if (obj["args"] is JsonObject a)
            foreach (var (k, v) in a)
            {
                if (k.Length == 0 || !PyJson.IsString(v, out var g)) throw new HostError("ConfigError", $"the \"args\" of a {where} rule must map argument paths to glob patterns, both strings", null, 2);
                args.Add((k, g));
            }
        else if (obj["args"] is not null) throw new HostError("ConfigError", $"the \"args\" of a {where} rule must map argument paths to glob patterns, both strings", null, 2);
        return new Rule(glob, args.OrderBy(x => x.Item1, StringComparer.Ordinal).ToArray());
    }

    public Decision Decide(string path, JsonNode? args, string? alias = null)
    {
        var enforced = Mode == "enforce";
        var names = alias is null || alias == path ? new[] { path } : new[] { path, alias };
        foreach (var (action, rules) in new[] { ("deny", Deny), ("ask", Ask), ("allow", Allow) })
            foreach (var rule in rules)
                if (rule.Matches(names, args)) return new Decision(action, rule.Label, enforced);
        return new Decision(Default, "default", enforced);
    }

    public bool DependsOnArgs(string path)
    {
        foreach (var rules in new[] { Deny, Ask, Allow })
            foreach (var rule in rules)
                if (rule.Args.Length > 0 && Glob(path, rule.Tool)) return true;
        return false;
    }

    public JsonObject ToDict() => new()
    {
        ["mode"] = Mode,
        ["default"] = Default,
        ["allow"] = new JsonArray(Allow.Select(r => (JsonNode?)r.ToJson()).ToArray()),
        ["ask"] = new JsonArray(Ask.Select(r => (JsonNode?)r.ToJson()).ToArray()),
        ["deny"] = new JsonArray(Deny.Select(r => (JsonNode?)r.ToJson()).ToArray()),
    };

    public string Hash() => PyJson.Sha256Hex(PyJson.Canonical(ToDict()));

    // arg_text(): a string as it is, anything else as compact sorted JSON.
    static string ArgText(JsonNode? value) => PyJson.IsString(value, out var s) ? s : PyJson.Dumps(value, compact: true, sortKeys: true);

    static readonly Dictionary<string, Regex> Globs = new();

    // fnmatchcase: * any run, ? one character, [seq] and [!seq]; case-sensitive.
    public static bool Glob(string name, string pattern)
    {
        Regex? regex;
        lock (Globs)
            if (!Globs.TryGetValue(pattern, out regex))
                Globs[pattern] = regex = new Regex(Translate(pattern), RegexOptions.CultureInvariant | RegexOptions.Singleline);
        return regex.IsMatch(name);
    }

    static string Translate(string pattern)
    {
        var sb = new StringBuilder("\\A(?:");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*') sb.Append(".*");
            else if (c == '?') sb.Append('.');
            else if (c == '[')
            {
                var j = i + 1;
                if (j < pattern.Length && pattern[j] == '!') j++;
                if (j < pattern.Length && pattern[j] == ']') j++;
                while (j < pattern.Length && pattern[j] != ']') j++;
                if (j >= pattern.Length) sb.Append("\\[");
                else
                {
                    var stuff = pattern[(i + 1)..j].Replace("\\", "\\\\");
                    i = j;
                    if (stuff.StartsWith('!')) stuff = "^" + stuff[1..];
                    else if (stuff.StartsWith('^')) stuff = "\\" + stuff;
                    sb.Append('[').Append(stuff).Append(']');
                }
            }
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return sb.Append(")\\z").ToString();
    }
}

// An error the host reports as {"status": "error", "error": {type, message, hint}} with an exit code.
internal sealed class HostError(string type, string message, string? hint, int exit) : Exception(message)
{
    public string Type { get; } = type;
    public string? Hint { get; } = hint;
    public int Exit { get; } = exit;

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["type"] = Type, ["message"] = Message };
        if (!string.IsNullOrEmpty(Hint)) o["hint"] = Hint;
        return o;
    }
}
