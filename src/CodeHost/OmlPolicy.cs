using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using OmlCodeMode.Policy;

namespace OmlCli.CodeHost;

// The policy of the config (codemode_runtime/policy.py's format: mode, default, allow, ask, deny; a rule is a glob over
// "connector.tool" or {"tool": glob, "args": {"args.0": glob}}), decided by OmlCodeMode's PolicyEngine. Since 42fdf75
// the engine matches as policy.py does (fnmatchcase with [seq] and [!seq], * across line ends, dotted argument paths
// with list indices, a non-string value as compact sorted ASCII JSON); tests/CodeHostTests runs policy.py's own
// decisions against it on every rule shape oml writes. What stays here is what the engine has no notion of: the
// config's format and its errors, observe mode (the decision is kept, the call runs), the tool's second name (alias),
// the policy hash the records carry, and which rule of the same action Python names when two match (its first in the
// list: the engine looks at exact names before globs, so a later exact rule would otherwise be named).
internal sealed class OmlPolicy
{
    internal sealed record Rule(string Tool, (string Path, string Glob)[] Args)
    {
        public string Label => Args.Length == 0 ? Tool : Tool + " " + PyJson.Dumps(ArgsObject(), sortKeys: true);

        public JsonObject ArgsObject()
        {
            var o = new JsonObject();
            foreach (var (p, g) in Args) o[p] = g;
            return o;
        }

        public JsonNode ToJson() => Args.Length == 0 ? JsonValue.Create(Tool)! : new JsonObject
        {
            ["tool"] = Tool,
            ["args"] = ArgsObject()
        };
    }

    public sealed record Decision(string Action, string Rule, bool Enforced)
    {
        public string Effective => Enforced ? Action : "allow";
    }

    static readonly (string Name, PolicyAction Action)[] Order =
        [("deny", PolicyAction.Deny), ("ask", PolicyAction.Ask), ("allow", PolicyAction.Allow)];

    public string Mode { get; }
    public string Default { get; }
    public Rule[] Allow { get; }
    public Rule[] Ask { get; }
    public Rule[] Deny { get; }
    readonly PolicyEngine _engine;
    // Rule "deny#3" is the fourth deny rule: the engine names the rule it matched by this key, never "default".
    readonly Dictionary<string, (int Action, int Index)> _byKey = new(StringComparer.Ordinal);
    readonly PolicyEngine[][] _single;

    OmlPolicy(string mode, string @default, Rule[] allow, Rule[] ask, Rule[] deny)
    {
        Mode = mode; Default = @default; Allow = allow; Ask = ask; Deny = deny;
        var lists = new[] { deny, ask, allow };
        var rules = new List<PolicyRule>();
        _single = new PolicyEngine[3][];
        for (var a = 0; a < 3; a++)
        {
            _single[a] = new PolicyEngine[lists[a].Length];
            for (var i = 0; i < lists[a].Length; i++)
            {
                var key = Order[a].Name + "#" + i;
                var r = lists[a][i];
                var rule =
                    new PolicyRule(
                        r.Tool,
                        Order[a].Action,
                        key,
                        r.Args.Length == 0 ? null
                            : r.Args.ToDictionary(x => x.Path, x => x.Glob, StringComparer.Ordinal));
                rules.Add(rule);
                _byKey[key] = (a, i);
                // One rule alone, for "is an earlier rule of the same action a match too?"; its default is never its
                // action.
                _single[a][i] =
                    new PolicyEngine(
                        [rule], Order[a].Action == PolicyAction.Allow ? PolicyAction.Deny : PolicyAction.Allow);
            }
        }
        _engine =
            new PolicyEngine(
                rules,
                @default switch { "allow" => PolicyAction.Allow, "deny" => PolicyAction.Deny, _ => PolicyAction.Ask });
    }

    public static OmlPolicy From(JsonObject? raw)
    {
        raw ??= new JsonObject();
        var unknown =
            raw.Select(p => p.Key).Where(k => k is not ("mode" or "default" or "allow" or "ask" or "deny")).ToList();
        if (unknown.Count > 0)
            throw new HostError(
                "ConfigError",
                "unknown policy key(s): " + string.Join(", ", unknown),
                "Valid keys: allow, ask, default, deny, mode",
                2);
        var mode = PyJson.Str(raw["mode"]) ?? "enforce";
        if (mode is not ("enforce" or "observe"))
            throw new HostError("ConfigError", $"policy.mode must be one of enforce, observe, got '{mode}'", null, 2);
        var def = PyJson.Str(raw["default"]) ?? "ask";
        if (def is not ("allow" or "ask" or "deny"))
            throw new HostError("ConfigError", $"policy.default must be one of allow, ask, deny, got '{def}'", null, 2);
        Rule[] List(string key)
        {
            if (raw[key] is null) return [];
            if (raw[key] is not JsonArray arr)
                throw new HostError("ConfigError", $"policy.{key} must be a list of rules", null, 2);
            return arr.Select(r => ParseRule(r, "policy." + key)).ToArray();
        }
        return new OmlPolicy(mode, def, List("allow"), List("ask"), List("deny"));
    }

    static Rule ParseRule(JsonNode? raw, string where)
    {
        if (PyJson.IsString(raw, out var tool) && tool.Length > 0) return new Rule(tool, []);
        if (raw is not JsonObject obj)
            throw new HostError(
                "ConfigError", $"{where} must be a list of rules; {raw?.ToJsonString()} is not one", null, 2);
        var bad = obj.Select(p => p.Key).Where(k => k is not ("tool" or "args")).ToList();
        if (bad.Count > 0)
            throw new HostError(
                "ConfigError",
                $"unknown key(s) in a {where} rule: {string.Join(", ", bad.Order(StringComparer.Ordinal))}",
                null,
                2);
        var glob = PyJson.Str(obj["tool"]);
        if (string.IsNullOrEmpty(glob))
            throw new HostError("ConfigError", $"a {where} rule needs a \"tool\" pattern", null, 2);
        var args = new List<(string, string)>();
        if (obj["args"] is JsonObject a)
            foreach (var (k, v) in a)
            {
                if (k.Length == 0 || !PyJson.IsString(v, out var g))
                    throw new HostError(
                        "ConfigError",
                        $"the \"args\" of a {where} rule must map argument paths to glob patterns, both strings",
                        null,
                        2);
                args.Add((k, g));
            }
        else if (obj["args"] is not null)
            throw new HostError(
                "ConfigError",
                $"the \"args\" of a {where} rule must map argument paths to glob patterns, both strings",
                null,
                2);
        return new Rule(glob, args.OrderBy(x => x.Item1, StringComparer.Ordinal).ToArray());
    }

    public Decision Decide(string path, JsonNode? args, string? alias = null)
    {
        var enforced = Mode == "enforce";
        var names = alias is null || alias == path ? new[] { path } : new[] { path, alias };
        var argsJson = PyJson.Dumps(args, compact: true);
        (int Action, int Index)? best = null;
        foreach (var name in names)
        {
            var d = _engine.Evaluate(name, null, null, 0, argsJson: argsJson);
            if (!_byKey.TryGetValue(d.RuleName, out var hit)) continue; // the default
            if (best is null || hit.Action < best.Value.Action
                || (hit.Action == best.Value.Action && hit.Index < best.Value.Index)) best = hit;
        }
        if (best is not { } found) return new Decision(Default, "default", enforced);
        var (action, index) = found;
        // Python names the first rule of that action in the list that matches: look at the ones before the engine's.
        for (var i = 0; i < index; i++)
            if (names.Any(
                n => _single[action][i].Evaluate(n, null, null, 0, argsJson: argsJson).Action == Order[action].Action))
            {
                index = i;
                break;
            }
        var list = action switch { 0 => Deny, 1 => Ask, _ => Allow };
        return new Decision(Order[action].Name, list[index].Label, enforced);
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

    static readonly ConcurrentDictionary<string, PolicyRule> Globs = new(StringComparer.Ordinal);

    // fnmatchcase as the engine matches it (* any run, ? one character, [seq] and [!seq]; case matters).
    public static bool Glob(string name, string pattern) =>
        Globs.GetOrAdd(pattern, p => new PolicyRule(p, PolicyAction.Allow)).Matches(name);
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
