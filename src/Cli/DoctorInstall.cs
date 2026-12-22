using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.CodeHost;
using OmlCli.Project;
using OmlCli.Shared.Terminal;

namespace OmlCli.Cli;

// `oml doctor --install`: the checks for a fresh install, each with the one exact fix. Read only: it starts `oml mcp`
// and Python to ask them a question and stops them, and reads the MCP config files of Copilot and Claude Code, but
// writes nothing and never edits those files. The two checks that start a process run at the same time; each is bounded
// (BudgetMs), and a check that took over SlowMs is named in `slow`.
// Test hooks (environment): DOTNET_ROOT (the dotnet folder listed),
// ProgramFiles and ProgramFiles(x86) (where Service Studio is looked for), PATH (python), USERPROFILE and APPDATA
// (where the MCP configs are looked for).
static partial class Doctor
{
    const int BudgetMs = 5000, SlowMs = 1000;
    static readonly string[] AddinFiles = ["ServiceStudioBridge.dll", "ServiceStudioBridge.Hook.dll"];

    sealed record InstallCheck(string Name, string Status, string Detail, string? Fix, long Ms);

    static int RunInstall(string[] args)
    {
        var total = Stopwatch.StartNew();
        var python = Task.Run(() => Timed("python", CheckPython));
        var mcp = Task.Run(() => Timed("mcpServer", CheckMcpServer));
        var checks = new List<InstallCheck>
        {
            Timed("dotnet", CheckDotnet),
            Timed("omlOnPath", CheckPath),
            Timed("serviceStudio", CheckServiceStudio),
            Timed("studioAddon", CheckAddon),
            Wait(python, "python"),
            Wait(mcp, "mcpServer"),
        };
        checks.AddRange(CheckMcpConfigs());
        var ok = checks.All(c => c.Status != "fail");
        var slow = checks.Where(c => c.Ms > SlowMs).Select(c => $"{c.Name} ({c.Ms} ms)").ToList();
        if (args.Contains("--text"))
        {
            foreach (var c in checks)
            {
                Console.WriteLine($"[{c.Status}]".PadRight(7) + c.Detail);
                if (c.Fix is not null) Console.WriteLine("       " + c.Fix);
            }
            if (slow.Count > 0) Console.WriteLine("Slow: " + string.Join(", ", slow));
        }
        else
        {
            TerminalOutput.PrintObject(new
            {
                mode = "install",
                checks = checks.Select(
                    c => new { name = c.Name, status = c.Status, detail = c.Detail, fix = c.Fix, ms = c.Ms }),
                ok,
                totalMs = total.ElapsedMilliseconds,
                slow,
            });
        }
        return ok ? 0 : 1;
    }

    static InstallCheck Timed(string name, Func<(string Status, string Detail, string? Fix)> check)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var (status, detail, fix) = check();
            return new InstallCheck(name, status, detail, fix, watch.ElapsedMilliseconds);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or InvalidOperationException or JsonException or ArgumentException)
        {
            return new InstallCheck(
                name,
                "warn",
                $"The check could not run: {e.Message}",
                "Run oml doctor --install again; if it repeats, tell the oml maintainers.",
                watch.ElapsedMilliseconds);
        }
    }

    static InstallCheck Wait(Task<InstallCheck> task, string name) =>
        task.Wait(BudgetMs) ? task.Result
            : new InstallCheck(
                name,
                "warn",
                $"The check did not finish in {BudgetMs / 1000} seconds, so it was left out.",
                $"Run it alone to see why: oml {(name == "mcpServer" ? "mcp" : "code doctor")}",
                BudgetMs);

    // 1. dotnet: oml runs on the runtime it reports, so one is there; the list says which others are installed.
    static (string, string, string?) CheckDotnet()
    {
        var running = Environment.Version;
        var root = Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } r ? r
            : Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "../../.."));
        var shared = Path.Combine(root, "shared", "Microsoft.NETCore.App");
        var installed = Directory.Exists(shared)
            ? Directory.EnumerateDirectories(shared).Select(Path.GetFileName).Where(n => n is not null).Select(n => n!)
                .OrderByDescending(n => Version.TryParse(n.Split('-')[0], out var v) ? v : new Version()).ToList()
            : [];
        var list =
            installed.Count > 0 ? $"Installed runtimes in {root}: {string.Join(", ", installed)}."
            : $"No runtime list found in {root}.";
        return running.Major >= 10
            ? ("ok", $"oml runs on .NET {running}. {list}", null)
            : (
                "fail",
                $"oml runs on .NET {running}, but it needs .NET 10 or newer. {list}",
                Program.RuntimeInstallHint(10));
    }

    static string LauncherName => OperatingSystem.IsWindows() ? "oml.exe" : "oml";

    static string PathAdvice(string folder) => OperatingSystem.IsWindows()
        ? $"Add it for this session: $env:PATH = \"{folder};$env:PATH\". To keep it, add the folder to your user PATH in Windows Settings."
        : $"Add it to your shell profile with export PATH='{folder.Replace("'", "'\\''")}':\"$PATH\".";

    // 2. omlOnPath: every oml.exe on PATH, first one wins.
    static (string, string, string?) CheckPath()
    {
        var found = new List<string>();
        foreach (var raw in (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string file;
            try
            {
                file = Path.Combine(Environment.ExpandEnvironmentVariables(raw.Trim('"')), LauncherName);
            }
            catch (ArgumentException) { continue; }
            if (File.Exists(file) && !found.Contains(file, StringComparer.OrdinalIgnoreCase)) found.Add(file);
        }
        var folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var mine = Path.Combine(folder, LauncherName);
        if (found.Count == 0)
            return ("warn", $"oml is not on PATH ({folder}), so it does not run from other folders.",
                PathAdvice(folder));
        if (found.Count == 1)
            return string.Equals(found[0], mine, StringComparison.OrdinalIgnoreCase)
                ? ("ok", $"oml is on PATH: {found[0]}", null)
                : (
                    "warn",
                    $"The oml on PATH is {found[0]}, but this one is {mine}.",
                    $"Run the one you mean by its full path, or put {folder} on PATH instead of {Path.GetDirectoryName(found[0])}.");
        return ("warn",
            $"{found.Count} {LauncherName} on PATH: {string.Join("; ", found)}. The first one runs: {found[0]}. This one is {mine}.",
            $"Keep one: remove the other folders from PATH, or put {folder} first in PATH.");
    }

    // 3. serviceStudio: version 11.
    static (string, string, string?) CheckServiceStudio()
    {
        var ss = Locations.ServiceStudio;
        if (!File.Exists(Path.Combine(ss, "OutSystems.Model.V1.dll")))
            return (
                "fail",
                $"Service Studio 11 not found. Looked in {Locations.ServiceStudioLooked}.",
                "Install Service Studio 11 from OutSystems in its standard folder.");
        var version = ServiceStudioVersion(ss);
        return version is not null && !version.StartsWith("11.", StringComparison.Ordinal)
            ? (
                "warn",
                $"Service Studio {version} at {ss}, but oml is made for Service Studio 11.",
                "Install Service Studio 11 from OutSystems in its standard folder.")
            : ("ok", $"Service Studio {version ?? "(version unknown)"} at {ss}", null);
    }

    // 4. studioAddon: the files oml studio start copies next to Service Studio.
    static (string, string, string?) CheckAddon()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "studio");
        var missing = AddinFiles.Where(f => !File.Exists(Path.Combine(folder, f))).ToList();
        return missing.Count == 0
            ? ("ok", $"The studio add-on files are in {folder}.", null)
            : ("warn",
                $"The studio add-on is incomplete: {string.Join(", ", missing)} missing in {folder}, so oml studio cannot start.",
                "Install oml again from its release zip and keep its bin\\studio folder, or build it: dotnet build src/OmlCli.csproj -c Release");
    }

    // 5. python: the one oml code uses (py -3, python, python3).
    static (string, string, string?) CheckPython()
    {
        if (OperatingSystem.IsMacOS() && !File.Exists("/usr/bin/sandbox-exec"))
            return ("warn", "Code Mode requires /usr/bin/sandbox-exec on macOS.", "Use direct oml commands instead.");
        var tried = new List<string>();
        foreach (var (exe, prefix, label) in PythonLocator.Candidates())
        {
            var (found, version, why) = PythonLocator.Probe(exe, prefix);
            if (found is not null) return ("ok", $"Python {version} for oml code: {found} (found by {label}).", null);
            tried.Add($"{label}: {(version is null ? why : $"Python {version}, too old")}");
        }
        return (
            "warn",
            $"oml code needs Python 3.9 or newer and found none. Tried {string.Join("; ", tried)}.",
            PythonLocator.InstallHint);
    }

    // 6. mcpServer: start oml mcp, initialize, list the tools, stop it.
    static (string, string, string?) CheckMcpServer()
    {
        const string fix =
            "Run oml mcp in a terminal and read what it prints; if it fails there, install oml again from its release zip.";
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
        };
        info.ArgumentList.Add("mcp");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("oml mcp did not start.");
        try
        {
            process.StandardError.ReadToEndAsync();
            process.StandardInput.WriteLine(InitializeRequest);
            process.StandardInput.WriteLine("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            process.StandardInput.WriteLine("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
            process.StandardInput.Flush();
            var reader = process.StandardOutput;
            var deadline = DateTime.UtcNow.AddMilliseconds(BudgetMs - 500);
            var names = new List<string>();
            var initialized = false;
            while (DateTime.UtcNow < deadline)
            {
                var read = reader.ReadLineAsync();
                if (!read.Wait(Math.Max(1, (int)(deadline - DateTime.UtcNow).TotalMilliseconds))
                    || read.Result is not { } line) break;
                JsonNode? node;
                try { node = JsonNode.Parse(line); } catch (JsonException) { continue; }
                if (node?["id"]?.GetValue<int>() == 1 && node["result"] is not null) initialized = true;
                if (node?["id"]?.GetValue<int>() == 2)
                {
                    if (node["result"]?["tools"] is JsonArray tools)
                        names =
                            tools.Select(t => t?["name"]?.GetValue<string>() ?? "").Where(n => n.Length > 0).ToList();
                    break;
                }
            }
            if (!initialized) return ("fail", "oml mcp started but did not answer initialize.", fix);
            if (names.Count == 0) return ("fail", "oml mcp answered initialize but listed no tools.", fix);
            return ("ok", $"oml mcp starts and answers: {names.Count} tools ({string.Join(", ", names)}).", null);
        }
        finally
        {
            // Cleanup of a probe process: it may already be gone.
            try { process.StandardInput.Close(); } catch (IOException) { } // the probe process may already be gone
            if (!process.WaitForExit(500)) { try { process.Kill(true); } catch (InvalidOperationException) { } } // the probe process exited before Kill
        }
    }

    // 7. mcpConfig*: does the MCP config of Copilot and of Claude Code on this machine have an oml MCP server? Read
    // only.
    static IEnumerable<InstallCheck> CheckMcpConfigs()
    {
        var home =
            Environment.GetEnvironmentVariable("USERPROFILE") is { Length: > 0 } u ? u
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Locations.RoamingApp;
        var cwd = Environment.CurrentDirectory;
        var root = ProjectConfig.RootOf(cwd) ?? cwd;
        var oml = Path.Combine(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), LauncherName);
        (string Agent, string[] Files, string Fix)[] agents =
        [
            ("Copilot", [
                Path.Combine(appData, "Code", "User", "mcp.json"),
                Path.Combine(root, ".vscode", "mcp.json"),
                Path.Combine(home, ".copilot", "mcp-config.json")],
                $"Add to .vscode/mcp.json in your project (or run MCP: Add Server in VS Code): {{\"servers\":{{\"oml\":{{\"type\":\"stdio\",\"command\":\"{oml.Replace("\\", "\\\\")}\",\"args\":[\"mcp\"]}}}}}}"),
            ("Claude Code", [Path.Combine(home, ".claude.json"), Path.Combine(root, ".mcp.json")],
                $"Run: claude mcp add oml -- \"{oml}\" mcp"),
        ];
        foreach (var (agent, files, fix) in agents)
        {
            var watch = Stopwatch.StartNew();
            var name = "mcpConfig" + agent.Replace(" ", "");
            var present = files.Where(File.Exists).ToList();
            if (present.Count == 0)
            {
                yield return new(
                    name,
                    "warn",
                    $"No {agent} MCP config found ({string.Join(", ", files)}), so {agent} has no oml MCP server.",
                    fix,
                    watch.ElapsedMilliseconds);
                continue;
            }
            string? hit = null, command = null, unreadable = null;
            foreach (var file in present)
            {
                try
                {
                    var json =
                        JsonNode.Parse(
                            File.ReadAllText(file),
                            documentOptions: new JsonDocumentOptions
                            {
                                CommentHandling = JsonCommentHandling.Skip,
                                AllowTrailingCommas = true
                            });
                    if (FindOmlServer(json, root) is { } found) { hit = file; command = found; break; }
                }
                catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
                {
                    unreadable ??= $"{file} ({e.Message.Split('\n')[0]})";
                }
            }
            if (hit is null)
                yield return new(
                    name,
                    "warn",
                    $"{agent}'s MCP config ({string.Join(", ", present)}) has no oml MCP server"
                        + (unreadable is null ? "." : $"; one file could not be read: {unreadable}."),
                    fix,
                    watch.ElapsedMilliseconds);
            else if (command is { Length: > 0 } && Path.IsPathRooted(command) && !File.Exists(command))
                yield return new(
                    name,
                    "warn",
                    $"{agent}'s oml MCP server in {hit} runs {command}, which does not exist.",
                    $"Change its command to {oml} (edit {hit}, or remove the entry and: {fix})",
                    watch.ElapsedMilliseconds);
            else
                yield return new(
                    name,
                    "ok",
                    $"{agent} has an oml MCP server in {hit}" + (command is { Length: > 0 } ? $": {command} mcp" : "."),
                    null,
                    watch.ElapsedMilliseconds);
        }
    }

    // The command of the first server called "oml" (or one that runs oml mcp) in "servers" or "mcpServers", also under
    // Claude Code's per-project entries. "" when it has no command (a URL server); null when there is none.
    static bool SameFolder(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
    }

    static string? FindOmlServer(JsonNode? node, string root)
    {
        if (node is not JsonObject obj) return null;
        foreach (var key in new[] { "servers", "mcpServers" })
            if (obj[key] is JsonObject servers)
                foreach (var (name, server) in servers)
                {
                    var command = server?["command"]?.GetValue<string>() ?? "";
                    var runsOml =
                        Path.GetFileNameWithoutExtension(command).Equals("oml", StringComparison.OrdinalIgnoreCase)
                        && server?["args"] is JsonArray a && a.Any(x => x?.ToString() == "mcp");
                    if (name.Equals("oml", StringComparison.OrdinalIgnoreCase) || runsOml) return command;
                }
        // Claude Code keeps a project's own servers under projects.<folder>: only this project's count here.
        if (obj["projects"] is JsonObject projects)
            foreach (var (folder, project) in projects)
                if (SameFolder(folder, root) && FindOmlServer(project, root) is { } inner) return inner;
        return null;
    }
}
