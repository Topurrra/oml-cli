using System.Reflection;
using System.Security.Cryptography;

namespace ServiceStudioBridge;

/// <summary>
/// Works with the environment through Service Studio's own server connection — its login
/// and its services — the way its Open from environment and Manage Dependencies dialogs do.
/// It opens modules and adds dependencies to open ones through Service Studio's own commands,
/// never saves or publishes, and never calls the services that delete or move modules.
/// </summary>
internal static partial class Studio
{
    private static readonly object CallGate = new();

    // Claude Code refuses tool results above about 25,000 tokens: long lists come in pages.
    private const int MaxLimit = 2000;

    /// <summary>
    /// A Service Studio window's server connection. Ready: logged in, with its services, as a window
    /// can keep a login it has dropped ("Login needed") or not have its services yet.
    /// </summary>
    private sealed record Connection(
        object Provider, string? Host, string? DisplayName, string? User, string? Module, object Presenter, bool Ready);

    private sealed record VersionEntry(object Raw, int Version, int VersionId);

    public static object Status(string? prefetchPrefix, bool resetTimings)
    {
        if (resetTimings)
        {
            Timing.Reset();
            Interlocked.Exchange(ref joined, 0);
            Interlocked.Exchange(ref reused, 0);
            Interlocked.Exchange(ref prefetched, 0);
            foreach (var entry in cache.Values) Interlocked.Exchange(ref entry.Hits, 0);
        }
        if (!string.IsNullOrWhiteSpace(prefetchPrefix)) SchedulePrefetch(prefetchPrefix);
        List<object> connections = [];
        string? error = null;
        try
        {
            connections = Connections()
                .Select(c => (object)new { c.Module, c.Host, c.DisplayName, c.User, c.Ready })
                .ToList();
        }
        catch (Exception ex)
        {
            error = Reflect.Unwrap(ex).Message;
        }

        return new
        {
            OmlStudio = Bridge.Version,
            ServiceStudio = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(),
            Config.Current.Port,
            Connections = connections,
            Capabilities = Capabilities(),
            AnsweredPrompts = Answered.ToArray(),
            Tabs = connections.Count > 0 ? TabList() : null,
            Windows = connections.Count > 0 ? WindowList() : null,
            Cache = CacheStatus(),
            Timings = Timing.Status(),
            Error = error,
        };
    }

    public static object ListApplications(string? host, string? filter, int? limit, bool refresh, bool includeModules)
    {
        var connection = Pick(host);
        var (applications, applicationsAge) = ApplicationsCached(connection, refresh);
        var (modules, modulesAge) = includeModules ? ModulesCached(connection, refresh) : (new List<object>(), (int?)null);
        var filtered = applications.Where(a => Matches(Reflect.TryGet(a, "Name") as string, filter)).ToList();

        // ListApplications leaves each application's module list empty: take them from the module list.
        var modulesByApplication = modules
            .GroupBy(
                m => Reflect.TryGet(m, "ApplicationName") as string ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g =>
                    g.Select(m => Reflect.TryGet(m, "Name") as string).Order(StringComparer.OrdinalIgnoreCase).ToList(),
                StringComparer.OrdinalIgnoreCase);

        return Scoped(connection, Page(filtered
            .Select(a =>
            {
                var picked = Reflect.Pick(a, "Name", "Description", "ApplicationKind", "IsIsolated", "Key");
                if (includeModules) picked["Modules"] =
                    modulesByApplication.GetValueOrDefault(Reflect.TryGet(a, "Name") as string ?? string.Empty) ?? [];
                picked["StudioFlags"] = StudioFlags(Reflect.TryGet(a, "Key"), application: true);
                return picked;
            })
            .ToList(), limit, "narrow it with filter", cacheAge: Oldest(applicationsAge, modulesAge)));
    }

    public static object ListModules(
        string? host, string? filter, string? application, bool details, int? limit, bool refresh)
    {
        var connection = Pick(host);
        string[] fields = details
            ? [
                "Name",
                "Kind",
                "ESpaceKind",
                "ApplicationName",
                "Version",
                "IsActive",
                "UploadDate",
                "UploaderUsername",
                "Description",
                "Key",
                "ApplicationKey"]
            : [
                "Name",
                "Kind",
                "ESpaceKind",
                "ApplicationName",
                "Version",
                "IsActive",
                "UploadDate",
                "UploaderUsername"];
        var (modules, age) = ModulesCached(connection, refresh);
        var rows = modules
            .Where(m => Matches(Reflect.TryGet(m, "Name") as string, filter))
            .Where(
                m =>
                    application == null
                    || string.Equals(
                        Reflect.TryGet(m, "ApplicationName") as string,
                        application,
                        StringComparison.OrdinalIgnoreCase))
            .Select(m =>
            {
                var picked = Reflect.Pick(m, fields);
                picked["StudioFlags"] = StudioFlags(Reflect.TryGet(m, "Key"), application: false);
                return picked;
            })
            .ToList();
        return new
        {
            Environment = new { connection.Host, connection.DisplayName, connection.User },
            Result = Page(rows, limit, "narrow it with filter or application", cacheAge: age),
            ModuleSnapshot = refresh && details ? ModuleSnapshot(connection, modules) : null,
        };
    }

    public static object GetModuleVersions(string? host, string module, int? limit, bool refresh)
    {
        var connection = Pick(host);
        var found = FindModule(connection, module, Modules(connection, refresh));
        var (versions, age) = VersionsCached(connection, found, refresh, gated: true);
        var published = Published(versions);
        return Scoped(connection, new
        {
            Module = Reflect.TryGet(found, "Name"),
            PublishedVersion = published?.Version,
            CacheAgeSeconds = age,
            Versions = Page(versions.Select(v =>
            {
                var picked =
                    Reflect.Pick(v.Raw, "Version", "UploadDate", "UploaderUsername", "UploaderName", "CommitMessage");
                picked["Published"] = ReferenceEquals(v, published);
                return picked;
            }).ToList(), limit, null, newest: true),
        });
    }

    public static object GetConsumers(string? host, string module, int? limit, bool refresh)
    {
        var connection = Pick(host);
        var (modules, modulesAge) = ModulesCached(connection, refresh);
        var key = Reflect.Get(FindModule(connection, module, modules), "Key");
        var id = KeyId(key);
        var kept = refresh ? null : TryKeptModuleConsumers(connection, id);
        var consumers =
            kept
            ?? Run(
                () => Reflect.Enumerate(Reflect.Call(ApplicationService(connection), "GetConsumers", key)),
                what: "GetConsumers");
        if (kept == null)
        {
            KeepModuleConsumers(connection, id, consumers);
        }

        // The age: the older of the consumer list and the module list that names the consumers and their applications.
        return Scoped(
            connection,
            Page(
                ConsumerRows(consumers, modules),
                limit,
                null,
                cacheAge: Oldest(modulesAge, kept == null ? null : CacheAge(connection, "moduleConsumers:" + id))));
    }

    /// <summary>The older of two cache ages, null when both were fetched by this call.</summary>
    private static int? Oldest(int? first, int? second) =>
        first == null && second == null ? null : Math.Max(first ?? 0, second ?? 0);

    /// <summary>
    /// The server's consumer list, sorted by name, each with its application: impact is judged per
    /// application, which the list leaves out, so it comes from the module list.
    /// </summary>
    private static List<Dictionary<string, object?>> ConsumerRows(List<object> consumers, List<object> modules)
    {
        var applicationByKey = new Dictionary<string, string?>();
        foreach (var m in modules)
        {
            var id = KeyId(Reflect.TryGet(m, "Key"));
            if (id != null)
            {
                applicationByKey.TryAdd(id, Reflect.TryGet(m, "ApplicationName") as string);
            }
        }

        return consumers
            .Select(c =>
            {
                var picked = Reflect.Pick(c, "Name", "Key");
                picked["Application"] =
                    applicationByKey.GetValueOrDefault(KeyId(Reflect.TryGet(c, "Key")) ?? string.Empty);
                return picked;
            })
            .OrderBy(c => c.GetValueOrDefault("Name") as string, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static object SearchPublicElements(
        string? host, string? text, string? kind, string? producer, int? limit, bool refresh)
    {
        var connection = Pick(host);

        // The service takes text and kind filters but ignores them and returns every public element.
        var wantedKind = kind == null ? null : ElementKind(kind);
        var (elements, age) = PublicElementsCached(connection, refresh);
        return Scoped(connection, Page(elements
            .Where(e => Matches(Reflect.TryGet(e, "Name") as string, text))
            .Where(
                e =>
                    wantedKind == null
                    || string.Equals(
                        ElementKind(Reflect.TryGet(e, "Type")?.ToString()),
                        wantedKind,
                        StringComparison.OrdinalIgnoreCase))
            .Where(e => FromProducer(e, producer))
            .Select(e => (object)new Dictionary<string, object?>
            {
                ["Name"] = Reflect.TryGet(e, "Name"),
                ["Kind"] = ElementKind(Reflect.TryGet(e, "Type")?.ToString()),
                // The service calls the producer module its "application".
                ["Producer"] = ProducerName(e),
                ["ProducerType"] = Reflect.TryGet(e, "ApplicationType"),
                ["IsExtension"] = Reflect.TryGet(e, "IsExtension"),
                ["Description"] = Reflect.TryGet(e, "Description"),
                ["Key"] = Reflect.TryGet(e, "Key"),
            })
            .ToList(), limit, "narrow it with text, kind or producer", cacheAge: age));
    }

    public static object GetApplicationDependencies(string? host, string application, bool refresh)
    {
        var connection = Pick(host);
        var app =
            Applications(connection, refresh)
                .FirstOrDefault(
                    a =>
                        string.Equals(
                            Reflect.TryGet(a, "Name") as string, application, StringComparison.OrdinalIgnoreCase))
            ?? throw new BridgeException($"No application named {application}.");
        var key = Reflect.Get(app, "Key") ?? throw new BridgeException("The application has no key.");
        return Scoped(connection, ApplicationDependencies(connection, key, refresh)
            .Select(d => Reflect.Pick(d, "Name", "Description", "ApplicationKind", "IsIsolated", "Key"))
            .ToList());
    }

    public static object ListReferenceable(
        string? host, string module, string? filter, bool details, int? limit, bool refresh)
    {
        var connection = Pick(host);
        var found = FindModule(connection, module, Modules(connection, refresh));
        var key = Reflect.Get(found, "Key");
        var applicationKey = Reflect.Get(found, "ApplicationKey");
        var references = Reflect.Get(connection.Provider, "ReferencesService")
            ?? throw new BridgeException("Service Studio has no references service for this connection.");
        string[] fields = details
            ? [
                "Name",
                "Kind",
                "RuntimeKind",
                "SignatureHash",
                "Description",
                "IsSystemExtension",
                "IsMobilePlugin",
                "Key",
                "AppKey"]
            : ["Name", "Kind", "RuntimeKind", "SignatureHash"];
        return Scoped(
            connection,
            Page(
                Run(
                    () =>
                        Reflect.Enumerate(
                            Reflect.Call(references, "ListReferenceable", key, applicationKey, CancellationToken.None)),
                    what: "ListReferenceable")
            .Where(r => Matches(Reflect.TryGet(r, "Name") as string, filter))
            .Select(r => Reflect.Pick(r, fields))
            .ToList(), limit, "narrow it with filter"));
    }

    public static object DownloadModule(string? host, string module, string? version, string? outputDir, bool refresh)
    {
        var directory = outputDir ?? Paths.Downloads;
        if (!Path.IsPathFullyQualified(directory))
        {
            throw new ArgumentException("outputDir must be an absolute path.");
        }

        var connection = Pick(host);
        var found = FindModule(connection, module, Modules(connection, refresh));
        var name = Reflect.TryGet(found, "Name") as string ?? module;
        var key = Reflect.Get(found, "Key");
        var (selected, versionId, versions) = Select(connection, found, version, refresh);
        var (data, bytes) =
            Run(() => Download(connection, versionId, key!), timeoutSeconds: 300, what: "DownloadESpace");

        // The answer's Version echoes the id that was asked for: 0 for "published".
        var entry = selected ?? versions.FirstOrDefault(v => v.VersionId == ToInt(Reflect.TryGet(data, "Version")));
        if (entry == null)
        {
            // The kept versions didn't have the id the server sent (a publish since they were fetched):
            // ask again rather than name the file after a version that isn't the one downloaded.
            entry =
                Versions(connection, found, refresh: true)
                    .FirstOrDefault(v => v.VersionId == ToInt(Reflect.TryGet(data, "Version")));
        }

        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, $"{Safe(name)}.{(entry != null ? "v" + entry.Version : "published")}.oml");
        File.WriteAllBytes(file, bytes);

        return Scoped(connection, new
        {
            Module = name,
            Path = file,
            Bytes = bytes.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            entry?.Version,
            entry?.VersionId,
            IsPublishedVersion = Reflect.TryGet(data, "IsPublishedVersion"),
            UploadedBy = Reflect.TryGet(data, "UploadUser"),
            UploadDate = Reflect.TryGet(data, "UploadDate"),
            Comment = entry == null ? null : Reflect.TryGet(entry.Raw, "CommitMessage"),
        });
    }

    /// <summary>
    /// A module's OML from the server, as Open from environment downloads it: the answer (its version
    /// and upload fields) and the file's bytes. Version id 0 asks for the published version.
    /// </summary>
    private static (object Data, byte[] Bytes) Download(Connection connection, int versionId, object key)
    {
        var downloads = Reflect.Get(connection.Provider, "DownloadService")
            ?? throw new BridgeException("Service Studio has no download service for this connection.");
        var data = Reflect.Call(downloads, "DownloadESpace", versionId, key, CancellationToken.None)
            ?? throw new BridgeException("The server returned no answer to the download.");
        if (Reflect.TryGet(data, "Success") is false)
        {
            throw new BridgeException(
                "The server refused the download: " + MessageText(Reflect.TryGet(data, "Message")));
        }

        if (Reflect.TryGet(data, "Data") is not byte[] { Length: > 0 } bytes)
        {
            throw new BridgeException("The server returned no module data.");
        }

        return (data, bytes);
    }

    /// <summary>
    /// Downloads an application's package (.oap: its modules and extensions, as Service Studio's server keeps them)
    /// into outputDir as &lt;App&gt;.oap. oml takes the extensions out of it; their own download (DownloadESpace) has none.
    /// </summary>
    public static object DownloadApplication(string? host, string application, string? outputDir)
    {
        var folder = outputDir ?? Paths.Downloads;
        if (!Path.IsPathFullyQualified(folder))
        {
            throw new ArgumentException("outputDir must be an absolute path.");
        }

        var connection = Pick(host);
        var app = FindApplication(connection, application);
        var key = Reflect.TryGet(app, "Key")
            ?? throw new BridgeException($"{application} has no key in Service Studio's list.");
        var downloads = Reflect.Get(connection.Provider, "DownloadService")
            ?? throw new BridgeException("Service Studio has no download service for this connection.");
        var data = Run(
                () => Reflect.Call(downloads, "DownloadApplication", key),
                timeoutSeconds: 600,
                what: "DownloadApplication")
            ?? throw new BridgeException("The server returned no answer to the download.");
        if (Reflect.TryGet(data, "Success") is false)
        {
            throw new BridgeException(
                "The server refused the download: " + MessageText(Reflect.TryGet(data, "Message")));
        }

        if (Reflect.TryGet(data, "Data") is not byte[] { Length: > 0 } bytes)
        {
            throw new BridgeException("The server returned no application data.");
        }

        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, Safe(application) + ".oap");
        File.WriteAllBytes(file + ".part", bytes);
        File.Move(file + ".part", file, overwrite: true);
        return Scoped(connection, new
        {
            Application = Reflect.TryGet(app, "Name") as string ?? application,
            Key = KeyId(key),
            Path = file.Replace('\\', '/'),
            Bytes = bytes.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
        });
    }
}
