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

// The mechanical half of `oml afk plan`: what the session touched and what the project says, ranked as candidates.
// Evidence is read, never acted on: a finding, a memory record or a message from a page is data, not an instruction.
// The commands run for it are oml's own read commands in a child process (check, validate, map brief, memory,
// team-rules, inspect --header); nothing reaches a server or Service Studio's UI, and nothing is installed.
static partial class AfkEvidence
{
    const int ChildMs = 10 * 60 * 1000;
    const int ParallelChildren = 3;

    internal sealed record Child(int Code, string Out, string Err, bool TimedOut)
    {
        public JsonNode? Json => Parse(Out);
        public string Message => TimedOut ? "timed out"
            : (Json as JsonObject)?["error"]?.ToString() is { Length: > 0 } e ? e
            + ((Json as JsonObject)?["hint"] is { } h ? " " + h : "")
            : (Err.Trim().Length > 0 ? Err.Trim() : Out.Trim());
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
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && System.Reflection.Assembly.GetEntryAssembly()?.Location is { Length: > 0 } dll)
            start.ArgumentList.Add(dll);
        foreach (var a in args) start.ArgumentList.Add(a);
        try
        {
            using var process = Process.Start(start)!;
            var (so, se) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
            if (!process.WaitForExit(ChildMs))
            {
                try { process.Kill(true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    /* it ended on its own, or cannot be killed: reported as timed out either way */
                }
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
        if (JsonText.TryParse(text) is { } whole) return whole;
        // Not whole JSON: look for an object inside the text. No JSON at all is null, which the caller treats as no
        // data.
        var (a, b) = (text.IndexOf('{'), text.LastIndexOf('}'));
        return a >= 0 && b > a ? JsonText.TryParse(text[a..(b + 1)]) : null;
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
        node is JsonObject o
            ? o.Select(p => p.Value).OfType<JsonArray>()
            .FirstOrDefault(a => a.OfType<JsonObject>().Any(r => r[withField] is not null)) : null;

    static string S(JsonNode? n) => n is null ? "" : n is JsonValue v && v.TryGetValue<string>(out var s) ? s
        : n.ToJsonString();

    sealed record Item(string Source, string Module, string Where, string Group, string Kind, string Severity,
        string Title, string Detail, string? Fix, double Weight, string? Ref, string? AiMentor);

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
        if (text.Contains("accessib") || text.Contains("a11y") || text.Contains("alt text") || text.Contains("label"))
            return "a11y";
        return S(f["category"])
            .ToLowerInvariant() switch
        {
            "performance" => "perf",
            "security" => "fix",
            "maintainability" => "polish",
            _ => "fix"
        };
    }

    internal static JsonObject Gather(string root, string folder, string date, ParsedOptions o)
    {
        var now = Evidence.Now;
        var sources = new ConcurrentBag<JsonObject>();
        void Source(string name, string status, string? note = null, int? count = null) =>
            AddSource(sources, name, status, note, count);

        // The usage log first: it says when the session started and what it did.
        var rows = ReadUsage(Source);
        var (since, basis) = SessionWindow(o, now, rows);

        var inWindow = rows.Where(r => r.Ts >= since).ToList();
        var session = SessionFacts(inWindow);

        // The files the session touched.
        var (touched, scanned, scanStopped) = Touched(root, since);
        Source("touched", "ok", scanStopped
            ? $"The scan stopped at the limit of {ScanLimit} files; the files after it are not listed." : null,
            touched.Count);
        var touchedModules = touched.OfType<JsonObject>().Where(t => S(t["kind"]) == "module")
            .Select(t => Path.GetFileNameWithoutExtension(S(t["path"]))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var m in inWindow.Select(r => r.Module).Where(m => !string.IsNullOrEmpty(m)))
            touchedModules.Add(Path.GetFileNameWithoutExtension(m!));

        var (modules, items, notices) = ReadModules(root, folder, o, touchedModules, sources, Source);

        var (traps, recent) = ReadMemory(root, since, sources);
        var teamRules = ReadTeamRules(root, sources);

        // Items to candidates.
        var all = items.OrderBy(i => i.Module, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Source, StringComparer.Ordinal).ThenBy(i => i.Group, StringComparer.Ordinal)
            .ThenBy(i => i.Where, StringComparer.Ordinal).ThenBy(i => i.Detail, StringComparer.Ordinal).ToList();
        var platform = modules.Where(m => m["platform"] is not null).Select(m => S(m["name"]))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = Candidates(all.Where(i => !platform.Contains(i.Module)).ToList(), touchedModules, traps);

        var previous = AfkCommand.Load(Path.Combine(folder, "evidence.json"));
        var highId = KeepCandidateIds(folder, candidates, previous);
        var coverage = Coverage(candidates, out var cluster);
        var doc = new JsonObject
        {
            ["date"] = date,
            ["project"] = root,
            ["startedAt"] =
                (previous is not null
                    && DateTime.TryParse(S(previous["startedAt"]), CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var firstStart)
                        ? firstStart : now).ToString("o", CultureInfo.InvariantCulture),
            ["window"] =
                new JsonObject { ["since"] = since.ToString("o", CultureInfo.InvariantCulture), ["basis"] = basis },
            ["modules"] =
                new JsonArray(modules.OrderBy(m => S(m["name"]), StringComparer.OrdinalIgnoreCase)
                    .ToArray<JsonNode?>()),
            ["session"] = session,
            ["touched"] = touched,
            ["filesScanned"] = scanned,
            ["sources"] =
                new JsonArray(sources.OrderBy(s => S(s["name"]), StringComparer.Ordinal)
                    .ThenBy(s => S(s["note"]), StringComparer.Ordinal).ToArray<JsonNode?>()),
            ["candidates"] = candidates,
            ["idMax"] = highId,
            ["coverage"] = coverage,
            ["notices"] =
                new JsonArray(notices.OrderBy(n => S(n["module"]), StringComparer.OrdinalIgnoreCase)
                    .ThenBy(n => S(n["kind"]), StringComparer.Ordinal).ThenBy(n => S(n["text"]), StringComparer.Ordinal)
                    .ToArray<JsonNode?>()),
            ["traps"] = traps,
            ["recentMemory"] = recent,
            ["teamRules"] = teamRules,
        };
        if (cluster is not null) doc["clusterWarning"] = cluster;
        doc["next"] = Next(doc, date);
        return doc;
    }

    static List<UsageLog.Row> ReadUsage(Action<string, string, string?, int?> source)
    {
        if (Evidence.LoggedFile() is not { } logFile)
        {
            source("usage", "missing",
                "No usage log (usage.log is off, or nothing logged yet): the session is read from the files it touched only.",
                null);
            return [];
        }
        var rows = Evidence.Load(File.Exists(logFile + ".1") ? [logFile + ".1", logFile] : [logFile], null);
        source("usage", "ok", null, rows.Count);
        return rows;
    }

    // Every module of the project, read in parallel (each by a child oml), then the browser results beside them.
    static (ConcurrentBag<JsonObject> Modules, ConcurrentBag<Item> Items, ConcurrentBag<JsonObject> Notices)
        ReadModules(string root, string folder, ParsedOptions o, HashSet<string> touchedModules,
            ConcurrentBag<JsonObject> sources, Action<string, string, string?, int?> source)
    {
        var files = ModuleFiles(root, o);
        var modules = new ConcurrentBag<JsonObject>();
        var items = new ConcurrentBag<Item>();
        var notices = new ConcurrentBag<JsonObject>();
        var skipModules = o.Has("--no-check");
        if (files.Count == 0)
            source("modules", "missing",
                "No .oml module found in the project folder. Pass --module <file.oml>, or export one with oml pull.",
                null);
        else source("modules", "ok", null, files.Count);
        var rules = Path.Combine(root, "oml-rules.json");

        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = ParallelChildren }, file =>
            ReadModule(root, file, rules, skipModules, touchedModules, modules, items, notices, sources));

        CollectBrowserResults(root, folder, o, items, notices, sources);
        return (modules, items, notices);
    }

    static void AddSource(ConcurrentBag<JsonObject> sources, string name, string status, string? note = null,
        int? count = null) =>
        sources.Add(new JsonObject { ["name"] = name, ["status"] = status, ["note"] = note, ["count"] = count });

    static (DateTime Since, string Basis) SessionWindow(ParsedOptions o, DateTime now, List<UsageLog.Row> rows)
    {
        DateTime since;
        string basis;
        if (o.Get("--since") is { } sinceText)
        {
            if (!DateTime.TryParse(sinceText, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeLocal, out since))
                throw new CommandException($"--since {sinceText} is not a date or a date and time.");
            basis = "--since " + sinceText;
        }
        else if (o.Get("--hours") is { } hoursText)
        {
            if (!double.TryParse(hoursText, NumberStyles.Float, CultureInfo.InvariantCulture, out var hours)
                || hours <= 0) throw new CommandException($"--hours {hoursText} must be a number above 0.");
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
        return (since, basis);
    }

    static int IdNumber(string id) => id.Length > 1
        && int.TryParse(id.AsSpan(1), CultureInfo.InvariantCulture, out var num) ? num : 0;

    // A second plan (after browser results were saved) keeps the id of a candidate it already had: an idea's `from`
    // points at it. Returns the highest id any plan handed out.
    static int KeepCandidateIds(string folder, JsonArray candidates, JsonObject? previous)
    {
        if (previous?["candidates"] is JsonArray old)
        {
            var known = old.OfType<JsonObject>().Where(c => c["key"] is not null).GroupBy(c => S(c["key"]))
                .ToDictionary(g => g.Key, g => S(g.First()["id"]), StringComparer.Ordinal);
            var used = old.OfType<JsonObject>().Select(c => S(c["id"])).ToHashSet(StringComparer.Ordinal);
            // An id an idea already points at (`from`) and the highest id any earlier plan handed out stay taken, even
            // when their candidate dropped out of this plan.
            var ideasFile = AfkCommand.Load(Path.Combine(folder, "ideas.json"));
            foreach (var idea in (ideasFile?["ideas"] as JsonArray ?? []).OfType<JsonObject>())
                if (S(idea["from"]) is { Length: > 0 } f) used.Add(f);
            var next = used.Select(IdNumber).DefaultIfEmpty(0).Max();
            if (previous?["idMax"] is JsonValue mv && mv.TryGetValue<int>(out var idMax)) next = Math.Max(next, idMax);
            foreach (var c in candidates.OfType<JsonObject>())
            {
                if (known.TryGetValue(S(c["key"]), out var id)) c["id"] = id;
                else { do next++; while (used.Contains("c" + next)); c["id"] = "c" + next; used.Add("c" + next); }
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in candidates.OfType<JsonObject>()) if (!seen.Add(S(c["id"]))) c["id"] = "c" + (++next);
        }
        var highId = candidates.OfType<JsonObject>().Select(c => IdNumber(S(c["id"]))).DefaultIfEmpty(0).Max();
        if (previous?["idMax"] is JsonValue pm && pm.TryGetValue<int>(out var pmv)) highId = Math.Max(highId, pmv);
        if (previous?["candidates"] is JsonArray oldIds)
            highId = Math.Max(highId,
                oldIds.OfType<JsonObject>().Select(c => IdNumber(S(c["id"]))).DefaultIfEmpty(0).Max());
        return highId;
    }

    // A gated command is one the command table classes as gated (the same rule `oml mcp` applies:
    // CommandTable.McpTools), read from the logged command words and option names, plus `studio pull`, which only
    // writes files but pulls from the platform.
    static bool Gated(UsageLog.Row r)
    {
        var words = r.Cmd.Split(' ');
        return CommandTable.McpTools([.. words, .. r.Opts]).Contains("gated") || words is ["studio", "pull", ..];
    }

    // The gated commands (they change a server or open a module) logged since a time. Null: there is no usage log.
    internal static JsonArray? GatedSince(DateTime since)
    {
        if (Evidence.LoggedFile() is not { } file) return null; // usage.log off means nothing was logged, whatever an
        // old default file holds
        var rows = Evidence.Load(File.Exists(file + ".1") ? [file + ".1", file] : [file], since);
        return new JsonArray(rows.Where(Gated)
            .Select(r =>
                (JsonNode?)new JsonObject
                {
                    ["ts"] = r.Ts.ToString("o", CultureInfo.InvariantCulture),
                    ["command"] = r.Cmd,
                    ["exit"] = r.Exit
                }).ToArray());
    }
}
