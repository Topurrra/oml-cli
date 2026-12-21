using System.Text.Json.Nodes;
using OmlCli.Shared;
using OmlCli.Shared.Terminal;
using OmlCli.Shared.Studio;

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
    // another application moves to that folder; local edits are protected unless confirmed published and backed up.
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
        var nothingToPull = new JsonArray();   // what oml studio says has no OML (a module never published, or an extension with an older oml studio): no problem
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
                var rel = manifest.FolderOf(app) + "/" + Safe(name) + (IsExtension(m) ? ".xif" : ".oml");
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

            // Extensions have no OML: they come out of their application's package (step 4), not through
            // downloadModules.
            var extensions = needs.Where(w => w.Rel.EndsWith(".xif", StringComparison.OrdinalIgnoreCase)).ToList();
            needs.RemoveAll(extensions.Contains);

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
                        // Exact matches need no replacement, including interrupted pulls.
                        if (Sha256(w.Target) == file.Sha256)
                        {
                            File.Delete(file.Path);
                            manifest.Modules[w.Key] = NewEntry(w, file, wanted);
                            adopted.Add(Row(("name", w.Name), ("application", w.App), ("file", w.Rel)));
                            unchanged++;
                            unchangedNames?.Add(w.Name);
                        }
                        else if (entry is not null && w.OldRel is not null && SamePath(w.OldRel, w.Rel)
                            && PublishedFile.CanRefresh(w.Target, w.Name, entry["pulledAt"]?.GetValue<string>(),
                                Int(entry["version"]), file.Version, file.Published, wanted))
                        {
                            beforeReplace?.Invoke(new Replacing(w.Name, w.App, file.Version, w.Rel, w.OldRel, w.Target));
                            var backup = w.Target + "." + Guid.NewGuid().ToString("N") + ".bak";
                            File.Replace(file.Path, w.Target, backup);
                            manifest.Modules[w.Key] = NewEntry(w, file, wanted);
                            downloaded.Add(Row(("name", w.Name), ("application", w.App), ("version", file.Version),
                                ("file", w.Rel), ("backup", Path.GetRelativePath(folder, backup))));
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

            // 4. Extensions: one application package (.oap) per application, the .xif files taken out of it.
            if (extensions.Count > 0)
            {
                if (!client.Takes("downloadApplication", "application"))
                    foreach (var w in extensions)
                        nothingToPull.Add(
                            Row(
                                ("name", w.Name),
                                ("application", w.App),
                                (
                                    "reason",
                                    "An extension: the oml studio in Service Studio is older and cannot download it. Restart Service Studio with oml studio start.")));
                else
                {
                    CreateFolder(staging);
                    foreach (var group in extensions.GroupBy(w => w.App, StringComparer.OrdinalIgnoreCase))
                        unchanged += PullExtensions(
                            client,
                            group.Key,
                            group.ToList(),
                            staging,
                            folder,
                            manifest,
                            downloaded,
                            moved,
                            adopted,
                            skipped,
                            failed,
                            unchangedNames);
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
        foreach (var row in nothingToPull) skipped.Add(row!.DeepClone());   // a module never published (or an extension on an older oml studio): no problem
        if (skipped.Count > 0) o["skipped"] = skipped;
        if (failed.Count > 0) o["failed"] = failed;
        if (gone.Length > 0) o["notListed"] = new JsonArray(gone);   // in the manifest, no longer in the environment's list: left as it is
        if (warnings.Count > 0) o["warnings"] = warnings;
        o["manifest"] = Path.Combine(folder, ManifestName);
        o["next"] =
            $"oml map build <project> --in \"{folder}\" (then oml map overview), or oml check --in and oml architecture --in that folder";
        return (o, problems > 0 ? 1 : 0);
    }
}
