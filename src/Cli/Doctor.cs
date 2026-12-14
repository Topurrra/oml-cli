using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.CodeHost;
using OmlCli.Map;
using OmlCli.Project;
using OmlCli.Shared.Studio;
using OmlCli.Shared.Terminal;
using OmlCli.Skills;
using OmlCli.Studio;
using OmlCli.Warm;

namespace OmlCli.Cli;

// `oml doctor`: checks the setup and says what to fix. It lives in the launcher, so it still runs when Service Studio's
// assemblies do not load. Only the model and self-test checks load them, through the same context the normal path uses.
static partial class Doctor
{
    const string Usage = "oml doctor [--text] [--selftest | --install]";
    const string InitializeRequest =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"oml-doctor","version":"1"}}}""";
    static readonly Version McpWritesFrom = new(11, 55, 91); // publish and Refresh All need this Service Studio build or later

    sealed record Check(string Name, string Status, string Detail, string? Fix = null);

    public static int Run(string[] args)
    {
        var unknown = args.FirstOrDefault(a => a is not ("--text" or "--selftest" or "--install"));
        if (unknown is not null)
        {
            Console.Error.WriteLine(CliUsage.UnknownOption("doctor", unknown));
            return 2;
        }
        if (args.Contains("--install"))
        {
            if (args.Contains("--selftest"))
            {
                Console.Error.WriteLine(
                    "oml doctor: --install and --selftest are separate checks. Run one, then the other.");
                return 2;
            }
            return RunInstall(args);
        }
        var selfTest = args.Contains("--selftest");
        ProjectConfig.ApplyEnvironment(); // check the Service Studio MCP address this project uses
        var ss = Locations.ServiceStudio;
        var checks = new List<Check>();
        var context = CheckServiceStudio(checks, ss, out var version);
        CheckSelfTestAndStudio(checks, context, ss, version, selfTest);
        CheckEnvironment(checks);
        return PrintChecks(checks, args.Contains("--text"));
    }

    // The serviceStudio, dotnet and model checks. Returns the loaded model context, or null when it did not load.
    static ServiceStudioContext? CheckServiceStudio(List<Check> checks, string ss, out string? version)
    {
        var installed = File.Exists(Path.Combine(ss, "OutSystems.Model.V1.dll"));
        version = installed ? ServiceStudioVersion(ss) : null;
        checks.Add(installed
            ? new Check("serviceStudio", "ok", $"Service Studio {version ?? "version unknown"} at {ss}")
            : new Check(
                "serviceStudio",
                "fail",
                $"Service Studio not found. Looked in {Locations.ServiceStudioLooked}.",
                "Install Service Studio 11 from OutSystems in its standard folder (under Program Files)."));

        var running = Environment.Version;
        var required = installed ? Program.RequiredRuntimeMajor(ss) : null;
        var dotnet = !installed
            ? new Check("dotnet", "skip", "Service Studio not found, so the .NET version it needs is unknown.")
            : required is null
                ? new Check(
                    "dotnet", "skip", $"Running .NET {running}; could not read the .NET version Service Studio needs.")
                : required > running.Major
                    ? new Check(
                        "dotnet",
                        "fail",
                        $"This Service Studio runs on .NET {required}, but the newest .NET runtime here is {running.Major}.",
                        Program.RuntimeInstallHint(required.Value))
                    : new Check(
                        "dotnet", "ok", $"Running .NET {running}; Service Studio needs .NET {required} or newer.");
        checks.Add(dotnet);

        ServiceStudioContext? context = null;
        if (installed && dotnet.Status != "fail")
        {
            try
            {
                context = new ServiceStudioContext(ss, Path.Combine(AppContext.BaseDirectory, "OmlCli.Core.dll"));
                context.LoadFromAssemblyName(new AssemblyName("OutSystems.Model.V1"));
                checks.Add(new Check("model", "ok", "Service Studio's model API assemblies load."));
            }
            catch (Exception e)
            {
                context = null;
                checks.Add(new Check("model", "fail", $"Service Studio's model API did not load: {e.Message}",
                    "Reinstall Service Studio 11, or install the .NET runtime it needs."));
            }
        }
        else checks.Add(new Check("model", "skip", "Skipped: needs the Service Studio and .NET checks to pass."));
        return context;
    }

    static void CheckSelfTestAndStudio(
        List<Check> checks, ServiceStudioContext? context, string ss, string? version, bool selfTest)
    {
        var build = ServiceStudioBuild(ss);
        checks.Add(selfTest ? RunSelfTest(context, ss, build)
            : build is null
                ? new Check(
                    "selfTest", "skip", "Service Studio version unknown, so the self-test record cannot be read.")
            : SelfTestRecorded(build)
                ? new Check("selfTest", "ok", $"Self-test passed on Service Studio {build}.")
                : new Check("selfTest", "warn", $"Self-test has not run on Service Studio {build} yet.",
                    "Run oml doctor --selftest. The first model command runs it anyway."));

        var studioMcp = StudioMcp(version);
        checks.Add(studioMcp);
        if (studioMcp.Status == "ok") checks.Add(StudioApproval(Locations.StudioTokenCached()));
        if (StudioSettingsCheck() is { } studioSettings) checks.Add(studioSettings);

        // studioCanary: only when oml's record of the last Service Studio it checked is out of date or found tools off
        // (oml studio status writes it; Service Studio is not asked here). Silent otherwise, and when commands.studio
        // is off.
        if (ProjectConfig.ConcernOf(["doctor"]).AllOn("commands.studio")
            && StudioBridge.CanaryWarning(version) is { } canary)
            checks.Add(new Check("studioCanary", "warn", canary.Detail, canary.Fix));
    }

    static void CheckEnvironment(List<Check> checks)
    {
        var browser = Locations.BrowserPath();
        checks.Add(browser is null
            ? new Check("browser", "warn", "No Edge or Chrome found for oml browser.",
                $"Install Microsoft Edge or Chrome in its standard folder. Looked in {Locations.BrowserLooked}.")
            : new Check(
                "browser",
                "ok",
                $"Browser for oml browser: {browser}. " + (Qa.QaPolicy.BlocksDevTools() is { } policy
                ? $"oml browser uses UI Automation: {policy} (no network or JavaScript-error checks)."
                : "oml browser uses DevTools.")));

        var folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var onPath = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(
                p =>
                    string.Equals(
                        Path.TrimEndingDirectorySeparator(Environment.ExpandEnvironmentVariables(p)),
                        folder,
                        StringComparison.OrdinalIgnoreCase));
        checks.Add(onPath ? new Check("path", "ok", $"oml is on PATH: {folder}")
            : new Check("path", "warn", $"{folder} is not on PATH, so oml does not run from other folders.",
                $"Add it for this session: $env:PATH = \"{folder};$env:PATH\". To keep it, add the folder to your user PATH in Windows Settings."));

        // Hooks of an older oml that GitHub Copilot cannot run: it then denies every tool call ("hook errored").
        if (AgentHooks.QuotedHooks(Environment.CurrentDirectory) is { Count: > 0 } quoted)
            checks.Add(
                new Check(
                    "hooks",
                    "warn",
                    $"The oml hooks in {string.Join(", ", quoted)} start with a quoted path: GitHub Copilot runs hooks in PowerShell, which cannot run that, so it denies every tool call (hook errored).",
                "Run: oml hooks install   (rewrites oml's entries; your other settings stay)"));

        // A project's skill/ copy from an older oml misses the newer rules and recipes.
        if (CreateCommand.StaleSkill(Environment.CurrentDirectory) is { } stale)
            checks.Add(
                new Check(
                    "skill",
                    "warn",
                    $"This project's skill/ is from oml {stale.version ?? "(unknown, older)"}; this oml is {CreateCommand.OmlVersion}, so agents read older rules and recipes.",
                "Run: oml project refresh   (the project's own files in skill/ stay; --dry-run shows what changes)"));

        // This folder's map (.oml/map.json) holds input files read with another map schema (an older oml built it).
        if (MapCommand.OtherSchema(Environment.CurrentDirectory) is { } map)
            checks.Add(new Check("map", "warn",
                $"The map '{map.Project}' has {map.Old} of {map.Files} input file(s) read with map schema {map.Schemas}; this oml reads schema {map.Current}, so map answers may leave out calls and say to rebuild.",
                $"Run once: oml map build {map.Project}   (every oml that uses this map should be this version: an older and a newer oml rebuild each other's map in full)"));

        // Specialist agent files (oml agents install): older than this oml, edited, or without oml hooks.
        foreach (var (detail, fix) in AgentFiles.Problems(Environment.CurrentDirectory)) checks.Add(
            new Check("agents", "warn", detail, fix));

        // An environment variable oml no longer reads (the setting is a key of the project configuration now).
        foreach (var line in RemovedVariables.Lines())
            checks.Add(
                new Check(
                    "ignoredVariable",
                    "warn",
                    line,
                    "Remove the variable from the environment, and set the key with oml config set <key> <value>."));
    }

    static int PrintChecks(List<Check> checks, bool text)
    {
        var ok = checks.All(c => c.Status != "fail");
        if (text)
        {
            foreach (var c in checks)
            {
                Console.WriteLine($"[{c.Status}]".PadRight(7) + c.Detail);
                if (c.Fix is not null) Console.WriteLine("       " + c.Fix);
            }
        }
        else
        {
            TerminalOutput.PrintObject(new
            {
                checks = checks.Select(c => new { name = c.Name, status = c.Status, detail = c.Detail, fix = c.Fix }),
                ok,
                warm = WarmPool.Summary(),   // left out when no warm worker runs
            });
        }
        return ok ? 0 : 1;
    }

    // The version Service Studio shows in its title bar. The model DLL's own file version is a different number (12.x).
    static string? ServiceStudioVersion(string ss)
    {
        var exe = Path.Combine(ss, "ServiceStudio.exe");
        return File.Exists(exe) ? FileVersionInfo.GetVersionInfo(exe).FileVersion : null;
    }

    // The build id that the self-test record uses: the first word of Version.txt, as `oml version` reports it.
    static string? ServiceStudioBuild(string ss)
    {
        try { return File.ReadAllText(Path.Combine(ss, "Version.txt")).Split(' ', '\r', '\n')[0]; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static bool SelfTestRecorded(string build)
    {
        try
        {
            return File.Exists(Locations.SelfTestRecord) && File.ReadAllLines(Locations.SelfTestRecord).Contains(build);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static Check RunSelfTest(ServiceStudioContext? context, string ss, string? build)
    {
        var label = build ?? "this build";
        if (context is null) return new Check("selfTest", "skip", "Not run: Service Studio's model API did not load.");
        try
        {
            // Same entry point as `oml doctor --selftest --show`; it returns the report as JSON and prints nothing.
            var json =
                Program.EntryOf(context.LoadFromAssemblyName(new AssemblyName("OmlCli.Core"))).SelfTestReport(ss);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.GetProperty("passed").GetBoolean())
            {
                OmlCli.Warm.WarmPool.ClearSelfTestFailed();   // a worker's earlier failure on this machine no longer holds workers back
                return new Check("selfTest", "ok", $"Self-test passed on Service Studio {label}.");
            }
            var first = doc.RootElement.TryGetProperty("failures", out var failures)
                ? failures.EnumerateArray().Select(f => f.GetString()).FirstOrDefault() : null;
            return new Check(
                "selfTest",
                "fail",
                $"Self-test failed on Service Studio {label}: {first ?? "no details"}",
                "Run oml doctor --selftest --show for the full report. The model API may have changed in this Service Studio build.");
        }
        catch (Exception e)
        {
            return new Check("selfTest", "fail", $"Self-test could not run: {(e.InnerException ?? e).Message}",
                "Run oml doctor --selftest --show for the full report.");
        }
    }

    // Only asks whether something listens on the MCP port: a bare TCP connect, no MCP message. Service Studio brings
    // its window to the front whenever an MCP client connects (initialize), so doctor, which runs often, never sends
    // one.
    static Check StudioMcp(string? version)
    {
        var url = Locations.StudioUrl;
        bool reachable;
        try
        {
            var uri = new Uri(url);
            using var tcp = new System.Net.Sockets.TcpClient();
            reachable = tcp.ConnectAsync(uri.Host, uri.Port).Wait(TimeSpan.FromSeconds(3)) && tcp.Connected;
        }
        catch (Exception)
        {
            reachable = false; // refused, timed out or not a usable address: the server is not there
        }

        if (!reachable)
            return new Check("studioMcp", "warn", $"Service Studio's MCP server does not accept connections at {url}.",
                "Optional, needed for publish and references: in Service Studio open Edit > MCP Server and select Start MCP server.");
        if (version is null)
            return new Check(
                "studioMcp",
                "warn",
                $"Something accepts connections at {url} (Service Studio's MCP server), but the Service Studio version is unknown.",
                "Publish and references need Service Studio 11.55.91 or later. Update Service Studio 11.");
        if (!Version.TryParse(version, out var parsed) || parsed < McpWritesFrom)
            return new Check(
                "studioMcp",
                "warn",
                $"Service Studio {version} accepts connections at {url}, but publish and references need 11.55.91 or later.",
                "Install Service Studio 11.55.91 or later for publish and references.");
        return new Check("studioMcp", "ok", $"Service Studio {version} MCP server accepts connections at {url}.");
    }

    // publishApproval: whether oml-cli holds a cached session token (a file read: no MCP message, no dialog). Status
    // stays "ok" either way: it is a step a person does once, not a fault.
    static Check StudioApproval(bool tokenCached) =>
        tokenCached
            ? new Check("studioApproval", "ok", "publishApproval: approved. oml-cli holds a Service Studio session token.")
            : new Check(
                "studioApproval",
                "ok",
                "publishApproval: needed. Service Studio has not approved oml-cli yet.",
                "The first publish, references or pull shows an Approve dialog for 'oml-cli' in Service Studio: click Approve there (oml waits 5 minutes).");

    // What Service Studio's AI agent configuration dialog holds (StudioSettings reads five elements of its
    // Settings.xml). No line when the file has none of them (an older Service Studio, or none installed).
    static Check? StudioSettingsCheck()
    {
        var s = StudioSettings.Current;
        if (!s.FromFile) return null;
        var detail =
            $"Service Studio's MCP tool timeouts: Read {s.ReadSeconds} s, Write {s.WriteSeconds} s; oml waits {s.ReadSeconds + StudioSettings.GraceSeconds} s and {s.WriteSeconds + StudioSettings.GraceSeconds} s.";
        var notes = new List<string>();
        var fixes = new List<string>();
        if (s.AutoMergeAndPublish == false)
        {
            notes.Add(
                "Automatic merge and publish is not allowed, so oml publish will need your approval in Service Studio's AI agent configuration dialog (until then it answers status blocked).");
            fixes.Add(
                "To publish without asking each time, allow automatic merge and publish in Service Studio's AI agent configuration dialog (MCP Configuration).");
        }
        else if (s.AutoMergeAndPublish == true) notes.Add("Automatic merge and publish is allowed.");
        var uri = Uri.TryCreate(Locations.StudioUrl, UriKind.Absolute, out var u) ? u : null;
        if (s.McpPort is { } studioPort && uri is not null && studioPort != uri.Port)
        {
            notes.Add(
                $"Service Studio's MCP server is set to port {studioPort}, but oml uses port {uri.Port} (outsystems.mcpServer).");
            fixes.Add(
                $"Run: oml config set outsystems.mcpServer http://127.0.0.1:{studioPort}/mcp   (or change the port in Service Studio's dialog)");
        }
        return new Check(
            "studioSettings",
            fixes.Count == 0 ? "ok" : "warn",
            string.Join(" ", notes.Prepend(detail)),
            fixes.Count == 0 ? null : string.Join(" ", fixes));
    }
}
