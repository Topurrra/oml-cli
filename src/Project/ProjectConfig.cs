using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Shared.Terminal;

namespace OmlCli.Project;

// `oml config`: the project configuration, `.oml/oml-config.json` in the project root. A person turns parts of the work
// on or off there (phone and tablet, dark theme, browser checks, questions, which steps need a yes, which commands may run, apply's
// layout, migrate's choices, the hooks), and agents get the result as a few plain lines they must follow instead of
// deciding or asking each time:
//   oml config                    the profile for an agent: only the lines that differ from the default work
//   oml config show               every setting: value, default, choices and what it does
//   oml config set <key> <value>  change one setting (the file is made when it is missing)
//   oml config presets            the work styles (careful, solo, devfast, readonly) and which one the project matches
//   oml config preset <name>      set the approval and command keys of one work style (--dry-run: only show them)
//   oml config init               write the file with every setting, to edit by hand
// The file holds only settings: no secrets, no paths outside the project. A missing file or key means the default.
// Settings are per project only: per key, defaults < the project's file < the environment variables that exist today.
// Every write (set, preset, the dashboard, create, init) rewrites the whole file: every setting with its value and a
// comment line with what it does, grouped by section, plus "omlVersion" (the oml that wrote it).
// A per-user file from oml 2.4 to 2.7 (%APPDATA%\oml-cli\oml-config.json) is never read for settings; oml create copies its
// non-default values once, and oml config names the keys of it that differ from the project's.
// autoApprove.* true means agents run that step without asking; commands.* off makes oml refuse the command. The .oml
// write guard is locked on. oml hooks read the same file: the session-start hook gives the profile to the agent, the
// pre-tool hook follows the hooks.* and testing.browser settings, the end-of-turn hook follows memory.reminder.
// Up to 1.22 the file was .oml/config.json: that name is still read, and the next change writes the new one.
static class ProjectConfig
{
    const string Usage = "Usage: oml config [show | init | example | presets | preset <name> [--dry-run] | set <key> <value>] [--dir <project folder>]";
    internal const string FileName = "oml-config.json";
    internal const string LegacyFileName = "config.json";

    // Max: the longest value a text setting takes, or the largest value of a number; Min: the smallest value of a number.
    internal sealed record Setting(string Key, string Kind, string Default, string[]? Choices, string About, bool Locked = false, int Max = 300, int Min = 0);

    // Kind: bool, choice (one of Choices), list (comma-separated, each one of Choices), number (a whole number from Min to Max) or text.
    internal static readonly Setting[] Settings =
    [
        new("ui.targets", "list", "desktop,tablet,phone", ["desktop", "tablet", "phone"], "Screen sizes the project supports. Agents design and test only these."),
        new("ui.themes", "list", "light,dark", ["light", "dark"], "Themes the project supports. Agents write and check styles only for these."),
        new("ui.rtl", "bool", "false", null, "Right-to-left layouts are needed."),
        new("ui.accessibility", "bool", "true", null, "Check contrast, labels and keyboard use for new UI."),
        new("ui.translations", "bool", "false", null, "New texts need translations (the module is multilingual)."),
        new("testing.browser", "choice", "oml", ["oml", "agent", "off"], "Who looks at the app in a browser: oml (agents use oml browser), agent (agents use their own built-in browser, and the hook refuses shell starts of Edge, Chrome and Firefox while hooks.externalBrowser is on) or off (oml refuses oml browser page, run, record, look, sweep, diff and try, and agents do not look at the app); oml enforces off, the hook enforces agent."),
        new("testing.uiPreview", "bool", "true", null, "Before building UI, agents show a preview injected into the running app and build after the user's yes (golden rule 1); guidance for agents only, oml does not enforce it."),
        new("testing.scenarios", "bool", "true", null, "Agents offer oml test scenarios after a change; oml refuses oml test scenarios when it is off."),
        new("testing.data", "bool", "true", null, "Agents use oml test data to prepare and clean up test records; oml refuses oml test data when it is off, and cleanup still needs autoApprove.dataDeletion."),
        new("testing.beforeInstall", "bool", "true", null, "Before oml install, agents run oml validate --warnings and oml check --diff on the staged file and fix what is new; guidance for agents only, because oml install itself always refuses new validation errors, whatever this says."),
        new("testing.ask", "bool", "true", null, "Agents may ask whether to test, about test scenarios and for the DEV URL; off: they decide from testing.*, never ask, and end with one line \"Not run: ...\"; guidance for agents only."),
        new("testing.devUrl", "text", "", null, "Base URL of the app in DEV, such as https://dev.example.com/Orders; agents build screen URLs from it, and oml does not read it."),
        new("testing.dataUrl", "url", "", null, "Address of the test-data API in a DEV environment, such as https://dev.example.com/OrdersTestData/rest/TestDataApi (oml test data module builds it). oml test data calls only this address, and only on a host you allowed with oml test data allow. The API has no key: it is for DEV only."),
        new("testing.dataHosts", "text", "", null, "DEV hosts, comma-separated, that oml test data may call without a per-host oml test data allow, such as dev.example.com,dev2.example.com. Set it once for the project. Only DEV environments: the test-data API has no key. Plain http stays refused outside localhost."),
        new("apply.allowPublic", "bool", "false", null, "oml apply keeps a public server action and reports it (PublicServerAction). Off: the warning says to remove public or turn this on. oml test data module also asks for it when a wrapper action is not public."),
        new("checks.review", "bool", "true", null, "Write the oml review file (.md) for a staged change."),
        new("checks.uiChecklist", "bool", "true", null, "Follow oml doc ui-checklist for UI work."),
        new("checks.bestPractices", "bool", "true", null, "Read oml doc best-practices before adding entities, screens or flows no recipe covers."),
        new("ask.producerChoice", "bool", "true", null, "Ask which producer element to use even for one match. Off: one match is used without a question."),
        new("autoApprove.apply", "bool", "true", null, "Agents run oml apply without asking (it writes a staged copy, or, when install runs without asking, changes the module itself after a backup). Off: show the spec and ask before each apply."),
        new("autoApprove.install", "bool", "false", null, "Agents change modules without asking: oml apply writes the module itself (a backup first, no new errors) instead of a staged copy plus oml install. Off: a staged copy, and install after the user's yes."),
        new("autoApprove.publish", "bool", "false", null, "Agents run oml publish without asking. Off: ask first."),
        new("autoApprove.references", "bool", "false", null, "Agents refresh references (oml references) without asking. Off: ask first."),
        new("autoApprove.deletes", "bool", "false", null, "Agents delete existing elements (actions, screens, blocks, structures, static records and the like) without asking. Entities and attributes are never deleted. Off: ask first."),
        new("autoApprove.dataDeletion", "bool", "false", null, "Agents run what changes or deletes production data without asking: SQL that changes data, a shorter length, fewer decimals or a new mandatory setting on an existing attribute, test data cleanup. Off: ask first."),
        new("commands.install", "bool", "true", null, "oml install may run. Off: it is refused, and agents leave the install to the user."),
        new("commands.publish", "bool", "true", null, "oml publish may run. Off: it is refused, and agents name the publish step for the user."),
        new("commands.references", "bool", "true", null, "oml references may run. Off: it is refused; references are refreshed in Service Studio."),
        new("commands.pull", "bool", "true", null, "oml pull may run. Off: it is refused; the user saves the .oml from Service Studio."),
        new("commands.studio", "bool", "true", null, "oml studio may drive Service Studio (open, close, tabs, focus) and read the environment through oml studio inside Service Studio (apps, modules, versions, consumers, search, deps, pull). Off: it is refused."),
        new("commands.migrate", "bool", "true", null, "oml migrate may run. Off: it is refused."),
        new("commands.agents", "bool", "true", null, "oml agents may run (install, remove, status) and oml project refresh may render the specialist agent files. Off: they are refused, and the person writes the agent files by hand."),
        new("commands.upskill", "bool", "true", null, "oml upskill may run: it reads the session history your coding agents kept for this project (Claude Code, Qwen, Copilot, Codex, Cursor, Gemini) and oml's usage log, on this machine only, when asked. Off: it is refused and nothing of that history is read."),
        .. AgentModelSettings(),
        new("apply.autoLayout", "bool", "true", null, "oml apply lays out new flows whole and places new nodes of existing flows at the change. Off: an existing flow is never laid out whole (tidyFlows still does it on request)."),
        new("migrate.serverStore", "bool", "true", null, "oml migrate keeps session variables that server logic writes (or sensitive, or records) in a server store (entity SessionValue). Off: they stay manual."),
        new("migrate.mergeServerCalls", "bool", "true", null, "oml migrate merges consecutive server calls of a screen action into one server action (one request). Off: each call stays."),
        new("migrate.copyExposed", "bool", "false", null, "oml migrate copies exposed REST and SOAP services into the new module (as --copy-exposed). Off: they stay in the old module."),
        new("output.color", "choice", "auto", ["auto", "always", "never"], "Colours in the readable view for people: auto (when the terminal shows them), always, never. NO_COLOR in the environment turns them off. Agents read JSON, which has no colours."),
        new("output.format", "choice", "auto", ["auto", "json", "human"], "How oml prints a command's result: auto (JSON, which programs and agents read), json, or human (the readable view for people, as --human gives for one command). --json and --human on a command win."),
        new("usage.log", "bool", "true", null, "oml writes one line per command to a local usage log (command, option names, exit code, time; never values) that oml learn, oml memory and oml upskill read. Off: nothing is logged and those commands have nothing to read."),
        new("apply.strictExpressions", "bool", "false", null, "oml apply parses expression strings before it writes them to an expression property and refuses one that does not parse. Off: they are written as given."),
        new("batch.chainInMemory", "bool", "true", null, "In oml batch, a step that takes a staged module hands it to the next step in memory and writes the file once. Off: every step writes its own file."),
        new("browser.screenshotMaxWidth", "number", "0", null, "oml browser shrinks a screenshot wider than this many pixels, keeping its shape (fewer tokens for an agent to read). 0: no limit. --max-width on a command wins.", Max: 20000, Min: 0),
        new("browser.screenshotMaxHeight", "number", "0", null, "oml browser shrinks a screenshot taller than this many pixels, keeping its shape. 0: no limit. --max-height on a command wins.", Max: 20000, Min: 0),
        new("lane.fast", "bool", "true", null, "Small changes (only CSS values or texts of existing elements) skip the browser check, the review file, the memory step and questions; guidance for agents only."),
        new("author", "text", "", null, "The name written as creator and last modifier of what oml creates or changes in this project. Empty: oml uses your Windows user name (unless it is user, admin or administrator), and asks only when there is none.", Max: 100),
        new("project.prefix", "text", "", null, "The name prefix of this project's applications, such as CIB (several: CIB,CBS). oml studio pull --all pulls only the applications whose name starts with it (not case sensitive); --all --no-prefix pulls every application, and --app <Name> is never filtered. Empty: no filter. A whole-environment \"pull all\" is then oml studio pull --all --out modules.", Max: 200),
        new("outsystems.mcpServer", "url-local", "", null, "Address of Service Studio's MCP server (O11), such as http://127.0.0.1:41820/mcp. oml publish, pull, references and studio use it; empty means the default port. Only this computer (127.0.0.1 or localhost)."),
        new("outsystems.odcMcpServer", "url", "", null, "Address of the OutSystems MCP server of your ODC tenant, such as https://mytenant.outsystems.dev/mcp. Agents use it for ODC apps; oml itself does not call it."),
        new("code.use", "bool", "true", null, "Agents run a step of three or more oml calls with logic between them as one oml code program. Off: they chain commands and use oml batch."),
        new("code.maxResultChars", "number", "0", null, "oml code: 0 (the default) gives the agent a program's whole result and printed output; a number cuts both there and says so (limits.max_result_chars). .oml/codemode.json wins over it.", Max: 1_000_000, Min: 0),
        new("code.maxValueBytes", "number", "67108864", null, "oml code: the largest value or tool result a program may hold, in bytes (limits.max_value_bytes; the default is 64 MB, a large module's inspect is several MB). .oml/codemode.json wins over it.", Max: 1_073_741_824, Min: 1_048_576),
        new("code.requireTerminal", "bool", "true", null, "oml code: a gated call (install, publish, references) is approved only by a person at a terminal (approval.require_terminal). Off: agents can approve their own gated calls in code mode. .oml/codemode.json cannot turn it off (it can only tighten)."),
        new("code.daemon", "bool", "false", null, "Retired: no longer has an effect. oml code runs every program in its own process with the engine's warm sandbox, which answers faster than the daemon did; --daemon runs there too and oml code daemon start refuses. oml code daemon stop still stops a daemon that an older oml left running."),
        new("memory.recall", "bool", "true", null, "Agents recall project memory at the start of a task. Off: oml memory recall, pack, graph, handoff and traps are refused, however they are called (oml mcp, oml code, oml batch, hooks); list, show, history and doctor still work for people."),
        new("memory.write", "bool", "true", null, "Agents save what they learned at the end of a task. Off: oml memory add, retract and dream --import are refused, however they are called (oml mcp, oml code, oml learn accept); the end-of-turn reminder stays quiet."),
        new("memory.reminder", "bool", "true", null, "The end-of-turn hook reminds an agent that changed something and saved nothing (costs one turn)."),
        new("context.session", "bool", "false", null, "On: the session-start hook adds one project line after the profile (modules, what they reference, the 3 newest traps) within context.budget. Off (the default): nothing is added, and oml context --session is refused."),
        new("context.firstTouch", "bool", "false", null, "On: the first oml command in a session that names a module file carries a context field with that module's facts (oml context), once per module per session. Off (the default): no command's output is changed."),
        new("context.onError", "bool", "false", null, "On: a failed oml command carries a context field with the memory traps that match it. Off (the default): no command's output is changed."),
        new("context.budget", "number", "300", null, "Tokens (4 characters each) of the context oml adds on its own and the default size of oml context; what does not fit is named in a LEFT OUT line.", Max: 8000, Min: 50),
        new("docs.library", "bool", "true", null, "Agents may search the downloaded OutSystems docs (oml doc --search ... --library). Off: that search is refused, however it is called (oml mcp, oml code, oml batch); the fetch and update commands are not affected."),
        new("docs.folders", "paths", "", null, "Folders of notes (an Obsidian vault, a wiki export) that oml searches read-only next to its own docs: oml doc --search without --in also searches them, oml memory recall and oml map brief add the top 2 hits as notes, and oml doc open follows [[wikilinks]] and #headings in them. oml never writes into them. Relative paths count from the project root.", Max: 1000),
        new("search.semantic", "choice", "gated", ["off", "gated", "on"], "Search also by meaning (hybrid search) with the Model2Vec model that ships next to oml.exe (models/potion-base-8M.omlv, 8 MB, offline, no network): oml doc --search (also --in and --library) and oml spec --search; oml find --text always ranks by words (the model made it about 70% slower). off: the model is never loaded by any route and searches rank by words only. on: every search ranks by words and meaning. gated: a search ranks by words and only a weak result is searched again by words and meaning, which is then the answer (the model is opened on the first weak result). A missing or broken model file also means words only, with one note."),
        new("mcp.maxAnswerKb", "number", "32", null, "oml mcp: an answer bigger than this many KB is saved whole to .oml/out/<command>-<time>-<id>.json and the tool returns a short summary (where, size, keys, the --select paths to read parts of it); nothing is cut. 0: never save, always answer whole. A call with its own --select or --out is never saved this way.", Max: 1_048_576, Min: 0),
        new("map.use", "bool", "true", null,"Agents use the application map (oml map ...) for questions across modules."),
        new("hooks.bigDocs", "bool", "true", null, "The hook refuses reading the large skill references whole."),
        new("hooks.testDataApi", "bool", "true", null, "The hook refuses calls to the test-data API that do not go through oml test data."),
        new("hooks.externalBrowser", "bool", "true", null, "With testing.browser = agent, the hook refuses shell commands that start Edge, Chrome or Firefox."),
        new("hooks.sessionProfile", "bool", "true", null, "The session-start hook gives this profile to the agent, so it needs no command to read it."),
        new("hooks.omlWrites", "bool", "true", null, "The hook refuses editing or writing .oml files with a tool or a shell.", Locked: true),
        new("performance.warm", "bool", "true", null, "Model commands (inspect, describe, apply, check, ...) run in a warm oml worker that keeps Service Studio loaded, so they take a fraction of a second instead of 2 to 5. Off: every command starts Service Studio itself."),
        new("performance.warmWorkers", "number", "2", null, "How many warm workers may run at once. A command that finds every worker busy runs on its own, so parallel agents never wait.", Max: 8, Min: 1),
        new("skills.sources", "paths", "", null, "Where oml skills sync gets skills, hooks and MCP servers: git URLs or folders, one entry per source. oml skills sync <source> adds one; with no source, sync repeats every source. Each source is remembered and tracked on its own. The sources are the only trust: the hooks and MCP servers of a source are listed and written to an agent tool's config only after the person picks the tool (oml skills sync --apply --agent <claude|copilot|vscode>).", Max: 2000),
        new("performance.storeMaxKb", "number", "262144", null, "The size cap, in KB, of the read store oml keeps on this computer so repeated reads of a large module are fast (the default is 256 MB). The oldest files go first.", Max: 67_108_864, Min: 1),
        new("outsystems.openWaitSeconds", "number", "180", null, "oml studio open and the commands that open a module in Service Studio wait this many seconds for the module to open before they stop waiting.", Max: 3600, Min: 1),
        new("performance.warmIdleMinutes", "number", "20", null, "A warm worker stops after this many minutes without a command.", Max: 1440, Min: 1),
    ];

    // Settings that loosen safety. An agent may still set everyday keys (author, ui.*, docs.folders, checks.*, ...) and may
    // turn any guard ON, but a change in the loosening direction needs a person at a terminal (PersonAtTerminal, the test
    // oml studio permit and code.requireTerminal use) or a dashboard a person started: an agent gets exit 2, nothing is
    // written, and the command for the person. Key: a setting, or a prefix ending in ".*". Loosens: the direction that
    // loosens it: "on" (turned on), "off" (turned off) or "up" (turned on, or a larger number). commands.* is guarded
    // the other way round (TurnOnRefusal: only a person turns a switched-off command back on).
    internal sealed record Guard(string Key, string Loosens, string Why);
    internal static readonly Guard[] Guarded =
    [
        new("code.requireTerminal", "off", "Off lets an agent approve its own gated calls (install, publish, references) in oml code: the approval stops being a person's."),
        new("autoApprove.*", "on", "On lets agents change modules, publish, refresh references or delete data without asking the user: it lowers an approval."),
        new("ask.*", "off", "Off makes agents decide without asking the user (producers): it lowers an approval."),
        new("testing.ask", "off", "Off makes agents decide without asking the user (whether to test, test scenarios, the DEV url): it lowers an approval."),
        new("apply.allowPublic", "on", "On lets agents keep public server actions that other modules can call: it lowers an approval."),
        new("testing.dataHosts", "hosts", "A new host lets oml test data call that host without the user's yes: it lowers an approval."),
        new("hooks.*", "off", "Off switches a hook guard off (big docs, test-data API, external browser, session profile, .oml writes)."),
        new("context.*", "up", "On (or a larger budget) makes oml add text to what the agent reads on its own, a way to inject text into the agent's context."),
    ];

    internal static Guard? GuardOf(string key) =>
        Guarded.FirstOrDefault(g => g.Key.Equals(key, StringComparison.OrdinalIgnoreCase)
            || g.Key.EndsWith(".*", StringComparison.Ordinal) && key.StartsWith(g.Key[..^1], StringComparison.OrdinalIgnoreCase));

    static bool Loosens(Guard guard, string now, string value) => guard.Loosens switch
    {
        "on" => value == "true" && now != "true",
        "off" => value == "false" && now != "false",
        "hosts" => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(h => !now.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains(h, StringComparer.OrdinalIgnoreCase)),
        _ => long.TryParse(value, CultureInfo.InvariantCulture, out var more) && long.TryParse(now, CultureInfo.InvariantCulture, out var was) ? more > was : value == "true" && now != "true",
    };

    // The refusal when these changes would loosen a guarded setting and no person asks for it; null otherwise.
    // Turning a guard on, or setting a value that does not loosen, is always allowed.
    internal static string? LoosenRefusal(string root, Values current, IEnumerable<(string Key, string Value)> changes)
    {
        if (fromDashboard || PersonAtTerminal()) return null;
        var loosening = changes.Where(c => Find(c.Key) is { } s && GuardOf(s.Key) is { } g && Loosens(g, current.Get(s.Key), c.Value)).ToList();
        if (loosening.Count == 0) return null;
        var where = $" --dir \"{root}\"";
        var commands = string.Join("; ", loosening.Select(c => $"oml config set {c.Key} {(c.Value == "true" ? "on" : c.Value == "false" ? "off" : c.Value)}{where}"));
        return $"{string.Join(", ", loosening.Select(c => c.Key))} would loosen a safety setting ({GuardOf(loosening[0].Key)!.Why}) and only a person at a terminal does that. Nothing was changed. Ask the user to run: {commands}";
    }

    // The test settings that moved into testing.*: old key -> the new key it feeds. A file that still has an old key is read
    // through ResolveLegacy (the next write saves only the new keys); `oml config set <old key>` names the new key.
    internal static readonly Dictionary<string, string> Renamed = new(StringComparer.OrdinalIgnoreCase)
    {
        ["checks.qa"] = "testing.browser",
        ["checks.browser"] = "testing.browser",
        ["browser"] = "testing.browser",
        ["checks.uiPreview"] = "testing.uiPreview",
        ["checks.testScenarios"] = "testing.scenarios",
        ["checks.testData"] = "testing.data",
        ["checks.checkDiff"] = "testing.beforeInstall",
        ["checks.validate"] = "testing.beforeInstall",
        ["ask.testing"] = "testing.ask",
        ["ask.testScenarios"] = "testing.ask",
        ["ask.devUrl"] = "testing.ask",
        ["app.devUrl"] = "testing.devUrl",
    };

    // The old keys that are booleans; the rest (browser, app.devUrl) are a choice and a text.
    static bool IsOldBool(string key) => key is not ("browser" or "app.devUrl");

    // What a file or snapshot with old keys means in the new ones, from the old values in their stored form (true/false,
    // oml/agent, a text). Only the new keys that an old key feeds are returned. testing.browser: checks.browser (or checks.qa) off
    // gives off, else browser (oml or agent), else oml. A merged boolean is off when any old one was off.
    internal static Dictionary<string, string> ResolveLegacy(IReadOnlyDictionary<string, string> old)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? Of(string key) => old.TryGetValue(key, out var v) ? v : null;
        foreach (var (from, to) in new[] { ("checks.uiPreview", "testing.uiPreview"), ("checks.testScenarios", "testing.scenarios"), ("checks.testData", "testing.data"), ("app.devUrl", "testing.devUrl") })
            if (Of(from) is { } value) result[to] = value;
        void Merge(string to, params string[] from)
        {
            var given = from.Select(Of).Where(v => v is not null).ToList();
            if (given.Count > 0) result[to] = given.Contains("false") ? "false" : "true";
        }
        Merge("testing.beforeInstall", "checks.checkDiff", "checks.validate");
        Merge("testing.ask", "ask.testing", "ask.testScenarios", "ask.devUrl");
        var gate = Of("checks.browser") ?? Of("checks.qa");
        if (gate == "false") result["testing.browser"] = "off";
        else if (Of("browser") is { } who) result["testing.browser"] = who;
        else if (gate is not null) result["testing.browser"] = "oml";
        return result;
    }

    // The message for a key that is no setting: the new key of an old one, else "unknown".
    internal static string UnknownSetting(string key) =>
        Renamed.TryGetValue(key, out var to)
            ? $"{key} was renamed to {to}{(to == "testing.browser" ? " (off, oml or agent)" : to is "testing.beforeInstall" or "testing.ask" ? " (it merges several old settings)" : "")}. Use oml config set {to} <value>."
            : $"Unknown setting '{key}'.";

    internal static Setting? Find(string key) =>
        Settings.FirstOrDefault(s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    // On while the self-test runs (Cli.Isolate): no project has a profile, so every reader (Load, the commands.* gate, the
    // concern of a line) sees the defaults. The self-test checks oml's engine, never a project's settings.
    internal static volatile bool DefaultsOnly;

    // The project root: the nearest folder, from `start` upwards, that has .oml/oml-config.json (or the older
    // .oml/config.json); null when none has.
    internal static string? RootOf(string? start)
    {
        if (DefaultsOnly) return null;
        try
        {
            for (var dir = new DirectoryInfo(Path.GetFullPath(string.IsNullOrWhiteSpace(start) ? Environment.CurrentDirectory : start)); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, ".oml", FileName)) || File.Exists(Path.Combine(dir.FullName, ".oml", LegacyFileName))) return dir.FullName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { }
        return null;
    }

    // Where the file is written.
    internal static string PathIn(string root) => Path.Combine(root, ".oml", FileName);
    static string LegacyPathIn(string root) => Path.Combine(root, ".oml", LegacyFileName);
    // Where it is read: the new name, else the older one while it is the only one there.
    internal static string ReadPathIn(string root) => !File.Exists(PathIn(root)) && File.Exists(LegacyPathIn(root)) ? LegacyPathIn(root) : PathIn(root);

    // Settings that were renamed or replaced: the message a file that still has them gets.
    static readonly Dictionary<string, string> Replaced = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ask.install"] = "replaced by autoApprove.install (true: agents install without asking).",
        ["ask.publish"] = "replaced by autoApprove.publish and autoApprove.references (true: agents do it without asking).",
        ["ask.dataDeletion"] = "replaced by autoApprove.dataDeletion (true: agents delete data without asking).",
        ["output.cap"] = "removed: oml never cuts what it returns (only an explicit --top, --limit, --max-chars or --depth leaves something out, and says so).",
    };

    // Old defaults oml itself wrote into every profile it made (oml create writes every setting). A stored value equal to
    // one is read as today's default, so a changed default reaches existing projects, and oml config says so under
    // `problems`. code.maxResultChars 24000 cut what a program returns to the agent (2.2.2: oml never cuts; 0 = whole).
    static readonly Dictionary<string, (string Value, string Why)> RetiredDefaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["code.maxResultChars"] = ("24000", "24000 was oml's old default, which cut what a program returns; the whole result applies now (0). Set another number only to cut on purpose."),
    };

    // The values of a project: the file's values over the defaults. A file that cannot be read gives the defaults and
    // an error text; a decision never reads one Values itself but a Concern, which fails closed on that error.
    internal sealed class Values
    {
        readonly Dictionary<string, string> set = new(StringComparer.OrdinalIgnoreCase);
        // The project's file (null: no project).
        public string? File { get; internal set; }
        public string? Error { get; internal set; }
        // The file Error is about.
        public string? ErrorFile { get; internal set; }
        public List<string> Problems { get; } = [];
        // "omlVersion" of the file: the oml that last wrote the file (null: an older file without it).
        public string? OmlVersion { get; internal set; }
        // Keys the file holds that are no setting: kept when the file is written again (name as typed, value as JSON).
        internal List<(string Key, JsonNode? Value)> Unknown { get; } = [];
        // Old test keys the file holds (see Renamed), in their stored form; they are turned into the new keys after the read.
        internal Dictionary<string, string> Old { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsSet(string key) => set.ContainsKey(key);
        public string Get(string key) => set.TryGetValue(key, out var v) ? v : Find(key)?.Default ?? "";
        public bool On(string key) => Get(key) == "true";
        public string[] List(string key) => Get(key).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // A "paths" setting: folders, stored with | between them (a path may hold a comma; Windows paths never hold |).
        public string[] Paths(string key) => Get(key).Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        internal void Put(string key, string value) => set[key] = value;
        // Where the value comes from: "project" (the file sets it) or "default".
        public string Origin(string key) => set.ContainsKey(key) ? "project" : "default";
        // The file that decides this key: the project's file (null when there is none).
        public string? FileOf(string key) => File;
    }

    // The defaults, then the project's file, key by key.
    internal static Values Load(string? start)
    {
        var values = new Values();
        if (DefaultsOnly) return values;
        if (RootOf(start) is { } root)
        {
            values.File = ReadPathIn(root);
            ReadFile(values, values.File);
        }
        return values;
    }

    static void ReadFile(Values values, string file)
    {
        JsonObject? json;
        try
        {
            json = JsonNode.Parse(System.IO.File.ReadAllText(file), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { values.Error ??= $"{file} cannot be read ({e.Message}); the defaults apply."; values.ErrorFile ??= file; return; }
        if (json is null) { values.Error ??= $"{file} is not a JSON object; the defaults apply."; values.ErrorFile ??= file; return; }
        Read(json, "", values);
        // Old test keys feed the new ones, unless the file sets the new key itself.
        foreach (var (key, value) in ResolveLegacy(values.Old)) if (!values.IsSet(key)) values.Put(key, value);
    }

    // The file is nested ({"ui":{"targets":[...]}}); a dotted key at the top ("ui.targets") is read too.
    static void Read(JsonObject o, string prefix, Values values)
    {
        foreach (var (name, node) in o)
        {
            var key = prefix + name;
            if (key == "version") continue;
            if (key == "omlVersion") { values.OmlVersion = node?.ToString(); continue; }
            if (node is JsonObject child && Find(key) is null) { Read(child, key + ".", values); continue; }
            if (Replaced.TryGetValue(key, out var replaced)) { values.Problems.Add($"{key}: {replaced} (ignored)"); continue; }
            // The one source of oml team-rules sync (before oml skills sync took a list): it is the first entry of skills.sources.
            if (key == "teamRules.source") { if (node?.ToString() is { Length: > 0 } oldSource && !values.IsSet("skills.sources")) values.Put("skills.sources", oldSource); continue; }
            if (Find(key) is null && Renamed.ContainsKey(key)) { ReadOld(key, node, values); continue; }
            if (Find(key) is not { } setting) { values.Problems.Add($"{key}: unknown setting (ignored)."); values.Unknown.Add((key, node?.DeepClone())); continue; }
            var text = node switch
            {
                JsonArray a => string.Join(setting.Kind == "paths" ? "|" : ",", a.Select(x => x?.ToString() ?? "")),
                JsonValue v when v.TryGetValue<bool>(out var b) => b ? "true" : "false",
                null => "",
                _ => node.ToString(),
            };
            if (Normalize(setting, text, out var value, fromFile: true) is { } problem) { values.Problems.Add($"{key}: {problem} The default applies."); continue; }
            if (setting.Locked && value != setting.Default) { values.Problems.Add($"{key}: cannot be turned off. It stays {setting.Default}."); continue; }
            if (RetiredDefaults.TryGetValue(setting.Key, out var retired) && value == retired.Value) { values.Problems.Add($"{key}: {retired.Why}"); continue; }
            values.Put(setting.Key, value);
        }
    }

    static readonly Setting OldBool = new("old", "bool", "true", null, "");

    // An old key of a file: its value, checked as the old setting was, is kept for ResolveLegacy (which ReadFile runs last).
    static void ReadOld(string key, JsonNode? node, Values values)
    {
        var text = node is JsonValue v && v.TryGetValue<bool>(out var b) ? (b ? "true" : "false") : node?.ToString() ?? "";
        string? problem;
        string value;
        if (IsOldBool(key)) problem = Normalize(OldBool, text, out value, fromFile: true);
        else if (key == "browser") problem = Normalize(new Setting("old", "choice", "oml", ["oml", "agent"], ""), text, out value, fromFile: true);
        else problem = Normalize(Find("testing.devUrl")!, text, out value, fromFile: true);
        if (problem is not null) values.Problems.Add($"{key}: {problem} It is ignored.");
        else values.Old[key] = value;
    }

    // The value in its stored form, or what is wrong with it.
    internal static string? Normalize(Setting s, string text, out string value, bool fromFile = false)
    {
        value = text.Trim();
        // search.semantic was on or off (a bool) before it had gated: true and false in a file or on the line still mean on and off.
        if (s.Key == "search.semantic") value = value.ToLowerInvariant() switch { "true" or "yes" or "1" => "on", "false" or "no" or "0" => "off", var other => other };
        switch (s.Kind)
        {
            case "bool":
                var lower = value.ToLowerInvariant();
                if (lower is "true" or "on" or "yes" or "1") { value = "true"; return null; }
                if (lower is "false" or "off" or "no" or "0") { value = "false"; return null; }
                return $"'{text}' is not on or off.";
            case "choice":
                value = value.ToLowerInvariant();
                return s.Choices!.Contains(value) ? null : $"'{text}' is not one of {string.Join(", ", s.Choices!)}.";
            case "list":
                var items = value.ToLowerInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToArray();
                if (items.Length == 0) return $"give at least one of {string.Join(", ", s.Choices!)}.";
                if (items.FirstOrDefault(i => !s.Choices!.Contains(i)) is { } bad) return $"'{bad}' is not one of {string.Join(", ", s.Choices!)}.";
                value = string.Join(",", s.Choices!.Where(items.Contains)); // always in the order of Choices
                return null;
            case "paths":
                // Folders, separated by | (a file's array holds one per item). Empty clears the list. A missing folder is not an error here:
                // the search warns with the fix, so a vault on a drive that is not connected today does not block the config.
                var folders = value.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(f => f.Trim('"')).Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (folders.Any(f => f.Any(char.IsControl))) return "a folder path on one line.";
                value = string.Join("|", folders);
                return value.Length > s.Max ? $"at most {s.Max} characters of folder paths." : null;
            case "number":
                if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) || number < s.Min || number > s.Max)
                    return $"'{text}' is not a whole number from {s.Min} to {s.Max}.";
                value = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return null;
            case "url" or "url-local":
                if (value.Length == 0) return null;
                if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || value.Length > 300)
                    return $"'{text}' is not an http or https address (and it holds no user name or password).";
                // The file is shared with the repository: an address in it must not send a module to another machine.
                if (s.Kind == "url-local" && !uri.IsLoopback) return "Service Studio's MCP server runs on this computer: use 127.0.0.1 or localhost.";
                if (s.Kind == "url" && uri.Scheme != "https" && !uri.IsLoopback) return "use an https address.";
                value = uri.ToString();
                return null;
            default:
                if (value.Length > s.Max || value.Any(char.IsControl)) return $"a text of at most {s.Max} characters on one line.";
                if (s.Key == "project.prefix")
                {
                    // One prefix or a comma list. Empty is the unset state, so a file may hold it; a person who sets it gives a prefix.
                    if (value.Length == 0) return fromFile ? null : "give a prefix such as CIB (several: CIB,CBS). To pull every application once, use oml studio pull --all --no-prefix; to remove the prefix, set \"prefix\": \"\" under \"project\" in .oml/oml-config.json.";
                    var parts = value.Split(',', StringSplitOptions.TrimEntries);
                    if (parts.Any(p => p.Length == 0)) return "an empty entry in the list: write the prefixes as CIB,CBS, each with at least one character.";
                    value = string.Join(",", parts.Distinct(StringComparer.OrdinalIgnoreCase));
                    return null;
                }
                // Only when a person sets it: the hooks load this file on every tool call, and the secret patterns are slow to build.
                if (!fromFile && value.Length > 0 && MemorySecrets.Find(value) is not null) return "this looks like a secret; the config file holds no secrets.";
                return null;
        }
    }

    // Work-style presets: the approval and command keys of a project set together. Every preset names every one of these
    // keys, so `current` is the one whose keys all match. They touch no ui.*, checks.* or author setting.
    internal sealed record Preset(string Name, string Title, string Summary, (string Key, string Value)[] Set);

    static string Flag(bool on) => on ? "true" : "false";

    static (string Key, string Value)[] Style(bool apply, bool install, bool publish, bool references, bool commands) =>
    [
        ("autoApprove.apply", Flag(apply)), ("autoApprove.install", Flag(install)), ("autoApprove.publish", Flag(publish)), ("autoApprove.references", Flag(references)),
        ("autoApprove.deletes", "false"), ("autoApprove.dataDeletion", "false"),
        ("commands.install", Flag(commands)), ("commands.publish", Flag(commands)), ("commands.references", Flag(commands)),
    ];

    internal static readonly Preset[] Presets =
    [
        new("careful", "Careful", "The defaults: apply writes a staged copy, and agents ask before install, publish, references, deletes and data deletion.",
            Style(true, false, false, false, true)),
        new("solo", "Solo", "One developer on their own DEV: apply changes the module itself after a backup and install needs no question; agents still ask before publish, references, deletes and data deletion.",
            Style(true, true, false, false, true)),
        new("devfast", "Dev fast", "Solo, plus publish and reference refresh without asking (a personal DEV environment); agents still ask before deletes and data deletion.",
            Style(true, true, true, true, true)),
        new("readonly", "Read only", "Agents read and suggest only: install, publish and references commands are off and refused, and apply asks first.",
            Style(false, false, false, false, false)),
    ];

    // The preset whose keys all match the project's values; null when none does.
    internal static string? CurrentPreset(Values v) =>
        Presets.FirstOrDefault(p => p.Set.All(kv => v.Get(kv.Key) == kv.Value))?.Name;

    // One preset applied: the keys that change, the ones already so, the ones a lock keeps. Writes the file unless dryRun.
    internal static (string? Problem, Dictionary<string, string> Changed, List<string> Unchanged, List<string> Locked) ApplyPreset(string root, Preset preset, bool dryRun)
    {
        var changed = new Dictionary<string, string>();
        var unchanged = new List<string>();
        var locked = new List<string>();
        var current = Load(root);
        if (current.Error is not null) return (current.Error + " Fix or remove the file first. Nothing was changed.", changed, unchanged, locked);
        if (!dryRun && TurnOnRefusal(current, preset.Set) is { } refused) return (refused, changed, unchanged, locked);
        if (!dryRun && LoosenRefusal(root, current, preset.Set) is { } loosened) return (loosened, changed, unchanged, locked);
        foreach (var (key, value) in preset.Set)
        {
            var setting = Find(key)!;
            if (setting.Locked && value != setting.Default) { locked.Add(key); continue; }
            if (current.Get(key) == value) { unchanged.Add(key); continue; }
            changed[key] = value;
            current.Put(key, value);
        }
        if (!dryRun) Save(root, current);
        return (null, changed, unchanged, locked);
    }

    static JsonObject SetNode(IEnumerable<KeyValuePair<string, string>> pairs)
    {
        var node = new JsonObject();
        foreach (var (key, value) in pairs) node[key] = value;
        return node;
    }
    static JsonObject SetNode((string Key, string Value)[] pairs) => SetNode(pairs.Select(p => new KeyValuePair<string, string>(p.Key, p.Value)));

    // The answer of `oml config preset`: set, unchanged and locked are always there, empty or not.
    static JsonObject PresetReport(Preset preset, string file, Dictionary<string, string> changed, List<string> unchanged, List<string> locked, string? next) => new()
    {
        ["preset"] = preset.Name,
        ["file"] = file,
        ["set"] = SetNode(changed),
        ["unchanged"] = new JsonArray(unchanged.Select(k => (JsonNode)JsonValue.Create(k)!).ToArray()),
        ["locked"] = new JsonArray(locked.Select(k => (JsonNode)JsonValue.Create(k)!).ToArray()),
        ["next"] = next,
    };

    // The warning a setting's new value earns, or null.
    internal static string? Warning(Setting setting, string value) =>
        setting.Key == "code.requireTerminal" && value == "false"
            ? "code.requireTerminal is off: agents can now approve their own gated calls (install, publish, references) in oml code."
            : null;

    // The lines an agent follows. Only what differs from the default work is said, so a default project costs
    // almost nothing to read; the locked line is always there.
    internal static List<string> Profile(Values v, Func<string?>? detectAuthor = null)
    {
        var lines = new List<string>();
        if (DefaultsChangedNote(v) is { } changedDefaults) lines.Add(changedDefaults);
        string Join(IEnumerable<string> items) => string.Join(", ", items);
        var targets = v.List("ui.targets");
        var allTargets = Find("ui.targets")!.Choices!;
        if (targets.Length < allTargets.Length)
            lines.Add($"UI sizes: {Join(targets)} only. Do not design, screenshot or test for {Join(allTargets.Except(targets))}, and do not add styles for them.");
        var themes = v.List("ui.themes");
        if (themes.Length == 1)
            lines.Add($"Theme: {themes[0]} only. Do not write or check {(themes[0] == "light" ? "dark" : "light")} theme styles.");
        if (v.On("ui.rtl")) lines.Add("Right-to-left layouts are needed: check new UI in RTL.");
        if (!v.On("ui.accessibility")) lines.Add("Do not run accessibility checks unless the user asks.");
        if (v.On("ui.translations")) lines.Add("The module is multilingual: new texts need translations.");

        var skipped = new List<string>();
        var refused = new List<string>();   // oml refuses these commands
        if (v.Get("testing.browser") == "off") refused.Add("oml browser (page, run, record, look, sweep, diff, try)");
        if (!v.On("testing.scenarios")) refused.Add("oml test scenarios");
        if (!v.On("testing.data")) refused.Add("oml test data");
        if (refused.Count > 0) lines.Add($"Turned off for this project, oml refuses them; do not run or offer them unless the user asks in this task (--no-profile runs one once): {Join(refused)}.");
        if (v.Get("testing.browser") == "off") lines.Add("Do not look at the running app in any browser, your own included.");
        if (!v.On("checks.review")) skipped.Add("the oml review file");
        if (!v.On("checks.uiChecklist")) skipped.Add("oml doc ui-checklist");
        if (!v.On("checks.bestPractices")) skipped.Add("oml doc best-practices");
        if (!v.On("testing.uiPreview")) skipped.Add("the UI preview before building (golden rule 1)");
        var noRun = new List<string>();
        if (!v.On("testing.beforeInstall")) noRun.Add("oml validate --warnings and oml check --diff before oml install (oml install still refuses new validation errors)");
        if (skipped.Count > 0) lines.Add($"Turned off for this project, do not do or offer unless the user asks in this task: {Join(skipped)}.");
        if (noRun.Count > 0) lines.Add($"Skip these steps of the workflow unless the user asks: {Join(noRun)}.");

        if (!v.On("testing.ask")) lines.Add("Do not ask whether to test, about test scenarios or for the DEV URL. Run what testing.* leaves on, then end with one line: Not run: <what you skipped>.");
        var url = v.Get("testing.devUrl");
        if (url.Length > 0) lines.Add($"DEV URL of the app: {url}" + (v.On("testing.ask") ? "" : ". Build screen URLs from it."));
        else if (!v.On("testing.ask")) lines.Add("There is no DEV URL: skip the checks that need a running page and say so.");
        lines.Add(Author(v, detectAuthor) is { Length: > 0 } author ? $"Author for what you create: {author}."
            : "No author name could be found (the author setting, the Windows user name). Before the first change, ask the user which author name to write on what you create (once), then run oml config set author \"<name>\". With no answer, go on and do not ask again.");
        if (!v.On("ask.producerChoice")) lines.Add("When exactly one producer element matches, use it without asking; say which one you used.");

        if (v.On("lane.fast"))
            lines.Add("Fast lane: when the task changes only CSS values or texts of existing elements, do it in 2 tool calls (read the sheet or widget; spec check and apply). Report the staged file and the changed lines. No QA, review file, memory step or questions.");
        if (v.Get("testing.browser") == "agent")
            lines.Add("Browser: look at the app with your own built-in browser tool. Never start Edge, Chrome or Firefox from a shell. Use oml browser only for saved test runs the user asks for. When such a run stops at an act step (exit 3), do the step in your own browser with the snippet oml browser recorder prints, then oml browser cache save, as the run's JSON says.");
        if (v.Get("outsystems.mcpServer") is { Length: > 0 } studioMcp)
            lines.Add($"Service Studio MCP server (O11): {studioMcp}. oml pull, publish, references and studio already use it; call it yourself only for a step oml has no command for.");
        if (Qa.TestAccounts.Roles(v.File is null ? null : Path.GetDirectoryName(Path.GetDirectoryName(v.File))) is { Count: > 0 } roles)
            lines.Add($"Test accounts of the app, by role: {Join(roles)}. In a browser script log in with {{\"login\": \"<role>\"}}, or fill \"$account:<role>.username\" and \"$account:<role>.password\". Never read .oml/test-accounts.local.json and never ask for a password.");
        if (v.Get("outsystems.odcMcpServer") is { Length: > 0 } odcMcp)
            lines.Add($"OutSystems MCP server (ODC): {odcMcp}. Use it for ODC apps as skill/reference/odc.md says; ask before publish and deploy there too.");
        if (!v.On("code.use")) lines.Add("Do not use oml code; chain commands and use oml batch.");
        if (!v.On("memory.recall")) lines.Add("Do not run oml memory recall.");
        if (!v.On("memory.write")) lines.Add("Do not write project memory.");
        if (!v.On("docs.library")) lines.Add("Do not search the OutSystems docs library.");
        if (v.Paths("docs.folders") is { Length: > 0 } noteFolders)
            lines.Add($"The user's notes (read-only, never write there): {Join(noteFolders)}. oml doc --search also searches them (each hit names its source), oml memory recall and oml map brief add the top 2 as notes, and oml doc open \"[[Note#Heading]]\" or a hit's path opens one.");
        if (v.Get("project.prefix") is { Length: > 0 } projectPrefix)
            lines.Add($"Project prefix: {projectPrefix}. \"Pull all\" is oml studio pull --all --out modules and pulls only the applications whose name starts with it; --all --no-prefix pulls every application.");
        if (!v.On("map.use")) lines.Add("Do not use oml map.");

        var off = Commands.Where(c => !v.On(c.Key)).Select(c => c.Command).ToList();
        if (off.Count > 0)
            lines.Add($"Commands turned off for this project: {Join(off)}. They are refused, however they are called (--no-profile, oml mcp, oml code, oml batch). Do not run or offer them, and never turn them on yourself; name the step for the user to do in Service Studio.");
        if (!v.On("apply.autoLayout")) lines.Add("oml apply keeps the layout of flows that already exist. Do not add tidyFlows unless the user asks.");
        var migrate = new List<string>();
        if (!v.On("migrate.serverStore")) migrate.Add("no server store for session variables (they stay manual)");
        if (!v.On("migrate.mergeServerCalls")) migrate.Add("consecutive server calls are not merged");
        if (v.On("migrate.copyExposed")) migrate.Add("exposed REST and SOAP services are copied without asking");
        if (migrate.Count > 0) lines.Add($"oml migrate in this project: {Join(migrate)}.");
        lines.AddRange(Approvals(v));
        return lines;
    }

    // Install without asking, and install not turned off: oml apply then changes the module itself (no staged copy).
    internal static bool InPlace(Values v) => v.On("autoApprove.install") && v.On("commands.install");

    // The commands a project can turn off: setting, the command as an agent types it.
    static readonly (string Key, string Command)[] Commands =
    [
        ("commands.install", "oml install"), ("commands.publish", "oml publish"), ("commands.references", "oml references"), ("commands.pull", "oml pull"),
        ("commands.studio", "oml studio"), ("commands.migrate", "oml migrate"), ("commands.agents", "oml agents"), ("commands.upskill", "oml upskill"),
    ];

    // agents.models.<harness>.<tier>: the model id oml agents install writes into that harness's agent files for a tier (cheap
    // or mid). Empty: AgentFiles.EmptyModelMeans (claude: haiku; every other harness: the session's model). Only the person sets it.
    static IEnumerable<Setting> AgentModelSettings() =>
        from harness in AgentFiles.HarnessIds
        from tier in AgentFiles.Tiers
        select new Setting($"agents.models.{harness}.{tier}", "text", "", null,
            $"The model id for the {tier} tier in the {harness} agent files that oml agents install writes (a model name or id that harness accepts; empty: {AgentFiles.EmptyModelMeans(harness)}). Only the user sets it; an agent must not.", Max: 80);

    // The commands.* settings that are off in any project of the concern (Concern.AllOn: no profile turns nothing off, as
    // Gate has it; a profile that cannot be read turns every one off).
    internal static IEnumerable<string> OffCommands(Concern c) => Commands.Where(x => !c.AllOn(x.Key)).Select(x => x.Key);

    // The approval lines: what agents run without asking (autoApprove.* on) and what still needs a yes. A step whose command
    // is turned off is in neither.
    static IEnumerable<string> Approvals(Values v)
    {
        (string Key, string Step, string? Command)[] steps =
        [
            ("autoApprove.install", "install", "commands.install"), ("autoApprove.publish", "publish", "commands.publish"),
            ("autoApprove.references", "reference refresh", "commands.references"),
            ("autoApprove.deletes", "deleting an existing element", null),
            ("autoApprove.dataDeletion", "anything that changes or deletes production data", null),
        ];
        var live = steps.Where(s => s.Command is null || v.On(s.Command)).ToList();
        var free = live.Where(s => v.On(s.Key)).Select(s => s.Step).ToList();
        var asked = live.Where(s => !v.On(s.Key)).Select(s => s.Step).ToList();
        if (!v.On("autoApprove.apply")) yield return InPlace(v) ? "Ask before each oml apply: show the spec first." : "Ask before each oml apply: show the spec and the staged path first.";
        if (InPlace(v))
            yield return "Change modules in place: oml apply <module.oml> <spec.json> (no staged path). It backs the module up, refuses new errors and installs in one step; do not stage and then run oml install. oml review <backup> <module> shows the change.";
        free.Remove("install");   // said by the line above
        if (free.Count > 0)
            yield return $"Do not ask before {string.Join(", ", free)} (autoApprove, set by the user): run it when the task needs it, then report the exact command and its result.";
        if (asked.Count > 0) yield return $"Always ask before {string.Join(", ", asked)}: restate the exact command and wait for a yes.";
    }

    // The text the session-start hook gives to an agent; null when the project has no config file or the profile is off.
    internal static string? SessionText(string? cwd)
    {
        var v = Load(cwd);
        if (v.File is null || v.Error is not null || !v.On("hooks.sessionProfile")) return null;
        return "oml project profile (.oml/oml-config.json, set by the user; follow it: it overrides the defaults of the skill and AGENTS.md):\n- " + string.Join("\n- ", Profile(v));
    }

    // The author name for what oml creates or changes: the profile's `author`, else the detected name (AuthorDetect: the
    // Windows user name); "" when none is found.
    // detect: the detector (tests hand in their own; null means the Windows user name).
    internal static string Author(Values v, Func<string?>? detect = null) =>
        v.Get("author") is { Length: > 0 } configured ? configured : DefaultsOnly ? "" : (detect ?? AuthorDetect.Detect)() ?? "";

    // The project configuration as the mirrors Core and OmlCli.Shared read (InternalEnv): the Service Studio MCP
    // address, the author, the switches, output.format, usage.log and the rest. Every run sets or clears every mirror from the
    // project's file and nothing else: no environment variable of a person counts. A broken config file changes no value.
    // The switches (autoApprove.*, commands.*) are decisions, so they come from Concern: every project the line (args,
    // command first) could concern, fail closed.
    internal static void ApplyEnvironment(string[]? args = null)
    {
        var v = Load(null);
        var c = ConcernOf(args ?? []);
        void Set(string name, string? value) => InternalEnv.Set(name, value);
        Set(InternalEnv.Author, Author(v) is { Length: > 0 } author ? author : null);
        // Core reads it in FlowLayout.Apply: it leaves flows that existed before the apply as they are.
        Set(InternalEnv.FlowLayoutKeep, v.On("apply.autoLayout") ? null : "1");
        // Core reads them in Apply: deletes of existing elements and data-risk changes save without --user-approved.
        Set(InternalEnv.AutoApproveDeletes, c.AllOn("autoApprove.deletes") ? "1" : null);
        Set(InternalEnv.AutoApproveData, c.AllOn("autoApprove.dataDeletion") ? "1" : null);
        // Core reads it in Apply: with no staged path, oml apply changes the module itself (a backup first, as install does).
        Set(InternalEnv.AutoApproveInstall, c.AllOn("autoApprove.install") && c.AllOn("commands.install") ? "1" : null);
        // Core reads them in ProfileSteps: the next step of a command says what this project wants for publish and
        // references (run without asking, ask, or the user's step when the command is off).
        Set(InternalEnv.AutoApprovePublish, c.AllOn("autoApprove.publish") && c.AllOn("commands.publish") ? "1" : null);
        Set(InternalEnv.AutoApproveReferences, c.AllOn("autoApprove.references") && c.AllOn("commands.references") ? "1" : null);
        // studio: Core asks oml studio inside Service Studio itself (the JavaScript check of validate and apply), so the switch reaches it here too.
        var off = new[] { "install", "publish", "references", "studio" }.Where(x => !c.AllOn("commands." + x)).ToList();
        Set(InternalEnv.CommandsOff, off.Count > 0 ? string.Join(",", off) : null);
        var url = v.Get("outsystems.mcpServer");
        var uri = url.Length > 0 && Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed : null;
        Set(InternalEnv.StudioUrl, uri is null ? null : url);
        Set(InternalEnv.StudioPort, uri?.Port.ToString(CultureInfo.InvariantCulture)); // the token file is named after the port
        Set(InternalEnv.UsageLogOff, v.On("usage.log") && !UsageLog.Suppressed ? null : "1");
        Set(InternalEnv.Output, v.Get("output.format") is "json" or "human" ? v.Get("output.format") : null);
        Set(InternalEnv.AllowPublic, v.On("apply.allowPublic") ? "1" : null);
        Set(InternalEnv.StrictExpressions, v.On("apply.strictExpressions") ? "1" : null);
        Set(InternalEnv.ChainOff, v.On("batch.chainInMemory") ? null : "1");
        Set(InternalEnv.StoreMaxKb, v.Get("performance.storeMaxKb"));
        Set(InternalEnv.OpenWaitSeconds, v.Get("outsystems.openWaitSeconds"));
    }

    static string SizeOf(int width) => width < 600 ? "phone" : width < 1024 ? "tablet" : "desktop";

    // A command the project turned off (commands.*), refused: what the user and the agent are told.
    internal sealed record GateRefusal(string Error, string Setting, string Next);

    // The setting that guards these arguments (command first: commands.*, and docs.library for the library search), with the command as an agent types it; null
    // when none does.
    internal static (string Key, string Command)? GateOf(string[] args)
    {
        if (args.Length == 0) return null;
        var name = CliUsage.NewName(args[0]);
        if (name == "watch") return ("commands.studio", "oml watch");   // downloads through oml studio, as studio pull does
        // docs.library is not a command but a switch with the same rule (a setting turned off never runs, by any route): the library search.
        if (name == "doc" && args.Contains("--library") && args.Contains("--search")) return ("docs.library", "oml doc --search --library");
        // memory.recall and memory.write: the same. Recall is every command that gives records back to an agent as context (recall,
        // pack, graph, handoff, traps); write is every one that saves what was learned (add, retract, dream --import). list, show,
        // history and doctor are for people to look at the store, and init, dream --prepare and --status write no record: not guarded.
        if (name == "memory" && args.Length > 1)
        {
            var sub = args[1];
            if (sub is "recall" or "pack" or "graph" or "handoff" or "traps") return ("memory.recall", "oml memory " + sub);
            if (sub is "add" or "retract" || sub == "dream" && args.Contains("--import")) return ("memory.write", sub == "dream" ? "oml memory dream --import" : "oml memory " + sub);
        }
        // context.session: the project line is only given where the user turned it on, also when it is asked for by name.
        if (name == "context" && args.Contains("--session")) return ("context.session", "oml context --session");
        var command = Commands.FirstOrDefault(c => c.Command == "oml " + name);
        return command.Key is null ? null : command;
    }

    // The one gate of commands.*. Every route asks it (the launcher's dispatch, which oml mcp, oml code, the menu and
    // a warm worker's sender go through; Core's Cli.Run, which oml batch steps and the dashboard reach; the entries of
    // oml migrate), so a route nobody listed is still refused. --no-profile never
    // passes it, and neither does --help: only the launcher lets a line by that just prints its usage (Adjust, with
    // CommandTable.OnlyHelp, the predicate the launcher and Core print the usage by). Only the user turns a command on (TurnOnRefusal).
    // It fails closed: every project the line could concern is checked (Concern), and the first that has the switch off,
    // or a profile that cannot be read, refuses the line.
    internal static GateRefusal? Gate(string[] args, string? start = null) =>
        GateOf(args) is { } gate && ConcernOf(args, start).Off(gate.Key) is { } v ? GateIn(gate, args, v) : null;

    // The refusal by one project's profile, which has the switch off or cannot be read.
    static GateRefusal GateIn((string Key, string Command) gate, string[] args, Values v)
    {
        // A profile that cannot be read cannot say the command is on, so it does not run (breaking the file is no way past a gate).
        if (v.Error is not null)
            return new GateRefusal($"The project profile {v.ErrorFile ?? v.File} cannot be read, so {gate.Command} is not run: oml cannot tell whether {gate.Key} is off. {v.Error.Replace("; the defaults apply.", ".")}", gate.Key,
                "Ask the user to fix the file (oml config show names the problem) or to do this step in Service Studio or the environment's own pages. An agent must not change this file.");
        if (gate.Key == "docs.library")
            return new GateRefusal($"{gate.Key} is off {Where(v, gate.Key)}, so {gate.Command} is not run: the downloaded OutSystems docs are not searched.", gate.Key,
                $"Search oml's own docs without --library (oml doc --search \"<words>\"). Only the user turns it on ({TurnOnCommand(v, gate.Key)}); an agent must not change this setting.");
        if (gate.Key is "memory.recall" or "memory.write")
            return new GateRefusal($"{gate.Key} is off {Where(v, gate.Key)}, so {gate.Command} is not run: " + (gate.Key == "memory.recall" ? "project memory is not recalled." : "nothing is saved to project memory."), gate.Key,
                (gate.Key == "memory.recall" ? "Work without the project memory. " : "Do not save records; tell the user what you would have kept. ")
                + $"Only the user turns it on ({TurnOnCommand(v, gate.Key)}); an agent must not change this setting.");
        if (gate.Key.StartsWith("context.", StringComparison.Ordinal))
            return new GateRefusal($"{gate.Key} is off {Where(v, gate.Key)} (it is off by default), so {gate.Command} is not run: no project context is added on its own.", gate.Key,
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

    // Every folder whose project a line could concern; Load looks upwards from each. The folder the caller names (start),
    // the current folder and the one oml was started in (StartedIn); every --dir value in any form (--dir <v>, --dir=<v>,
    // a value that is empty or starts with -- included, past a literal --: a command's parser may read any of them, and
    // checking one more project only adds refusals). An empty value is the current folder.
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
            try { return Path.GetFullPath(string.IsNullOrWhiteSpace(f) ? Environment.CurrentDirectory : f).TrimEnd('\\', '/'); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException) { return "?" + f; }
        }
    }

    // Every --dir value of a line (command first), in order, as typed: --dir <next word, whatever it is> or --dir=<value>.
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

    // ---------------------------------------------------------------- the one reader of switches for a decision
    // Written once, applied everywhere: every decision oml takes from a profile (a command may run, a check or a size or a
    // theme is refused, a step runs without asking, a hook refuses, the warm workers or the code daemon run, oml code's
    // policy) reads it through a Concern: the profiles of every project the line could concern (GateFolders), fail closed.
    // A switch that lets something happen (commands.*, autoApprove.*, checks.*, performance.warm, ...) counts only when
    // every one of them has it on (AllOn); a guard (hooks.*, code.requireTerminal) counts when any has it on (AnyOn); a
    // list (ui.targets, ui.themes) offers only what all of them support (Common). A profile that cannot be read lets
    // nothing through and guards everything. A folder with no profile has the defaults, and no commands.* off (Gate).
    // Nothing outside this file reads a switch itself: tests/gate-check.ps1 greps src and fails on one.
    internal sealed class Concern
    {
        readonly List<Values> all;
        internal Concern(List<Values> all) => this.all = all;

        // No profile and no value for it: a command is on (only a file that says so turns one off).
        // testing.browser is a choice: only "off" turns it off.
        static bool OnIn(Values v, string key) => v.File is null && !v.IsSet(key) && key.StartsWith("commands.", StringComparison.OrdinalIgnoreCase)
            || (key == "testing.browser" ? v.Get(key) != "off" : v.On(key));

        // The project that keeps a switch from letting the line through: the first with it off or a profile that cannot be
        // read; null when every concerned project has it on.
        internal Values? Off(string key) => all.FirstOrDefault(v => v.Error is not null || !OnIn(v, key));
        internal bool AllOn(string key) => Off(key) is null;
        // What the profiles say about search.semantic (off, gated, on): "off" when any concerned profile says off or cannot be read, the narrowest value (gated before on) when every one set it, null when none says or only some do (SemanticModel).
        internal string? SaidChoice(string key) => all.Any(v => v.Error is not null || v.IsSet(key) && v.Get(key) == "off") ? "off" : all.Count > 0 && all.All(v => v.IsSet(key)) ? (all.Any(v => v.Get(key) == "gated") ? "gated" : "on") : null;
        // A guard: on when any concerned project has it on, or a profile that cannot be read.
        internal bool AnyOn(string key) => all.Any(v => v.Error is not null || OnIn(v, key));
        // The hook's external browser guard: a project that has the agent's browser and the guard on (or cannot be read).
        internal bool GuardsExternalBrowser => all.Any(v => v.Error is not null || v.Get("testing.browser") == "agent" && v.On("hooks.externalBrowser"));
        // The project that does not support this item of a list setting (or cannot be read); null when all do.
        internal Values? NotSupporting(string key, string item) => all.FirstOrDefault(v => v.Error is not null || !v.List(key).Contains(item));
        // The items of a list setting every concerned project supports, in the setting's order; none when a profile cannot be read.
        internal string[] Common(string key) => Find(key)!.Choices!.Where(item => NotSupporting(key, item) is null).ToArray();
        // The smallest value of a number setting among the concerned projects (how many warm workers, how long they idle).
        internal int Least(string key) => all.Min(v => int.TryParse(v.Get(key), CultureInfo.InvariantCulture, out var n) ? n : int.Parse(Find(key)!.Default, CultureInfo.InvariantCulture));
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
    internal static string? GateJson(string[] args) => Gate(args) is { } refusal ? JsonOutput.Serialize(GateOutput(refusal)) : null;

    // browser, test scenarios and test data follow the profile: a command whose testing.* setting is off is refused, and so is
    // a width or theme that ui.targets and ui.themes do not support, each with the reason (--no-profile skips this
    // once; it never skips a commands.* gate, see Gate). test scenarios runs in Core, so the launcher is the only place
    // that can refuse it. Returns the arguments to run, and the refusal (the JSON fields to print) or null.
    internal static (string[] Args, object? Refusal) Adjust(string[] args)
    {
        if (args.Length == 0) return (args, null);
        // A line the launcher's route only prints the usage for runs nothing, so the gate lets it by (CommandTable.OnlyHelp).
        if (!CommandTable.OnlyHelp(args) && Gate(args) is { } gated) return (args, GateOutput(gated));
        if (args[0] is not ("browser" or "qa") && args is not ["test", "scenarios" or "data", ..]) return (args, null);
        if (args.Contains("--no-profile")) return (args.Where(a => a != "--no-profile").ToArray(), null);
        if (CommandTable.OnlyHelp(args)) return (args, null);
        // Fail closed, as the gate: every project the line could concern (Concern), and a profile that cannot be read refuses.
        var c = ConcernOf(args);
        var command = args[0] == "test" ? "test " + args[1] : args[0];
        static string Unreadable(Values v, string what) =>
            $"The project profile {v.ErrorFile ?? v.File} cannot be read, so {what}: oml cannot tell what the project allows. {v.Error!.Replace("; the defaults apply.", ".")} Ask the user to fix the file (oml config show names the problem), or add --no-profile when the user asked for this in this task.";
        // Only the commands that do the check: browser start, stop and the bare browser only manage the browser session.
        var check = args[0] == "test" ? (args[1] == "data" ? "testing.data" : "testing.scenarios") : args.Length > 1 && args[1] is "page" or "run" or "record" or "look" or "sweep" or "diff" or "try" ? "testing.browser" : null;
        if (check is not null && c.Off(check) is { } off)
            return (args, new
            {
                error = off.Error is not null ? Unreadable(off, $"oml {command} is not run")
                : $"{check} is off {Where(off, check)}, so oml {command} is not run. Turn it on with {(check == "testing.browser" ? $"oml config set {check} oml" : TurnOnCommand(off, check))}, or add --no-profile to run it once when the user asked for it in this task."
            });
        string? Value(string option) => System.Array.IndexOf(args, option) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        if (Value("--width") is { } w && int.TryParse(w, CultureInfo.InvariantCulture, out var width) && c.NotSupporting("ui.targets", SizeOf(width)) is { } narrow)
            return (args, new
            {
                error = narrow.Error is not null ? Unreadable(narrow, $"--width {width} is not used")
                : $"--width {width} is a {SizeOf(width)} size, and this project supports only {string.Join(", ", narrow.List("ui.targets"))} (ui.targets in {narrow.FileOf("ui.targets") ?? "the defaults"}). To test this size, add the target: oml config set ui.targets {string.Join(",", narrow.List("ui.targets").Append(SizeOf(width)))} (then run this command again). Or leave --width out."
            });
        if (Value("--theme") is { } theme && theme is "light" or "dark" && c.NotSupporting("ui.themes", theme) is { } plain)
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
    internal static readonly string DashboardToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
    [ThreadStatic] static bool fromDashboard;
    // Set while `oml config` runs from the command line (Run), not the menu's settings screen.
    [ThreadStatic] static bool askAtTerminal;

    // True only inside the in-process menu unit tests (MenuTests), whose scripted keys stand for a person; no command line sets it.
    internal static bool PersonInSelfTest;

    internal static bool PersonAtTerminal() =>
        fromDashboard || PersonInSelfTest || !McpServer.Active && !Console.IsInputRedirected && !Console.IsOutputRedirected && !Prompt.AgentSession();

    // The refusal when these changes would turn a commands.* gate on and no person asks for it; null otherwise. Turning
    // one off, or setting one that is already on, is always allowed.
    internal static string? TurnOnRefusal(Values current, IEnumerable<(string Key, string Value)> changes)
    {
        var on = changes.Where(c => c.Key.StartsWith("commands.", StringComparison.OrdinalIgnoreCase) && c.Value == "true" && !current.On(c.Key)).Select(c => c.Key).ToList();
        if (on.Count == 0 || fromDashboard) return null;
        if (PersonAtTerminal())
        {
            // An agent can drive a real terminal too (an editor's terminal tool), so oml config set asks the person to
            // type the answer. The menu's own screen does not ask: the person's Enter on the setting is the answer there.
            if (!askAtTerminal) return null;
            var answer = Prompt.Ask($"{string.Join(", ", on)}: the user turned this off for {current.FileOf(on[0])}. Only the user turns it on; type on to turn it on, anything else keeps it off:");
            return answer?.Trim().Equals("on", StringComparison.OrdinalIgnoreCase) == true ? null : $"{string.Join(", ", on)} stays off (the answer was not on). Nothing was changed.";
        }
        return $"{string.Join(", ", on)} would turn a command on that the user turned off ({current.FileOf(on[0])}), and only the user does that: at their own terminal ({TurnOnCommand(current, on[0])}) or in the Settings page of a dashboard they started themselves (oml dashboard at their terminal). An agent must not change this setting. Nothing was changed.";
    }

    public static int Run(string[] args)
    {
        if (args is ["--help" or "-h"]) { Console.WriteLine(CliUsage.For("config")); return 0; }
        string? dir = null;
        var dryRun = false;
        var rest = new List<string>();
        string? token = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--dir" && i + 1 < args.Length) dir = args[++i];
            else if (args[i] == "--dry-run") dryRun = true;
            else if (args[i] == "--from-dashboard" && i + 1 < args.Length) token = args[++i];
            else rest.Add(args[i]);
        }
        // An option this command does not take is refused, never ignored: `config set k v --dry-run` must not write.
        var takesDryRun = rest is ["preset", ..];
        if (dryRun && !takesDryRun)
            return Fail($"Unknown option --dry-run for oml config{(rest.Count > 0 ? " " + rest[0] : "")}. Valid options: --dir <project folder>. Nothing was changed.", Usage);
        foreach (var word in rest)
        {
            if (!word.StartsWith("--", StringComparison.Ordinal) || word is "--help") continue;
            var valid = takesDryRun ? "--dir <project folder>, --dry-run" : "--dir <project folder>";
            return Fail(word is "--dir" or "--from-dashboard" ? $"{word} needs a value. Nothing was changed."
                : $"Unknown option {word} for oml config{(rest.Count > 0 && !rest[0].StartsWith("--", StringComparison.Ordinal) ? " " + rest[0] : "")}. Valid options: {valid}. Nothing was changed.", Usage);
        }
        if (token is not null && token != DashboardToken)
            return Fail("--from-dashboard is for the dashboard's own Settings page; its proof is valid only inside that dashboard. Nothing was changed.");
        var previous = fromDashboard;
        fromDashboard = token is not null;
        askAtTerminal = true;
        try { return RunConfig(rest, dir, dryRun); }
        finally { fromDashboard = previous; askAtTerminal = false; }
    }

    static int RunConfig(List<string> rest, string? dir, bool dryRun)
    {
        if (dir is not null && !Directory.Exists(dir)) return Fail($"Folder not found: {dir}");
        var start = Path.GetFullPath(dir ?? Environment.CurrentDirectory);
        // The folder a write goes to: the project root, or the folder itself when it has no file yet.
        var target = RootOf(start) ?? start;
        var targetFile = PathIn(target);
        switch (rest)
        {
            case []:
                var v = Load(start);
                var summary = ProfileSteps.Summary(v.On).ToList();
                TerminalOutput.PrintObject(new
                {
                    summary,
                    profile = Profile(v),
                    file = v.File,
                    error = v.Error,
                    problems = v.Problems.Count == 0 ? null : v.Problems,
                    oldGlobal = OldGlobalNote(v),
                    note = v.File is null ? "No .oml/oml-config.json here or above: these are the defaults. oml config init writes the file."
                        : Path.GetFileName(v.File) == LegacyFileName ? $"{v.File} is the older name: oml config init renames it to {FileName}, and oml config set writes the new name." : null,
                });
                return v.Error is null ? 0 : 1;
            case ["show"]:
                var all = Load(start);
                TerminalOutput.PrintObject(new
                {
                    file = all.File ?? targetFile + " (not there yet)",
                    error = all.Error,
                    problems = all.Problems.Count == 0 ? null : all.Problems,
                    oldGlobal = OldGlobalNote(all),
                    defaultsChanged = DefaultsChangedNote(all),
                    ignoredVariables = RemovedVariables.Lines() is { Count: > 0 } ignored ? ignored : null,
                    settings = Settings.Select(s => new
                    {
                        key = s.Key,
                        value = all.Get(s.Key),
                        source = all.Origin(s.Key),
                        @default = all.Get(s.Key) == s.Default ? null : s.Default,
                        choices = s.Kind switch { "bool" => "on, off", "text" => null, "number" => $"a whole number from {s.Min} to {s.Max}", "url" or "url-local" => "an address, or \"\" to clear it", "paths" => "one or more folders (oml config set docs.folders <folder> [<folder> ...]); \"\" clears the list", _ => string.Join(", ", s.Choices!) + (s.Kind == "list" ? " (one or more, comma-separated)" : "") },
                        locked = s.Locked ? true : (bool?)null,
                        about = s.About,
                    }),
                    next = "oml config set <key> <value> changes one; agents read the result with oml config.",
                });
                return all.Error is null ? 0 : 1;
            case ["example"]:
                Console.Write(Example());
                return 0;
            case ["presets"]:
                var known = Load(start);
                // Built as a tree: PrintObject drops empty values, and `current` null and empty lists belong to the shape.
                TerminalOutput.PrintNode(new JsonObject
                {
                    ["presets"] = new JsonArray(Presets.Select(p => (JsonNode)new JsonObject { ["name"] = p.Name, ["title"] = p.Title, ["summary"] = p.Summary, ["set"] = SetNode(p.Set) }).ToArray()),
                    ["current"] = CurrentPreset(known),
                });
                return known.Error is null ? 0 : 1;
            case ["preset", var presetName]:
            {
                if (Presets.FirstOrDefault(p => p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase)) is not { } chosenPreset)
                    return Fail($"Unknown preset '{presetName}'. The presets are {string.Join(", ", Presets.Select(p => p.Name))}.", "oml config presets lists them with what each sets.");
                var (presetProblem, presetChanged, presetSame, presetLocked) = ApplyPreset(target, chosenPreset, dryRun);
                if (presetProblem is not null) return Fail(presetProblem);
                TerminalOutput.PrintNode(PresetReport(chosenPreset, targetFile, presetChanged, presetSame, presetLocked,
                    dryRun ? $"Dry run: nothing was written. oml config preset {chosenPreset.Name} writes it." : "Agents see it in a new session (the session-start hook), or at once with oml config."));
                return 0;
            }
            case ["preset"]:
                return Fail($"Name a preset: {string.Join(", ", Presets.Select(p => p.Name))}. {Usage}");
            case ["init"]:
                if (File.Exists(targetFile)) return Fail($"{targetFile} exists.", "Change it with oml config set <key> <value>, or edit the file.");
                var old = Load(target);   // an older .oml/config.json: its values move to the new file
                if (old.Error is not null) return Fail(old.Error, "Fix or remove the file first. Nothing was changed.");
                var copied = CopyOldGlobal(old);
                FillAuthor(old);
                Save(target, old);
                TerminalOutput.PrintObject(new { file = targetFile, copiedFromOldGlobal = OldGlobalCopiedNote(copied), next = "Edit the file or use oml config set <key> <value>. oml config show explains every setting." });
                return 0;
            case ["set"] or ["set", _] when Prompt.Person():
            {
                var asked = rest.Count > 1 ? rest[1] : Prompt.Ask("Setting (such as ui.targets or testing.browser; oml config show lists them), or a work style: " + string.Join(", ", Presets.Select(p => p.Name)));
                if (asked is not null && Presets.FirstOrDefault(p => p.Name.Equals(asked, StringComparison.OrdinalIgnoreCase)) is { } asPreset)
                {
                    Prompt.Same($"oml config preset {asPreset.Name}");
                    var (askedProblem, askedChanged, askedSame, askedLocked) = ApplyPreset(target, asPreset, false);
                    if (askedProblem is not null) return Fail(askedProblem);
                    TerminalOutput.PrintNode(PresetReport(asPreset, targetFile, askedChanged, askedSame, askedLocked, null));
                    return 0;
                }
                if (asked is null || Find(asked) is not { } chosen) return Fail(asked is null ? "Nothing was changed." : UnknownSetting(asked), "oml config show lists the settings.");
                Console.WriteLine(TerminalColors.Paint("  " + chosen.About, TerminalColors.Dim));
                var now = Load(target).Get(chosen.Key);
                var value = chosen.Kind switch
                {
                    "bool" => Prompt.Choose(chosen.Key, [("on", ""), ("off", "")], now == "true" ? "on" : "off"),
                    "choice" => Prompt.Choose(chosen.Key, chosen.Choices!.Select(c => (c, "")).ToList(), now),
                    "list" => Prompt.Ask($"{chosen.Key}: one or more of {string.Join(", ", chosen.Choices!)}, comma-separated", now),
                    _ => Prompt.Ask(chosen.Key, now),
                };
                if (value is null) return Fail("Nothing was changed.");
                Prompt.Same($"oml config set {chosen.Key} {(value.Contains(' ') ? $"\"{value}\"" : value)}");
                var (askedBad, askedHint, askedSaved, askedCurrent) = Change(target, chosen, value);
                if (askedBad is not null) return Fail(askedBad, askedHint);
                if (Warning(chosen, askedSaved) is { } askedWarning) Console.Error.WriteLine("oml config: " + askedWarning);
                TerminalOutput.PrintObject(new { file = targetFile, key = chosen.Key, value = askedSaved, profile = Profile(askedCurrent!), warning = Warning(chosen, askedSaved) });
                return 0;
            }
            case ["set", var key, .. var words] when words.Count > 0:
                if (Find(key) is not { } setting) return Fail(UnknownSetting(key), "oml config show lists the settings.");
                var (bad, hint, saved, current) = Change(target, setting, string.Join(setting.Kind == "list" ? "," : setting.Kind == "paths" ? "|" : " ", words));
                if (bad is not null) return Fail(bad, hint);
                if (Warning(setting, saved) is { } warning) Console.Error.WriteLine("oml config: " + warning);
                TerminalOutput.PrintObject(new { file = targetFile, key = setting.Key, value = saved, profile = Profile(current!), warning = Warning(setting, saved), note = "Agents see it in a new session (the session-start hook), or at once with oml config." });
                return 0;
            default:
                return Fail($"Unknown or incomplete config command. {Usage}" + (rest.FirstOrDefault() == "set" ? " A person can add --ask to be asked for the setting and its value." : ""));
        }
    }

    // One change, validated and saved: the path of `oml config set` and of the menu's settings editor, so both follow the
    // same rules. Problem is null when the file was written; Saved is then the values as written.
    internal static (string? Problem, string? Hint, string Value, Values? Saved) Change(string root, Setting setting, string text)
    {
        if (Normalize(setting, text, out var value) is { } problem) return ($"{setting.Key}: {problem}", null, value, null);
        if (setting.Locked && value != setting.Default) return ($"{setting.Key} cannot be turned off.", setting.About, value, null);
        var current = Load(root);
        if (current.Error is not null) return (current.Error, "Fix or remove the file first. Nothing was changed.", value, null);
        if (TurnOnRefusal(current, [(setting.Key, value)]) is { } refused) return (refused, $"{setting.Key}: {setting.About}", value, null);
        if (LoosenRefusal(root, current, [(setting.Key, value)]) is { } loosened) return (loosened, $"{setting.Key}: {setting.About}", value, null);
        if (setting.Key.StartsWith("agents.models.", StringComparison.Ordinal) && !fromDashboard && !PersonAtTerminal())
            return ($"{setting.Key} names the model of the agent files, and only the user sets it: at their own terminal (oml config set {setting.Key} \"<id>\") or in the Settings page of a dashboard they started themselves. An agent must not change this setting. Nothing was changed.", setting.About, value, null);
        current.Put(setting.Key, value);
        Save(root, current);
        return (null, null, value, current);
    }

    static int Fail(string message, string? hint = null)
    {
        TerminalOutput.PrintObject(new { error = message, hint });
        return 2;
    }

    // Every setting with its default and a comment, as .oml/oml-config.json takes it (comments are allowed there): a
    // file to copy and change. docs/oml-config.example.jsonc is this text (the same writer as the project's file).
    internal static string Example() => Render(new Values(), example: true);

    const string ExampleHeader =
        "// .oml/oml-config.json: every setting with its default. Copy it, change what you need, delete the rest.\n"
        + "// Comments are allowed. oml config show explains each setting; oml config prints what agents follow.\n";
    const string FileHeader =
        "// .oml/oml-config.json: the settings of this project. Every setting is here with its value and what it does.\n"
        + "// Comments are allowed. oml rewrites this file whenever a setting changes (oml config set, the dashboard) and keeps\n"
        + "// only its own comments, so write your notes somewhere else. oml config show explains each setting.\n";

    static string Quote(string text) => JsonSerializer.Serialize(text, JsonOutput.Relaxed);

    static string JsonValueOf(Setting s, string value) => s.Kind switch
    {
        "bool" => value == "true" ? "true" : "false",
        "number" => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture).ToString(System.Globalization.CultureInfo.InvariantCulture),
        "paths" => "[" + string.Join(", ", value.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(Quote)) + "]",
        "list" => "[" + string.Join(", ", value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Quote)) + "]",
        _ => Quote(value),
    };

    static string CommentOf(Setting s)
    {
        var choices = s.Kind switch { "choice" or "list" => " One" + (s.Kind == "list" ? " or more" : "") + " of: " + string.Join(", ", s.Choices!) + ".", "number" => $" A whole number from {s.Min} to {s.Max}.", _ => "" };
        return s.About + choices;
    }

    // The whole text of the project's file: every setting (locked ones too) with its value from `values` and a comment line
    // above it, grouped by the first part of its key (a group stands where its first setting is), then the keys oml does not
    // know, kept as they are. "omlVersion" is the oml that wrote the file (always this oml's): a later oml
    // compares it with the defaults snapshot to tell the person which defaults changed since (DefaultsChangedNote).
    // example: the file `oml config example` prints (every default, no stamp, its own header).
    internal static string Render(Values values, bool example = false)
    {
        var b = new System.Text.StringBuilder();
        b.Append(example ? ExampleHeader : FileHeader);
        b.Append("{\n  \"version\": 1");
        if (!example) b.Append(CultureInfo.InvariantCulture, $",\n  \"omlVersion\": {Quote(CurrentVersion)}");
        var order = new List<string>();
        var groups = new Dictionary<string, List<Setting>>(StringComparer.Ordinal);
        foreach (var s in Settings)
        {
            var dot = s.Key.IndexOf('.');
            var g = dot < 0 ? s.Key : s.Key[..dot];
            if (!groups.TryGetValue(g, out var list)) { order.Add(g); groups[g] = list = []; }
            list.Add(s);
        }
        foreach (var g in order)
        {
            var list = groups[g];
            if (list.Count == 1 && list[0].Key == g)
            {
                b.Append(CultureInfo.InvariantCulture, $",\n\n  // {CommentOf(list[0])}\n  {Quote(g)}: {JsonValueOf(list[0], values.Get(g))}");
                continue;
            }
            b.Append(CultureInfo.InvariantCulture, $",\n\n  {Quote(g)}: {{");
            for (var i = 0; i < list.Count; i++)
                b.Append(CultureInfo.InvariantCulture, $"{(i > 0 ? "," : "")}\n    // {CommentOf(list[i])}\n    {Quote(list[i].Key[(g.Length + 1)..])}: {JsonValueOf(list[i], values.Get(list[i].Key))}");
            b.Append("\n  }");
        }
        if (!example && values.Unknown.Count > 0)
        {
            b.Append(",\n\n  // Keys oml does not know: kept as they are.");
            for (var i = 0; i < values.Unknown.Count; i++)
                b.Append(CultureInfo.InvariantCulture, $"{(i > 0 ? "," : "")}\n  {Quote(values.Unknown[i].Key)}: {(values.Unknown[i].Value?.ToJsonString(JsonOutput.Relaxed) ?? "null")}");
        }
        b.Append("\n}\n");
        return b.ToString();
    }

    // Writes the whole file again (Render), and removes the older .oml/config.json: its values are in the new file now.
    internal static void Save(string root, Values values)
    {
        var file = PathIn(root);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, Render(values));
        values.OmlVersion = CurrentVersion;   // the file says it now, so the notice of changed defaults is gone
        if (File.Exists(LegacyPathIn(root))) File.Delete(LegacyPathIn(root));
    }

    // ---------------------------------------------------------------- defaults of every version
    // config-defaults.json (embedded) holds the defaults of each oml version that changed one: { "2.7.0": { "<key>": "<value>", ... } }
    // with every setting, the value in its stored form (Values.Get). tests: the unit test Snapshot (ConfigTests) fails when Settings and the entry of this
    // version differ (or, with no entry for this version, when they differ from the newest older entry). A file stamped by an
    // older oml (omlVersion) gets a notice of the defaults that changed since (DefaultsChangedNote); no value is changed.

    internal static string CurrentVersion => CreateCommand.OmlVersion;

    // Today's defaults, as a snapshot entry.
    internal static Dictionary<string, string> CurrentDefaults() => Settings.ToDictionary(s => s.Key, s => s.Default, StringComparer.OrdinalIgnoreCase);

    static SortedDictionary<Version, Dictionary<string, string>>? snapshots;

    // Every version in the embedded snapshot, oldest first.
    internal static SortedDictionary<Version, Dictionary<string, string>> Snapshots()
    {
        if (snapshots is not null) return snapshots;
        var all = new SortedDictionary<Version, Dictionary<string, string>>();
        using var stream = typeof(ProjectConfig).Assembly.GetManifestResourceStream("OmlCli.config-defaults.json");
        if (stream is not null && JsonNode.Parse(stream) is JsonObject root)
            foreach (var (name, node) in root)
                if (Version.TryParse(name, out var version) && node is JsonObject entry)
                    all[version] = Translate(entry.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "", StringComparer.OrdinalIgnoreCase));
        return snapshots = all;
    }

    // An entry written before the test settings moved into testing.*, in today's keys (the entry of a shipped version keeps the
    // keys that version had; the same ResolveLegacy that reads an old file reads it). An entry with no old key stays as it is.
    internal static Dictionary<string, string> Translate(Dictionary<string, string> entry)
    {
        var old = entry.Where(kv => Renamed.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        if (old.Count == 0) return entry;
        var result = entry.Where(kv => !old.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in ResolveLegacy(old)) result[key] = value;
        return result;
    }

    // The defaults the oml of `version` had: the newest snapshot entry that is not newer than it (versions that changed no
    // default have no entry); null for a version older than the first entry or one that is no version.
    internal static Dictionary<string, string>? DefaultsFor(string? version) =>
        Version.TryParse(version, out var wanted) ? Snapshots().Where(e => e.Key <= wanted).Select(e => e.Value).LastOrDefault() : null;

    // What is wrong between Settings and the snapshot: null when they agree. The entry of this version must equal today's
    // defaults; without one, today's defaults must equal the newest older entry.
    internal static string? SnapshotProblem()
    {
        var now = CurrentDefaults();
        var all = Snapshots();
        var current = Version.Parse(CurrentVersion);
        var entry = all.TryGetValue(current, out var own) ? own : all.Where(e => e.Key < current).Select(e => e.Value).LastOrDefault();
        var where = all.ContainsKey(current) ? $"the entry {CurrentVersion}" : "the newest older entry";
        if (entry is null) return $"config-defaults.json has no entry for {CurrentVersion} or older. Add the entry \"{CurrentVersion}\" with: {SnapshotEntryText()}";
        var differing = now.Where(kv => !entry.TryGetValue(kv.Key, out var was) || was != kv.Value).Select(kv => kv.Key)
            .Concat(entry.Keys.Where(k => !now.ContainsKey(k))).ToList();
        return differing.Count == 0 ? null : $"Settings and {where} of config-defaults.json differ in {string.Join(", ", differing)}. Add or replace the entry \"{CurrentVersion}\" with: {SnapshotEntryText()}";
    }

    // The entry to put in config-defaults.json for this version.
    internal static string SnapshotEntryText() =>
        "{ " + string.Join(", ", CurrentDefaults().Select(kv => $"{Quote(kv.Key)}: {Quote(kv.Value)}")) + " }";

    // The file was written by an older oml than this one (it has a stamp, and the stamp is older).
    internal static bool WrittenByOlder(Values v) => Version.TryParse(v.OmlVersion, out var was) && Version.TryParse(CurrentVersion, out var now) && was < now;

    // For a file written by an older oml: the settings whose default changed since that oml (old default, new default, and the
    // file's value, null when the file does not set the key, so the new default applies). oml changes no value of a file by
    // itself; this only feeds the notice. Empty for a file with no stamp, one written by this oml, or a version before the
    // first snapshot entry. Old keys are in today's keys (Snapshots translates them).
    internal static List<(string Key, string OldDefault, string NewDefault, string? Yours)> ChangedDefaults(Values v) =>
        !WrittenByOlder(v) || DefaultsFor(v.OmlVersion) is not { } old ? [] : ChangedAgainst(v, old);

    // The same against a given set of old defaults (the test hands in one).
    internal static List<(string Key, string OldDefault, string NewDefault, string? Yours)> ChangedAgainst(Values v, Dictionary<string, string> old)
    {
        var result = new List<(string, string, string, string?)>();
        foreach (var s in Settings)
            if (old.TryGetValue(s.Key, out var was) && was != s.Default)
                result.Add((s.Key, was, s.Default, v.IsSet(s.Key) ? v.Get(s.Key) : null));
        return result;
    }

    // The notice for a file that an older oml wrote and whose defaults changed since; null when there is nothing to say.
    // It goes away with the next write, which stamps the file with this oml's version.
    // old: the old defaults to compare with (the test hands in a set); null means the snapshot entry of the file's stamp.
    internal static string? DefaultsChangedNote(Values v, Dictionary<string, string>? old = null)
    {
        if (v.File is null || v.Error is not null) return null;
        var changed = old is null ? ChangedDefaults(v) : WrittenByOlder(v) ? ChangedAgainst(v, old) : [];
        if (changed.Count == 0) return null;
        static string Show(Setting s, string value) => s.Kind == "bool" ? (value == "true" ? "on" : "off") : value.Length == 0 ? "\"\"" : value;
        var parts = changed.Select(c =>
        {
            var s = Find(c.Key)!;
            return $"{c.Key} {Show(s, c.OldDefault)} -> {Show(s, c.NewDefault)} ({(c.Yours is null ? "not in your file: the new default applies" : "yours: " + Show(s, c.Yours))})";
        });
        return $"oml {CurrentVersion} changed the default of {changed.Count} setting{(changed.Count == 1 ? "" : "s")} since this file was written ({v.OmlVersion}): {string.Join(", ", parts)}. "
            + $"Your values were not changed. Look at {v.File} and change any you want: oml config set <key> <value>, or the dashboard Settings page. This note goes away after the next change to the file.";
    }

    // ---------------------------------------------------------------- the old per-user file
    // oml 2.4 to 2.7 read %APPDATA%\oml-cli\oml-config.json for every project. Settings are per project only now: that file is
    // never read for a setting, never written and never deleted. oml create and oml config init copy its non-default values into
    // the new project's file once, and oml config says which keys of it differ from the project's. APPDATA from the environment
    // first (as oml doctor --install does), so a test can point it at a scratch folder.

    internal static string OldGlobalPath() =>
        Path.Combine(Locations.RoamingApp, "oml-cli", FileName);

    // The values of the old file, or null when it is not there or cannot be read.
    static Values? ReadOldGlobal()
    {
        if (DefaultsOnly) return null;
        try
        {
            var file = OldGlobalPath();
            if (!File.Exists(file)) return null;
            var old = new Values { File = file };
            ReadFile(old, file);
            return old.Error is null ? old : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    // The command that sets a key to a value, as oml config set takes it.
    internal static string SetCommand(Setting s, string value)
    {
        var words = s.Kind switch
        {
            "bool" => value == "true" ? "on" : "off",
            "paths" => string.Join(" ", value.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(f => $"\"{f}\"")),
            _ => value.Length == 0 || value.Any(char.IsWhiteSpace) ? $"\"{value}\"" : value,
        };
        return $"oml config set {s.Key} {(words.Length == 0 ? "\"\"" : words)}";
    }

    // New project: the old file's non-default values the project does not set yet go into `target`. Returns what was copied.
    internal static List<(string Key, string Value)> CopyOldGlobal(Values target)
    {
        var copied = new List<(string, string)>();
        if (ReadOldGlobal() is not { } old) return copied;
        foreach (var s in Settings)
            if (old.IsSet(s.Key) && old.Get(s.Key) != s.Default && !target.IsSet(s.Key)) { target.Put(s.Key, old.Get(s.Key)); copied.Add((s.Key, old.Get(s.Key))); }
        return copied;
    }

    internal static string? OldGlobalCopiedNote(List<(string Key, string Value)> copied) =>
        copied.Count == 0 ? null
        : $"Copied from the old global config {OldGlobalPath()} (it is no longer read; oml never changes or deletes it): {string.Join(", ", copied.Select(c => $"{c.Key} = {c.Value}"))}.";

    // One line for oml config: the old file exists and holds values that differ from this project's, with the commands that
    // take them over. Null when there is no old file or nothing differs.
    internal static string? OldGlobalNote(Values project)
    {
        if (ReadOldGlobal() is not { } old) return null;
        var differing = Settings.Where(s => old.IsSet(s.Key) && old.Get(s.Key) != project.Get(s.Key)).ToList();
        if (differing.Count == 0) return null;
        return $"The old global config {OldGlobalPath()} is no longer read (settings are per project). It held values that differ from this project's: "
            + string.Join(", ", differing.Select(s => $"{s.Key} = {old.Get(s.Key)} (here: {project.Get(s.Key)})"))
            + ". To take them over: " + string.Join("; ", differing.Select(s => SetCommand(s, old.Get(s.Key)))) + ".";
    }

    // A project file made by oml create or oml config init gets the detected author name when it has none.
    internal static void FillAuthor(Values v)
    {
        if (v.Get("author").Length == 0 && !DefaultsOnly && AuthorDetect.Detect() is { } name && Normalize(Find("author")!, name, out var clean, fromFile: true) is null) v.Put("author", clean);
    }
}
