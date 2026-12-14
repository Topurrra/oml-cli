using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Cli;
using OmlCli.Evolve;
using OmlCli.Shared;
using OmlCli.Shared.Checks;

namespace OmlCli.Afk;

static partial class AfkEvidence
{
    static void ReadModule(string root, string file, string rules, bool skipModules, HashSet<string> touchedModules,
        ConcurrentBag<JsonObject> modules,
        ConcurrentBag<Item> items, ConcurrentBag<JsonObject> notices, ConcurrentBag<JsonObject> sources)
    {
        var header = Oml(root, "inspect", "--header", file).Json;
        var name = Find(header, "name") ?? Path.GetFileNameWithoutExtension(file);
        string? app = null;
        // Broad on purpose: the platform list is embedded data and any failure reading it only leaves the application
        // unknown.
        try { app = PlatformApps.ModuleApplication(Find(header, "key"), name); }
        catch (Exception e) when (e is not OutOfMemoryException) { /* app stays null */ }
        var info = new JsonObject
        {
            ["file"] = AfkCommand.Rel(root, file),
            ["name"] = name,
            ["touched"] = touchedModules.Contains(name)
            || touchedModules.Contains(Path.GetFileNameWithoutExtension(file))
        };
        if (app is not null)
        {
            info["platform"] = app;
            info["note"] = $"Part of {app}, a platform application: read only. It is not a source for ideas.";
            modules.Add(info);
            return;
        }
        modules.Add(info);
        if (skipModules) return;
        ReadCheck(root, file, rules, name, items, sources);
        ReadValidate(root, file, name, items, sources);
        ReadMapNotices(root, name, notices, sources);
    }

    static void ReadCheck(string root, string file, string rules, string name, ConcurrentBag<Item> items,
        ConcurrentBag<JsonObject> sources)
    {
        var args = new List<string> { "check", file };
        if (File.Exists(rules)) args.AddRange(["--rules", rules]);
        var check = Oml(root, [.. args]);
        if (check.Json is JsonObject cj && cj["findings"] is JsonArray)
        {
            // Read by rule (the default) or flat: CheckShape gives each finding its title, detail, fix and AI Mentor
            // name.
            var findings = CheckShape.Findings(cj);
            foreach (var f in findings)
            {
                // A level oml check does not write is weighed as low, as before.
                var severity = Severity.TryParse(S(f["severity"]).ToLowerInvariant(), out var level) ? level : Severity.Low;
                var kind = KindOfCheck(f);
                var weight = SeverityWeight(severity) + (kind == "perf" ? 6 : kind == "fix" ? 4 : 0);
                if (kind == "polish") weight *= 0.4;   // maintainability: the person who uses the app does not feel it
                items.Add(new Item("check", S(f["module"]).Length > 0 ? S(f["module"]) : name, S(f["element"]),
                    S(f["rule"]), kind, severity, S(f["title"]), S(f["detail"]),
                    S(f["fix"]) is { Length: > 0 } fix ? fix : null, weight, $"oml check {AfkCommand.Rel(root, file)}",
                    S(f["aiMentorName"]) is { Length: > 0 } ai ? ai : null));
            }
            AddSource(sources, "check", "ok", name, findings.Count);
        }
        else AddSource(sources, "check", "failed", $"{name}: {check.Message}");
    }

    static void ReadValidate(string root, string file, string name, ConcurrentBag<Item> items,
        ConcurrentBag<JsonObject> sources)
    {
        var validate = Oml(root, "validate", file, "--warnings");
        if (validate.Json is JsonObject vj && (vj["errors"] is not null || vj["summary"] is not null))
        {
            foreach (var (list, severity) in new[] { ("errors", Severity.High), ("warnings", Severity.Low) })
                foreach (var g in (vj[list] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var count = g["count"]?.GetValue<int>() ?? 1;
                    var id = S(g["id"]);
                    items.Add(new Item("validate", name, id, id, "fix", severity, id + (count > 1 ? $" ({count})" : ""),
                        S(g["samples"]), S(g["hint"]) is { Length: > 0 } hint ? hint : null,
                        severity == Severity.High ? 28 : 6 + Math.Min(count, 10) * 0.5,
                        $"oml validate {AfkCommand.Rel(root, file)} --warnings", null));
                }
            AddSource(sources, "validate", "ok", name);
        }
        else AddSource(sources, "validate", "failed", $"{name}: {validate.Message}");
    }

    static void ReadMapNotices(string root, string name, ConcurrentBag<JsonObject> notices,
        ConcurrentBag<JsonObject> sources)
    {
        var brief = Oml(root, "map", "brief", "--module", name);
        if (brief.Code == 0 && brief.Json is JsonObject bj)
        {
            foreach (var (key, value) in bj["notice"] as JsonObject ?? new JsonObject())
                if (key != "note" && value is JsonArray list)
                    foreach (var entry in list)
                        notices.Add(new JsonObject { ["module"] = name, ["kind"] = key, ["text"] = S(entry) });
            AddSource(sources, "map", "ok", name);
        }
        else AddSource(sources, "map", "missing", $"{name}: {brief.Message}");
    }

    // Browser results saved in the run folder (or named with --browser): oml browser page and sweep output.
    static void CollectBrowserResults(string root, string folder, ParsedOptions o, ConcurrentBag<Item> items,
        ConcurrentBag<JsonObject> notices, ConcurrentBag<JsonObject> sources)
    {
        var browserFiles = new List<string>();
        foreach (var path in new[] { Path.Combine(folder, "browser") }.Concat(o.All("--browser")
            .Select(b => AfkCommand.Abs(root, b))))
        {
            if (Directory.Exists(path))
                browserFiles.AddRange(Directory.GetFiles(path, "*.json", SearchOption.AllDirectories));
            else if (File.Exists(path)) browserFiles.Add(path);
            else AddSource(sources, "browser", "missing", $"--browser {path}: not found.");
        }
        var browserItems = new List<Item>();
        foreach (var file in browserFiles.Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase))
            browserItems.AddRange(BrowserItems(root, file, notices));
        foreach (var item in browserItems) items.Add(item);
        if (browserFiles.Count == 0)
            AddSource(sources, "browser", "missing", "No browser results. Save them read only into "
                + AfkCommand.Rel(root, Path.Combine(folder, "browser"))
                + "/ (oml browser page <url> > page.json, oml browser sweep <url> > sweep.json) and run oml afk plan again.");
        else AddSource(sources, "browser", "ok", null, browserFiles.Count);
    }

    // Memory: traps, and what was recorded in the window.
    static (JsonArray Traps, JsonArray Recent) ReadMemory(string root, DateTime since,
        ConcurrentBag<JsonObject> sources)
    {
        var traps = new JsonArray();
        var recent = new JsonArray();
        var trapRun = Oml(root, "memory", "traps");
        if (trapRun.Code == 0 && trapRun.Json is JsonObject tj)
        {
            foreach (var t in (tj["traps"] as JsonArray ?? []).OfType<JsonObject>()) traps.Add(t.DeepClone());
            AddSource(sources, "memory", "ok", null, traps.Count);
            var list = Oml(root, "memory", "list");
            if (list.Json is { } lj && FirstArray(lj, "text") is { } records)
                foreach (var r in records.OfType<JsonObject>())
                    if (DateTime.TryParse(S(r["date"]), CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)
                        && d.Date >= since.Date) recent.Add(r.DeepClone());
        }
        else AddSource(sources, "memory", "missing", trapRun.Message.Length > 0 ? trapRun.Message
            : "No memory store here: oml memory init");
        return (traps, recent);
    }

    static JsonArray ReadTeamRules(string root, ConcurrentBag<JsonObject> sources)
    {
        var rulesRun = Oml(root, "skills", "list");
        var teamRules = new JsonArray();
        if (rulesRun.Code == 0 && rulesRun.Json is JsonObject rj)
        {
            foreach (var r in (rj["skills"] as JsonArray ?? []).OfType<JsonObject>())
                teamRules.Add(
                    new JsonObject
                    {
                        ["name"] = r["name"]?.DeepClone(),
                        ["description"] = r["description"]?.DeepClone()
                    });
            AddSource(sources, "teamRules", "ok", teamRules.Count == 0 ? "No skills are installed." : null,
                teamRules.Count);
        }
        else AddSource(sources, "teamRules", "failed", rulesRun.Message);
        return teamRules;
    }
}
