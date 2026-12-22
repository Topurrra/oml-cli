using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Afk;
using OmlCli.Project;
using Result = OmlCli.Cli.InProcessCommand.Result;

namespace OmlCli;

static partial class Dashboard
{
    static string? Resource(string name)
    {
        using var stream = typeof(Dashboard).Assembly.GetManifestResourceStream("OmlCli." + name);
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    static Reply Doc(string name) => new(200, new JsonObject { ["markdown"] = Resource(name) ?? "" });

    static Reply Recipes()
    {
        var list = new JsonArray();
        foreach (var resource in typeof(Dashboard).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("OmlCli.recipes.", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            var text = Resource(resource["OmlCli.".Length..]) ?? "";
            var header =
                text.Split('\n').Select(l => l.Trim()).TakeWhile(l => l.StartsWith("//", StringComparison.Ordinal))
                    .Select(l => l.TrimStart('/').Trim());
            list.Add(
                new JsonObject
                {
                    ["file"] = resource["OmlCli.recipes.".Length..],
                    ["description"] = string.Join("\n", header),
                    ["text"] = text
                });
        }
        return new Reply(200, new JsonObject { ["recipes"] = list });
    }

    // The project settings (.oml/oml-config.json): `oml config show` and `oml config set`: the only settings file the
    // dashboard writes, one key at a time, with the checks of oml config itself (unknown keys, kinds, ranges, locked
    // settings). Never a login or a token: none is a setting. The page passes the picked project as --dir
    // (DashboardSettings.cs: the picker, init and presets).

    static string? ProjectDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        var path = UserPath(dir, "a project folder");
        if (!Directory.Exists(path)) throw new BadInput($"Folder not found: {path}");
        return path;
    }

    static readonly Regex ConfigKey = new(@"^[A-Za-z]+(\.[A-Za-z]+)?$");

    static async Task<Reply> ConfigShow(string? dir)
    {
        var args = new List<string> { "config", "show" };
        var folder = ProjectDir(dir);
        if (folder is not null) args.AddRange(["--dir", folder]);
        var shown = await Oml([.. args]);
        Opened(folder);
        return Wrap(shown, new JsonObject { ["folder"] = folder ?? Environment.CurrentDirectory });
    }

    static Reply RefreshProject(JsonObject body)
    {
        var root = ProjectDir(Str(body, "dir")) ?? throw new BadInput("Pick a project first.");
        if (!File.Exists(ProjectConfig.ReadPathIn(root))) throw new BadInput("No project settings here.");
        var result = ProjectMaintenance.Check(root, preview: body["apply"]?.GetValue<bool>() != true);
        return new Reply(200, JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web)!);
    }

    static async Task<Reply> ConfigSet(JsonObject body)
    {
        var key = Str(body, "key");
        if (key is null || key.Length > 60 || !ConfigKey.IsMatch(key))
            throw new BadInput("Choose a setting, such as testing.browser.");
        var value =
            body["value"] is JsonValue v && v.TryGetValue<string>(out var s) ? s
            : throw new BadInput("Give the new value.");
        if (value.Length > 500 || value.Any(char.IsControl))
            throw new BadInput("The value is longer than 500 characters or has a control character.");
        if (value.StartsWith("--", StringComparison.Ordinal)) throw new BadInput("A value cannot start with --.");
        var args = new List<string> { "config", "set", key, value };
        var folder = ProjectDir(Str(body, "dir"));
        if (folder is not null) args.AddRange(["--dir", folder]);
        var r = await PersonConfig(args);
        if (r.Code == 0) Opened(folder);
        return Wrap(r);
    }

    // `oml config set` and `oml config preset` from the Settings page are a person's clicks, so they may turn a
    // commands.* setting back on, which an agent may not (ProjectConfig.TurnOnRefusal). The proof is
    // ProjectConfig.DashboardToken: made in this process and never printed, so an oml started anywhere else cannot have
    // it, and only a dashboard a person started passes it (startedByPerson). The command line shown on the page leaves
    // it out.
    static async Task<Result> PersonConfig(List<string> args) =>
        (await Oml(startedByPerson ? [.. args, "--from-dashboard", ProjectConfig.DashboardToken] : [.. args])) with
        {
            Cli = CliText(args)
        };

    // Every line of the usage log, newest first: all of them with ?scope=all, else those that named a module of this
    // project (see ProjectModules). allCount says how many lines all projects have, for the switch.
    static Reply UsageLines(bool all)
    {
        var file = UsageLog.FilePath;
        var project = ProjectModules();
        var body = new JsonObject { ["enabled"] = file is not null, ["file"] = file ?? UsageLog.DefaultPath };
        foreach (var (k, v) in Scope(all, project)) body[k] = v?.DeepClone();
        if (file is null || !File.Exists(file)) return new Reply(200, body);
        var lines = new List<string>();
        using (var stream =
            new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
            while (reader.ReadLine() is { } line) lines.Add(line);
        var rows = new JsonArray();
        var allCount = 0;
        foreach (var line in Enumerable.Reverse(lines))
        {
            if (JsonText.TryParse(line) is not JsonObject row) continue; // a damaged line is skipped, as in oml learn usage
            allCount++;
            if (all || row["module"] is JsonValue m && m.TryGetValue<string>(out var name)
                && project.names.Contains(name)) rows.Add(row);
        }
        body["lines"] = rows;
        body["allCount"] = allCount;
        return new Reply(200, body);
    }

    // The end-of-session run (oml afk show, list): only the read subcommands. The page shows the commands that plan,
    // idea, verify and report; the developer runs them. The report file, when there is one, comes with it for the
    // viewer.
    static async Task<Reply> Afk(string sub, string? typed, string? date)
    {
        var dir = typed is null ? Environment.CurrentDirectory : UserPath(typed, "a project folder");
        if (!Directory.Exists(dir)) throw new BadInput($"Folder not found: {dir}");
        var args = new List<string> { "afk", sub, "--dir", dir };
        if (date is { Length: > 0 })
        {
            if (!AfkCommand.DatePattern.IsMatch(date)) throw new BadInput("The run must be named like 2026-12-02.");
            args.AddRange(["--date", date]);
        }
        var result = await Oml([.. args]);
        var extra = new JsonObject { ["dir"] = dir };
        if (sub == "show" && result.Output is JsonObject shown && shown["reportFile"] is JsonValue report
            && report.TryGetValue<string>(out var file) && File.Exists(file))
            foreach (var (name, value) in Report(
                file, Path.Combine(Path.GetDirectoryName(file)!, "report.json"))) extra[name] = value?.DeepClone();
        return Wrap(result, extra);
    }

    static Reply Shutdown()
    {
        _ = Task.Delay(200).ContinueWith(_ => RequestStop()); // after this answer has gone out
        return new Reply(200, new JsonObject { ["stopping"] = true });
    }
}
