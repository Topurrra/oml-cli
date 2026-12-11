using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.CodeHost;

// The old Python-format code-mode config (what CodeMode.WriteConfig writes to .oml/codemode/config.json: connectors as
// an object by name, policy allow/ask/deny lists, limits in seconds snake_case) translated to the engine's format
// (OmlCodeMode CodemodeConfig: version 1, connectors as a list with namespace and type, policy defaultAction + rules,
// sandbox, limits in milliseconds camelCase). Pure: JSON in, JSON out, no oml state, so tests/CodeHostTests compiles
// this file alone. Not wired into the run path yet (that comes with the runner switch); `oml code config --engine`
// prints it.
//
// Keys the engine does not have yet (helpers, approval, per-connector startup/concurrency/inherit_env) are written
// under the names that were asked of the engine's authors, so a newer engine reads them; the connector type
// "mcp_stdio" is likewise not in the engine's Validate yet. What has no engine counterpart at all is dropped and listed
// in `unmapped`, so the caller can say so.
internal sealed class ConfigTranslateException(string message, string hint) : Exception(message)
{
    public string Hint { get; } = hint;
}

internal static class ConfigTranslator
{
    internal sealed record Context(
        string Root, string ConfigDir, string? PythonExe = null, string? RunnerPath = null, string? PythonHome = null);

    // The old keys, by place, and the engine key each becomes: one warning on stderr per old key a project file uses.
    static readonly Dictionary<string, string> Renames = new(StringComparer.Ordinal)
    {
        ["limits.timeout_s"] = "limits.timeoutMs (milliseconds)",
        ["limits.call_timeout_s"] = "limits.callTimeoutMs (milliseconds)",
        ["limits.call_timeouts"] = "limits.toolTimeoutsMs (milliseconds)",
        ["limits.max_calls"] = "limits.maxCalls",
        ["limits.max_value_bytes"] = "limits.maxValueBytes",
        ["limits.max_result_chars"] = "limits.maxResultChars",
        ["limits.max_log_chars"] = "limits.maxLogChars",
        ["limits.startup_timeout_s"] = "connectors[].startupTimeoutMs (milliseconds)",
        ["policy.default"] = "policy.defaultAction",
        ["policy.allow"] = "policy.rules (action allow)",
        ["policy.ask"] = "policy.rules (action ask)",
        ["policy.deny"] = "policy.rules (action deny)",
        ["approval.require_terminal"] = "approval.requireTerminal",
        ["approval.ttl_s"] = "approval.ttlMs (milliseconds)",
        ["executor.warm_pool_size"] = "sandbox.poolSize",
        ["executor.env_passthrough"] = "sandbox.envPassthrough",
        ["work_dir"] = "workDir",
    };

    static readonly Dictionary<string, string> ConnectorRenames = new(StringComparer.Ordinal)
    {
        ["type"] = "type (mcp-stdio is now mcp_stdio)",
        ["command"] = "command (the program) and args (the rest)",
        ["cwd"] = "workingDir",
        ["startup_timeout_s"] = "startupTimeoutMs (milliseconds)",
        ["call_timeout_s"] = "callTimeoutMs (milliseconds)",
        ["max_concurrency"] = "maxConcurrency",
        ["inherit_env"] = "inheritEnv",
        ["parse_json_text"] = "parseJsonText",
        ["on_abandon"] = "onAbandon",
    };

    static readonly string[] EngineTop =
        [
            "version",
            "include",
            "policy",
            "connectors",
            "sandbox",
            "limits",
            "skills",
            "approval",
            "helpers",
            "workDir",
            "guidance",
            "agent",
            "retention"];
    static readonly string[] OldTop =
        [
            "connectors",
            "policy",
            "approval",
            "limits",
            "executor",
            "llm",
            "agent",
            "helpers",
            "retention",
            "work_dir",
            "guidance",
            "compact_results"];

    // A config file with "version" is the engine's; one without it is the old format.
    internal static bool IsEngineFormat(JsonObject config) => config.ContainsKey("version");

    // One warning per old key a project's own file (.oml/codemode.json) uses, naming the new key. Empty for an
    // engine-format file.
    internal static List<string> OldKeyWarnings(JsonObject project, string file = ".oml/codemode.json")
    {
        var warnings = new List<string>();
        if (IsEngineFormat(project)) return warnings;
        void Warn(string old, string now) =>
            warnings.Add(
                $"{file}: the key '{old}' is now '{now}' in the engine's config format; the old name is read for this release only.");
        foreach (var (section, node) in project)
        {
            if (section == "connectors")
            {
                Warn("connectors (an object by name)", "connectors (a list; each has namespace)");
                if (node is JsonObject connectors)
                    foreach (var (name, spec) in connectors)
                        if (spec is JsonObject s)
                            foreach (var key in s.Select(p => p.Key))
                                if (ConnectorRenames.TryGetValue(key, out var now))
                                    Warn($"connectors.{name}.{key}", now);
                continue;
            }
            if (node is JsonObject map && section is "limits" or "policy" or "approval" or "executor")
            {
                foreach (var key in map.Select(p => p.Key))
                    if (Renames.TryGetValue(section + "." + key, out var now)) Warn(section + "." + key, now);
                continue;
            }
            if (Renames.TryGetValue(section, out var top)) Warn(section, top);
        }
        return warnings;
    }

    // `old` is the merged old-format config (oml's defaults with the project's file over them). `unmapped` gets one
    // line for each old key that has no engine key. Throws ConfigTranslateException for a key or a value it cannot
    // read.
    internal static JsonObject Translate(JsonObject old, Context ctx, List<string> unmapped)
    {
        if (IsEngineFormat(old)) return (JsonObject)old.DeepClone();
        var unknown = old.Select(p => p.Key).Where(k => !OldTop.Contains(k)).ToList();
        if (unknown.Count > 0)
            throw new ConfigTranslateException(
                $"unknown key(s) {string.Join(", ", unknown)}.", "Valid keys: " + string.Join(", ", OldTop) + ".");

        var limits = old["limits"] as JsonObject;
        var startupMs = Ms(limits?["startup_timeout_s"]);
        var result = new JsonObject { ["version"] = 1 };
        result["policy"] = Policy(old["policy"] as JsonObject, unmapped);
        result["connectors"] = Connectors(old["connectors"] as JsonObject, ctx, startupMs);
        result["sandbox"] = Sandbox(old["executor"] as JsonObject, ctx, unmapped);
        result["limits"] = Limits(limits, unmapped);
        if (old["approval"] is JsonObject approval) result["approval"] = Approval(approval);
        if (old["helpers"] is JsonValue h && PyJson.IsString(h, out var helpers))
            result["helpers"] = Place(helpers, ctx);
        if (old["work_dir"] is JsonValue w && PyJson.IsString(w, out var work)) result["workDir"] = work;
        if (old["guidance"] is { } guidance) result["guidance"] = guidance.DeepClone();
        if (old["agent"] is { } agent) result["agent"] = agent.DeepClone();
        if (old["retention"] is JsonObject retention)
        {
            var r = new JsonObject();
            foreach (var (k, v) in retention)
                switch (k)
                {
                    case "max_age_days": r["maxAgeDays"] = v?.DeepClone(); break;
                    case "max_executions": r["maxExecutions"] = v?.DeepClone(); break;
                    default:
                        throw new ConfigTranslateException(
                            $"retention.{k} is not a key.", "Valid: max_age_days, max_executions.");
                }
            result["retention"] = r;
        }
        if (old["llm"] is JsonObject { Count: > 0 })
            unmapped.Add("llm: the engine has no model endpoint setting; dropped");
        if (old["compact_results"] is JsonValue c && c.TryGetValue<bool>(out var on) && on)
            unmapped.Add("compact_results: the engine has no such setting; dropped");
        return result;
    }

    static JsonObject Policy(JsonObject? policy, List<string> unmapped)
    {
        var rules = new JsonArray();
        var result = new JsonObject { ["defaultAction"] = "ask", ["rules"] = rules };
        if (policy is null) return result;
        foreach (var (key, value) in policy)
            switch (key)
            {
                case "default":
                    result["defaultAction"] =
                        Str(value)
                        ?? throw new ConfigTranslateException("policy.default must be allow, ask or deny.", "");
                    break;
                case "mode":
                    if (Str(value) != "enforce")
                        unmapped.Add($"policy.mode {Str(value)}: the engine always enforces; dropped");
                    break;
                case "replace": break; // consumed by the merge
                case "deny" or "ask" or "allow": break; // below, in the order deny, ask, allow
                default:
                    throw new ConfigTranslateException(
                        $"policy.{key} is not a key.", "Valid: mode, default, allow, ask, deny, replace.");
            }
        // The order the Python policy decides in, and the names it reports: the rule text itself.
        foreach (var action in new[] { "deny", "ask", "allow" })
            foreach (var raw in policy[action] as JsonArray ?? [])
            {
                if (raw is JsonValue v && PyJson.IsString(v, out var glob))
                {
                    rules.Add(new JsonObject { ["match"] = glob, ["action"] = action, ["name"] = glob });
                    continue;
                }
                if (raw is not JsonObject o || o["tool"] is not JsonValue t || !PyJson.IsString(t, out var tool)
                    || o["args"] is not JsonObject args)
                    throw new ConfigTranslateException(
                        $"policy.{action} holds an entry that is not a rule.",
                        "A rule is a glob string, or {\"tool\": GLOB, \"args\": {PATH: GLOB}}.");
                rules.Add(
                    new JsonObject
                    {
                        ["match"] = tool,
                        ["action"] = action,
                        ["name"] = tool + " " + PyJson.Dumps(args, sortKeys: true),
                        ["args"] = args.DeepClone()
                    });
            }
        return result;
    }

    static JsonArray Connectors(JsonObject? connectors, Context ctx, long? startupMs)
    {
        var list = new JsonArray();
        foreach (var (name, node) in connectors ?? [])
        {
            if (node is not JsonObject spec)
                throw new ConfigTranslateException($"connector {name} must be an object.", "");
            var type = Str(spec["type"]);
            if (type != "mcp-stdio")
                throw new ConfigTranslateException(
                    $"connector {name}: type {type} has no engine counterpart here.",
                    "Only mcp-stdio connectors are translated.");
            var c = new JsonObject { ["namespace"] = name, ["type"] = "mcp_stdio" };
            if (spec["command"] is JsonArray command && command.Count > 0)
            {
                c["command"] = command[0]!.DeepClone();
                c["args"] = new JsonArray(command.Skip(1).Select(x => x?.DeepClone()).ToArray());
            }
            if (spec["cwd"] is JsonValue cwd && PyJson.IsString(cwd, out var dir)) c["workingDir"] = Place(dir, ctx);
            if (spec["env"] is JsonObject env) c["env"] = env.DeepClone();
            if (spec["secrets"] is JsonArray secrets) c["secrets"] = secrets.DeepClone();
            if (spec["inherit_env"] is { } inherit) c["inheritEnv"] = inherit.DeepClone();
            var startup = Ms(spec["startup_timeout_s"]) ?? startupMs;
            if (startup is { } startupValue) c["startupTimeoutMs"] = startupValue;
            if (Ms(spec["call_timeout_s"]) is { } call) c["callTimeoutMs"] = call;
            if (spec["max_concurrency"] is { } mc) c["maxConcurrency"] = mc.DeepClone();
            if (spec["serial"] is JsonArray serial) c["serial"] = serial.DeepClone();
            if (spec["parse_json_text"] is { } parse) c["parseJsonText"] = parse.DeepClone();
            if (spec["processes"] is { } processes) c["processes"] = processes.DeepClone();
            if (spec["on_abandon"] is { } abandon) c["onAbandon"] = abandon.DeepClone();
            foreach (var key in spec.Select(p => p.Key))
                if (!ConnectorRenames.ContainsKey(key) && key is not ("env" or "secrets" or "serial" or "processes"))
                    throw new ConfigTranslateException(
                        $"connector {name}: {key} is not a key.",
                        "Valid: " + string.Join(
                            ", ", ConnectorRenames.Keys.Concat(["env", "secrets", "serial", "processes"])) + ".");
            list.Add(c);
        }
        return list;
    }

    static JsonObject Sandbox(JsonObject? executor, Context ctx, List<string> unmapped)
    {
        // One run, one guest: the program's runner started with the interpreter oml found. The pool size is kept for a
        // server.
        var sandbox = new JsonObject { ["type"] = "subprocess" };
        if (ctx.PythonExe is not null) sandbox["executable"] = Slash(ctx.PythonExe);
        sandbox["arguments"] = ctx.RunnerPath is null ? new JsonArray() : new JsonArray(Slash(ctx.RunnerPath));
        if (ctx.PythonHome is not null) sandbox["pythonHome"] = Slash(ctx.PythonHome);
        foreach (var (k, v) in executor ?? [])
            switch (k)
            {
                case "warm_pool_size": sandbox["poolSize"] = v?.DeepClone(); break;
                case "env_passthrough": sandbox["envPassthrough"] = v?.DeepClone(); break;
                case "command":
                    if (v is not null)
                        unmapped.Add("executor.command: the engine has no jail or container command; dropped");
                    break;
                default:
                    throw new ConfigTranslateException(
                        $"executor.{k} is not a key.", "Valid: warm_pool_size, env_passthrough, command.");
            }
        return sandbox;
    }

    static JsonObject Limits(JsonObject? limits, List<string> unmapped)
    {
        var result = new JsonObject();
        foreach (var (k, v) in limits ?? [])
            switch (k)
            {
                case "timeout_s": result["timeoutMs"] = Ms(v); break;
                case "call_timeout_s": result["callTimeoutMs"] = Ms(v); break;
                case "call_timeouts":
                {
                    var map = new JsonObject();
                    foreach (var (pattern, seconds) in v as JsonObject
                        ?? throw new ConfigTranslateException(
                            "limits.call_timeouts must be an object.", "{\"oml.gated\": 1800}"))
                        map[pattern] = Ms(seconds);
                    result["toolTimeoutsMs"] = map;
                    break;
                }
                case "max_calls": result["maxCalls"] = v?.DeepClone(); break;
                case "max_value_bytes": result["maxValueBytes"] = v?.DeepClone(); break;
                case "max_result_chars": result["maxResultChars"] = v?.DeepClone(); break;
                case "max_log_chars": result["maxLogChars"] = v?.DeepClone(); break;
                case "startup_timeout_s": break; // each connector's startupTimeoutMs
                case "max_state_bytes" or "catalog_cache_s" or "max_guidance_chars":
                    unmapped.Add($"limits.{k}: the engine has no such limit; dropped");
                    break;
                default:
                    throw new ConfigTranslateException(
                        $"limits.{k} is not a key.",
                        "Valid: timeout_s, call_timeout_s, call_timeouts, startup_timeout_s, max_calls, max_value_bytes, max_result_chars, max_log_chars, max_state_bytes, catalog_cache_s, max_guidance_chars.");
            }
        return result;
    }

    static JsonObject Approval(JsonObject approval)
    {
        var result = new JsonObject();
        foreach (var (k, v) in approval)
            switch (k)
            {
                case "require_terminal": result["requireTerminal"] = v?.DeepClone(); break;
                case "ttl_s": result["ttlMs"] = Ms(v); break;
                case "standing": result["standing"] = v?.DeepClone(); break;
                default:
                    throw new ConfigTranslateException(
                        $"approval.{k} is not a key.", "Valid: require_terminal, ttl_s, standing.");
            }
        return result;
    }

    // The rules of the old merge (CodeMode.Merge) in the engine's shapes: connectors by namespace (key by key, null
    // removes), policy rules added (a duplicate is not added), defaultAction replaced, limits and sandbox key by key
    // (the project wins), approval key by key but only tighter (requireTerminal never off, standing never wider, ttlMs
    // never longer), other keys replaced; a key the engine does not know is refused.
    internal static JsonObject MergeEngine(JsonObject defaults, JsonObject project)
    {
        var unknown = project.Select(p => p.Key).Where(k => !EngineTop.Contains(k)).ToList();
        if (unknown.Count > 0)
            throw new ConfigTranslateException(
                $"unknown key(s) {string.Join(", ", unknown)}.", "Valid keys: " + string.Join(", ", EngineTop) + ".");
        var result = (JsonObject)defaults.DeepClone();
        foreach (var (key, value) in project)
        {
            var mine = value?.DeepClone();
            switch (key)
            {
                case "connectors" when mine is JsonArray list:
                {
                    var target = result["connectors"] as JsonArray ?? [];
                    result["connectors"] = target;
                    foreach (var item in list.ToList())
                    {
                        list.Remove(item);
                        if (item is not JsonObject add || Str(add["namespace"]) is not { Length: > 0 } ns)
                            throw new ConfigTranslateException("every connector needs a namespace.", "");
                        var at = target.ToList().FindIndex(e => Str(e?["namespace"]) == ns);
                        if (add["remove"] is JsonValue rm && rm.TryGetValue<bool>(out var gone) && gone)
                        {
                            if (at >= 0) target.RemoveAt(at);
                        }
                        else if (at >= 0 && target[at] is JsonObject existing) foreach (var (k, v) in add.ToList())
                        {
                            add.Remove(k);
                            existing[k] = v;
                        }
                        else target.Add(add);
                    }
                    break;
                }
                case "policy" when mine is JsonObject policy && result["policy"] is JsonObject target:
                {
                    var rules = target["rules"] as JsonArray ?? [];
                    target["rules"] = rules;
                    foreach (var (k, v) in policy.ToList())
                    {
                        policy.Remove(k);
                        if (k == "rules" && v is JsonArray add) foreach (var rule in add.ToList())
                        {
                            add.Remove(rule);
                            if (!rules.Any(e => JsonNode.DeepEquals(e, rule))) rules.Add(rule);
                        }
                        else target[k] = v;
                    }
                    break;
                }
                case "limits" or "sandbox" when mine is JsonObject section && result[key] is JsonObject existing:
                    foreach (var (k, v) in section.ToList()) { section.Remove(k); existing[k] = v; }
                    break;
                case "approval" when mine is JsonObject section:
                {
                    var existing = result["approval"] as JsonObject ?? [];
                    result["approval"] = existing;
                    foreach (var (k, v) in section.ToList())
                    {
                        section.Remove(k);
                        existing[k] = k switch
                        {
                            "requireTerminal" => existing["requireTerminal"] is JsonValue on
                                && on.TryGetValue<bool>(out var was) && was ? existing["requireTerminal"] : v,
                            "ttlMs" => Ms2(existing["ttlMs"]) is { } had && Ms2(v) is { } want
                                ? (want < had ? v : existing["ttlMs"]) : v,
                            "standing" => Narrower(Str(existing["standing"]), Str(v)) == Str(v) ? v
                                : existing["standing"],
                            _ => v,
                        };
                    }
                    break;
                }
                default: result[key] = mine; break;
            }
        }
        return result;
    }

    // "off" < "same-tool" < "all" in how much an approval gives away; the narrower of the two (null: no limit yet).
    static string? Narrower(string? current, string? asked)
    {
        static int Rank(string? s) => s switch { "off" => 0, "same-tool" => 1, "all" => 2, _ => 3 };
        return Rank(asked) <= Rank(current) ? asked : current;
    }

    static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // A JSON number of seconds as whole milliseconds; null when it is not a number.
    static long? Ms(JsonNode? seconds) =>
        seconds is JsonValue v && v.GetValueKind() == JsonValueKind.Number
            && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? (long)Math.Round(d * 1000) : null;

    static long? Ms2(JsonNode? ms) =>
        ms is JsonValue v && v.GetValueKind() == JsonValueKind.Number
            && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (long)d
            : null;

    static string Slash(string path) => path.Replace('\\', '/');

    // A folder as the engine's config writes it: {repoRoot} or {repoRoot}/sub for one in the project, else relative to
    // the config file when that stays inside its folder, else as it is.
    internal static string Place(string path, Context ctx)
    {
        var p = Slash(path).TrimEnd('/');
        var root = Slash(ctx.Root).TrimEnd('/');
        if (p.Equals(root, StringComparison.OrdinalIgnoreCase)) return "{repoRoot}";
        if (p.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)) return "{repoRoot}" + p[root.Length..];
        if (Path.IsPathRooted(path))
        {
            var relative = Slash(Path.GetRelativePath(ctx.ConfigDir, path));
            if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative)) return relative;
        }
        return p;
    }
}
