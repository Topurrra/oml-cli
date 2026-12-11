using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Shared;
using OmlCli.Shared.Terminal;

namespace OmlCli.Studio;

static partial class StudioBridge
{
    // pull <Module> --out <file.oml>: one version (default published) into a new file; an existing file is refused.
    static (JsonObject, int) PullOne(Client client, string module, string? version, string outArg)
    {
        var outFile = Path.GetFullPath(outArg);
        if (!outFile.EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
            throw new BridgeError("--out must be an .oml file (pull --app or --all takes a folder).");
        if (File.Exists(outFile) || Directory.Exists(outFile))
            throw new BridgeError(
                $"Output already exists: {outFile}. Use another --out path, or delete that file first.");
        var wanted = VersionArg(version, allowNumber: true);
        var folder = Path.GetDirectoryName(outFile)!;
        var staging = Path.Combine(folder, ".oml-studio-download-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            CreateFolder(folder);
            CreateFolder(staging);
            TerminalProgress.Message($"Downloading {module}...");
            var got = Download(client, module, wanted, staging);
            File.Move(got.Path, outFile);
            var o = new JsonObject
            {
                ["module"] = got.Module ?? module,
                ["version"] = got.Version,
                ["published"] = got.Published,
                ["uploadedBy"] = got.UploadedBy,
                ["file"] = outFile,
                ["bytes"] = new FileInfo(outFile).Length,
                ["sha256"] = got.Sha256,
                ["next"] = $"oml inspect --header \"{outFile}\"",
                ["publish"] = PublishNote(got.Module ?? module),
            };
            // A module of an OutSystems application: pulled because it was named, for reading only (PlatformApps).
            if (PlatformApps.ModuleApplication(null, got.Module ?? module) is { } app)
            {
                o["application"] = app;
                o["protected"] = true;
                o["note"] = PlatformApps.Refusal(got.Module ?? module, app);
            }
            return (o, 0);
        }
        finally { BestEffort.DeleteFolder(staging); }
    }

    // pull --app A[,B] | --all --out <folder>: every module into <folder>/<App>/<Module>.oml, the manifest and the
    // applications file. A module whose version and file did not change is not downloaded again; a module that moved to
    // another application moves to that folder; a file oml did not write (or that changed since) is never overwritten.
    // What PullMany is about to put in place, told to beforeReplace before the file is moved there: OldRel and OldFull
    // name the file it replaces (the module's last version, pulled by oml), null when there is none.
    sealed record Replacing(string Name, string App, int? Version, string Rel, string? OldRel, string? OldFull);

    static (JsonObject, int) PullMany(
        Client client,
        string[]? apps,
        string version,
        string outArg,
        Action<Replacing>? beforeReplace = null,
        List<string>? unchangedNames = null,
        string[]? prefixes = null)
    {
        var folder = Path.GetFullPath(outArg);
        if (File.Exists(folder) || folder.EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
            throw new BridgeError(
                "With --app or --all, --out is a folder: each module goes to <folder>/<App>/<Module>.oml.");
        var wanted = VersionArg(version, allowNumber: false);
        if (apps is { Length: 0 }) throw new BridgeError("--app needs at least one application name. " + Usage);
        var listing = client.Call("pull", "listModules", Args(("details", true)));
        var page = Page.Of(listing);
        var all = page.Items.OfType<JsonNode>().ToArray();
        var warnings = new JsonArray();
        if (page.Total is { } total && total > all.Length)
            warnings.Add(
                $"The environment has {total} modules; oml studio returned {all.Length}, so the rest were not pulled.");
        JsonNode[] selected;
        var appRows = AppRows(client);
        var prefixSkipped = 0;   // applications project.prefix left out of --all (platform applications not counted: --all leaves them out anyway)
        if (apps is null && prefixes is not null)
        {
            selected = all.Where(m => HasPrefix(AppOf(m), prefixes)).ToArray();
            var others =
                all.Where(m => !HasPrefix(AppOf(m), prefixes) && ProtectedApp(m, appRows) is null).Select(AppOf)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            prefixSkipped = others.Length;
            if (!selected.Any(m => ProtectedApp(m, appRows) is null))
            {
                var shown =
                    string.Join(", ", others.Take(5)) + (others.Length > 5 ? $" and {others.Length - 5} more" : "");
                var fix =
                    $"oml config set project.prefix <prefix> (the current one is {string.Join(",", prefixes)}), or oml studio pull --all --no-prefix --out {Quote(outArg)} to pull every application";
                return (new JsonObject
                {
                    ["error"] =
                        $"No application starts with the project prefix {string.Join(",", prefixes)}. Applications: {(shown.Length > 0 ? shown : "none")}. Fix: {fix}.",
                    ["next"] =
                        $"oml config set project.prefix <prefix>; or oml studio pull --all --no-prefix --out {Quote(outArg)}",
                }, 1);
            }
        }
        else if (apps is null) selected = all;
        else
        {
            var names = all.Select(AppOf).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            // A list cut short (the warning above says so) may leave out an application's modules: the application list
            // decides.
            var cut = page.Total > all.Length;
            foreach (var app in apps)
                if (!names.Contains(app, StringComparer.OrdinalIgnoreCase)
                    && !(cut && FindApp(client, app).Name is not null))
                    throw UnknownApp(
                        names,
                        app,
                        c =>
                            $"oml studio pull --app {AppListWith(apps, app, c)}{(version != "published" ? $" --version {Quote(version)}" : "")} --out {Quote(outArg)}");
            selected = all.Where(m => apps.Contains(AppOf(m), StringComparer.OrdinalIgnoreCase)).ToArray();
        }
        // OutSystems applications (PlatformApps): --all leaves them out; --app names them, so they are pulled (read
        // only) and marked protected in the manifest and the applications file.
        var protectedApp = selected.ToDictionary(m => m, m => ProtectedApp(m, appRows));
        var protectedSkips = new JsonArray();
        if (apps is null)
            foreach (var group in selected.Where(m => protectedApp[m] is not null)
                .GroupBy(AppOf, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                protectedSkips.Add(Row(("application", group.Key), ("modules", group.Count()),
                    (
                        "reason",
                        $"An OutSystems application: oml never changes it, and pull --all leaves it out. To read it, name it: oml studio pull --app {Quote(group.Key)} --out <folder>.")));
        var mine = selected.Where(m => apps is not null || protectedApp[m] is null)
            .OrderBy(AppOf, StringComparer.OrdinalIgnoreCase)
                .ThenBy(m => Text(m, "Name"), StringComparer.OrdinalIgnoreCase).ToArray();
        CreateFolder(folder);
        var manifest = Manifest.Read(folder);
        var host = Page.HostOf(listing) ?? "";
        if (manifest.Host is { Length: > 0 } old && host.Length > 0
            && !old.Equals(host, StringComparison.OrdinalIgnoreCase) && manifest.Modules.Count > 0)
            throw new BridgeError(
                $"{folder} holds modules pulled from {old}; Service Studio is signed in to {host}. Use another --out folder.");
        manifest.Host = host;
        var staging = Path.Combine(folder, ".oml-studio-download");
        var (downloaded, moved, skipped, failed) = (new JsonArray(), new JsonArray(), new JsonArray(), new JsonArray());
        var adopted = new JsonArray();   // files in the way with the bytes oml would have pulled: recorded in the manifest, nothing replaced
        var nothingToPull = new JsonArray();   // what oml studio says has no OML (an extension, no published version): no problem
        var unchanged = 0;
        try
        {
            // 1. What each module needs: nothing (same latest upload, the file as pulled), skipped (a file oml did not
            //    write is in the way), or a download.
            var needs = new List<Wanted>();
            foreach (var m in mine)
            {
                var (name, key, app, latest) = (Text(m, "Name"), Text(m, "Key"), AppOf(m), Int(Prop(m, "Version")));
                if (key.Length == 0) key = "name:" + name;   // an answer without details: the name stands in for the key
                var rel = manifest.FolderOf(app) + "/" + Safe(name) + ".oml";
                var target = Path.Combine(folder, rel);
                var entry = manifest.Modules.GetValueOrDefault(key);
                var oldRel = entry?["file"]?.GetValue<string>();
                var ours = oldRel is not null && IsPulledFile(Path.Combine(folder, oldRel), entry!);
                var isProtected = protectedApp[m] is not null;
                if (entry is not null) { if (isProtected) entry["protected"] = true; else entry.Remove("protected"); }
                // Same mode, same latest upload as last time, and the file is still the one pulled: nothing to
                // download.
                if (ours && entry!["mode"]?.GetValue<string>() == wanted && latest is not null
                    && Int(entry["latestSeen"]) == latest)
                {
                    if (MoveIfNeeded(folder, oldRel!, rel, name, app, moved, skipped))
                    {
                        entry["file"] = rel;
                        entry["application"] = app;
                    }
                    unchanged++;
                    unchangedNames?.Add(name);
                    continue;
                }
                if ((File.Exists(target) || Directory.Exists(target)) && !(ours && SamePath(oldRel!, rel)))
                {
                    // A file oml may have moved into place in an earlier run that stopped before the manifest recorded
                    // it: it is downloaded to staging, and adopted if the bytes are the same (step 3); else skipped
                    // there, as here.
                    if (File.Exists(target) && !ours)
                    {
                        needs.Add(
                            new Wanted(
                                name, key, app, latest, rel, target, entry, oldRel, ours, isProtected, Adopt: true));
                        continue;
                    }
                    skipped.Add(
                        Row(
                            ("name", name),
                            ("file", rel),
                            (
                                "reason",
                                "The file exists and oml did not pull it (or it changed since). Delete it, or use another --out folder.")));
                    continue;
                }
                needs.Add(new Wanted(name, key, app, latest, rel, target, entry, oldRel, ours, isProtected));
            }

            // 2. The downloads: one downloadModules call (several at once inside Service Studio), or one call per
            // module
            //    from an oml studio without it.
            var got = new Dictionary<Wanted, (Downloaded? File, string? Failed, string? Nothing)>();
            if (needs.Count > 0)
            {
                CreateFolder(staging);
                if (client.Takes("downloadModules", "modules")) got = DownloadMany(client, needs, wanted, staging);
                else
                {
                    var step = 0;
                    foreach (var w in needs)
                    {
                        TerminalProgress.Message($"  {++step}/{needs.Count}: {w.App}/{w.Name}");
                        try { got[w] = (Download(client, w.Name, wanted, staging), null, null); }
                        catch (BridgeError e) when (e.MissingTool is null && !e.NotRunning)
                        {
                            got[w] = (null, e.Message, null);
                        }
                    }
                }
            }

            // 3. Each file into place: unchanged (same version and bytes), moved, or the new version. The manifest is
            // written at
            //    most every 2 seconds here and once after the loop (94 full rewrites in a few seconds made the replace
            //    collide with antivirus and file watchers); a write that fails here is kept for the final write, never
            //    aborts the pull. A crash loses at most 2 seconds of records; the files are adopted by the next pull
            //    (same bytes).
            var sinceWrite = System.Diagnostics.Stopwatch.StartNew();
            foreach (var w in needs)
            {
                var (file, why, nothing) = got.GetValueOrDefault(w);
                try
                {
                    if (nothing is not null)
                    {
                        nothingToPull.Add(Row(("name", w.Name), ("application", w.App), ("reason", nothing)));
                        continue;
                    }
                    if (file is null)
                    {
                        failed.Add(
                            Row(
                                ("name", w.Name),
                                ("reason", why ?? "oml studio did not download it (no answer for this module).")));
                        continue;
                    }
                    var entry = w.Entry;
                    if (w.Adopt)
                    {
                        // A file is in the way and the manifest does not have it. The same bytes as the download: it is
                        // the file an earlier pull put there, so it is recorded. Other bytes: it may be the user's
                        // edit, it is never replaced.
                        if (Sha256(w.Target) == file.Sha256)
                        {
                            File.Delete(file.Path);
                            manifest.Modules[w.Key] = NewEntry(w, file, wanted);
                            adopted.Add(Row(("name", w.Name), ("application", w.App), ("file", w.Rel)));
                            unchanged++;
                            unchangedNames?.Add(w.Name);
                        }
                        else
                            skipped.Add(
                                Row(
                                    ("name", w.Name),
                                    ("file", w.Rel),
                                    (
                                        "reason",
                                        "The file exists and oml did not pull it (or it changed since). Delete it, or use another --out folder.")));
                        continue;
                    }
                    if (w.Ours && Int(entry!["version"]) == file.Version
                        && entry["sha256"]?.GetValue<string>() == file.Sha256)
                    {
                        File.Delete(file.Path);
                        if (MoveIfNeeded(folder, w.OldRel!, w.Rel, w.Name, w.App, moved, skipped))
                        {
                            entry["file"] = w.Rel;
                            entry["application"] = w.App;
                        }
                        entry["latestSeen"] = w.Latest;
                        if (file.VersionId is { } vid) entry["versionId"] = vid;
                        unchanged++;
                        unchangedNames?.Add(w.Name);
                        continue;
                    }
                    // The metadata fast path trusted the stored hash to decide "nothing to download"; replacing or
                    // deleting the file is where a wrong guess would cost the user's edit (same size, time put back),
                    // so the file is read here, once.
                    if (w.Ours && w.OldRel is not null && File.Exists(Path.Combine(folder, w.OldRel))
                        && Sha256(Path.Combine(folder, w.OldRel)) != entry!["sha256"]?.GetValue<string>())
                    {
                        skipped.Add(
                            Row(
                                ("name", w.Name),
                                ("file", w.OldRel),
                                (
                                    "reason",
                                    "The file exists and oml did not pull it (or it changed since). Delete it, or use another --out folder.")));
                        continue;
                    }
                    CreateFolder(Path.GetDirectoryName(w.Target)!);
                    // oml watch keeps the file this one replaces (the module's last version), to review the change
                    // against, and records the module as pending before anything is replaced.
                    var replaces = w.Ours && w.OldRel is not null && File.Exists(Path.Combine(folder, w.OldRel));
                    beforeReplace?.Invoke(
                        new Replacing(
                            w.Name,
                            w.App,
                            file.Version,
                            w.Rel,
                            replaces ? w.OldRel : null,
                            replaces ? Path.Combine(folder, w.OldRel!) : null));
                    File.Move(file.Path, w.Target, overwrite: w.Ours && SamePath(w.OldRel!, w.Rel));
                    if (w.Ours && !SamePath(w.OldRel!, w.Rel))
                    {
                        File.Delete(Path.Combine(folder, w.OldRel!));
                        DeleteIfEmpty(Path.GetDirectoryName(Path.Combine(folder, w.OldRel!))!, folder);
                        moved.Add(Row(("name", w.Name), ("from", w.OldRel), ("to", w.Rel), ("application", w.App)));
                    }
                    manifest.Modules[w.Key] = NewEntry(w, file, wanted);
                    downloaded.Add(
                        Row(("name", w.Name), ("application", w.App), ("version", file.Version), ("file", w.Rel)));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    failed.Add(Row(("name", w.Name), ("reason", $"Could not put the file in place: {e.Message}")));
                }
                finally
                {
                    if (sinceWrite.ElapsedMilliseconds >= 2000)
                    {
                        try { manifest.Write(folder); }
                        catch (BridgeError) { }   // the final write tries again and reports
                        sinceWrite.Restart();
                    }
                }
            }
        }
        finally { BestEffort.DeleteFolder(staging); }
        string? manifestProblem = null;
        try
        {
            manifest.Write(folder);
            // The file an older oml left behind a failed write (the exact old name only).
            BestEffort.DeleteFile(Path.Combine(folder, ManifestName + ".tmp"));
        }
        catch (BridgeError e) { manifestProblem = e.Message; }
        WriteApplications(folder, manifest);   // derived from the manifest; a failure here still stops the command (oml watch relies on it)
        // Listed: also the protected modules --all left out, so a file an earlier --app pulled is not "notListed".
        var listed =
            new HashSet<string>(
                selected.Select(m => Text(m, "Key") is { Length: > 0 } k ? k : "name:" + Text(m, "Name")));
        // A prefix pull is like an --app list of the matching applications: modules of other applications are not
        // "notListed".
        var gone =
            manifest.Modules.Where(
                p =>
                    !listed.Contains(p.Key)
                    && (apps is null ? prefixes is null
                    || HasPrefix(p.Value?["application"]?.GetValue<string>() ?? "", prefixes)
                    : apps.Contains(
                        p.Value?["application"]?.GetValue<string>() ?? "", StringComparer.OrdinalIgnoreCase)))
            .Select(p => (JsonNode)(p.Value?["file"]?.GetValue<string>() ?? p.Key)).ToArray();
        var o = new JsonObject
        {
            ["environment"] = host,
            ["folder"] = folder,
            ["version"] = wanted,
            ["modules"] = mine.Length,
            ["applications"] =
                new JsonArray(
                    mine.GroupBy(AppOf, StringComparer.OrdinalIgnoreCase)
                        .Select(g => (JsonNode)Row(("name", g.Key), ("folder", manifest.FolderOf(g.Key)),
                ("protected", g.Any(m => protectedApp[m] is not null) ? true : null))).ToArray()),
            ["downloaded"] = downloaded.Count,
            ["unchanged"] = unchanged,
        };
        if (apps is null && prefixes is not null)
        {
            o["prefix"] = string.Join(",", prefixes);
            if (prefixSkipped > 0)
            {
                o["applicationsSkippedByPrefix"] = prefixSkipped;
                o["note"] =
                    $"project.prefix is {string.Join(",", prefixes)}: {prefixSkipped} application{(prefixSkipped == 1 ? "" : "s")} that do{(prefixSkipped == 1 ? "es" : "")} not start with it {(prefixSkipped == 1 ? "was" : "were")} left out. --all --no-prefix pulls every application";
            }
        }
        if (downloaded.Count > 0) o["files"] = downloaded;
        if (moved.Count > 0) o["moved"] = moved;
        if (adopted.Count > 0) o["adopted"] = adopted;
        var problems = skipped.Count + failed.Count + (manifestProblem is null ? 0 : 1);
        if (manifestProblem is not null)
        {
            o["manifestProblem"] = manifestProblem;
            o["note"] =
                (o["note"] is { } prefixNote ? prefixNote.GetValue<string>() + ". " : "")
                + "The pulled files are in place. The manifest is not written; run the same pull again after the fix: it continues where it stopped (files with the pulled bytes are adopted).";
        }   // the protected applications --all leaves out are no problem (exit 0)
        foreach (var row in protectedSkips) skipped.Add(row!.DeepClone());
        foreach (var row in nothingToPull) skipped.Add(row!.DeepClone());   // an extension or a module never published: no OML to pull, no problem
        if (skipped.Count > 0) o["skipped"] = skipped;
        if (failed.Count > 0) o["failed"] = failed;
        if (gone.Length > 0) o["notListed"] = new JsonArray(gone);   // in the manifest, no longer in the environment's list: left as it is
        if (warnings.Count > 0) o["warnings"] = warnings;
        o["manifest"] = Path.Combine(folder, ManifestName);
        o["next"] =
            $"oml map build <project> --in \"{folder}\" (then oml map overview), or oml check --in and oml architecture --in that folder";
        return (o, problems > 0 ? 1 : 0);
    }

    static JsonObject NewEntry(Wanted w, Downloaded file, string wanted)
    {
        var info = new FileInfo(w.Target);
        var entry = new JsonObject
        {
            ["name"] = w.Name,
            ["key"] = w.Key,
            ["application"] = w.App,
            ["file"] = w.Rel,
            ["mode"] = wanted,
            ["version"] = file.Version,
            ["versionId"] = file.VersionId,
            ["latestSeen"] = w.Latest,
            ["published"] = file.Published,
            ["bytes"] = info.Length,
            ["sha256"] = file.Sha256,
            ["pulledAt"] = DateTime.UtcNow.ToString("o"),
            ["mtimeTicks"] = info.LastWriteTimeUtc.Ticks,
        };
        if (w.Protected) entry["protected"] = true;
        return entry;
    }

    // Is the file on disk the one the manifest entry describes? When the entry has the file's size and modified time
    // (UTC ticks) and both still match, the stored SHA-256 stands and the file is not read; otherwise it is hashed. An
    // entry without them (written by an older oml) is hashed once, and gains them when it matches.
    static bool IsPulledFile(string path, JsonObject entry)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return false;
        var stored = entry["sha256"]?.GetValue<string>();
        if (stored is null) return false;
        var ticks = info.LastWriteTimeUtc.Ticks;
        if (entry["bytes"] is JsonValue b && b.TryGetValue<long>(out var bytes) && entry["mtimeTicks"] is JsonValue t
            && t.TryGetValue<long>(out var mtime)
            && bytes == info.Length && mtime == ticks) return true;
        if (Sha256(path) != stored) return false;
        entry["bytes"] = info.Length;
        entry["mtimeTicks"] = ticks;
        return true;
    }

    // The application rows by key and by name, for the StudioFlags oml studio puts on them (PlatformApps.Flagged);
    // empty when oml studio lacks listApplications or refuses it (the module rows and oml's list still decide).
    static Dictionary<string, JsonNode> AppRows(Client client)
    {
        var rows = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var x in Page.Of(client.Call("pull", "listApplications", Args())).Items.OfType<JsonNode>())
            {
                if (Text(x, "Key") is { Length: > 0 } key) rows.TryAdd("key:" + key, x);
                if (Text(x, "Name") is { Length: > 0 } name) rows.TryAdd("name:" + name, x);
            }
        }
        catch (BridgeError e) when (!e.NotRunning) { }   // no application rows: nothing is protected by them
        return rows;
    }

    // The protected application of a module row (null: oml may change it): its application by key, flags or (no key)
    // name, else the module by key or (no key) name. Independent Modules never.
    static string? ProtectedApp(JsonNode m, Dictionary<string, JsonNode> appRows)
    {
        var (appKey, appName, key) = (Text(m, "ApplicationKey"), Text(m, "ApplicationName"), Text(m, "Key"));
        if (appKey == PlatformApps.IndependentModulesKey || appKey.Length == 0
            && appName == PlatformApps.IndependentModules) return null;
        var appRow = appRows.GetValueOrDefault("key:" + appKey) ?? appRows.GetValueOrDefault("name:" + appName);
        return PlatformApps.Application(appKey.Length > 0 ? appKey : null, appName.Length > 0 ? appName : null, appRow)
            ?? (PlatformApps.Flagged(m) ? AppOf(m) : null)
            ?? PlatformApps.ModuleApplication(key.Length > 0 ? key : null, Text(m, "Name"));
    }

    // An unchanged module whose application changed: its file moves to the new application's folder.
    static bool MoveIfNeeded(
        string folder, string oldRel, string rel, string name, string app, JsonArray moved, JsonArray skipped)
    {
        if (SamePath(oldRel, rel)) return false;
        var target = Path.Combine(folder, rel);
        if (File.Exists(target) || Directory.Exists(target))
        {
            skipped.Add(
                Row(
                    ("name", name),
                    ("file", rel),
                    (
                        "reason",
                        $"The module moved to {app}, but {rel} exists and oml did not pull it; {oldRel} stays. Delete {rel}, or use another --out folder.")));
            return false;
        }
        CreateFolder(Path.GetDirectoryName(target)!);
        File.Move(Path.Combine(folder, oldRel), target);
        DeleteIfEmpty(Path.GetDirectoryName(Path.Combine(folder, oldRel))!, folder);
        moved.Add(Row(("name", name), ("from", oldRel), ("to", rel), ("application", app)));
        return true;
    }

    static bool SamePath(string a, string b) =>
        string.Equals(a.Replace('\\', '/'), b.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    static void DeleteIfEmpty(string dir, string root)
    {
        try
        {
            if (!SamePath(Path.GetFullPath(dir), Path.GetFullPath(root)) && Directory.Exists(dir)
                && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // an empty folder left behind is harmless
    }

    static void WriteApplications(string folder, Manifest manifest)
    {
        var (files, marks) = (new JsonObject(), new JsonObject());
        foreach (var e in manifest.Modules.Values.OfType<JsonObject>()
            .OrderBy(e => e["file"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
            if (e["file"]?.GetValue<string>() is { } file)
            {
                files[file] = e["application"]?.GetValue<string>() ?? NoApplication;
                if (e["protected"]?.GetValueKind() == JsonValueKind.True) marks[file] = true;
            }
        var doc = new JsonObject
        {
            ["schema"] = 1,
            ["about"] =
                "The application of each .oml file here, by its path; written by oml studio pull, read by oml map build, architecture and check.",
            ["files"] = files
        };
        // The modules of OutSystems applications: oml never changes them (apply in place, install, tidy, publish
        // refuse).
        if (marks.Count > 0) doc["protected"] = marks;
        WriteAtomic(Path.Combine(folder, ApplicationsName), doc.ToJsonString(JsonOutput.EscapedIndented));
    }

    static string AppOf(JsonNode? m) => Text(m, "ApplicationName") is { Length: > 0 } a ? a : NoApplication;

    // "published", "latest" or (for one module) a version number.
    static string VersionArg(string? version, bool allowNumber)
    {
        if (version is null) return "published";
        var v = version.ToLowerInvariant();
        if (v is "published" or "latest") return v;
        if (allowNumber && int.TryParse(version, out var n) && n > 0) return n.ToString(CultureInfo.InvariantCulture);
        throw new BridgeError(allowNumber
            ? "--version takes a version number (oml studio versions <Module> lists them), published or latest."
            : "--version with --app or --all takes published or latest; a version number is for one module (pull <Module> --version N).");
    }

    sealed record Downloaded(
        string Path,
        string? Module,
        int? Version,
        bool? Published,
        string? UploadedBy,
        string Sha256,
        int? VersionId = null);

    // A module pull --app or --all downloads: where it goes, and what the manifest had of it.
    sealed record Wanted(
        string Name,
        string Key,
        string App,
        int? Latest,
        string Rel,
        string Target,
        JsonObject? Entry,
        string? OldRel,
        bool Ours,
        bool Protected,
        bool Adopt = false);

    // downloadModules for every module that needs it, into the staging folder (oml studio's own layout there: a
    // subfolder per application; its manifest in staging goes with the folder, so the folder the user sees has one
    // manifest, oml's). Each module by name (module names are unique in an environment). A file must be under staging
    // and match its SHA-256.
    static Dictionary<Wanted, (Downloaded? File, string? Failed, string? Nothing)> DownloadMany(
        Client client, List<Wanted> needs, string version, string staging)
    {
        var got = new Dictionary<Wanted, (Downloaded?, string?, string?)>();
        TerminalProgress.Message(
            $"Downloading {needs.Count} module{(needs.Count == 1 ? "" : "s")} (four at a time)...");
        var result =
            Page.ResultOf(
                client.CallUntilDone(
                    "pull",
                    "downloadModules",
                    Args(("modules", string.Join(",", needs.Select(w => w.Name))), ("version", version),
            ("outputDir", staging.Replace('\\', '/')), ("changedOnly", false), ("workers", 4)), "Downloading"));
        var rows =
            Page.Of(Prop(result, "Modules")).Items.Where(r => r is not null)
                .GroupBy(r => Text(r, "Name"), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var root = Path.GetFullPath(staging).TrimEnd('\\') + "\\";
        foreach (var w in needs)
        {
            if (!rows.TryGetValue(w.Name, out var row))
            {
                got[w] = (null, "oml studio did not reach it in time: run the pull again.", null);
                continue;
            }
            var status = Text(row, "Status");
            if (status == "skipped") { got[w] = (null, null, Text(row, "Reason")); continue; }
            if (status != "downloaded")
            {
                got[w] =
                    (
                        null,
                        Text(row, "Reason") is { Length: > 0 } r ? r : $"oml studio answered {status} for it.",
                        null);
                continue;
            }
            var full = Path.GetFullPath(Text(row, "Path"));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            {
                got[w] =
                    (null, $"oml studio saved {w.Name} to {full}, not under the folder oml gave it ({staging}).", null);
                continue;
            }
            var sha = Sha256(full);
            if (!sha.Equals(Text(row, "Sha256"), StringComparison.OrdinalIgnoreCase) || new FileInfo(full).Length == 0)
            {
                File.Delete(full);
                got[w] =
                    (
                        null,
                        $"The file oml studio saved for {w.Name} does not match its own SHA-256. Nothing was kept; try again.",
                        null);
                continue;
            }
            got[w] =
                (
                    new Downloaded(
                        full,
                        w.Name,
                        Int(Prop(row, "Version")),
                        Prop(row, "IsPublishedVersion") is JsonValue p && p.TryGetValue<bool>(out var b) ? b : null,
                        null,
                        sha,
                        Int(Prop(row, "VersionId"))),
                    null,
                    null);
        }
        return got;
    }

    // downloadModule into the staging folder (oml studio names the file); the file it names must be there, in that
    // folder.
    static Downloaded Download(Client client, string module, string version, string staging)
    {
        var result =
            Page.ResultOf(
                client.Call(
                    "pull",
                    "downloadModule",
                    Args(("module", module), ("version", version), ("outputDir", staging.Replace('\\', '/'))),
            next: $"oml studio versions {Quote(module)}"));
        var path = Text(result, "Path");
        if (path.Length == 0) throw new BridgeError($"oml studio's downloadModule answer for {module} names no Path.");
        var full = Path.GetFullPath(path);
        if (!SamePath(Path.GetDirectoryName(full)!, Path.GetFullPath(staging)) || !File.Exists(full))
            throw new BridgeError($"oml studio saved {module} to {full}, not to the folder oml gave it ({staging}).");
        if (new FileInfo(full).Length == 0)
        {
            File.Delete(full);
            throw new BridgeError($"oml studio saved an empty file for {module}. Nothing was kept.");
        }
        var sha = Sha256(full);
        if (Text(result, "Sha256") is { Length: > 0 } said && !said.Equals(sha, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(full);
            throw new BridgeError(
                $"The file oml studio saved for {module} does not match its own SHA-256. Nothing was kept; try again.");
        }
        return new Downloaded(
            full,
            Text(result, "Module") is { Length: > 0 } n ? n : null,
            Int(Prop(result, "Version")),
            Prop(result, "IsPublishedVersion") is JsonValue p && p.TryGetValue<bool>(out var b) ? b
                : null, Text(result, "UploadedBy") is { Length: > 0 } u ? u
                : null, sha, Int(Prop(result, "VersionId")));
    }

    // retry: the same command on the closest name, as next (deps and api give it too); none, or nothing close: the
    // application list.
    static BridgeError UnknownApp(string[] names, string app, Func<string, string>? retry = null)
    {
        var close = Closest(app, names);
        return new BridgeError($"No application '{app}' in this environment (names match in any case). "
            + (close.Length > 0 ? $"Closest: {string.Join(", ", close)}."
                : $"Applications: {string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase))}."))
        { Next = close.Length > 0 && retry is not null ? retry(close[0]) : "oml studio apps" };
    }

    // An --app list with one name replaced by the closest one, for a next that runs the command again.
    static string AppListWith(string[] apps, string wrong, string right) =>
        Quote(string.Join(",", apps.Select(a => a.Equals(wrong, StringComparison.Ordinal) ? right : a)));
}
