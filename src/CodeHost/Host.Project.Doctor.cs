using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Sandbox;

namespace OmlCli.CodeHost;

// `oml code doctor` (project.py doctor). Takes a setup that is healthy: every check that would come out "fail" (a
// connector that does not start, a sandbox that does not answer, a helper that does not parse, a data folder that
// cannot be written) returns null before anything is printed, and the Python host reports it in its own words. Warnings
// it knows are printed here. Not taken: a config with "guidance", an unreadable .gitignore, a relative helpers folder.
internal sealed partial class Host
{
    // One Python start answers the interpreter's version and path and whether each helper module parses.
    const string DoctorProbe = """
        import sys, json, ast
        sources = json.loads(sys.stdin.buffer.read().decode("utf-8"))
        found = []
        for name in sorted(sources):
            try:
                tree = ast.parse(sources[name], "<helper:%s>" % name)
            except SyntaxError as exc:
                found.append({"module": name, "error": "SyntaxError: %s (line %s)" % (exc.msg, exc.lineno)})
                continue
            found.append({"module": name, "functions": sum(1 for node in tree.body if isinstance(node, ast.FunctionDef) and not node.name.startswith("_"))})
        sys.stdout.write(json.dumps({"version": "%d.%d.%d" % sys.version_info[:3], "exe": sys.executable, "helpers": found}))
        """;

    int? CmdDoctor(List<string> rest, bool json)
    {
        var a = ProjectArgs.Parse(rest, [], ["--refresh"]);
        if (a is null || a.Positional.Count != 0) return null;
        if (Config.ContainsKey("guidance")) return null;
        if (PythonLookup() is not { Length: > 0 } python) return null;
        var configPath = Path.GetFullPath(ConfigFile);
        if (a.Flags.Contains("--refresh") && Directory.Exists(Path.Combine(Home, "cache"))) RemoveToolCaches();
        var workDir =
            Config["work_dir"] is null ? ".codemode-work"
            : PyJson.Str(Config["work_dir"])?.Trim().Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrEmpty(workDir) || workDir.Any(c => c < ' ')) return null;

        // The connectors start while the rest is checked.
        if (StartConnectors() is not { } started) return null;

        var helpers = CurrentHelpersOrNull();
        if (helpers is null) return null;
        var helpersDir = PyJson.Str(Config["helpers"]);
        if (helpersDir is not null && !Path.IsPathRooted(helpersDir)) return null;
        if (helpers.Sum(h => Encoding.UTF8.GetByteCount(PyJson.Str(h.Value) ?? "")) > Limit("max_value_bytes"))
            return null;
        var probe = Probe(python, helpers, TimeSpan.FromSeconds(Math.Max(0.1, Limit("startup_timeout_s"))));
        if (probe is null || (probe["helpers"] as JsonArray ?? []).Any(h => h!["error"] is not null)) return null;

        var checks = new JsonArray();
        var version = PyJson.Str(probe["version"]) ?? "";
        var parts = version.Split('.').Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        AddCheck(
            checks,
            "python",
            parts[0] > 3 || (parts[0] == 3 && parts[1] >= 9) ? "ok" : "fail",
            $"{version} at {PyJson.Str(probe["exe"])}");
        AddCheck(checks, "config", "ok", configPath);
        if (!AddDataFolderCheck(checks)) return null;
        if (!SandboxCompiles(python)) return null;
        AddCheck(checks, "sandbox", "ok", "a program compiles in the sandbox");

        Task.WaitAll(started.Select(s => (Task)s.Task).ToArray());
        if (AddConnectorChecks(started, checks) is not { } names) return null;
        if (!AddPolicyChecks(checks, names)) return null;
        if (!RequireTerminal)
            AddCheck(
                checks,
                "approval",
                "warn",
                "approve works without a terminal: an agent with a shell could approve its own request",
                "Remove \"require_terminal\": false unless approvals come from a script on purpose.");
        if (helpersDir is not null)
        {
            var count = (probe["helpers"] as JsonArray ?? []).Sum(h => (int)(h!["functions"]?.GetValue<int>() ?? 0));
            AddCheck(
                checks,
                "helpers",
                "ok",
                $"{PrjHelpersPath(helpersDir)}: {helpers.Count} module(s), {count} function(s)");
        }
        AddRecordsCheck(checks);
        if (!AddGitignoreCheck(checks, workDir)) return null;
        return PrintChecks(checks, json);
    }

    static void AddCheck(JsonArray checks, string check, string status, string detail, string hint = "")
    {
        var o = new JsonObject { ["check"] = check, ["status"] = status, ["detail"] = detail };
        if (hint.Length > 0) o["hint"] = hint;
        checks.Add(o);
    }

    // --refresh: the cached tool lists, shapes and arguments go. A file that cannot be removed ends that pattern's
    // pass.
    void RemoveToolCaches()
    {
        foreach (var pattern in new[] { "tools-*.json", "shape-*.json", "args-*.json" })
            foreach (var file in Directory.GetFiles(Path.Combine(Home, "cache"), pattern))
            {
                try { File.Delete(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { break; }
            }
    }

    // Starts every connector; null when one has a relative cwd, which Python reads from the config's own folder.
    List<(string Name, Stopwatch Watch, Task<string?> Task)>? StartConnectors()
    {
        var started = new List<(string Name, Stopwatch Watch, Task<string?> Task)>();
        foreach (var (name, connector) in Connectors)
        {
            var spec = (JsonObject)Config["connectors"]![name]!;
            if (PyJson.Str(spec["cwd"]) is { Length: > 0 } cwd && !Path.IsPathRooted(cwd)) return null;
            var watch = Stopwatch.StartNew();
            started.Add(
                (
                    name,
                    watch,
                    Task.Run(
                        async () => { var why = await connector.EnsureStartedAsync(); watch.Stop(); return why; })));
        }
        return started;
    }

    bool AddDataFolderCheck(JsonArray checks)
    {
        try
        {
            Directory.CreateDirectory(Home);
            var probeFile =
                Path.Combine(Home, ".doctor-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            File.WriteAllText(probeFile, "ok", Encoding.ASCII);
            File.Delete(probeFile);
            AddCheck(checks, "data folder", "ok", Path.GetFullPath(Home));
            return true;
        }
        // a data folder that cannot be written: Python says why
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    // One check per connector; returns the tool names (as called and as listed) for the rule check, or null when a
    // connector does not start or lists a tool without a name (Python says why).
    List<string>? AddConnectorChecks(List<(string Name, Stopwatch Watch, Task<string?> Task)> started, JsonArray checks)
    {
        var names = new List<string>();
        foreach (var (name, watch, task) in started)
        {
            if (task.Result is not null) return null;
            var tools = Connectors[name].Tools;
            var originals = new List<string>();
            foreach (var t in tools)
            {
                if (PyJson.Str(t["name"]) is not { } toolName) return null;
                originals.Add(toolName);
            }
            var mapping = PrjAssignNames(originals);
            names.AddRange(mapping.Values.Select(s => $"{name}.{s}"));
            names.AddRange(mapping.Keys.Select(o => $"{name}.{o}"));
            var seconds = Math.Round(watch.Elapsed.TotalSeconds, 2);
            var detail = $"mcp-stdio: {tools.Count} tools in {ProjectArgs.Fixed1(seconds)}s";
            string status = "ok", hint = "";
            var renamed =
                mapping.Where(p => p.Key != p.Value).Select(p => $"{p.Key} is called as {p.Value}")
                    .Order(StringComparer.Ordinal).ToList();
            var size = tools.Sum(t => PyJson.Dumps(t["inputSchema"]).Length);
            if (seconds > 5.0)
                (status, hint) =
                    (
                        "warn",
                        "It is slow to start. Programs pay for that on every run from the command line; the MCP server mode starts it once.");
            if (size > 200_000)
            {
                status = "warn";
                hint =
                    (hint.Length > 0 ? hint + " " : "")
                    + $"Its schemas are {size / 1000} kB together; describe() shortens the largest.";
            }
            if (tools.Count == 0) (status, hint) = ("warn", "The server answered but lists no tools.");
            if (renamed.Count > 0)
                detail +=
                    "; " + string.Join(
                        "; ", renamed.Take(5)) + (renamed.Count > 5 ? $" and {renamed.Count - 5} more" : "");
            AddCheck(checks, $"connector {name}", status, detail, hint);
        }
        return names;
    }

    // The policy's mode and default, then every rule that names no tool; false when a rule's label cannot be shown.
    bool AddPolicyChecks(JsonArray checks, List<string> names)
    {
        var rules = Policy.Allow.Length + Policy.Ask.Length + Policy.Deny.Length;
        if (Policy.Mode == "observe")
            AddCheck(
                checks,
                "policy",
                "warn",
                "observe mode: decisions are logged and not enforced",
                "Set \"mode\": \"enforce\" once the log shows what the rules would do.");
        else if (Policy.Default == "allow")
            AddCheck(
                checks,
                "policy",
                "warn",
                $"default allow with {rules} rule(s): a tool that no rule names runs without asking",
                "Safer: \"default\": \"ask\", and allow what the agent may do on its own.");
        else AddCheck(checks, "policy", "ok", $"default {Policy.Default}, {rules} rule(s)");
        foreach (var (action, list) in new[] { ("deny", Policy.Deny), ("ask", Policy.Ask), ("allow", Policy.Allow) })
            foreach (var rule in list)
            {
                if (names.Any(n => OmlPolicy.Glob(n, rule.Tool))) continue;
                var ns = rule.Tool.Split('.')[0];
                if (ns.IndexOfAny(['*', '?', '[']) >= 0) continue; // a rule for every namespace states an intent
                if (ProjectArgs.PyRepr(rule.Label) is not { } shown) return false;
                AddCheck(checks, "policy rule", "warn", $"the {action} rule {shown} matches no tool",
                    $"A typo? {(action == "deny" ? "A deny rule that matches nothing denies nothing." : "The tool it was meant for falls under another rule or the default.")} Tool names are listed by: {Cmd("search")}");
            }
        return true;
    }

    void AddRecordsCheck(JsonArray checks)
    {
        var executions = Path.Combine(Home, "executions");
        var logs = Directory.Exists(executions) ? Directory.GetFiles(executions, "ex_*.jsonl").Length : 0;
        long total = 0;
        foreach (var dir in new[] { executions, Path.Combine(Home, "blobs"), Path.Combine(Home, "outputs") })
            if (Directory.Exists(dir)) total += Directory.GetFiles(dir).Sum(f => new FileInfo(f).Length);
        var recordsDetail = $"{logs} execution(s), {ProjectArgs.Fixed1(total / 1e6)} MB";
        if (total > 200L * 1024 * 1024)
            AddCheck(
                checks, "records", "warn", recordsDetail, "Remove old ones with: " + Cmd("prune", "--older-than", "7"));
        else AddCheck(checks, "records", "ok", recordsDetail);
    }

    // In a repository: the run records and working files must be ignored. False when .gitignore cannot be read.
    bool AddGitignoreCheck(JsonArray checks, string workDir)
    {
        var root = Environment.CurrentDirectory;
        if (!Directory.Exists(Path.Combine(root, ".git")) && !File.Exists(Path.Combine(root, ".git"))) return true;
        string listed;
        try
        {
            var gitignore = Path.Combine(root, ".gitignore");
            listed =
                File.Exists(gitignore)
                ? new UTF8Encoding(false, true).GetString(File.ReadAllBytes(gitignore)).Replace("\r\n", "\n")
                    .Replace("\r", "\n") : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return false;
        }
        var missing = GitignoreLines(listed, IgnoreEntriesFor(root, Home, workDir));
        if (missing.Count > 0)
            AddCheck(
                checks,
                "gitignore",
                "warn",
                $"{string.Join(", ", missing)} not ignored",
                "Add them to .gitignore: run records do not belong in the repository.");
        return true;
    }

    // Null when a check failed (the Python host reports it in its own words), else the checks as JSON or text.
    static int? PrintChecks(JsonArray checks, bool json)
    {
        var failed = checks.Count(c => PyJson.Str(c!["status"]) == "fail");
        var warned = checks.Count(c => PyJson.Str(c!["status"]) == "warn");
        if (failed > 0) return null;
        if (json)
            Out(PyJson.Dumps(new JsonObject { ["status"] = "completed", ["ok"] = true, ["checks"] = checks }));
        else
        {
            foreach (var c in checks)
            {
                var mark = PyJson.Str(c!["status"]) switch { "ok" => "ok  ", "warn" => "WARN", _ => "FAIL" };
                Out($"[{mark}] {PyJson.Str(c["check"])}: {PyJson.Str(c["detail"])}");
                if (PyJson.Str(c["hint"]) is { Length: > 0 } hint) Out("       " + hint);
            }
            Out("all checks passed" + (warned > 0 ? $", {warned} warning(s)" : ""));
        }
        return 0;
    }

    // The config file oml gave (RunPorted read it: its path is not kept, so it is the one beside the data folder).
    string ConfigFile => Path.Combine(Home, "config.json");

    // catalog.sanitize_name and assign_names: every tool name as an identifier a program can write, unique, in sorted
    // order.
    static Dictionary<string, string> PrjAssignNames(IEnumerable<string> originals)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var original in originals.Distinct().Order(StringComparer.Ordinal))
        {
            var cleaned = Regex.Replace(original, "[^0-9A-Za-z]+", "_").Trim('_');
            if (cleaned.Length == 0) cleaned = "tool";
            if (char.IsAsciiDigit(cleaned[0])) cleaned = "t_" + cleaned;
            if (PyKeywords.Contains(cleaned)) cleaned += "_";
            var candidate = cleaned;
            for (var n = 1; used.Contains(candidate);) candidate = $"{cleaned}_{++n}";
            used.Add(candidate);
            result[original] = candidate;
        }
        return result;
    }

    static string PrjHelpersPath(string folder) => folder.Replace('/', '\\');

    JsonObject? CurrentHelpersOrNull()
    {
        try { return CurrentHelpers(); }
        catch (HostError) { return null; }
    }

    static JsonObject? Probe(string python, JsonObject helpers, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.ASCII,
        };
        foreach (var arg in new[] { "-I", "-X", "utf8", "-c", DoctorProbe }) start.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(start);
            if (process is null) return null;
            var errors = process.StandardError.ReadToEndAsync();
            var bytes = Encoding.ASCII.GetBytes(PyJson.Dumps(helpers));
            process.StandardInput.BaseStream.Write(bytes);
            process.StandardInput.Close();
            var outputTask = process.StandardOutput.ReadToEndAsync();
            // The same limit as the sandbox check beside it: a probe that hangs must not hang the doctor.
            if (!process.WaitForExit(timeout))
            {
                process.Kill(true);
                return null;
            }
            var output = outputTask.GetAwaiter().GetResult();
            errors.Wait();
            return process.ExitCode == 0 ? PyJson.Parse(output) as JsonObject : null;
        }
        catch (Exception e) when (e is IOException or JsonException or System.ComponentModel.Win32Exception
            or InvalidOperationException)
        { return null; }
    }

    // engine.check_program(executor, "1 + 1"): the program compiles in the sandbox, the way the Python host asks it.
    // The sandbox is the one programs run in: the engine's executor and runner, with oml's guest helper.
    bool SandboxCompiles(string python)
    {
        try
        {
            var probe = new DoctorProbeGateway(OmlGuest());
            var executor = NewExecutor(python);
            using var limit =
                new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(0.1, Limit("startup_timeout_s"))));
            executor.ExecuteAsync("helpers._oml.main()", probe, limit.Token).GetAwaiter().GetResult();
            return probe.Ok;
        }
        catch (Exception e) when (e is OperationCanceledException or HostError or CodemodeException or IOException)
        {
            return false;
        }
    }

    // The host side of the doctor's one check: the job asks only to compile "1 + 1"; no tool, no record.
    sealed class DoctorProbeGateway(GuestHelper guest) : IHostGateway
    {
        public bool Ok { get; private set; }
        public string ExecutionId => "doctor";
        public int PassNumber => 1;
        public IReadOnlyList<GuestHelper> Helpers => [guest];

        public Task<string> CallToolAsync(string toolPath, string argsJson, CancellationToken ct = default)
        {
            if (toolPath == "$oml.job")
                return Task.FromResult(
                    PyJson.Dumps(new JsonObject { ["code"] = "1 + 1", ["check"] = true }, compact: true));
            if (toolPath == "$oml.out")
            {
                Ok =
                    PyJson.Parse(argsJson) is JsonObject done && done["ok"] is JsonValue ok
                    && ok.TryGetValue<bool>(out var yes) && yes;
                return Task.FromResult("null");
            }
            throw new ToolFailureException("ProtocolError", "the doctor's check makes no requests");
        }

        public Task<BatchCallOutcome[]> CallBatchAsync(
            IReadOnlyList<(string ToolPath, string ArgsJson)> calls, CancellationToken ct = default) =>
            Task.FromResult(
                calls.Select(
                    _ =>
                        new BatchCallOutcome(
                            false,
                            null,
                            new ExecutionError("ProtocolError", "the doctor's check makes no requests"))).ToArray());

        public IReadOnlyList<ToolDescriptor> SearchTools(string query, string? ns = null, int limit = 20) => [];
        public ToolDescriptor? DescribeTool(string target) => null;
        public void Log(string message) { }
    }
}
