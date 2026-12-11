using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.CodeHost;

// Server-list conversion, secret scrubbing, and starting policy for `oml code init` (Host.Project.Init.cs).
internal sealed partial class Host
{
    static readonly Regex InputRef = new(@"\$\{input:([A-Za-z0-9_.-]+)\}");
    static readonly Regex EnvRef = new(@"\$\{([A-Za-z_][A-Za-z0-9_]*)(?::-[^}]*)?\}");
    static readonly Regex SecretNameRule =
        new(
            "TOKEN|SECRET|PASSWORD|PASSWD|CREDENTIAL|AUTH|COOKIE|BEARER|API[_-]?KEY|PRIVATE[_-]?KEY|ACCESS[_-]?KEY",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex UrlPassword = new(@"://[^/\s:@]+:[^/\s@]+@");
    static readonly Regex TokenPrefix =
        new(@"^(sk-|pk-|rk-|ghp_|gho_|ghu_|ghs_|github_pat_|glpat-|xox[abprs]-|AKIA|ASIA|AIza|eyJ[A-Za-z0-9_-]{8,}\.)");
    static readonly Regex Opaque = new(@"^[A-Za-z0-9_+=-]{32,}$");
    static readonly string[] ReservedNames =
        [
            "tools",
            "call",
            "parallel",
            "search",
            "describe",
            "catalog",
            "state",
            "step",
            "run",
            "snippets",
            "args",
            "ToolError"];
    static readonly string[] ReadPrefixes = ["list_", "get_", "search_", "read_"];

    static readonly string[] PyKeywords =
        ["False",
        "None",
        "True",
        "and",
        "as",
        "assert",
        "async",
        "await",
        "break",
        "class",
        "continue",
        "def",
        "del",
        "elif",
        "else",
        "except",
        "finally",
            "for",
            "from",
            "global",
            "if",
            "import",
            "in",
            "is",
            "lambda",
            "nonlocal",
            "not",
            "or",
            "pass",
            "raise",
            "return",
            "try",
            "while",
            "with",
            "yield"];

    static string PrjVariable(params string[] parts) =>
        Regex.Replace(string.Join("_", parts), "[^0-9A-Za-z]+", "_").Trim('_').ToUpperInvariant();

    static bool LooksSecretValue(string value) =>
        UrlPassword.IsMatch(value) || TokenPrefix.IsMatch(value)
            || (Opaque.IsMatch(value) && value.Any(char.IsDigit) && value.Any(char.IsLetter));

    static JsonObject ConvertValues(
        JsonNode? values, string owner, List<string> export, List<string> notes, string what)
    {
        var result = new JsonObject();
        if (values is not JsonObject map) return result;
        foreach (var (key, raw) in map)
        {
            if (raw is not JsonValue rv
                || rv.GetValueKind(
                    ) is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True
                        or JsonValueKind.False)) continue;
            // str() of a number or a bool: Python's spelling
            if (rv.GetValueKind() != JsonValueKind.String) throw new InitUnsupported();
            var value = rv.GetValue<string>();
            if (InputRef.Match(value) is { Success: true } input)
            {
                var name = PrjVariable(input.Groups[1].Value);
                result[key] = "${" + name + "}";
                export.Add(name);
                notes.Add($"{owner}: {what} {key} asked the editor for a value; it now reads the variable {name}.");
            }
            else if (EnvRef.IsMatch(value))
            {
                if (value.Contains(":-"))
                    notes.Add($"{owner}: {what} {key} had a default value in its reference; the default was dropped.");
                result[key] = EnvRef.Replace(value, m => "${" + m.Groups[1].Value + "}");
            }
            else if (SecretNameRule.IsMatch(key) || LooksSecretValue(value))
            {
                var space = value.IndexOf(' ');
                var scheme = space < 0 ? value : value[..space];
                var rest = space < 0 ? "" : value[(space + 1)..];
                var name = PrjVariable(owner, rest.Length > 0 ? "TOKEN" : key);
                result[key] = rest.Length > 0 ? $"{scheme} ${{{name}}}" : "${" + name + "}";
                export.Add(name);
                notes.Add(
                    $"{owner}: {what} {key} held a literal value that looks like a credential. It was not copied; the config reads the variable {name} instead.");
            }
            else result[key] = value;
        }
        return result;
    }

    static string ConnectorName(string name, IEnumerable<string> used)
    {
        var cleaned = Regex.Replace(name, "[^0-9A-Za-z]+", "_").Trim('_');
        if (cleaned.Length == 0) cleaned = "server";
        if (char.IsAsciiDigit(cleaned[0])) cleaned = "s_" + cleaned;
        if (ReservedNames.Contains(cleaned)) cleaned += "_server"; // every cleaned name is an identifier
        var taken = used.ToHashSet(StringComparer.Ordinal);
        var candidate = cleaned;
        for (var n = 1; taken.Contains(candidate);) candidate = $"{cleaned}_{++n}";
        return candidate;
    }

    static void ConnectorsFromServers(
        JsonObject servers, JsonObject connectors, List<string> export, List<string> notes)
    {
        foreach (var (name, raw) in servers)
        {
            if (raw is JsonObject entry && IsThisRuntime(entry))
            {
                notes.Add($"{name}: skipped; it is this runtime's own MCP server.");
                continue;
            }
            var spec = ConvertServer(name, raw, export, notes);
            if (spec is null) continue;
            var key = ConnectorName(name, connectors.Select(c => c.Key));
            if (key != name)
                notes.Add(
                    $"{name}: its tools are under the namespace {key} (a namespace is written in programs, so it must be an identifier).");
            connectors[key] = spec;
        }
        var sorted = export.Distinct().Order(StringComparer.Ordinal).ToList();
        export.Clear();
        export.AddRange(sorted);
    }

    static JsonObject? ConvertServer(string name, JsonNode? raw, List<string> export, List<string> notes)
    {
        if (raw is not JsonObject entry)
        {
            notes.Add($"{name}: skipped; its entry is not an object.");
            return null;
        }
        if (entry["disabled"] is JsonValue d && d.GetValueKind() == JsonValueKind.True)
        {
            notes.Add($"{name}: skipped; it is disabled in the server list.");
            return null;
        }
        var kind =
            PrjTruthy(entry["type"]) ? PrjStr(entry["type"]) : PrjTruthy(entry["transport"])
            ? PrjStr(entry["transport"]) : "";
        kind = kind.ToLowerInvariant();
        var urlNode = PrjTruthy(entry["url"]) ? entry["url"] : entry["serverUrl"];
        if (urlNode is JsonValue u && u.GetValueKind() == JsonValueKind.String && u.GetValue<string>().Length > 0)
        {
            var http = new JsonObject
            {
                ["type"] = kind == "sse" ? "mcp-sse" : "mcp-http",
                ["url"] = u.GetValue<string>()
            };
            var headers = ConvertValues(entry["headers"], name, export, notes, "header");
            if (headers.Count > 0) http["headers"] = headers;
            return http;
        }
        if (entry["command"] is JsonValue c && c.GetValueKind() == JsonValueKind.String
            && c.GetValue<string>().Length > 0)
        {
            var command = new JsonArray { c.GetValue<string>() };
            if (entry["args"] is JsonArray args) foreach (var arg in args) command.Add(PrjStr(arg));
            var spec = new JsonObject { ["type"] = "mcp-stdio", ["command"] = command };
            var env = ConvertValues(entry["env"], name, export, notes, "variable");
            if (env.Count > 0) spec["env"] = env;
            if (entry["cwd"] is JsonValue cwd && cwd.GetValueKind() == JsonValueKind.String
                && cwd.GetValue<string>().Length > 0) spec["cwd"] = cwd.GetValue<string>();
            return spec;
        }
        notes.Add($"{name}: skipped; it has neither a command nor a url.");
        return null;
    }

    // Python truthiness of a JSON value, for the shapes a server list has.
    static bool PrjTruthy(JsonNode? node) => node switch
    {
        null => false,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>().Length > 0,
        JsonValue v when v.GetValueKind() == JsonValueKind.False => false,
        JsonValue v when v.GetValueKind() == JsonValueKind.Number => throw new InitUnsupported(),
        JsonArray a => a.Count > 0,
        JsonObject o => o.Count > 0,
        _ => true,
    };

    // project.py _is_this_runtime, with launcher.is_own_command for the command `oml code` (CODEMODE_COMMAND under
    // oml).
    static bool IsThisRuntime(JsonObject entry)
    {
        var parts = new List<string> { PrjTruthy(entry["command"]) ? PrjStr(entry["command"]) : "" };
        if (entry["args"] is JsonArray args) foreach (var arg in args) parts.Add(PrjStr(arg));
        if (!parts.Contains("serve")) return false;
        var joined = string.Join(" ", parts);
        if (joined.Contains("codemode", StringComparison.OrdinalIgnoreCase) || joined.Contains("codemode_runtime"))
            return true;
        var exe =
            (Environment.GetEnvironmentVariable(InternalEnv.Exe) ?? Environment.ProcessPath ?? "oml")
                .Replace('\\', '/');
        var own = (exe.Contains(' ') ? "\"" + exe + "\"" : exe) + " code";
        var words = Regex.Matches(own, "\"[^\"]*\"|\\S+").Select(m => m.Value.Trim('"')).ToList();
        string Stem(string word)
        {
            var w = word.Replace('\\', '/');
            w = w[(w.LastIndexOf('/') + 1)..];
            var dot = w.LastIndexOf('.');
            return (dot > 0 ? w[..dot] : w).ToLowerInvariant();
        }
        return Stem(parts[0]) == Stem(words[0]) && parts.Skip(1).Take(words.Count - 1).SequenceEqual(words.Skip(1));
    }

    // project.py starting_policy: reads run, everything else asks, deletes never run.
    static JsonObject PrjStartingPolicy(List<(string Name, List<JsonObject> Tools)> byConnector)
    {
        var allow = new JsonArray();
        var ask = new JsonArray();
        foreach (var (ns, tools) in byConnector)
        {
            var annotated =
                tools.Where(t => t["annotations"] is JsonObject n && n.ContainsKey("readOnlyHint")).ToList();
            if (annotated.Count > 0)
            {
                foreach (var t in annotated)
                    if (t["annotations"]!["readOnlyHint"] is JsonValue v && v.GetValueKind() == JsonValueKind.True)
                        allow.Add($"{ns}.{PyJson.Str(t["name"])}");
            }
            else foreach (var prefix in ReadPrefixes) allow.Add($"{ns}.{prefix}*");
            foreach (var t in tools)
                if (t["annotations"] is JsonObject n && n["destructiveHint"] is JsonValue dv
                    && dv.GetValueKind() == JsonValueKind.True
                    && !(n["readOnlyHint"] is JsonValue rv && rv.GetValueKind() == JsonValueKind.True))
                    ask.Add($"{ns}.{PyJson.Str(t["name"])}");
        }
        var policy = new JsonObject
        {
            ["mode"] = "enforce",
            ["default"] = "ask",
            ["allow"] = allow,
            ["deny"] = PrjStrings("*.delete_*")
        };
        if (ask.Count > 0) policy["ask"] = ask;
        return policy;
    }
}
