using System.Globalization;
using System.Text;
using System.Text.Json;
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

    // The value of NAME = """...""" in a Python source file: the text of the literal, with \\ and a trailing line
    // continuation unescaped. Null for any other escape, or a file or name that is not there.
    string? PyConst(string relative, string name)
    {
        var file = Path.Combine(Codemode, relative.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(file)) return null;
        var source = File.ReadAllText(file, new UTF8Encoding(false)).Replace("\r\n", "\n");
        var m =
            Regex.Match(
                source,
                "^" + Regex.Escape(name) + " = \"\"\"\\\\\\n(.*?)\"\"\"",
                RegexOptions.Multiline | RegexOptions.Singleline);
        if (!m.Success) return null;
        var raw = m.Groups[1].Value;
        var sb = new StringBuilder();
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '\\') { sb.Append(raw[i]); continue; }
            if (i + 1 >= raw.Length) return null;
            var next = raw[++i];
            if (next == '\\') sb.Append('\\');
            else if (next == '\n') { }
            else return null;
        }
        return sb.ToString();
    }

    // str.format with named fields: {{ and }} are braces, {name} is a value; any other brace is an error (null).
    static string? Format(string text, Dictionary<string, string> values)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '{' && i + 1 < text.Length && text[i + 1] == '{') { sb.Append('{'); i++; }
            else if (c == '}' && i + 1 < text.Length && text[i + 1] == '}') { sb.Append('}'); i++; }
            else if (c == '{')
            {
                var end = text.IndexOf('}', i);
                if (end < 0 || !values.TryGetValue(text[(i + 1)..end], out var value)) return null;
                sb.Append(value);
                i = end;
            }
            else if (c == '}') return null;
            else sb.Append(c);
        }
        return sb.ToString();
    }

    static readonly (string Name, string Text)[] OmlFallback =
    [
        ("read",
            "commands that only read: inspect, describe, find, query, tree, flow, stats, header, export, check, review, "
                 + "architecture --publish-order, map, doc, spec, explain-warning, memory recall/list, batch, help and a command's --help."),
        ("write",
            "commands that write a new file: new, apply (to a staged copy), migrate, spec check, memory add/retract; "
                  + "architecture, app extract/pack, openapi, test bdd, test scenarios, test data module (they write a file by default); "
                  + "a read command with a file output (--out, --html, --md, --notes, --save, --prepare, --assets, --init-rules, --force, check --json <file>)."),
        ("gated", "install, publish, references, pull, apply --user-approved, studio open."),
    ];

    // oml_guide.prompt(tools): tools are (name, description, policy) as the server and the policy give them; none: the
    // fallback list.
    string? OmlPrompt(List<(string Name, string Text, string? Action)> tools)
    {
        var body = PyConst("oml_guide.py", "_BODY");
        string reads;
        try
        {
            reads =
                File.ReadAllText(Path.Combine(Codemode, "oml_reads.txt"), new UTF8Encoding(false)).Replace("\r\n", "\n")
                    .TrimEnd('\n');
        }
        catch (IOException) { return null; }
        if (body is null) return null;
        var words = new Dictionary<string, string>
        {
            ["allow"] = "runs at once",
            ["ask"] = "pauses until the user approves",
            ["deny"] = "denied"
        };
        var defaults = new Dictionary<string, string> { ["read"] = "allow", ["write"] = "allow", ["gated"] = "ask" };
        var lines = new List<string>
        {
            "The oml namespace runs the oml command line (OutSystems 11 modules). Its tools:"
        };
        foreach (var (name, text, action) in tools.Count > 0 ? tools
            : OmlFallback.Select(f => (f.Name, f.Text, (string?)defaults.GetValueOrDefault(f.Name))).ToList())
        {
            var summary =
                string.Join(
                    " ",
                    (text.Length > 0 ? text : OmlFallback.FirstOrDefault(f => f.Name == name).Text ?? "")
                        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            lines.Add(
                $"- oml.{name}: {summary}{(words.TryGetValue(action ?? "", out var policy) ? $" ({policy})" : "")}");
        }
        return string.Join("\n", lines) + "\n" + body.Replace("{READS}", reads);
    }

    // The oml tools as the server describes them, for the prompt: none when the server cannot be asked.
    List<(string Name, string Text, string? Action)> OmlTools()
    {
        try
        {
            var (hits, _) = Catalog.Search("", int.MaxValue, "oml", false, full: true);
            return hits.Select(
                h =>
                    (
                        PyJson.Str(h!["path"])![(PyJson.Str(h["path"])!.IndexOf('.') + 1)..],
                        PyJson.Str(h["description"]) ?? "",
                        PyJson.Str(h["policy"]))).ToList();
        }
        catch (Gateway.ToolFail) { return []; }
    }

    // Runtime.tool_description plus oml's section; null when the Python host has to say it (a server that does not
    // answer, a guidance file).
    string? ToolDescription()
    {
        var body = PyConst("codemode_runtime/runtime.py", "_TOOL_DESCRIPTION");
        if (body is null) return null;
        var lines = new List<string>();
        var total = 0;
        var counts = new List<(string Name, int Count)>();
        foreach (var name in Connectors.Keys)
        {
            try
            {
                var count = Catalog.List(name).Count;
                counts.Add((name, count));
                total += count;
                lines.Add($"{name} ({count} tools)");
            }
            catch (Gateway.ToolFail) { return null; }
        }
        var text = body + "\n\nNamespaces: " + string.Join(", ", lines) + ".";
        if (total is > 0 and <= 15)
        {
            var names = new List<string>();
            foreach (var (name, count) in counts)
                if (count > 0)
                    names.AddRange(Catalog.Search("", 15, name, false).Hits.Select(h => PyJson.Str(h!["path"])!));
            if (names.Count > 0) text += " Tools: " + string.Join(", ", names.Take(15)) + ".";
        }
        List<string> modules;
        try { modules = CurrentHelpers().Select(p => p.Key).Order(StringComparer.Ordinal).ToList(); }
        catch (HostError) { modules = []; }
        if (modules.Count > 0)
            text +=
                $" Helpers: helpers.<module>.<function>(); modules: {string.Join(", ", modules.Take(30))}. search() lists them.";
        if (!Guidance(out var own)) return null;
        if (own.Length > 0) text += "\n\nFrom this project:\n" + own;
        if (Connectors.ContainsKey("oml"))
        {
            var section = OmlPrompt(OmlTools());
            if (section is null) return null;
            text += "\n\n" + section;
        }
        return text;
    }

    int? CmdPrompt(List<string> rest, bool json)
    {
        if (ParseQuery(rest, [], [], 0) is null || !PlainConfig()) return null;
        var text = ToolDescription();
        if (text is null) return null;
        if (json) OutU(PyJson.Dumps(new JsonObject { ["name"] = "execute", ["description"] = text })); else OutU(text);
        return 0;
    }

    // project.folder_in_project: the folder below the root with forward slashes, or null when it is the root or not
    // inside it.
    static string? FolderInProject(string folder, string root)
    {
        var f = Path.GetFullPath(folder).TrimEnd('\\', '/');
        var r = Path.GetFullPath(root).TrimEnd('\\', '/');
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (f.Length <= r.Length + 1 || !f.StartsWith(r, comparison) || (f[r.Length] != '\\' && f[r.Length] != '/'))
            return null;
        return f[(r.Length + 1)..].Replace('\\', '/');
    }

    int? CmdInstructions(List<string> rest, bool json)
    {
        if (ParseQuery(rest, ["--mcp"], [], 0) is not { } a || !PlainConfig()) return null;
        var mcp = a.Flags.Contains("--mcp");
        var inside = PyConst("codemode_runtime/instructions.py", "_INSIDE");
        var approvalsTemplate = PyConst("codemode_runtime/instructions.py", "_APPROVALS");
        var template = PyConst("codemode_runtime/instructions.py", mcp ? "_MCP" : "_CLI");
        var section = PyConst("oml_guide.py", "_SECTION");
        if (inside is null || approvalsTemplate is null || template is null || section is null) return null;
        var data = FolderInProject(Home, Environment.CurrentDirectory) ?? Path.GetFullPath(Home).Replace('\\', '/');
        if (!Guidance(out var own)) return null;
        var work = WorkDir()!;
        var approvals = Format(approvalsTemplate, new() { ["data"] = data.TrimEnd('/') });
        var text =
            approvals is null ? null
            : Format(
                template,
                new()
                {
                    ["cmd"] = Cmd(),
                    ["work"] = work.TrimEnd('/'),
                    ["inside"] = inside,
                    ["approvals"] = approvals
                });
        if (text is null) return null;
        // The project's helper functions, read and never run: (signature, first line of the docstring).
        List<(string Signature, string Doc)> helpers;
        try
        {
            helpers =
                Catalog.Search("", int.MaxValue, "helpers", false).Hits
                    .Select(h => (PyJson.Str(h!["signature"])!, PyJson.Str(h["description"]) ?? "")).ToList();
        }
        catch (Exception e) when (e is Gateway.ToolFail or HostError) { helpers = []; }
        if (helpers.Count > 0)
        {
            var items =
                helpers.Take(30).Select(h => $"- `{h.Signature}`{(h.Doc.Length > 0 ? ": " + h.Doc : "")}").ToList();
            if (helpers.Count > 30)
                items.Add($"- and {helpers.Count - 30} more: `search(namespace=\"helpers\")` lists them all.");
            text +=
                "\n### This project's helpers\n\nFunctions this project keeps for its programs. Use one before you write the same thing again; `describe(\"helpers.<module>.<function>\")` says more.\n\n"
                + string.Join("\n", items) + "\n";
        }
        if (own.Length > 0) text += "\n### In this project\n\n" + own + "\n";
        // oml_guide.instructions: the oml section, written for the fallback list of tools.
        var prompt = OmlPrompt([]);
        var tail = prompt is null ? null : Format(section, new() { ["prompt"] = prompt });
        if (tail is null) return null;
        text = text.TrimEnd('\n') + "\n\n" + tail.TrimEnd('\n') + "\n";
        if (json) OutU(PyJson.Dumps(new JsonObject { ["instructions"] = text })); else OutU(text);
        return 0;
    }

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
