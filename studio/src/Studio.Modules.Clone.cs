using System.Collections;
using System.Reflection;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    private sealed record CloneModuleApi(
        MethodInfo CloneESpace, Type Tab, MethodInfo SetName, MethodInfo Execute, Type Runtime, PropertyInfo AutoClose);

    /// <summary>
    /// Where the application a module publishes into is recorded: the tab's publish details
    /// (IPublishInfoProvider), and, for a module not on the server yet, the application page's
    /// pending modules, which set ESpace.PendingApplicationKey, the key its first upload sends.
    /// </summary>
    private sealed record PublishTargetApi(
        PropertyInfo PublishInfo,
        PropertyInfo OwnerApplicationName,
        PropertyInfo OwnerApplicationKey,
        PropertyInfo PendingApplicationKey,
            MethodInfo HandleNewModule,
            MethodInfo IsPendingModule,
            MethodInfo MovePendingModule);

    private static PublishTargetApi? publishTargetApi;

    /// <summary>
    /// The members Service Studio records a module's application with: Create Module sets the tab's
    /// publish details and registers the new module as pending in its application
    /// (IServerPagePresenter.HandleNewApplicationModule); the application page's Move updates the
    /// publish details, and moves a pending module (MovePendingModule).
    /// </summary>
    private static PublishTargetApi PublishTargetMembers()
    {
        if (publishTargetApi != null)
        {
            return publishTargetApi;
        }

        var tab = Reflect.FindType("ServiceStudio.Presenter.AggregatorPresenter", "ServiceStudio.Presenter");
        var publishInfo =
            tab.GetInterfaces().Select(i => i.GetProperty("PublishInfoProvider")).FirstOrDefault(p => p != null)
            ?? throw new BridgeException("A tab's PublishInfoProvider is missing");
        PropertyInfo Writable(string name) => publishInfo.PropertyType.GetProperty(name) is { CanWrite: true } p
            ? p
            : throw new BridgeException($"IPublishInfoProvider.{name} is missing or read-only");
        var pendingKey =
            Reflect.FindType("ServiceStudio.Model.ESpace", "ServiceStudio.Framework")
                .GetProperty("PendingApplicationKey") is { CanRead: true, CanWrite: true } k
            ? k
            : throw new BridgeException("ESpace.PendingApplicationKey is missing or read-only");
        var page = Reflect.FindType("ServiceStudio.Presenter.IServerPagePresenter", "ServiceStudio.Presenter");
        MethodInfo Method(string name, int parameters) =>
            page.GetMethods().SingleOrDefault(m => m.Name == name && m.GetParameters().Length == parameters)
            ?? throw new BridgeException($"IServerPagePresenter.{name} is missing");
        return publishTargetApi =
            new PublishTargetApi(publishInfo, Writable("OwnerApplicationName"), Writable("OwnerApplicationKey"),
            pendingKey, Method("HandleNewApplicationModule", 3), Method("IsPendingModule", 2), Method(
                "MovePendingModule", 4));
    }

    /// <summary>The application key a module not on the server yet sends with its first upload
    /// (ESpace.PendingApplicationKey).</summary>
    private static object? PendingApplication(object eSpace) =>
        PublishTargetMembers().PendingApplicationKey.GetValue(eSpace);

    /// <summary>
    /// Records, for a module not on the server yet, the application its first upload creates it in,
    /// as Create Module does: registers it as pending there on the window's application page, or
    /// moves it there when it's pending in another one, which sets ESpace.PendingApplicationKey.
    /// Returns whether the key now names that application.
    /// </summary>
    private static bool SetPendingApplication(object tab, object eSpace, string name, object? key)
    {
        var api = PublishTargetMembers();
        var window =
            Reflect.Call(tab, "GetOwnerAggregatorWindow")
            ?? throw new BridgeException("Service Studio's window isn't there.");
        var page =
            Reflect.Get(window, "ServerPagePresenter")
            ?? throw new BridgeException("Service Studio's window has no application page.");
        var moduleKey = Reflect.Get(eSpace, "Key");
        var pending = PendingApplication(eSpace);
        InContext(page, "Recording the application a new module publishes into", () =>
        {
            if (pending != null && api.IsPendingModule.Invoke(page, [pending, moduleKey]) is true)
            {
                api.MovePendingModule.Invoke(page, [pending, key, name, moduleKey]);
            }
            else
            {
                api.HandleNewModule.Invoke(page, [key, name, eSpace]);
            }
        }, wait: true);
        return KeyGuid(PendingApplication(eSpace)) == KeyGuid(key);
    }

    /// <summary>The application a module open in a tab publishes into, by name (empty when none is set).</summary>
    private static string? PublishApplication(object tab)
    {
        var api = PublishTargetMembers();
        return api.OwnerApplicationName.GetValue(api.PublishInfo.GetValue(tab)) as string;
    }

    /// <summary>Sets the application a module open in a tab publishes into (call in the tab's context).</summary>
    private static void SetPublishApplication(object tab, string name, object? key)
    {
        var api = PublishTargetMembers();
        var publishInfo = api.PublishInfo.GetValue(tab);
        api.OwnerApplicationKey.SetValue(publishInfo, key);
        api.OwnerApplicationName.SetValue(publishInfo, name);
    }

    /// <summary>
    /// The server's record of a module argument: for an open module, the one with its key (none
    /// when it was never published); else the one with the key or name given.
    /// </summary>
    private static object? ServerModule(List<object> modules, object? tab, string module, string name)
    {
        if (tab != null)
        {
            var openKey = ModuleGuid(Reflect.TryGet(tab, "OwnerESpace"));
            return modules.FirstOrDefault(m => KeyGuid(Reflect.TryGet(m, "Key")) == openKey);
        }

        return (Guid.TryParse(module.Trim(), out var key)
            ? modules.FirstOrDefault(m => KeyGuid(Reflect.TryGet(m, "Key")) == key) : null)
            ?? modules.FirstOrDefault(
                m => string.Equals(Reflect.TryGet(m, "Name") as string, name, StringComparison.OrdinalIgnoreCase));
    }

    private static CloneModuleApi? cloneModuleApi;

    /// <summary>
    /// The public Service Studio members cloneModule uses: what Module › Clone runs
    /// (IAggregatorPresenter.CloneESpace, here without its file dialog), ESpace.SetName in an undoable
    /// step (Command.Execute) for the name, the one-shot switch that closes the "Module cloned"
    /// message (Runtime.ShouldAutoCloseNextDialog), and the tab's publish details (PublishTargetMembers).
    /// </summary>
    private static CloneModuleApi CloneModuleMembers()
    {
        if (cloneModuleApi != null)
        {
            return cloneModuleApi;
        }

        var eSpace = Reflect.FindType("ServiceStudio.Model.ESpace", "ServiceStudio.Framework");
        var aggregator = Reflect.FindType("ServiceStudio.Presenter.IAggregatorPresenter", "ServiceStudio.Presenter");
        var clone =
            aggregator.GetMethods().SingleOrDefault(m => m.Name == "CloneESpace" && m.GetParameters() is { Length: 4 } p
                && p[0].ParameterType == eSpace && p[1].ParameterType == typeof(bool)
                    && p[2].ParameterType == typeof(bool) && p[3].ParameterType == eSpace.MakeByRefType())
            ?? throw new BridgeException("IAggregatorPresenter.CloneESpace(ESpace, bool, bool, out ESpace) is missing");
        var setName = eSpace.GetMethod("SetName", BindingFlags.Public | BindingFlags.Instance, [typeof(string)])
            ?? throw new BridgeException("ESpace.SetName(string) is missing");
        var execute =
            Reflect.FindType("ServiceStudio.Commands.Command", "ServiceStudio.Framework")
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .SingleOrDefault(
                    m =>
                        m.Name == "Execute" && m.GetParameters() is { Length: 3 } p
                        && p[1].ParameterType == typeof(string) && p[2].ParameterType == typeof(System.Action))
            ?? throw new BridgeException("Command.Execute(context, string, Action) is missing");
        var runtimeType = Reflect.FindType("ServiceStudio.Runtime", "ServiceStudio.Framework");
        _ =
            runtimeType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)
            ?? throw new BridgeException("Runtime.Instance is missing");
        var autoClose =
            runtimeType.GetProperty("ShouldAutoCloseNextDialog") is { CanRead: true, CanWrite: true } property
            ? property
            : throw new BridgeException("Runtime.ShouldAutoCloseNextDialog is missing");

        // The switch answers a message with Close when it has that button or none, else Yes, OK or
        // Cancel: "Module cloned" has to be one it closes.
        foreach (var message in new[] { "Clone", "CloneToIndependentModules" })
        {
            var buttons =
                Reflect.Enumerate(Reflect.TryGet(MessageDefinitionOf(PresenterMessage(message)), "Buttons"))
                    .Select(b => Reflect.TryGet(b, "Type")?.ToString()).ToList();
            if (buttons.Count > 0 && !buttons.Contains("Close") && !buttons.Contains("Ok"))
            {
                throw new BridgeException(
                    "Service Studio's \"Module cloned\" message has buttons oml studio can't close in this build");
            }
        }

        _ = PublishTargetMembers();
        return cloneModuleApi =
            new CloneModuleApi(
                clone,
                Reflect.FindType("ServiceStudio.Presenter.AggregatorPresenter", "ServiceStudio.Presenter"),
            setName, execute, runtimeType, autoClose);
    }

    /// <summary>
    /// Clones a module as Module › Clone does: a copy with a new module key, opened in a new tab,
    /// unsaved. The source is the module open in Service Studio, as the tab has it, or else its
    /// published version, loaded in memory without a tab. The clone gets the name given, through an
    /// undoable rename as its properties do, and the application it publishes into, as Create Module
    /// sets it. Nothing is saved or published.
    /// </summary>
    public static object CloneModule(string? host, string module, string name, string? application)
    {
        var (connection, tab, sourceName) = ResolveOpenModule(host, module);
        var api = CloneModuleMembers();
        var modules = Modules(connection);
        CheckNewModuleName(connection, name, modules);

        var published = ServerModule(modules, tab, module, sourceName);
        if (tab == null && published == null)
        {
            if (module.Contains('/'))
            {
                throw NotOpen(module, connection);
            }

            _ = FindModule(connection, module, modules);
        }

        module = tab != null ? sourceName : Reflect.TryGet(published, "Name") as string ?? sourceName;

        if (tab == null && Reflect.TryGet(published, "Kind")?.ToString() == "Extension")
        {
            throw new BridgeException($"{module} is an extension: Service Studio clones modules only.");
        }

        // The application: the one asked for, else the one the source publishes into.
        var appName = application;
        if (appName == null && tab != null && PublishApplication(tab) is { Length: > 0 } owner)
        {
            appName = owner;
        }

        appName ??= Reflect.TryGet(published, "ApplicationName") as string
            ?? throw new BridgeException(
                $"{module} isn't in an application on the server: pass application, the one the clone publishes into.");
        var app = FindApplication(connection, appName);
        appName = Reflect.TryGet(app, "Name") as string ?? appName;
        var appKey = Reflect.Get(app, "Key");
        var appKind =
            KindName(Reflect.TryGet(ApplicationRecord(connection, ServerPage(connection), app), "ApplicationKind"));

        // Module › Clone runs on the module's tab; a module loaded in memory has none, so any tab of
        // the window runs it, and Service Studio opens the clone in a new tab either way. Checked
        // before the download, which can take a while.
        var runner = tab ?? OpenTabs(connection).FirstOrDefault(api.Tab.IsInstanceOfType)
            ?? throw new BridgeException(
                $"Service Studio clones from a module's tab, and none is open on {connection.Host}: open {module} (openModule) "
                + "or any other module, then try again.");

        object? loaded = null;
        object source;
        string readFrom;
        string? warning = null;
        if (tab != null)
        {
            source =
                Reflect.Get(tab, "OwnerESpace")
                ?? throw new BridgeException($"Service Studio's tab for {module} has no module loaded yet.");
            readFrom = "open in Service Studio, as its tab has it (unsaved changes included)";
            switch (EditSessionOn(source, out var sessionProblem))
            {
                case true:
                    warning =
                        $"Service Studio's MCP server has an edit session (or unmerged changes) on {module}: what it hasn't merged isn't in the clone.";
                    break;
                case null:
                    warning =
                        $"oml studio couldn't check for an edit session on {module} ({sessionProblem}): changes one holds unmerged aren't in the clone.";
                    break;
            }
        }
        else
        {
            var key =
                Reflect.Get(published!, "Key") ?? throw new BridgeException($"The server gave no key for {module}.");
            var (_, bytes) = Run(() => Download(connection, 0, key), timeoutSeconds: 300);
            loaded = Run(() => ElementConsumersMembers().Load.Invoke(null, [bytes, null, null, null, null, null, null]))
                ?? throw new BridgeException($"Service Studio loaded nothing from {module}'s OML.");
            source = loaded;
            readFrom = $"its published version (version {Reflect.TryGet(published, "Version")}), loaded in memory";
        }

        var kind = KindName(Reflect.TryGet(source, "ESpaceType"));
        if (!AllowedModuleKinds(appKind).Contains(kind))
        {
            (loaded as IDisposable)?.Dispose();
            throw new BridgeException(
                $"{appName} is a {appKind} application: it takes {KindList(AllowedModuleKinds(appKind))} modules, not {kind}. "
                + "Pass application: one the clone fits.");
        }

        var runtime =
            Reflect.Static(api.Runtime, "Instance")
            ?? throw new BridgeException("Service Studio hasn't finished starting.");
        object? clone = null;
        var unanswered = false;
        using var lease = TabChange($"Cloning {module}");
        try
        {
            InContext(runner, $"Cloning {module}", () =>
            {
                api.AutoClose.SetValue(runtime, true);
                try
                {
                    var args = new object?[] { source, false, false, null };
                    clone = api.CloneESpace.Invoke(runner, args) ?? args[3];
                }
                finally
                {
                    // Reading it clears it: true here means no message took it.
                    unanswered = api.AutoClose.GetValue(runtime) is true;
                }
            }, wait: true);
        }
        finally
        {
            (loaded as IDisposable)?.Dispose();
            lease.Dispose();
        }

        if (clone == null)
        {
            throw new BridgeException($"Service Studio didn't clone {module}: look in Service Studio for a message.");
        }

        object? cloneTab = null;
        for (var i = 0; i < 120 && cloneTab == null; i++)
        {
            cloneTab =
                OpenTabs(connection).FirstOrDefault(a => ReferenceEquals(Reflect.TryGet(a, "OwnerESpace"), clone));
            if (cloneTab == null)
            {
                Thread.Sleep(250);
            }
        }

        var defaultName = Reflect.TryGet(clone, "Name") as string;
        if (cloneTab == null)
        {
            throw new BridgeException(
                $"Service Studio cloned {module} as {defaultName}, but its tab didn't show within 30 s: look in Service Studio. "
                + $"Rename it {name} in its properties.");
        }

        string? named = null;
        InContext(cloneTab, $"Naming the clone of {module} {name}", () =>
        {
            System.Action rename = () => api.SetName.Invoke(clone, [name]);
            api.Execute.Invoke(null, [Reflect.Call(cloneTab, "GetPresenterContext"), "Name", rename]);
            SetPublishApplication(cloneTab, appName, appKey);
            named = Reflect.TryGet(clone, "Name") as string;
        }, wait: true);
        if (!string.Equals(named, name, StringComparison.Ordinal))
        {
            warning =
                (warning == null ? string.Empty : warning + " ")
                + $"Service Studio named the clone {named}, not {name}: rename it in its properties.";
        }

        // The first upload creates a module in the application its PendingApplicationKey names; the
        // tab's publish details alone leave it in Independent Modules.
        if (!SetPendingApplication(cloneTab, clone, appName, appKey))
        {
            warning =
                (warning == null ? string.Empty : warning + " ")
                + $"Service Studio didn't record {appName} as the application the clone's first publish "
                + "creates it in: after that publish, check its application (listModules) and moveModule it there.";
        }

        return Scoped(connection, new
        {
            Module = named,
            From = module,
            ReadFrom = readFrom,
            Kind = kind,
            Application = appName,
            Status = "cloned",
            Note = "Open in a new Service Studio tab, unsaved, with a new module key: nothing reached the server. Publishing it (omlPublish, when the user asks) "
                + $"creates it in {appName} as a new module, with its own tables for its entities. Until then it's only in Service Studio: closing its tab "
                + "without saving loses it, and a copy saved to a file and reopened no longer knows its application."
                + (unanswered ? string.Empty : " oml studio closed Service Studio's \"Module cloned\" message."),
            Warning = warning,
        });
    }
}
