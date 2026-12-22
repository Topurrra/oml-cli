using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Shared;
using OmlCli.Shared.Terminal;

namespace OmlCli.Studio;

static partial class StudioBridge
{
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

    // The downloaded version may differ from the latest upload when pulling published modules.
    internal static JsonObject PullConflict(string name, string file, JsonObject? entry, int? remoteVersion, string localHash)
    {
        if (entry?["file"]?.GetValue<string>() is not { } tracked || !SamePath(tracked, file)
            || entry["sha256"]?.GetValue<string>() is not { Length: > 0 } baselineHash || baselineHash == localHash)
            return Row(("name", name), ("file", file),
                ("reason", "The file exists and oml did not pull it. Use another --out folder."));

        var baselineVersion = Int(entry["version"]);
        var both = baselineVersion.HasValue && remoteVersion.HasValue && baselineVersion != remoteVersion;
        return Row(("name", name), ("file", file),
            ("reason", both ? "Local and remote changes detected" : "Local changes detected"),
            ("baselineVersion", baselineVersion), ("remoteVersion", remoteVersion), ("locallyModified", true));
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
#if !OML_READONLY
        if (entry["bytes"] is JsonValue b && b.TryGetValue<long>(out var bytes) && entry["mtimeTicks"] is JsonValue t
            && t.TryGetValue<long>(out var mtime)
            && bytes == info.Length && mtime == ticks) return true;
#endif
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
            // Pull already read a fresh module list. Only ownership flags are needed here.
            var args = Args();
            if (client.Takes("listApplications", "includeModules")) args["includeModules"] = false;
            foreach (var x in Page.Of(client.Call("pull", "listApplications", args)).Items.OfType<JsonNode>())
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
        OperatingSystem.IsMacOS() ? a == b : string.Equals(a.Replace('\\', '/'), b.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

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
        Client client, List<Wanted> needs, string version, string staging, string snapshot)
    {
        var got = new Dictionary<Wanted, (Downloaded?, string?, string?)>();
        TerminalProgress.Message(
            $"Downloading {needs.Count} module{(needs.Count == 1 ? "" : "s")} (four at a time)...");
        var args = Args(("modules", string.Join(",", needs.Select(w => w.Name))), ("version", version),
            ("outputDir", staging.Replace('\\', '/')), ("changedOnly", false), ("workers", 4));
        if (snapshot.Length > 0 && client.Takes("downloadModules", "moduleSnapshot"))
            args["moduleSnapshot"] = snapshot;
        var result = Page.ResultOf(client.CallUntilDone("pull", "downloadModules", args, "Downloading"));
        var rows =
            Page.Of(Prop(result, "Modules")).Items.Where(r => r is not null)
                .GroupBy(r => Text(r, "Name"), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(staging)) + Path.DirectorySeparatorChar;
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
            if (!full.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) || !File.Exists(full))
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

    // The extensions of one application, out of its package: downloadApplication saves <App>.oap in staging, and each
    // <Extension>.xif inside it goes to the file pull named for it. Only those entries are read, by file name, and
    // written to oml's own path: an entry's path inside the zip is never used as a path on disk (no zip-slip).
    static int PullExtensions(
        Client client,
        string app,
        List<Wanted> extensions,
        string staging,
        string folder,
        Manifest manifest,
        JsonArray downloaded,
        JsonArray moved,
        JsonArray adopted,
        JsonArray skipped,
        JsonArray failed,
        List<string>? unchangedNames)
    {
        string oap;
        try
        {
            var result = Page.ResultOf(
                client.Call(
                    "pull",
                    "downloadApplication",
                    Args(("application", app), ("outputDir", staging.Replace('\\', '/')))));
            oap = Path.GetFullPath(Text(result, "Path"));
            if (!SamePath(Path.GetDirectoryName(oap)!, Path.GetFullPath(staging)) || !File.Exists(oap))
                throw new BridgeError(
                    $"oml studio saved {app}'s package to {oap}, not to the folder oml gave it ({staging}).");
            if (Text(result, "Sha256") is { Length: > 0 } said
                && !said.Equals(Sha256(oap), StringComparison.OrdinalIgnoreCase))
            {
                BestEffort.DeleteFile(oap);
                throw new BridgeError(
                    $"The package oml studio saved for {app} does not match its own SHA-256. Nothing was kept; try again.");
            }
        }
        catch (BridgeError e) when (e.MissingTool is null && !e.NotRunning)
        {
            foreach (var w in extensions) failed.Add(Row(("name", w.Name), ("reason", e.Message)));
            return 0;
        }

        var unchangedAdded = 0;
        using var zip = ZipFile.OpenRead(oap);
        foreach (var w in extensions)
        {
            var zipEntry = zip.Entries.FirstOrDefault(
                e => e.Name.Equals(w.Name + ".xif", StringComparison.OrdinalIgnoreCase));
            if (zipEntry is null)
            {
                failed.Add(Row(("name", w.Name), ("reason", $"{app}'s package has no {w.Name}.xif.")));
                continue;
            }
            var part = w.Target + ".part";
            try
            {
                CreateFolder(Path.GetDirectoryName(w.Target)!);
                zipEntry.ExtractToFile(part, overwrite: true);
                var sha = Sha256(part);
                if (w.Adopt)
                {
                    if (Sha256(w.Target) == sha)
                    {
                        BestEffort.DeleteFile(part);
                        var info = new FileInfo(w.Target);
                        manifest.Modules[w.Key] = NewExtensionEntry(w, info, sha);
                        adopted.Add(Row(("name", w.Name), ("application", w.App), ("file", w.Rel)));
                        unchangedAdded++;
                        unchangedNames?.Add(w.Name);
                    }
                    else
                    {
                        BestEffort.DeleteFile(part);
                        skipped.Add(
                            Row(
                                ("name", w.Name),
                                ("file", w.Rel),
                                (
                                    "reason",
                                    "The file exists and oml did not pull it (or it changed since). Delete it, or use another --out folder.")));
                    }
                    continue;
                }
                if (w.Ours && w.OldRel is not null && File.Exists(Path.Combine(folder, w.OldRel))
                    && Sha256(Path.Combine(folder, w.OldRel)) != w.Entry!["sha256"]?.GetValue<string>())
                {
                    BestEffort.DeleteFile(part);
                    skipped.Add(
                        Row(
                            ("name", w.Name),
                            ("file", w.OldRel),
                            (
                                "reason",
                                "The file exists and oml did not pull it (or it changed since). Delete it, or use another --out folder.")));
                    continue;
                }
                File.Move(part, w.Target, overwrite: w.Ours && SamePath(w.OldRel!, w.Rel));
                if (w.Ours && !SamePath(w.OldRel!, w.Rel))
                {
                    File.Delete(Path.Combine(folder, w.OldRel!));
                    DeleteIfEmpty(Path.GetDirectoryName(Path.Combine(folder, w.OldRel!))!, folder);
                    moved.Add(Row(("name", w.Name), ("from", w.OldRel), ("to", w.Rel), ("application", w.App)));
                }
                var targetInfo = new FileInfo(w.Target);
                manifest.Modules[w.Key] = NewExtensionEntry(w, targetInfo, sha);
                downloaded.Add(Row(("name", w.Name), ("application", w.App), ("file", w.Rel)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                BestEffort.DeleteFile(part);
                failed.Add(Row(("name", w.Name), ("reason", $"Could not put the file in place: {e.Message}")));
            }
        }
        return unchangedAdded;
    }

    static JsonObject NewExtensionEntry(Wanted w, FileInfo info, string sha)
    {
        var entry = new JsonObject
        {
            ["name"] = w.Name,
            ["key"] = w.Key,
            ["application"] = w.App,
            ["file"] = w.Rel,
            ["kind"] = "Extension",
            ["mode"] = "published",
            ["latestSeen"] = w.Latest,
            ["bytes"] = info.Length,
            ["sha256"] = sha,
            ["pulledAt"] = DateTime.UtcNow.ToString("o"),
            ["mtimeTicks"] = info.LastWriteTimeUtc.Ticks,
        };
        if (w.Protected) entry["protected"] = true;
        return entry;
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
