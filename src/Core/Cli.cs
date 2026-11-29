using OutSystems.Model;

namespace OmlCli;

// Usage text, argument helpers, Emit, error handling and the dispatch table. Each command group's handlers live in
// Commands.Read.cs, Commands.Change.cs, Commands.Studio.cs and Commands.Assets.cs.
public static partial class Cli
{
    const string Usage = CliUsage.Text;

    // A handler returns null when the arguments do not fit its command; Run then prints the usage and exits 2.
    delegate int? Handler(List<string> args);

    static readonly Dictionary<string, Handler> Dispatch = new()
    {
        // Commands.Read.cs
        ["version"] = CmdVersion, ["selftest"] = CmdSelfTest, ["model-types"] = CmdApi, ["widget-types"] = CmdWidgets, ["model-coverage"] = ModelCoverage.Run,
        ["find"] = CmdFind, ["inspect"] = CmdInspect, ["describe"] = CmdDescribe, ["export"] = CmdExport, ["query"] = ModelQuery.Run,["tree"] = CmdTree, ["flow"] = CmdFlow, ["map"] = CmdMap,
        ["stats"] = CmdCensus, ["validate"] = CmdValidate, ["openapi"] = CmdOpenApi,
        ["header"] = CmdMeta, ["expression"] = CmdExpr,
        ["architecture"] = CmdArchitecture, ["architecture-render"] = CmdArchitectureRender, ["check"] = CmdCheck, ["review"] = CmdReview,
        ["test"] = CmdTest,
        // Commands.Change.cs
        ["new"] = CmdNew, ["apply"] = CmdApply, ["tidy"] = CmdTidy, ["install"] = CmdInstall,
        // Commands.Run.cs
        ["batch"] = CmdRun,
        // Commands.Studio.cs
        ["studio"] = CmdStudio, ["pull"] = CmdPull, ["publish"] = CmdPublish, ["references"] = CmdReferences,
        // Commands.Assets.cs
        ["app"] = CmdApp, ["extension"] = CmdExtension, ["templates"] = CmdTemplates, ["translations"] = CmdTranslations,
    };

    // Set by the launcher when it loads Core (Program.LoadCore): the project's commands.* gate (ProjectConfig.Gate), the
    // refusal as JSON or null. Core runs install, publish, references, pull and studio, and every way into Core (the
    // CLI, oml batch, oml mcp, a warm worker, the dashboard) passes Run, so a turned-off command never runs here.
    public static Func<string[], string?>? Gate;

    public static int Run(string serviceStudioDir, string[] argv)
    {
        Model.ServiceStudioDir = serviceStudioDir;
        JsonOutput.Pretty = argv.Contains("--pretty");
        Timings.Start(argv.Contains("--timings"));
        var args = CliUsage.Normalize(argv.Where(a => a is not ("--pretty" or "--timings")).ToArray()).ToList(); // an old name (census, run, ...) becomes the new one here
        if (TerminalOutput.ForceJsonFlag(args.ToArray())) { TerminalOutput.ForceJson = true; args = TerminalOutput.StripJson(args.ToArray()).ToList(); }
        try
        {
            var command = args.FirstOrDefault();
            TerminalOutput.Command = command;
            if (CliUsage.IsHelp(args.ToArray())) { TerminalOutput.PrintHelp(CliUsage.HelpText(args.ToArray()), null); return 0; }
            if (args.Contains("--help") || args.Contains("-h")) { TerminalOutput.PrintHelp(CliUsage.For(command), command); return 0; }
            if (Gate?.Invoke(args.ToArray()) is { } refused) { Console.WriteLine(TerminalOutput.Render(refused)); return 2; }
            if (command is "new" or "inspect" or "stats" or "validate" or "apply" or "tidy" or "install")
                Timings.Measure("selfTestCheck", SelfTest.EnsurePassed);
            if (command is null || !Dispatch.TryGetValue(command, out var handler)) { Console.Error.WriteLine(Usage); return 2; }
            if (handler(args) is { } code) return code;
            // Missing arguments or an unknown option: that command's lines, not the whole usage.
            Console.Error.WriteLine(CliUsage.For(command));
            return 2;
        }
        catch (ModelError e) { Emit(new { error = e.Message }); return 2; }
        catch (CliError e)
        {
            Emit(new { error = e.Message });
            return e.ExitCode;
        }
    }

    // `oml doctor --selftest`: the same self-test as `oml doctor --selftest --show`, returned as JSON and not printed.
    public static string SelfTestReport(string serviceStudioDir)
    {
        Model.ServiceStudioDir = serviceStudioDir;
        return JsonOutput.Serialize(SelfTest.Run().report);
    }

    public static int Emit(object value)
    {
        var text = Timings.Measure("json", () => JsonOutput.Serialize(value));
        // --timings: added to the report object; output of another shape (a list) keeps its shape, and they go to stderr.
        if (Timings.Enabled)
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(text) is System.Text.Json.Nodes.JsonObject report)
            {
                report["timings"] = Timings.Report();
                text = JsonOutput.Write(report);
            }
            else Console.Error.WriteLine(JsonOutput.Write(new System.Text.Json.Nodes.JsonObject { ["timings"] = Timings.Report() }));
        }
        Console.WriteLine(TerminalOutput.Render(text));
        return 0;
    }

    static string? Opt(List<string> args, string name)
    {
        var i = args.IndexOf(name);
        return i >= 0 && i + 1 < args.Count ? args[i + 1] : null;
    }

    // For commands that only read the module: an `oml batch` may keep it open for the next command (see Model.Borrow).
    static Borrowed Open(string path) => Model.Borrow(Path.GetFullPath(path));
}
