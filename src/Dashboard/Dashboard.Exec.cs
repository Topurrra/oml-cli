using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Afk;
using OmlCli.Cli;
using OmlCli.Docs;
using OmlCli.Evolve;
using OmlCli.Map;
using OmlCli.Memory;
using OmlCli.Project;
using OmlCli.Shared.Terminal;
using OmlCli.Specs;
using OmlCli.Studio;
using OmlCli.Upskill;

namespace OmlCli;

static partial class Dashboard
{
    // Every command runs on this one thread, one at a time: they share Console.Out, and Service Studio's model is not
    // meant for parallel use. Long commands make the next ones wait; the page shows them as running.
    static readonly BlockingCollection<Action> Queue = new();
    static ICoreEntry? core;   // once a command has gone to Core

    static void Worker()
    {
        foreach (var work in Queue.GetConsumingEnumerable()) work();
    }

    internal sealed record Result(int Code, JsonNode? Output, string Stderr, string Cli);

    static readonly string[] LauncherCommands =
        [
            "doctor",
            "spec",
            "doc",
            "explain-warning",
            "font",
            "log",
            "learn",
            "upskill",
            "afk",
            "config",
            "map",
            "watch",
            "memory"];

    // The only way the dashboard runs oml. The arguments are built by DashboardApi.cs, never taken from the page as
    // they are.
    internal static Task<Result> Oml(params string[] args)
    {
        var done = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue.Add(() =>
        {
            // Temporary upload and output folders mean nothing to a person: only their last part is shown.
            var temp = Path.GetTempPath();
            running =
                Tuple.Create(
                    CliText(
                        args.Select(
                            a => a.StartsWith(temp, StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(a) : a)),
                    DateTime.UtcNow);
            try { done.SetResult(Execute(args)); }
            catch (Exception thrown)
            {
                // The launcher's rule (Program.Guard): 2 for a path problem (CliUsage.PathProblem) or a system module
                // Service Studio refuses, each with its next step; anything else is an oml bug, 4 (CrashGuard.ExitCode)
                // with the bug hint.
                var e = thrown;
                while (e is TargetInvocationException { InnerException: { } inner }) e = inner;
                var system = Program.IsSystemModuleRefusal(e) || Program.IsProtectedModuleRefusal(e);
                var path = !system && CliUsage.PathProblem(e);
                var failure = new JsonObject
                {
                    ["error"] = system || path ? e.Message : $"{e.GetType().Name}: {e.Message}",
                    ["hint"] =
                        system ? Program.RefusalHint(e) : path
                        ? "Check the path and the arguments of the command (oml <command> --help)."
                        : "This is a bug in oml. Report the command and this message.",
                };
                done.SetResult(new Result(system || path ? 2 : CrashGuard.ExitCode, failure, "", CliText(args)));
            }
            finally { running = null; }
        });
        return done.Task;
    }

    // What the worker runs now, so a page that waits can say what it waits for.
    static volatile Tuple<string, DateTime>? running;

    static Reply QueueState()
    {
        var r = running;
        return new(200, new JsonObject
        {
            ["running"] = r?.Item1,
            ["seconds"] = r is null ? 0 : (int)(DateTime.UtcNow - r.Item2).TotalSeconds,
            ["waiting"] = Queue.Count,
        });
    }

    // Also `oml menu explorer run`, which runs one command the same way outside the dashboard.
    internal static Result Execute(string[] args)
    {
        args = CliUsage.Normalize(args);
        string stdout, stderr;
        int code;
        // After a self-test past its limit (Core), every command is refused with its message; see
        // Cli.SelfTestAbandoned.
        if (core?.SelfTestAbandoned is { } stopped)
            return new Result(2, new JsonObject { ["error"] = stopped }, "", CliText(args));
        // oml studio's reads (applications, api, changes) and status (the Home page's canary check) run in the
        // launcher, as on the command line (CommandTable: StudioBridge); bare oml studio and its other forms go to
        // Core.
        var studioRead = args[0] == "studio" && args.Length > 1 && args[1] is "apps" or "api" or "changes" or "status";
        if (LauncherCommands.Contains(args[0]) || studioRead)
        {
            var (previousOut, previousError) = (Console.Out, Console.Error);
            var (output, error) = (new StringWriter(), new StringWriter());
            Console.SetOut(output);
            Console.SetError(error);
            var previousRun = TerminalOutput.InRun;
            TerminalOutput.InRun = true; // captured launcher output is machine JSON, never the human view
            try
            {
                JsonOutput.Pretty = false;
                var rest = args[1..];
                code = args[0] switch
                {
                    "doctor" => Doctor.Run(rest),
                    "spec" => SpecCommand.Run(rest),
                    "doc" => DocCommand.Run(rest),
                    "explain-warning" => DocCommand.Warn(rest),
                    "font" => FontAssets.Run(rest),
                    "learn" when EvolveCommand.ReadSubcommands.Contains(args[1]) => EvolveCommand.Run(rest),
                    "learn" => Refuse("The dashboard only reads: run oml learn accept, reject and undo yourself."),
                    "upskill" => UpskillCommand.Run(rest),
                    "afk" when AfkCommand.ReadSubcommands.Contains(args[1]) => AfkCommand.Run(rest),
                    "afk" => Refuse(
                        "The dashboard only reads: run oml afk plan, idea, verify and report yourself, at the end of a session."),
                    "config" => ProjectConfig.Run(rest),
                    // The map's queries only read the stored map; the Impact page builds one in a child oml
                    // (DashboardAgents.cs).
                    "map" when rest.Length > 0
                        && rest[0] == "build" => Refuse("The dashboard builds the map from the Impact page only."),
                    "map" => MapCommand.Run(rest),
                    // The memory page lists the store itself (DashboardAgents.cs); only add and retract come here, on a
                    // person's edit.
                    "memory" when rest.Length > 0 && rest[0] is "add" or "retract" => MemoryCommand.Run(rest),
                    "memory" => Refuse(
                        "The dashboard edits memory only by adding a record that supersedes one, or by retracting one."),
                    "studio" => StudioBridge.Run(rest),
                    "watch" => RunWatch(rest),
                    _ => UsageLog.Summary(rest),
                };
            }
            finally
            {
                TerminalOutput.InRun = previousRun;
                Console.SetOut(previousOut);
                Console.SetError(previousError);
            }
            (stdout, stderr) = (output.ToString(), error.ToString());
        }
        else
        {
            var ss = Locations.ServiceStudio;
            if (Program.CoreProblem(ss) is { } problem)
                return new Result(2, new JsonObject { ["error"] = problem }, "", CliText(args));
            core ??= Program.LoadCore(ss);
            (code, stdout, stderr) = core.Capture(ss, args);
        }
        JsonNode? parsed;
        var text = stdout.Trim();
        try { parsed = text.Length == 0 ? null : JsonNode.Parse(text); }
        catch (JsonException) { parsed = JsonValue.Create(text); }
        return new Result(code, parsed, stderr.Trim(), CliText(args));
    }

    // oml watch reviews and checks through Core: here that is the dashboard's own Core (CoreRun).
    static int RunWatch(string[] args)
    {
        StudioBridge.CoreRunner = CoreRun;
        try { return StudioBridge.Watch(args); }
        finally { StudioBridge.CoreRunner = Program.RunCore; }
    }

    static int Refuse(string error)
    {
        TerminalOutput.PrintObject(new { error });
        return 2;
    }

    // One Core command from a launcher command (oml watch's reviews and checks): its output goes to the launcher's
    // captured Console.
    static int CoreRun(string[] args)
    {
        var ss = Locations.ServiceStudio;
        if (Program.CoreProblem(ss) is { } problem) { Console.Error.WriteLine(problem); return 2; }
        core ??= Program.LoadCore(ss);
        var (code, stdout, stderr) = core.Capture(ss, args);
        Console.Out.Write(stdout);
        Console.Error.Write(stderr);
        return code;
    }

    // The same command as a person would type it, so the page can teach the CLI.
    internal static string CliText(IEnumerable<string> args) =>
        "oml " + string.Join(
            " ",
            args.Select(
                a =>
                    a.Length == 0 || a.Any(c => char.IsWhiteSpace(c) || c is '"' or '&' or '|' or '<' or '>')
                    ? "\"" + a.Replace("\"", "\\\"") + "\"" : a));

    // Outputs that a person keeps (pulled modules, OpenAPI files, architecture pages): one new folder per action, so
    // nothing is ever overwritten.
    internal static string WorkRoot => Locations.DashboardWork;

    internal static string NewWorkFolder(string kind)
    {
        var folder =
            Path.Combine(
                WorkRoot,
                kind,
                DateTime.Now.ToString(
                    "yyyyMMdd-HHmmss",
                    System.Globalization.CultureInfo.InvariantCulture) + "-" + Convert.ToHexString(
                        RandomNumberGenerator.GetBytes(2)).ToLowerInvariant());
        Directory.CreateDirectory(folder);
        return folder;
    }

    internal static void RequestStop() => Stopping.Set();
}
