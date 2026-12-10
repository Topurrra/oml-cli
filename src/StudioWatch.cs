using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Project;
using OmlCli.Shared.Checks;
using OmlCli.Shared.Terminal;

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
        + "list new findings, broken references and who changed what; --since moves only where the change feed starts (default: the last run), never what is downloaded; "
        + "writes a report under .oml/watch; changes and publishes nothing; the first run is the baseline)";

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
        string? runFolderMade = null;   // the run's report folder once made: removed again when the run stops before writing in it
        try
        {
            string? dir = null, appList = null, since = null;
            for (var i = 0; i < args.Length; i++)
            {
                var option = args[i];
                if (option is not ("--dir" or "--app" or "--since") || i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal))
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
            var environmentPage = Page.Of(client.Call("watch", "listModules", Args(("details", true))));
            var environment = environmentPage.Items.OfType<JsonNode>().ToArray();
            var listIncomplete = environmentPage.Total is { } listed && listed > environment.Length;
            if (listIncomplete)
                warnings.Add($"The environment has {environmentPage.Total} modules; oml studio listed {environment.Length}, so broken references are not checked (a module past the list would look missing) and some uploader names are left out.");
            var known = environment.Where(m => Text(m, "Name").Length > 0).GroupBy(m => Text(m, "Name"), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            // --app is checked against this list (as pull checks it, same message) before anything under previous/ is touched: a run
            // that fails keeps the copies the last report tells you to review against.
            if (apps is not null)
            {
                var appNames = environment.Select(AppOf).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                // A list cut short may leave out an application's modules: then the application list decides.
                foreach (var app in apps)
                    if (!appNames.Contains(app, StringComparer.OrdinalIgnoreCase) && !(listIncomplete && FindApp(client, app).Name is not null)) throw UnknownApp(appNames, app, c => $"oml watch --app {AppListWith(apps, app, c)}" + (dir is not null ? $" --dir {Quote(dir)}" : "") + (since is not null ? $" --since {Quote(since)}" : ""));
            }
            // The list was fetched from the server once, just now: the rest of the run reads it from what oml studio keeps (pull's own
            // listing, its application rows, the change feed's fallback) instead of fetching it again. The downloads keep refresh when
            // oml studio has no downloadModules: its one-module download reads the version list from what it keeps unless refreshed.
            client.Refresh = !client.Takes("downloadModules", "modules");

            // 2. Download what changed (oml studio pull's own logic: a module whose latest upload and file are as last time is not
            //    downloaded again). The file a new version replaces is copied to previous.next/ first, to review the change against.
            //    previous/ (the copies the last report was made against) is replaced by previous.next/ only after state.json is
            //    written: a run that fails anywhere before keeps the last run's copies and its report true. A run that stopped after
            //    its download left pending.json: those modules are reviewed now, against the copies it kept in previous.next/ (which
            //    stays then), and are not downloaded again.
            var pending = first ? [] : ReadPending(pendingPath);
            var staging = Path.Combine(home, "previous.next");
            if (pending.Count == 0 && Directory.Exists(staging))
            {
                // The last run succeeded but could not move its copies from previous.next/ to previous/ (state.json names
                // previous.next/; an older oml's state.json does not say, then previous/ is missing): its report is made against
                // them, so the move is finished now instead of deleting them. Otherwise previous.next/ is left by a run that failed
                // before it wrote pending.json, and no report uses it.
                if (LastCopiesIn(statePath, staging, previous)) foreach (var w in FinishMove(statePath, staging, previous)) warnings.Add(w);
                else TryDeleteFolder(staging);
            }
            var hadEntry = Manifest.Read(modules).Modules.Values.Select(e => e?["name"]?.GetValue<string>()).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var before = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in pending)
                if (KeptCopy(Text(p, "before"), staging, previous) is { } kept) { before[Text(p, "module")] = kept; p["before"] = kept; }
            // A module that was new in the run that stopped stays new (pending.json keeps "new": the manifest has it by now). An
            // older pending.json has no flag: its modules count as pulled before (the manifest has them by now), with no copy
            // to compare with when it kept none.
            var isNew = pending.Where(p => Prop(p, "new") is JsonValue v && v.TryGetValue<bool>(out var b) && b).Select(p => Text(p, "module")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var inPending = pending.Select(p => Text(p, "module")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            TerminalProgress.Message(first ? "First run: downloading the environment as the baseline..." : "Downloading what changed since the last run...");
            var pullUnchanged = new List<string>();
            // pending.json is written before each file is replaced (with the modules the stopped run left): a run that dies inside
            // the download (a crash, a file that cannot be written) leaves every module it replaced pending, reviewed by the next
            // run against its copy in previous.next/, never taken as seen.
            var pendingRows = pending.Select(p => (JsonObject)p.DeepClone()).ToList();
            var (pull, pullCode) = PullMany(client, apps, "published", modules, first ? null : r =>
            {
                // A copy kept from the run that stopped is the one to compare with; a module new since the last report has none.
                if (r.OldFull is not null && !before.ContainsKey(r.Name) && !isNew.Contains(r.Name))
                {
                    var copy = Path.Combine(staging, r.OldRel!);
                    CreateFolder(Path.GetDirectoryName(copy)!);
                    File.Copy(r.OldFull, copy, overwrite: true);
                    before[r.Name] = copy;
                }
                var row = Row(("module", r.Name), ("application", r.App), ("version", r.Version), ("file", r.Rel), ("before", before.GetValueOrDefault(r.Name)),
                    ("new", isNew.Contains(r.Name) || (!inPending.Contains(r.Name) && !hadEntry.Contains(r.Name)) ? true : null));
                pendingRows.RemoveAll(p => Text(p, "module").Equals(r.Name, StringComparison.OrdinalIgnoreCase));
                pendingRows.Add(row);
                WriteAtomic(pendingPath, new JsonArray(pendingRows.Select(p => (JsonNode)p.DeepClone()).ToArray()).ToJsonString());
            }, pullUnchanged);
            var downloaded = (Prop(pull, "files") as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            foreach (var d in downloaded)
                if (!inPending.Contains(Text(d, "name")) && !hadEntry.Contains(Text(d, "name"))) isNew.Add(Text(d, "name"));
            var pulled = downloaded.Count;
            var resumed = 0;
            var resumedUnchanged = 0;   // resumed modules this pull also counted as unchanged (not those outside --app or that failed to download)
            foreach (var p in pending)
                if (!downloaded.Any(d => Text(d, "name").Equals(Text(p, "module"), StringComparison.OrdinalIgnoreCase)))
                { if (pullUnchanged.Contains(Text(p, "module"), StringComparer.OrdinalIgnoreCase)) resumedUnchanged++; downloaded.Add(Row(("name", Text(p, "module")), ("application", Text(p, "application")), ("version", Int(Prop(p, "version"))), ("file", Text(p, "file")))); resumed++; }
            if (!first && downloaded.Count > 0)
                WriteAtomic(pendingPath, new JsonArray(downloaded.Select(d => (JsonNode)Row(("module", Text(d, "name")), ("application", Text(d, "application")), ("version", Int(Prop(d, "version"))),
                    ("file", Text(d, "file")), ("before", before.GetValueOrDefault(Text(d, "name"))), ("new", isNew.Contains(Text(d, "name")) ? true : null))).ToArray()).ToJsonString());

            var changed = new JsonArray();
            var newFindings = new JsonArray();
            var broken = new JsonArray();
            var failures = 0;
            if (!first)
            {
                CreateFolder(runFolder);
                runFolderMade = runFolder;
                var step = 0;
                foreach (var d in downloaded)
                {
                    var (name, app, version, rel) = (Text(d, "name"), Text(d, "application"), Int(Prop(d, "version")), Text(d, "file"));
                    TerminalProgress.Message($"  {++step}/{downloaded.Count}: {app}/{name}");
                    var after = Path.Combine(modules, rel);
                    var hasBefore = before.TryGetValue(name, out var beforeFile) && File.Exists(beforeFile);
                    var entry = Row(("module", name), ("application", app), ("version", version), ("change", hasBefore ? "changed" : "new"));
                    // Pulled before, but its copy from then is missing (deleted, or a resumed run that kept none): not a new module.
                    var copyMissing = !hasBefore && !isNew.Contains(name);
                    if (copyMissing) entry["copyBefore"] = "missing";
                    if (known.GetValueOrDefault(name) is { } row)
                    {
                        entry["by"] = Text(row, "UploaderUsername");
                        entry["at"] = Text(row, "UploadDate");
                    }
                    ReviewModule(entry, hasBefore ? beforeFile! : null, after, runFolder, name, newFindings, ref failures);
                    // A module oml cannot read (one OutSystems protects): neither its review nor its references can be read. The
                    // download is kept; the report says so for this module, and the run goes on.
                    if (Text(entry, "notRead").Length == 0 && !listIncomplete) ReferencesOf(entry, hasBefore ? beforeFile : null, after, name, known, broken, ref failures, copyMissing);
                    TakeCoverage(entry, hasBefore, warnings);
                    changed.Add(entry);
                }
                client.Refresh = true;   // who uses a changed module: the server's consumer lists now, not ones oml studio kept
                UsedBy(client, changed, warnings);
            }
            client.Refresh = false;   // the change feed: its fallback (no ListCommits) reads the module list fetched above

            // 3. The change feed: who published what, as the server lists it. From the last run (minus 12 hours, for clock and
            //    time-zone differences between this machine and the environment), else the last 7 days.
            var feedFrom = sinceDate ?? (lastRun is { } last ? last.ToLocalTime().AddHours(-12) : DateTime.Now.Date.AddDays(-7));
            JsonObject? feed = null;
            var feedPartial = false;   // not read, or a part under problems: said in summary and next (watch's exit code stays the analysis')
            try
            {
                TerminalProgress.Message("Reading the change feed...");
                // The server's commits carry no application: the module list fetched in step 1 gives each one's (and --app keeps them).
                var (f, feedCode) = Changes(client, feedFrom.ToString("s", CultureInfo.InvariantCulture), apps is { Length: 1 } ? apps[0] : null, null, appChecked: true,
                    moduleList: environment, moduleListWhole: !listIncomplete);
                feed = f;
                feedPartial = feedCode != 0;
            }
            catch (BridgeError e) when (!e.NotRunning) { warnings.Add($"The change feed was not read: {e.Message}"); feedPartial = true; }
            if (feed is not null)
            {
                feed.Remove("environment");
                feed.Remove("next");
                // Several --app: oml studio changes keeps one application, so the feed is narrowed here to the ones asked for, its
                // changes and its developer operations both (an operation's row names its module: its application is the one the
                // module list of step 1 gives; a module the list does not have is left out, as a change whose application is not
                // known), and says so.
                if (apps is { Length: > 1 })
                {
                    var leftOut = new List<string>();
                    if (Prop(feed, "changes") is JsonArray feedRows)
                    {
                        var keptRows = feedRows.Where(c => apps.Contains(Text(c, "application"), StringComparer.OrdinalIgnoreCase)).Select(c => c!.DeepClone()).ToArray();
                        if (keptRows.Length < feedRows.Count)
                        {
                            feed["changes"] = new JsonArray(keptRows);
                            feed["total"] = keptRows.Length;
                            feed["returned"] = keptRows.Length;
                            leftOut.Add($"{feedRows.Count - keptRows.Length} of other applications, or whose application is not known");
                        }
                    }
                    if (Prop(feed, "operations") is JsonArray opRows)
                    {
                        var keptOps = opRows.Where(x => known.GetValueOrDefault(Text(x, "module")) is { } m && apps.Contains(AppOf(m), StringComparer.OrdinalIgnoreCase)).Select(x => x!.DeepClone()).ToArray();
                        if (keptOps.Length < opRows.Count)
                        {
                            if (keptOps.Length > 0) feed["operations"] = new JsonArray(keptOps);
                            else feed.Remove("operations");
                            var dropped = opRows.Count - keptOps.Length;
                            leftOut.Add($"{dropped} developer operation{(dropped == 1 ? "" : "s")} on modules of other applications (or not in the module list)");
                        }
                    }
                    if (leftOut.Count > 0)
                        feed["applicationsNote"] = $"Only the changes of {string.Join(", ", apps)} (--app): {string.Join(", and ", leftOut)}, {(leftOut.Count == 1 && leftOut[0].StartsWith("1 ", StringComparison.Ordinal) ? "is" : "are")} left out (oml studio changes --since {feedFrom.ToString("s", CultureInfo.InvariantCulture)} lists them all).";
                }
            }

            // 4. The report.
            var failed = (Prop(pull, "failed") as JsonArray)?.Count ?? 0;
            var (_, notReadModules, partsNotRead, coverageLine) = Coverage(changed, listIncomplete, first ? 0 : failed);
            var summary = Row(("changed", first ? null : changed.Count(c => Text(c, "change") == "changed")), ("new", first ? null : changed.Count(c => Text(c, "change") == "new")),
                ("unchanged", Math.Max(0, (Int(Prop(pull, "unchanged")) ?? 0) - resumedUnchanged)), ("downloaded", pulled), ("resumedFromLastRun", resumed > 0 ? resumed : null), ("failedToDownload", failed > 0 ? failed : null),
                ("risks", first ? null : changed.Sum(c => Int(Prop(Prop(c, "summary"), "risks")) ?? 0)),
                ("newFindings", first ? null : newFindings.Count), ("brokenReferences", first ? null : broken.Count), ("analysisFailed", failures > 0 ? failures : null),
                ("notRead", notReadModules > 0 ? notReadModules : null), ("partsNotRead", partsNotRead > 0 ? partsNotRead : null),
                ("feedEntries", Int(Prop(feed, "total"))), ("feedPartial", feedPartial ? true : null));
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
            var json = report.ToJsonString(JsonOutput.EscapedIndented);
            var markdown = WatchMarkdown(report);
            WriteAtomic(reportFile, json);
            WriteAtomic(Path.Combine(runFolder, "report.md"), markdown);
            CreateFolder(root);
            WriteAtomic(Path.Combine(root, WatchLatest), json);
            WriteAtomic(Path.Combine(root, "latest.md"), markdown);
            // "previous": the folder that holds the copies this report was made against (null for the baseline). The next run reads
            // it: previous.next/ named here is moved to previous/ then, never deleted.
            WriteState(statePath, host, runAt, reportFile, first ? null : previous);
            // Now that the run succeeded, previous/ becomes the copies this run replaced (previous.next/), or empty when it replaced
            // none (not before, see step 2). Failing that does not fail a run whose state.json is written: the copies stay in
            // previous.next/, said in warnings, files.previous and state.json. Once moved, each review file of this run names the
            // copy where it now is (oml review wrote previous.next/).
            var late = new List<string>();
            var previousNow = first ? null : previous;
            if (!first)
            {
                var hadStaging = Directory.Exists(staging);
                try
                {
                    if (Directory.Exists(previous)) Directory.Delete(previous, true);
                    if (hadStaging) Directory.Move(staging, previous);
                    else Directory.CreateDirectory(previous);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (Directory.Exists(staging))
                    {
                        previousNow = staging;
                        try { WriteState(statePath, host, runAt, reportFile, staging); }
                        catch (BridgeError) { late.Add($"{statePath} could not be updated to say the copies are in {staging}; the next run finds them there only while {previous} is missing."); }
                    }
                    late.Add($"{previous} could not be replaced ({e.Message}): the copies this run replaced are in {previousNow}."
                        + (previousNow == staging ? $" The next oml watch run moves them to {previous} first." : ""));
                }
                if (hadStaging && previousNow == previous) late.AddRange(RepointReviews(runFolder, staging, previous));
            }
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
                    late.Add($"{pendingPath} could not be deleted (another program holds it). The next oml watch run will review this run's modules again and report their findings again; delete the file first to avoid that.");
                }
            }
            if (late.Count > 0) report["warnings"] = new JsonArray([.. warnings.Select(w => w?.DeepClone()), .. late.Select(w => (JsonNode)JsonValue.Create(w)!)]);

            report["files"] = Row(("report", reportFile), ("markdown", Path.Combine(runFolder, "report.md")), ("latest", Path.Combine(root, WatchLatest)), ("modules", modules),
                ("previous", previousNow), ("state", statePath));
            report["environment"] = host;
            // --since moves only the change feed's start; the downloads are what changed since the last run. A feed with entries next to
            // nothing downloaded says why, so its publishes do not read as missed.
            var feedEntries = Int(Prop(feed, "total")) ?? 0;
            var feedStart = feedFrom.ToString("s", CultureInfo.InvariantCulture);
            var feedLine = feedEntries == 0 || !(changed.Count == 0 || sinceDate is not null) ? ""
                : sinceDate is not null
                ? $" The change feed from {feedStart} (--since) lists {feedEntries} publish{(feedEntries == 1 ? "" : "es")} (see feed): --since moves only where the feed starts; "
                    + "the downloads are the modules whose latest version changed since the last run, so a publish the last run downloaded already is not downloaded or reviewed again."
                : $" The change feed from {feedStart} (the last run minus 12 hours, for clock differences) lists {feedEntries} publish{(feedEntries == 1 ? "" : "es")} (see feed): "
                    + "a publish the last run downloaded already is not downloaded or reviewed again.";
            // Not everything compared (a module oml cannot read, parts a review could not read, rules that failed, a module that
            // failed to download): never "Nothing new to fix" alone, since what was not compared may hold something.
            report["next"] = WatchNext(first, changed.Count, newFindings.Count + broken.Count, failed, coverageLine, feedLine, runFolder, modules)
                + (feedPartial ? " The change feed is partial or was not read (see feed.problems or warnings): oml studio changes --since <date> reads it again." : "");
            report["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1);
            // The saved report gets what the steps after state.json added (their warnings, files with where the copies are, next):
            // the dashboard and a later reader see latest.json, not this output. The first write above stays if this one fails.
            try
            {
                var whole = report.ToJsonString(JsonOutput.EscapedIndented);
                var wholeMarkdown = WatchMarkdown(report);
                WriteAtomic(reportFile, whole);
                WriteAtomic(Path.Combine(runFolder, "report.md"), wholeMarkdown);
                WriteAtomic(Path.Combine(root, WatchLatest), whole);
                WriteAtomic(Path.Combine(root, "latest.md"), wholeMarkdown);
            }
            catch (BridgeError e)
            {
                report["warnings"] = new JsonArray([.. ((Prop(report, "warnings") as JsonArray) ?? []).Select(w => w?.DeepClone()),
                    JsonValue.Create($"The report files were written before the last steps and could not be written again ({e.Message}): the files, next and warnings here are not all in them.")!]);
            }
            TerminalOutput.PrintNode(report);
            return pullCode != 0 || failures > 0 ? 1 : 0;
        }
        catch (Exception) when (RemoveIfEmpty(runFolderMade)) { throw; }   // never true: only removes a run folder left empty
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

    // What a module's review or check did not cover, as report warnings: a module oml cannot read at all (one OutSystems protects:
    // neither its review nor its references were read; the download is kept), and what the review or check itself said it left
    // out (parts it could not read, rules that failed). Whole, one line each.
    internal static void TakeCoverage(JsonObject entry, bool reviewed, JsonArray warnings)
    {
        var (name, app) = (Text(entry, "module"), Text(entry, "application"));
        var label = app.Length > 0 ? $"{name} ({app})" : name;
        if (Text(entry, "notRead") is { Length: > 0 } notRead)
            warnings.Add($"{label} was not {(reviewed ? "reviewed" : "checked")} and its references were not read: {notRead}");
        foreach (var w in ((Prop(entry, "warnings") as JsonArray) ?? []).Select(w => w?.GetValue<string>()).OfType<string>())
            warnings.Add($"{label}, {(reviewed ? "oml review" : "oml check")}: {w}");
    }

    // How much of the changed modules was not compared, and the sentence next adds for it (empty when everything was): a module
    // oml cannot read, a review or check with warnings or unreadable parts, one whose review or check failed (error) or whose
    // references oml inspect could not read (referencesNotRead), and broken references not checked at all (referencesSkipped:
    // the module list was incomplete). Any of these keeps next from saying "Nothing new to fix".
    // A module that changed but failed to download (pull.failed) was not reviewed at all: said too.
    internal static (int Modules, int NotRead, int Parts, string Line) Coverage(JsonArray changed, bool referencesSkipped = false, int failedToDownload = 0)
    {
        var notRead = changed.Count(c => Text(c, "notRead").Length > 0);
        var parts = changed.Sum(c => (Prop(c, "unreadable") as JsonArray)?.Count ?? 0);
        var failed = changed.Count(c => Text(c, "error").Length > 0);
        var referencesFailed = changed.Count(c => Text(c, "error").Length == 0 && Text(c, "referencesNotRead").Length > 0);
        var modules = changed.Count(c => Text(c, "notRead").Length > 0 || Text(c, "error").Length > 0 || Text(c, "referencesNotRead").Length > 0
            || Prop(c, "warnings") is JsonArray { Count: > 0 } || Prop(c, "unreadable") is JsonArray { Count: > 0 });
        var skipped = referencesSkipped && changed.Count > 0;
        var what = new List<string>();
        if (modules > 0)
            what.Add($"{modules} module{(modules == 1 ? "" : "s")} {(modules == 1 ? "has" : "have")} parts oml did not review or check"
                + (notRead > 0 ? $" ({notRead} oml cannot read at all: review {(notRead == 1 ? "it" : "them")} in Service Studio)" : "")
                + (failed > 0 ? $" ({failed} whose {(failed == 1 ? "review or check" : "reviews or checks")} failed: see error in changed)" : "")
                + (referencesFailed > 0 ? $" ({referencesFailed} whose references oml inspect could not read: see referencesNotRead in changed)" : "")
                + (parts > 0 ? $" ({parts} part{(parts == 1 ? "" : "s")} not read, listed under unreadable in changed)" : ""));
        if (skipped) what.Add("broken references were not checked for any module (the module list is incomplete)");
        if (what.Count > 0) what[^1] += "; see warnings";
        if (failedToDownload > 0) what.Add(FailedToDownload(failedToDownload));
        var line = what.Count == 0 ? "" : " Not everything was compared: " + string.Join("; ", what) + ".";
        return (modules, notRead, parts, line);
    }

    static string FailedToDownload(int count) => $"{count} module{(count == 1 ? "" : "s")} that changed could not be downloaded, so "
        + $"{(count == 1 ? "it was" : "they were")} not reviewed (see pull.failed; the next oml watch run tries {(count == 1 ? "it" : "them")} again)";

    // next, all but the change feed's partial note: the first run; nothing changed, or only modules that failed to download; findings
    // to read; or nothing new, "Nothing new to fix" only when everything was compared.
    internal static string WatchNext(bool first, int changed, int found, int failedToDownload, string coverageLine, string feedLine, string runFolder, string modules) =>
        first ? "Run oml watch again whenever you want to see what changed since now."
        : changed == 0 && failedToDownload > 0 ? $"No module was reviewed: {FailedToDownload(failedToDownload)}." + feedLine
        : changed == 0 ? "No module changed since the last run, so nothing was downloaded or reviewed." + feedLine
        : (found > 0 ? $"Read {Path.Combine(runFolder, "report.md")}; a module's own review is in {runFolder}; oml review <previous copy> <new copy> shows it whole, oml describe and oml inspect read the new copy under {modules}." + coverageLine
            : NothingNewLine(coverageLine, runFolder)) + feedLine;

    // next when nothing new was found: "Nothing new to fix" only when everything was compared (Coverage's line is empty).
    internal static string NothingNewLine(string coverageLine, string runFolder) => coverageLine.Length > 0
        ? $"Nothing new found in what was compared, but not everything was.{coverageLine} The full reports are in {runFolder}."
        : $"Nothing new to fix. The full reports are in {runFolder}.";

    // A run that stops between making its report folder and writing the report leaves no empty folder behind (the dashboard and a
    // reader take the newest folder as a run). Returns false, so the exception filter that calls it lets the exception go on.
    static bool RemoveIfEmpty(string? folder)
    {
        try { if (folder is not null && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return false;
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

    static void WriteState(string path, string host, DateTime runAt, string reportFile, string? previousFolder) =>
        WriteAtomic(path, new JsonObject { ["schema"] = 1, ["environment"] = host, ["lastRun"] = runAt.ToString("o"), ["report"] = reportFile, ["previous"] = previousFolder }
            .ToJsonString(JsonOutput.EscapedIndented));

    static JsonObject? ReadStateObject(string path)
    {
        try { return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    static bool SameFullPath(string a, string b)
    {
        try { return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    // Whether previous.next/ holds the copies the last report was made against: state.json names it as "previous" (the run could
    // not move it), or previous/ is missing while state.json names previous/ (the move failed after previous/ was deleted, and
    // state.json could not be rewritten) or does not say (an older oml's state.json).
    static bool LastCopiesIn(string statePath, string staging, string previous)
    {
        if (ReadStateObject(statePath) is not { } state) return false;
        if (state.ContainsKey("previous") && Text(state, "previous") is var named && !(named.Length > 0 && SameFullPath(named, previous)))
            return named.Length > 0 && SameFullPath(named, staging);
        return !Directory.Exists(previous);
    }

    // The copy a pending module is compared with, or null when there is none. A run that stopped after moving previous.next/ to
    // previous/ (before it deleted pending.json) left paths under previous.next/ that are under previous/ now; an older oml kept
    // its copies in previous/. A copy under previous/ is copied into previous.next/ first, since previous/ is replaced by
    // previous.next/ at the end of this run.
    static string? KeptCopy(string path, string staging, string previous)
    {
        if (path.Length == 0) return null;
        var full = path;
        if (!File.Exists(full) && UnderFolder(full, staging)) full = Path.Combine(previous, Path.GetRelativePath(staging, full));
        if (!File.Exists(full)) return null;
        if (!UnderFolder(full, previous)) return full;
        var copy = Path.Combine(staging, Path.GetRelativePath(previous, full));
        try
        {
            CreateFolder(Path.GetDirectoryName(copy)!);
            File.Copy(full, copy, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new BridgeError($"The last run's copy {full} could not be copied to {copy} ({e.Message}). Close the program that holds a file there, then run oml watch again. Nothing was downloaded.");
        }
        return copy;
    }

    static bool UnderFolder(string path, string folder)
    {
        try
        {
            var rel = Path.GetRelativePath(Path.GetFullPath(folder), Path.GetFullPath(path));
            return rel != "." && !rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    // Finishes the move the last run could not make: previous.next/ becomes previous/, state.json and the last report's review
    // files name previous/. A move that fails stops the run before anything is downloaded, the copies kept.
    static List<string> FinishMove(string statePath, string staging, string previous)
    {
        try
        {
            if (Directory.Exists(previous)) Directory.Delete(previous, true);
            Directory.Move(staging, previous);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new BridgeError($"The copies the last report was made against are in {staging}, and moving them to {previous} failed ({e.Message}). "
                + $"Close the program that holds a file there (or move the folder to {previous} yourself), then run oml watch again. Nothing was downloaded.");
        }
        var notes = new List<string> { $"The last run could not move its copies to {previous}; this run moved them there from {staging} before downloading." };
        if (ReadStateObject(statePath) is { } state)
        {
            state["previous"] = previous;
            WriteAtomic(statePath, state.ToJsonString(JsonOutput.EscapedIndented));
            if (Text(state, "report") is { Length: > 0 } report) notes.AddRange(RepointReviews(Path.GetDirectoryName(report), staging, previous));
        }
        return notes;
    }

    // Each review file in a run's folder names the copy it was made against: oml review wrote previous.next/, the copies are in
    // previous/ once moved. Rewritten so every path points at where the file is. What could not be rewritten is said.
    static List<string> RepointReviews(string? folder, string from, string to)
    {
        var problems = new List<string>();
        if (folder is null || !Directory.Exists(folder)) return problems;
        foreach (var file in Directory.EnumerateFiles(folder, "*.review.json"))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(file)) is not { } doc || !Repoint(doc, from, to)) continue;
                WriteAtomic(file, doc.ToJsonString(JsonOutput.EscapedIndented));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or BridgeError)
            { problems.Add($"{file} still names copies under {from}, which are in {to} now: it could not be rewritten ({e.Message}). Read {from} as {to} in it."); }
        }
        return problems;
    }

    // Every string of a JSON tree that names a path under `from` names the same path under `to`; whether anything changed.
    static bool Repoint(JsonNode node, string from, string to)
    {
        string? Moved(string s)
        {
            if (s.Equals(from, StringComparison.OrdinalIgnoreCase)) return to;
            var r = s.Replace(from + '\\', to + '\\', StringComparison.OrdinalIgnoreCase).Replace(from.Replace('\\', '/') + '/', to.Replace('\\', '/') + '/', StringComparison.OrdinalIgnoreCase);
            return r == s ? null : r;
        }
        var changed = false;
        if (node is JsonObject o)
        {
            foreach (var key in o.Select(p => p.Key).ToList())
                if (o[key] is JsonValue v && v.TryGetValue<string>(out var s)) { if (Moved(s) is { } t) { o[key] = t; changed = true; } }
                else if (o[key] is { } child) changed |= Repoint(child, from, to);
        }
        else if (node is JsonArray a)
        {
            for (var i = 0; i < a.Count; i++)
                if (a[i] is JsonValue v && v.TryGetValue<string>(out var s)) { if (Moved(s) is { } t) { a[i] = t; changed = true; } }
                else if (a[i] is { } child) changed |= Repoint(child, from, to);
        }
        return changed;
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
        // Inside the launcher's guard: a module that makes Core throw is that module's error (exit 2 or 4, one JSON error), never
        // the end of the run (an exception used to end it with exit 4, the run folder empty and pending.json left for ever). The
        // guard notes a crash for the usage log; this one is the module's error, so the run that finished is not logged as a crash.
        var crashBefore = UsageLog.CrashType;
        try { return (Program.Guard(() => CoreRunner(args)), output.ToString(), error.ToString()); }
        finally { UsageLog.CrashType = crashBefore; TerminalOutput.InRun = previousRun; Console.SetOut(previousOut); Console.SetError(previousError); }
    }

    static JsonNode? ParseJson(string text)
    {
        try { return text.Trim().Length == 0 ? null : JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }

    // A module that changed is reviewed against the copy it replaced (what changed, rule risks, the findings it introduced); a
    // new one is checked (all its findings are new). The whole answer goes to a file of the run's folder.
    internal static void ReviewModule(JsonObject entry, string? beforeFile, string afterFile, string runFolder, string name, JsonArray newFindings, ref int failures)
    {
        var (code, output, error) = beforeFile is null ? CaptureCore(["check", afterFile]) : CaptureCore(["review", beforeFile, afterFile]);
        var answer = ParseJson(output) as JsonObject;
        if (answer is null || Prop(answer, "error") is not null || code >= 2)
        {
            var message = Text(answer, "error") is { Length: > 0 } e ? e : (error.Trim().Length > 0 ? error.Trim() : $"{(beforeFile is null ? "oml check" : "oml review")} answered nothing oml can read (exit {code}).");
            // A module OutSystems protects (OutSystems Sample Data and others): Service Studio's model does not open it outside
            // Service Studio. Not a failure of the run: skipped with a note, its download kept.
            if (message.Contains("Load is not allowed for this module", StringComparison.OrdinalIgnoreCase))
            {
                entry["notRead"] = $"Service Studio's model does not open this module outside Service Studio (OutSystems protects some of its own modules, such as those of OutSystems Sample Data), so oml cannot review it. "
                    + $"The download is kept: {afterFile}. Review the change in Service Studio.";
                return;
            }
            entry["error"] = message;
            failures++;
            return;
        }
        var file = Path.Combine(runFolder, Safe(name) + (beforeFile is null ? ".check.json" : ".review.json"));
        // A review file names the two copies it compared (oml review does not print them), so oml review can be run again from it.
        // The before copy is in previous.next/ now; RepointReviews makes it previous/ once the run moves it there.
        var saved = answer;
        if (beforeFile is not null)
        {
            saved = new JsonObject { ["before"] = beforeFile, ["after"] = afterFile };
            foreach (var (key, value) in answer) if (key is not ("before" or "after")) saved[key] = value?.DeepClone();
        }
        WriteAtomic(file, saved.ToJsonString(JsonOutput.EscapedIndented));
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
        // What the review or check did not cover, whole: its warnings (parts it could not read, inputs it skipped) and the rules that
        // failed on the module. The parts themselves too: what a "nothing new" does not speak for.
        var notes = new JsonArray();
        foreach (var list in new[] { Prop(answer, "warnings"), Prop(answer, "skipped"), Prop(Prop(answer, "summary"), "skipped") })
            foreach (var w in ((list as JsonArray) ?? []))
                if (w is JsonValue v && v.TryGetValue<string>(out var text) && text.Length > 0) notes.Add(text);
                else if (w is JsonObject o && Text(o, "reason") is { Length: > 0 } reason && !notes.Any(n => n?.GetValue<string>() == reason)) notes.Add(reason);
        if (notes.Count > 0) entry["warnings"] = notes;
        if (Prop(answer, "unreadable") is JsonArray { Count: > 0 } unreadable) entry["unreadable"] = unreadable.DeepClone();
    }

    // System Objects, which every environment has and the module list never shows: oml inspect names it "(System)" (as
    // Core/Specs/ModuleReferences.cs and Core/Specs/SystemActions.cs read it), an older answer "System".
    static bool IsSystemReference(string module) => module.Trim().Trim('(', ')').Trim().Equals("System", StringComparison.OrdinalIgnoreCase);

    // A reference to a module the environment does not have (a producer deleted or renamed): broken. One the copy it replaced
    // did not have, and every one of a new module (no copy before), is marked new.
    // A module pulled before whose copy from then is missing (copyMissing) is no new module: whether it had a reference is not known.
    static void ReferencesOf(JsonObject entry, string? beforeFile, string afterFile, string name, Dictionary<string, JsonNode> known, JsonArray broken, ref int failures, bool copyMissing = false)
    {
        HashSet<string>? Missing(string file)
        {
            var (code, output, _) = CaptureCore(["inspect", file, "--only", "references"]);
            if (code >= 2 || ParseJson(output) is not JsonObject answer || Prop(answer, "references") is not JsonArray references) return null;
            return references.OfType<JsonObject>().Select(r => Text(r, "module")).Where(m => m.Length > 0 && !IsSystemReference(m)
                && !m.Equals(name, StringComparison.OrdinalIgnoreCase) && !known.ContainsKey(m)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        var now = Missing(afterFile);
        if (now is null) { entry["referencesNotRead"] = "oml inspect could not read the references of this module."; failures++; return; }
        var then = beforeFile is null ? null : Missing(beforeFile);
        var thenUnread = beforeFile is not null && then is null;   // the copy it replaced could not be read: whether a reference is new is unknown
        foreach (var producer in now.Order(StringComparer.OrdinalIgnoreCase))
            broken.Add(Row(("module", name), ("application", Text(entry, "application")), ("missingProducer", producer),
                ("new", (beforeFile is null && !copyMissing) || (then is not null && !then.Contains(producer)) ? true : null),
                ("note", thenUnread ? BrokenNote + " oml inspect could not read the copy this version replaced, so whether that copy had this reference too is not known."
                    : copyMissing ? BrokenNote + " The module was pulled before, but the copy from then is missing, so whether it had this reference too is not known."
                    : BrokenNote)));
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
            var result = Page.ResultOf(client.CallUntilDone("watch", "getConsumers", Args(("modules", string.Join(",", names))), "Reading consumers"));
            var byModule = Page.Of(Prop(result, "Modules")).Items.OfType<JsonNode>().ToDictionary(x => Text(x, "Name"), x => x, StringComparer.OrdinalIgnoreCase);
            foreach (var c in changed.OfType<JsonObject>())
                if (byModule.GetValueOrDefault(Text(c, "module")) is { } x && Prop(x, "Consumers") is not null)
                    c["usedBy"] = new JsonArray(Page.Of(Prop(x, "Consumers")).Items.OfType<JsonNode>().Select(u => (JsonNode)Row(("name", Text(u, "Name")), ("application", Text(u, "Application")))).ToArray());
            if (Int(Prop(result, "Unreached")) is { } unreached and > 0) warnings.Add($"{unreached} changed modules were not reached in time for usedBy.");
        }
        catch (BridgeError e) when (!e.NotRunning) { warnings.Add($"usedBy was not read: {e.Message}"); }
    }

    // The report as Markdown, for people and for an agent that reads a file: every part of report.json, whole, as lists.
    internal static string WatchMarkdown(JsonObject report)
    {
        var sb = new StringBuilder();
        var run = Prop(report, "run");
        sb.AppendLine(CultureInfo.InvariantCulture, $"# Environment watch: {Text(run, "environment")}").AppendLine();
        sb.AppendLine($"Run at {Text(run, "at")}" + (Text(run, "previousRun") is { Length: > 0 } p ? $", since the run at {p}." : ".")).AppendLine();
        var about = new List<string>();
        if (Text(run, "user") is { Length: > 0 } user) about.Add($"signed in as {user}");
        if (Text(run, "feedFrom") is { Length: > 0 } feedFrom) about.Add($"change feed from {feedFrom}");
        if (Text(run, "omlVersion") is { Length: > 0 } omlVersion) about.Add($"oml {omlVersion}");
        if (Text(run, "seconds") is { Length: > 0 } seconds) about.Add($"{seconds} s");
        if (about.Count > 0) sb.AppendLine("Run: " + string.Join(", ", about) + ".").AppendLine();
        if (Text(report, "baseline") is { Length: > 0 } baseline) sb.AppendLine(baseline).AppendLine();
        sb.AppendLine("## Summary").AppendLine();
        foreach (var (key, value) in (Prop(report, "summary") as JsonObject) ?? []) sb.AppendLine(CultureInfo.InvariantCulture, $"- {key}: {value}");
        sb.AppendLine();
        var newModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var noCopy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // pulled before, but the copy from then is missing
        if (Prop(report, "changed") is JsonArray { Count: > 0 } changed)
        {
            sb.AppendLine("## What changed").AppendLine().AppendLine("| Module | Application | Version | Change | By | At | New findings | Used by |").AppendLine("|---|---|---|---|---|---|---|---|");
            foreach (var c in changed.OfType<JsonObject>())
                sb.AppendLine(CultureInfo.InvariantCulture, $"| {Cell(Text(c, "module"))} | {Cell(Text(c, "application"))} | {Text(c, "version")} | {Text(c, "change")} | {Cell(Text(c, "by"))} | {Cell(Text(c, "at"))} | {(Text(c, "notRead").Length > 0 ? "not read" : Text(c, "newFindings"))} | {Cell(string.Join(", ", ((Prop(c, "usedBy") as JsonArray) ?? []).Select(u => Text(u, "name") + (Text(u, "application") is { Length: > 0 } a ? $" ({a})" : ""))))} |");
            sb.AppendLine();
            foreach (var c in changed.OfType<JsonObject>())
            {
                if (Text(c, "change") == "new") (Text(c, "copyBefore") == "missing" ? noCopy : newModules).Add(Text(c, "module"));
                sb.AppendLine(CultureInfo.InvariantCulture, $"### {Text(c, "module")}").AppendLine();
                if (Text(c, "review") is { Length: > 0 } review) sb.AppendLine(CultureInfo.InvariantCulture, $"- Review against the copy it replaced: {review}");
                if (Text(c, "check") is { Length: > 0 } check)
                    sb.AppendLine(noCopy.Contains(Text(c, "module")) ? $"- Check (pulled before, but the copy from then is missing, so nothing to compare with): {check}" : $"- Check (a new module): {check}");
                if (Prop(c, "summary") is { } s) sb.AppendLine(CultureInfo.InvariantCulture, $"- Summary: {s.ToJsonString()}");
                if (Text(c, "error") is { Length: > 0 } error) sb.AppendLine(CultureInfo.InvariantCulture, $"- Not analysed: {error}");
                if (Text(c, "notRead") is { Length: > 0 } unreadModule) sb.AppendLine(CultureInfo.InvariantCulture, $"- Not read: {unreadModule}");
                foreach (var w in ((Prop(c, "warnings") as JsonArray) ?? [])) sb.AppendLine(CultureInfo.InvariantCulture, $"- Not covered: {Fields(w)}");
                foreach (var u in ((Prop(c, "unreadable") as JsonArray) ?? [])) sb.AppendLine(CultureInfo.InvariantCulture, $"- Part not read (not compared): {Fields(u)}");
                if (Text(c, "referencesNotRead") is { Length: > 0 } notRead) sb.AppendLine(CultureInfo.InvariantCulture, $"- References not checked: {notRead}");
                foreach (var r in ((Prop(c, "risks") as JsonArray) ?? []).OfType<JsonObject>())
                {
                    var rule = Text(r, "rule") is { Length: > 0 } ruleId ? $"[{ruleId}] " : "";
                    var title = Text(r, "title") is { Length: > 0 } t ? t : Text(r, "element");
                    var detail = Text(r, "text") is { Length: > 0 } text ? text : Text(r, "detail");
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- {(Text(r, "info") == "true" ? "To look at" : "Risk")}: {rule}{title}{(Text(r, "title").Length > 0 && Text(r, "element").Length > 0 ? " (" + Text(r, "element") + ")" : "")}: {detail}");
                }
                sb.AppendLine();
            }
        }
        if (Prop(report, "newFindings") is JsonArray { Count: > 0 } findings)
        {
            sb.AppendLine("## New findings").AppendLine();
            foreach (var f in findings.OfType<JsonObject>())
                sb.AppendLine(CultureInfo.InvariantCulture, $"- [{Text(f, "severity")}] {Text(f, "module")}{(Text(f, "application").Length > 0 ? " (" + Text(f, "application") + ")" : "")}, {Text(f, "rule")}: {Text(f, "title")}{(Text(f, "element").Length > 0 ? " (" + Text(f, "element") + ")" : "")}.{(Text(f, "detail").Length > 0 ? " " + Text(f, "detail") : "")}{(Text(f, "fix").Length > 0 ? " Fix: " + Text(f, "fix") : "")}");
            sb.AppendLine();
        }
        if (Prop(report, "brokenReferences") is JsonArray { Count: > 0 } broken)
        {
            sb.AppendLine("## Broken references").AppendLine();
            foreach (var b in broken.OfType<JsonObject>())
            {
                // A module whose copy from before is missing: its note says whether it had the reference is not known.
                var since = newModules.Contains(Text(b, "module")) ? " (the module itself is new since the last run)"
                    : Text(b, "new") == "true" ? " (new since the copy it replaced)"
                    : Text(b, "note") == BrokenNote ? " (the copy it replaced had it too)" : "";
                sb.AppendLine(CultureInfo.InvariantCulture, $"- {Text(b, "module")}{(Text(b, "application").Length > 0 ? " (" + Text(b, "application") + ")" : "")} references {Text(b, "missingProducer")}{since}. {Text(b, "note")}");
            }
            sb.AppendLine();
        }
        if (Prop(report, "feed") is JsonObject feed)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"## Change feed since {Text(feed, "since")}").AppendLine();
            if (Text(feed, "source") is { Length: > 0 } source) sb.AppendLine(CultureInfo.InvariantCulture, $"Source: {source}.").AppendLine();
            if (Prop(feed, "problems") is JsonArray { Count: > 0 } problems)
            {
                sb.AppendLine("What the server did not answer (so the feed may be partial):").AppendLine();
                foreach (var x in problems) sb.AppendLine(CultureInfo.InvariantCulture, $"- {Fields(x)}");
                sb.AppendLine();
            }
            sb.AppendLine(CultureInfo.InvariantCulture, $"{Text(feed, "total")} entries{(Text(feed, "returned") is { Length: > 0 } returned && returned != Text(feed, "total") ? $", {returned} listed" : "")}.{(Text(feed, "note") is { Length: > 0 } note ? " " + note : "")}{(Text(feed, "applicationNote") is { Length: > 0 } placed ? " " + placed : "")}{(Text(feed, "applicationsNote") is { Length: > 0 } narrowed ? " " + narrowed : "")}").AppendLine();
            foreach (var x in ((Prop(feed, "changes") as JsonArray) ?? []).OfType<JsonObject>())
                sb.AppendLine(CultureInfo.InvariantCulture, $"- {Text(x, "at")} {Text(x, "module")} v{Text(x, "version")} ({(Text(x, "application") is { Length: > 0 } feedApp ? feedApp : "application not known")}) by {Text(x, "by")}{(Text(x, "byName").Length > 0 ? " (" + Text(x, "byName") + ")" : "")}{(Text(x, "comment").Length > 0 ? ": " + Text(x, "comment") : "")}");
            sb.AppendLine();
            if (Prop(feed, "operations") is JsonArray { Count: > 0 } operations)
            {
                sb.AppendLine("Developer operations Service Studio reports since then:").AppendLine();
                foreach (var x in operations) sb.AppendLine(CultureInfo.InvariantCulture, $"- {Fields(x)}");
                sb.AppendLine();
            }
        }
        if (Prop(report, "pull") is JsonObject pull)
        {
            sb.AppendLine("## Download").AppendLine();
            foreach (var (key, value) in pull)
            {
                if (value is JsonArray list)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- {key}:");
                    foreach (var x in list) sb.AppendLine(CultureInfo.InvariantCulture, $"  - {Fields(x)}");
                }
                else sb.AppendLine(CultureInfo.InvariantCulture, $"- {key}: {Fields(value)}");
            }
            sb.AppendLine();
        }
        if (Prop(report, "warnings") is JsonArray { Count: > 0 } warnings)
        {
            sb.AppendLine("## Warnings").AppendLine();
            foreach (var w in warnings) sb.AppendLine(CultureInfo.InvariantCulture, $"- {w}");
            sb.AppendLine();
        }
        if (Prop(report, "files") is JsonObject files)
        {
            sb.AppendLine("## Files").AppendLine();
            foreach (var (key, value) in files) sb.AppendLine(CultureInfo.InvariantCulture, $"- {key}: {Fields(value)}");
            sb.AppendLine();
        }
        if (Text(report, "next") is { Length: > 0 } next) sb.AppendLine("## Next").AppendLine().AppendLine(next);
        return sb.ToString();
    }

    const string BrokenNote = "The environment has no module of this name.";

    // One row of a report list as text, every field of it: an object as "key: value; ...", a value as it is.
    static string Fields(JsonNode? node) => node switch
    {
        JsonObject o => string.Join("; ", o.Select(p => $"{p.Key}: {(p.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : p.Value?.ToJsonString() ?? "null")}")),
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        null => "null",
        _ => node!.ToJsonString(),
    };

    static string Cell(string text) => text.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
}
