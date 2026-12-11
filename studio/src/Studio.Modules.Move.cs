using System.Collections;
using System.Reflection;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    private sealed record MoveModuleApi(MethodInfo Move, Type ModuleKind, MethodInfo? IsSystemApplication);

    private static MoveModuleApi? moveModuleApi;

    /// <summary>
    /// The public Service Studio members moveModule uses: the server call the application page's
    /// Move runs (ServerCommunicationsProvider.MoveModuleBetweenApps), the platform's check for a
    /// system application (Constants.IsSystemApplication, when this build has it), and the tab's
    /// publish details, which Move updates for a module open in a tab.
    /// </summary>
    private static MoveModuleApi MoveModuleMembers()
    {
        if (moveModuleApi != null)
        {
            return moveModuleApi;
        }

        var provider =
            Reflect.FindType(
                "ServiceStudio.ServerCommunications.ServerCommunicationsProvider",
                "ServiceStudio.ServerCommunications");
        var move =
            provider.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .SingleOrDefault(m => m.Name == "MoveModuleBetweenApps"
                && m.GetParameters() is { Length: 5 } p && p[2].ParameterType.IsEnum && p[4].ParameterType.IsByRef)
            ?? throw new BridgeException(
                "ServerCommunicationsProvider.MoveModuleBetweenApps(from, to, kind, module, out message) is missing");
        var moduleKind = move.GetParameters()[2].ParameterType;
        if (!Enum.GetNames(moduleKind).Contains("Espace") || !Enum.GetNames(moduleKind).Contains("Extension"))
        {
            throw new BridgeException($"{moduleKind.Name} has no Espace or Extension in this build");
        }

        _ = PublishTargetMembers();
        _ = ApplicationMembers();
        var isSystem =
            Reflect.FindType("OutSystems.RuntimeCommon.Constants", "OutSystems.RuntimeCommon")
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(
                m => m.Name == "IsSystemApplication" && m.GetParameters().Length == 1 && m.ReturnType == typeof(bool));
        return moveModuleApi = new MoveModuleApi(move, moduleKind, isSystem);
    }

    /// <summary>
    /// Moves a module into another application, as the application page's Move does: on the server
    /// at once, the module itself unchanged. A module open but never published isn't on the server:
    /// for it, as for Service Studio's pending modules, only the application it publishes into
    /// changes. Service Studio's own limits apply: no system application on either side, not into
    /// Independent Modules, a target that takes the module's kind, and not an application's last
    /// module, whose move deletes the application once Service Studio has asked.
    /// </summary>
    public static object MoveModule(string? host, string module, string application)
    {
        var (connection, tab, name) = ResolveOpenModule(host, module);
        var api = MoveModuleMembers();
        var modules = Modules(connection);
        var found = ServerModule(modules, tab, module, name);
        if (tab == null && found == null)
        {
            if (module.Contains('/'))
            {
                throw NotOpen(module, connection);
            }

            found = FindModule(connection, module, modules);
        }

        module = Reflect.TryGet(found, "Name") as string ?? name;
        var target = FindApplication(connection, application);
        var targetName = Reflect.TryGet(target, "Name") as string ?? application;
        var targetKey =
            Reflect.Get(target, "Key") ?? throw new BridgeException($"The server gave no key for {targetName}.");
        var others = ApplicationMembers().OthersApplication;
        bool IsSystem(object? key) => key != null && api.IsSystemApplication?.Invoke(null, [key]) is true;
        if (KeyGuid(targetKey) == KeyGuid(others))
        {
            throw new BridgeException("Service Studio moves modules into applications, not into Independent Modules.");
        }

        if (IsSystem(targetKey))
        {
            throw new BridgeException(
                $"{targetName} is a system application: Service Studio doesn't move modules into one.");
        }

        // As Service Studio's Move lists targets: an extension or a Service module goes in any
        // application, a Library in a Reactive, Phone or Library one, any other module in one of its kind.
        var isExtension = Reflect.TryGet(found, "Kind")?.ToString() == "Extension";
        var kind =
            isExtension ? "Extension"
            : KindName(
                found != null ? Reflect.TryGet(found, "ESpaceKind")
                    : Reflect.TryGet(Reflect.TryGet(tab, "OwnerESpace"), "ESpaceType"));
        var targetKind =
            KindName(Reflect.TryGet(ApplicationRecord(connection, ServerPage(connection), target), "ApplicationKind"));
        var fits = isExtension || kind == "Service" || (kind.EndsWith("Library", StringComparison.Ordinal)
            ? targetKind is "Reactive" or "Mobile" or "ReactiveLibrary"
            : kind == targetKind);
        if (!fits)
        {
            throw new BridgeException(
                $"{targetName} is a {targetKind} application, and Service Studio doesn't move a {kind} module into it: a {kind} module goes in "
                + (kind.EndsWith("Library", StringComparison.Ordinal) ? "a Reactive, Phone or Library application."
                    : $"a {kind} application."));
        }

        if (found == null)
        {
            // Never published: as for Service Studio's pending modules, only where it publishes changes.
            var eSpace =
                Reflect.Get(tab!, "OwnerESpace")
                ?? throw new BridgeException($"Service Studio's tab for {module} has no module loaded yet.");
            var before = PublishApplication(tab!);
            if (string.Equals(before, targetName, StringComparison.OrdinalIgnoreCase)
                && KeyGuid(PendingApplication(eSpace)) == KeyGuid(targetKey))
            {
                return Scoped(
                    connection,
                    new
                    {
                        Module = module,
                        Application = targetName,
                        Status = "unchanged",
                        Note = $"It publishes into {targetName} already."
                    });
            }

            InContext(
                tab!,
                $"Setting the application {module} publishes into",
                () => SetPublishApplication(tab!, targetName, targetKey),
                wait: true);
            var recorded = SetPendingApplication(tab!, eSpace, targetName, targetKey);
            return Scoped(connection, new
            {
                Module = module,
                Before = string.IsNullOrEmpty(before) ? null : before,
                After = PublishApplication(tab!),
                Status = "retargeted",
                Warning = recorded ? null
                    : $"Service Studio didn't record {targetName} as the application {module}'s first publish creates it in: "
                    + "after that publish, check its application (listModules) and moveModule it there.",
                Note = $"{module} isn't on the server yet (never published), so nothing changed there: its first publish (omlPublish, when the user asks) creates it in "
                    + $"{targetName}. Until then that's only in its Service Studio tab: a copy saved to a file and reopened no longer knows it.",
            });
        }

        var fromName = Reflect.TryGet(found, "ApplicationName") as string;
        var fromKey = Reflect.TryGet(found, "ApplicationKey") ?? others;
        var moduleKey = Reflect.Get(found, "Key") ?? throw new BridgeException($"The server gave no key for {module}.");
        if (KeyGuid(fromKey) == KeyGuid(targetKey))
        {
            return Scoped(
                connection,
                new
                {
                    Module = module,
                    Application = targetName,
                    Status = "unchanged",
                    Note = $"{module} is in {targetName} already."
                });
        }

        if (IsSystem(fromKey))
        {
            throw new BridgeException(
                $"{module} is in {fromName}, a system application: Service Studio doesn't move modules out of one.");
        }

        if (KeyGuid(fromKey) != KeyGuid(others)
            && !modules.Any(
                m => !ReferenceEquals(m, found) && KeyGuid(Reflect.TryGet(m, "ApplicationKey")) == KeyGuid(fromKey)))
        {
            throw new BridgeException(
                $"{module} is the last module of {fromName}: moving it deletes {fromName}, which Service Studio asks about first. "
                + "If the user wants that, they move it in Service Studio (the module's menu on the application's page).");
        }

        var args = new object?[]
        {
            fromKey,
            targetKey,
            Enum.Parse(api.ModuleKind, isExtension ? "Extension" : "Espace"),
            moduleKey,
            null
        };
        if (Run(() => api.Move.Invoke(connection.Provider, args)) is not true)
        {
            throw new BridgeException(
                $"The server didn't move {module} into {targetName}: "
                    + (args[4] == null ? "it gave no reason." : MessageText(args[4])));
        }

        // As Move does: the tabs holding the module publish it into its new application.
        foreach (var open in OpenTabs(connection)
            .Where(t => ModuleGuid(Reflect.TryGet(t, "OwnerESpace")) == KeyGuid(moduleKey)).ToList())
        {
            InContext(
                open,
                $"Setting the application {module} publishes into",
                () => SetPublishApplication(open, targetName, targetKey),
                wait: true);
        }

        var after = Modules(connection).FirstOrDefault(m => KeyGuid(Reflect.TryGet(m, "Key")) == KeyGuid(moduleKey));
        var afterName = Reflect.TryGet(after, "ApplicationName") as string;
        return Scoped(connection, new
        {
            Module = module,
            Before = fromName,
            After = afterName,
            Status = "moved",
            Note = "Moved on the server, as the application page's Move does. The module itself didn't change: nothing was published, and its versions stay as they are.",
            Warning = string.Equals(afterName, targetName, StringComparison.OrdinalIgnoreCase)
                ? null
                : $"The server took the move, but now lists {module} in {afterName ?? "no application"}: check it in Service Studio.",
        });
    }

    /// <summary>
    /// The tab of a module (by name) once it's there and, when kind is given, of that kind; fails after
    /// half a minute.
    /// </summary>
    private static object WaitForTab(Connection connection, string module, string? kind)
    {
        for (var i = 0; i < 120; i++)
        {
            if (OpenTab(connection, module) is { } tab
                && (kind == null || KindName(Reflect.TryGet(Reflect.TryGet(tab, "OwnerESpace"), "ESpaceType")) == kind))
            {
                return tab;
            }

            Thread.Sleep(250);
        }

        throw new BridgeException(
            $"Service Studio didn't open {module}{(kind == null ? string.Empty : $" as {kind}")} within 30 s: look in Service Studio for a message.");
    }
}
