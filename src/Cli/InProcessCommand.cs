using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Afk;
using OmlCli.Docs;
using OmlCli.Evolve;
using OmlCli.Map;
using OmlCli.Memory;
using OmlCli.Project;
using OmlCli.Shared.Terminal;
using OmlCli.Specs;
using OmlCli.Studio;
using OmlCli.Upskill;

namespace OmlCli.Cli;

// One oml command run in this process with its output collected and read back as JSON: a dashboard click (Dashboard.Oml
// queues it on the dashboard's command thread) and an Explorer entry (oml menu explorer run). Only what
// CommandTable.DashboardRules allows runs here; Core loads once per process and modules a command only reads stay open
// for the next one.
static class InProcessCommand
{
    internal sealed record Result(int Code, JsonNode? Output, string Stderr, string Cli);

    static ICoreEntry? core;   // once a command has gone to Core

    internal static Result Execute(string[] args)
    {
        args = CliUsage.Normalize(args);
        // After a self-test past its limit (Core), every command is refused with its message; see
        // Cli.SelfTestAbandoned.
        if (core?.SelfTestAbandoned is { } stopped)
            return new Result(2, new JsonObject { ["error"] = stopped }, "", CliText(args));
        var rule = CommandTable.DashboardRuleOf(args);
        if (rule is null || rule.Refusal is not null)
            return new Result(
                2,
                new JsonObject { ["error"] = rule?.Refusal ?? $"'{args[0]}' is not available in the dashboard." },
                "",
                CliText(args));
        int code;
        string stdout, stderr;
        if (rule.Launcher) (code, stdout, stderr) = ConsoleCapture.Run(() => RunLauncher(args));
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

    // A command of the launcher that DashboardRules allows (Launcher), with compact JSON.
    static int RunLauncher(string[] args)
    {
        JsonOutput.Pretty = false;
        var rest = args[1..];
        return args[0] switch
        {
            "doctor" => Doctor.Run(rest),
            "spec" => SpecCommand.Run(rest),
            "doc" => DocCommand.Run(rest),
            "font" => FontAssets.Run(rest),
            "learn" => EvolveCommand.Run(rest),
            "upskill" => UpskillCommand.Run(rest),
            "afk" => AfkCommand.Run(rest),
            "config" => ProjectConfig.Run(rest),
            "map" => MapCommand.Run(rest),
            "memory" => MemoryCommand.Run(rest),
            "studio" => StudioBridge.Run(rest),
            "prove" => ProveCommand.Run(rest),
            "gain" => SavingsReport.Run(rest),
            "watch" => RunWatch(rest),
            _ => UsageLog.Summary(rest),
        };
    }

    // oml watch reviews and checks through Core: here that is this process's own Core (CoreRun).
    static int RunWatch(string[] args)
    {
        StudioBridge.CoreRunner = CoreRun;
        try { return StudioBridge.Watch(args); }
        finally { StudioBridge.CoreRunner = Program.RunCore; }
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
}
