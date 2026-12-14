using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using OmlCli.Cli;
using Result = OmlCli.Cli.InProcessCommand.Result;

namespace OmlCli;

static partial class Dashboard
{
    // Every command runs on this one thread, one at a time: they share Console.Out, and Service Studio's model is not
    // meant for parallel use. Long commands make the next ones wait; the page shows them as running.
    static readonly BlockingCollection<Action> Queue = new();

    static void Worker()
    {
        foreach (var work in Queue.GetConsumingEnumerable()) work();
    }

    // The only way the dashboard runs oml (InProcessCommand, which runs only what CommandTable.DashboardRules allows).
    // The arguments are built by DashboardApi.cs, never taken from the page as they are.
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
            try { done.SetResult(InProcessCommand.Execute(args)); }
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

    // The same command as a person would type it, so the page can teach the CLI.
    internal static string CliText(IEnumerable<string> args) => InProcessCommand.CliText(args);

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
