using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Project;

// The projects oml knows on this computer, newest first: %LOCALAPPDATA%\oml-cli\projects.json. `oml create` adds the
// project it makes, and the dashboard adds a folder it opens that has .oml/oml-config.json, so its Settings page can
// offer them in its project picker. At most 20; a folder that no longer exists drops out when the list is read. Only
// folder paths are kept, nothing from the projects themselves.
static class RecentProjects
{
    internal const int Max = 20;

    internal static string FilePath => Locations.RecentProjects;

    static readonly object Gate = new();

    // The folders that still exist, newest first.
    internal static List<string> List()
    {
        lock (Gate) return Read().Where(Directory.Exists).ToList();
    }

    // Puts a project root first. A problem with the file is skipped: the list is a convenience, never a reason to fail.
    internal static void Add(string root)
    {
        try
        {
            var full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.Length == 0) return;
            lock (Gate)
            {
                var list =
                    Read().Where(p => !p.Equals(full, StringComparison.OrdinalIgnoreCase) && Directory.Exists(p))
                        .Take(Max - 1).Prepend(full).ToList();
                var file = FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var json = new JsonObject
                {
                    ["version"] = 1,
                    ["projects"] = new JsonArray(list.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray())
                };
                var temp = file + ".tmp";
                File.WriteAllText(temp, json.ToJsonString(JsonOutput.EscapedIndented) + "\n");
                File.Move(temp, file, overwrite: true);
            }
        }
        // the recent list is a convenience: not saved this time
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        { }
    }

    static List<string> Read()
    {
        try
        {
            var file = FilePath;
            if (!File.Exists(file)) return [];
            if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject o || o["projects"] is not JsonArray a)
                return [];
            return a.Select(
                x =>
                    x is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 && Path.IsPathFullyQualified(s)
                    ? s : null)
                .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Take(Max).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or NotSupportedException)
        { return []; }
    }
}
