using System.Globalization;

namespace OmlCli.Project;

static partial class ProjectConfig
{
    // Max: the longest value a text setting takes, or the largest value of a number; Min: the smallest value of a
    // number.
    internal sealed record Setting(
        string Key,
        string Kind,
        string Default,
        string[]? Choices,
        string About,
        bool Locked = false,
        int Max = 300,
        int Min = 0);

    // Kind: bool, choice (one of Choices), list (comma-separated, each one of Choices), number (a whole number from Min
    // to Max) or text.
    internal static readonly Setting[] Settings =
    [
        new(
            "ui.targets",
            "list",
            "desktop,tablet,phone",
            ["desktop", "tablet", "phone"],
            "Screen sizes the project supports. Agents design and test only these."),
        new(
            "ui.themes",
            "list",
            "light,dark",
            ["light", "dark"],
            "Themes the project supports. Agents write and check styles only for these."),
        new("ui.rtl", "bool", "false", null, "Right-to-left layouts are needed."),
        new("ui.accessibility", "bool", "true", null, "Check contrast, labels and keyboard use for new UI."),
        new("ui.translations", "bool", "false", null, "New texts need translations (the module is multilingual)."),
        new(
            "testing.browser",
            "choice",
            "oml",
            ["oml", "agent", "off"],
            "Who looks at the app in a browser: oml (agents use oml browser), agent (agents use their own built-in browser, and the hook refuses shell starts of Edge, Chrome and Firefox while hooks.externalBrowser is on) or off (oml refuses oml browser page, run, record, look, sweep, diff and try, and agents do not look at the app); oml enforces off, the hook enforces agent."),
        new(
            "testing.uiPreview",
            "bool",
            "true",
            null,
            "Before building UI, agents show a preview injected into the running app and build after the user's yes (golden rule 1); guidance for agents only, oml does not enforce it."),
        new(
            "testing.scenarios",
            "bool",
            "true",
            null,
            "Agents offer oml test scenarios after a change; oml refuses oml test scenarios when it is off."),
        new(
            "testing.data",
            "bool",
            "true",
            null,
            "Agents use oml test data to prepare and clean up test records; oml refuses oml test data when it is off, and cleanup still needs autoApprove.dataDeletion."),
        new(
            "testing.beforeInstall",
            "bool",
            "true",
            null,
            "Before oml install, agents run oml validate --warnings and oml check --diff on the staged file and fix what is new; guidance for agents only, because oml install itself always refuses new validation errors, whatever this says."),
        new(
            "testing.ask",
            "bool",
            "true",
            null,
            "Agents may ask whether to test, about test scenarios and for the DEV URL; off: they decide from testing.*, never ask, and end with one line \"Not run: ...\"; guidance for agents only."),
        new(
            "testing.devUrl",
            "text",
            "",
            null,
            "Base URL of the app in DEV, such as https://dev.example.com/Orders; agents build screen URLs from it, and oml does not read it."),
        new(
            "testing.dataUrl",
            "url",
            "",
            null,
            "Address of the test-data API in a DEV environment, such as https://dev.example.com/OrdersTestData/rest/TestDataApi (oml test data module builds it). oml test data calls only this address, and only on a host you allowed with oml test data allow. The API has no key: it is for DEV only."),
        new(
            "testing.dataHosts",
            "text",
            "",
            null,
            "DEV hosts, comma-separated, that oml test data may call without a per-host oml test data allow, such as dev.example.com,dev2.example.com. Set it once for the project. Only DEV environments: the test-data API has no key. Plain http stays refused outside localhost."),
        new(
            "apply.allowPublic",
            "bool",
            "false",
            null,
            "oml apply keeps a public server action and reports it (PublicServerAction). Off: the warning says to remove public or turn this on. oml test data module also asks for it when a wrapper action is not public."),
        new("checks.review", "bool", "true", null, "Write the oml review file (.md) for a staged change."),
        new("checks.uiChecklist", "bool", "true", null, "Follow oml doc ui-checklist for UI work."),
        new(
            "checks.bestPractices",
            "bool",
            "true",
            null,
            "Read oml doc best-practices before adding entities, screens or flows no recipe covers."),
        new(
            "ask.producerChoice",
            "bool",
            "true",
            null,
            "Ask which producer element to use even for one match. Off: one match is used without a question."),
        new(
            "autoApprove.apply",
            "bool",
            "true",
            null,
            "Agents run oml apply without asking (it writes a staged copy, or, when install runs without asking, changes the module itself after a backup). Off: show the spec and ask before each apply."),
        new(
            "autoApprove.install",
            "bool",
            "false",
            null,
            "Agents change modules without asking: oml apply writes the module itself (a backup first, no new errors) instead of a staged copy plus oml install. Off: a staged copy, and install after the user's yes."),
        new("autoApprove.publish", "bool", "false", null, "Agents run oml publish without asking. Off: ask first."),
        new(
            "autoApprove.references",
            "bool",
            "false",
            null,
            "Agents refresh references (oml references) without asking. Off: ask first."),
        new(
            "autoApprove.deletes",
            "bool",
            "false",
            null,
            "Agents delete existing elements (actions, screens, blocks, structures, static records and the like) without asking. Entities and attributes are never deleted. Off: ask first."),
        new(
            "autoApprove.dataDeletion",
            "bool",
            "false",
            null,
            "Agents run what changes or deletes production data without asking: SQL that changes data, a shorter length, fewer decimals or a new mandatory setting on an existing attribute, test data cleanup. Off: ask first."),
        new(
            "commands.install",
            "bool",
            "true",
            null,
            "oml install may run. Off: it is refused, and agents leave the install to the user."),
        new(
            "commands.publish",
            "bool",
            "true",
            null,
            "oml publish may run. Off: it is refused, and agents name the publish step for the user."),
        new(
            "commands.references",
            "bool",
            "true",
            null,
            "oml references may run. Off: it is refused; references are refreshed in Service Studio."),
        new(
            "commands.pull",
            "bool",
            "true",
            null,
            "oml pull may run. Off: it is refused; the user saves the .oml from Service Studio."),
        new(
            "commands.studio",
            "bool",
            "true",
            null,
            "oml studio may drive Service Studio (open, close, tabs, focus) and read the environment through oml studio inside Service Studio (apps, modules, versions, consumers, search, deps, pull). Off: it is refused."),
        new("commands.migrate", "bool", "true", null, "oml migrate may run. Off: it is refused."),
        new(
            "commands.agents",
            "bool",
            "true",
            null,
            "oml agents may run (install, remove, status) and oml project refresh may render the specialist agent files. Off: they are refused, and the person writes the agent files by hand."),
        new(
            "commands.upskill",
            "bool",
            "true",
            null,
            "oml upskill may run: it reads the session history your coding agents kept for this project (Claude Code, Qwen, Copilot, Codex, Cursor, Gemini) and oml's usage log, on this machine only, when asked. Off: it is refused and nothing of that history is read."),
        .. AgentModelSettings(),
        new(
            "apply.autoLayout",
            "bool",
            "true",
            null,
            "oml apply lays out new flows whole and places new nodes of existing flows at the change. Off: an existing flow is never laid out whole (tidyFlows still does it on request)."),
        new(
            "migrate.serverStore",
            "bool",
            "true",
            null,
            "oml migrate keeps session variables that server logic writes (or sensitive, or records) in a server store (entity SessionValue). Off: they stay manual."),
        new(
            "migrate.mergeServerCalls",
            "bool",
            "true",
            null,
            "oml migrate merges consecutive server calls of a screen action into one server action (one request). Off: each call stays."),
        new(
            "migrate.copyExposed",
            "bool",
            "false",
            null,
            "oml migrate copies exposed REST and SOAP services into the new module (as --copy-exposed). Off: they stay in the old module."),
        new(
            "output.color",
            "choice",
            "auto",
            ["auto", "always", "never"],
            "Colours in the readable view for people: auto (when the terminal shows them), always, never. NO_COLOR in the environment turns them off. Agents read JSON, which has no colours."),
        new(
            "output.format",
            "choice",
            "auto",
            ["auto", "json", "human"],
            "How oml prints a command's result: auto (JSON, which programs and agents read), json, or human (the readable view for people, as --human gives for one command). --json and --human on a command win."),
        new(
            "output.maxAnswerKb",
            "number",
            "32",
            null,
            "CLI JSON auto-budget in KB: when redirected stdout exceeds this size (and no --select, --out, --all, --pretty or --human was passed), oml saves the full answer to .oml/out and prints a short summary with --select paths. 0 disables it.",
            Max: 1_048_576,
            Min: 0),
        new(
            "usage.log",
            "bool",
            "true",
            null,
            "oml writes one line per command to a local usage log (command, option names, exit code, time; never values) that oml learn, oml memory and oml upskill read. Off: nothing is logged and those commands have nothing to read."),
        new(
            "apply.strictExpressions",
            "bool",
            "false",
            null,
            "oml apply parses expression strings before it writes them to an expression property and refuses one that does not parse. Off: they are written as given."),
        new(
            "batch.chainInMemory",
            "bool",
            "true",
            null,
            "In oml batch, a step that takes a staged module hands it to the next step in memory and writes the file once. Off: every step writes its own file."),
        new(
            "browser.screenshotMaxWidth",
            "number",
            "0",
            null,
            "oml browser shrinks a screenshot wider than this many pixels, keeping its shape (fewer tokens for an agent to read). 0: no limit. --max-width on a command wins.",
            Max: 20000,
            Min: 0),
        new(
            "browser.screenshotMaxHeight",
            "number",
            "0",
            null,
            "oml browser shrinks a screenshot taller than this many pixels, keeping its shape. 0: no limit. --max-height on a command wins.",
            Max: 20000,
            Min: 0),
        new(
            "lane.fast",
            "bool",
            "true",
            null,
            "Small changes (only CSS values or texts of existing elements) skip the browser check, the review file, the memory step and questions; guidance for agents only."),
        new(
            "author",
            "text",
            "",
            null,
            "The name written as creator and last modifier of what oml creates or changes in this project. Empty: oml uses your Windows user name (unless it is user, admin or administrator), and asks only when there is none.",
            Max: 100),
        new(
            "project.prefix",
            "text",
            "",
            null,
            "The name prefix of this project's applications, such as CIB (several: CIB,CBS). oml studio pull --all pulls only the applications whose name starts with it (not case sensitive); --all --no-prefix pulls every application, and --app <Name> is never filtered. Empty: no filter. A whole-environment \"pull all\" is then oml studio pull --all --out modules.",
            Max: 200),
        new(
            "outsystems.mcpServer",
            "url-local",
            "",
            null,
            "Address of Service Studio's MCP server (O11), such as http://127.0.0.1:41820/mcp. oml publish, pull, references and studio use it; empty means the default port. Only this computer (127.0.0.1 or localhost)."),
        new(
            "outsystems.odcMcpServer",
            "url",
            "",
            null,
            "Address of the OutSystems MCP server of your ODC tenant, such as https://mytenant.outsystems.dev/mcp. Agents use it for ODC apps; oml itself does not call it."),
        new(
            "code.use",
            "bool",
            "true",
            null,
            "Agents run a step of three or more oml calls with logic between them as one oml code program. Off: they chain commands and use oml batch."),
        new(
            "code.maxResultChars",
            "number",
            "0",
            null,
            "oml code: 0 (the default) gives the agent a program's whole result and printed output; a number cuts both there and says so (limits.max_result_chars). .oml/codemode.json wins over it.",
            Max: 1_000_000,
            Min: 0),
        new(
            "code.maxValueBytes",
            "number",
            "67108864",
            null,
            "oml code: the largest value or tool result a program may hold, in bytes (limits.max_value_bytes; the default is 64 MB, a large module's inspect is several MB). .oml/codemode.json wins over it.",
            Max: 1_073_741_824,
            Min: 1_048_576),
        new(
            "code.requireTerminal",
            "bool",
            "true",
            null,
            "oml code: a gated call (install, publish, references) is approved only by a person at a terminal (approval.require_terminal). Off: agents can approve their own gated calls in code mode. .oml/codemode.json cannot turn it off (it can only tighten)."),
        new(
            "code.daemon",
            "bool",
            "false",
            null,
            "Retired: no longer has an effect. oml code runs every program in its own process with the engine's warm sandbox, which answers faster than the daemon did; --daemon runs there too and oml code daemon start refuses. oml code daemon stop still stops a daemon that an older oml left running."),
        new(
            "memory.recall",
            "bool",
            "true",
            null,
            "Agents recall project memory at the start of a task. Off: oml memory recall, pack, graph, handoff and traps are refused, however they are called (oml mcp, oml code, oml batch, hooks); list, show, history and doctor still work for people."),
        new(
            "memory.write",
            "bool",
            "true",
            null,
            "Agents save what they learned at the end of a task. Off: oml memory add, retract and dream --import are refused, however they are called (oml mcp, oml code, oml learn accept); the end-of-turn reminder stays quiet."),
        new(
            "memory.reminder",
            "bool",
            "true",
            null,
            "The end-of-turn hook reminds an agent that changed something and saved nothing (costs one turn)."),
        new(
            "context.session",
            "bool",
            "false",
            null,
            "On: the session-start hook adds one project line after the profile (modules, what they reference, the 3 newest traps) within context.budget. Off (the default): nothing is added, and oml context --session is refused."),
        new(
            "context.firstTouch",
            "bool",
            "false",
            null,
            "On: the first oml command in a session that names a module file carries a context field with that module's facts (oml context), once per module per session. Off (the default): no command's output is changed."),
        new(
            "context.onError",
            "bool",
            "false",
            null,
            "On: a failed oml command carries a context field with the memory traps that match it. Off (the default): no command's output is changed."),
        new(
            "context.budget",
            "number",
            "300",
            null,
            "Tokens (4 characters each) of the context oml adds on its own and the default size of oml context; what does not fit is named in a LEFT OUT line.",
            Max: 8000,
            Min: 50),
        new(
            "docs.library",
            "bool",
            "true",
            null,
            "Agents may search the downloaded OutSystems docs (oml doc --search ... --library). Off: that search is refused, however it is called (oml mcp, oml code, oml batch); the fetch and update commands are not affected."),
        new(
            "docs.folders",
            "paths",
            "",
            null,
            "Folders of notes (an Obsidian vault, a wiki export) that oml searches read-only next to its own docs: oml doc --search without --in also searches them, oml memory recall and oml map brief add the top 2 hits as notes, and oml doc open follows [[wikilinks]] and #headings in them. oml never writes into them. Relative paths count from the project root.",
            Max: 1000),
        new(
            "search.semantic",
            "choice",
            "gated",
            ["off", "gated", "on"],
            "Search also by meaning (hybrid search) with the Model2Vec model that ships next to oml.exe (models/potion-base-8M.omlv, 8 MB, offline, no network): oml doc --search (also --in and --library) and oml spec --search; oml find --text always ranks by words (the model made it about 70% slower). off: the model is never loaded by any route and searches rank by words only. on: every search ranks by words and meaning. gated: a search ranks by words and only a weak result is searched again by words and meaning, which is then the answer (the model is opened on the first weak result). A missing or broken model file also means words only, with one note."),
        new(
            "mcp.maxAnswerKb",
            "number",
            "32",
            null,
            "oml mcp: an answer bigger than this many KB is saved whole to .oml/out/<command>-<time>-<id>.json and the tool returns a short summary (where, size, keys, the --select paths to read parts of it); nothing is cut. 0: never save, always answer whole. A call with its own --select or --out is never saved this way.",
            Max: 1_048_576,
            Min: 0),
        new(
            "map.use",
            "bool",
            "true",
            null,
            "Agents use the application map (oml map ...) for questions across modules."),
        new("hooks.bigDocs", "bool", "true", null, "The hook refuses reading the large skill references whole (or rewrites shell reads to oml doc/spec)."),
        new("hooks.shellCompress", "bool", "true", null, "The hook silently rewrites noisy shell commands (git, ls, grep, dotnet, npm, docker, ...) through oml exec to cut tokens while keeping errors."),
        new(
            "hooks.testDataApi",
            "bool",
            "true",
            null,
            "The hook refuses calls to the test-data API that do not go through oml test data."),
        new(
            "hooks.externalBrowser",
            "bool",
            "true",
            null,
            "With testing.browser = agent, the hook refuses shell commands that start Edge, Chrome or Firefox."),
        new(
            "hooks.sessionProfile",
            "bool",
            "true",
            null,
            "The session-start hook gives this profile to the agent, so it needs no command to read it."),
        new(
            "hooks.omlWrites",
            "bool",
            "true",
            null,
            "The hook refuses editing or writing .oml files with a tool or a shell.",
            Locked: true),
        new("project.autoRefresh", "choice", "auto", ["auto", "notify", "off"],
            "Refresh unchanged project skills and installed hooks after an update. Notify only suggests a refresh. Off leaves it manual."),
        new("library.autoUpdate", "choice", "off", ["off", "weekly", "monthly"],
            "Check previously downloaded OutSystems docs on the next CLI use after 7 or 30 days. Runs in the background. Local imports stay untouched."),
        new("performance.prefetch", "choice", "project", ["off", "project"],
            "Prefetch Studio metadata when idle if an application prefix is set. Project uses project.prefix and stays inactive with no prefix. Off disables prefetching. No module files are downloaded."),
        new("prove.scaleRounding", "choice", "auto", ["auto", "warn", "fail", "off"],
            "Default --scale-rounding policy for oml prove: auto fails on strict zero-guard rounding-to-zero and warns otherwise."),
        new("prove.rounding", "choice", "half-away", ["half-away", "floor"],
            "Default decimal rounding mode for oml prove diff and math proofs: half-away matches OutSystems decimal rounding."),
        new("prove.omleanPath", "text", "", null,
            "Optional path to the omlean binary or omlean.dll when not on PATH.",
            Max: 300),
        new(
            "performance.warm",
            "bool",
            "true",
            null,
            "Model commands (inspect, describe, apply, check, ...) run in a warm oml worker that keeps Service Studio loaded, so they take a fraction of a second instead of 2 to 5. Off: every command starts Service Studio itself."),
        new(
            "performance.warmWorkers",
            "number",
            "2",
            null,
            "How many warm workers may run at once. A command that finds every worker busy runs on its own, so parallel agents never wait.",
            Max: 8,
            Min: 1),
        new(
            "skills.sources",
            "paths",
            "",
            null,
            "Where oml skills sync gets skills, hooks and MCP servers: git URLs or folders, one entry per source. oml skills sync <source> adds one; with no source, sync repeats every source. Each source is remembered and tracked on its own. The sources are the only trust: the hooks and MCP servers of a source are listed and written to an agent tool's config only after the person picks the tool (oml skills sync --apply --agent <claude|copilot|vscode>).",
            Max: 2000),
        new(
            "performance.storeMaxKb",
            "number",
            "262144",
            null,
            "The size cap, in KB, of the read store oml keeps on this computer so repeated reads of a large module are fast (the default is 256 MB). The oldest files go first.",
            Max: 67_108_864,
            Min: 1),
        new(
            "outsystems.openWaitSeconds",
            "number",
            "180",
            null,
            "oml studio open and the commands that open a module in Service Studio wait this many seconds for the module to open before they stop waiting.",
            Max: 3600,
            Min: 1),
        new(
            "performance.warmIdleMinutes",
            "number",
            "20",
            null,
            "A warm worker stops after this many minutes without a command.",
            Max: 1440,
            Min: 1),
    ];

    // Settings that loosen safety. An agent may still set everyday keys (author, ui.*, docs.folders, checks.*, ...) and
    // may turn any guard ON, but a change in the loosening direction needs a person at a terminal (PersonAtTerminal,
    // the test oml studio permit and code.requireTerminal use) or a dashboard a person started: an agent gets exit 2,
    // nothing is written, and the command for the person. Key: a setting, or a prefix ending in ".*". Loosens: the
    // direction that loosens it: "on" (turned on), "off" (turned off) or "up" (turned on, or a larger number).
    // commands.* is guarded the other way round (TurnOnRefusal: only a person turns a switched-off command back on).
    internal sealed record Guard(string Key, string Loosens, string Why);
    internal static readonly Guard[] Guarded =
    [
        new(
            "code.requireTerminal",
            "off",
            "Off lets an agent approve its own gated calls (install, publish, references) in oml code: the approval stops being a person's."),
        new(
            "autoApprove.*",
            "on",
            "On lets agents change modules, publish, refresh references or delete data without asking the user: it lowers an approval."),
        new("ask.*", "off", "Off makes agents decide without asking the user (producers): it lowers an approval."),
        new(
            "testing.ask",
            "off",
            "Off makes agents decide without asking the user (whether to test, test scenarios, the DEV url): it lowers an approval."),
        new(
            "apply.allowPublic",
            "on",
            "On lets agents keep public server actions that other modules can call: it lowers an approval."),
        new(
            "testing.dataHosts",
            "hosts",
            "A new host lets oml test data call that host without the user's yes: it lowers an approval."),
        new(
            "hooks.*",
            "off",
            "Off switches a hook guard off (big docs, test-data API, external browser, session profile, .oml writes)."),
        new(
            "context.*",
            "up",
            "On (or a larger budget) makes oml add text to what the agent reads on its own, a way to inject text into the agent's context."),
    ];

    internal static Guard? GuardOf(string key) =>
        Guarded.FirstOrDefault(g => g.Key.Equals(key, StringComparison.OrdinalIgnoreCase)
            || g.Key.EndsWith(".*", StringComparison.Ordinal)
                && key.StartsWith(g.Key[..^1], StringComparison.OrdinalIgnoreCase));

    static bool Loosens(Guard guard, string now, string value) => guard.Loosens switch
    {
        "on" => value == "true" && now != "true",
        "off" => value == "false" && now != "false",
        "hosts" => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(
                h =>
                    !now.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Contains(h, StringComparer.OrdinalIgnoreCase)),
        _ => long.TryParse(value, CultureInfo.InvariantCulture, out var more)
            && long.TryParse(now, CultureInfo.InvariantCulture, out var was) ? more > was : value == "true"
            && now != "true",
    };

    // The refusal when these changes would loosen a guarded setting and no person asks for it; null otherwise.
    // Turning a guard on, or setting a value that does not loosen, is always allowed.
    internal static string? LoosenRefusal(string root, Values current, IEnumerable<(string Key, string Value)> changes)
    {
        if (fromDashboard || PersonAtTerminal()) return null;
        var loosening =
            changes.Where(
                c => Find(c.Key) is { } s && GuardOf(s.Key) is { } g && Loosens(g, current.Get(s.Key), c.Value))
                    .ToList();
        if (loosening.Count == 0) return null;
        var where = $" --dir \"{root}\"";
        var commands =
            string.Join(
                "; ",
                loosening.Select(
                    c =>
                        $"oml config set {c.Key} {(c.Value == "true" ? "on" : c.Value == "false" ? "off" : c.Value)}{where}"));
        return $"{string.Join(", ", loosening.Select(c => c.Key))} would loosen a safety setting ({GuardOf(loosening[0].Key)!.Why}) and only a person at a terminal does that. Nothing was changed. Ask the user to run: {commands}";
    }
}
