using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Skills;

static partial class AgentHooks
{
    // The exe path as every shell runs it: forward slashes and no quotes when it has only plain characters.
    static string Exe => Environment.ProcessPath ?? "oml";
    internal static bool NeedsQuotes => !Exe.All(c => char.IsAsciiLetterOrDigit(c) || "_./:~+-\\".Contains(c));
    static string Command(string marker = Marker) =>
        NeedsQuotes ? $"\"{Exe}\"" + marker : Exe.Replace('\\', '/') + marker;

    static bool Ours(JsonNode? entry) =>
        entry?["hooks"] is JsonArray hooks
            && hooks.Any(h => h?["command"] is JsonValue v && v.TryGetValue<string>(out var c)
            && (c.EndsWith(Marker, StringComparison.Ordinal) || c.EndsWith(StopMarker, StringComparison.Ordinal)
                || c.EndsWith(SessionMarker, StringComparison.Ordinal)
                || c.EndsWith(" hooks compact", StringComparison.Ordinal)
                || c.EndsWith(" hooks compacted", StringComparison.Ordinal))
                && c.Contains("oml", StringComparison.OrdinalIgnoreCase));

    // The settings file, or null when it is not valid JSON (then nothing is written).
    internal static JsonObject? Load(string settings, out string? error)
    {
        error = null;
        if (!File.Exists(settings)) return [];
        try
        {
            if (JsonNode.Parse(
                File.ReadAllText(settings),
                documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                }) is JsonObject o) return o;
            error = $"{settings} is not a JSON object; fix or remove it first. Nothing was changed.";
        }
        catch (JsonException e)
        {
            error = $"{settings} is not valid JSON ({e.Message}); fix or remove it first. Nothing was changed.";
        }
        return null;
    }

    internal static void Save(string settings, JsonObject root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, root.ToJsonString(JsonOutput.RelaxedIndented) + Environment.NewLine);
    }

    // Hook files in a project whose oml command starts with a quoted path: PowerShell (GitHub Copilot on Windows)
    // cannot run it, so the hook errors and Copilot denies every tool call.
    internal static List<string> QuotedHooks(string dir)
    {
        var found = new List<string>();
        foreach (var t in Targets.Where(t => t.Agent != "copilot"))
        {
            var file = Path.Combine(dir, t.File);
            if (!File.Exists(file) || Load(file, out _) is not { } root) continue;
            var command =
                Entries(root, t)?.FirstOrDefault(Ours)?["hooks"]?.AsArray()
                    .Select(h => h?["command"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : null)
                    .FirstOrDefault(c => c?.EndsWith(Marker, StringComparison.Ordinal) == true);
            if (command is not null && command.StartsWith('"')
                && Entries(root, t)?.FirstOrDefault(Ours)?["hooks"]?[0]?["powershell"] is null) found.Add(t.File);
        }
        return found;
    }

    // oml's pre-tool hook is installed for this agent (claude, copilot, codex, gemini) in the folder.
    internal static bool HooksInstalled(string dir, string agent)
    {
        if (Targets.FirstOrDefault(t => t.Agent == agent) is not { } t) return false;
        var file = Path.Combine(dir, t.File);
        return File.Exists(file) && Load(file, out _) is { } root
            && Entries(root, t)?.Any(t.Agent == "copilot" ? OursFlat : Ours) == true;
    }

    // `oml project refresh`: writes oml's hook entries again for each agent that already has them (the path of oml.exe,
    // the newer events), and leaves the others alone; nothing is installed for an agent without hooks. dryRun: lists
    // only. Each item: agent, file, result ("rewritten", "would rewrite", "unchanged", or "unreadable" with a hint).
    internal static List<object> Refresh(string dir, bool dryRun)
    {
        var list = new List<object>();
        foreach (var t in Targets)
        {
            var file = Path.Combine(dir, t.File);
            if (!HooksInstalled(dir, t.Agent)) continue;
            if (Load(file, out var error) is not { } root)
            {
                list.Add(new { agent = t.Agent, file, result = "unreadable", hint = error });
                continue;
            }
            var scratch = Path.Combine(Path.GetTempPath(), "oml-hooks-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                Install(t, scratch, root);
                var changed = File.ReadAllText(scratch) != File.ReadAllText(file);
                if (changed && !dryRun && Load(file, out _) is { } again) Install(t, file, again);
                list.Add(
                    new
                    {
                        agent = t.Agent,
                        file,
                        result = !changed ? "unchanged" : dryRun ? "would rewrite"
                        : "rewritten"
                    });
            }
            finally { if (File.Exists(scratch)) File.Delete(scratch); }
        }
        return list;
    }

    static JsonArray? Entries(JsonObject root, Target t, bool stop = false) =>
        root["hooks"]?[stop ? t.StopEvent : t.Event] as JsonArray;

    // Copilot's entries are flat: the command sits on the entry itself, with no matcher and no nested hooks list.
    static bool OursFlat(JsonNode? entry) =>
        entry?["command"] is JsonValue v && v.TryGetValue<string>(out var c)
            && c.Contains("oml", StringComparison.OrdinalIgnoreCase)
        && (c.EndsWith(Marker, StringComparison.Ordinal) || c.EndsWith(StopMarker, StringComparison.Ordinal)
            || c.EndsWith(SessionMarker, StringComparison.Ordinal));

    static object CopilotStatus(Target t, string file, JsonObject root)
    {
        var command = Entries(root, t)?.FirstOrDefault(OursFlat)?["command"]?.GetValue<string>();
        var exe =
            command is null ? null : Regex.Match(command, "^\"([^\"]+)\"") is { Success: true } quoted
            ? quoted.Groups[1].Value : command[..^Marker.Length];
        return new
        {
            agent = t.Agent,
            @for = t.For,
            file,
            installed = command is not null,
            memoryReminder = Entries(root, t, stop: true)?.Any(OursFlat) == true,
            compaction = root["hooks"]?["preCompact"] is JsonArray { Count: > 0 } &&
                root["hooks"]?["postToolUse"] is JsonArray { Count: > 0 },
            exeFound = exe is null ? (bool?)null : File.Exists(exe),
            hint = exe is not null && !File.Exists(exe) ? "oml.exe moved: run oml hooks install again." : null,
        };
    }

    static object CopilotInstall(Target t, string file)
    {
        var replaced = File.Exists(file);
        JsonObject Entry(string marker)
        {
            var e = new JsonObject { ["type"] = "command", ["command"] = Command(marker), ["timeoutSec"] = 10 };
            // On Windows Copilot runs the powershell line; the call operator makes a quoted path a command there.
            if (OperatingSystem.IsWindows()) e["powershell"] = $"& \"{Exe}\"" + marker;
            return e;
        }
        var root = new JsonObject
        {
            ["version"] = 1,
            ["hooks"] = new JsonObject
            {
                [t.Event] = new JsonArray(Entry(Marker)),
                [t.SessionEvent] = new JsonArray(Entry(SessionMarker)),
                ["preCompact"] = new JsonArray(Entry(" hooks copilot-compact")),
                ["postToolUse"] = new JsonArray(Entry(" hooks copilot-resume")),
                [t.StopEvent] = new JsonArray(Entry(StopMarker)),
            },
        };
        Save(file, root);
        return new
        {
            agent = t.Agent,
            @for = t.For,
            file,
            installed = true,
            memoryReminder = true,
            sessionProfile = true,
            replaced,
            note = "In VS Code, choose Copilot as the session target (agent hooks are a preview there); your organization may limit hooks. The file holds this machine's oml path: keep it out of git.",
        };
    }

    static object Status(Target t, string file, JsonObject root)
    {
        if (t.Agent == "copilot") return CopilotStatus(t, file, root);
        var entry = Entries(root, t)?.FirstOrDefault(Ours);
        var command =
            entry?["hooks"]?.AsArray()
                .Select(h => h?["command"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : null)
                .FirstOrDefault(c => c?.EndsWith(Marker, StringComparison.Ordinal) == true);
        var exe =
            command is null ? null : Regex.Match(command, "^\"([^\"]+)\"") is { Success: true } quoted
            ? quoted.Groups[1].Value : command[..^Marker.Length];
        var old = command is not null && command.StartsWith('"') && !NeedsQuotes;
        return new
        {
            agent = t.Agent,
            @for = t.For,
            file,
            installed = entry is not null,
            memoryReminder = Entries(root, t, stop: true)?.Any(Ours) == true,
            exeFound = exe is null ? (bool?)null : File.Exists(exe),
            hint = exe is not null && !File.Exists(exe) ? "oml.exe moved: run oml hooks install again."
                : old
                    ? "The hook command starts with a quoted path, which fails in GitHub Copilot on Windows (PowerShell): run oml hooks install again."
                : entry is not null && root["hooks"]?[t.SessionEvent] is not JsonArray { Count: > 0 }
                    ? "No session profile hook yet (added in 1.22): run oml hooks install again."
                : entry is not null && Entries(root, t, stop: true)?.Any(Ours) != true
                    ? "No memory reminder yet (added in 1.17): run oml hooks install again." : null,
        };
    }

    static object Install(Target t, string file, JsonObject root)
    {
        if (t.Agent == "copilot") return CopilotInstall(t, file);
        if (root["hooks"] is not JsonObject hooks) root["hooks"] = hooks = [];
        var replaced = false;
        var bindings = new List<(string, string, string)>
        {
            (t.Event, t.Matcher, Marker),
            (t.StopEvent, "", StopMarker),
            (t.SessionEvent, "", SessionMarker)
        };
        if (t.Agent == "claude") bindings.Add(("PreCompact", "", " hooks compact"));
        if (t.Agent == "codex") bindings.Add(("PostCompact", "", " hooks compacted"));
        foreach (var (eventName, matcher, marker) in bindings)
        {
            if (hooks[eventName] is not JsonArray list) hooks[eventName] = list = [];
            foreach (var old in list.Where(Ours).ToList()) { list.Remove(old); replaced = true; }
            list.Add(new JsonObject
            {
                // The end-of-turn events take no matcher, but Cursor skips a Claude Code hook entry that has none.
                ["matcher"] = matcher,
                // Claude Code and Codex count the timeout in seconds, Gemini CLI in milliseconds.
                ["hooks"] = new JsonArray(HookCommand(t, marker)),
            });
        }
        Save(file, root);
        return new
        {
            agent = t.Agent,
            @for = t.For,
            file,
            installed = true,
            memoryReminder = true,
            sessionProfile = true,
            replaced,
            note = NeedsQuotes && t.Agent == "claude"
                ? "The path of oml has a space or a special character, so the hook command is quoted. GitHub Copilot on Windows reads the powershell line beside it; if its tool calls are denied with 'hook errored', put oml in a folder without spaces and install again." : null,
        };
    }

    static JsonObject HookCommand(Target t, string marker)
    {
        var hook = new JsonObject
        {
            ["type"] = "command",
            ["command"] = Command(marker),
            ["timeout"] = t.Agent == "gemini" ? 10000 : 10
        };
        // Copilot takes `powershell` over `command` on Windows; the call operator makes a quoted path a command there.
        if (NeedsQuotes && t.Agent == "claude" && OperatingSystem.IsWindows())
            hook["powershell"] = $"& \"{Exe}\"" + marker;
        return hook;
    }

    static object Remove(Target t, string file, JsonObject root)
    {
        if (t.Agent == "copilot")
        {
            var mine = File.Exists(file) && Entries(root, t)?.Any(OursFlat) == true;
            if (mine) File.Delete(file);
            return new { agent = t.Agent, file, removed = mine };
        }
        var removed = false;
        foreach (var eventName in new[] { t.Event, t.StopEvent, t.SessionEvent, "PreCompact", "PostCompact" })
            if (root["hooks"]?[eventName] is JsonArray list)
            {
                foreach (var old in list.Where(Ours).ToList()) { list.Remove(old); removed = true; }
                if (list.Count == 0) (root["hooks"] as JsonObject)!.Remove(eventName);
            }
        if (root["hooks"] is JsonObject { Count: 0 }) root.Remove("hooks");
        // A file that held only oml's hook goes; a file with the user's own settings stays.
        if (removed && root.Count == 0) File.Delete(file);
        else if (removed) Save(file, root);
        return new { agent = t.Agent, file, removed };
    }
}
