using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Cli;
using OmlCli.Mcp;
using OmlCli.Project;
using OmlCli.Shared.Terminal;

namespace OmlCli.Warm;

// Warm workers: a model command (CommandTable.Warms) goes to a background oml process that has Service Studio's model
// loaded already, so it takes a fraction of a second instead of the 2 to 5 s that Service Studio's start-up costs every
// fresh process. The caller prints exactly what the worker sends (stdout, stderr, exit code); the usage log line is the
// caller's, as for any command.
//   - A pool of performance.warmWorkers workers (project config, default 2). A worker runs one command at a time
//     (the current folder and the console are per process); when every worker is busy, the caller runs the command
//     itself, so parallel agents never wait in line behind one worker.
//   - A worker belongs to one oml build and one Service Studio build (the key). It runs from a copy of oml's files
//     (bin-<key> in the state folder), so a rebuild or an update of oml is never blocked by a running worker.
//   - It stops after performance.warmIdleMinutes without a command (default 20), and on oml warm stop.
//   - Anything that goes wrong on the warm path runs the command here instead (cold). The one exception: when the
//     worker dies after the command printed something, the caller reports it as the crash it is.
// A build whose self-test is not recorded yet: the first worker runs it itself while callers run cold (it answers
// "starting"), records it and then serves; if it fails the worker ends, the failure is remembered (selftest-failed.txt)
// and no worker starts for that build until a self-test passes.
internal static class WarmPool
{
    const int Protocol = 1;
    internal const int MaxWorkers = 8;
    internal static string StateDir => Locations.WarmState;
    internal static string PipeName(string key, int slot) => $"oml-warm-{key}-{slot}";
    // Other terminal sessions enumerate the same state directory and must see live workers.
    internal static string MutexName(string key, int slot) =>
        (OperatingSystem.IsMacOS() ? @"Global\" : "") + PipeName(key, slot);
    internal static string StatePath(string key, int slot) => Path.Combine(StateDir, $"{key}-{slot}.json");

    // This oml build and this Service Studio build.
    internal sealed record Build(string Key, string ServiceStudio, string ServiceStudioBuild, string BinDir);

    // oml.dll and the files beside it are needed; oml.exe only when it exists (a dotnet tool install has none: the
    // worker then runs as `dotnet oml.dll`, WarmLaunch).
    static readonly string[] KeyFiles = ["oml.dll", "OmlCli.Core.dll", "oml.deps.json", "oml.runtimeconfig.json"];

    // Null when no worker can serve this process: Service Studio or one of oml's files is missing.
    internal static Build? Current() => Probe(out _);

    // Why no worker can run here, and the one thing to do about it.
    internal sealed record Why(string Reason, string Fix);

    internal static Build? Probe(out Why? why)
    {
        why = null;
        try
        {
            var ss = Path.GetFullPath(Locations.ServiceStudio);
            var version = Locations.StudioVersionFile(ss);
            var model = new FileInfo(Path.Combine(ss, "OutSystems.Model.V1.dll"));
            if (!File.Exists(version) || !model.Exists)
            {
                why = new Why(
                    $"Service Studio 11 is not found at {ss} ({version} or OutSystems.Model.V1.dll is missing).",
                    "Install Service Studio 11 (run oml doctor to see where oml looks).");
                return null;
            }
            var build = Locations.StudioBuild(ss);
            var bin = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            // The state folder is part of the key: a worker records its state (and the self-test) there, so a caller
            // with another state folder (another LOCALAPPDATA) must not reach it, or oml warm there never sees it.
            static string KeyPath(string path) => OperatingSystem.IsWindows() ? path.ToLowerInvariant() : path;
            var state = KeyPath(Path.GetFullPath(StateDir));
            var text =
                new StringBuilder(
                    $"{Protocol}|{Environment.UserName}|{Process.GetCurrentProcess().SessionId}|{KeyPath(bin)}|{KeyPath(ss)}|{build}|{model.Length}|{model.LastWriteTimeUtc.Ticks}|{state}");
            foreach (var name in KeyFiles.Append("oml.exe"))
            {
                var file = new FileInfo(Path.Combine(bin, name));
                if (!file.Exists)
                {
                    if (name == "oml.exe") continue;
                    why = new Why(
                        $"{name} is missing from oml's folder ({bin}).",
                        "Reinstall oml (dotnet tool update -g oml, or unpack the release zip again).");
                    return null;
                }
                text.Append(CultureInfo.InvariantCulture, $"|{name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
            }
            if (WarmLaunch.ChooseHere(bin) is null)
            {
                why = new Why(
                    "oml has no oml.exe here and the dotnet host that runs it was not found, so no worker can start.",
                    "Set DOTNET_ROOT to the folder that holds dotnet.exe, or use the oml.exe of the release zip.");
                return null;
            }
            var key =
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant()[..16];
            return new Build(key, ss, build, bin);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            why = new Why($"oml could not read its own or Service Studio's files ({e.Message}).", "Run oml doctor.");
            return null;
        }
    }

    // The self-test of a worker that failed is remembered per build, so a failing build does not start a worker (and
    // a self-test) on every command. A passing record (selftest-passed.txt) overrides it.
    static string FailedPath => Path.Combine(StateDir, "selftest-failed.txt");

    internal static bool SelfTestFailed(string build)
    {
        try { return File.Exists(FailedPath) && File.ReadAllLines(FailedPath).Contains(build); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static void RecordSelfTestFailed(string build)
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            File.AppendAllLines(FailedPath, [build]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // After a pass: the build is no longer a failed one.
    internal static void ClearSelfTestFailed() => BestEffort.DeleteFile(FailedPath);

    // Why this process gets no worker now (null: it may). Not a problem for a build whose self-test is only pending.
    internal static Why? WhyNot(Settings settings, out bool pending)
    {
        pending = false;
        if (!settings.On)
            return new Why(
                "Warm workers are off here (performance.warm is false in .oml/oml-config.json).",
                "Run oml config set performance.warm true (in the project folder) to turn them on.");
        if (settings.Workers < 1)
            return new Why(
                "performance.warmWorkers is 0 here, so no worker may run.",
                "Run oml config set performance.warmWorkers 2.");
        if (Probe(out var why) is not { } build) return why;
        if (SelfTestRecorded(build.ServiceStudioBuild)) return null;
        if (SelfTestFailed(build.ServiceStudioBuild))
            return new Why(
                $"The self-test failed on Service Studio {build.ServiceStudioBuild}, so no worker may serve commands.",
                "Run oml doctor --selftest to see why; oml serves commands cold until it passes.");
        pending = true;
        return null;
    }

    internal static bool Alive(string key, int slot)
    {
        if (!Mutex.TryOpenExisting(MutexName(key, slot), out var mutex)) return false;
        mutex.Dispose();
        return true;
    }

    // The project's settings, read from the caller's folder.
    internal sealed record Settings(bool On, int Workers, int IdleMinutes);

    internal static Settings Read()
    {
        // Fail closed, as every decision (ProjectConfig.Concern): warm only when every concerned project has it on, and
        // the fewest workers and shortest idle time any of them sets.
        var concern = ProjectConfig.ConcernOf([]);
        return new Settings(
            concern.AllOn("performance.warm"),
            concern.Least("performance.warmWorkers"),
            concern.Least("performance.warmIdleMinutes"));
    }

    // The command's exit code when a worker ran it, or null: then the caller runs it itself. fromMcp: `oml mcp` sends
    // a call it would run in its own process (oml code starts a new oml mcp for every program, which would load
    // Service Studio again each time); its Console is the call's buffer, so the worker's output lands there.
    public static int? Run(string[] args, string[] filtered, bool fromMcp = false)
    {
        if (McpServer.Active && !fromMcp || Program.LoadedCore is not null) return null;
        if (Prepare(args, filtered, JsonOutput.Pretty) is not { } call) return null;
        var code = Dispatch(call, Console.Out, Console.Error, out var crash, out _);
        if (crash is not null) UsageLog.CrashType = crash;
        return code;
    }

    // A call ready for a worker: the request holds everything the worker needs from this process (folder, environment,
    // output settings), read when Prepare runs. oml mcp prepares a parallel read on its command thread, in order with
    // the commands it runs itself; Dispatch then only talks to the pipes and writes to the writers it is given, so
    // several can run at once on other threads.
    internal sealed record Prepared(Build Build, Settings Settings, string Request);

    // Null when no worker may run this command line here: warm is off, the build has no worker, or the self-test is
    // not recorded yet.
    internal static Prepared? Prepare(string[] args, string[] filtered, bool pretty)
    {
        if (WarmWorker.Active || !CommandTable.Warms(filtered)) return null;
        try
        {
            var settings = Read();
            if (!settings.On || settings.Workers < 1) return null;
            var build = Current();
            if (build is null) return null;
            // The self-test is the worker's to run: a worker that starts for a build not recorded yet answers
            // "starting" (so callers run cold, as before) until its own self-test has passed, and stops when it
            // fails. A build whose worker self-test failed starts no more workers (the cold command runs the
            // self-test and reports it).
            if (!SelfTestRecorded(build.ServiceStudioBuild) && SelfTestFailed(build.ServiceStudioBuild)) return null;
            return new Prepared(build, settings, Request(args, filtered, settings, pretty));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    // The exit code when a worker ran the call (its stdout and stderr went to output and error), or null when none
    // could: every worker busy or starting, or the one that took it gone before it printed anything. crash: the usage
    // log's crash type, if any. busy: null because every worker that runs was busy or starting (at least one runs),
    // so the same call may get a worker later; nothing was written to output or error then.
    internal static int? Dispatch(Prepared call, TextWriter output, TextWriter error, out string? crash, out bool busy)
    {
        crash = null;
        busy = false;
        var workers = Math.Min(call.Settings.Workers, MaxWorkers);
        var spawn = true;
        var running = false;
        var waitable = true;
        int? free = null;
        for (var slot = 0; slot < workers; slot++)
        {
            if (!Alive(call.Build.Key, slot)) { free ??= slot; continue; }
            var before = running;
            running = true;
            var (outcome, code) = Send(call.Build.Key, slot, call.Request, output, error, ref crash);
            if (outcome == Outcome.Ran) return code;
            // The slot's name is still held, but its worker's process is gone (killed a moment ago, still being torn
            // down): the slot is free, and the worker started for it waits for the name (WarmWorker.Serve).
            if (outcome == Outcome.Starting && ProcessGone(call.Build.Key, slot))
            {
                free ??= slot;
                running = before;
                continue;
            }
            if (outcome == Outcome.Lost) return null;   // it died before it printed anything: run it here
            if (outcome != Outcome.Busy) spawn = false;   // one is starting (or refused): no new one yet
            if (outcome is not (Outcome.Busy or Outcome.Starting)) waitable = false;
        }
        busy = running && waitable;
        // Every worker that runs is busy, and the pool has room: one more for the next command. This one runs here.
        if (spawn && free is { } empty) Spawn(call.Build, empty, call.Settings.IdleMinutes);
        return null;
    }

    // True when the state file of this slot names a process that no longer runs. False when there is no state file
    // yet (a worker that was just started writes it first) or the process still runs.
    internal static bool ProcessGone(string key, int slot)
    {
        try
        {
            if (JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath(key, slot))) is not { } state)
                return false;
            using var process = Process.GetProcessById(state.Pid);
            return process.HasExited;
        }
        catch (ArgumentException) { return true; }   // no process with that id
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    internal static bool SelfTestRecorded(string build)
    {
        var record = Locations.SelfTestRecord;
        return File.Exists(record) && File.ReadAllLines(record).Contains(build);
    }

    enum Outcome { Ran, Busy, Starting, Refused, Unreachable, Lost }

    static string Request(string[] args, string[] filtered, Settings settings, bool pretty)
    {
        var env = new JsonObject();
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string name) env[name] = e.Value as string ?? "";
        var timings = filtered.Contains("--timings");
        return new JsonObject
        {
            ["op"] = "run",
            ["args"] = new JsonArray(args.Select(a => (JsonNode?)a).ToArray()),
            ["filtered"] = new JsonArray(filtered.Select(a => (JsonNode?)a).ToArray()),
            ["cwd"] = Environment.CurrentDirectory,
            ["env"] = env,
            ["pretty"] = pretty,
            ["forceJson"] = TerminalOutput.ForceJson,
            ["forceHuman"] = TerminalOutput.ForceHuman == true,   // the menu sets it
            ["debug"] = TerminalOutput.Debug,
            ["stdoutRedirected"] = Console.IsOutputRedirected,
            ["stderrRedirected"] = Console.IsErrorRedirected,
            ["width"] = ConsoleFacts.OwnWidth(),
            ["unicode"] = ConsoleFacts.OwnUnicode(),
            ["colors"] = Console.IsOutputRedirected ? false : TerminalColors.Enabled,
            ["startupMs"] =
                timings ? (long)(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds : 0,
            ["idleMinutes"] = settings.IdleMinutes,
        }.ToJsonString();
    }

    static (Outcome, int) Send(
        string key, int slot, string request, TextWriter output, TextWriter error, ref string? crash)
    {
        var wrote = false;
        try
        {
            using var pipe =
                new NamedPipeClientStream(".", PipeName(key, slot), PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            try { pipe.Connect(300); }
            catch (TimeoutException) { return (Outcome.Starting, 0); }
            WarmFrames.Write(pipe, 'q', request);
            while (WarmFrames.Read(pipe) is { } frame)
            {
                switch (frame.Kind)
                {
                    case 'o': Pass(output, frame.Text); wrote = true; break;
                    case 'e': Pass(error, frame.Text); wrote = true; break;
                    case 'b': return (Outcome.Busy, 0);
                    case 's': return (Outcome.Starting, 0);
                    case 'r': return (Outcome.Refused, 0);   // always before any output
                    case 'x':
                        var end = JsonNode.Parse(frame.Text)!.AsObject();
                        if (end["crash"]?.GetValue<string>() is { } type) crash = type;
                        output.Flush();
                        return (Outcome.Ran, end["code"]!.GetValue<int>());
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException or InvalidOperationException
            or ObjectDisposedException)
        { } // worker disconnected or sent an incomplete frame
        if (!wrote) return (Outcome.Lost, 0);
        // The worker died in the middle of the command, after it printed part of the answer: the same report and exit
        // code (CrashGuard.ExitCode, 4) as a crash the launcher catches (Program.Guard), and the usage log notes it.
        crash = "WarmWorkerLost";
        var lost =
            new
            {
                error = "The warm oml worker stopped in the middle of this command.",
                hint = "This is a bug in oml. Report the command and this message; the usage log notes it as a crash. Run the command again; oml warm stop stops every worker."
            };
        if (ReferenceEquals(output, Console.Out)) TerminalOutput.PrintObject(lost);
        else output.WriteLine(JsonOutput.Serialize(lost));   // a parallel read of oml mcp: its own buffer, machine JSON
        return (Outcome.Ran, CrashGuard.ExitCode);
    }

    // This process's own stdout or stderr failing (its reader went away) is not a worker problem: it goes to the
    // launcher's guard as it would in a cold run.
    sealed class CallerOutputException(IOException inner) : Exception(inner.Message, inner);

    static void Pass(TextWriter writer, string text)
    {
        try { writer.Write(text); }
        catch (IOException e) { throw new CallerOutputException(e); }
    }

    // A worker for this slot, in the background (hidden, with no handle of this process, so a caller that reads this
    // process's output through a pipe does not wait for the worker). It runs from its own copy of oml's files.
    static void Spawn(Build build, int slot, int idleMinutes)
    {
        try
        {
            // Workers of an older build of this same oml folder can never serve a command again: they stop now
            // instead of after their idle time.
            foreach (var old in States()
                .Where(
                    s =>
                        s.Key != build.Key
                        && string.Equals(s.Source, build.BinDir, StringComparison.OrdinalIgnoreCase)))
                Ask(old, "stop");
            var launch = WarmLaunch.ChooseHere(ShadowCopy(build));
            if (launch is null) return;
            var info = new ProcessStartInfo(launch.File)
            {
                // On Unix an inherited stdout keeps pipelines open for the worker's entire idle period.
                UseShellExecute = !OperatingSystem.IsMacOS(),
                RedirectStandardInput = OperatingSystem.IsMacOS(),
                RedirectStandardOutput = OperatingSystem.IsMacOS(),
                RedirectStandardError = OperatingSystem.IsMacOS(),
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = StateDir
            };
            foreach (var a in launch.Prefix) info.ArgumentList.Add(a);
            foreach (var a in new[]
            {
                "warm",
                "serve",
                build.Key,
                slot.ToString(CultureInfo.InvariantCulture),
                idleMinutes.ToString(CultureInfo.InvariantCulture),
                build.ServiceStudio,
                build.BinDir
            }) info.ArgumentList.Add(a);
            Process.Start(info)?.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception
            or InvalidOperationException)
        { } // worker failed to start; caller runs the command itself
    }

    // bin-<key>: oml's files for this build. Copied to a new folder that is renamed into place when complete, so two
    // callers that start workers at once never see half a copy. Older copies no worker runs from are removed.
    // The folder of the copy.
    static string ShadowCopy(Build build)
    {
        Directory.CreateDirectory(StateDir);
        var dir = Path.Combine(StateDir, "bin-" + build.Key);
        if (!File.Exists(Path.Combine(dir, ".complete")))
        {
            var temp = dir + "-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            Directory.CreateDirectory(temp);
            foreach (var file in Directory.EnumerateFiles(build.BinDir)
                .Where(
                    f => Path.GetExtension(f).ToLowerInvariant() is ".exe" or ".dll" or ".json" or ".pdb" or ".omlv"))
                File.Copy(file, Path.Combine(temp, Path.GetFileName(file)));
            File.WriteAllText(Path.Combine(temp, ".complete"), build.BinDir);
            try { Directory.Move(temp, dir); }
            catch (IOException) { BestEffort.DeleteFolder(temp); }   // another caller was first
            RemoveOldCopies(build.Key);
        }
        return dir;
    }

    static void RemoveOldCopies(string key)
    {
        foreach (var old in Directory.EnumerateDirectories(StateDir, "bin-*"))
        {
            if (Path.GetFileName(old) == "bin-" + key) continue;
            var marker = Path.Combine(old, ".complete");
            // A half copy of another caller (.tmp) or a copy made in the last minutes may be about to start a worker.
            var age =
                DateTime.UtcNow
                - (File.Exists(marker) ? File.GetLastWriteTimeUtc(marker) : Directory.GetLastWriteTimeUtc(old));
            if (age < TimeSpan.FromMinutes(10)) continue;
            // The file the worker runs from is held open by it: oml.exe, or oml.dll when the copy has no exe.
            var held = Path.Combine(old, File.Exists(Path.Combine(old, "oml.exe")) ? "oml.exe" : "oml.dll");
            try
            {
                using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            }
            catch (FileNotFoundException) { } // already deleted
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }   // a worker runs from it
            BestEffort.DeleteFolder(old);
        }
    }

    internal sealed record State(
        string Key,
        int Slot,
        int Pid,
        DateTime Started,
        string ServiceStudio,
        string ServiceStudioBuild,
        string Source);

    static IEnumerable<State> States()
    {
        if (!Directory.Exists(StateDir)) yield break;
        foreach (var file in Directory.EnumerateFiles(StateDir, "*.json"))
        {
            State? state = null;
            try { state = JsonSerializer.Deserialize<State>(File.ReadAllText(file)); }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { } // unreadable or half-written state file is skipped
            if (state is null) continue;
            if (!Alive(state.Key, state.Slot)) { BestEffort.DeleteFile(file); continue; }
            yield return state;
        }
    }

    // A worker's own answer about itself (busy, commands, memory), or null when it does not answer at once.
    static JsonObject? Ask(State s, string op)
    {
        try
        {
            using var pipe =
                new NamedPipeClientStream(
                    ".", PipeName(s.Key, s.Slot), PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(1000);
            WarmFrames.Write(pipe, 'q', new JsonObject { ["op"] = op }.ToJsonString());
            return WarmFrames.Read(pipe) is { } frame && frame.Kind is 'i' or 'k'
                ? JsonNode.Parse(frame.Text) as JsonObject : null;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or JsonException
            or InvalidDataException)
        { return null; }
    }

    const string Usage = "Usage: oml warm [status] | oml warm stop [--all]";

    public static int Command(string[] rest)
    {
        if (rest.Contains("--help") || rest.Contains("-h")) { Console.WriteLine(Usage); return 0; }
        var current = Current()?.Key;
        switch (rest)
        {
            case [] or ["status"]:
                var settings = Read();
                var workers = States().OrderBy(s => s.Key, StringComparer.Ordinal).ThenBy(s => s.Slot).Select(s =>
                {
                    var info = Ask(s, "status");
                    return new
                    {
                        slot = s.Slot,
                        pid = s.Pid,
                        thisBuild = s.Key == current,
                        since = s.Started.ToString("s"),
                        serviceStudio = s.ServiceStudioBuild,
                        oml = s.Source,
                        ready = info?["ready"]?.GetValue<bool>(),
                        busy = info?["busy"]?.GetValue<bool>(),
                        commands = info?["commands"]?.GetValue<int>(),
                        idleSeconds = info?["idleSeconds"]?.GetValue<long>(),
                        memoryMb = info?["memoryMb"]?.GetValue<long>(),
                    };
                }).ToArray();
                // Why nothing can run, and the one thing to do, when no worker of this build runs and none can start.
                var mine = workers.Where(w => w.thisBuild).ToArray();
                var why = mine.Length > 0 ? null : WhyNot(settings, out _);
                var pendingNote = why is not null || !settings.On || mine.Any(w => w.ready == true)
                    ? null : PendingNote(mine.Length > 0);
                TerminalOutput.PrintObject(new
                {
                    warm = settings.On,
                    workers = settings.Workers,
                    idleMinutes = settings.IdleMinutes,
                    running = workers,
                    note = settings.On
                        ? "Model commands (inspect, describe, apply, check, ...) run in these workers; oml warm stop stops them." : "Warm workers are off here (performance.warm in .oml/oml-config.json): every command starts Service Studio itself.",
                    why = why?.Reason ?? pendingNote,
                    fix = why?.Fix,
                });
                return 0;
            case ["stop", .. var options] when options.All(o => o == "--all"):
                var all = options.Contains("--all");
                var stopped = 0;
                foreach (var s in States().Where(s => all || s.Key == current).ToList())
                {
                    Ask(s, "stop");   // it ends after the command it runs, if any
                    try
                    {
                        using var process = Process.GetProcessById(s.Pid);
                        if (!process.WaitForExit(30_000)) process.Kill();
                        process.WaitForExit(5_000);
                    }
                    catch (Exception e) when (e is ArgumentException or InvalidOperationException
                        or System.ComponentModel.Win32Exception)
                    { }
                    try
                    {
                        File.Delete(StatePath(s.Key, s.Slot));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    stopped++;
                }
                TerminalOutput.PrintObject(
                    new
                    {
                        stopped,
                        note = stopped == 0
                        ? "No warm worker ran" + (all ? "." : " for this oml build (--all: any build).") : null
                    });
                return 0;
            default:
                TerminalOutput.PrintObject(new { error = $"Unknown warm command. {Usage}" });
                return 2;
        }
    }

    // No worker runs yet and none is blocked: the first model command starts one.
    static string PendingNote(bool starting) =>
        (starting ? "A worker is starting."
            : "No worker runs yet: the first model command (inspect, batch, ...) starts one.")
        + (Probe(out _) is { } build && !SelfTestRecorded(build.ServiceStudioBuild)
            ? " It runs the self-test on this Service Studio build first, and serves from then on." : "");

    // For oml doctor: how many workers run for this build; why none can run when warm is on and blocked (with the
    // fix); null otherwise.
    internal static string? Summary()
    {
        try
        {
            var current = Current()?.Key;
            var count = States().Count(s => s.Key == current);
            if (count > 0) return $"{count} warm worker{(count == 1 ? "" : "s")} for this oml build (oml warm status).";
            var settings = Read();
            return settings.On && WhyNot(settings, out _) is { } why
                ? $"No warm worker can run: {why.Reason} {why.Fix}" : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
