using System.Text.Json.Nodes;
using OmlCli.Afk;
using OmlCli.Context;
using OmlCli.Docs;
using OmlCli.Evolve;
using OmlCli.Map;
using OmlCli.Mcp;
using OmlCli.Memory;
using OmlCli.Menu;
using OmlCli.Plugin;
using OmlCli.Project;
using OmlCli.Shared.Terminal;
using OmlCli.Skills;
using OmlCli.Specs;
using OmlCli.Studio;
using OmlCli.TestData;
using OmlCli.Upskill;
using OmlCli.Warm;

namespace OmlCli.Cli;

// The alias wins over the namespace OmlCli.Migrate, which hides the class of the same name from this folder.
using Migrate = OmlCli.Migrate.Migrate;

// One entry per command the launcher knows about, so a new command is added in one place: how it runs, when the
// launcher takes it, whether --timings is refused and whether the command prints a fuller --help of its own (OwnHelp).
// Anything not here (and any entry whose condition says no) goes to Core. `oml commands` prints this table; `--check`
// guards it against CliUsage.Text. Run takes args (what Core would get: --pretty and --json kept) and filtered (without
// them); null means Core runs it. Mcp: the tool of `oml mcp` that runs the command ("read", "write", "gated", or "read
// write" for both); null: no tool runs it. McpTools adds the rules per subcommand and option. Hidden: no usage line in
// CliUsage.Text: the maintainer commands and the old names of merged commands (CliUsage.Merged: the new form, such as
// `doc warning`, runs the old entry).
internal sealed record Cmd(
    string Name,
    Func<string[], string[], int>? Run,
    Func<string[], bool>? When = null,
    bool NoTimings = false,
    bool OwnHelp = false,
    bool Hidden = false,
    string? Mcp = null,
    bool Warm = false);

internal static class CommandTable
{
    static string[] Rest(string[] filtered, int skip = 1) => filtered.Skip(skip).ToArray();

    public static readonly Cmd[] All =
    [
        new("hooks", (_, f) => AgentHooks.Run(Rest(f)), NoTimings: true),
        new("agents", (_, f) => AgentFiles.Run(Rest(f)), NoTimings: true),
        new("font", (_, f) => FontAssets.Run(Rest(f)), NoTimings: true),
        new("doctor", (_, f) => Doctor.Run(Rest(f)),
            f => !(f.Contains("--selftest") && f.Contains("--show")), NoTimings: true, Mcp: "read"),
        new("spec", (_, f) => SpecCommand.Run(Rest(f)),
            f => !(f.Length > 1 && f[1] is "model-types" or "widget-types" or "expr"),
            NoTimings: true, OwnHelp: true, Mcp: "read write", Warm: true),
        new("doc", (_, f) => DocCommand.Run(Rest(f)), NoTimings: true, OwnHelp: true, Mcp: "read"),
        new("memory", (_, f) => MemoryCommand.Run(Rest(f)), NoTimings: true, Mcp: "read"),
        // oml context <Module>: computed and remembered facts of one module in a token budget; read only, always
        // available (the automatic parts are the context.* switches, all off by default).
        new("context", (_, f) => ContextCommand.Run(Rest(f)), NoTimings: true, Mcp: "read"),
        new("learn", (_, f) => EvolveCommand.Run(Rest(f)), NoTimings: true),
        // oml upskill collect: reads this person's agent session history and the usage log, local only, on request; no
        // Mcp tool (private history), no hook. Gated by commands.upskill.
        new("upskill", (_, f) => UpskillCommand.Run(Rest(f)), NoTimings: true),
        // oml afk: the end of a session; plan gathers and ranks evidence, idea and verify keep staged ideas, report
        // writes one HTML file. Never installs or publishes (McpTools: show and list read, the rest write).
        new("afk", (_, f) => AfkCommand.Run(Rest(f)), NoTimings: true, Mcp: "read write"),
        // oml map: build loads modules (Core); the queries read the stored map here, without Service Studio.
        new("map", (_, f) => MapCommand.Run(Rest(f)), f => !(f.Length > 1 && f[1] == "build"), Mcp: "read"),
        new("create", (_, f) => CreateCommand.Run(Rest(f))),
        // oml project refresh: skill/, AGENTS.md, .oml/oml-config.json, installed agent files and hooks, to this oml.
        // `oml skill` is its old name: a pointer line, exit 2.
        new("project", (_, f) => ProjectCommand.Run(Rest(f)), NoTimings: true),
        new("skill", (_, f) => ProjectCommand.Skill(Rest(f)), NoTimings: true, Hidden: true),
        new("migrate", (_, f) => Migrate.Run(Rest(f)), NoTimings: true, Mcp: "write"),
        new("config", (_, f) => ProjectConfig.Run(Rest(f)), NoTimings: true),
        // oml code: the code-mode runtime in codemode/ (Python); the arguments go to it as typed, --json included.
        new("code", (a, _) => CodeMode.Run(CodeMode.AfterCommand(a)), NoTimings: true, OwnHelp: true),
        // oml exec: fast launcher-only shell filter (git, ls, grep, dotnet, npm, docker, ...) keeping errors.
        new("exec", (a, _) => OmlCli.ShellFilter.ShellExecCommand.Run(a[1..]), NoTimings: true, OwnHelp: true),
        // oml gain: token and time savings summary from the usage log.
        new("gain", (_, f) => SavingsReport.Run(Rest(f)), NoTimings: true),
        // oml test data: the module spec needs the producer module (Core); the rest calls the test-data API here.
        new(
            "test",
            (_, f) => TestDataCommand.Run(Rest(f, 2)),
            f => f.Length > 1 && f[1] == "data" && !(f.Length > 2 && f[2] == "module"),
            Mcp: "read",
            Warm: true),
        new("skills", (_, f) => CompanySkills.Run(Rest(f)), NoTimings: true, Mcp: "read"),
        new("dashboard", (_, f) => Dashboard.Run(Rest(f)), NoTimings: true),
        new("browser", (_, f) => Qa.QaCommand.Run(Rest(f)), NoTimings: true, Mcp: "write"),
        new("architecture", null, Mcp: "read", Warm: true),
        new("check", null, Mcp: "read", Warm: true),
        new("db-audit", null, Mcp: "read", Warm: true),
        new("docs-site", null, Mcp: "read", Warm: true),
        new("review", null, Mcp: "read", Warm: true),
        new("prove", (a, _) => ProveCommand.Run(a[1..]), NoTimings: true, OwnHelp: true),
        // oml studio apps, modules, versions, consumers, search, deps, pull, check: the environment through oml's part
        // inside Service Studio (StudioBridge, no model); start and setup start Service Studio with it; bare oml studio
        // reports it and Service Studio's own MCP server (Core's answer); the other forms (tabs, focus, open, close)
        // talk to that server (Core). An unknown verb goes to StudioBridge too, so its error is oml studio's (JSON
        // under --json), not Core's plain usage.
        new(
            "studio",
            (_, f) => StudioBridge.Run(Rest(f)),
            f =>
                (f.Length == 1 || StudioBridge.Verbs.Contains(f[1]) || !StudioBridge.CoreVerbs.Contains(f[1])
                && !f[1].StartsWith('-')) && !f.Contains("--help") && !f.Contains("-h"),
            Mcp: "read"),
        // oml watch: what changed in the environment since the last run, through oml studio (pull's gate:
        // commands.studio); it writes files under .oml/watch only.
        new("watch", (_, f) => StudioBridge.Watch(Rest(f)), NoTimings: true, Mcp: "write"),
        // The launcher only prints image's help and refuses --timings; Core converts the image.
        new("image", null, NoTimings: true),
        // Taken in Main (a person's terminal; the usage log does not copy it); --help goes to the launcher's help.
        new("menu",
            (_, f) => f.Length > 1 && f[1] == "explorer"
                ? (OperatingSystem.IsWindows() ? Setup.Run(Rest(f, 2)) : throw new PlatformNotSupportedException())
                : MenuApp.Run(Rest(f)),
            f => !f.Contains("--help") && !f.Contains("-h")
                && (f.Length <= 1 || f[1] != "explorer" || OperatingSystem.IsWindows()),
            NoTimings: true),
        // `oml mcp`: a server on stdin and stdout. Taken in Main, before the usage log wraps it (each call is logged on
        // its own).
        new("mcp", (_, f) => McpServer.Run(Rest(f)), f => !f.Contains("--help") && !f.Contains("-h"), NoTimings: true),
        new("plugin", (_, f) => PluginCommand.Run(Rest(f)), NoTimings: true),   // plugin export: writes files; no oml mcp tool runs it
        // Commands Core runs, listed here only for the tool of `oml mcp` that runs them.
        // Warm: the command may run in a warm worker (WarmPool); Warms has the exceptions per subcommand and option.
        new("version", null, Mcp: "read"),
        new("inspect", null, Mcp: "read", Warm: true),
        new("describe", null, Mcp: "read", Warm: true),
        new("find", null, Mcp: "read", Warm: true),
        new("tree", null, Mcp: "read", Warm: true),
        new("flow", null, Mcp: "read", Warm: true),
        new("openapi", null, Mcp: "read", Warm: true),
        new("export", null, Mcp: "read", Warm: true),
        new("app", null, Mcp: "read"),
        new("extension", null, Mcp: "read"),
        new("query", null, Mcp: "read", Warm: true),
        new("validate", null, Mcp: "read", Warm: true),
        new("batch", null, Mcp: "read write", Warm: true),
        new("apply", null, Mcp: "write", Warm: true),
        new("tidy", null, Mcp: "write", Warm: true),
        new("new", null, Mcp: "write", Warm: true),
        new("install", null, Mcp: "gated"),
        new("publish", null, Mcp: "gated"),
        new("references", null, Mcp: "gated"),
        new("pull", null, Mcp: "gated"),
        // Hidden maintainer commands: not in the usage text, not in help.
        new("commands", (_, f) => Commands(f), Hidden: true, Mcp: "read"),
        // oml crash-test [--handlers]: makes a module, then throws on a background thread; must end with exit code 4
        // (CrashGuard.ExitCode) and one JSON line (tests/crash-check.ps1).
        new("crash-test", null, NoTimings: true, Hidden: true),
        // oml warm status | stop: the warm workers (WarmPool). Hidden from the overview; commands.md documents it.
        new("warm", (_, f) => WarmPool.Command(Rest(f)), NoTimings: true, Hidden: true),
    ];

    // Whether a warm worker may run this command line (normalized, command first): the table's Warm field, except the
    // forms that are interactive, reach a server or Service Studio, read stdin, or only print help or usage. Only
    // commands that load modules, read files and write new files go warm; everything else always runs in its own
    // process.
    public static bool Warms(string[] f)
    {
        if (f.Length < 2 || f.Contains("--help") || f.Contains("-h") || !All.Any(c => c.Name == f[0] && c.Warm))
            return false;
        return f[0] switch
        {
            "spec" => f[1] == "check",                        // the other forms need no Service Studio
            "test" => f[1] is "bdd" or "scenarios",           // test data calls a server
            "query" => !f.Contains("--live"),                 // --live asks Service Studio
            "batch" => !f.Skip(1).Contains("-"),              // steps from stdin
            _ => true,
        };
    }

    // The entry the launcher runs for these arguments, or null when Core does.
    public static Cmd? Find(string[] filtered) =>
        filtered.FirstOrDefault() is { } name
            ? All.FirstOrDefault(c => c.Name == name && c.Run is not null && (c.When?.Invoke(filtered) ?? true)) : null;

    // Whether this line (normalized, command first) only prints the usage and runs nothing: --help or -h anywhere, for
    // every command (Program.DispatchCommand prints it before the profile, a warm worker or the command itself; Core's
    // Cli.Run does the same for an oml batch step). The commands.* gate lets only these by (ProjectConfig.Adjust), and
    // oml mcp's read tool runs them (OnlyPrintsHelp).
    public static bool OnlyHelp(string[] f) => f.Length > 0 && CliUsage.AsksHelp(f);

    // The help line an OwnHelp command prints its fuller help for (its own parser takes help first only): the command
    // and
    // --help; oml code keeps a subcommand of its usage (the runtime prints that one's help) and oml doc keeps read.
    // Null: the launcher prints CliUsage's lines.
    public static string[]? OwnHelpLine(string[] f)
    {
        if (!OnlyHelp(f) || !All.Any(c => c.Name == f[0] && c.OwnHelp)) return null;
        var sub = f.Length > 1 && System.Text.RegularExpressions.Regex.IsMatch(f[1], "^[a-z][a-z-]*$") ? f[1] : null;
        if (f[0] == "code" && sub is not null
            && CliUsage.For("code").Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Contains(sub))
            return ["code", sub, "--help"];
        if (f[0] == "doc" && sub == "read") return ["doc", "read", "--help"];
        if (f[0] == "doc" && sub is "library" or "warning" or "recipes") return null;
        return [f[0], "--help"];
    }

    // The tools of `oml mcp` that may run this command line (normalized, command first); empty when no tool does. The
    // table's Mcp field, except where a subcommand or option writes, or reaches Service Studio. `batch` is read
    // or write by its steps; McpServer checks them with this same function. A line that only prints usage
    // (OnlyPrintsHelp) writes nothing: read runs it too, next to the tool that runs the command.
    public static string[] McpTools(string[] a)
    {
        var tools = McpToolsOfLine(a);
        return tools.Length > 0 && !tools.Contains("read") && OnlyPrintsHelp(a) ? ["read", .. tools] : tools;
    }

    // Does this command line (normalized, command first) only print usage? Help first (CliUsage.IsHelp), or --help or
    // -h anywhere (OnlyHelp: the launcher prints the usage of every command before anything runs).
    internal static bool OnlyPrintsHelp(string[] a) => CliUsage.IsHelp(a) || OnlyHelp(a);

    internal static string[] McpToolsOfLine(string[] a)
    {
        if (McpRules.FirstOrDefault(r => r.Form.Matches(a)) is { } rule) return [.. rule.Tools];
        var tools = All.FirstOrDefault(c => c.Name == (a.FirstOrDefault() ?? ""))?.Mcp?.Split(' ') ?? [];
        // What only reads by its table entry but writes a file with these arguments: the write tool only.
        return tools.Contains("read") && WritesFile(a) ? ["write"] : tools;
    }

    // A form of a command line, by its first words: Words in order, then (Next) one of these words, or any word when
    // Next is empty, and an Option the line carries. Label: how the tool descriptions name it, when the words do not.
    internal sealed record LineForm(string Words, string[]? Next = null, string? Option = null, string? Label = null)
    {
        readonly string[] words = Words.Split(' ');

        public bool Matches(string[] a)
        {
            if (a.Length < words.Length || words.Where((w, i) => a[i] != w).Any()) return false;
            if (Next is not null && (a.Length <= words.Length || Next.Length > 0 && !Next.Contains(a[words.Length])))
                return false;
            return Option is null || a.Contains(Option);
        }

        public string Text =>
            Label ?? Words + (Next is { Length: > 0 } ? " " + string.Join("/", Next) : "")
            + (Option is null ? "" : " " + Option);
    }

    // The tools of `oml mcp` for a form whose tools are not its command's table entry (Mcp). Empty: no tool runs it.
    internal sealed record McpRule(LineForm Form, string[] Tools);

    // The one place a form of a command line gets other tools than its command (the first rule that fits decides);
    // McpTools, the tool descriptions and oml code's guide (Host.OmlPrompt) all read it.
    internal static McpRule[] McpRules => Rules.Mcp;

    // The rule tables are made on first use, not with the command table that every command reads at start: they name
    // the command classes (AfkCommand, EvolveCommand), whose static fields would be built for every oml call.
    static class Rules
    {
        internal static readonly McpRule[] Mcp = McpTable();
        internal static readonly DashboardRule[] Dashboard = DashboardTable();
    }

    static McpRule[] McpTable() =>
    [
        new(new("afk", AfkCommand.ReadSubcommands), ["read"]),
        // plan, idea, note, verify and report write under .afk
        new(new("afk", Label: "afk plan/idea/note/verify/report"), ["write"]),
        new(new("memory", ["add", "retract", "dream", "init", "link", "revise", "confirm", "archive", "restore"]), ["write"]),
        new(new("map", ["build"]), ["write"]),   // writes the stored map
        new(new("map", Option: "--html"), ["write"]),   // map impact --html writes a page (--force replaces one)
        new(new("studio", ["open"]), ["gated"]),   // opens a module in Service Studio
        new(new("studio", ["performance"], Option: "--reset"), ["write"]),
        new(new("studio", ["pull"]), ["write"]),   // writes .oml files through oml studio
        // Making or revoking a permit is the person's own act: no tool does it. Showing one reads.
        new(new("studio permit", []), []),
        new(new("studio", ["permit"]), ["read"]),
        new(new("studio", ["start", "setup"]), ["gated"]),   // starts Service Studio; adds a Start-menu shortcut
        // Saves deletes and data-risk changes: a person says yes.
        new(new("apply", Option: "--user-approved"), ["gated"]),
        new(new("skills", ["add", "remove"]), ["write"]),   // installs or removes a skill
        // Copies skills in, may write hooks and MCP servers into an agent tool's config; a git source is fetched over
        // the network.
        new(new("skills", ["sync"]), ["gated"]),
        new(new("doc library", ["fetch", "update"]), ["gated"]),
        new(new("doc", ["library"]), ["read"]),
        new(new("spec", ["model-types", "widget-types", "expr"]), ["read"]),
        new(new("map", ["mock"]), []),
        new(new("test data", ["allow", "create", "update", "cleanup"]), ["gated"]),   // changes data on a server
    ];

    // The forms McpRules gives this tool, for its description; except, for read: the forms of read commands that it
    // does not run.
    internal static string[] McpForms(string tool, bool except = false) =>
        McpRules.Where(
                r => except
                    ? r.Tools.Length > 0 && !r.Tools.Contains(tool)
                    && All.FirstOrDefault(c => c.Name == r.Form.Words.Split(' ')[0])?.Mcp?.Split(' ').Contains(tool)
                    == true
                    : r.Tools.Contains(tool))
            .Select(r => r.Form.Text).Distinct().ToArray();

    // What the dashboard (and oml menu explorer run) may run in this process: the first rule that fits a line decides,
    // and a line no rule fits is refused. Launcher: the command runs in the launcher (InProcessCommand), else in Core.
    // Refusal: the line is refused with these words. Core refuses the same Core forms on its own too
    // (Cli.DashboardAllowed, which the unit tests hold equal to these).
    internal sealed record DashboardRule(LineForm Form, bool Launcher = false, string? Refusal = null);

    internal static DashboardRule[] DashboardRules => Rules.Dashboard;

    static DashboardRule[] DashboardTable() =>
    [
        new(new("doctor"), Launcher: true),
        new(new("spec"), Launcher: true),
        new(new("doc"), Launcher: true),
        new(new("font"), Launcher: true),
        new(new("log"), Launcher: true),   // the usage log's summary (UsageLog.Summary): the dashboard's own form
        new(new("gain"), Launcher: true),  // token & time savings summary (SavingsReport)
        new(new("learn", EvolveCommand.ReadSubcommands), Launcher: true),
        new(new("learn"), Refusal: "The dashboard only reads: run oml learn accept, reject and undo yourself."),
        new(new("upskill"), Launcher: true),
        new(new("afk", AfkCommand.ReadSubcommands), Launcher: true),
        new(
            new("afk"),
            Refusal: "The dashboard only reads: run oml afk plan, idea, verify and report yourself, at the end of a session."),
        new(new("config"), Launcher: true),
        // The map's queries only read the stored map; the Impact page builds one in a child oml (DashboardAgents.cs).
        new(new("map", ["build"]), Refusal: "The dashboard builds the map from the Impact page only."),
        new(new("map"), Launcher: true),
        new(new("watch"), Launcher: true),
        new(new("prove"), Launcher: true),
        // The memory page lists the store itself (DashboardAgents.cs); only add and retract come here, on a person's
        // edit.
        new(new("memory", ["add", "retract"]), Launcher: true),
        new(
            new("memory"),
            Refusal: "The dashboard edits memory only by adding a record that supersedes one, or by retracting one."),
        // oml studio's reads and status (the Home page's canary check) run in the launcher, as on the command line
        // (StudioBridge); bare oml studio and its other forms go to Core.
        new(new("studio", ["apps", "api", "changes", "status"]), Launcher: true),
        new(new("describe")),
        new(new("find")),
        new(new("flow")),
        new(new("image")),
        new(new("inspect")),
        new(new("openapi")),
        new(new("architecture")),
        new(new("check")),
        new(new("db-audit")),
        new(new("docs-site")),
        new(new("studio")),
        new(new("pull")),
        new(new("version")),
        new(new("review")),
        new(new("tree")),
        new(new("validate")),
        new(new("test", ["bdd"])),
        new(new("app", ["list", "extract"])),
        new(new("extension", ["inspect"])),
        new(new("templates")),
        new(new("translations", ["export"])),
    ];

    // The dashboard's rule for this line (normalized, command first), or null when it may not run there.
    internal static DashboardRule? DashboardRuleOf(string[] a) => DashboardRules.FirstOrDefault(r => r.Form.Matches(a));

    // The file options of WriteOptions as the tool descriptions name them.
    internal static string FileOutputs => string.Join(", ", WriteOptions) + ", check --json <file>";

    // What writes a file by default (WritesByDefault), as the tool descriptions name it.
    internal static string DefaultOutputs =>
        string.Join(", ", WritesByDefault.Where(w => !w.Hidden).Select(w => w.Label));

    // One line per tool for oml code's guide when the server cannot be asked (Host.OmlPrompt).
    internal static string McpSummary(string tool) => tool switch
    {
        "read" => $"commands that only read: {string.Join(", ", McpCommands("read"))}, {string.Join(", ", McpForms("read"))}, help and a command's --help.",
        "write" => $"commands that write a new file: {string.Join(", ", McpCommands("write").Concat(McpForms("write")))}; "
            + $"{DefaultOutputs} (they write a file by default); a read command with a file output ({FileOutputs}).",
        _ => string.Join(", ", McpCommands(tool).Concat(McpForms(tool))) + ".",
    };

    // Options that name a file or folder the command writes (or --force, which replaces one). Any command reached
    // through the read tool with one of them goes to write instead, so a new --out on a read command never writes
    // through read.
    internal static readonly string[] WriteOptions =
        [
            "--out",
            "--html",
            "--md",
            "--notes",
            "--save",
            "--write",
            "--prepare",
            "--assets",
            "--init-rules",
            "--keep",
            "--snapshot",
            "--screenshot",
            "--force"];

    // The command lines that write a file with no file option (a default output), by their first words: a read command
    // that matches one goes to the write tool. Unless: an option that turns the default output off. Hidden: a
    // maintainer form, not named in the tool's description. A new default output of a read command is added here,
    // nowhere else.
    internal sealed record DefaultWrite(string Form, string Writes, string? Unless = null, bool Hidden = false)
    {
        public bool Matches(string[] a)
        {
            var words = Form.Split(' ');
            return a.Length >= words.Length && words.Select((w, i) => a[i] == w).All(b => b)
                && (Unless is null || !a.Contains(Unless));
        }
        public string Label => Unless is null ? Form : $"{Form} (not {Unless})";
    }

    internal static readonly DefaultWrite[] WritesByDefault =
    [
        new("architecture", "architecture.html in the current folder", Unless: "--publish-order"),
        new("docs-site", "docs-site.html in the current folder"),
        new("app extract", "the .oml and .xif files of the package into a folder"),
        new("app pack", "the .oap package"),
        new("extension new", "the .xif extension"),
        new("openapi", "<Module>.<Api>.openapi.json in the current folder"),
        new("test bdd", "<Module>_Tests.bdd-spec.json in the current folder"),
        new("test scenarios", "the folder <staged>.scenarios (scenarios.md and browser steps)"),
        new("test data module", "<Producer>TestData.spec.json next to the producer"),
        new(
            "memory bench",
            "a generated memory store in a new folder (bench --quality only reads, but runs with write too)",
            Hidden: true),
    ];

    // Does this command line (normalized, command first) write a file, though the command itself may only read? Every
    // WriteOptions option (also as --out=<file>); --json <file> where it is a file (check, architecture:
    // TerminalOutput.StripJson keeps the same rule); every default output (WritesByDefault).
    internal static bool WritesFile(string[] a)
    {
        var cmd = a.FirstOrDefault() ?? "";
        if (a.Skip(1).Any(x => WriteOptions.Any(o => x == o || x.StartsWith(o + "=", StringComparison.Ordinal))))
            return true;
        if (cmd is "check" or "architecture"
            && a.Select(
                (x, i) => x == "--json" && i + 1 < a.Length && !a[i + 1].StartsWith("--", StringComparison.Ordinal))
                    .Any(b => b)) return true;
        return WritesByDefault.Any(w => w.Matches(a));
    }

    // Every command a tool of `oml mcp` runs, for the tool's description.
    // A hidden command (an old name) still runs, but is not named.
    public static string[] McpCommands(string tool) =>
        All.Where(c => !c.Hidden && c.Mcp?.Split(' ').Contains(tool) == true).Select(c => c.Name).ToArray();

    // Every command of the usage text once, in its order: the first word of each "oml <command> ..." line.
    static string[] UsageCommands() => CliUsage.Text.Split('\n').Select(l => l.Trim())
        .Where(l => l.StartsWith("oml ", StringComparison.Ordinal)).Select(l => l[4..].Split(' ')[0])
            .Where(w => w.Length > 0 && char.IsLetter(w[0])).Distinct().ToArray();

    // The overview names the areas of the usage text in its order, each with exactly the command words of its lines; a
    // command word is in one area only; each merged command's new form has a usage line.
    static IEnumerable<string> OverviewProblems()
    {
        // An area line: "Read a module: inspect, describe, ... (what they do)".
        var lines = CliUsage.Overview.Split('\n').Select(l => l.TrimEnd('\r'))
            .Where(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^[A-Z][A-Za-z ]*: [a-z][a-z, -]*( \(|$)"))
                .ToList();
        var named = lines.Select(l => l[..l.IndexOf(": ", StringComparison.Ordinal)]).ToList();
        if (!named.SequenceEqual(CliUsage.Areas.Select(a => a.Area)))
            yield return $"The overview's areas ({string.Join(", ", named)}) are not the areas of the usage text in order ({string.Join(", ", CliUsage.Areas.Select(a => a.Area))}).";
        foreach (var (area, commands) in CliUsage.Areas)
        {
            var line = lines.FirstOrDefault(l => l.StartsWith(area + ": ", StringComparison.Ordinal));
            if (line is null) continue;
            var words = line[(area.Length + 2)..].Split(" (")[0].Split(", ");
            if (!words.Order(StringComparer.Ordinal).SequenceEqual(commands.Order(StringComparer.Ordinal)))
                yield return $"The overview lists {string.Join(", ", words)} under {area}; the usage text has {string.Join(", ", commands)}.";
        }
        foreach (var dup in CliUsage.Areas.SelectMany(a => a.Commands).GroupBy(c => c).Where(g => g.Count() > 1))
            yield return $"{dup.Key} is in two areas of the usage text.";
    }

    // The tools of oml mcp against the usage text: no option of a usage line that writes a file (WriteOptions) runs
    // through read, and nothing that starts a server (or a person's terminal) runs through read or write.
    static IEnumerable<string> McpProblems()
    {
        foreach (var line in CliUsage.Text.Split('\n').Select(l => l.Trim())
            .Where(l => l.StartsWith("oml ", StringComparison.Ordinal)))
        {
            var words =
                line[4..].Split(' ', StringSplitOptions.RemoveEmptyEntries).TakeWhile(w => !w.StartsWith('(')).ToList();
            if (words.Count == 0) continue;
            var head =
                words.Count > 1 && System.Text.RegularExpressions.Regex.IsMatch(words[1], "^[a-z][a-z-]*$") ? new[]
                {
                    words[0],
                    words[1]
                } : new[] { words[0] };
            foreach (var option in WriteOptions.Where(
                o =>
                    words.Any(
                        w => System.Text.RegularExpressions.Regex.Matches(w, "--[a-z-]+").Any(m => m.Value == o))))
            {
                var args = CliUsage.Normalize([.. head, option, "x"]);
                if (McpTools(args).Contains("read"))
                    yield return $"oml mcp's read tool runs '{string.Join(' ', args)}', which writes a file ({option}).";
            }
        }
        // A default output: no rule of McpTools before the table may send the form to read.
        foreach (var w in WritesByDefault)
        {
            var args = CliUsage.Normalize([.. w.Form.Split(' '), "x"]);
            if (McpTools(args).Contains("read"))
                yield return $"oml mcp's read tool runs '{string.Join(' ', args)}', which writes {w.Writes}.";
        }
        string[][] servers =
            [
                ["dashboard"],
                ["dashboard", "--change", "x.md"],
                ["mcp"],
                ["code", "serve"],
                ["code", "run"],
                ["menu"],
                ["warm", "serve"]];
        foreach (var server in servers)
            if (McpTools(CliUsage.Normalize(server)) is { Length: > 0 } tools
                && (tools.Contains("read") || tools.Contains("write")))
                yield return $"oml mcp's {string.Join(" and ", tools)} tool runs '{string.Join(' ', server)}', which starts a server or a long-running process.";
    }

    // oml commands [--check]: the table as JSON (the source for a later MCP tool list); --check compares it with the
    // usage text.
    static int Commands(string[] filtered)
    {
        var usage = UsageCommands();
        var list = new JsonArray();
        foreach (var name in usage)
        {
            var cmd = All.FirstOrDefault(c => c.Name == name);
            var runsIn = cmd is null || cmd.Run is null ? "core" : cmd.When is null ? "launcher" : "both";
            list.Add(new JsonObject
            {
                ["name"] = name,
                ["runsIn"] = runsIn,
                ["timings"] = cmd is null || !cmd.NoTimings,
                ["mcp"] = cmd?.Mcp,
                ["usage"] =
                    new JsonArray(CliUsage.For(name).Split('\n').Select(l => (JsonNode?)l.TrimEnd('\r')).ToArray()),
            });
        }
        if (filtered.Contains("--check"))
        {
            var problems =
                All.Where(c => !c.Hidden && !usage.Contains(c.Name))
                    .Select(c => $"{c.Name} is in the command table but has no usage line in CliUsage.Text.")
                .Concat(
                    usage.Where(u => !list.Any(n => n!["name"]!.GetValue<string>() == u))
                        .Select(u => $"{u} has a usage line but is missing from the output."))
                .Concat(
                    All.GroupBy(c => c.Name).Where(g => g.Count() > 1)
                        .Select(g => $"{g.Key} is in the command table twice."))
                .Concat(OverviewProblems())
                .Concat(McpProblems())
                .ToList();
            TerminalOutput.PrintObject(new { ok = problems.Count == 0, commands = list.Count, problems });
            return problems.Count == 0 ? 0 : 1;
        }
        TerminalOutput.PrintNode(new JsonObject { ["commands"] = list });
        return 0;
    }
}
