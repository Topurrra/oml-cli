using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Project;
using OmlCli.Shared.Terminal;

namespace OmlCli.Cli;

// oml code: code mode for oml. A thin launcher for the code-mode runtime that ships in codemode/ (a copy of the
// author's standalone code-mode project). It finds Python 3.9+, writes the config (oml's own connector and
// policy, with the project's .oml/codemode.json merged over it) and runs
//   python -I -X utf8 <codemode>/oml_code.py --config <project>/.oml/codemode/config.json --home
//   <project>/.oml/codemode <args>
// with stdin, stdout and stderr inherited, so `oml code serve` is a plain stdio MCP server, and the exit code passed
// back. run, get, approve, reject, cancel, wait, show, executions and verify run in this process instead, on
// OmlCodeMode (src/CodeHost, the programs still run in codemode/'s Python sandbox); see CodeHost/Host.cs for what stays
// on the Python host. The hidden option --host python sends all of it there.
internal static class CodeMode
{
    internal const string InstallHint = CodeHost.PythonLocator.InstallHint;

    // Help, the folder, the config and the environment here; then the C# host (CodeHost.Host) or the Python host.
    public static int Run(string[] args)
    {
        // The hidden option --host python (the compare tests only, never documented) sends the command to the Python
        // host.
        var pythonHost = false;
        if (Array.IndexOf(args, "--host") is var h and >= 0 && h + 1 < args.Length && args[h + 1] == "python")
        {
            pythonHost = true;
            args = args.Where((_, k) => k != h && k != h + 1).ToArray();
        }
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help") return Help();
        var folder = Folder();
        if (folder is null)
            return Fail(
                "CodeModeMissing",
                $"The codemode folder that ships with oml was not found next to {AppContext.BaseDirectory} or above it.",
                "Unzip the oml release again and keep its folders together (bin, codemode, skill).");
        var root = ProjectRoot(Environment.CurrentDirectory);
        var home = Path.Combine(root, ".oml", "codemode");
        string config;
        // init, demo and --help read no config, so they also run while there is no connector yet.
        var needsConnector =
            args.FirstOrDefault(a => !a.StartsWith('-')) is not ("init" or "demo") && !args.Contains("--help")
            && !args.Contains("-h");
        try
        {
            config = WriteConfig(root, home, folder, needsConnector, out var note);
            if (note is not null) Console.Error.WriteLine("oml code: " + note);
        }
        catch (CommandException e) { return Fail("ConfigError", e.Message, e.Hint ?? ""); }

        PrepareEnvironment(root);
        // run, get, approve, reject, cancel, wait, show, executions and verify run here, on OmlCodeMode
        // (CodeHost/Host.cs); what it does not take (and everything with the hidden option --host python) goes on to
        // the Python host, unchanged. get, reject and cancel need no Python there; run starts its sandbox with the
        // interpreter found last time while that file is unchanged (KnownPython), which saves a Python start per
        // command.
        if (!pythonHost && CodeHost.Host.TryRun(args, home, config, folder, () => KnownPython(home)) is { } done)
            return done;
        return RunPythonHost(args, root, home, folder, config);
    }

    // What the main reads return: agents that run oml code from a shell read this help, not the code-mode guide.
    static int Help()
    {
        var reads = Folder() is { } codeFolder && File.Exists(Path.Combine(codeFolder, "oml_reads.txt"))
            ? Environment.NewLine + File.ReadAllText(Path.Combine(codeFolder, "oml_reads.txt")).TrimEnd() : "";
        TerminalOutput.PrintHelp(
            CliUsage.For(
                "code") + Environment.NewLine
                    + "One subcommand in detail: oml code <subcommand> --help. Guide: oml doc commands#code-mode"
            + Environment.NewLine
                + "helpers.oml.many() takes commands with or without the tool: [[\"map\", \"uses\", \"X\"], [\"inspect\", \"A.oml\"]]." + reads, "code");
        return 0;
    }

    // The variables both hosts read: the oml MCP server's env names ${InternalEnv.Exe}, and hints print this oml.
    static void PrepareEnvironment(string root)
    {
        Environment.SetEnvironmentVariable(
            InternalEnv.Exe, Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "oml.exe"));
        Environment.SetEnvironmentVariable(InternalEnv.CodeProject, root);
        // The code daemon is retired (2.6.x): the C# host with the engine's warm sandbox answers a run faster
        // (interleaved medians: 1 + 1 211 vs 278 ms, one oml call 248 vs 304 ms, 20 calls 378 vs 422 ms). code.daemon
        // has no effect. The Python host still starts its daemon when this is not "0", so oml always says "0"
        // (the host reads it, it is no option).
        Environment.SetEnvironmentVariable(InternalEnv.CodeDaemon, "0");
    }

    // The Python host in codemode/, for what the C# host does not take: its exit code.
    static int RunPythonHost(string[] args, string root, string home, string folder, string config)
    {
        var python = FindPython(out var problem);
        if (python is null) return Fail("PythonNotFound", problem, InstallHint);

        var start = new ProcessStartInfo(python) { UseShellExecute = false };
        foreach (var a in new[]
        {
            "-I",
            "-X",
            "utf8",
            Path.Combine(folder, "oml_code.py"),
            "--config",
            config,
            "--home",
            home
        }) start.ArgumentList.Add(a);
        foreach (var a in args) start.ArgumentList.Add(a);
        start.Environment[InternalEnv.Exe] =
            Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "oml.exe");
        start.Environment[InternalEnv.CodeProject] = root;
        // "0" turns every route to the Python host's daemon off: the daemon is retired (see above), whatever
        // code.daemon says.
        start.Environment[InternalEnv.CodeDaemon] = "0";
        // Ctrl+C reaches Python too, which stops its program and exits 130; oml waits for that exit code.
        ConsoleCancelEventHandler keep = (_, e) => e.Cancel = true;
        Console.CancelKeyPress += keep;
        // A one-shot command whose output is already captured (an agent's shell, a pipe) is relayed byte for byte, and
        // its first KeepText characters go to the usage log: a failed run then logs its error, not "(no message)".
        // serve (a stdio MCP server) and a terminal keep the inherited streams.
        var relay =
            UsageLog.Enabled && Console.IsOutputRedirected
            && args.FirstOrDefault(a => !a.StartsWith('-')) is not ("serve" or null);
        if (relay) start.RedirectStandardOutput = start.RedirectStandardError = true;
        try
        {
            using var process = Process.Start(start)!;
            if (!relay) { process.WaitForExit(); return process.ExitCode; }
            var kept = (new System.Text.StringBuilder(), new System.Text.StringBuilder());
            var pumps = new[]
            {
                Pump(process.StandardOutput.BaseStream, Console.OpenStandardOutput(), kept.Item1),
                Pump(process.StandardError.BaseStream, Console.OpenStandardError(), kept.Item2),
            };
            process.WaitForExit();
            Task.WaitAll(pumps);
            UsageLog.ChildOut = kept.Item1.ToString();
            UsageLog.ChildErr = kept.Item2.ToString();
            if (process.ExitCode == 0) TryRecordCodeModeSavings(UsageLog.ChildOut);
            return process.ExitCode;
        }
        finally { Console.CancelKeyPress -= keep; }
    }

    // Copies a child's stream to ours as it arrives, and keeps the start of it as text for the usage log. When ours can
    // no longer be written (the reader of oml's output went away), the child's stream is still read to its end: a
    // child that cannot write blocks once its pipe is full, and oml would wait for its exit forever.
    internal static Task Pump(Stream from, Stream to, System.Text.StringBuilder kept) => Task.Run(() =>
    {
        var buffer = new byte[16 * 1024];
        var chars = new char[buffer.Length + 4];
        var decoder = new System.Text.UTF8Encoding(false).GetDecoder();
        var relaying = true;
        int read;
        while ((read = from.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (relaying)
            {
                try
                {
                    to.Write(buffer, 0, read);
                    to.Flush();
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or NotSupportedException)
                {
                    relaying = false;
                }
            }
            UsageLog.AddChildBytes(read);
            var count = decoder.GetChars(buffer, 0, read, chars, 0);
            if (kept.Length < UsageLog.KeepText)
                kept.Append(chars, 0, Math.Min(count, UsageLog.KeepText - kept.Length));
        }
    });

    // The arguments after the command word, as typed: --json goes on to the runtime; oml's --pretty before it does not.
    internal static string[] AfterCommand(string[] args)
    {
        var at = Array.IndexOf(args, "code");
        return args.Take(at).Where(a => a != "--pretty").Concat(args.Skip(at + 1)).ToArray();
    }

    // The same shape as the runtime's own errors with --json, so a caller reads one kind of answer from oml code.
    static int Fail(string type, string message, string hint)
    {
        TerminalOutput.PrintNode(
            new JsonObject
            {
                ["status"] = "error",
                ["error"] = new JsonObject { ["type"] = type, ["message"] = message, ["hint"] = hint }
            });
        return 2;
    }

    // codemode/ beside bin/ in a release, or the repository's codemode/ for a build from source.
    internal static string? Folder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "codemode");
            if (File.Exists(Path.Combine(candidate, "oml_code.py"))
                && File.Exists(Path.Combine(candidate, "codemode_runtime", "cli.py"))) return candidate;
        }
        return null;
    }

    // `py -3`, else python and python3 on PATH; the first that is Python 3.9 or newer. Returns the
    // interpreter's own path (sys.executable), so the runtime starts its sandbox with the same one.
    internal static string? FindPython(out string problem) => CodeHost.PythonLocator.Find(out problem);

    // FindPython, remembered in <home>/python.json for the same PATH while the interpreter's file has the same size
    // and write time (an update of Python changes them, and the next command probes again). null: none found.
    internal static string? KnownPython(string home)
    {
        var chosen = Environment.GetEnvironmentVariable("PATH") ?? "";
        var file = Path.Combine(home, "python.json");
        try
        {
            if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject known
                && known["key"]?.GetValue<string>() == chosen
                && known["exe"]?.GetValue<string>() is { } exe && File.Exists(exe)
                    && known["stamp"]?.GetValue<string>() == Stamp(exe))
                return exe;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException)
        { } // an unusable cache is only a cache miss: look for Python again
        var found = FindPython(out _);
        if (found is null) return null;
        try
        {
            AtomicFile.WriteText(
                file, new JsonObject { ["key"] = chosen, ["exe"] = found, ["stamp"] = Stamp(found) }.ToJsonString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the cache is optional: the next run finds Python again
        return found;
    }

    static string Stamp(string exe)
    {
        var info = new FileInfo(exe);
        return info.Length + ":" + info.LastWriteTimeUtc.Ticks;
    }

    // The project root: the nearest folder from here upwards with an oml project profile or a .oml/codemode.json;
    // else the current folder.
    internal static string ProjectRoot(string start)
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            foreach (var name in new[] { "oml-config.json", "config.json", "codemode.json" })
                if (File.Exists(Path.Combine(dir.FullName, ".oml", name))) return dir.FullName;
        return start;
    }

    // Is there an `oml mcp` server in this oml? The command table or the usage text says so.
    internal static bool McpAvailable() =>
        CommandTable.All.Any(c => c.Name == "mcp")
            || CliUsage.Text.Split('\n').Select(l => l.Trim())
                .Any(l => l == "oml mcp" || l.StartsWith("oml mcp ", StringComparison.Ordinal));

    static readonly string[] TopKeys =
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
    static readonly string[] HostVariables =
        ["ProgramFiles(x86)", "CommonProgramFiles", "CommonProgramFiles(x86)", "ProgramW6432", "ALLUSERSPROFILE",
        "PUBLIC", "HOMEDRIVE", "HOMEPATH", "COMPUTERNAME", "OS", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS"];
    static readonly Regex SecretName =
        new(
            "TOKEN|SECRET|PASSWORD|PASSWD|CREDENTIAL|AUTH|COOKIE|BEARER|API[_-]?KEY|PRIVATE[_-]?KEY|ACCESS[_-]?KEY",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal const int MaxValueBytes = 64 * 1024 * 1024;
    static readonly Regex Identifier = new("^[A-Za-z_][A-Za-z0-9_]*$");

    // The runtime's config: oml's defaults with .oml/codemode.json merged over them (rules in
    // skill/reference/commands.md, Code mode). Written only when it changed. Returns its path.
    internal static string WriteConfig(string root, string home, string folder, bool needsConnector, out string? note)
    {
        note = null;
        // Every switch read here is a decision (the approval, the deny rules): ProjectConfig.Concern, fail closed.
        var settings = ProjectConfig.ConcernOf([], root);
        var config = Defaults(root, folder, McpAvailable(), settings);
        var own = Path.Combine(root, ".oml", "codemode.json");
        if (File.Exists(own)) Merge(config, ReadProjectConfig(own));
        var connectors = config["connectors"]!.AsObject();
        if (connectors["oml"] is JsonObject oml && oml["command"] is null)
        {
            connectors.Remove("oml");
            note =
                "this oml has no `oml mcp` server yet, so the oml connector is left out. Give its command in .oml/codemode.json ({\"connectors\": {\"oml\": {\"command\": [...]}}}) or update oml.";
        }
        if (connectors.Count == 0 && needsConnector)
            throw new CommandException(
                note ?? ".oml/codemode.json removes every connector.",
                hint: "Add a connector in .oml/codemode.json, or update oml to a build with `oml mcp`.");
        var policy = config["policy"]!.AsObject();
        var replace = policy["replace"] is JsonValue flag && flag.TryGetValue<bool>(out var yes) && yes;
        // code.requireTerminal is a setting of the person (oml config); .oml/codemode.json is a file an agent can
        // write. While the setting is on the file can only tighten: it cannot lower approval, drop oml.gated from the
        // rules that ask, replace oml's rules or switch the policy off. Each of those is ignored, and the note says so.
        if (settings.AnyOn("code.requireTerminal")) replace = PinApproval(config, policy, replace, ref note);
        if (connectors["oml"] is not null && !replace)
        {
            Prepend(policy, "allow", "oml.read", "oml.write");
            Prepend(policy, "ask", "oml.gated");
        }
        policy.Remove("replace");
        // A command the project turned off (commands.*) comes back denied at once, not paused for an approval: oml
        // refuses it anyway (ProjectConfig.Gate), so a yes could not help. Added even with "replace": they are the
        // user's.
        if (connectors["oml"] is not null) DenyTurnedOff(policy, settings);
        Directory.CreateDirectory(home);
        var path = Path.Combine(home, "config.json");
        var text = config.ToJsonString(JsonOutput.EscapedIndented) + "\n";
        if (SameText(path, text) != true)
        {
            var temp = path + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temp, text);
            // Several oml code calls in one folder at once (an agent's parallel calls) write this file together, and
            // Windows refuses a replace while another process reads or replaces it: try again, and stop when it already
            // holds this text.
            for (var attempt = 1; ; attempt++)
            {
                try { File.Move(temp, path, overwrite: true); break; }
                catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < 40)
                {
                    if (SameText(path, text) == true) { BestEffort.DeleteFile(temp); break; }
                    Thread.Sleep(25 * Math.Min(attempt, 8));
                }
            }
        }
        return path;
    }

    // Whether the file holds this text; null when it cannot be read at this moment (another process replaces it).
    static bool? SameText(string path, string text)
    {
        try { return File.Exists(path) && File.ReadAllText(path) == text; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // The part of .oml/codemode.json that would let an agent approve its own gated calls. Returns the value of
    // "replace" to use.
    static bool PinApproval(JsonObject config, JsonObject policy, bool replace, ref string? note)
    {
        var ignored = new List<string>();
        var approval = config["approval"] as JsonObject ?? new JsonObject();
        config["approval"] = approval;
        if (!(approval["require_terminal"] is JsonValue terminal && terminal.TryGetValue<bool>(out var on) && on))
        {
            approval["require_terminal"] = true;
            ignored.Add("approval.require_terminal false");
        }
        if (config["connectors"] is JsonObject connectors && connectors["oml"] is not null)
        {
            if (replace) { replace = false; ignored.Add("policy.replace"); }
            if (policy["mode"] is not JsonValue mode || !mode.TryGetValue<string>(out var m) || m != "enforce")
            {
                policy["mode"] = "enforce";
                ignored.Add("a policy.mode other than enforce");
            }
            if (policy["default"] is JsonValue d && d.TryGetValue<string>(out var action) && action == "allow")
            {
                policy["default"] = "ask";
                ignored.Add("policy.default allow");
            }
        }
        if (ignored.Count > 0)
        {
            var warning =
                $"warning: .oml/codemode.json lowers approval ({string.Join(", ", ignored)}); ignored while code.requireTerminal is on. Only a person turns it off: oml config set code.requireTerminal off.";
            note = note is null ? warning : note + " " + warning;
        }
        return replace;
    }

    static JsonObject Defaults(string root, string folder, bool mcp, ProjectConfig.Concern settings)
    {
        // The runtime starts a server with a short list of host variables. oml needs .NET's (DOTNET_*), the Windows
        // folders and its own plumbing (the server reads the project configuration itself, from its folder).
        // A variable is passed as a ${NAME} reference: its value is read when the server starts and never written here.
        var env = new JsonObject { [InternalEnv.Exe] = "${" + InternalEnv.Exe + "}" };
        var secrets = new JsonArray();
        // In name order: the environment comes in a different order in each process, and the file is written (and the
        // project's code daemon restarted) only when its text changed.
        foreach (var entry in Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .OrderBy(e => ((string)e.Key).ToUpperInvariant(), StringComparer.Ordinal))
        {
            var name = (string)entry.Key;
            var upper = name.ToUpperInvariant();
            // The approval of a gated child is never handed on to a program's server.
            var own =
                (upper.StartsWith("OML_", StringComparison.Ordinal) && upper != InternalEnv.Exe
                && upper != InternalEnv.GatedApproved) || upper.StartsWith("DOTNET_", StringComparison.Ordinal);
            if (!own && !HostVariables.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            env[Identifier.IsMatch(name) ? upper : name] =
                Identifier.IsMatch(name) ? "${" + upper + "}" : (string?)entry.Value;
            if (SecretName.IsMatch(name)) secrets.Add(upper);
        }
        // A program holds the whole answer in a variable (it costs the agent nothing), so this oml mcp does not save a
        // big one to a file (--no-save, McpServer.SavedWhole).
        var oml = new JsonObject { ["type"] = "mcp-stdio" };
        if (mcp)
            oml["command"] =
                new JsonArray(
                    Slash(Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "oml.exe")),
                    "mcp",
                    "--no-save");
        oml["cwd"] = Slash(root);
        oml["env"] = env;
        if (secrets.Count > 0) oml["secrets"] = secrets;
        oml["startup_timeout_s"] = 60;
        oml["max_concurrency"] = 4;
        var valueBytes = long.Parse(settings.First.Get("code.maxValueBytes"), CultureInfo.InvariantCulture);
        var resultChars =
            int.Parse(settings.First.Get("code.maxResultChars"), CultureInfo.InvariantCulture) is > 0 and var cap ? cap
            : valueBytes; // 0: the whole result
        return new JsonObject
        {
            ["connectors"] = new JsonObject { ["oml"] = oml },
            ["policy"] = new JsonObject
            {
                ["mode"] = "enforce",
                ["default"] = "ask",
                ["allow"] = new JsonArray(),
                ["ask"] = new JsonArray(),
                ["deny"] = new JsonArray()
            },
            // max_value_bytes: one tool result or value inside the program. A large module's inspect is several MB, and
            // a value that stays in the program costs the agent nothing. max_result_chars and max_log_chars: what
            // reaches the agent of the program's result and of what it printed. oml never cuts them by default
            // (code.maxResultChars 0): an agent cannot tell what a cut left out, and writes its report with gaps (a 34
            // KB result cut at 24,000 characters lost a Haiku agent its node lists and site properties). A number a
            // person sets cuts there and the runtime says so. require_terminal: an agent must not approve its own gated
            // calls. Each comes from oml config (code.*), and .oml/codemode.json wins over it for the limits; for
            // approval it can only tighten (PinApproval; commands.md, Code mode).
            ["limits"] = new JsonObject
            {
                ["timeout_s"] = 1800,
                ["call_timeout_s"] = 300,
                ["call_timeouts"] = new JsonObject { ["oml.gated"] = 1800 },
                ["startup_timeout_s"] = 60,
                ["max_value_bytes"] = valueBytes,
                ["max_result_chars"] = resultChars,
                ["max_log_chars"] = resultChars,
                ["max_guidance_chars"] = valueBytes
            }, // the project's own words for its agents are never cut (the runtime's default is 4,000)
            ["approval"] = new JsonObject { ["require_terminal"] = settings.AnyOn("code.requireTerminal") },
            // The daemon and `oml code serve` keep 3 started sandboxes, not 1: programs that arrive together do not
            // wait for a sandbox to start (3 at once in serve: 61 ms to 6 ms). compact_results stays off (the runtime's
            // default): a person turns it on in .oml/codemode.json.
            ["executor"] = new JsonObject { ["warm_pool_size"] = 3 },
            ["helpers"] = Slash(Path.Combine(folder, "oml_helpers")),
            ["work_dir"] = ".oml/code",
        };
    }

    static JsonObject ReadProjectConfig(string path)
    {
        JsonNode? node;
        try
        {
            node =
                JsonNode.Parse(
                    File.ReadAllText(path),
                    documentOptions: new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });
        }
        catch (JsonException e)
        {
            throw new CommandException(
                $"{path} is not valid JSON: {e.Message}", hint: "Fix the file, or remove it to use oml's defaults.");
        }
        catch (IOException e)
        {
            throw new CommandException(
                $"{path} cannot be read: {e.Message}", hint: "Close the program that holds it and try again.");
        }
        if (node is not JsonObject obj)
            throw new CommandException(
                $"{path} must hold a JSON object.",
                hint: "For example {\"connectors\": {}, \"policy\": {\"allow\": []}}.");
        var unknown = obj.Select(p => p.Key).Where(k => !TopKeys.Contains(k)).ToList();
        if (unknown.Count > 0)
            throw new CommandException(
                $"{path}: unknown key(s) {string.Join(", ", unknown)}.",
                hint: "Valid keys: " + string.Join(", ", TopKeys) + ".");
        return obj;
    }

    // connectors: by name; a connector of the same name is merged key by key (yours win), null removes it.
    // policy: allow, ask and deny add to oml's rules; mode and default replace; "replace": true drops oml's rules.
    // limits, approval, retention, executor, llm: key by key. helpers, agent, work_dir and guidance: replaced.
    internal static void Merge(JsonObject config, JsonObject own)
    {
        foreach (var (key, value) in own.ToList())
        {
            var mine = value?.DeepClone();
            if (key == "connectors" && mine is JsonObject connectors)
            {
                var target = config["connectors"]!.AsObject();
                foreach (var (name, spec) in connectors.ToList())
                {
                    connectors.Remove(name);
                    if (spec is null) target.Remove(name);
                    else if (target[name] is JsonObject existing && spec is JsonObject add)
                        foreach (var (k, v) in add.ToList()) { add.Remove(k); existing[k] = v; }
                    else target[name] = spec;
                }
            }
            else if (key == "policy" && mine is JsonObject policy)
            {
                var target = config["policy"]!.AsObject();
                if (policy["replace"] is JsonValue r && r.TryGetValue<bool>(out var replace) && replace)
                    foreach (var list in new[] { "allow", "ask", "deny" }) target[list] = new JsonArray();
                foreach (var (k, v) in policy.ToList())
                {
                    policy.Remove(k);
                    if (k is "allow" or "ask" or "deny" && v is JsonArray rules && target[k] is JsonArray existing)
                        foreach (var rule in rules.ToList())
                        {
                            rules.Remove(rule);
                            if (!existing.Any(e => JsonNode.DeepEquals(e, rule))) existing.Add(rule);
                        }
                    else target[k] = v;
                }
            }
            else if (key is "limits" or "approval" or "retention" or "executor" or "llm" && mine is JsonObject section
                && config[key] is JsonObject existing)
                foreach (var (k, v) in section.ToList()) { section.Remove(k); existing[k] = v; }
            else config[key] = mine;
        }
    }

    // The deny rules of the gated tool for each commands.* setting that is off: the command word. The read and write
    // tools need none: oml itself refuses there with the setting.
    static void DenyTurnedOff(JsonObject policy, ProjectConfig.Concern settings)
    {
        var rules = new List<JsonNode>();
        JsonNode Rule(string path, string glob) => new JsonObject
        {
            ["tool"] = "oml.gated",
            ["args"] = new JsonObject { [path] = glob }
        };
        foreach (var key in ProjectConfig.OffCommands(settings))
        {
            var word = key["commands.".Length..];
            if (word != "migrate") rules.Add(Rule("args.0", word));
        }
        var deny = policy["deny"] as JsonArray ?? new JsonArray();
        foreach (var rule in rules) if (!deny.Any(e => JsonNode.DeepEquals(e, rule))) deny.Add(rule);
        policy["deny"] = deny;
    }

    // oml's own rules go first, so a person reads them first in `oml code config`.
    static void Prepend(JsonObject policy, string list, params string[] rules)
    {
        var existing = policy[list] as JsonArray ?? new JsonArray();
        var merged = new JsonArray(rules.Select(r => (JsonNode?)r).ToArray());
        foreach (var rule in existing.ToList())
        {
            existing.Remove(rule);
            if (!(rule is JsonValue v && v.TryGetValue<string>(out var text) && rules.Contains(text))) merged.Add(rule);
        }
        policy[list] = merged;
    }

    static string Slash(string path) => path.Replace('\\', '/');

    static void TryRecordCodeModeSavings(string childOut)
    {
        if (string.IsNullOrWhiteSpace(childOut)) return;
        try
        {
            if (JsonNode.Parse(childOut) is not JsonObject root
                || root["stats"] is not JsonObject stats) return;
            var calls = stats["toolCalls"]?.GetValue<int>() ?? 0;
            var resultBytes = stats["toolResultBytes"]?.GetValue<long>() ?? 0;
            if (calls <= 1 && resultBytes <= 0) return;
            var sentBytes = System.Text.Encoding.UTF8.GetByteCount(childOut);
            var rawBytes = Math.Max(sentBytes, resultBytes);
            var savedMs = calls > 1 ? (calls - 1) * 1200L : 0;
            UsageLog.SetPendingSavings(rawBytes, savedMs, "code");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
        }
    }
}
