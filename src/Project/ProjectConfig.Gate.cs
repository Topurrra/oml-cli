using System.Globalization;
using OmlCli.Cli;
using OmlCli.Mcp;
using OmlCli.Shared.Terminal;

namespace OmlCli.Project;

static partial class ProjectConfig
{
    static string SizeOf(int width) => width < 600 ? "phone" : width < 1024 ? "tablet" : "desktop";

    // A command the project turned off (commands.*), refused: what the user and the agent are told.
    internal sealed record GateRefusal(string Error, string Setting, string Next);

    // The setting that guards these arguments (command first: commands.*, and docs.library for the library search),
    // with the command as an agent types it; null when none does.
    internal static (string Key, string Command)? GateOf(string[] args)
    {
        if (args.Length == 0) return null;
        var name = args[0];
        // downloads through oml studio, as studio pull does
        if (name == "watch") return ("commands.studio", "oml watch");
        // docs.library is not a command but a switch with the same rule (a setting turned off never runs, by any
        // route): the library search.
        if (name == "doc" && args.Contains("--library") && args.Contains("--search"))
            return ("docs.library", "oml doc --search --library");
        // memory.recall and memory.write: the same. Recall is every command that gives records back to an agent as
        // context (recall, pack, graph, handoff, traps); write is every one that saves what was learned (add, retract,
        // dream --import). list, show, history and doctor are for people to look at the store, and init, dream
        // --prepare and --status write no record: not guarded.
        if (name == "memory" && args.Length > 1)
        {
            var sub = args[1];
            if (sub is "recall" or "pack" or "graph" or "handoff" or "traps" or "why" or "inspect"
                or "consolidate" or "usage" or "retention")
                return ("memory.recall", "oml memory " + sub);
            if (sub is "add" or "retract" or "revise" or "link" or "confirm" or "archive" or "restore"
                || sub == "dream" && args.Contains("--import"))
                return ("memory.write", sub == "dream" ? "oml memory dream --import" : "oml memory " + sub);
        }
        // context.session: the project line is only given where the user turned it on, also when it is asked for by
        // name.
        if (name == "context" && args.Contains("--session")) return ("context.session", "oml context --session");
        var command = Commands.FirstOrDefault(c => c.Command == "oml " + name);
        return command.Key is null ? null : command;
    }

    // The one gate of commands.*. Every route asks it (the launcher's dispatch, which oml mcp, oml code, the menu and
    // a warm worker's sender go through; Core's Cli.Run, which oml batch steps and the dashboard reach; the entries of
    // oml migrate), so a route nobody listed is still refused. --no-profile never
    // passes it, and neither does --help: only the launcher lets a line by that just prints its usage (Adjust, with
    // CommandTable.OnlyHelp, the predicate the launcher and Core print the usage by). Only the user turns a command on
    // (TurnOnRefusal). It fails closed: every project the line could concern is checked (Concern), and the first that
    // has the switch off, or a profile that cannot be read, refuses the line.
    internal static GateRefusal? Gate(string[] args, string? start = null) =>
        GateOf(args) is { } gate && ConcernOf(args, start).Off(gate.Key) is { } v ? GateIn(gate, args, v) : null;

    // The refusal by one project's profile, which has the switch off or cannot be read.
    static GateRefusal GateIn((string Key, string Command) gate, string[] args, Values v)
    {
        // A profile that cannot be read cannot say the command is on, so it does not run (breaking the file is no way
        // past a gate).
        if (v.Error is not null)
            return new GateRefusal(
                $"The project profile {v.ErrorFile ?? v.File} cannot be read, so {gate.Command} is not run: oml cannot tell whether {gate.Key} is off. {v.Error.Replace("; the defaults apply.", ".")}",
                gate.Key,
                "Ask the user to fix the file (oml config show names the problem) or to do this step in Service Studio or the environment's own pages. An agent must not change this file.");
        if (gate.Key == "docs.library")
            return new GateRefusal(
                $"{gate.Key} is off {Where(v, gate.Key)}, so {gate.Command} is not run: the downloaded OutSystems docs are not searched.",
                gate.Key,
                $"Search oml's own docs without --library (oml doc --search \"<words>\"). Only the user turns it on ({TurnOnCommand(v, gate.Key)}); an agent must not change this setting.");
        if (gate.Key is "memory.recall" or "memory.write")
            return new GateRefusal(
                $"{gate.Key} is off {Where(v, gate.Key)}, so {gate.Command} is not run: "
                    + (gate.Key == "memory.recall" ? "project memory is not recalled."
                    : "nothing is saved to project memory."),
                gate.Key,
                (gate.Key == "memory.recall" ? "Work without the project memory. "
                    : "Do not save records; tell the user what you would have kept. ")
                + $"Only the user turns it on ({TurnOnCommand(v, gate.Key)}); an agent must not change this setting.");
        if (gate.Key.StartsWith("context.", StringComparison.Ordinal))
            return new GateRefusal(
                $"{gate.Key} is off {Where(v, gate.Key)} (it is off by default), so {gate.Command} is not run: no project context is added on its own.",
                gate.Key,
                $"Ask for one module's facts with oml context <Module>, which is always available. Only the user turns {gate.Key} on ({TurnOnCommand(v, gate.Key)}); an agent must not change this setting.");
        return new GateRefusal($"{gate.Key} is off {Where(v, gate.Key)}, so {gate.Command} is not run.", gate.Key,
            $"Do this step in Service Studio or the environment's own pages, or ask the user. Only the user turns it on ({TurnOnCommand(v, gate.Key)}); an agent must not change this setting.");
    }

    // Which file made a setting's value: "for this project (<file>)", or "by default" (no project).
    internal static string Where(Values v, string key) => v.File is { } f ? $"for this project ({f})" : "by default";

    // The command that turns a setting on where it was turned off.
    internal static string TurnOnCommand(Values v, string key) => $"oml config set {key} on";

    // The folder this oml process was started in (Program.Main sets it; a warm worker leaves it null, as it runs in the
    // caller's folder). A server (the dashboard, oml mcp) that is handed another folder still answers to
    // the project it was started in, so that one is concerned too.
    internal static string? StartedIn;

    // Every folder whose project a line could concern; Load looks upwards from each. The folder the caller names
    // (start), the current folder and the one oml was started in (StartedIn); every --dir value in any form (--dir <v>,
    // --dir=<v>, a value that is empty or starts with -- included, past a literal --: a command's parser may read any
    // of them, and checking one more project only adds refusals). An empty value is the current folder.
    internal static List<string?> GateFolders(string[] args, string? start = null)
    {
        var folders = new List<string?> { start, null, StartedIn };
        foreach (var dir in DirValues(args))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            folders.Add(dir);
            if (dir.Trim('"') is var bare && bare != dir && bare.Trim().Length > 0) folders.Add(bare);
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return folders.Where(f => seen.Add(Full(f))).ToList();

        static string Full(string? f)
        {
            try
            {
                return Path.GetFullPath(string.IsNullOrWhiteSpace(f) ? Environment.CurrentDirectory : f)
                    .TrimEnd('\\', '/');
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException
                or System.Security.SecurityException)
            { return "?" + f; }
        }
    }

    // Every --dir value of a line (command first), in order, as typed: --dir <next word, whatever it is> or
    // --dir=<value>.
    static List<string> DirValues(string[] args)
    {
        var dirs = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--dir" && i + 1 < args.Length) dirs.Add(args[i + 1]);
            else if (args[i].StartsWith("--dir=", StringComparison.Ordinal)) dirs.Add(args[i][6..]);
        }
        return dirs;
    }

    // The one reader of switches for a decision, written once and applied everywhere: every decision oml takes from a
    // profile (a command may run, a check or a size or a theme is refused, a step runs without asking, a hook refuses,
    // the warm workers or the code daemon run, oml code's policy) reads it through a Concern: the profiles of every
    // project the line could concern (GateFolders), fail closed. A switch that lets something happen (commands.*,
    // autoApprove.*, checks.*, performance.warm, ...) counts only when every one of them has it on (AllOn); a guard
    // (hooks.*, code.requireTerminal) counts when any has it on (AnyOn); a list (ui.targets, ui.themes) offers only
    // what all of them support (Common). A profile that cannot be read lets nothing through and guards everything. A
    // folder with no profile has the defaults, and no commands.* off (Gate). Nothing outside the ProjectConfig files
    // reads a switch itself: tests/gate-check.ps1 greps src and fails on one.
    internal sealed class Concern
    {
        readonly List<Values> all;
        internal Concern(List<Values> all) => this.all = all;

        // No profile and no value for it: a command is on (only a file that says so turns one off).
        // testing.browser is a choice: only "off" turns it off.
        static bool OnIn(Values v, string key) =>
            v.File is null && !v.IsSet(key) && key.StartsWith("commands.", StringComparison.OrdinalIgnoreCase)
            || (key == "testing.browser" ? v.Get(key) != "off" : v.On(key));

        // The project that keeps a switch from letting the line through: the first with it off or a profile that cannot
        // be read; null when every concerned project has it on.
        internal Values? Off(string key) => all.FirstOrDefault(v => v.Error is not null || !OnIn(v, key));
        internal bool AllOn(string key) => Off(key) is null;
        // What the profiles say about search.semantic (off, gated, on): "off" when any concerned profile says off or
        // cannot be read, the narrowest value (gated before on) when every one set it, null when none says or only some
        // do (SemanticModel).
        internal string? SaidChoice(string key) =>
            all.Any(v => v.Error is not null || v.IsSet(key) && v.Get(key) == "off") ? "off" : all.Count > 0
            && all.All(v => v.IsSet(key)) ? (all.Any(v => v.Get(key) == "gated") ? "gated" : "on") : null;
        // A guard: on when any concerned project has it on, or a profile that cannot be read.
        internal bool AnyOn(string key) => all.Any(v => v.Error is not null || OnIn(v, key));
        // The hook's external browser guard: a project that has the agent's browser and the guard on (or cannot be
        // read).
        internal bool GuardsExternalBrowser =>
            all.Any(v => v.Error is not null || v.Get("testing.browser") == "agent" && v.On("hooks.externalBrowser"));
        // The project that does not support this item of a list setting (or cannot be read); null when all do.
        internal Values? NotSupporting(string key, string item) =>
            all.FirstOrDefault(v => v.Error is not null || !v.List(key).Contains(item));
        // The items of a list setting every concerned project supports, in the setting's order; none when a profile
        // cannot be read.
        internal string[] Common(string key) =>
            Find(key)!.Choices!.Where(item => NotSupporting(key, item) is null).ToArray();
        // The smallest value of a number setting among the concerned projects (how many warm workers, how long they
        // idle).
        internal int Least(string key) =>
            all.Min(
                v =>
                    int.TryParse(v.Get(key), CultureInfo.InvariantCulture, out var n) ? n
                    : int.Parse(Find(key)!.Default, CultureInfo.InvariantCulture));
        // The values of the first concerned folder (the one named, else the current one), for what decides nothing: the
        // limits of oml code, the model ids of agent files.
        internal Values First => all[0];
    }

    // The concern of a line (command first; [] for none) and a folder it names (null: the current folder).
    internal static Concern ConcernOf(string[] args, string? start = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return new Concern(GateFolders(args, start).Select(Load).Where(v => seen.Add(v.File ?? "")).ToList());
    }

    static object GateOutput(GateRefusal r) => new { error = r.Error, setting = r.Setting, next = r.Next };

    // The gate at a command's own entry: prints the refusal and returns 2, or null when the command may run.
    internal static int? Refuse(string[] args, string? start = null)
    {
        if (Gate(args, start) is not { } refusal) return null;
        TerminalOutput.PrintObject(GateOutput(refusal));
        return 2;
    }

    // The same refusal as JSON text, for Core (Cli.Gate), which cannot call the launcher's types itself.
    internal static string? GateJson(string[] args) =>
        Gate(args) is { } refusal ? JsonOutput.Serialize(GateOutput(refusal)) : null;

    // browser, test scenarios and test data follow the profile: a command whose testing.* setting is off is refused,
    // and so is a width or theme that ui.targets and ui.themes do not support, each with the reason (--no-profile skips
    // this once; it never skips a commands.* gate, see Gate). test scenarios runs in Core, so the launcher is the only
    // place that can refuse it. Returns the arguments to run, and the refusal (the JSON fields to print) or null.
    internal static (string[] Args, object? Refusal) Adjust(string[] args)
    {
        if (args.Length == 0) return (args, null);
        // A line the launcher's route only prints the usage for runs nothing, so the gate lets it by
        // (CommandTable.OnlyHelp).
        if (!CommandTable.OnlyHelp(args) && Gate(args) is { } gated) return (args, GateOutput(gated));
        if (args[0] is not ("browser" or "qa") && args is not ["test", "scenarios" or "data", ..]) return (args, null);
        if (args.Contains("--no-profile")) return (args.Where(a => a != "--no-profile").ToArray(), null);
        if (CommandTable.OnlyHelp(args)) return (args, null);
        // Fail closed, as the gate: every project the line could concern (Concern), and a profile that cannot be read
        // refuses.
        var c = ConcernOf(args);
        var command = args[0] == "test" ? "test " + args[1] : args[0];
        static string Unreadable(Values v, string what) =>
            $"The project profile {v.ErrorFile ?? v.File} cannot be read, so {what}: oml cannot tell what the project allows. {v.Error!.Replace("; the defaults apply.", ".")} Ask the user to fix the file (oml config show names the problem), or add --no-profile when the user asked for this in this task.";
        // Only the commands that do the check: browser start, stop and the bare browser only manage the browser
        // session.
        var check =
            args[0] == "test" ? (args[1] == "data" ? "testing.data" : "testing.scenarios") : args.Length > 1
            && args[1] is "page" or "run" or "record" or "look" or "sweep" or "diff" or "try" ? "testing.browser"
            : null;
        if (check is not null && c.Off(check) is { } off)
            return (args, new
            {
                error = off.Error is not null ? Unreadable(off, $"oml {command} is not run")
                : $"{check} is off {Where(off, check)}, so oml {command} is not run. Turn it on with {(check == "testing.browser" ? $"oml config set {check} oml" : TurnOnCommand(off, check))}, or add --no-profile to run it once when the user asked for it in this task."
            });
        string? Value(string option) =>
            System.Array.IndexOf(args, option) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        if (Value("--width") is { } w && int.TryParse(w, CultureInfo.InvariantCulture, out var width)
            && c.NotSupporting("ui.targets", SizeOf(width)) is { } narrow)
            return (args, new
            {
                error = narrow.Error is not null ? Unreadable(narrow, $"--width {width} is not used")
                : $"--width {width} is a {SizeOf(width)} size, and this project supports only {string.Join(", ", narrow.List("ui.targets"))} (ui.targets in {narrow.FileOf("ui.targets") ?? "the defaults"}). To test this size, add the target: oml config set ui.targets {string.Join(",", narrow.List("ui.targets").Append(SizeOf(width)))} (then run this command again). Or leave --width out."
            });
        if (Value("--theme") is { } theme && theme is "light" or "dark"
            && c.NotSupporting("ui.themes", theme) is { } plain)
            return (args, new
            {
                error = plain.Error is not null ? Unreadable(plain, $"--theme {theme} is not used")
                : $"--theme {theme}: this project supports only the {string.Join(", ", plain.List("ui.themes"))} theme (ui.themes in {plain.FileOf("ui.themes") ?? "the defaults"}). Leave it out, or add --no-profile when the user asked for this theme in this task."
            });
        return (args, null);
    }

    // Only a person turns a commands.* gate on (an agent must not let itself run what the user turned off). A person is
    // at a terminal: stdin and stdout are not redirected, no agent session variable is set, and this is not oml mcp (or
    // oml code, which reaches oml through it). No variable makes an agent a person here (--ask does not count). The
    // dashboard is a person's page too when a person started it (Dashboard.startedByPerson, the same test): it passes
    // DashboardToken, made in its own process and never printed, so an oml started anywhere else cannot show it, and a
    // dashboard an agent started never passes it.
    internal static readonly string DashboardToken =
        Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
    [ThreadStatic] static bool fromDashboard;
    // Set while `oml config` runs from the command line (Run), not the menu's settings screen.
    [ThreadStatic] static bool askAtTerminal;

    // True only inside the in-process menu unit tests (MenuTests), whose scripted keys stand for a person; no command
    // line sets it.
    internal static bool PersonInSelfTest;

    internal static bool PersonAtTerminal() =>
        fromDashboard || PersonInSelfTest || !McpServer.Active && !Console.IsInputRedirected
            && !Console.IsOutputRedirected && !Prompt.AgentSession();

    // The refusal when these changes would turn a commands.* gate on and no person asks for it; null otherwise. Turning
    // one off, or setting one that is already on, is always allowed.
    internal static string? TurnOnRefusal(Values current, IEnumerable<(string Key, string Value)> changes)
    {
        var on =
            changes.Where(
                c =>
                    c.Key.StartsWith("commands.", StringComparison.OrdinalIgnoreCase) && c.Value == "true"
                    && !current.On(c.Key)).Select(c => c.Key).ToList();
        if (on.Count == 0 || fromDashboard) return null;
        if (PersonAtTerminal())
        {
            // An agent can drive a real terminal too (an editor's terminal tool), so oml config set asks the person to
            // type the answer. The menu's own screen does not ask: the person's Enter on the setting is the answer
            // there.
            if (!askAtTerminal) return null;
            var answer =
                Prompt.Ask(
                    $"{string.Join(", ", on)}: the user turned this off for {current.FileOf(on[0])}. Only the user turns it on; type on to turn it on, anything else keeps it off:");
            return answer?.Trim().Equals("on", StringComparison.OrdinalIgnoreCase) == true ? null
                : $"{string.Join(", ", on)} stays off (the answer was not on). Nothing was changed.";
        }
        return $"{string.Join(", ", on)} would turn a command on that the user turned off ({current.FileOf(on[0])}), and only the user does that: at their own terminal ({TurnOnCommand(current, on[0])}) or in the Settings page of a dashboard they started themselves (oml dashboard at their terminal). An agent must not change this setting. Nothing was changed.";
    }
}
