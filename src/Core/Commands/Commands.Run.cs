using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Core.Visuals;
using OmlCli.Shared;
using OmlCli.Shared.Terminal;

namespace OmlCli.Core.Commands;

// `oml batch <steps.json>`: several read/change commands in one process. Service Studio's model loads once, and a
// module that a step only reads stays open for the next step (see Model.Borrow). Every step is the argument list
// of a normal `oml` command and prints through its own writer, so its JSON comes back inside the result.
public static partial class Cli
{
    // From the launcher (CoreHost): the commands that live there and need no Service Studio (`spec`, `doc`, `warn`). It
    // takes the whole step, command name first.
    internal static Func<string[], int>? LauncherRun;
    static readonly string[] LauncherCommands = ["spec", "doc", "explain-warning", "memory", "map"];
    // `oml map` in a run reads the stored map only: `build` writes it and `impact --html` writes a page.
    static readonly string[] MapReads = ["brief", "overview", "uses", "impact", "data", "api", "list"];
    // `oml memory` in a run reads only: the other subcommands write the project's memory file and need the agent to
    // decide, outside a batch.
    static readonly string[] MemoryReads = ["recall", "list", "show", "history", "handoff", "traps", "pack", "graph"];

    static readonly string[] RunAllowed =
        [
            "apply",
            "tidy",
            "architecture",
            "check",
            "describe",
            "doc",
            "explain-warning",
            "export",
            "find",
            "flow",
            "inspect",
            "map",
            "memory",
            "openapi",
            "query",
            "review",
            "spec",
            "stats",
            "test",
            "tree",
            "validate"];

    static readonly Dictionary<string, string> RunRefused = new()
    {
        ["install"] = "it replaces a module file and needs a person's confirmation",
        ["publish"] = "it changes the tenant and needs a person's confirmation",
        ["references"] = "it changes the module in Service Studio and needs a person's confirmation",
        ["pull"] = "it needs a person to approve it in Service Studio",
        ["batch"] = "batches cannot be nested",
    };

    static int? CmdRun(List<string> args)
    {
        var rest = args.Skip(1).ToList();
        var keepGoing = rest.Remove("--continue");
        if (rest.Count != 1) return null;

        var steps = ReadSteps(rest[0]);
        var timings = Timings.Enabled; // `oml batch --timings`: each step reports its own phases
        var total = Stopwatch.StartNew();
        var pretty = JsonOutput.Pretty;
        var results = new JsonArray();
        var worst = 0;
        int? stoppedAfter = null;
        var lost = 0;
        Model.ShareModules = true;
        if (!InternalEnv.Is(InternalEnv.ChainOff)) foreach (var output in ChainedOutputs(steps))
            Model.DeferOutputs.Add(output);
        try
        {
            for (var i = 0; i < steps.Count; i++)
            {
                Model.TrimShared();
                var (code, stdout, stderr, ms) =
                    RunStep(
                        timings && !LauncherCommands.Contains(steps[i][0]) && !steps[i].Contains("--timings")
                            ? [.. steps[i], "--timings"] : steps[i]);
                JsonOutput.Pretty = pretty;
                var result = new JsonObject
                {
                    ["step"] = i + 1,
                    ["args"] = new JsonArray(steps[i].Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
                    ["exitCode"] = code,
                    ["output"] = StepOutput(stdout),
                    ["ms"] = ms,
                };
                if (stderr.Trim().Length > 0) result["stderr"] = stderr.Trim();
                results.Add(result);
                worst = Math.Max(worst, code);
                // A usage or environment problem (2), or a crashed step (4): what follows may depend on it.
                if ((code is 2 or CrashExit) && !keepGoing && i < steps.Count - 1) { stoppedAfter = i + 1; break; }
            }
            Model.FlushPending();
            // A staged output the next step took from memory is no file: say so on its step. When the chain did not end
            // in a written file (the step that took it failed), the step did not save anything: its report says saved
            // false.
            var lostHeld = new bool[results.Count];
            for (var i = results.Count - 1; i >= 0; i--)
            {
                if (ApplyPaths(steps[i]) is not { Count: >= 3 } paths || FullPathOrNull(paths[^1]) is not { } made
                    || !Model.Held.Contains(made)) continue;
                var next = i + 1 < results.Count ? results[i + 1]!["output"] as JsonObject : null;
                var alive = next?["saved"]?.GetValue<bool>() == true && !lostHeld[i + 1];
                lostHeld[i] = !alive;
                if (alive)
                {
                    results[i]!["staged not written"] =
                        "the next step used it from memory; name it in another step, or turn batch.chainInMemory off, to have the file";
                    continue;
                }
                results[i]!["staged not written"] =
                    $"step {i + 2} used this module in memory and failed, so nothing was saved; rerun the batch, or turn batch.chainInMemory off to write every step's file";
                if (results[i]!["output"] is JsonObject o)
                {
                    if (o["saved"] is not null) o["saved"] = false;
                    if (o["summary"] is JsonObject s && s["saved"] is not null) s["saved"] = false;
                }
                lost++;
                worst = Math.Max(worst, 1);
            }
        }
        finally
        {
            try
            {
                Model.FlushPending();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException
                or InvalidOperationException)
            { } // an exception outside a step: write what no step took
            Model.EndSharing();
        }

        var envelope = new JsonObject { ["results"] = results, ["ms"] = total.ElapsedMilliseconds };
        if (lost > 0)
            envelope["notWritten"] =
                $"{lost} staged output(s) were not written: the step that took them in memory failed (see \"staged not written\" on those steps). Rerun the batch, or turn batch.chainInMemory off to write every step's file.";
        if (stoppedAfter is { } stopped) envelope["stoppedAfterStep"] = stopped;
        TerminalOutput.PrintNodeRaw(envelope);
        return worst;
    }

    // The positional arguments of an apply step (no flags and no flag values), or null when the step is not an apply.
    static List<string>? ApplyPaths(string[] step)
    {
        step = OutFile.Strip(SelectPath.Strip(step)); // the values of --select and --out are no path
        if (step.Length < 4 || step[0] != "apply") return null;
        var paths = new List<string>();
        for (var i = 1; i < step.Length; i++)
        {
            if (step[i] is "--describe" or "--report") i++;
            else if (!step[i].StartsWith("--", StringComparison.Ordinal)) paths.Add(step[i]);
        }
        return paths;
    }

    static string? FullPathOrNull(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    // Staged outputs that only the next step reads: `apply A spec1 B` followed by `apply B spec2 C`, with B named
    // nowhere else. Those are not written between the two steps (Model.Hold); the last output of a chain, and any
    // output another step names, is written as always. A step that is not a plain staged apply (in place, or with a
    // missing spec) ends a chain.
    static HashSet<string> ChainedOutputs(List<string[]> steps)
    {
        var chained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i + 1 < steps.Count; i++)
        {
            if (ApplyPaths(steps[i]) is not { Count: >= 3 } first
                || ApplyPaths(steps[i + 1]) is not { Count: >= 3 } next) continue;
            if (first[^1].EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                || first[^1].EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase)) continue;
            if (next[^1].EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                || next[^1].EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase)) continue;
            if (FullPathOrNull(first[^1]) is not { } output || FullPathOrNull(next[0]) != output) continue;
            // Named exactly twice in the whole run: as this step's output and as the next step's source.
            if (steps.Sum(s => s.Skip(1).Count(a => FullPathOrNull(a) == output)) == 2) chained.Add(output);
        }
        return chained;
    }

    // {"steps": [["inspect","App.oml"], ...]} from a file, or from stdin with "-".
    static List<string[]> ReadSteps(string source)
    {
        string text;
        // A pipe is UTF-8 (a byte order mark wins), not the console code page: Git Bash and pwsh 7 send UTF-8.
        try
        {
            text =
                source != "-" ? File.ReadAllText(source) : Console.IsInputRedirected
                ? new StreamReader(Console.OpenStandardInput(), Encoding.UTF8).ReadToEnd() : Console.In.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new CliError($"Cannot read the steps: {e.Message}", 2); }

        JsonNode? document;
        try
        {
            document =
                JsonNode.Parse(
                    text,
                    null,
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException e) { throw new CliError($"Invalid steps JSON: {e.Message}", 2); }
        if (JsonOutput.UnpairedSurrogatePath(document) is { } bad)
            throw new CliError($"Invalid steps JSON at {bad}: {JsonOutput.UnpairedSurrogate}", 2);

        if ((document as JsonObject)?["steps"] is not JsonArray array || array.Count == 0)
            throw new CliError(
                "The steps file must be {\"steps\": [[\"inspect\", \"App.oml\"], ...]}: a non-empty list of commands.",
                2);
        var steps = new List<string[]>();
        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is JsonArray step && step.Count > 0
                && step.All(a => a is JsonValue v && v.TryGetValue<string>(out _)))
                steps.Add(CliUsage.Normalize(step.Select(a => a!.GetValue<string>()).ToArray())); // a step may use an old command name
            else
                throw new CliError(
                    $"Step {i + 1} must be a non-empty list of strings: the arguments of an oml command, such as [\"describe\", \"App.oml\", \"Order\"].",
                    2);
        }
        return steps;
    }

    // oml's crash exit code (CrashGuard.ExitCode in the launcher, which Core does not reference).
    internal const int CrashExit = 4;

    // oml crash-test --step (tests/crash-check.ps1): a step whose command throws, reported as oml batch reports it.
    internal static (int Code, string Output) CrashedStep(Exception thrown)
    {
        var (code, stdout, _, _) = RunStep(["crash-test"], _ => throw thrown);
        return (code, stdout.Trim());
    }

    // One step with its own stdout and stderr writers. A step cannot take the run down: an exception becomes the step's
    // result with the launcher's rule (Program.Guard): 2 for a path or argument problem and for a system module Service
    // Studio's model refuses, CrashExit (4) for anything else, so a crashed step never reads as findings or a usage
    // error.
    static (int code, string stdout, string stderr, long ms) RunStep(string[] step, Func<string[], int>? command = null)
    {
        step = CliUsage.Normalize(step);
        // A step may carry its own --select <path>: the step runs without it and its output is selected (SelectPath).
        var logged = step;
        string? select = null;
        OutRequest? saveTo = null;   // --out <file>: the output is saved and a summary is the step's output (OutFile)
        if (SelectPath.Has(step) || OutFile.Wants(step))
        {
            try { step = OutFile.Take(SelectPath.Take(step, out select), out saveTo); }
            catch (SelectError e)
            {
                step = logged = [.. logged.Where(a => a != SelectPath.Option && a != OutFile.Option)];
                var message = e.Message;
                command = _ => { Emit(new { error = message }); return 2; };
            }
        }
        var (output, error) = (new StringWriter(), new StringWriter());
        var (previousOut, previousError) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(error);
        var previousRun = TerminalOutput.InRun;
        TerminalOutput.InRun = true; // a step's output is part of the run's JSON envelope
        var watch = Stopwatch.StartNew();
        int code;
        try { code = (command ?? RunStepCommand)(step); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            while (e is System.Reflection.TargetInvocationException { InnerException: { } inner }) e = inner;
            if (e.Message.Contains("System modules cannot be loaded", StringComparison.OrdinalIgnoreCase))
            {
                Emit(
                    new
                    {
                        error = e
                        .Message,
                        hint = "This is an OutSystems system module: Service Studio's model does not load it outside Service Studio, so oml cannot read it (not a bug in oml). Read what your own module uses from it instead: oml inspect <your module.oml> --only references; or open it in Service Studio."
                    });
                code = 2;
            }
            else
            {
                var path = CliUsage.PathProblem(e);
                Emit(
                    new
                    {
                        error = $"{e.GetType().Name}: {e.Message}",
                        hint = path
                        ? "Check the path and the arguments of the step (oml <command> --help)."
                        : "This is a bug in oml (the step crashed). Report the step and this message."
                    });
                code = path ? 2 : CrashExit;
            }
        }
        finally
        {
            watch.Stop();
            TerminalOutput.InRun = previousRun;
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
        var (stdout, stderr) = (output.ToString(), error.ToString());
        if (select is not null) (code, stdout) = SelectPath.Apply(select, code, stdout);
        if (saveTo is not null) (code, stdout) = OutFile.Finish(saveTo, code, stdout);
        if (command is null)
            UsageLog.Record(
                logged,
                code,
                watch.ElapsedMilliseconds,
                Encoding.UTF8.GetByteCount(stdout),
                stdout,
                stderr,
                inRun: true);
        return (code, stdout, stderr, watch.ElapsedMilliseconds);
    }

    // `oml dashboard`: one read command with its own output, called from the launcher's single command thread.
    // Modules it only reads stay open for the next call, as in a run. Not logged: these are a person's clicks, not
    // agent turns. The launcher allows only read commands; this refusal is the second lock on the same door.
    static readonly string[] DashboardAllowed =
        ["describe",
        "find",
        "flow",
        "image",
        "inspect",
        "openapi",
        "architecture",
        "check",
        "studio",
        "pull",
        "version",
        "review",
            "tree",
            "validate",
            "test bdd",
            "app list",
            "app extract",
            "extension inspect",
            "templates",
            "translations export"];
    // A command with subcommands is allowed per subcommand: `app list` yes, `app pack` no; `test bdd` only.
    static bool DashboardAllows(string[] s) => s[0] is "app" or "extension" or "translations" or "test"
        ? s.Length > 1 && DashboardAllowed.Contains(s[0] + " " + s[1])
        : DashboardAllowed.Contains(s[0]);

    public static (int Code, string Stdout, string Stderr) Capture(string serviceStudioDir, string[] step)
    {
        // A self-test past its limit may still hold the model: refuse before anything touches it.
        if (SelfTest.Abandoned is { } stopped) return (2, JsonOutput.Serialize(new { error = stopped }), "");
        Model.ServiceStudioDir = serviceStudioDir;
        Model.ShareModules = true;
        Model.TrimShared();
        SelfTest.KeepProcess = true;
        var (code, stdout, stderr, _) = RunStep(step, s =>
            !DashboardAllows(s) ? Refuse($"'{s[0]}' is not available in the dashboard.")
            : s[0] == "image" ? ImageAssets.Run(s[1..])
            : Run(serviceStudioDir, s));
        return (code, stdout, stderr);
    }

    // `oml mcp`: called before each Core command of the server, in its one command thread. Modules a command only reads
    // stay open for the next call (Model.Borrow: keyed by full path, write time and length, so a changed file loads
    // again), output is always JSON, and a self-test past its limit fails the call instead of ending the server.
    // Returns the reason to refuse the call when such a self-test may still hold the model.
    public static string? Serve()
    {
        SelfTest.KeepProcess = true;
        SelfTest.Server = "mcp";
        TerminalOutput.InRun = true;
        if (SelfTest.Abandoned is { } stopped) return stopped;
        Model.ShareModules = true;
        Model.TrimShared();
        return null;
    }

    // `oml dashboard`: the launcher refuses its own commands too once this is set, because the late self-test
    // thread may still write to Console.Out while a launcher command has it captured.
    public static string? SelfTestAbandoned() => SelfTest.Abandoned;

    static int RunStepCommand(string[] step)
    {
        var command = step[0];
        if (RunRefused.TryGetValue(command, out var reason))
            return Refuse($"'{command}' is not allowed inside 'oml batch': {reason}. Run it as its own command.");
        if (!RunAllowed.Contains(command))
            return Refuse(
                $"'{command}' is not supported inside 'oml batch'. Use one of: {string.Join(", ", RunAllowed)}.");
        if (command == "query" && step.Contains("--live"))
            return Refuse(
                "'query --live' is not allowed inside 'oml batch': it reaches Service Studio. Run it as its own command, or drop --live to query the .oml file.");
        if (command == "memory" && (step.Length < 2 || !MemoryReads.Contains(step[1])))
            return Refuse(
                $"'memory {(step.Length > 1 ? step[1] : "")}' is not allowed inside 'oml batch': a run may only read memory ({string.Join(", ", MemoryReads)}). Run it as its own command.");
        if (command == "map" && (step.Length < 2 || !MapReads.Contains(step[1])))
            return Refuse(
                $"'map {(step.Length > 1 ? step[1] : "")}' is not allowed inside 'oml batch': a run may only read the map ({string.Join(", ", MapReads)}). Run it as its own command.");
        if (command == "map" && step.Contains("--html"))
            return Refuse(
                "'map impact --html' is not allowed inside 'oml batch': it writes a page. Run it as its own command, or drop --html to get the answer as JSON.");
        if (LauncherCommands.Contains(command))
        {
            if (step.Contains("--timings")) return Refuse($"--timings is not available for {command}.");
            if (LauncherRun is null)
                return Refuse($"'{command}' is not available here: the launcher did not provide it.");
            JsonOutput.Pretty = step.Contains("--pretty");
            return LauncherRun(step.Where(a => a != "--pretty").ToArray());
        }
        return Run(Model.ServiceStudioDir, step);
    }

    static int Refuse(string message)
    {
        Emit(new { error = message });
        return 2;
    }

    // The command's own JSON where it printed JSON, else its text; null when it printed nothing.
    static JsonNode? StepOutput(string stdout)
    {
        var text = stdout.Trim();
        if (text.Length == 0) return null;
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return JsonValue.Create(text); }
    }
}
