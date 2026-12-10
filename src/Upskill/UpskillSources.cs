using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OmlCli.Upskill;

// What `oml upskill collect` reads: one person's prompts and the tool calls their coding agents made, from every harness
// on this machine that kept a history of this project (Claude Code, Qwen Code, GitHub Copilot, Codex, Cursor, Gemini CLI,
// VS Code's Copilot chat). Every reader is tolerant: a line it does not understand is skipped, a folder it cannot read
// becomes a note, and a harness that is not installed is listed as missing. Nothing is written, sent or kept here.
// Formats change between versions (skill/frontend/upskill/sources.md): the readers look fields up by name.

// What the person typed (a prompt) and what the agent ran (a call with its result).
internal sealed record UPrompt(DateTime Ts, string Harness, string Session, string Text, int Images, int Pastes);
internal sealed record UCall(DateTime Ts, string Harness, string Session, string Tool, string Command, bool Shell, bool Failed, bool Refused, long Chars, string Head);
internal sealed record USource(string Harness, string Path, int Files, int Sessions, int Prompts, int Calls, DateTime? From, DateTime? To, string? Note);
internal sealed record UMissing(string Harness, string[] Looked, string Why);

// One session file's yield.
internal sealed class UFile
{
    public string Harness = "", Session = "";
    public List<UPrompt> Prompts = [];
    public List<UCall> Calls = [];
    public Dictionary<string, int> Slash = new(StringComparer.Ordinal);
    public int Interrupts;
    public string? Note;
    // The file names another folder than the project: it is not a source of this project.
    public bool Foreign;
}

internal sealed class UHistory
{
    public List<UPrompt> Prompts = [];
    public List<UCall> Calls = [];
    public List<USource> Sources = [];
    public List<UMissing> Missing = [];
    public Dictionary<string, int> Slash = new(StringComparer.Ordinal);
    public int Interrupts;
    public List<string> Notes = [];
    public List<string> MatchedFolders = [];
}

internal static class UpskillSources
{
    // The project to look for: its folder name (and any extra names) as a whole path part, in the plain and the dashed form.
    internal sealed record Target(string Root, string[] Names, string Home, string AppData)
    {
        public string[] Dashed => Names.Select(Dash).Distinct().ToArray();

        // The folder, or any folder inside it, has this name as a whole path part (either separator, any case).
        public bool PathMatches(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            return parts.Any(p => Names.Any(n => string.Equals(p, n, StringComparison.OrdinalIgnoreCase)));
        }

        // A folder name written the way Claude Code, Cursor and Qwen write a path: letters and digits kept, the rest a dash.
        public bool DashedMatches(string folderName)
        {
            var d = folderName.ToLowerInvariant();
            return Dashed.Any(n => d == n || d.EndsWith("-" + n, StringComparison.Ordinal) || d.Contains("-" + n + "-", StringComparison.Ordinal));
        }
    }

    internal static string Dash(string name) => Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]", "-");

    static string Tilde(string path, string home) =>
        path.StartsWith(home, StringComparison.OrdinalIgnoreCase) ? "~" + path[home.Length..].Replace('\\', '/') : path.Replace('\\', '/');

    // ---- all harnesses ----

    public static UHistory Collect(Target t, DateTime? since)
    {
        var history = new UHistory();
        var readers = new (string Harness, Func<Target, List<(string Path, string Folder, List<string> Files)>> Find, Func<string, Target, UFile> Read, string[] Looked)[]
        {
            ("claude", FindClaude, ReadClaude, ["~/.claude/projects"]),
            ("qwen", FindQwen, ReadQwen, ["~/.qwen/projects"]),
            ("copilot", FindCopilot, ReadCopilot, ["~/.copilot/session-state"]),
            ("codex", FindCodex, ReadCodex, ["~/.codex/sessions"]),
            ("cursor", FindCursor, ReadCursor, ["~/.cursor/projects"]),
            ("gemini", FindGemini, ReadGemini, ["~/.gemini/tmp"]),
            ("vscode", FindVsCode, ReadVsCode, ["Code/User/workspaceStorage", "Cursor/User/workspaceStorage"]),
        };
        foreach (var (harness, find, read, looked) in readers)
        {
            List<(string Path, string Folder, List<string> Files)> places;
            try { places = find(t); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                history.Missing.Add(new UMissing(harness, looked, "cannot be read: " + e.Message));
                continue;
            }
            if (places.Count == 0)
            {
                history.Missing.Add(new UMissing(harness, looked, harnessInstalled(harness, t) ? "installed, but no session of this project" : "not installed on this machine"));
                continue;
            }
            var counted = 0;
            foreach (var (path, folder, files) in places)
            {
                var results = new ConcurrentBag<UFile>();
                Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount) }, file =>
                {
                    try { results.Add(read(file, t)); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
                    { results.Add(new UFile { Harness = harness, Session = Path.GetFileNameWithoutExtension(file), Note = $"{Path.GetFileName(file)}: {e.Message}" }); }
                });
                if (results.All(r => r.Foreign)) continue;
                counted++;
                var prompts = results.SelectMany(r => r.Prompts).Where(p => since is null || p.Ts >= since).ToList();
                var calls = results.SelectMany(r => r.Calls).Where(c => since is null || c.Ts >= since).ToList();
                foreach (var r in results)
                {
                    foreach (var (k, v) in r.Slash) history.Slash[k] = history.Slash.GetValueOrDefault(k) + v;
                    history.Interrupts += r.Interrupts;
                    if (r.Note is not null) history.Notes.Add($"{harness}: {r.Note}");
                }
                history.Prompts.AddRange(prompts);
                history.Calls.AddRange(calls);
                var times = prompts.Select(p => p.Ts).Concat(calls.Select(c => c.Ts)).Where(d => d != default).ToList();
                var sessions = prompts.Select(p => p.Session).Concat(calls.Select(c => c.Session)).Distinct().Count();
                history.Sources.Add(new USource(harness, Tilde(path, t.Home), results.Count(r => !r.Foreign), sessions, prompts.Count, calls.Count,
                    times.Count > 0 ? times.Min() : null, times.Count > 0 ? times.Max() : null, folder.Length > 0 ? folder : null));
                history.MatchedFolders.Add(Tilde(path, t.Home));
            }
            if (counted == 0)
                history.Missing.Add(new UMissing(harness, looked, "installed, but no session of this project"));
        }
        history.Prompts = history.Prompts.OrderBy(p => p.Ts).ThenBy(p => p.Session, StringComparer.Ordinal).ToList();
        history.Calls = history.Calls.OrderBy(c => c.Ts).ThenBy(c => c.Session, StringComparer.Ordinal).ToList();
        return history;

        static bool harnessInstalled(string harness, Target t) => harness switch
        {
            "claude" => Directory.Exists(Path.Combine(t.Home, ".claude")),
            "qwen" => Directory.Exists(Path.Combine(t.Home, ".qwen")),
            "copilot" => Directory.Exists(Path.Combine(t.Home, ".copilot")),
            "codex" => Directory.Exists(Path.Combine(t.Home, ".codex")),
            "cursor" => Directory.Exists(Path.Combine(t.Home, ".cursor")),
            "gemini" => Directory.Exists(Path.Combine(t.Home, ".gemini")),
            _ => Directory.Exists(Path.Combine(t.AppData, "Code")) || Directory.Exists(Path.Combine(t.AppData, "Cursor")),
        };
    }

    // ---- shared helpers ----

    static readonly string[] ShellTools = ["bash", "powershell", "shell", "run_shell_command", "shell_command", "exec_command", "local_shell", "execute", "run_in_terminal", "terminal", "pwsh", "cmd"];
    internal static bool IsShell(string tool) => ShellTools.Contains(tool.ToLowerInvariant());

    static JsonElement? P(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
    static string? S(JsonElement e, string name) => P(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    static bool B(JsonElement e, string name) => P(e, name) is { } v && v.ValueKind == JsonValueKind.True;

    static DateTime Time(string? text, DateTime fallback) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : fallback;
    static DateTime Millis(JsonElement? e, DateTime fallback) =>
        e is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var ms) && ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : fallback;

    // The text of a content value: a string, or the text parts of an array (strings, {text}, {type:"text",text}).
    static string TextOf(JsonElement? e)
    {
        if (e is not { } v) return "";
        switch (v.ValueKind)
        {
            case JsonValueKind.String: return v.GetString() ?? "";
            case JsonValueKind.Array:
                var sb = new StringBuilder();
                foreach (var part in v.EnumerateArray())
                {
                    var t = part.ValueKind == JsonValueKind.String ? part.GetString() : S(part, "text");
                    if (string.IsNullOrEmpty(t)) continue;
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(t);
                }
                return sb.ToString();
            case JsonValueKind.Object: return S(v, "text") ?? S(v, "output") ?? S(v, "content") ?? v.GetRawText();
            default: return "";
        }
    }

    static readonly Regex IdeTag = new(@"<(ide_[a-z_]+|system-reminder|user-prompt-submit-hook)>.*?</\1>", RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    static readonly Regex CommandName = new(@"<command-name>\s*/?([^<\s]+)\s*</command-name>", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    static readonly Regex SlashWord = new(@"^/([A-Za-z][\w:.-]{0,60})(\s|$)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    static readonly string[] NotPrompts = ["<local-command-", "<command-message>", "<task-notification", "<bash-input>", "<bash-stdout>", "Caveat: The messages below were generated by the user while running local commands", "<environment_context>", "<user_instructions>", "# AGENTS.md instructions", "<turn_aborted>", "<permissions instructions>"];

    // One typed message into what it is: a prompt (with its attachments counted), a slash command, an interruption, or none of them.
    static void AddPrompt(UFile f, DateTime ts, string? raw, int imageParts = 0)
    {
        if (string.IsNullOrWhiteSpace(raw) && imageParts == 0) return;
        raw ??= "";
        try
        {
            if (CommandName.Match(raw) is { Success: true } named) { var n = named.Groups[1].Value; f.Slash[n] = f.Slash.GetValueOrDefault(n) + 1; return; }
            var text = IdeTag.Replace(raw, "").Trim();
            if (text.Length == 0 && imageParts == 0) return;
            if (NotPrompts.Any(p => text.StartsWith(p, StringComparison.Ordinal))) return;
            if (text.StartsWith("[Request interrupted by user", StringComparison.Ordinal)) { f.Interrupts++; return; }
            if (SlashWord.Match(text) is { Success: true } slash && !text.Contains('\n') && text.Length < 200)
            {
                var n = slash.Groups[1].Value; f.Slash[n] = f.Slash.GetValueOrDefault(n) + 1;
                if (text.Length <= n.Length + 1) return;   // a bare "/clear" is no prompt
            }
            var images = imageParts + Regex.Count(text, @"\[Image #\d+\]");
            var pastes = Regex.Count(text, @"\[Pasted text #\d+");
            f.Prompts.Add(new UPrompt(ts, f.Harness, f.Session, text, images, pastes));
        }
        catch (RegexMatchTimeoutException) { f.Prompts.Add(new UPrompt(ts, f.Harness, f.Session, raw.Trim(), imageParts, 0)); }
    }

    static readonly Regex RefusalText = new(@"(doesn't want to (proceed|take)|permission (to use .* )?(has been |was )?denied|denied by|denied this|blocked by|is off for this project|not allowed|was refused|only the user turns|needs the user's yes|requires (the user's )?approval|user rejected|rejected by the user|hook .*(block|den))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    static bool LooksRefused(string head)
    {
        try { return RefusalText.IsMatch(head); } catch (RegexMatchTimeoutException) { return false; }
    }

    const int HeadChars = 600;
    static string Head(string text) => text.Length <= HeadChars ? text : text[..HeadChars];

    static UCall Call(DateTime ts, UFile f, string tool, string command, bool failed, long chars, string text, bool refused = false)
    {
        var head = Head(text);
        var denied = refused || failed && LooksRefused(head);
        return new UCall(ts, f.Harness, f.Session, tool, command, IsShell(tool), failed && !denied, denied, chars, head);
    }

    static string Describe(string tool, JsonElement? input)
    {
        if (input is not { } i || i.ValueKind != JsonValueKind.Object) return tool;
        if (IsShell(tool))
        {
            if (P(i, "command") is { } c) return c.ValueKind == JsonValueKind.Array ? string.Join(' ', c.EnumerateArray().Select(x => x.ToString())) : c.ToString();
            if (S(i, "cmd") is { } cmd) return cmd;
        }
        foreach (var key in new[] { "file_path", "path", "pattern", "url", "query", "description" })
            if (S(i, key) is { Length: > 0 } v) return $"{tool} {v}";
        return tool;
    }

    static IEnumerable<string> Lines(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line) yield return line;
    }

    static JsonDocument? Parse(string line)
    {
        try { return JsonDocument.Parse(line); } catch (JsonException) { return null; }
    }

    static IEnumerable<string> Files(string folder, string pattern, SearchOption option = SearchOption.TopDirectoryOnly) =>
        Directory.Exists(folder) ? Directory.EnumerateFiles(folder, pattern, option) : [];

    // The first cwd a file names, for a harness that writes one on each line.
    static bool FolderOk(Target t, ref bool? verdict, string? cwd)
    {
        if (verdict is not null || string.IsNullOrEmpty(cwd)) return verdict ?? true;
        verdict = t.PathMatches(cwd);
        return verdict.Value;
    }

    // ---- Claude Code: ~/.claude/projects/<path as dashes>/<session>.jsonl ----

    static List<(string, string, List<string>)> FindClaude(Target t)
    {
        var root = Path.Combine(t.Home, ".claude", "projects");
        var found = new List<(string, string, List<string>)>();
        if (!Directory.Exists(root)) return found;
        foreach (var dir in Directory.EnumerateDirectories(root).Where(d => t.DashedMatches(Path.GetFileName(d))))
        {
            var files = Files(dir, "*.jsonl").ToList();
            if (files.Count > 0) found.Add((dir, "", files));
        }
        return found;
    }

    static UFile ReadClaude(string file, Target t)
    {
        var f = new UFile { Harness = "claude", Session = Path.GetFileNameWithoutExtension(file) };
        var written = File.GetLastWriteTimeUtc(file);
        var pending = new Dictionary<string, (DateTime Ts, string Tool, string Command)>(StringComparer.Ordinal);
        bool? folderOk = null;
        foreach (var line in Lines(file))
        {
            var user = line.Contains("\"type\":\"user\"", StringComparison.Ordinal);
            if (!user && !line.Contains("\"type\":\"assistant\"", StringComparison.Ordinal)) continue;
            using var doc = Parse(line);
            if (doc is null) continue;
            var root = doc.RootElement;
            if (S(root, "type") is not ("user" or "assistant") || B(root, "isSidechain")) continue;
            if (!FolderOk(t, ref folderOk, S(root, "cwd"))) { f.Foreign = true; return f; }
            if (S(root, "sessionId") is { Length: > 0 } sid) f.Session = sid;
            var ts = Time(S(root, "timestamp"), written);
            var content = P(P(root, "message") ?? default, "content");
            if (S(root, "type") == "assistant")
            {
                if (content is { ValueKind: JsonValueKind.Array } parts)
                    foreach (var part in parts.EnumerateArray())
                        if (S(part, "type") == "tool_use" && S(part, "id") is { } id)
                        {
                            var tool = S(part, "name") ?? "tool";
                            pending[id] = (ts, tool, Describe(tool, P(part, "input")));
                        }
                continue;
            }
            if (B(root, "isMeta")) continue;
            if (content is { ValueKind: JsonValueKind.String } s) { AddPrompt(f, ts, s.GetString()); continue; }
            if (content is not { ValueKind: JsonValueKind.Array } array) continue;
            var text = new StringBuilder();
            var images = 0;
            foreach (var part in array.EnumerateArray())
                switch (S(part, "type"))
                {
                    case "text": if (S(part, "text") is { } tx) { if (text.Length > 0) text.Append('\n'); text.Append(tx); } break;
                    case "image": images++; break;
                    case "tool_result":
                        var body = TextOf(P(part, "content"));
                        var name = S(part, "tool_use_id") ?? "";
                        var (cts, tool2, command) = pending.Remove(name, out var p) ? p : (ts, "tool", "tool");
                        f.Calls.Add(Call(cts, f, tool2, command, B(part, "is_error"), body.Length, body));
                        break;
                }
            if (text.Length > 0 || images > 0) AddPrompt(f, ts, text.ToString(), images);
        }
        foreach (var (_, (ts, tool, command)) in pending) f.Calls.Add(Call(ts, f, tool, command, false, 0, ""));   // no result came: not a failure
        return f;
    }

    // ---- Qwen Code: ~/.qwen/projects/<path as dashes>/chats/<session>.jsonl ----

    static List<(string, string, List<string>)> FindQwen(Target t)
    {
        var root = Path.Combine(t.Home, ".qwen", "projects");
        var found = new List<(string, string, List<string>)>();
        if (!Directory.Exists(root)) return found;
        foreach (var dir in Directory.EnumerateDirectories(root).Where(d => t.DashedMatches(Path.GetFileName(d))))
        {
            var files = Files(Path.Combine(dir, "chats"), "*.jsonl").ToList();
            if (files.Count > 0) found.Add((dir, "", files));
        }
        return found;
    }

    static readonly Regex ExitCode = new(@"(?mi)^\s*Exit Code:\s*(-?\d+)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    static UFile ReadQwen(string file, Target t)
    {
        var f = new UFile { Harness = "qwen", Session = Path.GetFileNameWithoutExtension(file) };
        var written = File.GetLastWriteTimeUtc(file);
        var pending = new Dictionary<string, (DateTime Ts, string Tool, string Command)>(StringComparer.Ordinal);
        bool? folderOk = null;
        foreach (var line in Lines(file))
        {
            if (!line.Contains("\"type\":\"user\"", StringComparison.Ordinal) && !line.Contains("\"type\":\"assistant\"", StringComparison.Ordinal) && !line.Contains("\"type\":\"tool_result\"", StringComparison.Ordinal)) continue;
            using var doc = Parse(line);
            if (doc is null) continue;
            var root = doc.RootElement;
            var type = S(root, "type");
            if (type is not ("user" or "assistant" or "tool_result")) continue;
            if (!FolderOk(t, ref folderOk, S(root, "cwd"))) { f.Foreign = true; return f; }
            if (S(root, "sessionId") is { Length: > 0 } sid) f.Session = sid;
            var ts = Time(S(root, "timestamp"), written);
            if (P(P(root, "message") ?? default, "parts") is not { ValueKind: JsonValueKind.Array } parts) continue;
            if (type == "user")
            {
                if (S(root, "provenance") is { } who && who != "real_user") continue;
                AddPrompt(f, ts, TextOf(parts));
                continue;
            }
            foreach (var part in parts.EnumerateArray())
            {
                if (P(part, "functionCall") is { } call && S(call, "id") is { } cid)
                {
                    var tool = S(call, "name") ?? "tool";
                    pending[cid] = (ts, tool, Describe(tool, P(call, "args")));
                }
                else if (P(part, "functionResponse") is { } reply)
                {
                    var response = P(reply, "response");
                    var body = response is { } r ? (S(r, "output") ?? S(r, "error") ?? r.GetRawText()) : "";
                    var failed = response is { } r2 && (P(r2, "error") is not null || ExitCodeFailed(body));
                    var (cts, tool, command) = pending.Remove(S(reply, "id") ?? "", out var p) ? p : (ts, S(reply, "name") ?? "tool", S(reply, "name") ?? "tool");
                    f.Calls.Add(Call(cts, f, tool, command, failed, body.Length, body));
                }
            }
        }
        foreach (var (_, (ts, tool, command)) in pending) f.Calls.Add(Call(ts, f, tool, command, false, 0, ""));
        return f;
    }

    static bool ExitCodeFailed(string body)
    {
        try { return ExitCode.Match(body) is { Success: true } m && m.Groups[1].Value != "0"; } catch (RegexMatchTimeoutException) { return false; }
    }

    // ---- GitHub Copilot CLI: ~/.copilot/session-state/<id>/events.jsonl ----

    static List<(string, string, List<string>)> FindCopilot(Target t)
    {
        var root = Path.Combine(t.Home, ".copilot", "session-state");
        var found = new List<(string, string, List<string>)>();
        if (!Directory.Exists(root)) return found;
        var files = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var events = Path.Combine(dir, "events.jsonl");
            if (!File.Exists(events)) continue;
            var cwd = CopilotFolder(dir, events);
            if (cwd is not null && t.PathMatches(cwd)) files.Add(events);
        }
        if (files.Count > 0) found.Add((root, Directory.Exists(Path.Combine(t.Home, ".copilot", "session-store.db")) || File.Exists(Path.Combine(t.Home, ".copilot", "session-store.db")) ? "session-store.db (SQLite) is not read" : "", files));
        return found;
    }

    // The folder a Copilot session ran in: workspace.yaml (cwd:), else the session.start line.
    static string? CopilotFolder(string dir, string events)
    {
        var yaml = Path.Combine(dir, "workspace.yaml");
        if (File.Exists(yaml))
            foreach (var l in File.ReadLines(yaml))
                if (l.StartsWith("cwd:", StringComparison.Ordinal) || l.StartsWith("git_root:", StringComparison.Ordinal)) return l[(l.IndexOf(':') + 1)..].Trim().Trim('"', '\'');
        foreach (var line in Lines(events).Take(20))
        {
            if (!line.Contains("session.start", StringComparison.Ordinal)) continue;
            using var doc = Parse(line);
            if (doc is not null && P(P(doc.RootElement, "data") ?? default, "context") is { } ctx) return S(ctx, "cwd");
        }
        return null;
    }

    static UFile ReadCopilot(string file, Target t)
    {
        var f = new UFile { Harness = "copilot", Session = Path.GetFileName(Path.GetDirectoryName(file)) ?? "" };
        var written = File.GetLastWriteTimeUtc(file);
        var pending = new Dictionary<string, (DateTime Ts, string Tool, string Command)>(StringComparer.Ordinal);
        foreach (var line in Lines(file))
        {
            if (!line.Contains("\"user.message\"", StringComparison.Ordinal) && !line.Contains("\"tool.execution_", StringComparison.Ordinal)) continue;
            using var doc = Parse(line);
            if (doc is null) continue;
            var root = doc.RootElement;
            var data = P(root, "data") ?? default;
            var ts = Time(S(root, "timestamp"), written);
            switch (S(root, "type"))
            {
                case "user.message": AddPrompt(f, ts, S(data, "content")); break;
                case "tool.execution_start":
                    if (S(data, "toolCallId") is { } id)
                    {
                        var tool = S(data, "toolName") ?? "tool";
                        pending[id] = (ts, tool, Describe(tool, P(data, "arguments")));
                    }
                    break;
                case "tool.execution_complete":
                    var (cts, tool2, command) = pending.Remove(S(data, "toolCallId") ?? "", out var p) ? p : (ts, "tool", "tool");
                    var error = P(data, "error");
                    var message = error is { } e ? (S(e, "message") ?? e.ToString()) : "";
                    var result = P(data, "result") is { } res ? TextOf(P(res, "content") ?? P(res, "detailedContent") ?? res) : "";
                    var failed = !(P(data, "success") is { ValueKind: JsonValueKind.True });
                    f.Calls.Add(Call(cts, f, tool2, command, failed, (failed ? message : result).Length, failed ? message : result,
                        refused: error is { } e2 && S(e2, "code") == "denied"));
                    break;
            }
        }
        foreach (var (_, (ts, tool, command)) in pending) f.Calls.Add(Call(ts, f, tool, command, false, 0, ""));
        return f;
    }

    // ---- Codex: ~/.codex/sessions/<y>/<m>/<d>/rollout-*.jsonl (the folder is in the first line) ----

    static List<(string, string, List<string>)> FindCodex(Target t)
    {
        var root = Path.Combine(t.Home, ".codex", "sessions");
        var found = new List<(string, string, List<string>)>();
        if (!Directory.Exists(root)) return found;
        var files = Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories).Where(f =>
        {
            foreach (var line in Lines(f).Take(5))
            {
                using var doc = Parse(line);
                if (doc is null) continue;
                var cwd = S(P(doc.RootElement, "payload") ?? default, "cwd") ?? S(doc.RootElement, "cwd");
                if (cwd is not null) return t.PathMatches(cwd);
            }
            return false;
        }).ToList();
        if (files.Count > 0) found.Add((root, "history.jsonl has no folder, so only the sessions are used", files));
        return found;
    }

    static UFile ReadCodex(string file, Target t)
    {
        var f = new UFile { Harness = "codex", Session = Path.GetFileNameWithoutExtension(file) };
        var written = File.GetLastWriteTimeUtc(file);
        var typed = new List<(DateTime, string)>();
        var fallback = new List<(DateTime, string)>();
        var pending = new Dictionary<string, (DateTime Ts, string Tool, string Command)>(StringComparer.Ordinal);
        foreach (var line in Lines(file))
        {
            using var doc = Parse(line);
            if (doc is null) continue;
            var root = doc.RootElement;
            var payload = P(root, "payload") ?? default;
            var ts = Time(S(root, "timestamp"), written);
            var kind = S(payload, "type");
            switch (S(root, "type"))
            {
                case "session_meta": if (S(payload, "id") is { Length: > 0 } sid) f.Session = sid; break;
                case "event_msg" when kind == "user_message": typed.Add((ts, S(payload, "message") ?? "")); break;
                case "response_item":
                    if (kind == "message" && S(payload, "role") == "user") fallback.Add((ts, TextOf(P(payload, "content"))));
                    else if (kind is "function_call" or "custom_tool_call" && S(payload, "call_id") is { } cid)
                    {
                        var tool = S(payload, "name") ?? "tool";
                        var args = S(payload, "arguments") ?? S(payload, "input") ?? "";
                        string command = tool;
                        try
                        {
                            using var a = JsonDocument.Parse(args);
                            command = Describe(tool, a.RootElement.Clone());
                        }
                        catch (JsonException) { command = args.Length > 0 ? args : tool; }
                        pending[cid] = (ts, tool, command);
                    }
                    else if (kind is "function_call_output" or "custom_tool_call_output")
                    {
                        var output = P(payload, "output") is { } o ? TextOf(o) : "";
                        var failed = false;
                        try
                        {
                            using var parsed = JsonDocument.Parse(output);
                            if (P(P(parsed.RootElement, "metadata") ?? default, "exit_code") is { ValueKind: JsonValueKind.Number } code) failed = code.TryGetInt32(out var exitCode) ? exitCode != 0 : code.GetDouble() != 0;
                            output = S(parsed.RootElement, "output") ?? output;
                        }
                        catch (JsonException) { failed = Regex.IsMatch(output, @"(?mi)^Exit code:\s*(?!0\b)-?\d+"); }
                        var (cts, tool, command) = pending.Remove(S(payload, "call_id") ?? "", out var p) ? p : (ts, "tool", "tool");
                        f.Calls.Add(Call(cts, f, tool, command, failed, output.Length, output));
                    }
                    break;
            }
        }
        foreach (var (ts, text) in typed.Count > 0 ? typed : fallback) AddPrompt(f, ts, text);
        foreach (var (_, (ts, tool, command)) in pending) f.Calls.Add(Call(ts, f, tool, command, false, 0, ""));
        return f;
    }

    // ---- Cursor: ~/.cursor/projects/<path as dashes>/agent-transcripts/<id>/<id>.jsonl (no dates inside: the file time) ----

    static List<(string, string, List<string>)> FindCursor(Target t)
    {
        var root = Path.Combine(t.Home, ".cursor", "projects");
        var found = new List<(string, string, List<string>)>();
        if (!Directory.Exists(root)) return found;
        foreach (var dir in Directory.EnumerateDirectories(root).Where(d => t.DashedMatches(Path.GetFileName(d))))
        {
            var transcripts = Path.Combine(dir, "agent-transcripts");
            var files = Files(transcripts, "*.jsonl", SearchOption.AllDirectories).ToList();
            if (files.Count > 0) found.Add((dir, "no dates inside the files: the file time is used", files));
        }
        return found;
    }

    static readonly Regex UserQuery = new(@"<user_query>\s*(.*?)\s*</user_query>", RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    static UFile ReadCursor(string file, Target t)
    {
        var f = new UFile { Harness = "cursor", Session = Path.GetFileNameWithoutExtension(file) };
        var ts = File.GetLastWriteTimeUtc(file);
        foreach (var line in Lines(file))
        {
            if (!line.Contains("\"role\":\"user\"", StringComparison.Ordinal)) continue;
            using var doc = Parse(line);
            if (doc is null || S(doc.RootElement, "role") != "user") continue;
            var text = TextOf(P(P(doc.RootElement, "message") ?? default, "content"));
            try { if (UserQuery.Match(text) is { Success: true } m) text = m.Groups[1].Value; } catch (RegexMatchTimeoutException) { /* keep the whole text as the prompt */ }
            AddPrompt(f, ts, text);
        }
        return f;
    }

    // ---- Gemini CLI: ~/.gemini/tmp/<hash of the project path, or the project name>/ ----

    static List<(string, string, List<string>)> FindGemini(Target t)
    {
        var root = Path.Combine(t.Home, ".gemini", "tmp");
        var found = new List<(string, string, List<string>)>();
        if (!Directory.Exists(root)) return found;
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in new[] { t.Root, t.Root.TrimEnd('\\', '/') })
            hashes.Add(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))).ToLowerInvariant());
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(dir);
            var marker = Path.Combine(dir, ".project_root");
            var byMarker = File.Exists(marker) && t.PathMatches(File.ReadAllText(marker).Trim());
            if (!hashes.Contains(name) && !t.Names.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) && !byMarker) continue;
            var files = Files(Path.Combine(dir, "chats"), "*.json*").ToList();
            if (File.Exists(Path.Combine(dir, "logs.json"))) files.Add(Path.Combine(dir, "logs.json"));
            if (files.Count > 0) found.Add((dir, "", files));
        }
        return found;
    }

    static UFile ReadGemini(string file, Target t)
    {
        var f = new UFile { Harness = "gemini", Session = Path.GetFileNameWithoutExtension(file) };
        var written = File.GetLastWriteTimeUtc(file);
        if (file.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var line in Lines(file))
            {
                using var doc = Parse(line);
                if (doc is not null) GeminiMessage(f, doc.RootElement, written);
            }
            return f;
        }
        using var whole = JsonDocument.Parse(File.ReadAllText(file));
        var root = whole.RootElement;
        if (Path.GetFileName(file) == "logs.json" && root.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in root.EnumerateArray())
                if (S(entry, "type") == "user")
                {
                    f.Session = S(entry, "sessionId") ?? f.Session;
                    AddPrompt(f, Time(S(entry, "timestamp"), written), S(entry, "message"));
                }
            f.Session = "logs";
            return f;
        }
        if (S(root, "sessionId") is { Length: > 0 } sid) f.Session = sid;
        if (P(root, "messages") is { ValueKind: JsonValueKind.Array } messages)
            foreach (var m in messages.EnumerateArray()) GeminiMessage(f, m, written);
        return f;
    }

    static void GeminiMessage(UFile f, JsonElement m, DateTime written)
    {
        var ts = Time(S(m, "timestamp"), written);
        if (S(m, "type") == "user") AddPrompt(f, ts, TextOf(P(m, "content") ?? P(m, "message")));
        if (P(m, "toolCalls") is not { ValueKind: JsonValueKind.Array } calls) return;
        foreach (var c in calls.EnumerateArray())
        {
            var tool = S(c, "name") ?? "tool";
            var result = P(c, "resultDisplay") is { } rd ? TextOf(rd) : "";
            var failed = S(c, "status") is "error" or "cancelled";
            f.Calls.Add(Call(ts, f, tool, Describe(tool, P(c, "args")), failed, result.Length, result));
        }
    }

    // ---- VS Code (and Cursor's editor) Copilot chat: workspaceStorage/<hash>/chatSessions/<id>.json, prompts only ----

    static List<(string, string, List<string>)> FindVsCode(Target t)
    {
        var found = new List<(string, string, List<string>)>();
        foreach (var editor in new[] { "Code", "Code - Insiders", "Cursor" })
        {
            var root = Path.Combine(t.AppData, editor, "User", "workspaceStorage");
            if (!Directory.Exists(root)) continue;
            var files = new List<string>();
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var ws = Path.Combine(dir, "workspace.json");
                if (!File.Exists(ws)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(ws));
                    var folder = S(doc.RootElement, "folder") ?? S(doc.RootElement, "workspace");
                    if (folder is not null && t.PathMatches(Uri.UnescapeDataString(folder))) files.AddRange(Files(Path.Combine(dir, "chatSessions"), "*.json"));
                }
                catch (JsonException) { /* a workspace file that is not JSON names no folder */ }
            }
            if (files.Count > 0) found.Add((root, "prompts only", files));
        }
        return found;
    }

    static UFile ReadVsCode(string file, Target t)
    {
        var f = new UFile { Harness = "vscode", Session = Path.GetFileNameWithoutExtension(file) };
        var written = File.GetLastWriteTimeUtc(file);
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        if (P(doc.RootElement, "requests") is { ValueKind: JsonValueKind.Array } requests)
            foreach (var r in requests.EnumerateArray())
                AddPrompt(f, Millis(P(r, "timestamp"), written), TextOf(P(P(r, "message") ?? default, "text")));
        return f;
    }
}
