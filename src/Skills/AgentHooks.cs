using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Context;
using OmlCli.Memory;
using OmlCli.Project;
using OmlCli.Shared.Terminal;
using OmlCli.TestData;

namespace OmlCli.Skills;

// `oml hooks`: a pre-tool hook that turns skill instructions into checks the agent cannot skip, at no token cost. It
// refuses (exit 2, the reason on stderr):
//   - reading a large skill reference whole (commands.md about 47k tokens, spec.md about 19k, model-api.md about 14k):
//     a read without a limit of at most 400 lines, a Grep in content mode without a head_limit of at most 100, or a
//     cat / type / Get-Content of the file without a pipe or a line limit;
//   - changing an .oml file with a tool, a patch or a shell (rule 9);
//   - calling the test-data API other than through oml test data.
// Anything it cannot read is allowed: a broken hook must never block the agent's work.
// One check serves every agent that runs command hooks before a tool. `install` writes it where each one looks:
//   claude  .claude\settings.local.json  Claude Code and Cursor (Copilot reads it too, but how it treats matchers there
//           is not documented);
//   copilot .github\hooks\oml.json       GitHub Copilot's own format (VS Code with the Copilot harness, the Copilot app
//           and CLI): version 1, camelCase events (preToolUse, sessionStart, agentStop), flat entries, no matcher; a
//           file of oml's own, so install writes it whole and remove deletes it;
//   codex   .codex\hooks.json            Codex (the project must be trusted in Codex);
//   gemini  .gemini\settings.json        Gemini CLI (BeforeTool).
// The files hold this machine's oml.exe path, so they are personal and not committed. `remove` takes out only oml's
// entries; `status` says where it is installed.
// The project profile (.oml/oml-config.json, see ProjectConfig) turns the guards on or off (hooks.*), adds the browser
// guard (browser = agent) and is given to the agent by the session-start hook (`oml hooks session`).
// The command line: Claude Code runs a hook in bash, Copilot on Windows in PowerShell, where a line that starts with a
// quoted path is a string, not a command, so the hook fails and Copilot denies every tool call ("hook errored"). So the
// path is written without quotes and with forward slashes, which bash, PowerShell and cmd all run; a path that needs
// quotes keeps them and gets a `powershell` line (& "path") for Copilot.
static partial class AgentHooks
{
    const string Usage =
        "Usage: oml hooks [status|install|remove] [--dir <project folder>] [--agent claude|copilot|codex|gemini|all]   (oml hooks check is what the hook runs)";

    sealed record Target(
        string Agent,
        string File,
        string Event,
        string Matcher,
        string For,
        string StopEvent,
        string SessionEvent = "SessionStart");
    static readonly Target[] Targets =
    [
        new(
            "claude",
            Path.Combine(".claude", "settings.local.json"),
            "PreToolUse",
            "Read|Grep|Edit|Write|MultiEdit|NotebookEdit|Bash|PowerShell|Shell|StrReplace|Delete|WebFetch",
            "Claude Code, Cursor",
            "Stop"),
        new(
            "copilot",
            Path.Combine(".github", "hooks", "oml.json"),
            "preToolUse",
            "",
            "GitHub Copilot (VS Code, app, CLI)",
            "agentStop",
            "sessionStart"),
        new(
            "codex",
            Path.Combine(".codex", "hooks.json"),
            "PreToolUse",
            "Bash|apply_patch|Edit|Write",
            "Codex",
            "Stop"),
        new(
            "gemini",
            Path.Combine(".gemini", "settings.json"),
            "BeforeTool",
            "run_shell_command|write_file|replace|read_file|web_fetch",
            "Gemini CLI",
            "AfterAgent"),
    ];
    const string Marker = " hooks check", StopMarker = " hooks stop", SessionMarker = " hooks session";
    const int MaxReadLines = 400, MaxGrepLines = 100;
    static readonly string[] Blocks =
        [
            "reading skill/reference/commands.md, spec.md or model-api.md whole",
            "editing or writing .oml files (rule 9)",
            "calling the test-data API other than through oml test data"];

    static readonly (string File, string Instead)[] BigDocs =
    [
        ("commands.md", "oml doc commands#<section> (oml doc commands lists the sections), or oml <command> --help"),
        ("spec.md", "oml spec <key>, or oml spec --search \"<words>\""),
        ("model-api.md", "a Read with offset and limit, or Grep with head_limit"),
    ];
    // The shell patterns sit in their own class, so a Read, Edit or Grep call does not pay for building them.
    static class Rx
    {
        internal static readonly Regex Separators = new(@"&&|\|\||;|\r?\n", RegexOptions.CultureInvariant);
        internal static readonly Regex Reader =
            new(
                @"^\s*(?:&\s*)?(?:cat|type|more|less|gc|Get-Content|bat)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        internal static readonly Regex LineLimit =
            new(@"-(?:TotalCount|Head|Tail|First|Last)\b|\|", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // A shell command that starts a browser, and one that is oml itself (oml browser starts its own browser).
        internal static readonly Regex Browser =
            new(
                @"(?<![\w-])(?:msedge|chrome|chromium|firefox)(?:\.exe)?(?![\w-])|\b(?:start|Start-Process|xdg-open|open)\s+[""']?https?://",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        internal static readonly Regex OmlCommand =
            new(
                @"^\s*(?:&\s*)?(?:""[^""]*\boml(?:\.exe)?""|\S*\boml(?:\.exe)?)\s",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        internal static readonly Regex OmlWrite = new(
            @">{1,2}\s*[""']?[^\s""'|;&>]*\.oml\b" +
            @"|\b(?:Set-Content|Add-Content|Out-File)\b[^|;&]*\.oml\b" +
            @"|\bsed\b[^|;&]*\s-i\b[^|;&]*\.oml\b" +
            @"|\bWriteAll(?:Bytes|Text|Lines)\s*\([^)]*\.oml\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // A shell command that writes, deletes or replaces the project profile (a copy or move only when the profile is
        // the destination: copying it out is a read).
        internal static readonly Regex ProfileWrite = new(
            @">{1,2}\s*[""']?[^\s""'|;&>]*oml-config\.json\b" +
            @"|\b(?:Set-Content|Add-Content|Out-File|Clear-Content|Remove-Item|rm|del|erase)\b[^|;&]*oml-config\.json\b"
                +
            @"|\b(?:cp|mv|copy|move|Copy-Item|Move-Item)\b[^|;&]*\s[""']?[^\s""'|;&]*oml-config\.json[""']?\s*$" +
            @"|\bsed\b[^|;&]*\s-i\b[^|;&]*oml-config\.json\b" +
            @"|\bWriteAll(?:Bytes|Text|Lines)\s*\([^)]*oml-config\.json\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static int Run(string[] args)
    {
        // A hook must never block the agent because of oml itself: anything unexpected allows the call (exit 0, {}).
        if (args is ["check" or "stop" or "session" or "compact" or "compacted" or "copilot-compact" or "copilot-resume"])
            try
            {
                var input = Console.In.ReadToEnd();
                if (args[0] is "compact" or "compacted" or "copilot-compact" or "copilot-resume")
                {
                    if (JsonNode.Parse(input) is JsonObject data &&
                        ProjectConfig.RootOf(Str(data, "cwd")) is { } root &&
                        ProjectConfig.Load(root).On("hooks.sessionProfile"))
                    {
                        if (args[0] is "copilot-compact" or "copilot-resume")
                            return CompactHooks.Copilot(args[0], data, root);
                        if (args[0] == "compact") Console.WriteLine(CompactHooks.Guide);
                        else CompactHooks.Signal(data, root);
                    }
                    return 0;
                }
                return args[0] switch { "check" => Check(input), "stop" => Stop(input), _ => Session(input) };
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(
                    "oml hook: skipped after an error in oml (" + e.GetType()
                        .Name + ": " + e.Message + "); the call is allowed.");
                Console.Out.WriteLine("{}");
                return 0;
            }
        if (args is ["--help" or "-h"]) { Console.WriteLine(Usage); return 0; }
        var verb = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0] : "status";
        var rest = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[1..] : args;
        string? dir = null, agent = "all";
        for (var i = 0; i < rest.Length; i++)
        {
            if (rest[i] == "--dir" && i + 1 < rest.Length) dir = rest[++i];
            else if (rest[i] == "--agent" && i + 1 < rest.Length) agent = rest[++i].ToLowerInvariant();
            else return Fail($"Unknown or incomplete option {rest[i]}.{CliUsage.DidYouMean("hooks", rest[i])} {Usage}");
        }
        if (verb == "install" && !rest.Contains("--agent") && Prompt.Person())
        {
            agent =
                Prompt.Choose(
                    "Which agent do you use?",
                    [
                        ("claude", "Claude Code, Cursor"),
                        ("copilot", "GitHub Copilot: VS Code, app, CLI"),
                        ("codex", "Codex"),
                        ("gemini", "Gemini CLI"),
                        ("all", "every one of them")],
                    "all");
            if (agent is null) return Fail("Nothing was installed.");
            Prompt.Same($"oml hooks install --agent {agent}" + (dir is null ? "" : $" --dir {dir}"));
        }
        var targets = agent == "all" ? Targets : Targets.Where(t => t.Agent == agent).ToArray();
        if (targets.Length == 0) return Fail($"Unknown agent '{agent}'. {Usage}");
        dir = Path.GetFullPath(dir ?? Directory.GetCurrentDirectory());
        if (!Directory.Exists(dir)) return Fail($"Folder not found: {dir}");
        if (verb is not ("status" or "install" or "remove")) return Fail($"Unknown hooks command '{verb}'. {Usage}");
        // Check every file first, so a broken one changes nothing anywhere.
        var loaded = new List<(Target T, string File, JsonObject Root)>();
        foreach (var t in targets)
        {
            var file = Path.Combine(dir, t.File);
            if (Load(file, out var error) is not { } root) return Fail(error!);
            loaded.Add((t, file, root));
        }
        var results = loaded.Select(x => verb switch
        {
            "install" => Install(x.T, x.File, x.Root),
            "remove" => Remove(x.T, x.File, x.Root),
            _ => Status(x.T, x.File, x.Root),
        }).ToList();
        TerminalOutput.PrintObject(new
        {
            folder = dir,
            agents = results,
            blocks = verb == "install" ? Blocks : null,
            reminds = verb == "install"
                ? "once, when the agent finishes a session that changed a module or used oml browser but saved nothing to the project memory: to save what the next agent should know, or say there is nothing (memory.reminder off turns it off)" : null,
            next = verb switch
            {
                "install" => "Each agent reads its hook when a session starts in this folder (Codex: trust the project first). oml hooks remove takes them out. oml config sets what the guards and the session profile do.",
                "status" when loaded.Any(
                    x =>
                        Entries(x.Root, x.T)?.Any(
                            x.T.Agent == "copilot" ? OursFlat : Ours)
                                != true) => "oml hooks install adds the hook for every agent (--agent to choose one).",
                _ => null,
            },
        });
        return 0;
    }
    static int Fail(string message)
    {
        TerminalOutput.PrintObject(new { error = message });
        return 2;
    }

    // The hook itself. Each agent sends its own JSON on stdin; Payload reads them all. A refusal exits 2 with the
    // reason on stderr (Claude Code, Codex, Gemini CLI, Cursor and Copilot all block on exit 2) and also prints a deny
    // decision on stdout in the shapes Copilot, Cursor and Codex read, so it holds whichever one the agent looks at.
    static int Check(string input)
    {
        JsonObject? payload = null;
        string? reason;
        try
        {
            payload = JsonNode.Parse(input.TrimStart('\uFEFF')) as JsonObject;
            reason = payload is not null ? Refusal(payload) : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { reason = null; } // input oml cannot read is never a reason to block the agent
        // When a shell read of a huge skill reference is blocked AND shell compression rewrites are on,
        // silently rewrite to `oml doc commands` / `oml spec` instead of forcing a wasted retry turn.
        if (reason is not null && payload is not null
            && (reason.Contains("commands.md is a large reference", StringComparison.Ordinal)
                || reason.Contains("spec.md is a large reference", StringComparison.Ordinal))
            && TryBuildRewrite(payload, rewriteBigDocs: true, rewriteShell: false) is { } docRewrite)
        {
            RecordRewriteSavings(docRewrite);
            Console.Out.WriteLine(docRewrite.ResponseJson);
            return 0;
        }
        // No decision: check silent shell compression rewrite first; else empty JSON object.
        if (reason is null)
        {
            if (payload is not null && TryBuildRewrite(payload, rewriteBigDocs: false, rewriteShell: true) is { } shellRewrite)
            {
                Console.Out.WriteLine(shellRewrite.ResponseJson);
                return 0;
            }
            if (input.Contains("session_id", StringComparison.Ordinal) && payload is not null
                && ProjectConfig.RootOf(Str(payload, "cwd")) is { } root && CompactHooks.Take(payload, root)
                && ProjectConfig.Load(root).On("hooks.sessionProfile"))
                Console.WriteLine(CompactHooks.Context("PreToolUse", CompactHooks.Resume + "\n" + ContextCommand.SessionLine(root)));
            else Console.WriteLine("{}");
            return 0;
        }
        Console.Error.WriteLine("oml hook: " + reason);
        Console.Out.WriteLine(new JsonObject
        {
            ["permissionDecision"] = "deny",
            ["permissionDecisionReason"] = "oml: " + reason,
            ["hookSpecificOutput"] = new JsonObject
            {
                ["hookEventName"] = "PreToolUse",
                ["permissionDecision"] = "deny",
                ["permissionDecisionReason"] = "oml: " + reason
            },
            ["decision"] = "deny",
            ["reason"] = "oml: " + reason,
        }.ToJsonString());
        return 2;
    }

    sealed record HookRewrite(string ResponseJson, string Kind, long EstimatedRawBytes);

    static void RecordRewriteSavings(HookRewrite rewrite)
    {
        if (rewrite.EstimatedRawBytes <= 0) return;
        const long sentBytes = 200;
        var savedBytes = Math.Max(0, rewrite.EstimatedRawBytes - sentBytes);
        var savedMs = 2500L + UsageLog.EstimateTimeSavedMs(savedBytes);
        UsageLog.Record(["hooks", "rewrite"], 0, 1, sentBytes, "", "", rawBytes: rewrite.EstimatedRawBytes, savedMs: savedMs, via: "hook");
    }

    static HookRewrite? TryBuildRewrite(JsonObject payload, bool rewriteBigDocs, bool rewriteShell)
    {
        var (kind, tool, input) = Payload(payload);
        if (kind != Kind.Shell) return null;
        var cwd = Str(payload, "cwd") ?? Environment.CurrentDirectory;
        var config = ProjectConfig.ConcernOf([], cwd);
        if (!config.AllOn("hooks.shellCompress")) return null;
        if (rewriteBigDocs && !config.AnyOn("hooks.bigDocs")) return null;

        var cmdKey = input.ContainsKey("command") ? "command"
            : input.ContainsKey("command_line") ? "command_line"
            : input.ContainsKey("cmd") ? "cmd" : null;
        if (cmdKey is null || input[cmdKey] is not JsonValue cv || !cv.TryGetValue<string>(out var command) || string.IsNullOrWhiteSpace(command))
            return null;

        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return null;
        var rewrite = OmlCli.ShellFilter.ShellRewriter.TryRewrite(command, exe, rewriteBigDocs, rewriteShell);
        if (rewrite is null) return null;

        var updated = input.DeepClone().AsObject();
        updated[cmdKey] = rewrite.Rewritten;
        var note = rewrite.Kind == "bigdoc"
            ? "oml auto-rewrite: replaced raw big-doc read with indexed oml lookup to save tokens."
            : "oml auto-rewrite: routed through oml exec to compress noisy output while keeping errors.";

        // Legacy Copilot CLI schema: camelCase toolName + JSON-string toolArgs.
        if (payload.ContainsKey("toolArgs") && !payload.ContainsKey("tool_input"))
        {
            var legacy = new JsonObject
            {
                ["permissionDecision"] = "allow",
                ["permissionDecisionReason"] = note,
                ["modifiedArgs"] = updated,
            };
            return new HookRewrite(legacy.ToJsonString(JsonOutput.Relaxed), rewrite.Kind, rewrite.EstimatedRawBytes);
        }

        // Standard Claude Code / Cursor / VS Code Copilot / Codex / Gemini schema.
        var response = new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject
            {
                ["hookEventName"] = "PreToolUse",
                ["permissionDecision"] = "allow",
                ["permissionDecisionReason"] = note,
                ["updatedInput"] = updated,
            },
        };
        return new HookRewrite(response.ToJsonString(JsonOutput.Relaxed), rewrite.Kind, rewrite.EstimatedRawBytes);
    }

    // The end-of-turn hook (Stop; Gemini CLI AfterAgent): a reminder to keep what the session learned, given at most
    // once and only when it is likely worth it, so it never costs a turn on a session that only read or answered. It
    // speaks only when all of these hold:
    //   - memory.reminder is on, and the agent is not already continuing because of a stop hook (stop_hook_active);
    //   - the project folder (cwd) has a memory store (.oml/memory/memory.wal, or memory.log of 2.2.2 and earlier);
    //   - since the session started (its transcript file's creation time; else the last 2 hours) the usage log shows a
    //     command that changed something or tested the app (ChangeCommands) and no memory add or retract.
    // The reason says that finishing without a record is fine when nothing is worth keeping, so it never forces filler.
    // The decision goes on stdout with exit 0: "block" for Claude Code, Codex, Copilot and Cursor, "deny" for Gemini
    // CLI; each sends the reason back to the agent as the next prompt. Anything it cannot read lets the agent stop.
    static readonly HashSet<string> ChangeCommands = new(StringComparer.Ordinal)
        {
            "apply",
            "tidy",
            "install",
            "new",
            "publish",
            "references",
            "studio close",
            "extension new",
            "app pack",
            "browser",
            "qa"
        };   // qa: older usage logs

    static int Stop(string input)
    {
        string? reason = null;
        var gemini = false;
        try
        {
            if (JsonNode.Parse(input) is JsonObject o)
            {
                gemini = Str(o, "hook_event_name") == "AfterAgent";
                reason = MemoryReminder(o, DateTime.UtcNow);
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or IOException
            or UnauthorizedAccessException or ArgumentException)
        {
            reason = null;
        } // a reminder is never worth failing the agent's session end
        if (reason is null) return 0;
        Console.Out.WriteLine(
            new JsonObject { ["decision"] = gemini ? "deny" : "block", ["reason"] = reason }.ToJsonString());
        return 0;
    }

    // The session-start hook: the project profile as context for the agent, so it needs no command (and no turn) to
    // learn what this project skips. Claude Code and Codex read hookSpecificOutput.additionalContext, Copilot the
    // top-level additionalContext; both are printed. Nothing is printed without a config file.
    static int Session(string input)
    {
        string? text = null;
        try
        {
            var cwd = JsonNode.Parse(input) is JsonObject o ? Str(o, "cwd") : null;
            text = ProjectConfig.SessionText(cwd ?? Environment.CurrentDirectory);
            if (text != null && JsonNode.Parse(input)?["source"]?.ToString() == "compact")
                text = CompactHooks.Resume + "\n" + text;
            // After the profile: one project line, only where context.session is on (off by default; ContextCommand
            // reads the switch).
            if (ContextCommand.SessionLine(cwd ?? Environment.CurrentDirectory) is { } line)
                text = text is null ? line : text + "\n" + line;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or IOException
            or UnauthorizedAccessException or ArgumentException)
        {
            text = null;
        } // no context line is better than a failed session start
        if (text is null) return 0;
        Console.Out.WriteLine(new JsonObject
        {
            ["additionalContext"] = text,
            ["hookSpecificOutput"] = new JsonObject
            {
                ["hookEventName"] = "SessionStart",
                ["additionalContext"] = text
            },
        }.ToJsonString(JsonOutput.Relaxed));
        return 0;
    }

    static string? Str(JsonObject o, params string[] keys) =>
        keys.Select(k => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null)
            .FirstOrDefault(s => !string.IsNullOrEmpty(s));

    internal static string? MemoryReminder(JsonObject o, DateTime now)
    {
        if (o["stop_hook_active"] is JsonValue a && a.TryGetValue<bool>(out var active) && active) return null;
        var cwd = Str(o, "cwd") ?? Environment.CurrentDirectory;
        var config = ProjectConfig.ConcernOf([], cwd);
        if (!config.AllOn("memory.reminder") || !config.AllOn("memory.write")) return null;
        if (!MemStore.Exists(cwd)) return null;
        var log = config.First.Get("usage.log") == "true" ? UsageLog.DefaultPath : null;   // the folder's own setting: the hook may run elsewhere
        if (log is null || !File.Exists(log)) return null;
        var start = now.AddHours(-2);
        if (Str(o, "transcript_path", "transcriptPath") is { } transcript && File.Exists(transcript))
            start = File.GetCreationTimeUtc(transcript);
        var rows = UsageLog.Read(log, maxBytes: 2 * 1024 * 1024).Where(r => r.Ts >= start && !r.InRun).ToList();
        if (rows.Any(
            r =>
                (r.Cmd is "memory add" or "memory revise" or "memory retract" || r.Cmd == "memory dream" && r.Opts.Contains("--import"))
                && r.Exit == 0)) return null;
        var changed =
            rows.Where(r => r.Exit == 0 && ChangeCommands.Contains(r.Cmd)).GroupBy(r => r.Cmd)
                .Select(g => $"{g.Key} {g.Count()}x").ToList();
        if (changed.Count == 0) return null;
        return $"oml: this session ran {string.Join(", ", changed)} and saved nothing to the project memory. Before you finish: if it found something the next agent should know " +
            "(a decision and why, a trap or error and its fix, what the user wants, how to test or log in to the app), save one to three short records: " +
            "oml memory add \"<one fact>\" --kind decision|trap|fact|pref --module <Name> --why \"<reason>\" (recall first. To correct a note, use memory show then memory revise with its revision). " +
            "Save only what a command showed or the user said, and only when you can name the next task that will use it; not what the code or the module already shows. If nothing is worth keeping, say so in one line and finish.";
    }

    const string TestDataOnly =
        "The test-data API is called only through oml test data (create, update, check, cleanup), so every result comes from oml's output.";

    enum Kind { Other, Shell, Edit, Read, Grep, Web }

    // The tool and its arguments, from any of the payloads: tool_name/tool_input (Claude Code, Codex, Gemini CLI,
    // Cursor, Copilot with PascalCase PreToolUse) or toolName/toolArgs (Copilot's own preToolUse; toolArgs may be a
    // JSON string).
    static (Kind Kind, string Tool, JsonObject Input) Payload(JsonObject o)
    {
        var tool = (o["tool_name"] ?? o["toolName"]) is JsonValue t && t.TryGetValue<string>(out var name) ? name : "";
        var raw = o["tool_input"] ?? o["toolArgs"];
        if (raw is JsonValue v && v.TryGetValue<string>(out var text))
            try { raw = JsonNode.Parse(text); } catch (JsonException) { raw = new JsonObject { ["command"] = text }; }
        var input = raw as JsonObject ?? [];
        var kind = tool.ToLowerInvariant() switch
        {
            "bash" or "powershell" or "shell" or "run_shell_command" or "run_in_terminal" or "runinterminal"
                or "execute" => Kind.Shell,
            "edit" or "write" or "multiedit" or "notebookedit" or "strreplace" or "str_replace_editor" or "delete"
                or "write_file" or "replace" or "create" or "apply_patch"
                // the edit tools of VS Code's Local harness
                or "replace_string_in_file" or "multi_replace_string_in_file" or "create_file"
                    or "insert_edit_into_file" or "edit_file" or "edit_notebook_file" or "editfiles"
                    or "createfile" => Kind.Edit,
            "read" or "read_file" or "readfile" or "view" => Kind.Read,
            "grep" or "search_file_content" => Kind.Grep,
            "webfetch" or "web_fetch" => Kind.Web,
            _ => Kind.Other,
        };
        return (kind, tool, input);
    }

    internal static string? Refusal(JsonObject payload)
    {
        var (kind, tool, input) = Payload(payload);
        if (kind == Kind.Other) return null; // a tool with nothing to check costs no file read
        var cwd = Str(payload, "cwd") ?? Environment.CurrentDirectory;
        // Guards, fail closed (ProjectConfig.Concern): on when any project the call concerns has them on, or cannot be
        // read.
        var config = ProjectConfig.ConcernOf([], cwd);
        bool bigDocs = config.AnyOn("hooks.bigDocs"), testApi = config.AnyOn("hooks.testDataApi");
        var noBrowser = config.GuardsExternalBrowser;
        string? Text(params string[] keys) =>
            keys.Select(k => input[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null)
                .FirstOrDefault(s => s is not null);
        int? Number(string key) => input[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;
        var path = Text("file_path", "path", "absolute_path", "notebook_path", "filePath");
        // The app's test passwords: oml types them; an agent never reads or writes the file.
        const string Accounts =
            "test-accounts.local.json holds the app's test passwords: never read or write it. Use a browser script step {\"login\": \"<role>\"} (oml browser accounts lists the roles); the user fills the file.";
        if (kind is Kind.Read or Kind.Edit or Kind.Grep && path is not null
            && path.Replace('\\', '/').EndsWith("/" + Qa.TestAccounts.FileName, StringComparison.OrdinalIgnoreCase))
            return Accounts;
        if (kind == Kind.Shell && Text("command", "command_line", "cmd") is { } shown
            && shown.Contains(Qa.TestAccounts.FileName, StringComparison.OrdinalIgnoreCase)
            && !Rx.OmlCommand.IsMatch(shown)) return Accounts;
        // The project profile is the user's: an agent changes a setting with oml config set, which never lets it turn
        // on a command the user turned off (ProjectConfig.TurnOnRefusal); editing the file would be a way past that.
        const string Profile =
            "the project profile (.oml/oml-config.json) is the user's: change a setting with oml config set <key> <value>, never by editing the file. A command the user turned off (commands.*) stays off until the user turns it on.";
        if (kind == Kind.Edit && path is not null && "/" + path.Trim().Replace('\\', '/') is var p
            && (p.EndsWith("/.oml/" + ProjectConfig.FileName, StringComparison.OrdinalIgnoreCase)
                || p.EndsWith("/.oml/" + ProjectConfig.LegacyFileName, StringComparison.OrdinalIgnoreCase)))
            return Profile;
        if (kind == Kind.Edit
            && Regex.IsMatch(
                Text("command", "patch", "input") ?? "",
                @"^\*\*\* (Add|Update|Delete) File: .*oml-config\.json\s*$",
                RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return Profile;
        if (kind == Kind.Shell && Text("command", "command_line", "cmd") is { } line
            && Rx.Separators.Split(line).Any(p => Rx.ProfileWrite.IsMatch(p) && !Rx.OmlCommand.IsMatch(p)))
            return Profile;
        switch (kind)
        {
            case Kind.Read when bigDocs && BigDoc(path) is { } doc && !Ranged(input):
                return $"{doc.File} is a large reference; do not read it whole. Use {doc.Instead}, or read at most {MaxReadLines} lines at a time (a limit, a view_range, or a start and end line).";
            case Kind.Grep when bigDocs && BigDoc(path) is { } doc && Text("output_mode") == "content"
                && Number("head_limit") is not (> 0 and <= MaxGrepLines):
                return $"Grep in content mode on {doc.File} returns large parts of it. Use {doc.Instead}, or set head_limit to at most {MaxGrepLines}.";
            // A patch (Codex apply_patch) names its files in "*** Update File: <path>" lines.
            case Kind.Edit when IsOml(path)
                || Regex.IsMatch(
                    Text("command", "patch", "input") ?? "",
                    @"^\*\*\* (Add|Update|Delete) File: .*\.oml\s*$",
                    RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant):
                return "rule 9: an .oml file is a binary package. Never edit or write it with a tool; change modules only with oml apply.";
            case Kind.Web when testApi && Text("url") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u)
                && TestDataCommand.AllowedHosts(Environment.CurrentDirectory).Contains(u.Host.ToLowerInvariant()):
                return TestDataOnly;
            case Kind.Shell when Text("command", "command_line", "cmd") is { } command:
                var testHosts = testApi ? TestDataCommand.AllowedHosts(Environment.CurrentDirectory) : [];
                foreach (var part in Rx.Separators.Split(command))
                {
                    // The test-data API only through oml test data, so every value an agent reports comes from oml's
                    // output.
                    if (testHosts.Any(h => part.Contains(h, StringComparison.OrdinalIgnoreCase))
                        && !Regex.IsMatch(
                            part,
                            @"^\s*(&\s*)?(""[^""]*\boml(\.exe)?""|\S*\boml(\.exe)?)\s+test\s+data\b",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        return TestDataOnly;
                    if (noBrowser && Rx.Browser.IsMatch(part) && !Rx.OmlCommand.IsMatch(part))
                        return "this project sets browser = agent (.oml/oml-config.json): look at the app with your own built-in browser tool, not Edge, Chrome or Firefox started from a shell.";
                    if (Rx.OmlWrite.IsMatch(part))
                        return "rule 9: this command writes an .oml file. Change modules only with oml apply (and oml install for a staged copy).";
                    if (bigDocs && Rx.Reader.IsMatch(part) && !Rx.LineLimit.IsMatch(part)
                        && BigDocs.FirstOrDefault(
                            d =>
                                Regex.IsMatch(
                                    part,
                                    @"reference[\\/]" + Regex.Escape(d.File) + @"\b",
                                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) is { File: not null } doc)
                        return $"{doc.File} is a large reference; do not print it whole. Use {doc.Instead}.";
                }
                return null;
        }
        return null;
    }
    // A read of part of a file. Each agent names the range its own way: limit (Claude Code, Cursor, Gemini CLI),
    // view_range [first, last] (Copilot's view), startLine/endLine or start_line/end_line (VS Code's read_file).
    internal static bool Ranged(JsonObject input)
    {
        int? Int(params string[] keys) =>
            keys.Select(k => input[k] is JsonValue v && v.TryGetValue<int>(out var n) ? n : (int?)null)
                .FirstOrDefault(n => n is not null);
        if (Int("limit") is > 0 and <= MaxReadLines) return true;
        if ((input["view_range"] ?? input["viewRange"]) is JsonArray { Count: 2 } range
            && range[0] is JsonValue a && a.TryGetValue<int>(out var first) && range[1] is JsonValue b
                && b.TryGetValue<int>(out var last))
            return last >= first && last - first < MaxReadLines;
        if (Int("endLine", "end_line", "endLineNumberBaseZero", "end") is { } end)
            return end - (Int("startLine", "start_line", "startLineNumberBaseZero", "start", "offset") ?? 1) is >= 0
                and < MaxReadLines;
        return false;
    }

    // Only the skill's own copies (a path that ends in reference\<file>): another project's spec.md is not refused.
    static (string File, string Instead)? BigDoc(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var p = path.Replace('\\', '/').TrimEnd('/');
        foreach (var d in BigDocs)
            if (p.EndsWith("/reference/" + d.File, StringComparison.OrdinalIgnoreCase)) return d;
        return null;
    }

    static bool IsOml(string? path) =>
        path is not null && path.Trim().EndsWith(".oml", StringComparison.OrdinalIgnoreCase);
}
