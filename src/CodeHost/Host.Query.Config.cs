using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.CodeHost;

// config subcommand (Host.Query.cs): resolved config view, secret masking, and --engine translation.
internal sealed partial class Host
{
    // str(Path(text)) on Windows: backslashes, no repeated or trailing separator, no "." part. Null for a UNC path.
    static string? PyPath(string text)
    {
        if (!OperatingSystem.IsWindows()) return text;
        var s = text.Replace('/', '\\');
        if (s.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var parts = s.Split('\\', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToList();
        if (parts.Count == 0) return null;
        var root =
            parts[0].EndsWith(':') && s.Length > parts[0].Length && s[parts[0].Length] == '\\' ? parts[0] + "\\" : "";
        if (root.Length > 0) parts.RemoveAt(0);
        return root + string.Join("\\", parts);
    }

    // Python's repr of a float that is a plain decimal, as a JSON number node; null for any other.
    static JsonNode? PyFloat(JsonNode? number)
    {
        if (number is not JsonValue v
            || !double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return null;
        var text = d.ToString("R", CultureInfo.InvariantCulture);
        if (text.Contains('E') || text.Contains('e') || Math.Abs(d) >= 1e16) return null;
        if (!text.Contains('.')) text += ".0";
        return JsonNode.Parse(text);
    }

    // oml code config --engine: this project's config translated to the engine's format (ConfigTranslator), as indented
    // JSON on stdout; the old keys the project's own file uses and the keys the engine has no counterpart for go to
    // stderr. Not a Python-host option: it exists only here, and the run path does not read it yet.
    int CmdConfigEngine(string[] flags)
    {
        if (flags.Length != 1)
            throw new HostError("UsageError", "--engine takes no other argument", "oml code config --engine", 2);
        var root =
            Environment.GetEnvironmentVariable(InternalEnv.CodeProject) is { Length: > 0 } p ? p
            : Environment.CurrentDirectory;
        var runner = Path.Combine(Codemode, "codemode_runtime", "sandbox_runner.py");
        var python = PythonLookup();
        var context = new ConfigTranslator.Context(root, Home, python, File.Exists(runner) ? runner : null, null);
        var own = Path.Combine(root, ".oml", "codemode.json");
        try
        {
            if (File.Exists(own) && PyJson.Parse(File.ReadAllText(own)) is JsonObject project)
                foreach (var warning in ConfigTranslator.OldKeyWarnings(project)) Err("warning: " + warning);
            var unmapped = new List<string>();
            var engine = ConfigTranslator.Translate(Config, context, unmapped);
            foreach (var line in unmapped) Err("warning: " + line);
            Out(engine.ToJsonString(JsonOutput.EscapedIndented));
            return 0;
        }
        catch (ConfigTranslateException e)
        {
            throw new HostError("ConfigError", e.Message, e.Hint.Length > 0 ? e.Hint : null, 2);
        }
        catch (JsonException e)
        {
            throw new HostError(
                "ConfigError",
                $"{own} is not valid JSON: {e.Message}",
                "Fix the file, or remove it to use oml's defaults.",
                2);
        }
    }

    // An llm endpoint in the environment is read by the Python host only.
    static readonly string[] LlmEnvironment = ["CODEMODE_BASE_URL", "CODEMODE_MODEL", "CODEMODE_API_KEY"];

    // The connectors as `oml code config` shows them: env, header and query values are hidden unless they are ${NAME}
    // references.
    JsonObject ConnectorsWithSecretsHidden()
    {
        var connectors = new JsonObject();
        foreach (var (name, spec) in (JsonObject)Config["connectors"]!)
        {
            var shown = (JsonObject)spec!.DeepClone();
            foreach (var key in new[] { "env", "headers", "query" })
                if (spec[key] is JsonObject map)
                {
                    var hidden = new JsonObject();
                    foreach (var (k, v) in map) hidden[k] =
                        PyJson.Str(v) is { } s && Regex.IsMatch(s, @"\$\{[A-Za-z_][A-Za-z0-9_]*\}") ? v!.DeepClone()
                        : "(hidden)";
                    shown[key] = hidden;
                }
            connectors[name] = shown;
        }
        return connectors;
    }

    JsonObject PolicyJson()
    {
        var policy = new JsonObject { ["mode"] = Policy.Mode, ["default"] = Policy.Default };
        policy["allow"] = new JsonArray(Policy.Allow.Select(r => (JsonNode?)r.ToJson()).ToArray());
        policy["ask"] = new JsonArray(Policy.Ask.Select(r => (JsonNode?)r.ToJson()).ToArray());
        policy["deny"] = new JsonArray(Policy.Deny.Select(r => (JsonNode?)r.ToJson()).ToArray());
        return policy;
    }

    JsonObject ApprovalJson()
    {
        var approval = new JsonObject { ["require_terminal"] = true, ["ttl_s"] = 86400 };
        if (Config["approval"] is JsonObject rawApproval)
            foreach (var key in new[] { "require_terminal", "ttl_s" })
                if (rawApproval[key] is { } v) approval[key] = v.DeepClone();
        approval["standing"] = Standing;
        return approval;
    }

    int? CmdConfig(List<string> rest, bool json)
    {
        if (rest.Contains("--engine")) return CmdConfigEngine(rest.ToArray());
        if (ParseQuery(rest, [], [], 0) is null || !PlainConfig()) return null;
        if (LlmEnvironment.Any(n => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(n)))) return null;
        if (Config["guidance"] is { } && !PyJson.IsString(Config["guidance"], out _)) return null;
        var source = PyPath(Path.Combine(Home, "config.json"));
        var home = PyPath(Home);
        if (source is null || home is null) return null;
        string? helpers = null;
        if (PyJson.Str(Config["helpers"]) is { } folder)
        {
            if (!Regex.IsMatch(folder, @"^[A-Za-z]:[\\/]") || folder.Split('\\', '/').Contains("..")) return null;
            helpers = PyPath(folder);
            if (helpers is null) return null;
        }
        var connectors = ConnectorsWithSecretsHidden();
        var policy = PolicyJson();
        var approval = ApprovalJson();
        var retention = new JsonObject { ["max_age_days"] = 30, ["max_executions"] = 2000 };
        if (Config["retention"] is JsonObject rawRetention)
            foreach (var (k, v) in rawRetention) retention[k] = v!.DeepClone();
        var limits = (JsonObject)Limits.DeepClone();
        if (Config["limits"] is JsonObject { } rawLimits && rawLimits["call_timeouts"] is JsonObject timeouts
            && timeouts.Count > 0)
        {
            var shown = new JsonObject();
            foreach (var (pattern, seconds) in timeouts)
            {
                if (PyFloat(seconds) is not { } f) return null;
                shown[pattern] = f;
            }
            limits["call_timeouts"] = shown;
        }
        var executor = new JsonObject
        {
            ["command"] = null,
            ["env_passthrough"] = new JsonArray(),
            ["warm_pool_size"] = 1
        };
        if (Config["executor"] is JsonObject rawExecutor)
        {
            if (rawExecutor["env_passthrough"] is JsonArray list) executor["env_passthrough"] = list.DeepClone();
            if (rawExecutor["warm_pool_size"] is { } warm) executor["warm_pool_size"] = warm.DeepClone();
        }
        // --agent, else CODEMODE_AGENT, else the config's (RunPorted)
        var agent = string.IsNullOrEmpty(Agent) ? "anonymous" : Agent;
        var detail = new JsonObject
        {
            ["source"] = source,
            ["connectors"] = connectors,
            ["policy"] = policy,
            ["approval"] = approval,
            ["retention"] = retention,
            ["limits"] = limits,
            ["executor"] = executor,
            ["llm"] = new JsonObject(),
            ["mcp"] = new JsonObject { ["expose_direct"] = new JsonArray() },
            ["compact_results"] = false,
            ["agent"] = agent,
            ["helpers"] = helpers,
            ["work_dir"] = WorkDir(),
            ["guidance"] = Config["guidance"]?.DeepClone(),
            ["home"] = home,
        };
        if (json) OutU(PyJson.Dumps(detail)); else OutU(Indent(detail, 0));
        return 0;
    }
}
