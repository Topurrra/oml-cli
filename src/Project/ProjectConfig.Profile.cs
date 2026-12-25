using System.Globalization;
using System.Text.Json.Nodes;
using OmlCli.Skills;

namespace OmlCli.Project;

static partial class ProjectConfig
{
    // Work-style presets: the approval and command keys of a project set together. Every preset names every one of
    // these keys, so `current` is the one whose keys all match. They touch no ui.*, checks.* or author setting.
    internal sealed record Preset(string Name, string Title, string Summary, (string Key, string Value)[] Set);

    static string Flag(bool on) => on ? "true" : "false";

    static (string Key, string Value)[] Style(bool apply, bool install, bool publish, bool references, bool commands) =>
    [
        ("autoApprove.apply", Flag(apply)), ("autoApprove.install", Flag(install)), (
            "autoApprove.publish", Flag(publish)), ("autoApprove.references", Flag(references)),
        ("autoApprove.deletes", "false"), ("autoApprove.dataDeletion", "false"),
        ("commands.install", Flag(commands)), ("commands.publish", Flag(commands)), (
            "commands.references", Flag(commands)),
    ];

    internal static readonly Preset[] Presets =
    [
        new(
            "careful",
            "Careful",
            "The defaults: apply writes a staged copy, and agents ask before install, publish, references, deletes and data deletion.",
            Style(true, false, false, false, true)),
        new(
            "solo",
            "Solo",
            "One developer on their own DEV: apply changes the module itself after a backup and install needs no question; agents still ask before publish, references, deletes and data deletion.",
            Style(true, true, false, false, true)),
        new(
            "devfast",
            "Dev fast",
            "Solo, plus publish and reference refresh without asking (a personal DEV environment); agents still ask before deletes and data deletion.",
            Style(true, true, true, true, true)),
        new(
            "readonly",
            "Read only",
            "Agents read and suggest only: install, publish and references commands are off and refused, and apply asks first.",
            Style(false, false, false, false, false)),
    ];

    // The preset whose keys all match the project's values; null when none does.
    internal static string? CurrentPreset(Values v) =>
        Presets.FirstOrDefault(p => p.Set.All(kv => v.Get(kv.Key) == kv.Value))?.Name;

    // One preset applied: the keys that change, the ones already so, the ones a lock keeps. Writes the file unless
    // dryRun.
    internal static (string? Problem, Dictionary<string, string> Changed, List<string> Unchanged, List<string> Locked)
        ApplyPreset(string root, Preset preset, bool dryRun)
    {
        var changed = new Dictionary<string, string>();
        var unchanged = new List<string>();
        var locked = new List<string>();
        var current = Load(root);
        if (current.Error is not null)
            return (current.Error + " Fix or remove the file first. Nothing was changed.", changed, unchanged, locked);
        if (!dryRun && TurnOnRefusal(current, preset.Set) is { } refused) return (refused, changed, unchanged, locked);
        if (!dryRun && LoosenRefusal(root, current, preset.Set) is { } loosened)
            return (loosened, changed, unchanged, locked);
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
    static JsonObject SetNode((string Key, string Value)[] pairs) =>
        SetNode(pairs.Select(p => new KeyValuePair<string, string>(p.Key, p.Value)));

    // The answer of `oml config preset`: set, unchanged and locked are always there, empty or not.
    static JsonObject PresetReport(
        Preset preset,
        string file,
        Dictionary<string, string> changed,
        List<string> unchanged,
        List<string> locked,
        string? next) => new()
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
            lines.Add(
                $"UI sizes: {Join(targets)} only. Do not design, screenshot or test for {Join(allTargets.Except(targets))}, and do not add styles for them.");
        var themes = v.List("ui.themes");
        if (themes.Length == 1)
            lines.Add(
                $"Theme: {themes[0]} only. Do not write or check {(themes[0] == "light" ? "dark" : "light")} theme styles.");
        if (v.On("ui.rtl")) lines.Add("Right-to-left layouts are needed: check new UI in RTL.");
        if (!v.On("ui.accessibility")) lines.Add("Do not run accessibility checks unless the user asks.");
        if (v.On("ui.translations")) lines.Add("The module is multilingual: new texts need translations.");

        var skipped = new List<string>();
        var refused = new List<string>();   // oml refuses these commands
        if (v.Get("testing.browser") == "off") refused.Add("oml browser (page, run, record, look, sweep, diff, try)");
        if (!v.On("testing.scenarios")) refused.Add("oml test scenarios");
        if (!v.On("testing.data")) refused.Add("oml test data");
        if (refused.Count > 0)
            lines.Add(
                $"Turned off for this project, oml refuses them; do not run or offer them unless the user asks in this task (--no-profile runs one once): {Join(refused)}.");
        if (v.Get("testing.browser") == "off")
            lines.Add("Do not look at the running app in any browser, your own included.");
        if (!v.On("checks.review")) skipped.Add("the oml review file");
        if (!v.On("checks.uiChecklist")) skipped.Add("oml doc ui-checklist");
        if (!v.On("checks.bestPractices")) skipped.Add("oml doc best-practices");
        if (!v.On("testing.uiPreview")) skipped.Add("the UI preview before building (golden rule 1)");
        var noRun = new List<string>();
        if (!v.On("testing.beforeInstall"))
            noRun.Add(
                "oml validate --warnings and oml check --diff before oml install (oml install still refuses new validation errors)");
        if (skipped.Count > 0)
            lines.Add(
                $"Turned off for this project, do not do or offer unless the user asks in this task: {Join(skipped)}.");
        if (noRun.Count > 0) lines.Add($"Skip these steps of the workflow unless the user asks: {Join(noRun)}.");

        if (!v.On("testing.ask"))
            lines.Add(
                "Do not ask whether to test, about test scenarios or for the DEV URL. Run what testing.* leaves on, then end with one line: Not run: <what you skipped>.");
        var url = v.Get("testing.devUrl");
        if (url.Length > 0)
            lines.Add($"DEV URL of the app: {url}" + (v.On("testing.ask") ? "" : ". Build screen URLs from it."));
        else if (!v.On("testing.ask"))
            lines.Add("There is no DEV URL: skip the checks that need a running page and say so.");
        lines.Add(Author(v, detectAuthor) is { Length: > 0 } author ? $"Author for what you create: {author}."
            : "No author name could be found (the author setting, the Windows user name). Before the first change, ask the user which author name to write on what you create (once), then run oml config set author \"<name>\". With no answer, go on and do not ask again.");
        if (!v.On("ask.producerChoice"))
            lines.Add("When exactly one producer element matches, use it without asking; say which one you used.");

        if (v.On("lane.fast"))
            lines.Add(
                "Fast lane: when the task changes only CSS values or texts of existing elements, do it in 2 tool calls (read the sheet or widget; spec check and apply). Report the staged file and the changed lines. No QA, review file, memory step or questions.");
        if (v.Get("testing.browser") == "agent")
            lines.Add(
                "Browser: look at the app with your own built-in browser tool. Never start Edge, Chrome or Firefox from a shell. Use oml browser only for saved test runs the user asks for. When such a run stops at an act step (exit 3), do the step in your own browser with the snippet oml browser recorder prints, then oml browser cache save, as the run's JSON says.");
        if (v.Get("outsystems.mcpServer") is { Length: > 0 } studioMcp)
            lines.Add(
                $"Service Studio MCP server (O11): {studioMcp}. oml pull, publish, references and studio already use it; call it yourself only for a step oml has no command for.");
        if (Qa.TestAccounts.Roles(
            v.File is null ? null : Path.GetDirectoryName(Path.GetDirectoryName(v.File))) is { Count: > 0 } roles)
            lines.Add(
                $"Test accounts of the app, by role: {Join(roles)}. In a browser script log in with {{\"login\": \"<role>\"}}, or fill \"$account:<role>.username\" and \"$account:<role>.password\". Never read .oml/test-accounts.local.json and never ask for a password.");
        if (v.Get("outsystems.odcMcpServer") is { Length: > 0 } odcMcp)
            lines.Add(
                $"OutSystems MCP server (ODC): {odcMcp}. Use it for ODC apps as skill/reference/odc.md says; ask before publish and deploy there too.");
        if (!v.On("code.use")) lines.Add("Do not use oml code; chain commands and use oml batch.");
        if (!v.On("memory.recall")) lines.Add("Do not run oml memory recall.");
        if (!v.On("memory.write")) lines.Add("Do not write project memory.");
        if (!v.On("docs.library")) lines.Add("Do not search the OutSystems docs library.");
        if (v.Paths("docs.folders") is { Length: > 0 } noteFolders)
            lines.Add(
                $"The user's notes (read-only, never write there): {Join(noteFolders)}. oml doc --search also searches them (each hit names its source), oml memory recall and oml map brief add the top 2 as notes, and oml doc open \"[[Note#Heading]]\" or a hit's path opens one.");
        if (v.Get("project.prefix") is { Length: > 0 } projectPrefix)
            lines.Add(
                $"Project prefix: {projectPrefix}. \"Pull all\" is oml studio pull --all --out modules and pulls only the applications whose name starts with it; --all --no-prefix pulls every application.");
        if (!v.On("map.use")) lines.Add("Do not use oml map.");

        var off = Commands.Where(c => !v.On(c.Key)).Select(c => c.Command).ToList();
        if (off.Count > 0)
            lines.Add(
                $"Commands turned off for this project: {Join(off)}. They are refused, however they are called (--no-profile, oml mcp, oml code, oml batch). Do not run or offer them, and never turn them on yourself; name the step for the user to do in Service Studio.");
        if (!v.On("apply.autoLayout"))
            lines.Add(
                "oml apply keeps the layout of flows that already exist. Do not add tidyFlows unless the user asks.");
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
        ("commands.install", "oml install"), ("commands.publish", "oml publish"), (
            "commands.references", "oml references"), ("commands.pull", "oml pull"),
        ("commands.studio", "oml studio"), ("commands.migrate", "oml migrate"), ("commands.agents", "oml agents"), (
            "commands.upskill", "oml upskill"),
    ];

    // agents.models.<harness>.<tier>: the model id oml agents install writes into that harness's agent files for a tier
    // (cheap or mid). Empty: AgentFiles.EmptyModelMeans (claude: haiku; every other harness: the session's model). Only
    // the person sets it.
    static IEnumerable<Setting> AgentModelSettings() =>
        from harness in AgentFiles.HarnessIds
        from tier in AgentFiles.Tiers
        select new Setting($"agents.models.{harness}.{tier}", "text", "", null,
            $"The model id for the {tier} tier in the {harness} agent files that oml agents install writes (a model name or id that harness accepts; empty: {AgentFiles.EmptyModelMeans(harness)}). Only the user sets it; an agent must not.", Max: 80);

    // The commands.* settings that are off in any project of the concern (Concern.AllOn: no profile turns nothing off,
    // as Gate has it; a profile that cannot be read turns every one off).
    internal static IEnumerable<string> OffCommands(Concern c) =>
        Commands.Where(x => !c.AllOn(x.Key)).Select(x => x.Key);

    // The approval lines: what agents run without asking (autoApprove.* on) and what still needs a yes. A step whose
    // command is turned off is in neither.
    static IEnumerable<string> Approvals(Values v)
    {
        (string Key, string Step, string? Command)[] steps =
        [
            ("autoApprove.install", "install", "commands.install"), (
                "autoApprove.publish", "publish", "commands.publish"),
            ("autoApprove.references", "reference refresh", "commands.references"),
            ("autoApprove.deletes", "deleting an existing element", null),
            ("autoApprove.dataDeletion", "anything that changes or deletes production data", null),
        ];
        var live = steps.Where(s => s.Command is null || v.On(s.Command)).ToList();
        var free = live.Where(s => v.On(s.Key)).Select(s => s.Step).ToList();
        var asked = live.Where(s => !v.On(s.Key)).Select(s => s.Step).ToList();
        if (!v.On("autoApprove.apply"))
            yield return InPlace(v) ? "Ask before each oml apply: show the spec first."
                : "Ask before each oml apply: show the spec and the staged path first.";
        if (InPlace(v))
            yield return "Change modules in place: oml apply <module.oml> <spec.json> (no staged path). It backs the module up, refuses new errors and installs in one step; do not stage and then run oml install. oml review <backup> <module> shows the change.";
        free.Remove("install");   // said by the line above
        if (free.Count > 0)
            yield return $"Do not ask before {string.Join(", ", free)} (autoApprove, set by the user): run it when the task needs it, then report the exact command and its result.";
        if (asked.Count > 0)
            yield return $"Always ask before {string.Join(", ", asked)}: restate the exact command and wait for a yes.";
    }

    // The text the session-start hook gives to an agent; null when the project has no config file or the profile is
    // off.
    internal static string? SessionText(string? cwd)
    {
        var v = Load(cwd);
        if (v.File is null || v.Error is not null || !v.On("hooks.sessionProfile")) return null;
        return "oml project profile (.oml/oml-config.json, set by the user; follow it: it overrides the defaults of the skill and AGENTS.md):\n- " + string.Join("\n- ", Profile(v));
    }

    // The author name for what oml creates or changes: the profile's `author`, else the detected name (AuthorDetect:
    // the Windows user name); "" when none is found.
    // detect: the detector (tests hand in their own; null means the Windows user name).
    internal static string Author(Values v, Func<string?>? detect = null) =>
        v.Get("author") is { Length: > 0 } configured ? configured : DefaultsOnly ? ""
            : (detect ?? AuthorDetect.Detect)() ?? "";

    // The commands.* switches that Core needs to know about (ApplyEnvironment).
    static readonly string[] EnvironmentGated = ["install", "publish", "references", "studio"];

    // Every run replaces the settings Core and OmlCli.Shared read (ProjectSettings.Current) with ones built from the
    // project's file and nothing else: no environment variable of a person counts, and nothing of the last run stays.
    internal static void ApplyEnvironment(string[]? args = null) =>
        ProjectSettings.Current = SettingsOf(Load(null), ConcernOf(args ?? []));

    // The Service Studio MCP address, the author, the switches, output.format, usage.log and the rest. A broken config
    // file changes no value. The switches (autoApprove.*, commands.*) are decisions, so they come from Concern: every
    // project the line (args, command first) could concern, fail closed.
    // detect: the author detector (tests hand in their own; null means the Windows user name).
    internal static ProjectSettings SettingsOf(Values v, Concern c, Func<string?>? detect = null)
    {
        var url = v.Get("outsystems.mcpServer");
        var uri = url.Length > 0 && Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed : null;
        return new ProjectSettings
        {
            LibraryAutoUpdate = v.Get("library.autoUpdate"),
            PrefetchPrefix = v.Get("performance.prefetch") == "project" && v.Get("project.prefix") is { Length: > 0 } prefix
                ? prefix : null,
            Author = Author(v, detect) is { Length: > 0 } author ? author : null,
            // Core reads it in FlowLayout.Apply: it leaves flows that existed before the apply as they are.
            FlowLayoutKeep = !v.On("apply.autoLayout"),
            // Core reads them in Apply: deletes of existing elements and data-risk changes save without
            // --user-approved.
            AutoApproveDeletes = c.AllOn("autoApprove.deletes"),
            AutoApproveData = c.AllOn("autoApprove.dataDeletion"),
            // Core reads it in Apply: with no staged path, oml apply changes the module itself (a backup first, as
            // install does).
            AutoApproveInstall = c.AllOn("autoApprove.install") && c.AllOn("commands.install"),
            // Core reads them in ProfileSteps: the next step of a command says what this project wants for publish and
            // references (run without asking, ask, or the user's step when the command is off).
            AutoApprovePublish = c.AllOn("autoApprove.publish") && c.AllOn("commands.publish"),
            AutoApproveReferences = c.AllOn("autoApprove.references") && c.AllOn("commands.references"),
            // studio: Core asks oml studio inside Service Studio itself (the JavaScript check of validate and apply),
            // so the switch reaches it here too.
            CommandsOff = EnvironmentGated.Where(x => !c.AllOn("commands." + x)).ToArray(),
            StudioUrl = uri is null ? null : url,
            // the token file is named after the port
            StudioPort = uri?.Port,
            UsageLogOff = !(v.On("usage.log") && !UsageLog.Suppressed),
            Output = v.Get("output.format") is "json" or "human" ? v.Get("output.format") : null,
            OutputMaxAnswerKb = long.TryParse(v.Get("output.maxAnswerKb"), CultureInfo.InvariantCulture, out var outKb) ? outKb : 32,
            AllowPublic = v.On("apply.allowPublic"),
            StrictExpressions = v.On("apply.strictExpressions"),
            ChainOff = !v.On("batch.chainInMemory"),
            StoreMaxKb = long.TryParse(v.Get("performance.storeMaxKb"), CultureInfo.InvariantCulture, out var kb) ? kb : null,
            OpenWaitSeconds = int.TryParse(v.Get("outsystems.openWaitSeconds"), CultureInfo.InvariantCulture, out var wait) ? wait : null,
        };
    }
}
