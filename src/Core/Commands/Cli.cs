using OmlCli.Core.Inspection;
using OmlCli.Shared;
using OmlCli.Shared.Terminal;
using OutSystems.Model;

namespace OmlCli.Core.Commands;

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
        ["version"] = CmdVersion,
        ["doctor"] = CmdDoctor,
        ["crash-test"] = CrashTest.Run,
        ["spec"] = CmdSpec,
        ["model-coverage"] = ModelCoverage.Run,
        ["find"] = CmdFind,
        ["inspect"] = CmdInspect,
        ["describe"] = CmdDescribe,
        ["export"] = CmdExport,
        ["query"] = ModelQuery.Run,
        ["tree"] = CmdTree,
        ["flow"] = CmdFlow,
        ["map"] = CmdMap,
        ["validate"] = CmdValidate,
        ["openapi"] = CmdOpenApi,
        ["architecture"] = CmdArchitecture,
        ["architecture-render"] = CmdArchitectureRender,
        ["check"] = CmdCheck,
        ["db-audit"] = CmdDbAudit,
        ["docs-site"] = CmdDocsSite,
        ["review"] = CmdReview,
        ["test"] = CmdTest,
        // Hidden maintainer command: the read store (ReadStoreBuild): build, status, verify against live reading.
        ["store"] = args => ReadStoreBuild.Run(args),
        // Hidden maintainer check (tests/platform-guard-check.ps1): Service Studio's own ownership predicates, read
        // here; they exist only in Service Studio's load context, so no unit test can reach them.
        // Commands.Change.cs
        ["new"] = CmdNew,
        ["apply"] = CmdApply,
        ["tidy"] = CmdTidy,
        ["install"] = CmdInstall,
        // Commands.Run.cs
        ["batch"] = CmdRun,
        // Commands.Studio.cs
        ["studio"] = CmdStudio,
        ["pull"] = CmdPull,
        ["publish"] = CmdPublish,
        ["references"] = CmdReferences,
        // Commands.Assets.cs
        ["app"] = CmdApp,
        ["extension"] = CmdExtension,
        ["translations"] = CmdTranslations,
    };

    static int? CmdSpec(List<string> args) => args.Count > 1 ? args[1] switch
    {
        "model-types" => CmdApi([args[0], .. args.Skip(2)]),
        "widget-types" => CmdWidgets([args[0], .. args.Skip(2)]),
        "expr" => CmdExpr([args[0], .. args.Skip(2)]) ?? SubUsage(args),
        _ => null,
    } : null;

    static int SubUsage(List<string> args)
    {
        Console.Error.WriteLine(CliUsage.ForLine(CliUsage.For(args[0]), args));
        return 2;
    }

    static int? CmdDoctor(List<string> args) =>
        args.Contains("--selftest") && args.Contains("--show")
            ? CmdSelfTest(args.Where(a => a is not ("--selftest" or "--show")).ToList())
            : null;

    // From the launcher (CoreHost, through CoreEntry.Connect): the project's commands.* gate (ProjectConfig.Gate), the
    // refusal as JSON or null. Core runs install, publish, references, pull and studio, and every way into Core (the
    // CLI, oml batch, oml mcp, a warm worker, the dashboard) passes Run, so a turned-off command never runs here. A
    // Core that was never connected has no gate and runs nothing (Run): it fails closed.
    internal static Func<string[], string?>? Gate;

    internal const string NotConnected =
        "{\"error\":\"This oml engine (OmlCli.Core) was loaded without oml's launcher, so it cannot ask the project's commands.* switches and runs nothing.\",\"next\":\"Run the command with oml.exe.\"}";

    // From the launcher with Gate: Isolate(true) makes the launcher read no project profile (every setting its
    // default), Isolate(false) gives the profile back. The self-test runs isolated (SelfTest.Run).
    internal static Action<bool>? Isolate;

    // An unknown command: a short answer with the closest command names, not the whole usage (about 4,400 tokens).
    // Several oml commands in one line (a shell such as cmd.exe that does not split on ';' passes them all to the
    // first oml) get the line to run instead.
    static int Unknown(List<string> args)
    {
        var parts = new List<List<string>> { new() };
        for (var i = 0; i < args.Count; i++)
        {
            var word = args[i];
            var ends = word.EndsWith(';') || word is "&&" or "||" or ";";
            var token = word.TrimEnd(';');
            if (token.Length > 0 && word is not ("&&" or "||")) parts[^1].Add(token);
            if (ends && i + 1 < args.Count && args[i + 1].Equals("oml", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add([]);
                i++;
            }
        }
        if (parts.Count > 1 && parts.All(p => p.Count > 0))
        {
            var commands =
                parts.Select(p => "oml " + string.Join(' ', p.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a)))
                    .ToList();
            Emit(
                new { error = $"These are {commands.Count} oml commands in one line, and this shell gave them all to one oml (it does not split on ';'). Run each on its own, or join them with & in cmd.exe (; in PowerShell and bash), or put several in one oml code program.", commands, next = string.Join(" & ", commands) });
            return 2;
        }
        var names =
            System.Text.RegularExpressions.Regex.Matches(CliUsage.Text, @"(?m)^oml ([a-z][a-z-]*)")
                .Select(m => m.Groups[1].Value).Distinct().ToList();
        var typed = args[0].ToLowerInvariant();
        var closest =
            names.Select(n => (n, d: Distance(typed, n)))
                .Where(
                    x =>
                        x.d <= Math.Max(2, typed.Length / 3) || x.n.StartsWith(typed, StringComparison.Ordinal)
                        || typed.StartsWith(x.n, StringComparison.Ordinal))
            .OrderBy(x => x.d).Take(3).Select(x => x.n).ToList();
        Emit(
            new
            {
                error = $"Unknown command '{args[0]}'.",
                closest = closest.Count > 0 ? closest
                : null,
                next = closest.Count > 0
                ? $"oml {closest[0]} --help shows its usage; oml --help lists every command."
                : "oml --help lists every command."
            });
        return 2;
    }

    internal static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                d[i, j] =
                    Math.Min(
                        Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }

    public static int Run(string serviceStudioDir, string[] argv)
    {
        if (Gate is null)
        {
            Console.WriteLine(TerminalOutput.Render(NotConnected));
            return 2;
        }
        Model.ServiceStudioDir = serviceStudioDir;
        JsonOutput.Pretty = argv.Contains("--pretty");
        Timings.Start(argv.Contains("--timings"));
        var args = CliUsage.Normalize(argv.Where(a => a is not ("--pretty" or "--timings")).ToArray()).ToList();
        if (TerminalOutput.ForceJsonFlag(args.ToArray()))
        {
            TerminalOutput.ForceJson = true;
            args = TerminalOutput.StripJson(args.ToArray()).ToList();
        }
        args = TerminalOutput.TakeHuman(args.ToArray()).ToList();
        args = TerminalOutput.TakeDebug(args.ToArray()).ToList();
        args = TerminalOutput.TakeSelfTestLimit(args.ToArray(), out var selfTestLimit).ToList();
        if (selfTestLimit > 0) SelfTest.LimitSeconds = selfTestLimit;
        args = TerminalOutput.TakeTestRefuseLoad(args.ToArray(), out var refuseLoad).ToList();
        if (refuseLoad is not null) Model.RefuseLoadsContaining = refuseLoad;
        args = Prompt.TakeAsk(args.ToArray()).ToList();
        try
        {
            var command = args.FirstOrDefault();
            TerminalOutput.Command = command;
            if (CliUsage.IsHelp(args.ToArray()))
            {
                TerminalOutput.PrintHelp(CliUsage.HelpText(args.ToArray()), null);
                return 0;
            }
            if (CliUsage.AsksHelp(args))
            {
                TerminalOutput.PrintHelp(CliUsage.ForLine(CliUsage.For(command), args), command);
                return 0;
            }   // the launcher's gate relies on this (CommandTable.OnlyHelp)
            if (Gate(args.ToArray()) is { } refused)
            {
                Console.WriteLine(TerminalOutput.Render(refused));
                return 2;
            }
            if (command is "new" or "inspect" or "validate" or "apply" or "tidy" or "install")
                Timings.Measure("selfTestCheck", SelfTest.EnsurePassed);
            if (command is null) { Console.Error.WriteLine(Usage); return 2; }
            if (!Dispatch.TryGetValue(command, out var handler)) return Unknown(args);
            // An option the command's usage does not list is refused before anything runs: a parser that takes any word
            // as a file or a name (oml new --bogus made a file called --bogus) must never read it as one.
            // Only for the commands that take any word as a file or a name: other commands take options their usage
            // does not list (check --flat) or word an unknown one by the form they read (find), so they answer
            // themselves.
            if (command is "new" or "validate" or "openapi" or "doctor" or "batch" or "publish" or "pull"
                or "references" && CliUsage.UnknownOptionIn(args.ToArray()) is { } early)
            {
                Emit(new { error = CliUsage.UnknownOption(args.ToArray(), early) });
                return 2;
            }
            if (handler(args) is { } code) return code;
            // An unknown option: the closest real one and its usage line, so the next call is right.
            if (CliUsage.UnknownOptionIn(args.ToArray()) is { } unknown)
            {
                Emit(new { error = CliUsage.UnknownOption(args.ToArray(), unknown) });
                return 2;
            }
            // oml studio's own verbs (open, close, tabs, focus) under --json: a JSON error with the verb's usage, as
            // the add-on's verbs answer. Any other word here (an option before the verb sends the line to Core: oml
            // studio --json bogus) is no such verb: said so with the closest one, as the add-on's verbs answer; an
            // add-on verb is told to come first.
            if (command == "studio")
            {
                var verb = args.Count > 1 && args[1].Length > 0 && char.IsLetter(args[1][0]) ? args[1] : null;
                if (verb is not null && !CliUsage.StudioCoreVerbs.Contains(verb))
                {
                    var error = CliUsage.StudioVerbs.Contains(verb)
                        ? $"oml studio {verb} was not run: put the verb first (oml studio {verb} ... --json); an option before it sends the line to Service Studio's own verbs ({string.Join(", ", CliUsage.StudioCoreVerbs)})."
                        : $"Unknown oml studio verb '{verb}'."
                            + (CliUsage.ClosestIn(
                                [.. CliUsage.StudioVerbs, .. CliUsage.StudioCoreVerbs],
                                verb) is { } near ? $" Did you mean {near}?" : "")
                                    + $" Usage: {CliUsage.For("studio")}";
                    Emit(new { error, next = "oml studio --help" });
                    return 2;
                }
                if (TerminalOutput.ForceJson)
                {
                    Emit(
                        new { error = $"oml studio{(verb is null ? "" : " " + verb)} was given the wrong arguments. Usage: {CliUsage.For(verb is null ? "studio" : "studio " + verb)}", next = "oml studio --help" });
                    return 2;
                }
            }
            // Missing arguments: that command's lines, not the whole usage.
            Console.Error.WriteLine(CliUsage.For(command));
            return 2;
        }
        catch (ModelError e) { Emit(new { error = e.Message }); return 2; }
        catch (CliError e)
        {
            Emit(new { error = e.ExitCode == 2 ? WithOptionHint(e.Message, args) : e.Message });
            return e.ExitCode;
        }
    }

    // A usage refusal while an argument is an option the command does not have: the closest real option is added,
    // unless the message is about that option already (describe --all names --all) and is not an unknown-option
    // message. Only a refusal of the arguments (it names options or the usage): a failure for another reason (a file
    // not found, a module that does not load) keeps its own message, as the option may be one the parser takes. An
    // answer already built by CliUsage (Did you mean, Its options) is kept as the parser chose it (find's name form).
    static string WithOptionHint(string message, List<string> args)
    {
        if (CliUsage.UnknownOptionIn(args.ToArray()) is not { } unknown) return message;
        if (message.Contains("Did you mean ", StringComparison.Ordinal)
            || message.Contains("Its options: ", StringComparison.Ordinal)) return message;
        var unknownMessage = message.StartsWith("Unknown option", StringComparison.Ordinal);
        if (!unknownMessage && !message.Contains("--", StringComparison.Ordinal)
            && !message.Contains("Usage", StringComparison.Ordinal)) return message;
        if (!unknownMessage
            && System.Text.RegularExpressions.Regex.IsMatch(
                message,
                "(?<![\\w-])" + System.Text.RegularExpressions.Regex.Escape(unknown) + "(?![\\w-])")) return message;
        var hint = CliUsage.UnknownOption(args.ToArray(), unknown);
        return unknownMessage ? hint : message + " " + hint;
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
        // --timings: added to the report object; output of another shape (a list) keeps its shape, and they go to
        // stderr.
        if (Timings.Enabled)
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(text) is System.Text.Json.Nodes.JsonObject report)
            {
                report["timings"] = Timings.Report();
                text = JsonOutput.Write(report);
            }
            else
                Console.Error.WriteLine(
                    JsonOutput.Write(new System.Text.Json.Nodes.JsonObject { ["timings"] = Timings.Report() }));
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
