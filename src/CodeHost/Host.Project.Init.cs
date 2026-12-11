using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.CodeHost;

// `oml code init` (project.py init, wrapped by oml_code.py init_for_oml): the project root from
// InternalEnv.CodeProject, the config in <root>/.oml/codemode.json with work_dir left out unless --work-dir was given,
// a server called oml left out. Everything that decides what is written is done before anything is: a server list this
// port cannot read the way Python does, a connector that is not mcp-stdio and a server that fails to answer all return
// null, and the Python host does the whole of it (its error texts for those are its own).
internal sealed partial class Host
{
    sealed class InitUnsupported : Exception;

    static readonly string[] IgnoreEntries = [".codemode/", ".codemode-work/"];

    static int? CmdInit(List<string> rest, bool json, string home, string codemode, string configPath)
    {
        var a = ProjectArgs.Parse(rest, ["--from", "--out", "--work-dir"], ["--force"]);
        if (a is null || a.Positional.Count != 0) return null;
        try { return InitProject(a, json, home); }
        catch (HostError e) { return Error(e, json); }
        catch (Exception e) when (e is InitUnsupported or IOException or UnauthorizedAccessException or JsonException
            or DecoderFallbackException or InvalidOperationException)
        { return null; }
    }

    // str(Path(text)): backslashes on Windows; null when Path would also drop segments (a "." or an empty one).
    static string PrjPath(string text)
    {
        var s = text.Replace('/', '\\');
        var body = s.StartsWith(@"\\", StringComparison.Ordinal) ? s[2..] : s;
        if (body.Contains(@"\\") || body.Split('\\').Any(p => p == ".")
            || (body.Length > 1 && body.EndsWith('\\') && !(body.Length == 3 && body[1] == ':')))
            throw new InitUnsupported();
        return s;
    }

    static int InitProject(ProjectArgs a, bool json, string home)
    {
        a.Values.TryGetValue("--out", out var outText);
        a.Values.TryGetValue("--from", out var sourceText);
        a.Values.TryGetValue("--work-dir", out var workText);
        var force = a.Flags.Contains("--force");
        var folder =
            Environment.GetEnvironmentVariable(InternalEnv.CodeProject) is { Length: > 0 } project ? project
            : Environment.CurrentDirectory;
        var root = PrjPath(folder);
        var target = string.IsNullOrEmpty(outText) ? root.TrimEnd('\\') + @"\.oml\codemode.json" : PrjPath(outText);
        var userWork = !string.IsNullOrEmpty(workText);
        var work = userWork ? workText! : ".oml/code";
        if ((File.Exists(target) || Directory.Exists(target)) && !force)
            throw new HostError(
                "UsageError",
                $"{target} already exists",
                $"Check it with: {Cmd("doctor")}    To write it again from the server list, add --force.",
                2);
        var notes = new List<string>();
        var export = new List<string>();
        var connectors = new JsonObject();
        var found = ConnectorsFromList(root, sourceText, connectors, export, notes);

        var raw = new JsonObject { ["connectors"] = connectors };
        if (Directory.Exists(root + @"\codemode_helpers")) raw["helpers"] = "codemode_helpers";
        var workDir = work.Trim().Replace('\\', '/').TrimEnd('/');
        if (workDir.Length == 0 || workDir.Any(c => c < ' ')) throw new InitUnsupported();
        if (userWork) raw["work_dir"] = workDir;

        // Answers from the servers, side by side, before anything is written.
        var answers = AskServers(connectors);
        if (connectors.ContainsKey("repo") && PyJson.Str(connectors["repo"]!["type"]) == "commands")
        {
            raw["policy"] = new JsonObject
            {
                ["mode"] = "enforce",
                ["default"] = "ask",
                ["allow"] = PrjStrings("repo.status", "repo.log"),
                ["deny"] = PrjStrings("*.delete_*"),
            };
            answers["repo"] = (2, 0.0, []);
        }
        else raw["policy"] = PrjStartingPolicy(connectors.Select(c => (c.Key, answers[c.Key].List)).ToList());
        // Reordered to the key order project.py writes: connectors, policy, helpers, work_dir.
        var ordered = new JsonObject();
        foreach (var key in new[] { "connectors", "policy", "helpers", "work_dir" })
            if (raw[key] is { } value) ordered[key] = value.DeepClone();
        raw = ordered;

        var (reportPolicy, dropOml) = DropOmlServer(raw, notes);
        WriteConfig(target, PrjIndented(raw, 0) + "\n");

        // From here on nothing returns null: the config is written.
        var reportConnectors = ReportConnectors(connectors, dropOml, answers);
        var report = new JsonObject
        {
            ["status"] = "completed",
            ["config"] = target,
            ["from"] = found,
            ["connectors"] = reportConnectors,
            ["policy"] = reportPolicy,
            ["export"] = new JsonArray(export.Select(e => (JsonNode?)e).ToArray()),
            ["notes"] = new JsonArray(notes.Select(n => (JsonNode?)n).ToArray()),
            ["gitignore"] = UpdateGitignore(root, IgnoreEntriesFor(root, home, workDir)),
        };
        var next = NextSteps(target, export);
        report["next"] = next;
        if (json) { Out(PyJson.Dumps(report)); return 0; }
        PrintInitReport(report, found, reportConnectors, reportPolicy, answers, notes);
        return 0;
    }

    static void PrintInitReport(JsonObject report, string? found, JsonObject reportConnectors, JsonObject reportPolicy,
        Dictionary<string, (int Tools, double Seconds, List<JsonObject> List)> answers, List<string> notes)
    {
        Out($"wrote {report["config"]!.GetValue<string>()}{(found is not null ? $"  (from {found})" : "")}");
        foreach (var (name, info) in reportConnectors)
            Out(
                $"  [ok  ] {name} ({PyJson.Str(info!["type"])}): {info["tools"]!.ToJsonString()} tools, {ProjectArgs.Fixed1(Math.Round(answers[name].Seconds, 2))}s");
        string Join(string key) => string.Join(", ", ((JsonArray)reportPolicy[key]!).Select(PyJson.Str));
        Out(
            $"policy: default ask; allowed without asking: {(Join("allow").Length > 0 ? Join("allow") : "nothing")}; never: {(Join("deny").Length > 0 ? Join("deny") : "nothing")}");
        Out(".gitignore: " + report["gitignore"]!.GetValue<string>());
        foreach (var note in notes) Out("note: " + note);
        Out("next:");
        foreach (var step in report["next"]!.AsArray()) Out("  - " + step!.GetValue<string>());
    }

    // The server list (--from, else the one found in the project) becomes the connectors; a project with none but a git
    // repository starts with two read-only git commands as an example. Returns the list's path.
    static string? ConnectorsFromList(
        string root, string? sourceText, JsonObject connectors, List<string> export, List<string> notes)
    {
        string? found;
        if (!string.IsNullOrEmpty(sourceText))
        {
            found = PrjPath(sourceText);
            if (!File.Exists(found))
                throw new HostError("UsageError", $"the server list {found} does not exist", null, 2);
        }
        else found = PrjFindList(root);
        if (found is not null)
        {
            var text = PrjReadText(found);
            JsonNode? parsed;
            try { parsed = PyJson.Parse(text); }
            catch (JsonException) { throw new InitUnsupported(); } // Python's own message for unreadable JSON
            if (parsed is not JsonObject data)
                throw new HostError("ConfigError", $"{found} is not a JSON object", null, 2);
            var servers = data["mcpServers"] as JsonObject ?? data["servers"] as JsonObject
                ?? throw new HostError(
                    "ConfigError",
                    $"{found} has no server list",
                    "Expected {\"mcpServers\": {\"name\": {\"command\": ..., \"args\": [...]}}}.",
                    2);
            ConnectorsFromServers(servers, connectors, export, notes);
            if (connectors.Count == 0)
                throw new HostError("UsageError", $"{found} lists no server this runtime can connect to",
                    notes.Count > 0 ? string.Join(" ", notes)
                        : "Add a server to it, or see docs/ADOPTING.md for a project with no MCP server.", 2);
        }
        else if (Directory.Exists(root + @"\.git") || File.Exists(root + @"\.git"))
        {
            connectors["repo"] = JsonNode.Parse("""
                {"type": "commands", "tools": {
                  "status": {"description": "Files changed in the working tree.", "command": ["git", "status", "--short"]},
                  "log": {"description": "The last commits, one line each.", "command": ["git", "log", "--oneline", "-n", "{count}"],
                          "params": {"count": {"type": "integer", "default": 10}}}}}
                """);
            notes.Add(
                "No MCP server list was found (.mcp.json, or mcp.json in a dot-folder of the project), so the config starts with a commands connector: two read-only git commands as an example. Add the project's own commands next to them.");
        }
        else
            throw new HostError("UsageError", $"no MCP server list was found in {root}",
                "Looked for .mcp.json, or mcp.json in a dot-folder of the project. Name one with --from FILE, or write codemode.json by hand: docs/ADOPTING.md shows a commands connector for a project with no MCP server.", 2);
        return found;
    }

    // Starts every stdio server at once and asks it for its tools; anything this port cannot match to Python's answer
    // is unsupported.
    static Dictionary<string, (int Tools, double Seconds, List<JsonObject> List)> AskServers(JsonObject connectors)
    {
        var answers =
            new Dictionary<string, (int Tools, double Seconds, List<JsonObject> List)>(StringComparer.Ordinal);
        var stdio = connectors.Where(c => PyJson.Str(c.Value!["type"]) == "mcp-stdio").ToList();
        if (stdio.Count != connectors.Count
            && !(connectors.Count == 1 && connectors.ContainsKey("repo")
            && PyJson.Str(connectors["repo"]!["type"]) == "commands")) throw new InitUnsupported();
        var clients = new List<(string Name, McpConnector Client)>();
        try
        {
            foreach (var (name, spec) in stdio)
            {
                var s = (JsonObject)spec!;
                // read from the project root by Python
                if (PyJson.Str(s["cwd"]) is { Length: > 0 } cwd && !Path.IsPathRooted(cwd)) throw new InitUnsupported();
                var command = ((JsonArray)s["command"]!)[0]!.GetValue<string>();
                if ((command.Contains('/') || command.Contains('\\')) && !Path.IsPathRooted(command))
                    throw new InitUnsupported();
                clients.Add((name, new McpConnector(name, (JsonObject)s.DeepClone(), 20)));
            }
            var timing = new Dictionary<string, Stopwatch>();
            var starts = clients.Select(c =>
            {
                var watch = Stopwatch.StartNew();
                timing[c.Name] = watch;
                return Task.Run(
                    async () => { var why = await c.Client.EnsureStartedAsync(); watch.Stop(); return why; });
            }).ToArray();
            Task.WaitAll(starts);
            for (var i = 0; i < clients.Count; i++)
            {
                // a server that does not answer: Python reports it
                if (starts[i].Result is not null) throw new InitUnsupported();
                answers[clients[i].Name] =
                    (
                        clients[i].Client.Tools.Count,
                        Math.Round(timing[clients[i].Name].Elapsed.TotalSeconds, 2),
                        clients[i].Client.Tools);
            }
        }
        finally { foreach (var (_, client) in clients) client.Dispose(); }
        return answers;
    }

    // oml_code.py: a server called oml is left out of the config, with the rules written for it. Returns the policy
    // the report shows (it keeps nothing of oml's rules) and whether the server was dropped.
    static (JsonObject ReportPolicy, bool DropOml) DropOmlServer(JsonObject raw, List<string> notes)
    {
        var policy = (JsonObject)raw["policy"]!;
        var reportPolicy = new JsonObject
        {
            ["default"] = "ask",
            ["allow"] = policy["allow"]!.DeepClone(),
            ["ask"] = policy["ask"]?.DeepClone() ?? new JsonArray(),
            ["deny"] = policy["deny"]!.DeepClone(),
        };
        var dropOml = ((JsonObject)raw["connectors"]!).ContainsKey("oml");
        if (dropOml)
        {
            ((JsonObject)raw["connectors"]!).Remove("oml");
            foreach (var key in new[] { "allow", "ask", "deny" })
            {
                if (policy[key] is JsonArray list) RemoveOmlRules(list);
                if (reportPolicy[key] is JsonArray shown) RemoveOmlRules(shown);
            }
            notes.Add("The server list names an oml MCP server; it is left out: oml code adds its own oml connector.");
        }
        return (reportPolicy, dropOml);
    }

    static void RemoveOmlRules(JsonArray list)
    {
        for (var i = list.Count - 1; i >= 0; i--)
        {
            var tool = list[i] is JsonObject o ? PyJson.Str(o["tool"]) : PyJson.Str(list[i]);
            if (tool is not null && tool.StartsWith("oml.", StringComparison.Ordinal)) list.RemoveAt(i);
        }
    }

    static void WriteConfig(string target, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
        try { File.WriteAllText(target, text, new UTF8Encoding(false)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new HostError(
                "UsageError", $"cannot write {target}: {e.Message}", "Name a file you can write with --out FILE.", 2);
        }
    }

    static JsonObject ReportConnectors(
        JsonObject connectors,
        bool dropOml,
        Dictionary<string, (int Tools, double Seconds, List<JsonObject> List)> answers)
    {
        var reportConnectors = new JsonObject();
        foreach (var (name, spec) in connectors)
        {
            if (name == "oml" && dropOml) continue;
            reportConnectors[name] = new JsonObject
            {
                ["type"] = PyJson.Str(spec!["type"]),
                ["tools"] = answers[name].Tools,
                ["seconds"] = JsonNode.Parse(PrjSeconds(answers[name].Seconds)),
            };
        }
        return reportConnectors;
    }

    static JsonArray NextSteps(string target, List<string> export)
    {
        var next = new JsonArray
        {
            $"Read the policy in {Path.GetFileName(target)}: reads are allowed, everything else asks first. Allow the writes you are happy to leave to the agent.",
            $"Check the setup at any time with: {Cmd("doctor")}",
            $"Give the agent its instructions: {Cmd("instructions")} prints a block for the project's instructions file (AGENTS.md or the like).",
        };
        if (export.Count > 0) next.Insert(0, $"Export these variables before running: {string.Join(", ", export)}");
        return next;
    }

    static JsonArray PrjStrings(params string[] items) =>
        new(items.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());

    static string PrjSeconds(double seconds)
    {
        var text = seconds.ToString("R", CultureInfo.InvariantCulture);
        return text.Contains('.') || text.Contains('E') ? text : text + ".0";
    }

    // json.dumps(value, indent=2, ensure_ascii=True)
    static string PrjIndented(JsonNode? node, int level)
    {
        var pad = new string(' ', 2 * (level + 1));
        var close = new string(' ', 2 * level);
        switch (node)
        {
            case JsonObject o when o.Count > 0:
                return "{\n" + string.Join(
                    ",\n",
                    o.Select(p => pad + PyJson.Quote(p.Key) + ": " + PrjIndented(p.Value, level + 1))) + "\n" + close
                        + "}";
            case JsonArray a when a.Count > 0:
                return "[\n" + string.Join(",\n", a.Select(v => pad + PrjIndented(v, level + 1))) + "\n" + close + "]";
            default:
                return PyJson.Dumps(node);
        }
    }

    // textio.read_text: the encoding from a byte-order mark, every line end a \n.
    static string PrjReadText(string path)
    {
        var data = File.ReadAllBytes(path);
        string text;
        if (data.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE, 0x00, 0x00 })
            || data.AsSpan().StartsWith(new byte[] { 0x00, 0x00, 0xFE, 0xFF })) throw new InitUnsupported();
        if (data.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
            text = Encoding.UTF8.GetString(data, 3, data.Length - 3);
        else if (data.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }))
            text = Encoding.Unicode.GetString(data, 2, data.Length - 2);
        else if (data.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF }))
            text = Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
        else text = new UTF8Encoding(false, true).GetString(data);
        return text.Replace("\r\n", "\n").Replace("\r", "\n");
    }

    // project.py find_server_list: .mcp.json in the root, else the first mcp.json in a dot-folder, by name.
    static string? PrjFindList(string root)
    {
        if (File.Exists(root + @"\.mcp.json")) return root + @"\.mcp.json";
        if (!Directory.Exists(root)) return null;
        foreach (var dir in Directory.GetDirectories(root, ".*").Order(StringComparer.OrdinalIgnoreCase))
            if (File.Exists(Path.Combine(dir, "mcp.json"))) return root + @"\" + Path.GetFileName(dir) + @"\mcp.json";
        return null;
    }

    static string PrjStr(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => throw new InitUnsupported(),
    };

    // project.py ignore_entries: the data folder and the folder agents write programs into, as paths below the project
    // root; none for a folder outside it.
    internal static List<string> IgnoreEntriesFor(string root, string dataHome, string workDir)
    {
        var entries = new List<string>();
        var rootFull = Path.GetFullPath(root);
        foreach (var folder in new[] { Path.GetFullPath(dataHome), Path.GetFullPath(Path.Combine(rootFull, workDir)) })
        {
            var relative = Path.GetRelativePath(rootFull, folder).Replace('\\', '/');
            if (relative is "." or "" || relative.StartsWith("..", StringComparison.Ordinal)
                || Path.IsPathRooted(relative)) continue;
            if (!entries.Contains(relative + "/")) entries.Add(relative + "/");
        }
        return entries;
    }

    static readonly char[] LineBreaks =
        ['\n', '\r', '\v', '\f', '\x1c', '\x1d', '\x1e', '\x85', (char)0x2028, (char)0x2029];

    internal static List<string> GitignoreLines(string existing, IEnumerable<string> entries)
    {
        var present = existing.Split(LineBreaks).Select(l => l.Trim().TrimEnd('/')).ToHashSet(StringComparer.Ordinal);
        return entries.Where(e => !present.Contains(e.TrimEnd('/')) && !present.Contains("/" + e.TrimEnd('/')))
            .ToList();
    }

    static string UpdateGitignore(string root, List<string> entries)
    {
        var path = root + @"\.gitignore";
        if (!File.Exists(path) && !Directory.Exists(root + @"\.git") && !File.Exists(root + @"\.git"))
            return "skipped: this folder is not a git repository";
        if (entries.Count == 0) return "nothing to add: the data folder and the work folder are outside the project";
        try
        {
            var existing = File.Exists(path) ? Encoding.UTF8.GetString(File.ReadAllBytes(path)) : "";
            var missing = GitignoreLines(existing, entries);
            if (missing.Count == 0) return "already has " + string.Join(", ", entries);
            var newline = existing.Contains("\r\n") ? "\r\n" : "\n";
            var block = (existing.Length == 0 || existing.EndsWith('\n') || existing.EndsWith('\r') ? "" : newline)
                + string.Join(newline, missing.Prepend("# codemode: run records and working files")) + newline;
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write);
            stream.Write(new UTF8Encoding(false).GetBytes(block));
            return "added " + string.Join(", ", missing);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "could not update .gitignore: " + e.Message;
        }
    }
}
