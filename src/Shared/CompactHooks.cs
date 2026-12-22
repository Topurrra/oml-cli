using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace OmlCli.Shared;

// No transcript access. A marker means only that the next eligible event should restore context.
static class CompactHooks
{
    internal const string Guide = "Preserve the latest request and corrections, permissions and read-only limits, verified module versions and paths, decisions, tests, open questions and next action. Omit secrets and raw data. Respect the user's compaction focus.";
    internal const string Resume = "After compaction recheck the latest request, workspace instructions, affected files and module versions. Continue from the verified state. Never infer approval from a summary.";

    static string? Marker(JsonObject input, string root, string agent)
    {
        if ((input["session_id"] ?? input["sessionId"])?.GetValue<string>() is not { Length: > 0 } id) return null;
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(root + "\0" + agent + "\0" + id));
        return Path.Combine(Locations.OmlFolder, "compact", Convert.ToHexString(key));
    }

    internal static void Signal(JsonObject input, string root, string agent = "codex")
    {
        if (Marker(input, root, agent) is not { } path) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }

    internal static bool Take(JsonObject input, string root, string agent = "codex")
    {
        if (Marker(input, root, agent) is not { } path || !File.Exists(path)) return false;
        var recent = File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddHours(-2);
        File.Delete(path);
        return recent;
    }

    // Copilot preCompact is notification-only. postToolUse accepts model context.
    internal static int Copilot(string verb, JsonObject data, string root)
    {
        if (verb == "copilot-compact") Signal(data, root, "copilot");
        var text = verb == "copilot-resume" && Take(data, root, "copilot") ? Resume : null;
        Console.WriteLine(text == null ? "{}" : new JsonObject
        {
            ["additionalContext"] = text,
            ["hookSpecificOutput"] = new JsonObject { ["hookEventName"] = "PostToolUse", ["additionalContext"] = text }
        }.ToJsonString());
        return 0;
    }

    internal static string Context(string name, string text) => new JsonObject
    {
        ["hookSpecificOutput"] = new JsonObject { ["hookEventName"] = name, ["additionalContext"] = text }
    }.ToJsonString();
}
