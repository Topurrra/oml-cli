using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OmlCli.Upskill;

internal static partial class UpskillSources
{
    // GitHub Copilot CLI: ~/.copilot/session-state/<id>/events.jsonl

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
        if (files.Count > 0)
            found.Add((root, Directory.Exists(Path.Combine(t.Home, ".copilot", "session-store.db"))
                || File.Exists(Path.Combine(t.Home, ".copilot", "session-store.db"))
                ? "session-store.db (SQLite) is not read" : "", files));
        return found;
    }

    // The folder a Copilot session ran in: workspace.yaml (cwd:), else the session.start line.
    static string? CopilotFolder(string dir, string events)
    {
        var yaml = Path.Combine(dir, "workspace.yaml");
        if (File.Exists(yaml))
            foreach (var l in File.ReadLines(yaml))
                if (l.StartsWith("cwd:", StringComparison.Ordinal)
                    || l.StartsWith("git_root:", StringComparison.Ordinal))
                    return l[(l.IndexOf(':') + 1)..].Trim().Trim('"', '\'');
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
            if (!line.Contains("\"user.message\"", StringComparison.Ordinal)
                && !line.Contains("\"tool.execution_", StringComparison.Ordinal)) continue;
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
                    var (cts, tool2, command) = pending.Remove(S(data, "toolCallId") ?? "", out var p) ? p
                        : (ts, "tool", "tool");
                    var error = P(data, "error");
                    var message = error is { } e ? (S(e, "message") ?? e.ToString()) : "";
                    var result = P(data, "result") is { } res
                        ? TextOf(P(res, "content") ?? P(res, "detailedContent") ?? res) : "";
                    var failed = !(P(data, "success") is { ValueKind: JsonValueKind.True });
                    f.Calls.Add(
                        Call(cts, f, tool2, command, failed, (failed ? message : result).Length, failed ? message
                            : result,
                        refused: error is { } e2 && S(e2, "code") == "denied"));
                    break;
            }
        }
        foreach (var (_, (ts, tool, command)) in pending) f.Calls.Add(Call(ts, f, tool, command, false, 0, ""));
        return f;
    }

    // Codex: ~/.codex/sessions/<y>/<m>/<d>/rollout-*.jsonl (the folder is in the first line)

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
                    if (kind == "message" && S(payload, "role") == "user")
                        fallback.Add((ts, TextOf(P(payload, "content"))));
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
                            if (P(P(parsed.RootElement, "metadata") ?? default, "exit_code")
                                is { ValueKind: JsonValueKind.Number } code) failed = code.TryGetInt32(out var exitCode)
                                ? exitCode != 0 : code.GetDouble() != 0;
                            output = S(parsed.RootElement, "output") ?? output;
                        }
                        catch (JsonException) { failed = Regex.IsMatch(output, @"(?mi)^Exit code:\s*(?!0\b)-?\d+"); }
                        var (cts, tool, command) = pending.Remove(S(payload, "call_id") ?? "", out var p) ? p
                            : (ts, "tool", "tool");
                        f.Calls.Add(Call(cts, f, tool, command, failed, output.Length, output));
                    }
                    break;
            }
        }
        foreach (var (ts, text) in typed.Count > 0 ? typed : fallback) AddPrompt(f, ts, text);
        foreach (var (_, (ts, tool, command)) in pending) f.Calls.Add(Call(ts, f, tool, command, false, 0, ""));
        return f;
    }

    // Cursor: ~/.cursor/projects/<path as dashes>/agent-transcripts/<id>/<id>.jsonl (no dates inside: the file time)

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

    static readonly Regex UserQuery =
        new(@"<user_query>\s*(.*?)\s*</user_query>", RegexOptions.Singleline | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(2));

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
            try { if (UserQuery.Match(text) is { Success: true } m) text = m.Groups[1].Value; }
            catch (RegexMatchTimeoutException) { /* keep the whole text as the prompt */ }
            AddPrompt(f, ts, text);
        }
        return f;
    }

    // Gemini CLI: ~/.gemini/tmp/<hash of the project path, or the project name>/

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
            if (!hashes.Contains(name) && !t.Names.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                && !byMarker) continue;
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

    // VS Code (and Cursor's editor) Copilot chat: workspaceStorage/<hash>/chatSessions/<id>.json, prompts only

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
                    if (folder is not null && t.PathMatches(Uri.UnescapeDataString(folder)))
                        files.AddRange(Files(Path.Combine(dir, "chatSessions"), "*.json"));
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
