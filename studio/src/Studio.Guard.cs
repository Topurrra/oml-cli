namespace ServiceStudioBridge;

/// <summary>
/// oml never changes an OutSystems application, inside Service Studio too: a tool that changes a module or an
/// application (upload, convert, layout, a dependency or a reference setting, create, clone or move a module, edit an
/// application) first refuses one whose StudioFlags is not empty, with the message oml itself uses
/// (oml-cli src/Shared/PlatformApps.cs, Refusal). StudioFlags are Service Studio's own ownership predicates
/// (Studio.Ownership.cs): a module's, and its application's. Independent Modules, the bucket of modules in no
/// application, is the user's. Unknown flags (null: Studio's predicates couldn't be read) refuse nothing; the tool goes
/// on and reports its own errors. </summary>
internal static partial class Studio
{
    private const string IndependentModulesKey = "00000000-0000-0000-0000-006f74686572";

    internal static string Refusal(string module, string application) =>
        $"{module} belongs to {application}, an OutSystems application: oml never changes it. Put a copy of what you need in your own application or a new one.";

    /// <summary>Refuses the call when one of the modules or applications named is OutSystems'.</summary>
    public static void RefuseOutSystems(string? host, IEnumerable<string?> modules, IEnumerable<string?> applications)
    {
        var moduleNames = modules.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m!.Trim()).ToList();
        var applicationNames = applications.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a!.Trim()).ToList();
        if (moduleNames.Count == 0 && applicationNames.Count == 0)
        {
            return;
        }

        Connection connection;
        List<object> list;
        List<object> apps;
        try
        {
            connection = Pick(host);
            list = Modules(connection);
            apps = Applications(connection);
        }
        catch (Exception)
        {
            // No environment to check against: the tool itself says why it can't run.
            return;
        }

        foreach (var name in moduleNames)
        {
            foreach (var (moduleName, key) in ModuleKeys(connection, name, list))
            {
                var row = list.FirstOrDefault(m => KeyGuid(Reflect.TryGet(m, "Key")) is { } k && KeyGuid(key) == k);
                var applicationName = Reflect.TryGet(row, "ApplicationName") as string;
                if (StudioFlags(key, application: false) is { Length: > 0 })
                {
                    throw new BridgeException(
                        Refusal(moduleName, string.IsNullOrEmpty(applicationName) ? "OutSystems" : applicationName));
                }

                if (row != null
                    && ProtectedApplication(apps, Reflect.TryGet(row, "ApplicationKey"), applicationName) is { } owner)
                {
                    throw new BridgeException(Refusal(moduleName, owner));
                }
            }
        }

        foreach (var name in applicationNames)
        {
            if (ProtectedApplication(apps, null, name) is { } owner)
            {
                throw new BridgeException(
                    $"{owner} is an OutSystems application: oml never changes it. Put a copy of what you need in your own application or a new one.");
            }
        }
    }

    /// <summary>The application's name when Service Studio flags it (null: the user's, unknown, or Independent
    /// Modules).</summary>
    private static string? ProtectedApplication(List<object> apps, object? key, string? name)
    {
        var app = key != null
            ? apps.FirstOrDefault(a => KeyGuid(Reflect.TryGet(a, "Key")) is { } k && KeyGuid(key) == k)
            : apps.FirstOrDefault(
                a => string.Equals(Reflect.TryGet(a, "Name") as string, name, StringComparison.OrdinalIgnoreCase));
        var appKey = key ?? Reflect.TryGet(app, "Key");
        if (appKey == null || KeyGuid(appKey) == Guid.Parse(IndependentModulesKey))
        {
            return null;
        }

        return StudioFlags(appKey, application: true) is { Length: > 0 }
            ? (Reflect.TryGet(app, "Name") as string ?? name ?? KeyId(appKey)) : null;
    }

    /// <summary>
    /// The modules a module argument names: the open tabs it matches (tabId, key or name, as the open-module tools take
    /// them), else the environment's module by name or key.
    /// </summary>
    private static List<(string Name, object Key)> ModuleKeys(Connection connection, string value, List<object> list)
    {
        var found = new List<(string, object)>();
        try
        {
            foreach (var tab in MatchTabs(
                Aggregators()
                    .Where(t => string.Equals(TabHost(t), connection.Host, StringComparison.OrdinalIgnoreCase)),
                value))
            {
                var eSpace = Reflect.TryGet(tab, "OwnerESpace");
                if (Reflect.TryGet(eSpace, "Key") is { } key)
                {
                    found.Add((Reflect.TryGet(eSpace, "Name") as string ?? value, key));
                }
            }
        }
        catch (Exception) { } // The tabs can't be read now: the environment's list still answers for a module on the server.

        if (found.Count == 0)
        {
            var byKey =
                Guid.TryParse(value, out var guid) ? list.Where(m => KeyGuid(Reflect.TryGet(m, "Key")) == guid).ToList()
                : [];
            var rows =
                byKey.Count > 0 ? byKey
                : list.Where(
                    m => string.Equals(Reflect.TryGet(m, "Name") as string, value, StringComparison.OrdinalIgnoreCase))
                        .ToList();
            foreach (var row in rows)
            {
                if (Reflect.TryGet(row, "Key") is { } key)
                {
                    found.Add((Reflect.TryGet(row, "Name") as string ?? value, key));
                }
            }
        }

        return found;
    }

    /// <summary>The modules open in Service Studio on the environment: what uploadModules uploads when it names
    /// none.</summary>
    public static IEnumerable<string?> OpenModuleNames(string? host)
    {
        try
        {
            var connection = Pick(host);
            return Aggregators()
                .Where(t => string.Equals(TabHost(t), connection.Host, StringComparison.OrdinalIgnoreCase))
                .Select(t => Reflect.TryGet(Reflect.TryGet(t, "OwnerESpace"), "Name") as string).ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }
}
