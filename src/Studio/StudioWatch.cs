using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Project;
using OmlCli.Shared;
using OmlCli.Shared.Terminal;

namespace OmlCli.Studio;

// `oml watch`: one command a developer runs whenever they want to know what the team changed in the environment. No
// scheduler, no agent, no tokens: it downloads what changed since the last run (oml studio's pull, the same gate:
// commands.studio), reviews each changed module against the copy it replaces (oml review) or checks a new one (oml
// check), lists the references that point at a module the environment no longer has, adds the change feed (oml studio
// changes) and writes the report. Nothing is changed or published, anywhere: it only reads the environment and writes
// files under <project>/.oml/watch/<environment>/ (modules/ the pulled copies, previous/ the copies the last run
// replaced, reports/ one folder per run, state.json when the last run was). The first run is the baseline: it downloads
// and compares nothing.
static partial class StudioBridge
{
    internal const string WatchUsage =
        "oml watch [--dir <project>] [--app <Name>[,<Name>...]] [--since <date>]   (download what changed in the environment since the last run, review each changed module, "
        + "list new findings, broken references and who changed what; --since moves only where the change feed starts (default: the last run), never what is downloaded; "
        + "writes a report under .oml/watch; changes and publishes nothing; the first run is the baseline)";

    // What the dashboard's Environment page reads without running anything: the report of the last run, whatever the
    // environment. The one place that says which project a folder belongs to: the folder with the profile at or above
    // it, else the folder itself (no folder: the current one's). The run writes there and the dashboard reads there, so
    // they cannot disagree.
    internal static string WatchProject(string? dir)
    {
        var full = string.IsNullOrWhiteSpace(dir) ? Environment.CurrentDirectory : Path.GetFullPath(dir.Trim('"'));
        return ProjectConfig.RootOf(full) ?? full;
    }
    internal static string WatchRoot(string? dir) => Path.Combine(WatchProject(dir), ".oml", "watch");
    internal const string WatchLatest = "latest.json";

    // How review, check and inspect run: in this process (Program.RunCore), or in the dashboard's own Core
    // (InProcessCommand.RunWatch).
    internal static Func<string[], int> CoreRunner = Program.RunCore;

    internal static int Watch(string[] args)
    {
        // commands.studio off: refused here too, whichever route called (ProjectConfig.Gate maps watch to it). The gate
        // reads the profile of every project the line names (each --dir, the one watch writes into) and the current
        // folder's: any off refuses (ProjectConfig.GateFolders).
        if (ProjectConfig.Refuse(["watch", .. args]) is { } refused) return refused;
        var clock = Stopwatch.StartNew();
        string? runFolderMade = null;   // the run's report folder once made: removed again when the run stops before writing in it
        try
        {
            string? dir = null, appList = null, since = null;
            for (var i = 0; i < args.Length; i++)
            {
                var option = args[i];
                if (option is not ("--dir" or "--app" or "--since") || i + 1 >= args.Length
                    || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new BridgeError(
                        option is "--dir" or "--app" or "--since" ? $"{option} needs a value. {WatchUsage}"
                            : CliUsage.UnknownOption("watch", option));
                var value = args[++i];
                if (option == "--dir" && dir is null) dir = value;
                else if (option == "--app" && appList is null) appList = value;
                else if (option == "--since" && since is null) since = value;
                else throw new BridgeError($"Repeated option {option}. {WatchUsage}");
            }
            var apps = appList?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (apps is { Length: 0 })
                throw new BridgeError("--app needs at least one application name. " + WatchUsage);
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
            var (modules, previous, reports) =
                (Path.Combine(home, "modules"), Path.Combine(home, "previous"), Path.Combine(home, "reports"));
            CreateFolder(modules);
            CreateFolder(reports);
            var statePath = Path.Combine(home, "state.json");
            // One run at a time per project and environment: a second run would delete previous/ under the first and
            // pull the same modules.
            using var runLock = TakeWatchLock(Path.Combine(home, "watch.lock"));
            var pendingPath = Path.Combine(home, "pending.json");
            var (lastRun, stateWarning) = ReadWatchState(statePath);
            var first = lastRun is null;
            var runAt = DateTime.UtcNow;
            var stamp = runAt.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var runFolder = Path.Combine(reports, stamp);
            var warnings = new JsonArray();
            if (stateWarning is not null) warnings.Add(stateWarning);

            // 1. The environment's modules: who uploaded the latest version of each, and the names a reference may
            // point at.
            var environmentPage = Page.Of(client.Call("watch", "listModules", Args(("details", true))));
            var environment = environmentPage.Items.OfType<JsonNode>().ToArray();
            var listIncomplete = environmentPage.Total is { } listed && listed > environment.Length;
            if (listIncomplete)
                warnings.Add(
                    $"The environment has {environmentPage.Total} modules; oml studio listed {environment.Length}, so broken references are not checked (a module past the list would look missing) and some uploader names are left out.");
            var known =
                environment.Where(m => Text(m, "Name").Length > 0)
                    .GroupBy(m => Text(m, "Name"), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            // --app is checked against this list (as pull checks it, same message) before anything under previous/ is
            // touched: a run that fails keeps the copies the last report tells you to review against.
            if (apps is not null)
            {
                var appNames = environment.Select(AppOf).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                // A list cut short may leave out an application's modules: then the application list decides.
                foreach (var app in apps)
                    if (!appNames.Contains(app, StringComparer.OrdinalIgnoreCase)
                        && !(listIncomplete && FindApp(client, app).Name is not null))
                        throw UnknownApp(
                            appNames,
                            app,
                            c =>
                                $"oml watch --app {AppListWith(apps, app, c)}"
                                + (dir is not null ? $" --dir {Quote(dir)}" : "")
                                + (since is not null ? $" --since {Quote(since)}" : ""));
            }
            // The list was fetched from the server once, just now: the rest of the run reads it from what oml studio
            // keeps (pull's own listing, its application rows, the change feed's fallback) instead of fetching it
            // again. The downloads keep refresh when oml studio has no downloadModules: its one-module download reads
            // the version list from what it keeps unless refreshed.
            client.Refresh = !client.Takes("downloadModules", "modules");

            // 2. Download what changed (oml studio pull's own logic: a module whose latest upload and file are as last
            // time is not
            //    downloaded again). The file a new version replaces is copied to previous.next/ first, to review the
            //    change against. previous/ (the copies the last report was made against) is replaced by previous.next/
            //    only after state.json is written: a run that fails anywhere before keeps the last run's copies and its
            //    report true. A run that stopped after its download left pending.json: those modules are reviewed now,
            //    against the copies it kept in previous.next/ (which stays then), and are not downloaded again.
            var pending = first ? [] : ReadPending(pendingPath);
            var staging = Path.Combine(home, "previous.next");
            if (pending.Count == 0 && Directory.Exists(staging))
            {
                // The last run succeeded but could not move its copies from previous.next/ to previous/ (state.json
                // names previous.next/; an older oml's state.json does not say, then previous/ is missing): its report
                // is made against them, so the move is finished now instead of deleting them. Otherwise previous.next/
                // is left by a run that failed before it wrote pending.json, and no report uses it.
                if (LastCopiesIn(statePath, staging, previous))
                    foreach (var w in FinishMove(statePath, staging, previous)) warnings.Add(w);
                else BestEffort.DeleteFolder(staging);
            }
            var hadEntry =
                Manifest.Read(modules).Modules.Values.Select(e => e?["name"]?.GetValue<string>()).OfType<string>()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var before = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in pending)
                if (KeptCopy(Text(p, "before"), staging, previous) is { } kept)
                {
                    before[Text(p, "module")] = kept;
                    p["before"] = kept;
                }
            // A module that was new in the run that stopped stays new (pending.json keeps "new": the manifest has it by
            // now). An older pending.json has no flag: its modules count as pulled before (the manifest has them by
            // now), with no copy to compare with when it kept none.
            var isNew =
                pending.Where(p => Prop(p, "new") is JsonValue v && v.TryGetValue<bool>(out var b) && b)
                    .Select(p => Text(p, "module")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var inPending = pending.Select(p => Text(p, "module")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            TerminalProgress.Message(
                first ? "First run: downloading the environment as the baseline..."
                    : "Downloading what changed since the last run...");
            var pullUnchanged = new List<string>();
            // pending.json is written before each file is replaced (with the modules the stopped run left): a run that
            // dies inside the download (a crash, a file that cannot be written) leaves every module it replaced
            // pending, reviewed by the next run against its copy in previous.next/, never taken as seen.
            var pendingRows = pending.Select(p => (JsonObject)p.DeepClone()).ToList();
            var (pull, pullCode) = PullMany(client, apps, "published", modules, first ? null : r =>
            {
                // A copy kept from the run that stopped is the one to compare with; a module new since the last report
                // has none.
                if (r.OldFull is not null && !before.ContainsKey(r.Name) && !isNew.Contains(r.Name))
                {
                    var copy = Path.Combine(staging, r.OldRel!);
                    CreateFolder(Path.GetDirectoryName(copy)!);
                    File.Copy(r.OldFull, copy, overwrite: true);
                    before[r.Name] = copy;
                }
                var row =
                    Row(
                        ("module", r.Name),
                        ("application", r.App),
                        ("version", r.Version),
                        ("file", r.Rel),
                        ("before", before.GetValueOrDefault(r.Name)),
                    (
                        "new",
                        isNew.Contains(r.Name) || (!inPending.Contains(r.Name) && !hadEntry.Contains(r.Name)) ? true
                            : null));
                pendingRows.RemoveAll(p => Text(p, "module").Equals(r.Name, StringComparison.OrdinalIgnoreCase));
                pendingRows.Add(row);
                WriteAtomic(
                    pendingPath,
                    new JsonArray(pendingRows.Select(p => (JsonNode)p.DeepClone()).ToArray()).ToJsonString());
            }, pullUnchanged);
            var downloaded = (Prop(pull, "files") as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            foreach (var d in downloaded)
                if (!inPending.Contains(Text(d, "name")) && !hadEntry.Contains(Text(d, "name")))
                    isNew.Add(Text(d, "name"));
            var pulled = downloaded.Count;
            var resumed = 0;
            var resumedUnchanged = 0;   // resumed modules this pull also counted as unchanged (not those outside --app or that failed to download)
            foreach (var p in pending)
                if (!downloaded.Any(d => Text(d, "name").Equals(Text(p, "module"), StringComparison.OrdinalIgnoreCase)))
                {
                    if (pullUnchanged.Contains(Text(p, "module"), StringComparer.OrdinalIgnoreCase)) resumedUnchanged++;
                    downloaded.Add(
                        Row(
                            ("name", Text(p, "module")),
                            ("application", Text(p, "application")),
                            ("version", Int(Prop(p, "version"))),
                            ("file", Text(p, "file"))));
                    resumed++;
                }
            if (!first && downloaded.Count > 0)
                WriteAtomic(
                    pendingPath,
                    new JsonArray(
                        downloaded.Select(
                            d =>
                                (JsonNode)Row(
                                    ("module", Text(d, "name")),
                                    ("application", Text(d, "application")),
                                    ("version", Int(Prop(d, "version"))),
                    ("file", Text(d, "file")), ("before", before.GetValueOrDefault(Text(d, "name"))), (
                        "new", isNew.Contains(Text(d, "name")) ? true : null))).ToArray()).ToJsonString());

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
                    var (name, app, version, rel) =
                        (Text(d, "name"), Text(d, "application"), Int(Prop(d, "version")), Text(d, "file"));
                    TerminalProgress.Message($"  {++step}/{downloaded.Count}: {app}/{name}");
                    var after = Path.Combine(modules, rel);
                    var hasBefore = before.TryGetValue(name, out var beforeFile) && File.Exists(beforeFile);
                    var entry =
                        Row(
                            ("module", name),
                            ("application", app),
                            ("version", version),
                            ("change", hasBefore ? "changed" : "new"));
                    // Pulled before, but its copy from then is missing (deleted, or a resumed run that kept none): not
                    // a new module.
                    var copyMissing = !hasBefore && !isNew.Contains(name);
                    if (copyMissing) entry["copyBefore"] = "missing";
                    if (known.GetValueOrDefault(name) is { } row)
                    {
                        entry["by"] = Text(row, "UploaderUsername");
                        entry["at"] = Text(row, "UploadDate");
                    }
                    ReviewModule(
                        entry, hasBefore ? beforeFile! : null, after, runFolder, name, newFindings, ref failures);
                    // A module oml cannot read (one OutSystems protects): neither its review nor its references can be
                    // read. The download is kept; the report says so for this module, and the run goes on.
                    if (Text(entry, "notRead").Length == 0 && !listIncomplete)
                        ReferencesOf(
                            entry,
                            hasBefore ? beforeFile : null,
                            after,
                            name,
                            known,
                            broken,
                            ref failures,
                            copyMissing);
                    TakeCoverage(entry, hasBefore, warnings);
                    changed.Add(entry);
                }
                client.Refresh = true;   // who uses a changed module: the server's consumer lists now, not ones oml studio kept
                UsedBy(client, changed, warnings);
            }
            client.Refresh = false;   // the change feed: its fallback (no ListCommits) reads the module list fetched above

            // 3. The change feed: who published what, as the server lists it. From the last run (minus 12 hours, for
            // clock and
            //    time-zone differences between this machine and the environment), else the last 7 days.
            var feedFrom =
                sinceDate ?? (lastRun is { } last ? last.ToLocalTime().AddHours(-12) : DateTime.Now.Date.AddDays(-7));
            JsonObject? feed = null;
            var feedPartial = false;   // not read, or a part under problems: said in summary and next (watch's exit code stays the analysis')
            try
            {
                TerminalProgress.Message("Reading the change feed...");
                // The server's commits carry no application: the module list fetched in step 1 gives each one's (and
                // --app keeps them).
                var (f, feedCode) =
                    Changes(
                        client,
                        feedFrom.ToString("s", CultureInfo.InvariantCulture),
                        apps is { Length: 1 } ? apps[0] : null,
                        null,
                        appChecked: true,
                    moduleList: environment, moduleListWhole: !listIncomplete);
                feed = f;
                feedPartial = feedCode != 0;
            }
            catch (BridgeError e) when (!e.NotRunning)
            {
                warnings.Add($"The change feed was not read: {e.Message}");
                feedPartial = true;
            }
            if (feed is not null)
            {
                feed.Remove("environment");
                feed.Remove("next");
                // Several --app: oml studio changes keeps one application, so the feed is narrowed here to the ones
                // asked for, its changes and its developer operations both (an operation's row names its module: its
                // application is the one the module list of step 1 gives; a module the list does not have is left out,
                // as a change whose application is not known), and says so.
                if (apps is { Length: > 1 })
                {
                    var leftOut = new List<string>();
                    if (Prop(feed, "changes") is JsonArray feedRows)
                    {
                        var keptRows =
                            feedRows.Where(c => apps.Contains(Text(c, "application"), StringComparer.OrdinalIgnoreCase))
                                .Select(c => c!.DeepClone()).ToArray();
                        if (keptRows.Length < feedRows.Count)
                        {
                            feed["changes"] = new JsonArray(keptRows);
                            feed["total"] = keptRows.Length;
                            feed["returned"] = keptRows.Length;
                            leftOut.Add(
                                $"{feedRows.Count - keptRows.Length} of other applications, or whose application is not known");
                        }
                    }
                    if (Prop(feed, "operations") is JsonArray opRows)
                    {
                        var keptOps =
                            opRows.Where(
                                x =>
                                    known.GetValueOrDefault(Text(x, "module")) is { } m
                                    && apps.Contains(AppOf(m), StringComparer.OrdinalIgnoreCase))
                                        .Select(x => x!.DeepClone()).ToArray();
                        if (keptOps.Length < opRows.Count)
                        {
                            if (keptOps.Length > 0) feed["operations"] = new JsonArray(keptOps);
                            else feed.Remove("operations");
                            var dropped = opRows.Count - keptOps.Length;
                            leftOut.Add(
                                $"{dropped} developer operation{(dropped == 1 ? "" : "s")} on modules of other applications (or not in the module list)");
                        }
                    }
                    if (leftOut.Count > 0)
                        feed["applicationsNote"] =
                            $"Only the changes of {string.Join(", ", apps)} (--app): {string.Join(", and ", leftOut)}, {(leftOut.Count == 1 && leftOut[0].StartsWith("1 ", StringComparison.Ordinal) ? "is" : "are")} left out (oml studio changes --since {feedFrom.ToString("s", CultureInfo.InvariantCulture)} lists them all).";
                }
            }

            // 4. The report.
            var failed = (Prop(pull, "failed") as JsonArray)?.Count ?? 0;
            var (_, notReadModules, partsNotRead, coverageLine) = Coverage(changed, listIncomplete, first ? 0 : failed);
            var summary =
                Row(
                    ("changed", first ? null : changed.Count(c => Text(c, "change") == "changed")),
                    ("new", first ? null : changed.Count(c => Text(c, "change") == "new")),
                ("unchanged", Math.Max(0, (Int(Prop(pull, "unchanged")) ?? 0) - resumedUnchanged)), (
                    "downloaded",
                    pulled), ("resumedFromLastRun", resumed > 0 ? resumed : null), (
                        "failedToDownload", failed > 0 ? failed : null),
                ("risks", first ? null : changed.Sum(c => Int(Prop(Prop(c, "summary"), "risks")) ?? 0)),
                ("newFindings", first ? null : newFindings.Count), ("brokenReferences", first ? null : broken.Count), (
                    "analysisFailed", failures > 0 ? failures : null),
                ("notRead", notReadModules > 0 ? notReadModules : null), (
                    "partsNotRead", partsNotRead > 0 ? partsNotRead : null),
                ("feedEntries", Int(Prop(feed, "total"))), ("feedPartial", feedPartial ? true : null));
            var report = new JsonObject
            {
                ["schema"] = 1,
                ["run"] =
                    Row(
                        ("at", runAt.ToString("o")),
                        ("environment", host),
                        ("user", status.User),
                        ("previousRun", lastRun?.ToString("o")),
                        ("baseline", first ? true : null),
                    ("feedFrom", feedFrom.ToString("s", CultureInfo.InvariantCulture)), ("omlVersion", OmlVersion), (
                        "seconds", Math.Round(clock.Elapsed.TotalSeconds, 1))),
                ["summary"] = summary,
            };
            if (first)
                report["baseline"] =
                    $"First run for {host}: {downloaded.Count} modules downloaded as the baseline. Nothing is compared yet; the next run reviews each module that changed after this one.";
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
            // "previous": the folder that holds the copies this report was made against (null for the baseline). The
            // next run reads it: previous.next/ named here is moved to previous/ then, never deleted.
            WriteState(statePath, host, runAt, reportFile, first ? null : previous);
            // Now that the run succeeded, previous/ becomes the copies this run replaced (previous.next/), or empty
            // when it replaced none (not before, see step 2). Failing that does not fail a run whose state.json is
            // written: the copies stay in previous.next/, said in warnings, files.previous and state.json. Once moved,
            // each review file of this run names the copy where it now is (oml review wrote previous.next/).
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
                        catch (BridgeError)
                        {
                            late.Add(
                                $"{statePath} could not be updated to say the copies are in {staging}; the next run finds them there only while {previous} is missing.");
                        }
                    }
                    late.Add(
                        $"{previous} could not be replaced ({e.Message}): the copies this run replaced are in {previousNow}."
                        + (previousNow == staging ? $" The next oml watch run moves them to {previous} first." : ""));
                }
                if (hadStaging && previousNow == previous) late.AddRange(RepointReviews(runFolder, staging, previous));
            }
            // Deleted after state.json on purpose: a run that stops in between reviews its modules again, never skips
            // them. A sharing violation (a scanner holding the file) is retried briefly.
            var pendingLeft = false;
            for (var tries = 0; tries < 5; tries++)
            {
                try { File.Delete(pendingPath); pendingLeft = false; break; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    pendingLeft = true;
                    Thread.Sleep(100);
                }
            }
            if (pendingLeft)
            {
                // Still locked: empty it instead, so the next run does not review these modules a second time. If that
                // fails too, say so.
                try { WriteAtomic(pendingPath, "[]"); }
                catch (BridgeError)
                {
                    late.Add(
                        $"{pendingPath} could not be deleted (another program holds it). The next oml watch run will review this run's modules again and report their findings again; delete the file first to avoid that.");
                }
            }
            if (late.Count > 0)
                report["warnings"] =
                    new JsonArray(
                        [.. warnings.Select(w => w?.DeepClone()), .. late.Select(w => (JsonNode)JsonValue.Create(w)!)]);

            report["files"] =
                Row(
                    ("report", reportFile),
                    ("markdown", Path.Combine(runFolder, "report.md")),
                    ("latest", Path.Combine(root, WatchLatest)),
                    ("modules", modules),
                ("previous", previousNow), ("state", statePath));
            report["environment"] = host;
            // --since moves only the change feed's start; the downloads are what changed since the last run. A feed
            // with entries next to nothing downloaded says why, so its publishes do not read as missed.
            var feedEntries = Int(Prop(feed, "total")) ?? 0;
            var feedStart = feedFrom.ToString("s", CultureInfo.InvariantCulture);
            var feedLine = feedEntries == 0 || !(changed.Count == 0 || sinceDate is not null) ? ""
                : sinceDate is not null
                ? $" The change feed from {feedStart} (--since) lists {feedEntries} publish{(feedEntries == 1 ? "" : "es")} (see feed): --since moves only where the feed starts; "
                    + "the downloads are the modules whose latest version changed since the last run, so a publish the last run downloaded already is not downloaded or reviewed again."
                : $" The change feed from {feedStart} (the last run minus 12 hours, for clock differences) lists {feedEntries} publish{(feedEntries == 1 ? "" : "es")} (see feed): "
                    + "a publish the last run downloaded already is not downloaded or reviewed again.";
            // Not everything compared (a module oml cannot read, parts a review could not read, rules that failed, a
            // module that failed to download): never "Nothing new to fix" alone, since what was not compared may hold
            // something.
            report["next"] =
                WatchNext(
                    first,
                    changed.Count,
                    newFindings.Count + broken.Count,
                    failed,
                    coverageLine,
                    feedLine,
                    runFolder,
                    modules)
                + (feedPartial
                    ? " The change feed is partial or was not read (see feed.problems or warnings): oml studio changes --since <date> reads it again." : "");
            report["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1);
            // The saved report gets what the steps after state.json added (their warnings, files with where the copies
            // are, next): the dashboard and a later reader see latest.json, not this output. The first write above
            // stays if this one fails.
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
                report["warnings"] =
                    new JsonArray([.. ((Prop(report, "warnings") as JsonArray) ?? []).Select(w => w?.DeepClone()),
                    JsonValue.Create(
                        $"The report files were written before the last steps and could not be written again ({e.Message}): the files, next and warnings here are not all in them.")!]);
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
            TerminalOutput.PrintNode(
                new JsonObject
                {
                    ["error"] =
                        $"The answer on the oml studio port is not MCP JSON oml can read. Check the port in config.json in {Client.HomeFolder()}: oml studio."
                });
            return 2;
        }
    }

    // What a module's review or check did not cover, as report warnings: a module oml cannot read at all (one
    // OutSystems protects: neither its review nor its references were read; the download is kept), and what the review
    // or check itself said it left out (parts it could not read, rules that failed). Whole, one line each.
    internal static void TakeCoverage(JsonObject entry, bool reviewed, JsonArray warnings)
    {
        var (name, app) = (Text(entry, "module"), Text(entry, "application"));
        var label = app.Length > 0 ? $"{name} ({app})" : name;
        if (Text(entry, "notRead") is { Length: > 0 } notRead)
            warnings.Add(
                $"{label} was not {(reviewed ? "reviewed" : "checked")} and its references were not read: {notRead}");
        foreach (var w in ((Prop(entry, "warnings") as JsonArray) ?? []).Select(w => w?.GetValue<string>())
            .OfType<string>())
            warnings.Add($"{label}, {(reviewed ? "oml review" : "oml check")}: {w}");
    }

    // How much of the changed modules was not compared, and the sentence next adds for it (empty when everything was):
    // a module oml cannot read, a review or check with warnings or unreadable parts, one whose review or check failed
    // (error) or whose references oml inspect could not read (referencesNotRead), and broken references not checked at
    // all (referencesSkipped: the module list was incomplete). Any of these keeps next from saying "Nothing new to
    // fix". A module that changed but failed to download (pull.failed) was not reviewed at all: said too.
    internal static (int Modules, int NotRead, int Parts, string Line) Coverage(
        JsonArray changed, bool referencesSkipped = false, int failedToDownload = 0)
    {
        var notRead = changed.Count(c => Text(c, "notRead").Length > 0);
        var parts = changed.Sum(c => (Prop(c, "unreadable") as JsonArray)?.Count ?? 0);
        var failed = changed.Count(c => Text(c, "error").Length > 0);
        var referencesFailed =
            changed.Count(c => Text(c, "error").Length == 0 && Text(c, "referencesNotRead").Length > 0);
        var modules =
            changed.Count(
                c =>
                    Text(c, "notRead").Length > 0 || Text(c, "error").Length > 0
                    || Text(c, "referencesNotRead").Length > 0
            || Prop(c, "warnings") is JsonArray { Count: > 0 } || Prop(c, "unreadable") is JsonArray { Count: > 0 });
        var skipped = referencesSkipped && changed.Count > 0;
        var what = new List<string>();
        if (modules > 0)
            what.Add(
                $"{modules} module{(modules == 1 ? "" : "s")} {(modules == 1 ? "has" : "have")} parts oml did not review or check"
                + (notRead > 0
                    ? $" ({notRead} oml cannot read at all: review {(notRead == 1 ? "it" : "them")} in Service Studio)"
                    : "")
                + (failed > 0
                    ? $" ({failed} whose {(failed == 1 ? "review or check" : "reviews or checks")} failed: see error in changed)" : "")
                + (referencesFailed > 0
                    ? $" ({referencesFailed} whose references oml inspect could not read: see referencesNotRead in changed)" : "")
                + (parts > 0 ? $" ({parts} part{(parts == 1 ? "" : "s")} not read, listed under unreadable in changed)"
                    : ""));
        if (skipped) what.Add("broken references were not checked for any module (the module list is incomplete)");
        if (what.Count > 0) what[^1] += "; see warnings";
        if (failedToDownload > 0) what.Add(FailedToDownload(failedToDownload));
        var line = what.Count == 0 ? "" : " Not everything was compared: " + string.Join("; ", what) + ".";
        return (modules, notRead, parts, line);
    }

    static string FailedToDownload(int count) =>
        $"{count} module{(count == 1 ? "" : "s")} that changed could not be downloaded, so "
        + $"{(count == 1 ? "it was" : "they were")} not reviewed (see pull.failed; the next oml watch run tries {(count == 1 ? "it" : "them")} again)";

    // next, all but the change feed's partial note: the first run; nothing changed, or only modules that failed to
    // download; findings to read; or nothing new, "Nothing new to fix" only when everything was compared.
    internal static string WatchNext(
        bool first,
        int changed,
        int found,
        int failedToDownload,
        string coverageLine,
        string feedLine,
        string runFolder,
        string modules) =>
        first ? "Run oml watch again whenever you want to see what changed since now."
        : changed == 0 && failedToDownload > 0
            ? $"No module was reviewed: {FailedToDownload(failedToDownload)}." + feedLine
        : changed == 0 ? "No module changed since the last run, so nothing was downloaded or reviewed." + feedLine
        : (found > 0
            ? $"Read {Path.Combine(runFolder, "report.md")}; a module's own review is in {runFolder}; oml review <previous copy> <new copy> shows it whole, oml describe and oml inspect read the new copy under {modules}." + coverageLine
            : NothingNewLine(coverageLine, runFolder)) + feedLine;

    // next when nothing new was found: "Nothing new to fix" only when everything was compared (Coverage's line is
    // empty).
    internal static string NothingNewLine(string coverageLine, string runFolder) => coverageLine.Length > 0
        ? $"Nothing new found in what was compared, but not everything was.{coverageLine} The full reports are in {runFolder}."
        : $"Nothing new to fix. The full reports are in {runFolder}.";
}
