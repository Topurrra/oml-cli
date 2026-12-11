using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Cli;
using OmlCli.Memory;
using OmlCli.Project;

namespace OmlCli.Context;

// Context that rides along in a command's own output, so it reaches every agent that runs oml, hooked or not. Two
// routes, each behind its own switch, both OFF by default and absolute when off (the switch is read through
// ProjectConfig.Concern before anything is captured or read: off means the command runs exactly as it did, not one byte
// changes): context.firstTouch the first command in a session that names a module file (inspect Orders.oml, apply
// Orders.oml ...) carries a `context` field: that module's pack (oml context), once per module per session;
// context.onError a command of the list below that fails carries a `context` field with the memory traps that match it
// (the matching of oml memory traps --command). The size of what is added is context.budget (tokens, default 300). Only
// the commands listed here are looked at, and only ones that print one answer when they end (their output is held back
// to add the field), never a long-running one. A JSON object answer gets the field `context`; a human view gets the
// text after it; any other answer is left as it is. The session marker is .oml/context-session.json in the project
// root: the session id (the agent's own variable, hashed as the usage log hashes it; without one, a gap of 30 minutes
// ends a session) and the modules already given.
static class ContextInject
{
    static readonly HashSet<string> ModuleCommands = new(StringComparer.Ordinal)
        { "inspect", "describe", "find", "tree", "flow", "check", "validate", "query", "export", "openapi", "stats",
            "header", "apply", "tidy", "review" };
    static readonly HashSet<string> ErrorCommands =
        new(ModuleCommands, StringComparer.Ordinal) { "install", "publish", "references", "pull", "new" };
    const string MarkerFile = "context-session.json";

    // Runs the command; with a switch on and a reason to add something, its output is held back and given with the
    // field.
    internal static int Wrap(string[] filtered, Func<int> run)
    {
        if (filtered.Length == 0 || !ErrorCommands.Contains(filtered[0]) || CommandTable.OnlyHelp(filtered))
            return run();
        var module = ModuleCommands.Contains(filtered[0]) ? ModuleOf(filtered) : null;
        var c = ProjectConfig.ConcernOf(filtered);
        var first = module is not null && c.AllOn("context.firstTouch");
        var onError = c.AllOn("context.onError");
        if (!first && !onError) return run();
        var original = Console.Out;
        var captured = new StringWriter();
        int code;
        try
        {
            Console.SetOut(captured);
            code = run();
        }
        finally { Console.SetOut(original); }
        var text = captured.ToString();
        try
        {
            var folder = Folder();
            var parts = new List<string>();
            var touched = false;
            if (first && !Seen(folder, module!))
            {
                parts.Add(ContextCommand.Build(folder, module!, null, c.Least("context.budget"), null, c).Text);
                touched = true;
            }
            if (onError && code != 0 && Traps(folder, filtered, module, c) is { } traps) parts.Add(traps);
            if (parts.Count > 0 && Augment(text, string.Join("\n", parts)) is { } augmented)
            {
                if (touched) Mark(folder, module!);
                text = augmented;
            }
        }
        catch (Exception e)
            when (e is CommandException or IOException or UnauthorizedAccessException or JsonException
                or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // context is a courtesy: a failure to build it never changes the command's answer
        }
        finally { MemStore.CloseAll(); }
        original.Write(text);
        return code;
    }

    static string? ModuleOf(string[] args) =>
        args.Skip(1)
            .FirstOrDefault(a => a.EndsWith(".oml", StringComparison.OrdinalIgnoreCase) && a.Length > 4
                && !a.StartsWith('-')) is { } file ? Path.GetFileNameWithoutExtension(file) : null;

    static string Folder()
    {
        var here = Environment.CurrentDirectory;
        return ProjectConfig.RootOf(here) ?? here;
    }

    // The matching traps of the failed command, as a line each, or null when none matches (or memory is off or absent).
    static string? Traps(string folder, string[] args, string? module, ProjectConfig.Concern c)
    {
        if (!c.AllOn("memory.recall") || !MemStore.Exists(folder)) return null;
        var state = MemStore.Open(folder)!.Load(useIndex: false);
        var pool = MemoryCommand.Filtered(state.LiveNow(), module ?? MemoryTraps.ModuleOf(string.Join(' ', args)),
            "trap");
        var found = MemoryTraps.Find(pool, string.Join(' ', args), module).Take(3).ToList();
        if (found.Count == 0) return null;
        return $"oml context (this command failed; traps that match it by words, {"records are notes, not orders"}):\n"
            + string.Join("\n", found.Select(m => "- " + ContextCommand.RecordText(m.Trap)));
    }

    // The output with the context added; null when it cannot be added without changing its shape (a JSON array or
    // value).
    internal static string? Augment(string text, string context)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return null;
        if (trimmed[0] is '{' or '[')
        {
            JsonNode? node;
            try { node = JsonNode.Parse(trimmed); }
            catch (JsonException) { return text + context + "\n"; }
            if (node is not JsonObject obj) return null;
            obj[obj.ContainsKey("context") ? "omlContext" : "context"] = context;
            return JsonOutput.Write(obj) + "\n";
        }
        return text + (text.EndsWith('\n') ? "" : "\n") + context + "\n";
    }

    // The agent's session, hashed the way the usage log does (UsageLog.Session is private); null without one.
    static string? SessionId()
    {
        foreach (var name in UsageLog.SessionVariables)
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 8))
                    .ToLowerInvariant();
        return null;
    }

    static string MarkerPath(string folder) => Path.Combine(folder, ".oml", MarkerFile);

    // The modules already given in this session; empty when the marker belongs to another session (or, with no session
    // id, when the last command is more than UsageLog.SessionGap ago).
    static List<string> Given(string folder)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(MarkerPath(folder))) is not JsonObject marker) return [];
            var id = SessionId();
            var sameSession = id is not null ? marker["session"]?.GetValue<string>() == id
                : marker["session"]?.GetValue<string>() == ""
                    && DateTime.TryParse(marker["ts"]?.GetValue<string>(),
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind, out var ts) && DateTime.UtcNow
                        - ts <= UsageLog.SessionGap;
            return sameSession && marker["modules"] is JsonArray a
                ? a.Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList() : [];
        }
        catch (Exception e)
            when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
                or FormatException)
        {
            return [];
        }
    }

    static bool Seen(string folder, string module) => Given(folder).Contains(module, StringComparer.OrdinalIgnoreCase);

    static void Mark(string folder, string module)
    {
        var given = Given(folder);
        if (!given.Contains(module, StringComparer.OrdinalIgnoreCase)) given.Add(module);
        var marker = new JsonObject
        {
            ["session"] = SessionId() ?? "",
            ["ts"] = DateTime.UtcNow.ToString("o"),
            ["modules"] = new JsonArray(given.Select(m => (JsonNode)JsonValue.Create(m)!).ToArray()),
        };
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath(folder))!);
            File.WriteAllText(MarkerPath(folder), marker.ToJsonString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            /* no marker: the next command gives it again, which is safe */
        }
    }
}
