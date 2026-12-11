using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.CodeHost;

// search, describe, prompt, instructions, config (see Host.Ported.cs), with the arguments, JSON, exit codes and text of
// cmd_search, cmd_describe, cmd_prompt, cmd_instructions and cmd_config in codemode_runtime/cli.py. Each returns null
// for what it does not take (an option other than the ones argparse has spelled out in full, --daemon, a config that
// only the Python host reads: a guidance file, a relative helpers folder, an llm endpoint in the environment, a
// connector that is not plain), and then the Python host answers; nothing has been printed by then.
//
// The long texts are not copied here. prompt and instructions read them out of the Python files that own them
// (codemode_runtime/runtime.py, instructions.py, codemode/oml_guide.py), as the Python host does when it imports them:
// an edit there reaches this host too, and a file that no longer has the shape read here (PyConst) sends the command to
// the Python host. What is written here: the formatting those files do with them (Format), the fallback list and the
// policy words of oml_guide.prompt, and the config's resolved view (ConfigView).
internal sealed partial class Host
{
    // argparse for a command of this file: names of flags, names of options that take a value, how many positionals.
    // Null for anything else (a prefix of a long option, "--", a negative number, an unknown option): argparse says
    // what is wrong.
    static (List<string> Positional, HashSet<string> Flags, Dictionary<string, string> Values)? ParseQuery(
        List<string> rest, string[] flags, string[] valued, int maxPositional)
    {
        var positional = new List<string>();
        var set = new HashSet<string>(StringComparer.Ordinal);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < rest.Count; i++)
        {
            var a = rest[i];
            if (a.Length > 1 && a[0] == '-')
            {
                string? inline = null;
                var name = a;
                if (a.StartsWith("--", StringComparison.Ordinal) && a.IndexOf('=') is > 2 and var eq)
                {
                    inline = a[(eq + 1)..];
                    name = a[..eq];
                }
                if (flags.Contains(name) && inline is null) { set.Add(name); continue; }
                if (!valued.Contains(name)) return null;
                string value;
                if (inline is not null) value = inline;
                else if (i + 1 < rest.Count) value = rest[++i];
                else return null;
                if (value.StartsWith('-') && !Regex.IsMatch(value, @"^-[0-9]+$")) return null;
                values[name] = value;
                continue;
            }
            if (a == "-") return null;
            positional.Add(a);
        }
        return positional.Count > maxPositional ? null : (positional, set, values);
    }

    // The config as the Python host would take it, or false: the checks of config.py for what Host's constructor lets
    // through. guidance: false for search and describe, which never read it (a guidance file that cannot be read is not
    // their error).
    bool PlainConfig(bool guidance = true)
    {
        static bool Num(JsonNode? n, out double d)
        {
            d = 0;
            return n is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number
                && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d);
        }
        static bool Whole(JsonNode? n, out double d) =>
            Num(n, out d) && d == Math.Floor(d)
            && !(n!.ToJsonString().Contains('.') || n.ToJsonString().Contains('e') || n.ToJsonString().Contains('E'));
        static bool Names(JsonNode? n) =>
            n is JsonArray list && list.Count > 0 && list.All(x => PyJson.IsString(x, out var s) && s.Length > 0);
        var reserved = new[]
        {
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
            "ToolError"
        };
        var connectors = Config["connectors"] as JsonObject;
        if (connectors is null || connectors.Count == 0) return false;
        var valid = new[]
        {
            "type",
            "call_timeout_s",
            "startup_timeout_s",
            "max_concurrency",
            "serial",
            "secrets",
            "parse_json_text",
            "command",
            "env",
            "inherit_env",
            "cwd",
            "processes",
            "on_abandon"
        };
        foreach (var (name, node) in connectors)
        {
            if (!Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$") || name.StartsWith('_') || reserved.Contains(name)
                || name == "helpers") return false;
            if (node is not JsonObject spec || spec.Any(p => !valid.Contains(p.Key)) || spec.ContainsKey("inherit_env")
                || !Names(spec["command"])) return false;
            foreach (var key in new[] { "call_timeout_s", "startup_timeout_s" })
                if (spec.ContainsKey(key) && (!Num(spec[key], out var seconds) || seconds <= 0)) return false;
            if (spec.ContainsKey("max_concurrency") && (!Whole(spec["max_concurrency"], out var mc) || mc < 1))
                return false;
            if (spec.ContainsKey("processes") && (!Whole(spec["processes"], out var pr) || pr < 1 || pr > 8))
                return false;
            if (spec.ContainsKey("serial") && spec["serial"] is not JsonArray) return false;
            if (spec.ContainsKey("secrets") && spec["secrets"] is not JsonArray) return false;
            if (spec.ContainsKey("parse_json_text")
                && !(spec["parse_json_text"] is JsonValue b && b.TryGetValue<bool>(out _))) return false;
            if (spec.ContainsKey("on_abandon") && PyJson.Str(spec["on_abandon"]) is not ("notify" or "restart"))
                return false;
            if (spec.ContainsKey("cwd") && !PyJson.IsString(spec["cwd"], out _)) return false;
            if (spec["env"] is { } env && (env is not JsonObject map || map.Any(p => !PyJson.IsString(p.Value, out _))))
                return false;
        }
        if (Config["limits"] is JsonObject limits)
            foreach (var (k, v) in limits)
            {
                if (k == "call_timeouts")
                {
                    if (v is not JsonObject t || t.Any(p => p.Key.Length == 0 || !Num(p.Value, out var s) || s <= 0))
                        return false;
                    continue;
                }
                if (!Num(v, out var d) || d < (k == "max_result_chars" ? -1 : 0)
                    || (d == 0 && k is not ("catalog_cache_s" or "max_result_chars"))) return false;
            }
        if (Config["approval"] is JsonObject approval && approval.ContainsKey("ttl_s")
            && (!Num(approval["ttl_s"], out var ttl) || ttl < 0)) return false;
        if (Config["retention"] is { } retention
            && (retention is not JsonObject r
            || r.Any(p => !(p.Key is "max_age_days" or "max_executions") || !Num(p.Value, out var n) || n < 0)))
            return false;
        if (Config["executor"] is JsonObject executor && executor.ContainsKey("warm_pool_size")
            && (!Whole(executor["warm_pool_size"], out var warm) || warm < 1 || warm > 8)) return false;
        if (Config["llm"] is { } llm && llm is not JsonObject { Count: 0 }) return false;
        if (Config["agent"] is { } agent && !PyJson.IsString(agent, out _)) return false;
        // A relative helpers folder is read from the folder of the config or the current one, as config.py decides: the
        // Python host's.
        if (Config["helpers"] is { } helpers
            && !(PyJson.IsString(helpers, out var folder) && folder.Length > 0 && Path.IsPathRooted(folder)))
            return false;
        if (Config["work_dir"] is { } wd && !PyJson.IsString(wd, out _)) return false;
        return WorkDir() is not null && (!guidance || Guidance(out _));
    }

    // config.py: forward slashes, no trailing one; null where the Python host refuses it.
    string? WorkDir()
    {
        var raw = Config.ContainsKey("work_dir") ? PyJson.Str(Config["work_dir"]) : ".codemode-work";
        if (raw is null) return null;
        var text = raw.Trim().Replace('\\', '/').TrimEnd('/');
        return text.Length == 0 || text.Any(c => c < ' ') ? null : text;
    }

    // The guidance text of the config (a string; a file is read by the Python host), cut to nothing: a text over the
    // limit is the Python host's.
    bool Guidance(out string text)
    {
        text = "";
        var spec = Config["guidance"];
        if (spec is null) return true;
        if (!PyJson.IsString(spec, out var s) || s.Trim().Length == 0) return false;
        text = s.Trim();
        return PyJson.PyLen(text) <= (int)Limit("max_guidance_chars");
    }

    // stdout and stderr as Python wrote them under -X utf8.
    static void WriteUtf8(Stream stream, string text)
    {
        var bytes = new UTF8Encoding(false).GetBytes((text + "\n").Replace("\n", Environment.NewLine));
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    static void OutU(string text) => WriteUtf8(Console.OpenStandardOutput(), text);
    static void ErrU(string text) => WriteUtf8(Console.OpenStandardError(), text);

    // What the Python host does with a tool lookup that fails: not found (exit 5), or hand the command over (null).
    static HostError? NotFound(Gateway.ToolFail e)
    {
        if (e.Type != "UnknownTool") return null;
        var error = e.Error();
        return new HostError("NotFound", e.Message, PyJson.Str(error["hint"]), 5);
    }

    // True when the Python host's cache folder holds a result shape or an arguments example it would add to a
    // description.
    bool HasSeenResults()
    {
        var cache = Path.Combine(Home, "cache");
        if (!Directory.Exists(cache)) return false;
        return Directory.EnumerateFiles(cache, "shape-*").Any() || Directory.EnumerateFiles(cache, "args-*").Any();
    }

    bool HasToolExamples()
    {
        foreach (var connector in Connectors.Values)
            foreach (var tool in connector.Tools)
                if (tool is JsonObject o
                    && (o["examples"] is JsonArray { Count: > 0 } || o["input_examples"] is JsonArray { Count: > 0 }))
                    return true;
        return false;
    }

    int? CmdSearch(List<string> rest, bool json)
    {
        if (ParseQuery(rest, ["--full", "--describe"], ["--limit", "--namespace"], 1) is not { } a) return null;
        int? limit = null;
        if (a.Values.TryGetValue("--limit", out var text))
        {
            if (!Regex.IsMatch(text, @"^-?[0-9]{1,9}$")) return null;
            limit = int.Parse(text, CultureInfo.InvariantCulture);
        }
        if (!PlainConfig(false)) return null;
        var query = a.Positional.FirstOrDefault() ?? "";
        var describe = a.Flags.Contains("--describe");
        // lastResultShape and lastArgsExample come from the Python host's cache
        if (describe && (HasSeenResults() || HasToolExamples())) return null;
        JsonArray hits;
        int total;
        try
        {
            (hits, total) =
                Catalog.Search(
                    query,
                    limit ?? Catalog.DefaultLimit(query),
                    a.Values.GetValueOrDefault("--namespace"),
                    describe,
                    a.Flags.Contains("--full"));
        }
        catch (Gateway.ToolFail e) { return NotFound(e) is { } error ? throw error : null; }
        if (json) OutU(PyJson.Dumps(hits));
        else
            foreach (var hit in hits)
            {
                OutU($"{PyJson.Str(hit!["signature"])}    [{PyJson.Str(hit["policy"])}]");
                if (PyJson.Str(hit["description"]) is { Length: > 0 } d) OutU("    " + d);
            }
        if (total > hits.Count)
            ErrU($"showing {hits.Count} of {total} matches; pass --limit {total} for all of them, or narrow the query");
        return 0;
    }

    int? CmdDescribe(List<string> rest, bool json)
    {
        if (ParseQuery(rest, ["--compact"], [], 1) is not { Positional.Count: 1 } a) return null;
        if (!PlainConfig(false)) return null;
        var target = a.Positional[0];
        JsonObject detail;
        try
        {
            detail = Catalog.Describe(target, a.Flags.Contains("--compact"));
            if (PyJson.Str(detail["kind"]) == "tool")
            {
                var entry = Catalog.Resolve(PyJson.Str(detail["path"])!);
                // The Python host adds what it has seen of the tool, and the server's own examples; this host cannot
                // read those.
                if (HasToolExamples() || (entry.OutputSchema is null && HasSeenResults())) return null;
                // fit_schema cuts it
                if (entry.InputSchema is not null
                    && PyJson.Dumps(entry.InputSchema).Length > Limit("max_value_bytes") * 3 / 10) return null;
                if (entry.Original != entry.Name) detail["originalName"] = entry.Original;
            }
        }
        catch (Gateway.ToolFail e)
        {
            if (NotFound(e) is not { } error) return null;
            throw error;
        }
        catch (HostError e) when (e.Type == "NotFound" && target.StartsWith("snippet:", StringComparison.Ordinal))
        {
            // the catalog of the Python host adds no hint to a missing snippet (snippet get does)
            throw new HostError("NotFound", e.Message, null, 5);
        }
        if (json) OutU(PyJson.Dumps(detail)); else OutU(Indent(detail, 0));
        return 0;
    }
}
