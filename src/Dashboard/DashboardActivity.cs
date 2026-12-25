using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Cli;

namespace OmlCli;

// The Home overview and the code-mode programs on the Agent activity page. Both only read: the usage log, and the
// program logs in <project>\.oml\codemode\executions. Approving a program stays in the person's own terminal.
static partial class Dashboard
{
    // all: count every project's commands (?scope=all); else only those on a module of this project. allToday is the
    // count of all projects either way, so the page can say what the switch would show.
    static Reply Overview(bool all = false)
    {
        var body = new JsonObject();

        var mine = ProjectModules();
        var log = Scope(all, mine);
        log["enabled"] = UsageLog.Enabled;
        if (UsageLog.FilePath is { } file && File.Exists(file))
        {
            var today = DateTime.Today;
            List<UsageLog.Row> rows;
            try
            {
                rows =
                    UsageLog.Read(file, 4L * 1024 * 1024).Where(r => !r.InRun && r.Ts.ToLocalTime().Date == today)
                        .ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { rows = []; }
            log["allToday"] = rows.Count;
            var savRows = all ? rows : rows.Where(r => r.Module is null || mine.names.Contains(r.Module)).ToList();
            var opt = savRows.Where(r => r.SavedBytes > 0 || r.SavedMs > 0).ToList();
            long rawB = opt.Sum(r => r.RawBytes > 0 ? r.RawBytes : r.Bytes);
            long savedB = opt.Sum(r => r.SavedBytes);
            long savedMs = opt.Sum(r => r.SavedMs);
            body["savings"] = new JsonObject
            {
                ["enabled"] = true,
                ["todayRuns"] = opt.Count,
                ["todayTokens"] = (savedB + 3) / 4,
                ["todayPct"] = rawB > 0 ? Math.Round(100.0 * savedB / rawB, 1) : 0.0,
                ["todayMs"] = savedMs,
                ["todayTime"] = SavingsReport.FormatDuration(savedMs),
            };
            if (!all) rows = rows.Where(r => r.Module is { } m && mine.names.Contains(m)).ToList();
            log["today"] = rows.Count;
            log["failed"] = rows.Count(r => r.Exit >= 2);
            log["last"] =
                rows.Count > 0 ? rows[^1].Ts.ToString("o", System.Globalization.CultureInfo.InvariantCulture) : null;
        }
        body["log"] = log;
        body["savings"] ??= new JsonObject { ["enabled"] = UsageLog.Enabled, ["todayRuns"] = 0, ["todayTokens"] = 0, ["todayPct"] = 0.0, ["todayMs"] = 0, ["todayTime"] = "0s" };

        var project = CodeMode.ProjectRoot(Environment.CurrentDirectory);
        var runsList = CodeRuns(project, int.MaxValue);
        body["code"] = new JsonObject
        {
            ["folder"] = project,
            ["recent"] = runsList.Count,
            ["waiting"] = runsList.Count(r => r["status"]?.GetValue<string>() == "paused"),
            // Each waiting program with what it waits to run, so Home can show the approve command to copy (approving
            // stays in a terminal).
            ["paused"] = new JsonArray(runsList.Where(r => r["status"]?.GetValue<string>() == "paused")
                .Select(
                    r => (JsonNode?)new JsonObject
                    {
                        ["id"] = r["id"]?.DeepClone(),
                        ["started"] = r["started"]?.DeepClone(),
                        ["pending"] = r["pending"]?.DeepClone()
                    }).ToArray()),
        };
        return new Reply(200, body);
    }

    // Token & time savings aggregated from the usage log (?days=1|7|30|all&scope=all).
    static Reply Savings(string? daysParam, bool all)
    {
        var mine = ProjectModules();
        int? days = daysParam?.Equals("all", StringComparison.OrdinalIgnoreCase) == true ? null
            : int.TryParse(daysParam, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var d) && d > 0 ? d : 30;
        List<UsageLog.Row> rows = [];
        if (UsageLog.FilePath is { } file && File.Exists(file))
        {
            try
            {
                rows = UsageLog.Read(file, 8L * 1024 * 1024);
                if (!all)
                    rows = rows.Where(r => r.Module is null || mine.names.Contains(r.Module)).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { rows = []; }
        }
        var report = SavingsReport.Build(rows, days, DateTime.UtcNow);
        report["enabled"] = UsageLog.Enabled;
        report["scope"] = all ? "all" : "project";
        return new Reply(200, report);
    }

    // The code mode programs in <project>\.oml\codemode\executions, read only.
    static Reply CodePrograms(string? typed)
    {
        var dir = typed is null ? Environment.CurrentDirectory : UserPath(typed, "a project folder");
        if (!Directory.Exists(dir)) throw new BadInput($"Folder not found: {dir}");
        var project = CodeMode.ProjectRoot(dir);
        if (typed is not null) Opened(dir);
        return new Reply(200, new JsonObject
        {
            ["folder"] = project,
            ["executions"] = Path.Combine(project, ".oml", "codemode", "executions"),
            ["programs"] = new JsonArray(CodeRuns(project, int.MaxValue).Select(r => (JsonNode?)r).ToArray()),
        });
    }

    const long CodeLogLimit = 8L * 1024 * 1024;

    // Every program, newest first: status, calls per tool, failed calls, and the calls that wait for a person.
    static List<JsonObject> CodeRuns(string project, int count)
    {
        var folder = Path.Combine(project, ".oml", "codemode", "executions");
        if (!Directory.Exists(folder)) return [];
        string[] files;
        try
        {
            files =
                Directory.GetFiles(folder, "ex_*.jsonl").OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                    .Take(count).ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        var list = new List<JsonObject>();
        foreach (var file in files)
        {
            var row = new JsonObject { ["id"] = Path.GetFileNameWithoutExtension(file) };
            try
            {
                if (new FileInfo(file).Length > CodeLogLimit)
                {
                    row["status"] = "unknown";
                    row["note"] = "The log is too large to read here. Use oml code get.";
                    list.Add(row);
                    continue;
                }
                JsonObject? start = null, end = null;
                string? lastPass = null;
                var calls = new SortedDictionary<int, JsonObject>();
                var approved = new HashSet<int>();
                using (var stream =
                    new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    while (reader.ReadLine() is { } line)
                    {
                        JsonObject? entry;
                        try { entry = JsonNode.Parse(line) as JsonObject; }
                        catch (JsonException) { continue; } // the last line may be half written
                        switch (entry?["type"]?.ToString())
                        {
                            case "start": start = entry; break;
                            case "end": end = entry; break;
                            case "pass_start": lastPass = null; break;
                            case "pass_end": lastPass = entry["status"]?.ToString(); break;
                            case "call" when entry["seq"] is JsonValue s && s.TryGetValue<int>(out var seq):
                                calls[seq] = entry;
                                break;
                            case "approval":
                                foreach (var x in entry["seqs"] as JsonArray ?? [])
                                    if (x is JsonValue a && a.TryGetValue<int>(out var n)) approved.Add(n);
                                break;
                        }
                    }
                var status =
                    end is not null ? end["status"]?.ToString() ?? "error" : lastPass == "paused" ? "paused"
                    : "running";
                var tools = calls.Values.Where(c => c["kind"]?.ToString() == "tool").ToList();
                var code = start?["code"]?.ToString() ?? "";
                row["status"] = status;
                row["agent"] = start?["agent"]?.DeepClone();
                row["started"] = start?["ts"]?.DeepClone();
                row["ended"] = end?["ts"]?.DeepClone();
                row["calls"] = tools.Count;
                row["failed"] = tools.Count(c => c["state"]?.ToString() == "error");
                // Each failed call with its message (and hint): a failure with a count and no reason cannot be fixed.
                row["failures"] =
                    new JsonArray(
                        tools.Where(c => c["state"]?.ToString() == "error").Select(c => (JsonNode?)new JsonObject
                        {
                            ["seq"] = c["seq"]?.DeepClone(),
                            ["tool"] = c["name"]?.DeepClone(),
                            ["command"] = CallText(c),
                            ["error"] =
                        c["error"] is JsonObject fe ? fe["message"]?.DeepClone() ?? fe.DeepClone()
                        : c["error"]?.DeepClone() ?? "the log holds no message for this call",
                            ["hint"] = (c["error"] as JsonObject)?["hint"]?.DeepClone(),
                        }).ToArray());
                row["tools"] =
                    new JsonObject(tools.GroupBy(c => c["name"]?.ToString() ?? "?").OrderByDescending(g => g.Count())
                    .Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count())));
                row["pending"] =
                    new JsonArray(
                        tools.Where(
                            c => c["state"]?.ToString() == "pending" && !approved.Contains(c["seq"]!.GetValue<int>()))
                    .Select(
                        c => (JsonNode?)new JsonObject { ["tool"] = c["name"]?.DeepClone(), ["command"] = CallText(c) })
                            .ToArray());
                row["error"] =
                    end?["error"] is JsonObject error ? error["message"]?.DeepClone() ?? error.DeepClone()
                    : end?["error"]?.DeepClone();
                row["code"] = code;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                row["status"] = "unknown";
                row["note"] = "Could not read the log.";
            }
            list.Add(row);
        }
        return list;
    }

    // An oml call as the command line a person would recognise; another tool as its name and arguments.
    static string CallText(JsonObject call)
    {
        var name = call["name"]?.ToString() ?? "?";
        if (name.StartsWith("oml.", StringComparison.Ordinal) && call["args"] is JsonObject callArgs
            && callArgs["args"] is JsonArray list)
            return CliText(list.Select(a => a?.ToString() ?? ""));
        var args = call["args"]?.ToJsonString() ?? "";
        return name + " " + args;
    }
}
