using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli;

// `oml watch`: one command a developer runs whenever they want to know what the team changed in the environment. No
// scheduler, no agent, no tokens: it downloads what changed since the last run (oml studio's pull, the same gate:
// commands.studio), reviews each changed module against the copy it replaces (oml review) or checks a new one (oml check),
// lists the references that point at a module the environment no longer has, adds the change feed (oml studio changes)
// and writes the report. Nothing is changed or published, anywhere: it only reads the environment and writes files under
// <project>/.oml/watch/<environment>/ (modules/ the pulled copies, previous/ the copies the last run replaced, reports/ one
// folder per run, state.json when the last run was). The first run is the baseline: it downloads and compares nothing.
static partial class StudioBridge
{
    internal const string WatchUsage = "oml watch [--dir <project>] [--app <Name>[,<Name>...]] [--since <date>]   (download what changed in the environment since the last run, review each changed module, "
        + "list new findings, broken references and who changed what; writes a report under .oml/watch; changes and publishes nothing; the first run is the baseline)";

    // What the dashboard's Environment page reads without running anything: the report of the last run, whatever the environment.
    // The one place that says which project a folder belongs to: the folder with the profile at or above it, else the folder itself
    // (no folder: the current one's). The run writes there and the dashboard reads there, so they cannot disagree.
    internal static string WatchProject(string? dir)
    {
        var full = string.IsNullOrWhiteSpace(dir) ? Environment.CurrentDirectory : Path.GetFullPath(dir.Trim('"'));
        return ProjectConfig.RootOf(full) ?? full;
    }
    internal static string WatchRoot(string? dir) => Path.Combine(WatchProject(dir), ".oml", "watch");
    internal const string WatchLatest = "latest.json";

    // How review, check and inspect run: in this process (Program.RunCore), or in the dashboard's own Core (Dashboard.RunWatch).
    internal static Func<string[], int> CoreRunner = Program.RunCore;

    internal static int Watch(string[] args)
    {
        // commands.studio off: refused here too, whichever route called (ProjectConfig.Gate maps watch to it). The gate reads the
        // profile of every project the line names (each --dir, the one watch writes into) and the current folder's: any off refuses (ProjectConfig.GateFolders).
        if (ProjectConfig.Refuse(["watch", .. args]) is { } refused) return refused;
        var clock = Stopwatch.StartNew();
        try
        {
            string? dir = null, appList = null, since = null;
            for (var i = 0; i < args.Length; i++)
            {
                var option = args[i];
                if (option is not ("--dir" or "--app" or "--since") || i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--"))
                    throw new BridgeError(option is "--dir" or "--app" or "--since" ? $"{option} needs a value. {WatchUsage}" : CliUsage.UnknownOption("watch", option));
                var value = args[++i];
                if (option == "--dir" && dir is null) dir = value;
                else if (option == "--app" && appList is null) appList = value;
                else if (option == "--since" && since is null) since = value;
                else throw new BridgeError($"Repeated option {option}. {WatchUsage}");
            }
            var apps = appList?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (apps is { Length: 0 }) throw new BridgeError("--app needs at least one application name. " + WatchUsage);
            DateTime? sinceDate = since is null ? null : ParseSince(since);
            string? project = null;
            if (dir is not null)
            {
                var full = Path.GetFullPath(dir.Trim('"'));
                if (!Directory.Exists(full)) throw new BridgeError($"--dir {full} is not a folder.");
                project = WatchProject(full);
            }

            using var client = Client.Find();
            client.Refresh = true;
            var status = client.Status();
            var host = status.Host ?? "environment";
            var root = WatchRoot(project);
            var home = Path.Combine(root, Safe(host));
            var (modules, previous, reports) = (Path.Combine(home, "modules"), Path.Combine(home, "previous"), Path.Combine(home, "reports"));
            CreateFolder(modules);
            CreateFolder(reports);
            var statePath = Path.Combine(home, "state.json");
            // One run at a time per project and environment: a second run would delete previous/ under the first and pull the same modules.
            using var runLock = TakeWatchLock(Path.Combine(home, "watch.lock"));
            var pendingPath = Path.Combine(home, "pending.json");
            var (lastRun, stateWarning) = ReadWatchState(statePath);
            var first = lastRun is null;
            var runAt = DateTime.UtcNow;
            var stamp = runAt.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var runFolder = Path.Combine(reports, stamp);
            var warnings = new JsonArray();
            if (stateWarning is not null) warnings.Add(stateWarning);

            // 1. The environment's modules: who uploaded the latest version of each, and the names a reference may point at.
            var environmentPage = Page.Of(client.Call("watch", "listModules", Args(("details", true), ("limit", MaxLimit))));
            var environment = environmentPage.Items.OfType<JsonNode>().ToArray();
            var listIncomplete = environmentPage.Total is { } listed && listed > environment.Length;
            if (listIncomplete)
                warnings.Add($"The environment has {environmentPage.Total} modules; oml studio listed {environment.Length}, so broken references are not checked (a module past the list would look missing) and some uploader names are left out.");
            var known = environment.Where(m => Text(m, "Name").Length > 0).GroupBy(m => Text(m, "Name"), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            // 2. Download what changed (oml studio pull's own logic: a module whose latest upload and file are as last time is not
            //    downloaded again). The file a new version replaces is copied to previous/ first, to review the change against.
            //    A run that stopped after its download left pending.json: those modules are reviewed now, against the copies it kept in
            //    previous/ (which stays then), and are not downloaded again.
            var pending = first ? [] : ReadPending(pendingPath);
            if (pending.Count == 0) TryDeleteFolder(previous);
            if (!first) CreateFolder(previous);
            var before = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in pending)
                if (Text(p, "before") is { Length: > 0 } kept && File.Exists(kept)) before[Text(p, "module")] = kept;
            TerminalProgress.Message(first ? "First run: downloading the environment as the baseline..." : "Downloading what changed since the last run...");
            var pullUnchanged = new List<string>();
            var (pull, pullCode) = PullMany(client, apps, "published", modules, first ? null : (name, oldRel, oldFull) =>
            {
                if (before.ContainsKey(name)) return;   // a copy kept from the run that stopped is the one to compare with
                var copy = Path.Combine(previous, oldRel);
                CreateFolder(Path.GetDirectoryName(copy)!);
                File.Copy(oldFull, copy, overwrite: true);
                before[name] = copy;
            }, pullUnchanged);
            var downloaded = (Prop(pull, "files") as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            var pulled = downloaded.Count;
            var resumed = 0;
            var resumedUnchanged = 0;   // resumed modules this pull also counted as unchanged (not those outside --app or that failed to download)
            foreach (var p in pending)
                if (!downloaded.Any(d => Text(d, "name").Equals(Text(p, "module"), StringComparison.OrdinalIgnoreCase)))
                { if (pullUnchanged.Contains(Text(p, "module"), StringComparer.OrdinalIgnoreCase)) resumedUnchanged++; downloaded.Add(Row(("name", Text(p, "module")), ("application", Text(p, "application")), ("version", Int(Prop(p, "version"))), ("file", Text(p, "file")))); resumed++; }
            if (!first && downloaded.Count > 0)
                WriteAtomic(pendingPath, new JsonArray(downloaded.Select(d => (JsonNode)Row(("module", Text(d, "name")), ("application", Text(d, "application")), ("version", Int(Prop(d, "version"))),
                    ("file", Text(d, "file")), ("before", before.GetValueOrDefault(Text(d, "name"))))).ToArray()).ToJsonString());

            var changed = new JsonArray();
            var newFindings = new JsonArray();
            var broken = new JsonArray();
            var failures = 0;
            if (!first)
            {
                CreateFolder(runFolder);
                var step = 0;
                foreach (var d in downloaded)
                {
                    var (name, app, version, rel) = (Text(d, "name"), Text(d, "application"), Int(Prop(d, "version")), Text(d, "file"));
                    TerminalProgress.Message($"  {++step}/{downloaded.Count}: {app}/{name}");
                    var after = Path.Combine(modules, rel);
                    var hasBefore = before.TryGetValue(name, out var beforeFile) && File.Exists(beforeFile);
                    var entry = Row(("module", name), ("application", app), ("version", version), ("change", hasBefore ? "changed" : "new"));
                    if (known.GetValueOrDefault(name) is { } row)
                    {
                        entry["by"] = Text(row, "UploaderUsername");
                        entry["at"] = Text(row, "UploadDate");
                    }
                    ReviewModule(entry, hasBefore ? beforeFile! : null, after, runFolder, name, newFindings, ref failures);
                    if (!listIncomplete) ReferencesOf(entry, hasBefore ? beforeFile : null, after, name, known, broken, ref failures);
                    changed.Add(entry);
                }
                UsedBy(client, changed, warnings);
            }

            // 3. The change feed: who published what, as the server lists it. From the last run (minus 12 hours, for clock and
            //    time-zone differences between this machine and the environment), else the last 7 days.
            var feedFrom = sinceDate ?? (lastRun is { } last ? last.ToLocalTime().AddHours(-12) : DateTime.Now.Date.AddDays(-7));
            JsonObject? feed = null;
            try
            {
                TerminalProgress.Message("Reading the change feed...");
                var (f, _) = Changes(client, feedFrom.ToString("s", CultureInfo.InvariantCulture), apps is { Length: 1 } ? apps[0] : null, null);
                feed = f;
            }
            catch (BridgeError e) when (!e.NotRunning) { warnings.Add($"The change feed was not read: {e.Message}"); }
            if (feed is not null)
            {
                feed.Remove("environment");
                feed.Remove("next");
            }

            // 4. The report.
            var failed = (Prop(pull, "failed") as JsonArray)?.Count ?? 0;
            var summary = Row(("changed", first ? null : changed.Count(c => Text(c, "change") == "changed")), ("new", first ? null : changed.Count(c => Text(c, "change") == "new")),
                ("unchanged", Math.Max(0, (Int(Prop(pull, "unchanged")) ?? 0) - resumedUnchanged)), ("downloaded", pulled), ("resumedFromLastRun", resumed > 0 ? resumed : null), ("failedToDownload", failed > 0 ? failed : null),
                ("risks", first ? null : changed.Sum(c => Int(Prop(Prop(c, "summary"), "risks")) ?? 0)),
                ("newFindings", first ? null : newFindings.Count), ("brokenReferences", first ? null : broken.Count), ("analysisFailed", failures > 0 ? failures : null),
                ("feedEntries", Int(Prop(feed, "total"))));
            var report = new JsonObject
            {
                ["schema"] = 1,
                ["run"] = Row(("at", runAt.ToString("o")), ("environment", host), ("user", status.User), ("previousRun", lastRun?.ToString("o")), ("baseline", first ? true : null),
                    ("feedFrom", feedFrom.ToString("s", CultureInfo.InvariantCulture)), ("omlVersion", OmlVersion), ("seconds", Math.Round(clock.Elapsed.TotalSeconds, 1))),
                ["summary"] = summary,
            };
            if (first)
                report["baseline"] = $"First run for {host}: {downloaded.Count} modules downloaded as the baseline. Nothing is compared yet; the next run reviews each module that changed after this one.";
            if (changed.Count > 0) report["changed"] = changed;
            if (newFindings.Count > 0) report["newFindings"] = newFindings;
            if (broken.Count > 0) report["brokenReferences"] = broken;
            if (feed is not null) report["feed"] = feed;
            report["pull"] = PullSummary(pull, modules);
            if (warnings.Count > 0) report["warnings"] = warnings;

            var reportFile = Path.Combine(runFolder, "report.json");
            CreateFolder(runFolder);
            var json = report.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            var markdown = WatchMarkdown(report);
            WriteAtomic(reportFile, json);
            WriteAtomic(Path.Combine(runFolder, "report.md"), markdown);
            CreateFolder(root);
            WriteAtomic(Path.Combine(root, WatchLatest), json);
            WriteAtomic(Path.Combine(root, "latest.md"), markdown);
            WriteAtomic(statePath, new JsonObject { ["schema"] = 1, ["environment"] = host, ["lastRun"] = runAt.ToString("o"), ["report"] = reportFile }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            // Deleted after state.json on purpose: a run that stops in between reviews its modules again, never skips them. A sharing
            // violation (a scanner holding the file) is retried briefly.
            var pendingLeft = false;
            for (var tries = 0; tries < 5; tries++)
            {
                try { File.Delete(pendingPath); pendingLeft = false; break; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { pendingLeft = true; Thread.Sleep(100); }
            }
            if (pendingLeft)
            {
                // Still locked: empty it instead, so the next run does not review these modules a second time. If that fails too, say so.
                try { WriteAtomic(pendingPath, "[]"); }
                catch (BridgeError)
                {
                    report["warnings"] = new JsonArray([.. warnings.Select(w => w?.DeepClone()), $"{pendingPath} could not be deleted (another program holds it). The next oml watch run will review this run's modules again and report their findings again; delete the file first to avoid that."]);
                }
            }

            report["files"] = Row(("report", reportFile), ("markdown", Path.Combine(runFolder, "report.md")), ("latest", Path.Combine(root, WatchLatest)), ("modules", modules),
                ("previous", first ? null : previous), ("state", statePath));
            report["environment"] = host;
            report["next"] = first ? "Run oml watch again whenever you want to see what changed since now."
                : changed.Count == 0 ? "Nothing changed since the last run."
                : newFindings.Count + broken.Count > 0 ? $"Read {Path.Combine(runFolder, "report.md")}; a module's own review is in {runFolder}; oml review <previous copy> <new copy> shows it whole, oml describe and oml inspect read the new copy under {modules}."
                : $"Nothing new to fix. The full reports are in {runFolder}.";
            report["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1);
            TerminalOutput.PrintNode(report);
            return pullCode != 0 || failures > 0 ? 1 : 0;
        }
        catch (BridgeError e)
        {
            var o = new JsonObject { ["error"] = e.Message };
            if (e.MissingTool is not null) o["missingTool"] = e.MissingTool;
            if (e.Next is not null) o["next"] = e.Next;
            TerminalOutput.PrintNode(o);
            return 2;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            TerminalOutput.PrintNode(new JsonObject { ["error"] = $"The answer on the oml studio port is not MCP JSON oml can read. Check the port in config.json in {Client.HomeFolder()}: oml studio." });
            return 2;
        }
    }

    // The exclusive lock of one run (released when the run ends, or the process dies).
    static FileStream TakeWatchLock(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException)
        { throw new BridgeError($"Another oml watch is running for this project and environment ({path} is held). Wait for it to finish, then run again."); }
        catch (UnauthorizedAccessException e)
        { throw new BridgeError($"oml watch cannot open its lock file {path}: {e.Message} Check that the user can create and delete files in that folder; on Windows this also happens for a moment while another oml watch is closing."); }
    }

    // The modules a run downloaded and did not finish reviewing (pending.json), or none.
    static List<JsonObject> ReadPending(string path)
    {
        try { return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonArray a ? a.OfType<JsonObject>().Where(o => Text(o, "module").Length > 0).ToList() : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    // The time of the last run, or null when there is no state (the baseline run) or it cannot be read (said, then the baseline).
    static (DateTime? LastRun, string? Warning) ReadWatchState(string path)
    {
        if (!File.Exists(path)) return (null, null);
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject o && Text(o, "lastRun") is { Length: > 0 } text
                && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
                return (at.ToUniversalTime(), null);
            return (null, $"{path} has no last run time, so this run is a baseline again.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { return (null, $"{path} could not be read ({e.Message}), so this run is a baseline again."); }
    }

    // What pull did, whole: what could not be downloaded or put in place, and what the environment no longer lists.
    static JsonObject PullSummary(JsonObject pull, string folder)
    {
        var o = Row(("folder", folder), ("modules", Int(Prop(pull, "modules"))), ("downloaded", Int(Prop(pull, "downloaded"))), ("unchanged", Int(Prop(pull, "unchanged"))));
        foreach (var key in new[] { "moved", "skipped", "failed", "notListed", "warnings" })
            if (Prop(pull, key) is JsonArray { Count: > 0 } list) o[key] = list.DeepClone();
        return o;
    }

    // oml and its Core in this process, stdout and stderr apart: the answer of review, check and inspect.
    static (int Code, string Out, string Err) CaptureCore(string[] args)
    {
        var (previousOut, previousError, previousRun) = (Console.Out, Console.Error, TerminalOutput.InRun);
        var (output, error) = (new StringWriter(), new StringWriter());
        Console.SetOut(output);
        Console.SetError(error);
        TerminalOutput.InRun = true;   // captured output is machine JSON, never the human view
        try { return (CoreRunner(args), output.ToString(), error.ToString()); }
        finally { TerminalOutput.InRun = previousRun; Console.SetOut(previousOut); Console.SetError(previousError); }
    }

    static JsonNode? ParseJson(string text)
    {
        try { return text.Trim().Length == 0 ? null : JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }

    // A module that changed is reviewed against the copy it replaced (what changed, rule risks, the findings it introduced); a
    // new one is checked (all its findings are new). The whole answer goes to a file of the run's folder.
    static void ReviewModule(JsonObject entry, string? beforeFile, string afterFile, string runFolder, string name, JsonArray newFindings, ref int failures)
    {
        var (code, output, error) = beforeFile is null ? CaptureCore(["check", afterFile]) : CaptureCore(["review", beforeFile, afterFile]);
        var answer = ParseJson(output) as JsonObject;
        if (answer is null || Prop(answer, "error") is not null || code >= 2)
        {
            entry["error"] = Text(answer, "error") is { Length: > 0 } e ? e : (error.Trim().Length > 0 ? error.Trim() : $"{(beforeFile is null ? "oml check" : "oml review")} answered nothing oml can read (exit {code}).");
            failures++;
            return;
        }
        var file = Path.Combine(runFolder, Safe(name) + (beforeFile is null ? ".check.json" : ".review.json"));
        WriteAtomic(file, answer.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        entry[beforeFile is null ? "check" : "review"] = file;
        entry["summary"] = Prop(answer, "summary")?.DeepClone();
        // oml check prints by rule: CheckShape gives each finding its title, detail and fix again (review's are whole).
        var findings = Prop(beforeFile is null ? CheckShape.Flat(answer) : answer, beforeFile is null ? "findings" : "newFindings") as JsonArray ?? [];
        foreach (var f in findings.OfType<JsonObject>())
        {
            var row = Row(("module", name), ("application", Text(entry, "application")), ("rule", Text(f, "rule")), ("severity", Text(f, "severity")), ("title", Text(f, "title")),
                ("element", Text(f, "element")), ("detail", Text(f, "detail")), ("fix", Text(f, "fix")));
            newFindings.Add(row);
        }
        if (beforeFile is not null && Prop(answer, "risks") is JsonArray { Count: > 0 } risks) entry["risks"] = risks.DeepClone();
        entry["newFindings"] = findings.Count;
    }

    // A reference to a module the environment does not have (a producer deleted or renamed): broken. One the copy it replaced
    // did not have is marked new.
    static void ReferencesOf(JsonObject entry, string? beforeFile, string afterFile, string name, Dictionary<string, JsonNode> known, JsonArray broken, ref int failures)
    {
        HashSet<string>? Missing(string file)
        {
            var (code, output, _) = CaptureCore(["inspect", file, "--only", "references"]);
            if (code >= 2 || ParseJson(output) is not JsonObject answer || Prop(answer, "references") is not JsonArray references) return null;
            return references.OfType<JsonObject>().Select(r => Text(r, "module")).Where(m => m.Length > 0 && !m.Equals("System", StringComparison.OrdinalIgnoreCase)
                && !m.Equals(name, StringComparison.OrdinalIgnoreCase) && !known.ContainsKey(m)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        var now = Missing(afterFile);
        if (now is null) { entry["referencesNotRead"] = "oml inspect could not read the references of this module."; failures++; return; }
        var then = beforeFile is null ? null : Missing(beforeFile);
        foreach (var producer in now.Order(StringComparer.OrdinalIgnoreCase))
            broken.Add(Row(("module", name), ("application", Text(entry, "application")), ("missingProducer", producer),
                ("new", then is null || !then.Contains(producer) ? true : null), ("note", "The environment has no module of this name.")));
    }

    // The modules that reference each changed module (references from their published versions, one bulk call of oml studio):
    // who a change can reach. A module with no consumers has none; an oml studio without the bulk call leaves it out, said.
    static void UsedBy(Client client, JsonArray changed, JsonArray warnings)
    {
        if (changed.Count == 0) return;
        try
        {
            if (!client.Takes("getConsumers", "modules")) { warnings.Add("The oml studio inside Service Studio is older than this oml: usedBy is left out. Close Service Studio and start it again with oml studio start."); return; }
            var names = changed.OfType<JsonObject>().Select(c => Text(c, "module")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            TerminalProgress.Message($"Reading who uses {names.Length} changed module{(names.Length == 1 ? "" : "s")}...");
            var result = Page.ResultOf(client.CallUntilDone("watch", "getConsumers", Args(("modules", string.Join(",", names)), ("limit", MaxLimit)), "Reading consumers"));
            var byModule = Page.Of(Prop(result, "Modules")).Items.OfType<JsonNode>().ToDictionary(x => Text(x, "Name"), x => x, StringComparer.OrdinalIgnoreCase);
            foreach (var c in changed.OfType<JsonObject>())
                if (byModule.GetValueOrDefault(Text(c, "module")) is { } x && Prop(x, "Consumers") is not null)
                    c["usedBy"] = new JsonArray(Page.Of(Prop(x, "Consumers")).Items.OfType<JsonNode>().Select(u => (JsonNode)Row(("name", Text(u, "Name")), ("application", Text(u, "Application")))).ToArray());
            if (Int(Prop(result, "Unreached")) is { } unreached and > 0) warnings.Add($"{unreached} changed modules were not reached in time for usedBy.");
        }
        catch (BridgeError e) when (!e.NotRunning) { warnings.Add($"usedBy was not read: {e.Message}"); }
    }

    // The report as Markdown, for people and for an agent that reads a file: everything in report.json, as lists.
    static string WatchMarkdown(JsonObject report)
    {
        var sb = new StringBuilder();
        var run = Prop(report, "run");
        sb.AppendLine($"# Environment watch: {Text(run, "environment")}").AppendLine();
        sb.AppendLine($"Run at {Text(run, "at")}" + (Text(run, "previousRun") is { Length: > 0 } p ? $", since the run at {p}." : ".")).AppendLine();
        if (Text(report, "baseline") is { Length: > 0 } baseline) sb.AppendLine(baseline).AppendLine();
        sb.AppendLine("## Summary").AppendLine();
        foreach (var (key, value) in (Prop(report, "summary") as JsonObject) ?? []) sb.AppendLine($"- {key}: {value}");
        sb.AppendLine();
        if (Prop(report, "changed") is JsonArray { Count: > 0 } changed)
        {
            sb.AppendLine("## What changed").AppendLine().AppendLine("| Module | Application | Version | Change | By | At | New findings | Used by |").AppendLine("|---|---|---|---|---|---|---|---|");
            foreach (var c in changed.OfType<JsonObject>())
                sb.AppendLine($"| {Cell(Text(c, "module"))} | {Cell(Text(c, "application"))} | {Text(c, "version")} | {Text(c, "change")} | {Cell(Text(c, "by"))} | {Cell(Text(c, "at"))} | {Text(c, "newFindings")} | {Cell(string.Join(", ", ((Prop(c, "usedBy") as JsonArray) ?? []).Select(u => Text(u, "name"))))} |");
            sb.AppendLine();
            foreach (var c in changed.OfType<JsonObject>().Where(c => Text(c, "error").Length > 0))
                sb.AppendLine($"- {Text(c, "module")} was not analysed: {Text(c, "error")}");
            foreach (var c in changed.OfType<JsonObject>().Where(c => Prop(c, "risks") is JsonArray { Count: > 0 }))
            {
                sb.AppendLine($"### Risks in {Text(c, "module")}").AppendLine();
                foreach (var r in ((JsonArray)Prop(c, "risks")!).OfType<JsonObject>()) sb.AppendLine($"- {Text(r, "title")}{(Text(r, "element").Length > 0 ? " (" + Text(r, "element") + ")" : "")}: {Text(r, "detail")}");
                sb.AppendLine();
            }
        }
        if (Prop(report, "newFindings") is JsonArray { Count: > 0 } findings)
        {
            sb.AppendLine("## New findings").AppendLine();
            foreach (var f in findings.OfType<JsonObject>())
                sb.AppendLine($"- [{Text(f, "severity")}] {Text(f, "module")}: {Text(f, "title")}{(Text(f, "element").Length > 0 ? " (" + Text(f, "element") + ")" : "")}. {Text(f, "fix")}");
            sb.AppendLine();
        }
        if (Prop(report, "brokenReferences") is JsonArray { Count: > 0 } broken)
        {
            sb.AppendLine("## Broken references").AppendLine();
            foreach (var b in broken.OfType<JsonObject>())
                sb.AppendLine($"- {Text(b, "module")} references {Text(b, "missingProducer")}, which the environment does not have{(Text(b, "new") == "true" ? " (new since the copy it replaced)" : "")}.");
            sb.AppendLine();
        }
        if (Prop(report, "feed") is JsonObject feed)
        {
            sb.AppendLine($"## Change feed since {Text(feed, "since")}").AppendLine();
            if (Text(feed, "source") is { Length: > 0 } source) sb.AppendLine($"Source: {source}.").AppendLine();
            foreach (var x in ((Prop(feed, "changes") as JsonArray) ?? []).OfType<JsonObject>())
                sb.AppendLine($"- {Text(x, "at")} {Text(x, "module")} v{Text(x, "version")} ({Text(x, "application")}) by {Text(x, "by")}{(Text(x, "comment").Length > 0 ? ": " + Text(x, "comment") : "")}");
            sb.AppendLine();
        }
        if (Prop(report, "warnings") is JsonArray { Count: > 0 } warnings)
        {
            sb.AppendLine("## Warnings").AppendLine();
            foreach (var w in warnings) sb.AppendLine($"- {w}");
        }
        return sb.ToString();
    }

    static string Cell(string text) => text.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
}
