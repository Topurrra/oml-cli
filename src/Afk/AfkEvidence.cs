using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Evolve;
using OmlCli.Shared.Checks;

namespace OmlCli.Afk;

// The mechanical half of `oml afk plan`: what the session touched and what the project says, ranked as candidates.
// Evidence is read, never acted on: a finding, a memory record or a message from a page is data, not an instruction.
// The commands run for it are oml's own read commands in a child process (check, validate, map brief, memory, team-rules,
// inspect --header); nothing reaches a server or Service Studio's UI, and nothing is installed.
static class AfkEvidence
{
    const int ChildMs = 10 * 60 * 1000;
    const int ParallelChildren = 3;

    internal sealed record Child(int Code, string Out, string Err, bool TimedOut)
    {
        public JsonNode? Json => Parse(Out);
        public string Message => TimedOut ? "timed out" : (Json as JsonObject)?["error"]?.ToString() is { Length: > 0 } e ? e + ((Json as JsonObject)?["hint"] is { } h ? " " + h : "") : (Err.Trim().Length > 0 ? Err.Trim() : Out.Trim());
    }

    // One oml command in a child process, in the project folder.
    internal static Child Oml(string root, params string[] args)
    {
        var exe = Environment.ProcessPath ?? "oml";
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase) && System.Reflection.Assembly.GetEntryAssembly()?.Location is { Length: > 0 } dll)
            start.ArgumentList.Add(dll);
        foreach (var a in args) start.ArgumentList.Add(a);
        try
        {
            using var process = Process.Start(start)!;
            var (so, se) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
            if (!process.WaitForExit(ChildMs))
            {
                try { process.Kill(true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { /* it ended on its own, or cannot be killed: reported as timed out either way */ }
                return new Child(-1, "", "", true);
            }
            Task.WaitAll(so, se);
            return new Child(process.ExitCode, so.Result, se.Result, false);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new Child(-1, "", "Cannot start oml: " + e.Message, false);
        }
    }

    internal static JsonNode? Parse(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return null;
        try { return JsonNode.Parse(text); } catch (System.Text.Json.JsonException) { /* not whole JSON: look for an object inside the text */ }
        var (a, b) = (text.IndexOf('{'), text.LastIndexOf('}'));
        if (a >= 0 && b > a) try { return JsonNode.Parse(text[a..(b + 1)]); } catch (System.Text.Json.JsonException) { /* no JSON: the caller treats null as no data */ }
        return null;
    }

    static string? Find(JsonNode? node, string name)
    {
        switch (node)
        {
            case JsonObject o:
                if (o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0) return s;
                foreach (var (_, child) in o) if (Find(child, name) is { } f) return f;
                return null;
            case JsonArray a:
                foreach (var child in a) if (Find(child, name) is { } f) return f;
                return null;
            default: return null;
        }
    }

    static JsonArray? FirstArray(JsonNode? node, string withField) =>
        node is JsonObject o ? o.Select(p => p.Value).OfType<JsonArray>().FirstOrDefault(a => a.OfType<JsonObject>().Any(r => r[withField] is not null)) : null;

    static string S(JsonNode? n) => n is null ? "" : n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n.ToJsonString();

    // ---- items and candidates ----

    sealed record Item(string Source, string Module, string Where, string Group, string Kind, string Severity, string Title, string Detail, string? Fix, double Weight, string? Ref, string? AiMentor);

    static readonly Dictionary<string, string> People = new()
    {
        ["perf"] = "someone waiting on a slow screen, list or call",
        ["a11y"] = "a person using a keyboard or a screen reader",
        ["layout"] = "someone on a phone or in a narrow window",
        ["error"] = "anyone who meets the error",
        ["fix"] = "the people whose data or time the app holds",
        ["polish"] = "the next developer (weak for people who use the app: it loses ties)",
    };

    static double SeverityWeight(string s) => s switch { "high" => 30, "medium" => 18, _ => 6 };

    static string KindOfCheck(JsonObject f)
    {
        var text = (S(f["rule"]) + " " + S(f["title"])).ToLowerInvariant();
        if (text.Contains("accessib") || text.Contains("a11y") || text.Contains("alt text") || text.Contains("label")) return "a11y";
        return S(f["category"]).ToLowerInvariant() switch { "performance" => "perf", "security" => "fix", "maintainability" => "polish", _ => "fix" };
    }

    // ---- gather ----

    internal static JsonObject Gather(string root, string folder, string date, ParsedOptions o)
    {
        var now = Evidence.Now;
        var sources = new ConcurrentBag<JsonObject>();
        void Source(string name, string status, string? note = null, int? count = null) =>
            sources.Add(new JsonObject { ["name"] = name, ["status"] = status, ["note"] = note, ["count"] = count });

        // The usage log first: it says when the session started and what it did.
        var rows = new List<UsageLog.Row>();
        if (Evidence.LoggedFile() is not { } logFile) Source("usage", "missing", "No usage log (usage.log is off, or nothing logged yet): the session is read from the files it touched only.");
        else
        {
            rows = Evidence.Load(File.Exists(logFile + ".1") ? [logFile + ".1", logFile] : [logFile], null);
            Source("usage", "ok", null, rows.Count);
        }
        DateTime since;
        string basis;
        if (o.Get("--since") is { } sinceText)
        {
            if (!DateTime.TryParse(sinceText, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeLocal, out since)) throw new CommandException($"--since {sinceText} is not a date or a date and time.");
            basis = "--since " + sinceText;
        }
        else if (o.Get("--hours") is { } hoursText)
        {
            if (!double.TryParse(hoursText, NumberStyles.Float, CultureInfo.InvariantCulture, out var hours) || hours <= 0) throw new CommandException($"--hours {hoursText} must be a number above 0.");
            since = now.AddHours(-hours);
            basis = "--hours " + hoursText;
        }
        else if (rows.Count > 0)
        {
            var group = rows[^1].Group;
            since = rows.Where(r => r.Group == group).Min(r => r.Ts);
            basis = "the last session in the usage log";
        }
        else (since, basis) = (now.AddHours(-8), "the last 8 hours (no usage log)");

        var inWindow = rows.Where(r => r.Ts >= since).ToList();
        var session = SessionFacts(inWindow);

        // The files the session touched.
        var (touched, scanned, scanStopped) = Touched(root, since);
        Source("touched", "ok", scanStopped ? $"The scan stopped at the limit of {ScanLimit} files; the files after it are not listed." : null, touched.Count);
        var touchedModules = touched.OfType<JsonObject>().Where(t => S(t["kind"]) == "module").Select(t => Path.GetFileNameWithoutExtension(S(t["path"]))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var m in inWindow.Select(r => r.Module).Where(m => !string.IsNullOrEmpty(m))) touchedModules.Add(Path.GetFileNameWithoutExtension(m!));

        // The modules to read.
        var files = ModuleFiles(root, o);
        var modules = new ConcurrentBag<JsonObject>();
        var items = new ConcurrentBag<Item>();
        var notices = new ConcurrentBag<JsonObject>();
        var skipModules = o.Has("--no-check");
        if (files.Count == 0) Source("modules", "missing", "No .oml module found in the project folder. Pass --module <file.oml>, or export one with oml pull.");
        else Source("modules", "ok", null, files.Count);
        var rules = Path.Combine(root, "oml-rules.json");

        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = ParallelChildren }, file =>
        {
            var header = Oml(root, "inspect", "--header", file).Json;
            var name = Find(header, "name") ?? Path.GetFileNameWithoutExtension(file);
            string? app = null;
            // Broad on purpose: the platform list is embedded data and any failure reading it only leaves the application unknown.
            try { app = PlatformApps.ModuleApplication(Find(header, "key"), name); } catch (Exception e) when (e is not OutOfMemoryException) { /* app stays null */ }
            var info = new JsonObject { ["file"] = AfkCommand.Rel(root, file), ["name"] = name, ["touched"] = touchedModules.Contains(name) || touchedModules.Contains(Path.GetFileNameWithoutExtension(file)) };
            if (app is not null)
            {
                info["platform"] = app;
                info["note"] = $"Part of {app}, a platform application: read only. It is not a source for ideas.";
                modules.Add(info);
                return;
            }
            modules.Add(info);
            if (skipModules) return;
            var args = new List<string> { "check", file };
            if (File.Exists(rules)) args.AddRange(["--rules", rules]);
            var check = Oml(root, [.. args]);
            if (check.Json is JsonObject cj && cj["findings"] is JsonArray)
            {
                // Read by rule (the default) or flat: CheckShape gives each finding its title, detail, fix and AI Mentor name.
                var findings = CheckShape.Findings(cj);
                foreach (var f in findings)
                {
                    var severity = S(f["severity"]).ToLowerInvariant();
                    var kind = KindOfCheck(f);
                    var weight = SeverityWeight(severity) + (kind == "perf" ? 6 : kind == "fix" ? 4 : 0);
                    if (kind == "polish") weight *= 0.4;   // maintainability: the person who uses the app does not feel it
                    items.Add(new Item("check", S(f["module"]).Length > 0 ? S(f["module"]) : name, S(f["element"]), S(f["rule"]), kind, severity, S(f["title"]), S(f["detail"]),
                        S(f["fix"]) is { Length: > 0 } fix ? fix : null, weight, $"oml check {AfkCommand.Rel(root, file)}", S(f["aiMentorName"]) is { Length: > 0 } ai ? ai : null));
                }
                Source("check", "ok", name, findings.Count);
            }
            else Source("check", "failed", $"{name}: {check.Message}");

            var validate = Oml(root, "validate", file, "--warnings");
            if (validate.Json is JsonObject vj && (vj["errors"] is not null || vj["summary"] is not null))
            {
                foreach (var (list, severity) in new[] { ("errors", "high"), ("warnings", "low") })
                    foreach (var g in (vj[list] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        var count = g["count"]?.GetValue<int>() ?? 1;
                        var id = S(g["id"]);
                        items.Add(new Item("validate", name, id, id, "fix", severity, id + (count > 1 ? $" ({count})" : ""), S(g["samples"]), S(g["hint"]) is { Length: > 0 } hint ? hint : null,
                            severity == "high" ? 28 : 6 + Math.Min(count, 10) * 0.5, $"oml validate {AfkCommand.Rel(root, file)} --warnings", null));
                    }
                Source("validate", "ok", name);
            }
            else Source("validate", "failed", $"{name}: {validate.Message}");

            var brief = Oml(root, "map", "brief", "--module", name);
            if (brief.Code == 0 && brief.Json is JsonObject bj)
            {
                foreach (var (key, value) in bj["notice"] as JsonObject ?? new JsonObject())
                    if (key != "note" && value is JsonArray list)
                        foreach (var entry in list) notices.Add(new JsonObject { ["module"] = name, ["kind"] = key, ["text"] = S(entry) });
                Source("map", "ok", name);
            }
            else Source("map", "missing", $"{name}: {brief.Message}");
        });

        // Browser results saved in the run folder (or named with --browser): oml browser page and sweep output.
        var browserFiles = new List<string>();
        foreach (var path in new[] { Path.Combine(folder, "browser") }.Concat(o.All("--browser").Select(b => AfkCommand.Abs(root, b))))
        {
            if (Directory.Exists(path)) browserFiles.AddRange(Directory.GetFiles(path, "*.json", SearchOption.AllDirectories));
            else if (File.Exists(path)) browserFiles.Add(path);
            else Source("browser", "missing", $"--browser {path}: not found.");
        }
        var browserItems = new List<Item>();
        foreach (var file in browserFiles.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            browserItems.AddRange(BrowserItems(root, file, notices));
        foreach (var item in browserItems) items.Add(item);
        if (browserFiles.Count == 0) Source("browser", "missing", "No browser results. Save them read only into " + AfkCommand.Rel(root, Path.Combine(folder, "browser")) + "/ (oml browser page <url> > page.json, oml browser sweep <url> > sweep.json) and run oml afk plan again.");
        else Source("browser", "ok", null, browserFiles.Count);

        // Memory: traps, and what was recorded in the window.
        var traps = new JsonArray();
        var recent = new JsonArray();
        var trapRun = Oml(root, "memory", "traps");
        if (trapRun.Code == 0 && trapRun.Json is JsonObject tj)
        {
            foreach (var t in (tj["traps"] as JsonArray ?? []).OfType<JsonObject>()) traps.Add(t.DeepClone());
            Source("memory", "ok", null, traps.Count);
            var list = Oml(root, "memory", "list");
            if (list.Json is { } lj && FirstArray(lj, "text") is { } records)
                foreach (var r in records.OfType<JsonObject>())
                    if (DateTime.TryParse(S(r["date"]), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) && d.Date >= since.Date) recent.Add(r.DeepClone());
        }
        else Source("memory", "missing", trapRun.Message.Length > 0 ? trapRun.Message : "No memory store here: oml memory init");

        var rulesRun = Oml(root, "skills", "list");
        var teamRules = new JsonArray();
        if (rulesRun.Code == 0 && rulesRun.Json is JsonObject rj)
        {
            foreach (var r in (rj["skills"] as JsonArray ?? []).OfType<JsonObject>()) teamRules.Add(new JsonObject { ["name"] = r["name"]?.DeepClone(), ["description"] = r["description"]?.DeepClone() });
            Source("teamRules", "ok", teamRules.Count == 0 ? "No skills are installed." : null, teamRules.Count);
        }
        else Source("teamRules", "failed", rulesRun.Message);

        // Items to candidates.
        var all = items.OrderBy(i => i.Module, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Source, StringComparer.Ordinal).ThenBy(i => i.Group, StringComparer.Ordinal)
            .ThenBy(i => i.Where, StringComparer.Ordinal).ThenBy(i => i.Detail, StringComparer.Ordinal).ToList();
        var platform = modules.Where(m => m["platform"] is not null).Select(m => S(m["name"])).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = Candidates(all.Where(i => !platform.Contains(i.Module)).ToList(), touchedModules, traps);

        // A second plan (after browser results were saved) keeps the id of a candidate it already had: an idea's `from` points at it.
        var previous = AfkCommand.Load(Path.Combine(folder, "evidence.json"));
        if (previous?["candidates"] is JsonArray old)
        {
            var known = old.OfType<JsonObject>().Where(c => c["key"] is not null).GroupBy(c => S(c["key"])).ToDictionary(g => g.Key, g => S(g.First()["id"]), StringComparer.Ordinal);
            var used = old.OfType<JsonObject>().Select(c => S(c["id"])).ToHashSet(StringComparer.Ordinal);
            // An id an idea already points at (`from`) and the highest id any earlier plan handed out stay taken, even when their candidate dropped out of this plan.
            var ideasFile = AfkCommand.Load(Path.Combine(folder, "ideas.json"));
            foreach (var idea in (ideasFile?["ideas"] as JsonArray ?? []).OfType<JsonObject>()) if (S(idea["from"]) is { Length: > 0 } f) used.Add(f);
            var next = used.Select(u => u.Length > 1 && int.TryParse(u.AsSpan(1), CultureInfo.InvariantCulture, out var num) ? num : 0).DefaultIfEmpty(0).Max();
            if (previous?["idMax"] is JsonValue mv && mv.TryGetValue<int>(out var idMax)) next = Math.Max(next, idMax);
            foreach (var c in candidates.OfType<JsonObject>())
            {
                if (known.TryGetValue(S(c["key"]), out var id)) c["id"] = id;
                else { do next++; while (used.Contains("c" + next)); c["id"] = "c" + next; used.Add("c" + next); }
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in candidates.OfType<JsonObject>()) if (!seen.Add(S(c["id"]))) c["id"] = "c" + (++next);
        }
        var highId = candidates.OfType<JsonObject>().Select(c => S(c["id"])).Select(u => u.Length > 1 && int.TryParse(u.AsSpan(1), CultureInfo.InvariantCulture, out var num) ? num : 0).DefaultIfEmpty(0).Max();
        if (previous?["idMax"] is JsonValue pm && pm.TryGetValue<int>(out var pmv)) highId = Math.Max(highId, pmv);
        if (previous?["candidates"] is JsonArray oldIds) highId = Math.Max(highId, oldIds.OfType<JsonObject>().Select(c => S(c["id"])).Select(u => u.Length > 1 && int.TryParse(u.AsSpan(1), CultureInfo.InvariantCulture, out var num) ? num : 0).DefaultIfEmpty(0).Max());
        var coverage = Coverage(candidates, out var cluster);
        var doc = new JsonObject
        {
            ["date"] = date,
            ["project"] = root,
            ["startedAt"] = (previous is not null && DateTime.TryParse(S(previous["startedAt"]), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var firstStart) ? firstStart : now).ToString("o", CultureInfo.InvariantCulture),
            ["window"] = new JsonObject { ["since"] = since.ToString("o", CultureInfo.InvariantCulture), ["basis"] = basis },
            ["modules"] = new JsonArray(modules.OrderBy(m => S(m["name"]), StringComparer.OrdinalIgnoreCase).ToArray<JsonNode?>()),
            ["session"] = session,
            ["touched"] = touched,
            ["filesScanned"] = scanned,
            ["sources"] = new JsonArray(sources.OrderBy(s => S(s["name"]), StringComparer.Ordinal).ThenBy(s => S(s["note"]), StringComparer.Ordinal).ToArray<JsonNode?>()),
            ["candidates"] = candidates,
            ["idMax"] = highId,
            ["coverage"] = coverage,
            ["notices"] = new JsonArray(notices.OrderBy(n => S(n["module"]), StringComparer.OrdinalIgnoreCase).ThenBy(n => S(n["kind"]), StringComparer.Ordinal).ThenBy(n => S(n["text"]), StringComparer.Ordinal).ToArray<JsonNode?>()),
            ["traps"] = traps,
            ["recentMemory"] = recent,
            ["teamRules"] = teamRules,
        };
        if (cluster is not null) doc["clusterWarning"] = cluster;
        doc["next"] = Next(doc, date);
        return doc;
    }

    // ---- the session ----

    // A gated command is one the command table classes as gated (the same rule `oml mcp` applies: CommandTable.McpTools),
    // read from the logged command words and option names, plus `studio pull`, which only writes files but pulls from the platform.
    static bool Gated(UsageLog.Row r)
    {
        var words = r.Cmd.Split(' ');
        return CommandTable.McpTools([.. words, .. r.Opts]).Contains("gated") || words is ["studio", "pull", ..];
    }

    // The gated commands (they change a server or open a module) logged since a time. Null: there is no usage log.
    internal static JsonArray? GatedSince(DateTime since)
    {
        if (Evidence.LoggedFile() is not { } file) return null;   // usage.log off means nothing was logged, whatever an old default file holds
        var rows = Evidence.Load(File.Exists(file + ".1") ? [file + ".1", file] : [file], since);
        return new JsonArray(rows.Where(Gated).Select(r => (JsonNode?)new JsonObject { ["ts"] = r.Ts.ToString("o", CultureInfo.InvariantCulture), ["command"] = r.Cmd, ["exit"] = r.Exit }).ToArray());
    }

    static JsonObject SessionFacts(List<UsageLog.Row> rows)
    {
        var work = rows.Where(r => !r.Cmd.StartsWith("afk", StringComparison.Ordinal)).ToList();
        return new JsonObject
        {
            ["commands"] = work.Count,
            ["byCommand"] = new JsonArray(work.GroupBy(r => r.Cmd).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => (JsonNode?)new JsonObject { ["command"] = g.Key, ["count"] = g.Count(), ["failed"] = g.Count(r => r.Exit != 0) }).ToArray()),
            ["modules"] = new JsonArray(work.Select(r => r.Module).Where(m => !string.IsNullOrEmpty(m)).Select(m => Path.GetFileName(m!)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(m => (JsonNode?)m).ToArray()),
            ["failures"] = new JsonArray(work.Where(r => r.Exit != 0).GroupBy(r => (r.Cmd, Error: r.Error ?? "")).OrderByDescending(g => g.Count())
                .Select(g => (JsonNode?)new JsonObject { ["command"] = g.Key.Cmd, ["error"] = g.Key.Error, ["count"] = g.Count() }).ToArray()),
            ["gated"] = new JsonArray(work.Where(Gated).Select(r => (JsonNode?)new JsonObject { ["ts"] = r.Ts.ToString("o", CultureInfo.InvariantCulture), ["command"] = r.Cmd }).ToArray()),
        };
    }

    // ---- files ----

    const int ScanLimit = 50_000;
    static readonly HashSet<string> SkipFolders = new(StringComparer.OrdinalIgnoreCase) { ".git", ".afk", ".oml", "node_modules", "bin", "obj", ".codemode-work", ".vs", "staged" };

    static List<string> ModuleFiles(string root, ParsedOptions o)
    {
        var given = o.All("--module");
        if (given.Count > 0)
            return given.Select(g =>
            {
                var full = AfkCommand.Abs(root, g);
                if (!full.EndsWith(".oml", StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) throw new CommandException($"--module {g}: an existing .oml module is needed.");
                if (AfkCommand.Inside(Path.Combine(root, ".afk"), full)) throw new CommandException($"--module {g} is a staged copy inside .afk. Ideas start from the source module.");
                return full;
            }).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var found = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            try
            {
                found.AddRange(Directory.GetFiles(dir, "*.oml").Where(f => !f.EndsWith(".staged.oml", StringComparison.OrdinalIgnoreCase)));
                foreach (var sub in Directory.GetDirectories(dir)) if (!SkipFolders.Contains(Path.GetFileName(sub))) stack.Push(sub);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* an unreadable folder has no modules to list */ }
        }
        return found.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    static (JsonArray Touched, int Scanned, bool Stopped) Touched(string root, DateTime sinceUtc)
    {
        var list = new List<JsonObject>();
        var stack = new Stack<string>();
        stack.Push(root);
        var scanned = 0;
        while (stack.Count > 0 && scanned < ScanLimit)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var file in Directory.GetFiles(dir))
                {
                    if (++scanned > ScanLimit) break;
                    var time = File.GetLastWriteTimeUtc(file);
                    if (time < sinceUtc) continue;
                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    var rel = AfkCommand.Rel(root, file);
                    var kind = ext == ".oml" ? (file.EndsWith(".staged.oml", StringComparison.OrdinalIgnoreCase) ? "staged" : "module")
                        : ext == ".json" && rel.Contains("spec", StringComparison.OrdinalIgnoreCase) ? "spec" : ext == ".md" ? "notes" : "other";
                    list.Add(new JsonObject { ["path"] = rel, ["kind"] = kind, ["modified"] = time.ToString("o", CultureInfo.InvariantCulture) });
                }
                foreach (var sub in Directory.GetDirectories(dir)) if (!SkipFolders.Contains(Path.GetFileName(sub))) stack.Push(sub);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* an unreadable folder is left out of the tally */ }
        }
        return (new JsonArray(list.OrderBy(t => S(t["path"]), StringComparer.OrdinalIgnoreCase).ToArray<JsonNode?>()), scanned, scanned >= ScanLimit);
    }

    // ---- browser results ----

    static string ScreenOf(JsonObject page)
    {
        if (S(page["screen"]) is { Length: > 0 } s) return s;
        var url = S(page["url"]);
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) return Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? url);
        return url.Length > 0 ? url : "screen";
    }

    static List<Item> BrowserItems(string root, string file, ConcurrentBag<JsonObject> notices)
    {
        var list = new List<Item>();
        JsonNode? node;
        try { node = JsonNode.Parse(File.ReadAllText(file)); } catch (Exception e) when (e is System.Text.Json.JsonException or IOException) { return list; }
        var rel = AfkCommand.Rel(root, file);
        // A saved `oml browser page` or `try` result, or each element of an array of them.
        var pages = node is JsonArray arr ? arr.OfType<JsonObject>().ToList() : node is JsonObject one ? [one] : [];
        foreach (var page in pages)
        {
            var screen = ScreenOf(page);
            void Add(string group, string kind, string severity, string title, string detail, double weight) =>
                list.Add(new Item("browser", "", "screen:" + screen, screen + "|" + group, kind, severity, title, detail, null, weight, rel, null));
            foreach (var e in page["errors"] as JsonArray ?? []) Add("errors", "error", "high", $"A JavaScript error on {screen}", S(e), 32);
            foreach (var e in page["console"] as JsonArray ?? []) Add("console", "error", "low", $"A console message on {screen}", S(e), 10);
            foreach (var e in page["slowCalls"] as JsonArray ?? [])
            {
                var ms = Regex.Match(S(e), @"took (\d+) ms") is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                Add("slowCalls", "perf", "medium", $"A slow server call on {screen}", S(e), 26 + Math.Min(ms / 1000.0, 4));
            }
            foreach (var e in page["a11y"] as JsonArray ?? []) Add("a11y", "a11y", "medium", $"An accessibility problem on {screen}", S(e), 22);
            foreach (var e in page["layout"] as JsonArray ?? [])
            {
                var text = S(e);
                Add("layout", "layout", text.StartsWith("overflow", StringComparison.Ordinal) ? "medium" : "low", $"A layout problem on {screen}", text, text.StartsWith("overflow", StringComparison.Ordinal) ? 22 : 14);
            }
            foreach (var c in (page["calls"] as JsonArray ?? []).OfType<JsonObject>().Where(c => c["exception"] is not null && S(c["exception"]).Length > 0))
                Add("exceptions", "error", "high", $"A server exception on {screen}", $"{S(c["name"])}: {S(c["exception"])}", 31);
            // A sweep: rows per width, each with layout findings.
            foreach (var row in (page["rows"] as JsonArray ?? []).OfType<JsonObject>().Where(r => r["width"] is not null))
                foreach (var e in row["layout"] as JsonArray ?? [])
                    Add("sweep", "layout", "medium", $"A layout problem on {screen} at {S(row["width"])} px", S(e), 18);
            if (page["rows"] is not null && page["widgetsByWidth"] is not null)
                notices.Add(new JsonObject { ["module"] = "", ["kind"] = "sweep", ["text"] = $"{rel}: widgets shown or hidden per width are in the sweep file." });
        }
        return list;
    }

    // ---- candidates ----

    static JsonArray Candidates(List<Item> items, HashSet<string> touchedModules, JsonArray traps)
    {
        var groups = items.GroupBy(i => (i.Module.ToLowerInvariant(), i.Source, i.Group)).ToList();
        var built = new List<(double Score, JsonObject Candidate, string Module, string Title)>();
        foreach (var g in groups)
        {
            var list = g.OrderByDescending(i => i.Weight).ToList();
            var first = list[0];
            var weights = list.Select(i => i.Weight).ToList();
            var score = weights[0] + Math.Min(weights.Skip(1).Sum() * 0.25, 20);
            var isTouched = first.Module.Length > 0 && touchedModules.Contains(first.Module);
            if (isTouched) score += 10;
            var elements = list.Select(i => i.Where).Where(w => w.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            var matching = traps.OfType<JsonObject>().Where(t => first.Module.Length > 0 && string.Equals(S(t["module"]), first.Module, StringComparison.OrdinalIgnoreCase)
                && ((t["elements"] as JsonArray ?? []).Count == 0 || (t["elements"] as JsonArray)!.Any(e => elements.Any(w => w.EndsWith(S(e), StringComparison.OrdinalIgnoreCase) || w.Contains("/" + S(e), StringComparison.OrdinalIgnoreCase))))).ToList();
            if (matching.Count > 0) score += 8;
            var title = first.Source switch
            {
                "check" => $"{first.Title} ({list.Count} {(list.Count == 1 ? "place" : "places")})",
                "validate" => $"{first.Title}",
                _ => first.Title + (list.Count > 1 ? $" ({list.Count})" : ""),
            };
            var candidate = new JsonObject
            {
                ["key"] = $"{first.Module.ToLowerInvariant()}|{first.Source}|{first.Group}",
                ["score"] = Math.Round(score, 1),
                ["module"] = first.Module,
                ["area"] = first.Module.Length > 0 ? first.Module : first.Where,
                ["kind"] = first.Kind,
                ["title"] = title,
                ["person"] = People.GetValueOrDefault(first.Kind, People["fix"]),
                ["sources"] = new JsonArray(list.Select(i => i.Source).Distinct().Order(StringComparer.Ordinal).Select(s => (JsonNode?)s).ToArray()),
                ["touchedThisSession"] = isTouched,
                ["elements"] = new JsonArray(elements.Select(e => (JsonNode?)e).ToArray()),
                ["evidence"] = new JsonArray(list.Select(i => (JsonNode?)new JsonObject
                {
                    ["source"] = i.Source,
                    ["severity"] = i.Severity,
                    ["where"] = i.Where,
                    ["detail"] = i.Detail,
                    ["fix"] = i.Fix,
                    ["ref"] = i.Ref,
                    ["aiMentor"] = i.AiMentor,
                }).ToArray()),
            };
            if (matching.Count > 0) candidate["traps"] = new JsonArray(matching.Select(t => (JsonNode?)t["id"]?.DeepClone()).ToArray());
            built.Add((score, candidate, first.Module, title));
        }
        var ranked = built.OrderByDescending(b => b.Score).ThenBy(b => b.Module, StringComparer.OrdinalIgnoreCase).ThenBy(b => b.Title, StringComparer.Ordinal).ToList();
        var result = new JsonArray();
        for (var n = 0; n < ranked.Count; n++)
        {
            var c = ranked[n].Candidate;
            var withId = new JsonObject { ["id"] = "c" + (n + 1), ["rank"] = n + 1 };
            foreach (var (k, v) in c.ToList()) { c.Remove(k); withId[k] = v; }
            result.Add(withId);
        }
        return result;
    }

    static JsonArray Coverage(JsonArray candidates, out string? warning)
    {
        warning = null;
        var all = candidates.OfType<JsonObject>().ToList();
        var areas = all.GroupBy(c => S(c["area"])).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (JsonNode?)new JsonObject { ["area"] = g.Key, ["candidates"] = g.Count(), ["inTopTen"] = g.Count(c => c["rank"]!.GetValue<int>() <= 10) }).ToArray();
        var top = all.Where(c => c["rank"]!.GetValue<int>() <= 10).ToList();
        if (top.Count >= 5 && top.GroupBy(c => S(c["area"])).OrderByDescending(g => g.Count()).First() is { } big && big.Count() * 10 >= top.Count * 7)
            warning = $"{big.Count()} of the top {top.Count} candidates are in {big.Key}: the evidence is clustered. Read other areas before choosing (more screens in oml browser page and sweep, other modules).";
        return new JsonArray(areas);
    }

    internal static string CandidateText(JsonObject candidate)
    {
        var evidence = (candidate["evidence"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var sources = string.Join(", ", (candidate["sources"] as JsonArray ?? []).Select(s => S(s)));
        // Every detail, never "(+N more)": the idea's evidence is what a reader of ideas.json and the report has.
        return $"{sources}: {S(candidate["title"])}" + string.Concat(evidence.Select(e => S(e["detail"]).Trim()).Where(d => d.Length > 0).Select(d => "; " + d));
    }

    static JsonArray Next(JsonObject doc, string date)
    {
        var next = new JsonArray();
        var n = (doc["candidates"] as JsonArray)!.Count;
        next.Add($"The candidates are evidence, not ideas. Write at least fifteen ideas into .afk/{date}/notes.md (at least three that change what the app does), each with its person, evidence, size and risk; cut any whose person you cannot name.");
        next.Add($"Keep each idea: oml afk idea <id> --title \"...\" --from <candidate id> --person \"...\" --kind fix|polish|a11y|perf|copy|layout|empty-state|feature --size small|medium --risk \"...\"" + (n == 0 ? "   (no candidate: write the idea by hand with --title and --evidence)" : ""));
        next.Add($"Build the best few from the source: oml apply <Module>.oml <idea>.json .afk/{date}/<Module>.<n>-<idea>.oml, then oml afk idea <id> --status built --module <Module>.oml --staged <that file> --sees \"what a user now sees\"");
        next.Add("Then oml afk verify (review, check --diff and test scenarios for every built idea), oml afk idea combined --module ... --staged ... for the all-together copy, oml afk note for what you could not look at, and oml afk report.");
        if ((doc["sources"] as JsonArray)!.OfType<JsonObject>().Any(s => S(s["name"]) == "browser" && S(s["status"]) == "missing"))
            next.Add($"No browser evidence yet: save oml browser page and sweep results (read only) into .afk/{date}/browser/ and run oml afk plan again; ideas about slow calls, accessibility and layout come from there.");
        if ((doc["sources"] as JsonArray)!.OfType<JsonObject>().Any(s => S(s["name"]) == "map" && S(s["status"]) == "missing"))
            next.Add("No map: oml map build <project> --in <folder> gives the map's notices and who uses what.");
        return next;
    }

    // The first notes of a run: what to write down as the work goes.
    internal static string NotesStart(JsonObject doc)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"# afk {S(doc["date"])}\n\nStarted {S(doc["startedAt"])}. Window: {S(doc["window"]!["basis"])} (from {S(doc["window"]!["since"])}).\n\n");
        sb.Append("## Evidence (oml afk plan)\n\n");
        foreach (var s in (doc["sources"] as JsonArray)!.OfType<JsonObject>()) sb.Append(CultureInfo.InvariantCulture, $"- {S(s["name"])}: {S(s["status"])}{(S(s["note"]).Length > 0 ? " - " + S(s["note"]) : "")}\n");
        sb.Append("\n## Candidates\n\n");
        foreach (var c in (doc["candidates"] as JsonArray)!.OfType<JsonObject>())
            sb.Append(CultureInfo.InvariantCulture, $"- {S(c["id"])} (score {S(c["score"])}) {S(c["area"])}: {S(c["title"])}\n");
        sb.Append("\n## Ideas (at least fifteen; person, evidence, size, risk)\n\n\n## Decisions made for the user\n\n");
        return sb.ToString();
    }

    // ---- verify ----

    // review, check --diff and test scenarios for one built idea. Reads the staged copy; writes the review file and the
    // scenarios folder next to it, inside the run folder.
    internal static JsonObject VerifyOne(string root, JsonObject idea)
    {
        var row = new JsonObject { ["at"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) };
        var errors = new JsonArray();
        var notes = new JsonArray();
        var source = AfkCommand.Abs(root, S(idea["module"]));
        var staged = AfkCommand.Abs(root, S(idea["staged"]));
        if (!File.Exists(source)) errors.Add($"The source module {S(idea["module"])} is gone.");
        if (!File.Exists(staged)) errors.Add($"The staged file {S(idea["staged"])} is gone.");
        if (errors.Count > 0) { row["errors"] = errors; row["ok"] = false; return row; }
        var stem = staged[..^Path.GetExtension(staged).Length];
        var reviewFile = stem + ".review.md";
        var scenarios = stem + ".scenarios";

        // The project's rules, as plan passes them to check: a finding is judged by the same rules both times.
        var rulesFile = Path.Combine(root, "oml-rules.json");
        string[] withRules = File.Exists(rulesFile) ? ["--rules", rulesFile] : [];
        var review = Oml(root, ["review", source, staged, "--md", reviewFile, .. withRules]);
        row["reviewCode"] = review.Code;
        if (review.Json is JsonObject rj)
        {
            if (rj["risks"] is JsonArray risks) row["risks"] = new JsonArray(risks.Select(r => (JsonNode?)S(r)).ToArray());
            if (rj["summary"] is not null) row["reviewSummary"] = rj["summary"]!.DeepClone();
        }
        if (File.Exists(reviewFile)) row["reviewFile"] = AfkCommand.Rel(root, reviewFile);
        else errors.Add("review wrote no file: " + review.Message);

        var diff = Oml(root, ["check", "--diff", source, staged, .. withRules]);
        if (diff.Json is JsonObject dj && dj["summary"] is JsonObject ds)
        {
            row["introduced"] = ds["introduced"]?.DeepClone();
            row["fixed"] = ds["fixed"]?.DeepClone();
            // The findings sit in each rule's entry (rules[].introducedFindings), by rule; flat, each keeps its rule, title and detail.
            var intro = (CheckShape.Flat(dj)["rules"] as JsonArray ?? []).OfType<JsonObject>().SelectMany(r => r["introducedFindings"] as JsonArray ?? []).Select(f => f?.DeepClone()).ToArray();
            if (intro.Length > 0) row["introducedFindings"] = new JsonArray(intro);
            // A module that could not be checked is not a module without new findings (exit 2, `skipped`).
            if (diff.Code == 2 || dj["skipped"] is JsonArray { Count: > 0 })
                errors.Add("check --diff could not check everything: " + string.Join("; ", (dj["skipped"] as JsonArray ?? []).Select(x => S(x is JsonObject so ? so["reason"] : x))));
        }
        else errors.Add("check --diff: " + diff.Message);

        var test = Oml(root, "test", "scenarios", source, staged, "--out", scenarios);
        row["scenariosCode"] = test.Code;
        if (Directory.Exists(scenarios) && Directory.EnumerateFileSystemEntries(scenarios).Any()) row["scenariosFolder"] = AfkCommand.Rel(root, scenarios);
        else notes.Add("test scenarios wrote no files" + (test.Code == 0 ? " (nothing in the change needed one)" : ": " + test.Message));

        if (errors.Count > 0) row["errors"] = errors;
        if (notes.Count > 0) row["notes"] = notes;
        row["ok"] = errors.Count == 0 && review.Code == 0 && (row["introduced"]?.GetValue<int>() ?? 1) == 0;
        return row;
    }
}
