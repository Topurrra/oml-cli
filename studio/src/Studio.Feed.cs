using System.Globalization;

namespace ServiceStudioBridge;

/// <summary>
/// Two read-only views of the environment that Service Studio's own services answer, both on the connection oml studio
/// already has: what an application exposes and consumes (getApplicationApi), and what was published lately and by whom
/// (listChanges). Members are looked up by name when a call is made: a build that renamed one fails that call with the
/// member named (and status says so under Capabilities), it never takes Service Studio down.
/// </summary>
internal static partial class Studio
{
    private static readonly string[] ModuleRowFields = ["Name", "ApplicationName", "Kind", "ESpaceKind", "Version", "VersionId", "UploadDate", "UploaderUsername", "UploaderName", "CommitMessage", "IsActive"];

    /// <summary>The members getApplicationApi and listChanges call, to check without a call: "ok", or what is missing.</summary>
    private static void FeedMembers()
    {
        var management = Reflect.FindType("ServiceStudio.ServerCommunications.API.IApplicationManagementService", "ServiceStudio.ServerCommunications.API");
        foreach (var name in new[] { "GetApplicationAPI", "GetApplicationConsumedAPI", "GetApplicationDetails", "GetApplicationUrl" })
        {
            if (management.GetMethod(name) == null)
            {
                throw new BridgeException($"IApplicationManagementService.{name} is missing");
            }
        }

        var publish = Reflect.FindType("ServiceStudio.ServerCommunications.API.IPublishService", "ServiceStudio.ServerCommunications.API");
        foreach (var name in new[] { "ListCommits", "GetDeveloperOperations" })
        {
            if (publish.GetMethod(name) == null)
            {
                throw new BridgeException($"IPublishService.{name} is missing");
            }
        }

        var provider = Reflect.FindType("ServiceStudio.ServerCommunications.ServerCommunicationsProvider", "ServiceStudio.ServerCommunications");
        if (provider.GetProperty("PublishService") == null)
        {
            throw new BridgeException("ServerCommunicationsProvider.PublishService is missing");
        }
    }

    /// <summary>One part of an answer: its value, or why it could not be read (the answer still carries the other parts).</summary>
    private static T? Part<T>(List<Dictionary<string, object?>> problems, string part, Func<T> read) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            var error = Reflect.Unwrap(ex);
            problems.Add(new Dictionary<string, object?>
            {
                ["Part"] = part,
                ["Reason"] = error is MissingMethodException or MissingMemberException
                    ? $"{error.Message} (this Service Studio build changed or dropped it: status, Capabilities)"
                    : error.Message,
            });
            return null;
        }
    }

    private static Dictionary<string, object?> ModuleRow(object module)
    {
        var row = Reflect.Pick(module, ModuleRowFields);
        // The module's kind and the application's kind are enum values: say them as text.
        foreach (var name in new[] { "Kind", "ESpaceKind" })
        {
            if (row.TryGetValue(name, out var value) && value != null)
            {
                row[name] = value.ToString();
            }
        }

        return row;
    }

    private static Dictionary<string, object?> PublicElementRow(object element)
    {
        var row = Reflect.Pick(element, "Name", "Kind", "ProducerName", "ProducerKind", "ESpaceKind", "Description", "CompatibilitySignatureHash", "PublishedProdVersionId");
        foreach (var name in new[] { "ProducerKind", "ESpaceKind" })
        {
            if (row.TryGetValue(name, out var value) && value != null)
            {
                row[name] = value.ToString();
            }
        }

        return row;
    }

    /// <summary>An application's API as the server describes it: its modules and, per module, the public elements, whole.</summary>
    private static Dictionary<string, object?> ApplicationApiRow(object api)
    {
        var row = Reflect.Pick(api, "Name", "Key", "ApplicationKind", "ForgeBaseVersion", "HasLocalChanges", "APIHash", "ContentHash");
        var modules = new List<Dictionary<string, object?>>();
        foreach (var module in Reflect.Enumerate(Reflect.TryGet(api, "Modules")))
        {
            var moduleRow = Reflect.Pick(module, "UID", "Kind", "ESpaceType");
            foreach (var name in new[] { "Kind", "ESpaceType" })
            {
                if (moduleRow.TryGetValue(name, out var value) && value != null)
                {
                    moduleRow[name] = value.ToString();
                }
            }

            var elements = Reflect.Enumerate(Reflect.TryGet(module, "PublicElements")).Select(PublicElementRow).ToList();
            // The service names no module here, only each element's producer: the module's name is the producer of its elements.
            moduleRow["Module"] = elements.Select(e => e.GetValueOrDefault("ProducerName") as string).FirstOrDefault(n => !string.IsNullOrEmpty(n));
            moduleRow["PublicElements"] = elements;
            modules.Add(moduleRow);
        }

        row["Modules"] = modules;
        return row;
    }

    /// <summary>
    /// What an application exposes (its public elements per module), what it consumes (the other applications' APIs it
    /// uses), its details and its live URL: the four calls Service Studio makes for its application pages. Read only.
    /// </summary>
    public static object GetApplicationApi(string? host, string application, bool refresh)
    {
        var connection = Pick(host);
        var app = Applications(connection, refresh).FirstOrDefault(a => string.Equals(Reflect.TryGet(a, "Name") as string, application, StringComparison.OrdinalIgnoreCase))
            ?? throw new BridgeException($"No application named {application}.");
        var key = Reflect.Get(app, "Key") ?? throw new BridgeException("The application has no key.");
        var service = ApplicationService(connection);
        var problems = new List<Dictionary<string, object?>>();

        var details = Part(problems, "Details", () =>
        {
            var d = Run(() => Reflect.Call(service, "GetApplicationDetails", key), what: "GetApplicationDetails") ?? throw new BridgeException("GetApplicationDetails answered nothing.");
            var row = Reflect.Pick(d, "Name", "Description", "ApplicationKind", "ForgeBaseVersion", "IsIsolated", "HasLocalChanges", "Revision", "ApplicationUrl", "FrontOfficeESpaceName", "BackOfficeESpaceName");
            if (row.TryGetValue("ApplicationKind", out var kind) && kind != null)
            {
                row["ApplicationKind"] = kind.ToString();
            }

            row["Modules"] = Reflect.Enumerate(Reflect.TryGet(d, "Modules")).Select(ModuleRow).ToList();
            return row;
        });

        var url = Part(problems, "Url", () => Run(() => Reflect.Call(service, "GetApplicationUrl", key, CancellationToken.None), what: "GetApplicationUrl") as string
            ?? throw new BridgeException("GetApplicationUrl answered no address (the application may not be deployed)."))
            ?? (details?.GetValueOrDefault("ApplicationUrl") as string);

        var exposes = Part(problems, "Exposes", () =>
            ApplicationApiRow(Run(() => Reflect.Call(service, "GetApplicationAPI", key), what: "GetApplicationAPI") ?? throw new BridgeException("GetApplicationAPI answered nothing.")));

        var consumes = Part(problems, "Consumes", () =>
            Run(() => Reflect.Enumerate(Reflect.Call(service, "GetApplicationConsumedAPI", key)), what: "GetApplicationConsumedAPI").Select(ApplicationApiRow).ToList());

        return Scoped(connection, new
        {
            Application = Reflect.TryGet(app, "Name"),
            Key = KeyId(key),
            Url = url,
            Details = details,
            Exposes = exposes,
            Consumes = consumes,
            Problems = problems,
        });
    }

    /// <summary>
    /// What was published since a date, newest first: module, application, version, who, when and the commit message, as the
    /// server lists commits (ListCommits). Where that call is missing or fails, each module's latest upload from the module
    /// list stands in (the answer says so). The developer operations Service Studio reports since that date come along.
    /// </summary>
    public static object ListChanges(string? host, string since, int? limit, bool refresh)
    {
        if (!DateTime.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var start))
        {
            throw new ArgumentException("since must be a date such as 2026-12-01 or 2026-12-01T08:00.");
        }

        var connection = Pick(host);
        var problems = new List<Dictionary<string, object?>>();
        var publish = Part(problems, "PublishService", () => Reflect.Get(connection.Provider, "PublishService") ?? throw new BridgeException("Service Studio has no publish service for this connection."));

        var commits = publish == null ? null : Part(problems, "ListCommits", () =>
        {
            var pair = Run(() => Reflect.Call(publish, "ListCommits", 0, 0, start), what: "ListCommits") ?? throw new BridgeException("ListCommits answered nothing.");
            var all = new List<object>();
            foreach (var side in new[] { "First", "Second" })
            {
                all.AddRange(Reflect.Enumerate(Reflect.TryGet(pair, side)));
            }

            return all;
        });

        var source = "ListCommits";
        int? age = null;
        if (commits == null)
        {
            // The module list holds each module's latest upload: all that is left to say what changed.
            var (modules, modulesAge) = ModulesCached(connection, refresh);
            age = modulesAge;
            commits = modules.Where(m => Reflect.TryGet(m, "UploadDate") is DateTime uploaded && uploaded >= start).ToList();
            source = "module list (each module's latest upload only)";
        }

        var rows = commits
            .OrderByDescending(m => Reflect.TryGet(m, "UploadDate") is DateTime uploaded ? uploaded : DateTime.MinValue)
            .Select(ModuleRow)
            .ToList();

        var operations = publish == null ? null : Part(problems, "DeveloperOperations", () =>
            Run(() => Reflect.Enumerate(Reflect.Call(publish, "GetDeveloperOperations", start)), what: "GetDeveloperOperations")
                .Select(o => Reflect.Pick(o, "DeveloperUsername", "ESpaceName"))
                .ToList());

        return Scoped(connection, new
        {
            Since = start.ToString("s", CultureInfo.InvariantCulture),
            Source = source,
            Changes = Page(rows, limit, "set since to a later date", newest: true, cacheAge: age),
            DeveloperOperations = operations,
            Problems = problems,
        });
    }
}
