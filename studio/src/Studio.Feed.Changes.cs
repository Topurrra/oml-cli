using System.Globalization;
using System.Reflection;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    /// <summary>
    /// Each module's application, from a module list (the environment's): by module key, else by name when only one
    /// application has a module of that name.
    /// </summary>
    private sealed record ModuleApplications(
        IReadOnlyDictionary<string, string> ByKey, IReadOnlyDictionary<string, string> ByName)
    {
        public string? Of(object? key, string? name) =>
            (IdOf(key) is { } id ? ByKey.GetValueOrDefault(id) : null)
            ?? (string.IsNullOrEmpty(name) ? null : ByName.GetValueOrDefault(name));
    }

    private static ModuleApplications ApplicationsOfModules(IEnumerable<object> modules)
    {
        var byKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in modules)
        {
            if (Reflect.TryGet(module, "ApplicationName") is not string { Length: > 0 } application)
            {
                continue;
            }

            if (IdOf(Reflect.TryGet(module, "Key")) is { } id)
            {
                byKey.TryAdd(id, application);
            }

            if (Reflect.TryGet(module, "Name") is string { Length: > 0 } name)
            {
                if (!names.TryGetValue(name, out var applications))
                {
                    names[name] = applications = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }

                applications.Add(application);
            }
        }

        var byName =
            names.Where(n => n.Value.Count == 1)
                .ToDictionary(n => n.Key, n => n.Value.First(), StringComparer.OrdinalIgnoreCase);
        return new ModuleApplications(byKey, byName);
    }

    /// <summary>
    /// The change rows, newest first. ListCommits' commits carry no application (the server leaves ApplicationName
    /// empty): each gets its module's from the module list, by key, else by name. Unknown: the modules whose
    /// application is in neither (deleted since, or a list that couldn't be read), each once.
    /// </summary>
    private static (List<Dictionary<string, object?>> Rows, List<string> Unknown) ChangeRows(
        IEnumerable<object> commits, ModuleApplications applications)
    {
        var rows = commits
            .OrderByDescending(m => Reflect.TryGet(m, "UploadDate") is DateTime uploaded ? uploaded : DateTime.MinValue)
            .Select(m =>
            {
                var row = ModuleRow(m);
                if (row.GetValueOrDefault("ApplicationName") is not string { Length: > 0 }
                    && applications.Of(
                        Reflect.TryGet(m, "Key"), row.GetValueOrDefault("Name") as string) is { } application)
                {
                    row["ApplicationName"] = application;
                }

                return row;
            })
            .ToList();
        var unknown = rows.Where(r => r.GetValueOrDefault("ApplicationName") is not string { Length: > 0 })
            .Select(r => r.GetValueOrDefault("Name") as string ?? "(unnamed)")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (rows, unknown);
    }

    /// <summary>
    /// What was published since a date, newest first: module, application, version, who, when and the commit message,
    /// as the server lists commits (ListCommits), each with its module's application from the module list. Where that
    /// call is missing or fails, each module's latest upload from the module list stands in (the answer says so). The
    /// developer operations Service Studio reports since that date come along, each with its module's application too.
    /// </summary>
    public static object ListChanges(string? host, string since, int? limit, bool refresh)
    {
        if (!DateTime.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var start))
        {
            throw new ArgumentException("since must be a date such as 2026-12-01 or 2026-12-01T08:00.");
        }

        return ChangesSince(Pick(host), start, limit, refresh);
    }

    /// <summary>ListChanges on one connection (the self-test hands it a stand-in).</summary>
    private static object ChangesSince(Connection connection, DateTime start, int? limit, bool refresh)
    {
        var problems = new List<Dictionary<string, object?>>();
        var (commits, operations) = CommitsAndOperations(connection.Provider, start, problems);

        // The module list: what stands in when ListCommits fails, and each commit's application otherwise.
        List<object> modules = [];
        int? modulesAge = null;
        string? modulesProblem = null;
        try
        {
            (modules, modulesAge) = ModulesCached(connection, refresh);
        }
        catch (Exception ex)
        {
            modulesProblem = Reflect.Unwrap(ex).Message;
        }

        var source = "ListCommits";
        int? age = null;
        if (commits == null)
        {
            if (modulesProblem != null)
            {
                throw new BridgeException($"Neither ListCommits nor the module list answered: {modulesProblem}");
            }

            // The module list holds each module's latest upload: all that is left to say what changed.
            age = modulesAge;
            commits =
                modules.Where(m => Reflect.TryGet(m, "UploadDate") is DateTime uploaded && uploaded >= start).ToList();
            source = "module list (each module's latest upload only)";
        }

        var applications = ApplicationsOfModules(modules);
        var (rows, unknown) = ChangeRows(commits, applications);
        if (unknown.Count > 0 && modulesAge != null && modulesProblem == null)
        {
            // A module created since the list was kept: read it again, once.
            try
            {
                (modules, modulesAge) = ModulesCached(connection, refresh: true);
                applications = ApplicationsOfModules(modules);
                (rows, unknown) = ChangeRows(commits, applications);
            }
            catch (Exception ex)
            {
                modulesProblem = Reflect.Unwrap(ex).Message;
            }
        }

        foreach (var operation in operations ?? [])
        {
            if (applications.Of(null, operation.GetValueOrDefault("ESpaceName") as string) is { } application)
            {
                operation["ApplicationName"] = application;
            }
        }

        // Not a problem here: the changes are whole. oml studio changes makes it one with --app, where it can leave
        // changes out.
        var applicationsNote = modulesProblem == null ? null
            : $"The module list couldn't be read to give each change its application ({modulesProblem}): the changes are whole, but ApplicationName is empty where ListCommits left it so.";

        return Scoped(connection, new
        {
            Since = start.ToString("s", CultureInfo.InvariantCulture),
            Source = source,
            Changes = Page(rows, limit, "set since to a later date", newest: true, cacheAge: age),
            UnknownApplication = unknown.Count > 0 ? unknown : null,
            UnknownApplicationNote = unknown.Count > 0
                ? $"No application is known for {unknown.Count} module{(unknown.Count == 1 ? "" : "s")} (not in the environment's module list, read again: deleted since, or renamed): "
                    + "their changes have no ApplicationName, so a filter by application can't place them."
                : null,
            ApplicationsNote = applicationsNote,
            DeveloperOperations = operations,
            Problems = problems,
        });
    }
}
