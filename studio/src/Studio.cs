using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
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

    public static object Status()
    {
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

    public static object ListApplications(string? host, string? filter, int? limit, bool refresh)
    {
        var connection = Pick(host);
        var (applications, applicationsAge) = ApplicationsCached(connection, refresh);
        var (modules, modulesAge) = ModulesCached(connection, refresh);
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
                picked["Modules"] =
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
        return Scoped(connection, Page(rows, limit, "narrow it with filter or application", cacheAge: age));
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

    /// <summary>The environment Service Studio is signed in to; when it's signed in to several, the one named by
    /// host.</summary>
    private static Connection Pick(string? host)
    {
        // Ready ones first: a window that dropped its login, or has no services yet, fails the call.
        var signedIn =
            Connections().Where(c => !string.IsNullOrEmpty(c.Host) && !string.IsNullOrEmpty(c.User))
                .OrderByDescending(c => c.Ready).ToList();
        if (signedIn.Count == 0)
        {
            throw new BridgeException("Service Studio isn't signed in to any environment: sign in there first.");
        }

        var hosts = signedIn.Select(c => c.Host!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (host != null)
        {
            return signedIn.FirstOrDefault(c => string.Equals(c.Host, host, StringComparison.OrdinalIgnoreCase))
                ?? throw new BridgeException(
                    $"Service Studio isn't signed in to {host}; it's signed in to {string.Join(", ", hosts)}.");
        }

        if (hosts.Count > 1)
        {
            throw new BridgeException(
                $"Service Studio is signed in to several environments ({string.Join(", ", hosts)}): pass host to pick one.");
        }

        return signedIn[0];
    }

    /// <summary>Every result says which environment it came from.</summary>
    private static object Scoped(Connection connection, object result) => new
    {
        Environment = new { connection.Host, connection.DisplayName, connection.User },
        Result = result,
    };

    private static object ApplicationService(Connection connection) =>
        Reflect.Get(connection.Provider, "ApplicationManagementService")
        ?? throw new BridgeException("Service Studio has no application service for this connection.");

    private static object FindModule(Connection connection, string name, List<object>? modules = null)
    {
        modules ??= Modules(connection);
        var exact =
            modules.Where(
                m => string.Equals(Reflect.TryGet(m, "Name") as string, name, StringComparison.OrdinalIgnoreCase))
                    .ToList();
        if (exact.Count == 1)
        {
            return exact[0];
        }

        if (exact.Count > 1)
        {
            var which = exact.Select(m => $"{Reflect.TryGet(m, "Kind")} in {Reflect.TryGet(m, "ApplicationName")}");
            throw new BridgeException(
                $"More than one module is named {name} ({string.Join("; ", which)}); oml studio can't tell them apart yet.");
        }

        var close = modules
            .Select(m => Reflect.TryGet(m, "Name") as string)
            .Where(n => n != null && n.Contains(name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        throw new BridgeException(
            $"No module named {name}."
                + (close.Count > 0 ? $" Close matches: {string.Join(", ", close)}." : string.Empty));
    }

    /// <summary>A module of a bulk selection, by name or by key (the form the download manifest records).</summary>
    private static object FindModuleOrKey(string name, List<object> modules)
    {
        var byKey =
            Guid.TryParse(name, out var key) ? modules.Where(m => KeyGuid(Reflect.TryGet(m, "Key")) == key).ToList()
            : [];
        var found =
            byKey.Count > 0 ? byKey
            : modules.Where(
                m => string.Equals(Reflect.TryGet(m, "Name") as string, name, StringComparison.OrdinalIgnoreCase))
                    .ToList();
        if (found.Count == 1)
        {
            return found[0];
        }

        if (found.Count > 1)
        {
            var which = found.Select(m => $"{Reflect.TryGet(m, "Kind")} in {Reflect.TryGet(m, "ApplicationName")}");
            throw new BridgeException(
                $"More than one module is named {name} ({string.Join("; ", which)}); pass its key instead.");
        }

        var close = modules
            .Select(m => Reflect.TryGet(m, "Name") as string)
            .Where(n => n != null && n.Contains(name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        throw new BridgeException(
            $"No module named {name}."
                + (close.Count > 0 ? $" Close matches: {string.Join(", ", close)}." : " listModules lists them."));
    }

    /// <summary>
    /// The published version: the one entry flagged active (Service Studio sets it from the module's
    /// published version id). None when the module has never been published. The module list's own
    /// VersionId isn't a substitute: on servers still on the SOAP API it's the latest upload.
    /// </summary>
    private static VersionEntry? Published(List<VersionEntry> versions)
    {
        var active = versions.Where(v => Reflect.TryGet(v.Raw, "IsActive") is true).ToList();
        return active.Count == 1 ? active[0] : null;
    }

    /// <summary>
    /// Resolves "published", "latest" or a version number. Choices such as "someone's last upload
    /// after the published version" are the agent's to make from getModuleVersions' list.
    /// </summary>
    private static (VersionEntry? Entry, int VersionId, List<VersionEntry> Versions) Select(
        Connection connection, object module, string? selector, bool refresh = false)
    {
        var choice = string.IsNullOrWhiteSpace(selector) ? "published" : selector.Trim().ToLowerInvariant();
        var versions = Versions(connection, module, refresh);
        switch (choice)
        {
            case "published":
                // 0 lets the server pick the published version itself. With nothing published it
                // would quietly send the latest upload instead, so refuse.
                var published = Published(versions)
                    ?? throw new BridgeException(
                        $"{Reflect.TryGet(module, "Name")} has no published version: pass version \"latest\" or a number from getModuleVersions.");
                return (published, 0, versions);

            case "latest":
                var latest = versions.FirstOrDefault() ?? throw new BridgeException("The module has no versions.");
                return (latest, latest.VersionId, versions);

            default:
                if (!int.TryParse(choice, CultureInfo.InvariantCulture, out var number))
                {
                    throw new ArgumentException(
                        "version must be \"published\", \"latest\" or a version number from getModuleVersions.");
                }

                var entry = versions.FirstOrDefault(v => v.Version == number)
                    ?? throw new BridgeException($"The module has no version {number}; getModuleVersions lists them.");
                return (entry, entry.VersionId, versions);
        }
    }

    /// <summary>
    /// Runs one server call at a time, with a timeout, and surfaces the real exception. What is
    /// recorded is the call's whole cost, the wait for the gate included, for status to show.
    /// </summary>
    private static T Run<T>(Func<T> body, int timeoutSeconds = 120, string? what = null) =>
        Timing.Measure(what ?? "server call", () =>
    {
        if (!Monitor.TryEnter(CallGate, TimeSpan.FromSeconds(timeoutSeconds)))
        {
            throw new BridgeException("Another oml studio call is still running; try again.");
        }

        try
        {
            var task = Task.Run(body);
            if (!task.Wait(TimeSpan.FromSeconds(timeoutSeconds)))
            {
                throw new BridgeException($"Service Studio didn't answer within {timeoutSeconds} s.");
            }

            return task.Result;
        }
        catch (AggregateException ex)
        {
            throw Reflect.Unwrap(ex);
        }
        finally
        {
            Monitor.Exit(CallGate);
        }
    });

    /// <summary>
    /// The first items of a long list, with the total and how to get the rest: narrow, when the tool
    /// takes filters, says how ("narrow it with filter"); newest says the list runs newest first.
    /// CacheAgeSeconds is how old the kept list this page came from is, null when this call fetched it.
    /// </summary>
    private static object Page<T>(List<T> items, int? limit, string? narrow, bool newest = false, int? cacheAge = null)
    {
        var max = limit is { } asked ? Math.Clamp(asked, 1, MaxLimit) : Math.Max(items.Count, 1);
        var shown = newest ? $"The {max} newest of {items.Count}" : $"The first {max} of {items.Count}";
        var more =
            narrow == null ? $"raise limit (up to {MaxLimit}) for more"
            : $"{narrow}, or raise limit (up to {MaxLimit}) for more";
        return new
        {
            Total = items.Count,
            Returned = Math.Min(items.Count, max),
            Note = items.Count > max ? $"{shown}; {more}." : null,
            CacheAgeSeconds = cacheAge,
            Items = items.Take(max).ToList(),
        };
    }

    /// <summary>A key as the text results show for it (a global key's GUID), to match keys across services.</summary>
    private static string? KeyId(object? key) => key == null ? null : Json.ToNode(key)?.ToString();

    /// <summary>
    /// The public-elements service names the producer of the platform's own elements (ListAppend,
    /// Site_Property, User…) after the module that implements them, ServiceCenter. Manage
    /// Dependencies, listReferenceable and a module's references call that producer (System), and
    /// list no ServiceCenter: oml studio shows (System) too, and takes either name as a producer.
    /// </summary>
    private const string SystemProducer = "(System)";
    private const string SystemModule = "ServiceCenter";

    /// <summary>The environment's public elements with this exact name, of the kind and producer asked for (any, when
    /// null).</summary>
    private static List<object> PublicElementsNamed(
        Connection connection, string element, string? producer, string? kind, bool refresh = false)
    {
        var wantedKind = kind == null ? null : ElementKind(kind);
        return PublicElements(connection, refresh)
            .Where(e => string.Equals(Reflect.TryGet(e, "Name") as string, element, StringComparison.OrdinalIgnoreCase))
            .Where(
                e =>
                    wantedKind == null
                    || string.Equals(
                        ElementKind(Reflect.TryGet(e, "Type")?.ToString()),
                        wantedKind,
                        StringComparison.OrdinalIgnoreCase))
            .Where(e => FromProducer(e, producer))
            .ToList();
    }

    /// <summary>A public element as results name it: "Name (Kind) in Producer".</summary>
    private static string DescribeElement(object e) =>
        $"{Reflect.TryGet(e, "Name")} ({ElementKind(Reflect.TryGet(e, "Type")?.ToString())}) in {ProducerName(e)}";

    /// <summary>A public element's producer as Manage Dependencies names it: (System) for ServiceCenter's
    /// elements.</summary>
    private static string? ProducerName(object element)
    {
        var name = Reflect.TryGet(element, "ApplicationName") as string;
        return string.Equals(name, SystemModule, StringComparison.OrdinalIgnoreCase) ? SystemProducer : name;
    }

    /// <summary>Whether a public element comes from the producer asked for (any, when null); (System) and ServiceCenter
    /// name the same one.</summary>
    private static bool FromProducer(object element, string? producer) =>
        producer == null
        || string.Equals(ProducerName(element), producer, StringComparison.OrdinalIgnoreCase)
        || string.Equals(
            Reflect.TryGet(element, "ApplicationName") as string, producer, StringComparison.OrdinalIgnoreCase);

    /// <summary>Sets a public field or property, on a class or a boxed struct.</summary>
    private static void SetMember(object target, string name, object? value, bool required = true)
    {
        var type = target.GetType();
        if (type.GetField(name, BindingFlags.Public | BindingFlags.Instance) is { } field)
        {
            field.SetValue(target, value);
        }
        else if (type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) is { CanWrite: true } property)
        {
            property.SetValue(target, value);
        }
        else if (required)
        {
            throw new BridgeException($"Service Studio's {type.Name} has no {name} in this build.");
        }
    }

    /// <summary>"ReferenceAction" and "Action" are the same kind; results use the short form.</summary>
    private static string? ElementKind(string? kind) =>
        kind != null && kind.StartsWith("Reference", StringComparison.Ordinal) && kind.Length > "Reference".Length
            ? kind["Reference".Length..] : kind;

    private static bool Matches(string? value, string? filter) =>
        filter == null || (value != null && value.Contains(filter, StringComparison.OrdinalIgnoreCase));

    private static int ToInt(object? value)
    {
        try
        {
            return value is IConvertible ? Convert.ToInt32(value, CultureInfo.InvariantCulture) : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static readonly string[] MessageTextProperties = ["Text", "Message", "Description"];

    private static string MessageText(object? message) =>
        MessageTextProperties.Select(n => Reflect.TryGet(message, n) as string)
            .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
        ?? message?.ToString()
        ?? "no reason given";

    /// <summary>
    /// A name as a folder or file name, the same every run and the same as oml studio pull's (oml-cli
    /// src/StudioBridge.cs, Safe): characters Windows refuses become _, a trailing dot or space becomes _, a reserved
    /// device name (CON, NUL, COM1, ...) gets a _ after it, and an empty name is _.
    /// </summary>
    private static string Safe(string name)
    {
        var bad = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        var s = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
        {
            s.Append(bad.Contains(c) || char.IsControl(c) ? '_' : c);
        }

        var text = s.ToString();
        var end = text.Length;
        while (end > 0 && text[end - 1] is '.' or ' ')
        {
            end--;
        }

        text = text[..end] + new string('_', text.Length - end);
        if (text.Length == 0)
        {
            return "_";
        }

        var stem = text.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4
            && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
            && stem[3] is >= '0' and <= '9'))
        {
            text = text.Insert(text.Split('.')[0].Length, "_");
        }

        return text;
    }
}
