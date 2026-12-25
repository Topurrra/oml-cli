using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using OmlCli.Cli;
using OmlCli.Context;
using OmlCli.Docs;
using OmlCli.Map;
using OmlCli.Mcp;
using OmlCli.Memory;
using OmlCli.Project;
using OmlCli.Shared.Search;
using OmlCli.Shared.Studio;
using OmlCli.Shared.Terminal;
using OmlCli.Skills;
using OmlCli.Specs;
using OmlCli.Warm;

namespace OmlCli;

// Launcher: references no OutSystems type. It loads OmlCli.Core into a context that resolves from the
// installed Service Studio, so whatever library versions that build ships are the ones used.
public static class Program
{
    public static int Main(string[] args)
    {
        CrashGuard.Install(); // before Core or any Service Studio assembly loads: an unhandled exception ends the process here, never in Studio's crash handler
        SetUpConsole();
        if (args is ["--library-maintenance"]) return Library.Maintain();
        if (args is ["exec", .. var execRest])
        {
            ProjectConfig.StartedIn = Environment.CurrentDirectory;
            ProjectConfig.ApplyEnvironment(args);
            return OmlCli.ShellFilter.ShellExecCommand.Run(execRest);
        }
        args = CliUsage.Normalize(args);
        // oml code has a --select of its own (a part of an execution record: oml code get <id> --select result.x).
        // A request for help prints the usage as it always did, whatever else is on the line.
        return (SelectPath.Has(args) || OutFile.Wants(args))
            && args.FirstOrDefault(a => !a.StartsWith('-')) is not ("code" or "help") && !args.Contains("--help")
            && !args.Contains("-h") ? RunSelected(args) : Run(args);
    }

    // --select <path>: the command runs as always with its stdout collected, and what it printed is selected
    // (SelectPath).
    // --out <file> (a command with no --out of its own): what it printed, selected or whole, is saved and a summary
    // printed (OutFile). Commands that run until stopped have no output to select or save.
    static readonly string[] SelectRefused = ["mcp", "dashboard", "menu", "warm", "hooks", "exec"];
    static int RunSelected(string[] args)
    {
        string[] rest;
        string? path;
        OutRequest? request;
        try { rest = OutFile.Take(SelectPath.Take(args, out path), out request); }
        catch (SelectError e) { Console.WriteLine(JsonOutput.Serialize(new { error = e.Message })); return 2; }
        if (rest.FirstOrDefault(a => !a.StartsWith('-')) is { } command && SelectRefused.Contains(command))
        {
            var option = path is not null ? "--select" : "--out";
            Console.WriteLine(
                JsonOutput.Serialize(
                    new { error = $"{option} works on commands that print JSON, and oml {command} does not. Run it without {option}." }));
            return 2;
        }
        var real = Console.Out;
        var collected = new StringWriter();
        Console.SetOut(collected);
        TerminalOutput.ForceJson = true; // --select is a JSON feature: the human view is not used (--json says so to the command too)
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int code;
        try { code = Run([.. rest, "--json"], skipUsageLog: true); }
        finally { Console.SetOut(real); watch.Stop(); }
        var rawText = collected.ToString();
        var (selectedCode, text) =
            path is null ? (code, rawText) : SelectPath.Apply(path, code, rawText);
        if (request is not null) (selectedCode, text) = OutFile.Finish(request, selectedCode, text, path);
        var rawBytes = Encoding.UTF8.GetByteCount(rawText);
        var sentBytes = Encoding.UTF8.GetByteCount(text);
        if (UsageLog.Enabled)
        {
            UsageLog.Record(
                rest,
                selectedCode,
                watch.ElapsedMilliseconds,
                sentBytes,
                text,
                "",
                crashType: UsageLog.CrashType,
                rawBytes: rawBytes > sentBytes ? rawBytes : 0,
                via: path is not null ? "select" : request is not null ? "out" : null);
        }
        Console.WriteLine(text);
        return selectedCode;
    }

    static int SelfTestLimit;
    static string? TestRefuseLoad;

    static int Run(string[] args, bool skipUsageLog = false)
    {
        args = StudioLaunch.TakeOpenWith(args, out var openWithError); // hidden test seam, see StudioLaunch.OpenWith
        if (openWithError is not null) { TerminalOutput.PrintObject(new { error = openWithError }); return 2; }
        args = UsageLog.TakeSuppress(args); // hidden: oml's own child processes (oml migrate) are not logged, the parent is
        JsonOutput.Pretty = args.Contains("--pretty");
        var filtered = args.Where(a => a != "--pretty").ToArray();
        // JSON by default; `--human` (or output.format human in the project configuration) asks for the terminal view,
        // `--json` forces JSON; see TerminalOutput.
        if (TerminalOutput.ForceJsonFlag(filtered))
        {
            TerminalOutput.ForceJson = true;
            filtered = TerminalOutput.StripJson(filtered);
        }
        filtered = TerminalOutput.TakeHuman(filtered);
        filtered = TerminalOutput.TakeDebug(filtered); // --debug: full stack and failure details on stderr
        filtered = TerminalOutput.TakeSelfTestLimit(filtered, out SelfTestLimit); // hidden test option, handed to Core in LoadCore
        filtered = TerminalOutput.TakeTestRefuseLoad(filtered, out TestRefuseLoad); // hidden test option, handed to Core in LoadCore
        ProjectMaintenance.OnUse(filtered);
        filtered = Prompt.TakeAsk(filtered); // --ask: ask the person for what is missing (oml create, config set, ...)
        // The project oml was started in is concerned by every decision it takes (ProjectConfig.GateFolders), also when
        // a server is later handed another folder. A warm worker runs each command in its caller's folder instead.
        if (filtered is not ["warm", "serve", ..]) ProjectConfig.StartedIn = Environment.CurrentDirectory;
        // The project configuration reaches every reader through ProjectSettings (output.format, usage.log, the
        // Service Studio address, the gates, ...), set here before anything prints or logs. oml mcp does it again for
        // each call, a warm worker for each command.
        if (filtered is not ["warm", "serve", ..] and not ["mcp", ..]) ProjectConfig.ApplyEnvironment(filtered);
        if (filtered is not ["warm", "serve", ..] and not ["mcp", ..]) Library.Schedule(filtered);
        // These commands run in the launcher (or print their own output) and have no phases to time.
        if (filtered.Contains("--timings") && filtered.FirstOrDefault() is { } command
            && TimingsRefused.Contains(command))
        {
            TerminalOutput.PrintObject(new { error = TimingsRefusal(command) });
            return 2;
        }
        // The agent hooks run before every tool call: no usage log line (no file write, no lock to wait for) and no
        // menu.
        if (filtered is ["hooks", "check" or "session" or "stop" or "compact" or "compacted" or "copilot-compact" or "copilot-resume"]) return AgentHooks.Run(filtered[1..]);
        // The menu is for a person at a terminal: taken here, before the usage log copies stdout. A bare `oml` prints
        // the overview for everyone (no guess whether a person or an agent typed it); `oml menu` opens the menu.
        if (filtered.FirstOrDefault() == "menu" && CommandTable.Find(filtered) is { } menu)
            return menu.Run!(args, filtered);
        // oml mcp: a long-running server; the usage log must not copy its protocol stream. Each call is logged on its
        // own.
        if (filtered.FirstOrDefault() == "mcp" && CommandTable.Find(filtered) is { } mcp)
            return mcp.Run!(args, filtered);
        // A warm worker (started by WarmPool): long-running too, and each command is logged by the oml process that
        // sent it. It ends with Environment.Exit, so no thread that Service Studio started can keep it alive.
        if (filtered is ["warm", "serve", .. var serve]) Environment.Exit(WarmWorker.Serve(serve));
        // The usage log: one line per command, written after it ends (on unless usage.log is off; then nothing is
        // wrapped or written).
        if (skipUsageLog) return Dispatch(args, filtered);
        return UsageLog.Enabled
            ? UsageLog.Measure(filtered, () => RunWithAutoBudget(args, filtered))
            : RunWithAutoBudget(args, filtered);
    }

    // CLI auto output budget (output.maxAnswerKb): when redirected JSON exceeds the budget and the caller did not
    // request --select, --out, --all, --pretty, --human or --help, spill the full JSON to .oml/out and print a summary.
    static int RunWithAutoBudget(string[] args, string[] filtered)
    {
        var limitKb = ProjectSettings.Current.OutputMaxAnswerKb;
        var cmd = filtered.FirstOrDefault(a => !a.StartsWith('-'));
        var eligible = limitKb > 0
            && Console.IsOutputRedirected
            && !ProjectConfig.DefaultsOnly
            && !JsonOutput.Pretty
            && !TerminalOutput.HumanMode()
            && cmd is not (null or "code" or "help" or "exec" or "mcp" or "dashboard" or "menu" or "warm" or "hooks" or "gain" or "doc" or "spec" or "version")
            && !args.Contains("--all")
            && !args.Contains("--human")
            && !args.Contains("--pretty")
            && !args.Contains("--help")
            && !args.Contains("-h");
        if (!eligible) return Dispatch(args, filtered);

        var prevOut = Console.Out;
        var buffer = new StringWriter();
        Console.SetOut(buffer);
        int code;
        try { code = Dispatch(args, filtered); }
        finally { Console.SetOut(prevOut); }

        var raw = buffer.ToString();
        var rawBytes = Encoding.UTF8.GetByteCount(raw);
        if (rawBytes <= limitKb * 1024)
        {
            Console.Out.Write(raw);
            return code;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed[0] is not ('{' or '['))
        {
            Console.Out.Write(raw);
            return code;
        }

        System.Text.Json.Nodes.JsonNode? root;
        try { root = System.Text.Json.Nodes.JsonNode.Parse(trimmed, null, new JsonDocumentOptions { MaxDepth = 1024 }); }
        catch (JsonException)
        {
            Console.Out.Write(raw);
            return code;
        }
        if (root is System.Text.Json.Nodes.JsonObject { } obj && obj["error"] is not null)
        {
            Console.Out.Write(raw);
            return code;
        }

        try
        {
            var projectRoot = ProjectConfig.RootOf(ProjectConfig.StartedIn) ?? Environment.CurrentDirectory;
            var folder = Path.Combine(projectRoot, ".oml", "out");
            Directory.CreateDirectory(folder);
            var slug = new string(cmd!.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').ToArray());
            var path = Path.Combine(
                folder,
                $"{(slug.Length > 0 ? slug : "answer")}-{DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..6]}.json");
            var kbSize = (rawBytes + 1023) / 1024;
            var summary = OutFile.Save(
                path,
                force: true,
                trimmed,
                root,
                filtered,
                $"the answer is {kbSize} KB, over output.maxAnswerKb ({limitKb} KB); full JSON is in the file (pass --all for full output)");
            foreach (var old in Directory.EnumerateFiles(folder, "*.json"))
                if (old != path && File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-7))
                    try { File.Delete(old); } catch (IOException) { }
            UsageLog.SetPendingSavings(rawBytes, 0, "spill");
            Console.WriteLine(summary);
            return code;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Console.Out.Write(raw);
            return code;
        }
    }

    internal static readonly string[] TimingsRefused =
        CommandTable.All.Where(c => c.NoTimings).Select(c => c.Name).ToArray(); // from the table
    internal static string TimingsRefusal(string command) => $"--timings is not available for {command}.";
    // Output encoding (commands.md, "Output encoding"). A console window gets UTF-16 through WriteConsoleW: every
    // character shows, and the console code page is not changed (.NET never sets code page 1200 on the console).
    // A pipe or a file gets UTF-8, not the console code page, which turns non-ASCII text into '?' or a plain '"'.
    // Core runs in this process and writes through the same Console, so this covers every command.
    static void SetUpConsole()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!Console.IsOutputRedirected || !Console.IsErrorRedirected) Console.OutputEncoding = Encoding.Unicode;
        var utf8 = new UTF8Encoding(false);
        if (Console.IsOutputRedirected)
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
        if (Console.IsErrorRedirected)
            Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
    }

    // The last guard: whatever a command did not handle itself becomes one JSON error, never a .NET stack trace.
    // A reflection call on the way (Core's into Service Studio's model) can put the real exception inside a
    // TargetInvocationException. ContextInject.Wrap adds context to the answer only where the user turned
    // context.firstTouch or context.onError on.
    internal static int Dispatch(string[] args, string[] filtered) =>
        Guard(() => ContextInject.Wrap(filtered, () => DispatchCommand(args, filtered)));

    // The guard itself; a warm worker runs each command inside it too, so a crash there is reported as it is here.
    // Exit codes: 2 for a path or argument problem and for a system module Service Studio's model refuses to load (not
    // a bug, the person picks another file), CrashGuard.ExitCode (4) for anything else: a crash never reads as findings
    // (1).
    internal static int Guard(Func<int> run)
    {
        try { return run(); }
        catch (Exception e)
        {
            while (e is TargetInvocationException { InnerException: { } inner }) e = inner;
            if (TerminalOutput.Debug) Console.Error.WriteLine(e);   // --debug
            if (IsSystemModuleRefusal(e) || IsProtectedModuleRefusal(e))
            {
                TerminalOutput.PrintObject(new { error = e.Message, hint = RefusalHint(e) });
                return 2;
            }
            UsageLog.CrashType = e.GetType().Name; // the usage log still sees a crash, also when the exit code is 2
            var path = CliUsage.PathProblem(e);
            TerminalOutput.PrintObject(
                new
                {
                    error = e.Message,
                    hint = path
                    ? "Check the path and the arguments of the command (oml <command> --help)."
                    : "This is a bug in oml. Report the command and this message; the usage log notes it as a crash."
                });
            return path ? 2 : CrashGuard.ExitCode;
        }
    }

    // Service Studio's model refuses an OutSystems system module (Templates.dat, a platform module such as System or
    // Users) with this message: a known limit, not a bug in oml.
    internal static bool IsSystemModuleRefusal(Exception e) =>
        e.Message.Contains("System modules cannot be loaded", StringComparison.OrdinalIgnoreCase);
    // A module OutSystems protects (OutSystems Sample Data and others of its own): Core says so itself (Model.Load);
    // this catches the model's own words where a path reaches the guard without Core's message.
    internal static bool IsProtectedModuleRefusal(Exception e) =>
        e.Message.Contains("Load is not allowed for this module", StringComparison.OrdinalIgnoreCase);
    internal static string RefusalHint(Exception e) =>
        IsProtectedModuleRefusal(e) ? ProtectedModuleHint : SystemModuleHint;
    internal const string ProtectedModuleHint =
        "OutSystems protects this module: Service Studio's model does not open it outside Service Studio, so oml cannot read it (not a bug in oml). " +
        "Open it in Service Studio, or read what your own module uses from it: oml inspect <your module.oml> --only references.";
    internal const string SystemModuleHint =
        "This is an OutSystems system module: Service Studio's model does not load it outside Service Studio, so oml cannot read it (not a bug in oml). " +
        "Read what your own module uses from it instead: oml inspect <your module.oml> --only references; or open it in Service Studio.";

    static int DispatchCommand(string[] args, string[] filtered)
    {
        // `oml --version` and `oml -v` alone are `oml version`.
        if (filtered is ["--version" or "-v"]) { filtered = ["version"]; args = filtered; }
        TerminalOutput.Command = filtered.FirstOrDefault();
        // `oml`, `oml help`, `oml --help`: the overview, or every usage line with --all. Needs no Service Studio.
        if (CliUsage.IsHelp(filtered)) { TerminalOutput.PrintHelp(CliUsage.HelpText(filtered), null); return 0; }
        // --help or -h anywhere: every command prints its usage here and runs nothing (CommandTable.OnlyHelp, which the
        // gates rely on), without Service Studio. A command with a fuller help of its own prints that
        // (CommandTable.OwnHelpLine).
        if (CommandTable.OnlyHelp(filtered))
        {
            if (CommandTable.OwnHelpLine(filtered) is { } own) return CommandTable.Find(own)!.Run!(own, own);
            // A subcommand (oml map impact --help) prints only its own lines.
            TerminalOutput.PrintHelp(CliUsage.ForLine(CliUsage.For(filtered[0]), filtered), filtered[0]);
            return 0;
        }
        // qa, test scenarios and the commands a project can turn off (commands.*, ProjectConfig.Gate: --no-profile
        // never passes it) follow the project configuration (ProjectConfig.Adjust).
        {
            var (adjusted, refusal) = ProjectConfig.Adjust(filtered);
            if (refusal is not null) { TerminalOutput.PrintObject(refusal); return 2; }
            if (adjusted.Length != filtered.Length) args = args.Where(a => a != "--no-profile").ToArray();
            filtered = adjusted;
        }
        // A model command goes to a warm worker when one is free (WarmPool); null: it runs here.
        // describe and find --text from a fresh read store (ReadStore): the same answer with no worker and no model.
        if (ReadStore.Serve(filtered, Locations.ServiceStudio) is { } stored) return stored;
        if (WarmPool.Run(args, filtered) is { } warm) return warm;
        return RunTail(args, filtered);
    }

    // The command itself, after help and the project profile: in this process, or in a warm worker for another one.
    internal static int RunTail(string[] args, string[] filtered) =>
        CommandTable.Find(filtered) is { } cmd ? cmd.Run!(args, filtered) : RunCore(args);

    // RunCore with stdout and stderr collected (a command of the launcher that needs a model answer, such as `memory
    // doctor`).
    internal static (int Code, string Output) RunCoreCaptured(string[] args)
    {
        var (code, stdout, stderr) = ConsoleCapture.Run(() => RunCore(args));
        return (code, stdout + stderr);
    }

    internal static int RunCore(string[] args)
    {
        var filtered = args.Where(a => a != "--pretty").ToArray();

        ProjectConfig.ApplyEnvironment(filtered); // the project's Service Studio MCP address, for pull, publish, references and studio
        var ss = Locations.ServiceStudio;
        if (CoreProblem(ss) is { } problem)
        {
            Console.Error.WriteLine(problem);
            return 2;
        }

        var core = LoadCore(ss);
        if (filtered.FirstOrDefault() == "image")
            return core.RunImage(JsonOutput.Pretty ? [.. filtered.Skip(1), "--pretty"] : [.. filtered.Skip(1)]);
        // oml mcp: modules stay open between calls, output is JSON, and a self-test past its limit fails the call, not
        // the server.
        if (McpServer.Active && core.Serve() is { } stopped)
        {
            TerminalOutput.PrintObject(new { error = stopped });
            return 2;
        }
        return core.Run(ss, args);
    }

    // `oml batch` steps include `spec`, `doc`, `memory` and `map`, which live here and need no Service Studio.
    static int RunLauncherStep(string[] step) => step[0] switch
    {
        "spec" => SpecCommand.Run(step[1..]),
        "doc" => DocCommand.Run(step[1..]),
        "memory" => MemoryCommand.Run(step[1..]),
        _ => MapCommand.Run(step[1..]),
    };

    // Why Core cannot load from this Service Studio folder, or null when it can.
    internal static string? CoreProblem(string ss)
    {
        if (!File.Exists(Path.Combine(ss, "OutSystems.Model.V1.dll")))
            return $"Service Studio 11 not found. Looked in {Locations.ServiceStudioLooked}. Install Service Studio 11 from OutSystems in its standard folder.";
        if (RequiredRuntimeMajor(ss) is { } major && major > Environment.Version.Major)
            return $"This Service Studio runs on .NET {major}, but the newest .NET runtime here is {Environment.Version.Major}. {RuntimeInstallHint(major)}";
        return null;
    }

    // One load context per process: `oml dashboard` calls Core many times and must not load Service Studio again each
    // time.
    static ICoreEntry? core;
    internal static ICoreEntry? LoadedCore => core;
    internal static ICoreEntry LoadCore(string ss)
    {
        if (core is not null) return core;
        var entry =
            EntryOf(
                new ServiceStudioContext(ss, Path.Combine(AppContext.BaseDirectory, "OmlCli.Core.dll"))
                    .LoadFromAssemblyName(new AssemblyName("OmlCli.Core")));
        // The commands.* gate inside Core: every Core command (a CLI call, an oml batch step, the dashboard, oml mcp, a
        // warm worker) asks it, whoever loaded Core.
        entry.Connect(new CoreHost(
            Gate: ProjectConfig.GateJson,
            Isolate: on => ProjectConfig.DefaultsOnly = on,
            LauncherRun: RunLauncherStep,
            SelfTestLimitSeconds: SelfTestLimit,
            RefuseLoadsContaining: TestRefuseLoad));
        return core = entry;
    }

    // The one reflection step into Core: the ICoreEntry its [assembly: CoreEntry] names. Everything after it is typed.
    internal static ICoreEntry EntryOf(Assembly coreAssembly) =>
        coreAssembly.GetCustomAttribute<CoreEntryAttribute>() is { } named
            ? (ICoreEntry)Activator.CreateInstance(named.Type, nonPublic: true)!
            : throw new InvalidOperationException(
                $"{coreAssembly.Location} names no ICoreEntry. Rebuild oml: dotnet build src/OmlCli.csproj -c Release");

    internal static string RuntimeInstallHint(int major) =>
        $"Install it: winget install Microsoft.DotNet.Runtime.{major}";

    internal static int? RequiredRuntimeMajor(string ss)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(ss, "ServiceStudio.runtimeconfig.json")));
            var options = doc.RootElement.GetProperty("runtimeOptions");
            var frameworks =
                options.TryGetProperty("includedFrameworks", out var inc) ? inc : options.GetProperty("frameworks");
            var core =
                frameworks.EnumerateArray().First(f => f.GetProperty("name").GetString() == "Microsoft.NETCore.App");
            return Version.Parse(core.GetProperty("version").GetString()!).Major;
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException)
        {
            return null; // shortcut: unknown layout, so let the load itself report any mismatch
        }
    }
}
