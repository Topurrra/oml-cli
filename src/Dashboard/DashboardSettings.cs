using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Cli;
using OmlCli.Project;
using Result = OmlCli.Cli.InProcessCommand.Result;

namespace OmlCli;

// The Settings page's project picker and presets, and the Clear buttons of the log pages.
// Writes in two places only, both through fixed rules:
// - the settings of the picked project: `oml config set|init|preset --dir <project>`, as the CLI checks them;
// - oml's own logs, chosen by a key of a fixed allow-list (never a path from the page): the usage log with its rotated
//   file, and the logs of finished code-mode programs. Data is never cleared: not the project memory (.oml/memory), the
//   staged-output records, the doc cache or anything in the work folder.
static partial class Dashboard
{
    // The folder the dashboard started in, when it is (inside) a project.
    static string? StartProject() => ProjectConfig.RootOf(Environment.CurrentDirectory);

    static JsonObject ProjectEntry(string root, string from) => new()
    {
        ["name"] = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } n ? n : root,
        ["path"] = root,
        ["file"] = ProjectConfig.ReadPathIn(root),
        ["configured"] = File.Exists(ProjectConfig.ReadPathIn(root)),
        ["from"] = from,
    };

    static Reply Projects()
    {
        var start = StartProject();
        var list = new JsonArray();
        if (start is not null) list.Add(ProjectEntry(start, "start"));
        foreach (var root in RecentProjects.List()
            .Where(r => start is null || !r.Equals(start, StringComparison.OrdinalIgnoreCase)))
            list.Add(ProjectEntry(root, "recent"));
        return new Reply(
            200,
            new JsonObject
            {
                ["startFolder"] = Environment.CurrentDirectory,
                ["start"] = start,
                ["projects"] = list,
                ["recentFile"] = RecentProjects.FilePath
            });
    }

    // "Another folder": is it a project (here or above)? If not, the page offers `oml config init` there.
    static Reply ProjectCheck(JsonObject body)
    {
        var folder = ProjectDir(Str(body, "dir")) ?? throw new BadInput("Type the path of a project folder.");
        var root = ProjectConfig.RootOf(folder);
        if (root is not null) RecentProjects.Add(root);
        return new Reply(200, new JsonObject
        {
            ["folder"] = folder,
            ["project"] = root is not null,
            ["entry"] = root is null ? null : ProjectEntry(root, "typed"),
            ["file"] = root is null ? ProjectConfig.PathIn(folder) : ProjectConfig.ReadPathIn(root),
        });
    }

    static async Task<Reply> ConfigInit(JsonObject body)
    {
        var folder = ProjectDir(Str(body, "dir")) ?? throw new BadInput("Type the path of a project folder.");
        var r = await Oml("config", "init", "--dir", folder);
        var root = ProjectConfig.RootOf(folder);
        if (r.Code == 0 && root is not null) RecentProjects.Add(root);
        return Wrap(r, new JsonObject { ["entry"] = root is null ? null : ProjectEntry(root, "typed") });
    }

    // A folder the dashboard opened: a project goes to the recent list.
    static void Opened(string? folder)
    {
        if (ProjectConfig.RootOf(folder ?? Environment.CurrentDirectory) is { } root
            && File.Exists(ProjectConfig.ReadPathIn(root))) RecentProjects.Add(root);
    }

    // Presets: `oml config presets` and `oml config preset <name> [--dry-run]`.
    static readonly Regex PresetName = new("^[a-z][a-z0-9-]{0,30}$");

    // An oml without the command answers "Unknown ... command": the page then shows a quiet note instead of the
    // presets.
    static bool Unknown(Result r) =>
        r.Code != 0 && (r.Output as JsonObject)?["error"] is JsonValue e && e.TryGetValue<string>(out var text)
        && text.StartsWith("Unknown", StringComparison.Ordinal);

    static async Task<Reply> ConfigPresets(string? dir)
    {
        var args = new List<string> { "config", "presets" };
        if (ProjectDir(dir) is { } d) args.AddRange(["--dir", d]);
        var r = await Oml([.. args]);
        return Wrap(r, new JsonObject { ["available"] = !Unknown(r) });
    }

    static async Task<Reply> ConfigPreset(JsonObject body)
    {
        var name = Str(body, "name");
        if (name is null || !PresetName.IsMatch(name)) throw new BadInput("Choose a preset, such as careful.");
        var args = new List<string> { "config", "preset", name };
        if (ProjectDir(Str(body, "dir")) is { } d) args.AddRange(["--dir", d]);
        if (body["dryRun"] is JsonValue v && v.TryGetValue<bool>(out var dry) && dry) args.Add("--dry-run");
        var r = await PersonConfig(args);
        return Wrap(r, new JsonObject { ["available"] = !Unknown(r) });
    }

    static readonly string[] ClearableLogs = ["usage", "code"];

    // The files behind one allow-listed log. "code": the finished programs of a project the dashboard knows (where it
    // started, or a recent project); a program that runs or waits for an approval keeps its log.
    static (string title, List<string> files, int kept, string where) LogFiles(string log, string? dir)
    {
        switch (log)
        {
            case "usage":
            {
                var file = UsageLog.FilePath ?? UsageLog.DefaultPath;
                return ("the usage log", new[] { file, file + ".1" }.Where(File.Exists).ToList(), 0, file);
            }
            case "code":
            {
                var start = CodeMode.ProjectRoot(Environment.CurrentDirectory);
                var project = dir is null ? start : CodeMode.ProjectRoot(UserPath(dir, "a project folder"));
                var known =
                    project.Equals(start, StringComparison.OrdinalIgnoreCase)
                    || RecentProjects.List().Contains(project, StringComparer.OrdinalIgnoreCase);
                if (!known)
                    throw new BadInput(
                        $"{project} is not a project the dashboard knows. Open it on the Settings page first, then clear its programs here.");
                var folder = Path.Combine(project, ".oml", "codemode", "executions");
                var files = new List<string>();
                var kept = 0;
                if (Directory.Exists(folder))
                    foreach (var file in Directory.GetFiles(folder, "ex_*.jsonl"))
                        if (Path.GetFileName(file) is var n && Regex.IsMatch(n, "^ex_[A-Za-z0-9_]+\\.jsonl$")
                            && Finished(file)) files.Add(file);
                        else kept++;
                return ("the logs of finished code-mode programs", files, kept, folder);
            }
            default:
                throw new BadInput(
                    $"The dashboard clears only these logs: {string.Join(", ", ClearableLogs)}. '{log}' is not one of them.");
        }
    }

    // A program log with its "end" record: completed or failed, nothing waits on it.
    static bool Finished(string file)
    {
        try
        {
            using var stream =
                new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var last = false;
            while (reader.ReadLine() is { } line)
            {
                if (!line.Contains("\"type\"", StringComparison.Ordinal)) continue;
                try { last = JsonNode.Parse(line) is JsonObject o && o["type"]?.ToString() == "end"; }
                catch (JsonException) { last = false; }
            }
            return last;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static string LogKey(string? log) => log is not null && ClearableLogs.Contains(log) ? log
        : throw new BadInput(
            $"The dashboard clears only these logs: {string.Join(", ", ClearableLogs)}."
                + (log is null ? "" : $" '{log}' is not one of them."));

    // What a Clear button would delete, for its confirm dialog.
    static Reply LogInfo(string? log, string? dir)
    {
        var key = LogKey(log);
        var (title, files, kept, where) = LogFiles(key, dir);
        long size = 0;
        foreach (var f in files) try { size += new FileInfo(f).Length; } catch (IOException) { }   // a file that vanished or is locked counts as empty
        return new Reply(200, new JsonObject
        {
            ["log"] = key,
            ["title"] = title,
            ["where"] = where,
            ["kept"] = kept,
            ["bytes"] = size,
            ["files"] = new JsonArray(files.Select(f => (JsonNode?)f).ToArray()),
        });
    }

    static Reply LogClear(JsonObject body)
    {
        var key = LogKey(Str(body, "log"));
        var (title, files, kept, where) = LogFiles(key, Str(body, "dir"));
        var deleted = new JsonArray();
        var failed = new JsonArray();
        foreach (var file in files)
        {
            try { File.Delete(file); deleted.Add(Path.GetFileName(file)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed.Add(new JsonObject { ["file"] = Path.GetFileName(file), ["error"] = e.Message });
            }
        }
        return new Reply(200, new JsonObject
        {
            ["log"] = key,
            ["title"] = title,
            ["where"] = where,
            ["deleted"] = deleted,
            ["failed"] = failed,
            ["kept"] = kept,
        });
    }
}
