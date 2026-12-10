using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace ServiceStudioBridge;

/// <summary>
/// Downloads many modules in one call: one application's, several applications', or the whole
/// environment's, into a folder with a subfolder per application. The manifest in that folder is
/// oml's own (oml-studio.json, the one oml studio pull keeps): module key, version, file, hash, so
/// the next call fetches only what changed. A file the manifest doesn't list, or that changed since
/// it was downloaded, is never overwritten. Several modules download at once, as Service Studio's
/// own Find Usages in all Modules does (four at a time).
///
/// A run that outlasts the call budget goes on in the background and returns a job id, as
/// getElementConsumers' usage search does: call again with job to collect it.
/// </summary>
internal static partial class Studio
{
    // Service Studio downloads four consumers at a time for Find Usages in all Modules.
    private const int DownloadWorkers = 4;
    private const int MaxDownloadWorkers = 8;
    private const int DownloadTimeoutSeconds = 1800;
    private const string ManifestName = "oml-studio.json";
    private const string NoApplication = "(no application)";

    /// <summary>One module's place in the manifest: what was downloaded, and where it is. Extra: the fields oml adds (latestSeen, protected), kept as they are.</summary>
    private sealed class ManifestEntry
    {
        public string Name { get; set; } = string.Empty;
        public string Application { get; set; } = string.Empty;
        public string Mode { get; set; } = string.Empty;
        public int Version { get; set; }
        public int VersionId { get; set; }
        public int? LatestSeen { get; set; }
        public string File { get; set; } = string.Empty;
        public long Bytes { get; set; }
        public string Sha256 { get; set; } = string.Empty;
        public bool Published { get; set; }
        public DateTime PulledAt { get; set; }
        public JsonObject Extra { get; set; } = new();
    }

    /// <summary>oml-studio.json: the environment, the folder of each application, and the modules by key.</summary>
    private sealed class Manifest
    {
        public string? Host { get; set; }
        public Dictionary<string, string> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, ManifestEntry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The application's folder, as oml studio pull names it: the one the manifest has, else its safe name; when
        /// another application has that folder already, the safe name and a short hash of the real name.
        /// </summary>
        public string FolderOf(string application)
        {
            lock (Folders)
            {
                if (Folders.TryGetValue(application, out var known))
                {
                    return known;
                }

                var safe = Safe(application);
                if (Folders.Values.Contains(safe, StringComparer.OrdinalIgnoreCase))
                {
                    safe += "~" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(application))).ToLowerInvariant()[..8];
                }

                Folders[application] = safe;
                return safe;
            }
        }
    }

    private sealed class DownloadJob(string folder, string manifestPath, string version, Connection connection, int total)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
        public string Folder { get; } = folder;
        public string ManifestPath { get; } = manifestPath;
        public string Version { get; } = version;
        public Connection Connection { get; } = connection;
        public int Total { get; } = total;
        public DateTime Started { get; } = DateTime.UtcNow;
        public int Done;
        public volatile bool Waiting = true;
        public DateTime? Finished;
        public Task<Func<int?, object>>? Work;
        public ConcurrentQueue<Dictionary<string, object?>> Rows { get; } = new();
    }

    private static readonly ConcurrentDictionary<string, DownloadJob> downloadJobs = new();
    private static readonly SemaphoreSlim downloadSlot = new(1, 1);
    private static readonly object manifestGate = new();

    public static object DownloadModules(string? host, string? applications, string? modules, bool all, string? version, string? outputDir,
        bool changedOnly, bool refresh, int? workers, string? job, int? limit)
    {
        var started = DateTime.UtcNow;
        foreach (var old in downloadJobs.Values.Where(j => j.Finished < started.AddMinutes(-JobRetentionMinutes)))
        {
            downloadJobs.TryRemove(old.Id, out _);
        }

        if (!string.IsNullOrWhiteSpace(job))
        {
            var running = downloadJobs.GetValueOrDefault(job.Trim())
                ?? throw new BridgeException($"No download job {job}: it finished over {JobRetentionMinutes} minutes ago, or Service Studio restarted since. "
                    + "Call downloadModules again with the applications or modules to download.");
            return CollectDownload(running, CallBudgetSeconds, limit);
        }

        var folder = outputDir ?? Paths.Downloads;
        if (!Path.IsPathFullyQualified(folder))
        {
            throw new ArgumentException("outputDir must be an absolute path.");
        }

        var choice = string.IsNullOrWhiteSpace(version) ? "published" : version.Trim().ToLowerInvariant();
        if (choice is not ("published" or "latest"))
        {
            throw new ArgumentException("version must be \"published\" or \"latest\" for several modules; downloadModule takes a version number for one.");
        }

        if (applications == null && modules == null && !all)
        {
            throw new ArgumentException("Pass applications (comma-separated names), modules (comma-separated names or keys), or all: true for the whole environment.");
        }

        var connection = Pick(host);
        var list = Modules(connection, refresh);
        var selected = SelectModules(connection, list, applications, modules, all);
        var degree = Math.Clamp(workers ?? DownloadWorkers, 1, MaxDownloadWorkers);
        var manifestPath = Path.Combine(folder, ManifestName);
        var manifest = ReadManifest(manifestPath);
        if (manifest.Host is { Length: > 0 } other && connection.Host is { Length: > 0 } signedIn && !manifest.Entries.IsEmpty
            && !string.Equals(other, signedIn, StringComparison.OrdinalIgnoreCase))
        {
            throw new BridgeException($"{folder} holds modules downloaded from {other}; Service Studio is signed in to {signedIn}. Pass another outputDir.");
        }

        manifest.Host = connection.Host;

        var work = new DownloadJob(folder, manifestPath, choice, connection, selected.Count);
        work.Work = Task.Run(() =>
        {
            downloadSlot.Wait();
            try
            {
                work.Waiting = false;
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(DownloadTimeoutSeconds));
                try
                {
                    Parallel.ForEach(selected, new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = cancel.Token }, module =>
                    {
                        work.Rows.Enqueue(DownloadOne(connection, module, choice, folder, manifest, manifestPath, changedOnly));
                        Interlocked.Increment(ref work.Done);
                    });
                }
                catch (OperationCanceledException)
                {
                    // Reported in the result: the modules without a row weren't reached in time.
                }

                lock (manifestGate)
                {
                    WriteManifest(manifestPath, manifest);
                }

                return DownloadOutcome(work);
            }
            finally
            {
                work.Finished = DateTime.UtcNow;
                downloadSlot.Release();
            }
        });
        downloadJobs[work.Id] = work;
        return CollectDownload(work, CallBudgetSeconds, limit);
    }

    /// <summary>The modules a selection names: an application's, several applications', named ones, or all. Never the same module twice.</summary>
    private static List<object> SelectModules(Connection connection, List<object> list, string? applications, string? modules, bool all)
    {
        var picked = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(object module)
        {
            if (KeyId(Reflect.TryGet(module, "Key")) is { } id && seen.Add(id))
            {
                picked.Add(module);
            }
        }

        if (all)
        {
            foreach (var module in list)
            {
                Add(module);
            }
        }

        foreach (var name in Split(applications))
        {
            var wanted = list.Where(m => string.Equals(Reflect.TryGet(m, "ApplicationName") as string, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (wanted.Count == 0)
            {
                var close = Applications(connection).Select(a => Reflect.TryGet(a, "Name") as string)
                    .Where(n => n != null && n.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
                throw new BridgeException($"No application named {name}." + (close.Count > 0 ? $" Close matches: {string.Join(", ", close)}." : " listApplications lists them."));
            }

            foreach (var module in wanted)
            {
                Add(module);
            }
        }

        foreach (var name in Split(modules))
        {
            Add(FindModuleOrKey(name, list));
        }

        if (picked.Count == 0)
        {
            throw new BridgeException("Nothing to download: the selection names no module.");
        }

        return picked.OrderBy(m => Reflect.TryGet(m, "ApplicationName") as string, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => Reflect.TryGet(m, "Name") as string, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string[] Split(string? list) =>
        list == null ? [] : list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string FileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// One module of a bulk run: the version asked for, then the file, unless the manifest already has
    /// that version and its file is there as downloaded. A module that moved application keeps its file:
    /// it is moved rather than downloaded again. A file the manifest doesn't account for is left alone.
    /// </summary>
    private static Dictionary<string, object?> DownloadOne(Connection connection, object module, string choice, string folder,
        Manifest manifest, string manifestPath, bool changedOnly)
    {
        var name = Reflect.TryGet(module, "Name") as string ?? string.Empty;
        var application = Reflect.TryGet(module, "ApplicationName") as string ?? string.Empty;
        var key = Reflect.TryGet(module, "Key");
        var id = KeyId(key) ?? string.Empty;
        var latest = ToInt(Reflect.TryGet(module, "Version"));
        var row = new Dictionary<string, object?>
        {
            ["Name"] = name,
            ["Key"] = id,
            ["Application"] = application,
        };

        try
        {
            // An extension has no OML. ModuleInfo.CanDownload is not a usable signal: the server
            // leaves it false for modules it downloads happily, so anything else is attempted and
            // its own refusal reported.
            if (string.Equals(Reflect.TryGet(module, "Kind")?.ToString(), "Extension", StringComparison.OrdinalIgnoreCase))
            {
                return Skip(row, "an extension has no OML to download");
            }

            int versionId;
            int number;
            if (choice == "latest")
            {
                versionId = ToInt(Reflect.TryGet(module, "VersionId"));
                number = latest;
                if (versionId == 0)
                {
                    return Skip(row, "the module has no version on the server");
                }
            }
            else
            {
                // Always from the server: which version is published is what decides a skip, and a kept
                // list a few minutes old could miss a publish since the last run. Several modules are
                // checked at once here, as the usage search downloads several consumers at once.
                var versions = Versions(connection, module, refresh: true, gated: false);
                var published = Published(versions);
                if (published == null)
                {
                    return Skip(row, "no published version: pass version \"latest\" to download its newest upload");
                }

                versionId = published.VersionId;
                number = published.Version;
            }

            var relative = manifest.FolderOf(string.IsNullOrEmpty(application) ? NoApplication : application) + "/" + Safe(name) + ".oml";
            var file = Path.Combine(folder, relative);
            row["Version"] = number;
            row["VersionId"] = versionId;
            row["File"] = relative;
            row["Path"] = file;

            manifest.Entries.TryGetValue(id, out var kept);
            var keptFile = kept == null || kept.File.Length == 0 ? null : Path.Combine(folder, kept.File);
            // Ours: the file the manifest lists is there, with the bytes it recorded.
            var ours = keptFile != null && File.Exists(keptFile) && string.Equals(FileHash(keptFile), kept!.Sha256, StringComparison.OrdinalIgnoreCase);
            var samePath = kept != null && SamePath(kept.File, relative);
            if (!samePath && (File.Exists(file) || Directory.Exists(file)))
            {
                return Skip(row, $"{relative} exists and was not downloaded here (or changed since): delete it, or pass another outputDir.");
            }

            if (samePath && keptFile != null && File.Exists(keptFile) && !ours)
            {
                return Skip(row, $"{relative} changed since it was downloaded: delete it, or pass another outputDir.");
            }

            if (changedOnly && ours && kept!.VersionId == versionId)
            {
                kept.LatestSeen = latest;
                if (!samePath)
                {
                    // The module moved application (or was renamed) since it was downloaded: the
                    // bytes are the version asked for, so the file moves instead of downloading again.
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.Move(keptFile!, file);
                    DeleteIfEmpty(Path.GetDirectoryName(keptFile!)!, folder);
                    row["Status"] = "moved";
                    row["From"] = kept.File;
                    row["Note"] = $"It was under {kept.File}, from before the move.";
                    kept.File = relative;
                    kept.Name = name;
                    kept.Application = string.IsNullOrEmpty(application) ? NoApplication : application;
                    lock (manifestGate)
                    {
                        WriteManifest(manifestPath, manifest);
                    }
                }
                else
                {
                    row["Status"] = "unchanged";
                }

                row["Bytes"] = kept.Bytes;
                row["Sha256"] = kept.Sha256;
                return row;
            }

            var (data, bytes) = Timing.Measure("DownloadESpace", () => Download(connection, versionId, key!));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temporary = file + ".part";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, file, overwrite: samePath && ours);
            if (ours && !samePath)
            {
                // Moved and changed: the new version is in the new folder; the old file, ours, goes.
                File.Delete(keptFile!);
                DeleteIfEmpty(Path.GetDirectoryName(keptFile!)!, folder);
                row["From"] = kept!.File;
            }

            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            manifest.Entries[id] = new ManifestEntry
            {
                Name = name,
                Application = string.IsNullOrEmpty(application) ? NoApplication : application,
                Mode = choice,
                Version = number,
                VersionId = versionId,
                LatestSeen = latest,
                File = relative,
                Bytes = bytes.Length,
                Sha256 = hash,
                Published = Reflect.TryGet(data, "IsPublishedVersion") is true,
                PulledAt = DateTime.UtcNow,
                Extra = kept?.Extra ?? new JsonObject(),
            };
            lock (manifestGate)
            {
                WriteManifest(manifestPath, manifest);
            }

            row["Status"] = "downloaded";
            row["Bytes"] = bytes.Length;
            row["Sha256"] = hash;
            row["IsPublishedVersion"] = Reflect.TryGet(data, "IsPublishedVersion");
            return row;
        }
        catch (Exception ex)
        {
            var error = Reflect.Unwrap(ex);
            Log.Info($"downloadModules: {name} failed ({error.GetType().Name}: {error.Message})");
            row["Status"] = "failed";
            row["Reason"] = error.Message;
            return row;
        }
    }

    private static bool SamePath(string a, string b) => string.Equals(a.Replace('\\', '/'), b.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static void DeleteIfEmpty(string directory, string root)
    {
        try
        {
            if (!SamePath(Path.GetFullPath(directory), Path.GetFullPath(root)) && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An empty folder left behind is harmless.
        }
    }

    private static Dictionary<string, object?> Skip(Dictionary<string, object?> row, string reason)
    {
        row["Status"] = "skipped";
        row["Reason"] = reason;
        return row;
    }

    /// <summary>The run's result, once done, else its progress and the job id that collects it.</summary>
    private static object CollectDownload(DownloadJob job, int seconds, int? limit)
    {
        bool done;
        try
        {
            done = job.Work!.Wait(TimeSpan.FromSeconds(seconds));
        }
        catch (AggregateException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }

        if (done)
        {
            return Scoped(job.Connection, job.Work.Result(limit));
        }

        var elapsed = (int)(DateTime.UtcNow - job.Started).TotalSeconds;
        return Scoped(job.Connection, new
        {
            Status = job.Waiting ? "Waiting" : "Downloading",
            Done = job.Done,
            Of = job.Total,
            Seconds = elapsed,
            Job = job.Id,
            Folder = job.Folder,
            Note = (job.Waiting ? "Waiting for another download run to finish first. " : $"Downloaded {job.Done} of {job.Total} modules in {elapsed} s. ")
                + $"It goes on in the background: call downloadModules with job \"{job.Id}\" (nothing else) for the result; each call waits up to "
                + $"{CallBudgetSeconds} s for it. Other oml studio calls can run meanwhile.",
        });
    }

    private static Func<int?, object> DownloadOutcome(DownloadJob job)
    {
        var rows = job.Rows.ToList();
        var reached = rows.Count;
        var downloaded = rows.Count(r => r["Status"] as string == "downloaded");
        var moved = rows.Count(r => r["Status"] as string == "moved");
        var unchanged = rows.Count(r => r["Status"] as string == "unchanged");
        var skipped = rows.Count(r => r["Status"] as string == "skipped");
        var failed = rows.Count(r => r["Status"] as string == "failed");
        var seconds = (int)((job.Finished ?? DateTime.UtcNow) - job.Started).TotalSeconds;
        var bytes = rows.Where(r => r["Status"] as string == "downloaded").Sum(r => Convert.ToInt64(r["Bytes"] ?? 0L, CultureInfo.InvariantCulture));

        return limit => new
        {
            Folder = job.Folder,
            Manifest = job.ManifestPath,
            Version = job.Version,
            Selected = job.Total,
            Reached = reached,
            Downloaded = downloaded,
            Moved = moved,
            Unchanged = unchanged,
            Skipped = skipped,
            Failed = failed,
            Bytes = bytes,
            Seconds = seconds,
            Note = "Each module is in a subfolder named after its application, as <Module>.oml. The manifest (oml-studio.json, oml studio pull's) records its key, "
                + "version, file and hash: the next call with changedOnly (the default) fetches only what changed. unchanged: the version asked for was already there; "
                + "skipped: the server has nothing to download for it (an extension, or no published version), or a file the manifest doesn't account for is in "
                + "the way (never overwritten); failed: the reason is with it. changedOnly: false downloads every module again.",
            Unreached = reached < job.Total ? job.Total - reached : (int?)null,
            UnreachedNote = reached < job.Total ? $"These weren't reached within {DownloadTimeoutSeconds} s; call downloadModules again for the same selection." : null,
            Modules = Page(rows.OrderBy(r => r["Application"] as string, StringComparer.OrdinalIgnoreCase).ThenBy(r => r["Name"] as string, StringComparer.OrdinalIgnoreCase).ToList(), limit, null),
        };
    }

    /// <summary>The manifest as it is on disk. An unreadable one is reported, not silently ignored.</summary>
    private static Manifest ReadManifest(string path)
    {
        var manifest = new Manifest();
        if (!File.Exists(path))
        {
            return manifest;
        }

        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new BridgeException("not a JSON object");
            manifest.Host = node["environment"]?.GetValue<string>();
            foreach (var (application, folder) in node["applications"] as JsonObject ?? new JsonObject())
            {
                if (folder?.GetValue<string>() is { Length: > 0 } name)
                {
                    manifest.Folders[application] = name;
                }
            }

            foreach (var (key, value) in node["modules"] as JsonObject ?? new JsonObject())
            {
                if (value is not JsonObject entry)
                {
                    continue;
                }

                var extra = (JsonObject)entry.DeepClone();
                string Text(string field)
                {
                    var text = extra[field]?.GetValue<string>() ?? string.Empty;
                    extra.Remove(field);
                    return text;
                }

                long Number(string field)
                {
                    var number = extra[field]?.GetValue<long>() ?? 0;
                    extra.Remove(field);
                    return number;
                }

                extra.Remove("key");
                var published = extra["published"]?.GetValue<bool>() ?? false;
                extra.Remove("published");
                var pulledAt = extra["pulledAt"]?.GetValue<string>() is { } at && DateTime.TryParse(at, CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var when) ? when : default;
                extra.Remove("pulledAt");
                var latestSeen = extra["latestSeen"] is { } seen ? (int?)seen.GetValue<long>() : null;
                extra.Remove("latestSeen");
                manifest.Entries[key] = new ManifestEntry
                {
                    Name = Text("name"),
                    Application = Text("application"),
                    Mode = Text("mode"),
                    Version = (int)Number("version"),
                    VersionId = (int)Number("versionId"),
                    LatestSeen = latestSeen,
                    File = Text("file"),
                    Bytes = Number("bytes"),
                    Sha256 = Text("sha256"),
                    Published = published,
                    PulledAt = pulledAt,
                    Extra = extra,
                };
            }
        }
        catch (Exception ex)
        {
            throw new BridgeException($"Can't read the manifest at {path} ({Reflect.Unwrap(ex).Message}): move it aside, or pass another outputDir. "
                + "Without it every module downloads again.");
        }

        return manifest;
    }

    private static void WriteManifest(string path, Manifest manifest)
    {
        var applications = new JsonObject();
        lock (manifest.Folders)
        {
            foreach (var (application, folder) in manifest.Folders.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                applications[application] = folder;
            }
        }

        var modules = new JsonObject();
        foreach (var (key, entry) in manifest.Entries.OrderBy(e => e.Value.File, StringComparer.OrdinalIgnoreCase))
        {
            var row = new JsonObject
            {
                ["name"] = entry.Name,
                ["key"] = key,
                ["application"] = entry.Application,
                ["file"] = entry.File,
                ["mode"] = entry.Mode,
                ["version"] = entry.Version,
                ["versionId"] = entry.VersionId,
                ["latestSeen"] = entry.LatestSeen,
                ["published"] = entry.Published,
                ["bytes"] = entry.Bytes,
                ["sha256"] = entry.Sha256,
                ["pulledAt"] = entry.PulledAt.ToString("o"),
            };
            foreach (var (field, value) in entry.Extra)
            {
                row[field] ??= value?.DeepClone();
            }

            modules[key] = row;
        }

        var node = new JsonObject
        {
            ["schema"] = 1,
            ["environment"] = manifest.Host,
            ["applications"] = applications,
            ["modules"] = modules,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".part";
        File.WriteAllText(temporary, Json.Write(node));
        File.Move(temporary, path, overwrite: true);
    }
}
