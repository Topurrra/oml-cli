using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    /// <summary>
    /// Adds a dependency on a producer's public element to a module open in Service Studio, as
    /// Search in other modules › Add dependency does, with the same steps. The change is an unsaved
    /// edit of the open module (one undoable "Add Dependency" command): nothing is saved or published.
    /// </summary>
    public static object AddDependency(string? host, string module, string element, string? producer, string? kind)
    {
        var (connection, tab, name) = ResolveOpenModule(host, module);
        if (tab == null)
        {
            throw NotOpen(module, connection);
        }

        module = name;
        var eSpace =
            Reflect.Get(tab, "OwnerESpace")
            ?? throw new BridgeException($"Service Studio's tab for {module} has no module loaded yet.");
        var moduleKey = KeyId(Reflect.TryGet(eSpace, "Key"));

        // Service Studio's own MCP server merges a working copy with a two-way Compare-and-Merge
        // that keeps the working copy's side: a dependency added to the live module while one is
        // checked out would be merged away. One added before startOmlEditSession is in its snapshot.
        string? sessionWarning = null;
        switch (EditSessionOn(eSpace, out var sessionProblem))
        {
            case true:
                throw new BridgeException(
                    $"Service Studio's MCP server has an edit session (or unmerged changes) on {module}. "
                    + "Its omlMerge keeps the working copy's side, which doesn't have this dependency, so the next merge would remove it. "
                    + "Merge what the session holds (omlMerge), end it (endOmlEditSession), call addDependency again, then start a new "
                    + "session: its snapshot includes the dependency.");
            case null:
                sessionWarning =
                    $"oml studio couldn't check for an edit session on {module} ({sessionProblem}). If one is open, "
                    + "its next omlMerge removes this dependency: end it and start a new one.";
                break;
        }

        var matches = PublicElementsNamed(connection, element, producer, kind)
            .Where(e => KeyId(Reflect.TryGet(e, "ApplicationKey")) != moduleKey)
            .ToList();
        if (matches.Count == 0)
        {
            throw new BridgeException($"No other module exposes a public element named {element}"
                + (kind != null ? $" of kind {kind}" : string.Empty)
                    + (producer != null ? $" in {producer}" : string.Empty)
                + ". searchPublicElements finds names that are close.");
        }

        if (matches.Count > 1)
        {
            throw new BridgeException(
                $"{matches.Count} public elements match: {string.Join("; ", matches.Select(DescribeElement))}. "
                + "Ask the user which one, then pass its producer (and kind, if one producer has several).");
        }

        var match = matches[0];
        var producerName = ProducerName(match) ?? string.Empty;
        var label = $"Adding {element} from {producerName} to {module}";
        var producerKey =
            Reflect.Get(match, "ApplicationKey")
            ?? throw new BridgeException("The public element has no producer key.");
        var elementKey = Reflect.Get(match, "Key") ?? throw new BridgeException("The public element has no key.");
        var warnings = new List<string>();
        if (sessionWarning != null)
        {
            warnings.Add(sessionWarning);
        }

        // The module is read before and after through the public Model API: Service Studio's routine
        // can report an element as added that the module can't use (a client action in a Service
        // module), which it then leaves out. A hidden stub counts as not referenced, both ways.
        string? verifyProblem = null;
        Holding? Referenced()
        {
            try
            {
                return HowReferenced(eSpace, producerKey, elementKey);
            }
            catch (Exception ex)
            {
                verifyProblem = Reflect.Unwrap(ex).Message;
                return null;
            }
        }

        Holding? before = null, after = null;

        // Outcome codes, as the fallback routine's enum declares them: added, element not found, broken dependencies,
        // not public.
        int outcome;
        var (api, problem) = ManageDependencies();
        if (api != null)
        {
            var added = false;
            InContext(tab, label, () =>
            {
                before = Referenced();
                if (before == Holding.Ticked)
                {
                    return;
                }

                added = AddThroughManageDependencies(api, tab, eSpace, producerKey, elementKey);
                after = Referenced();
            }, wait: true);
            outcome = added ? 0 : 1;
        }
        else
        {
            Log.Info(
                $"addDependency: the public route isn't there in this Service Studio build ({problem}); using the fallback routine");
            var routine = AddDependencyRoutine();
            var elementType = routine.GetParameters()[2].ParameterType.GetGenericArguments()[0];
            var request = Activator.CreateInstance(elementType)!;
            // Keys as Service Studio's own dialog passes them: ObjectKey text, parsed back on its side.
            SetMember(request, "elementKey", Reflect.Get(match, "Key")?.ToString());
            SetMember(request, "producerKey", Reflect.Get(match, "ApplicationKey")?.ToString());
            SetMember(request, "name", Reflect.TryGet(match, "Name") as string, required: false);
            // The service's own name for the producer (ServiceCenter, not (System)), as the routine received it before.
            SetMember(request, "producerName", Reflect.TryGet(match, "ApplicationName") as string, required: false);
            var requests = Array.CreateInstance(elementType, 1);
            requests.SetValue(request, 0);

            object? result = null;
            InContext(tab, label, () =>
            {
                before = Referenced();
                if (before == Holding.Ticked)
                {
                    return;
                }

                result = routine.Invoke(null, [tab, eSpace, requests]);
                after = Referenced();
            }, wait: true);
            outcome = result == null ? -1 : Convert.ToInt32(result, CultureInfo.InvariantCulture);
        }

        if (before == Holding.Ticked)
        {
            return Scoped(connection, new
            {
                Module = module,
                AlreadyReferenced = DescribeElement(match),
                Note = "Nothing changed: the module already references it.",
                Warning = warnings.Count > 0 ? string.Join(" ", warnings) : null,
            });
        }

        if (outcome == 0 && after == Holding.Stub)
        {
            throw new BridgeException(
                $"Service Studio took the request, but {module} still holds {DescribeElement(match)} only as a hidden stub "
                + "(it came in as the type of something the module uses, such as a referenced action's parameter), so the module can't use it. "
                + "Tick it in Manage Dependencies, and tell oml's maintainers this build needs another way to add it.");
        }

        if (outcome == 0 && after == Holding.None)
        {
            throw new BridgeException(
                $"Service Studio took the request, but {module} doesn't reference {DescribeElement(match)} afterwards, so nothing was added: "
                + $"{module} can't use that element (a Service or library module can't reference client actions, screens or blocks, for one). "
                + "Choose another element, or try it in Manage Dependencies to see Service Studio's reason.");
        }

        if (outcome == 0 && after == null)
        {
            warnings.Add(
                $"oml studio couldn't check that {module} now references it ({verifyProblem}): look in Manage Dependencies.");
        }

        return outcome switch
        {
            0 => Scoped(connection, new
            {
                Module = module,
                Added = DescribeElement(match),
                Note = (before == Holding.Stub
                    ? "It was only a hidden stub before (no attributes or records); now it's ticked. " : string.Empty)
                    + "Unsaved in Service Studio. Start the edit session now: its snapshot includes this dependency, and omlMerge keeps it.",
                Warning = warnings.Count > 0 ? string.Join(" ", warnings) : null,
            }),
            1 => throw new BridgeException(
                $"Service Studio couldn't find {DescribeElement(match)} among what {module} can reference."),
            2 => throw new BridgeException(
                $"Service Studio couldn't add {DescribeElement(match)}: the producer's dependencies are broken. Fix or refresh them in Manage Dependencies."),
            3 => throw new BridgeException($"{DescribeElement(match)} isn't a public element {module} can use."),
            var other => throw new BridgeException(
                $"Service Studio's add-dependency routine answered {other}, which oml studio doesn't know. Check Manage Dependencies in Service Studio."),
        };
    }

    /// <summary>
    /// The public Service Studio members addDependency uses. Public names survive Service Studio's
    /// obfuscation, which renames only internal and private members, and its own MCP server relies on
    /// ReferencesManager and Command the same way, so these change far less often between builds.
    /// </summary>
    private sealed record ManageDependenciesApi(
        ConstructorInfo NewManager,
        MethodInfo InitializeAddReferences,
        MethodInfo Commit,
        ConstructorInfo NewPresenter,
        Func<object> NewView,
        object ShowAll,
        MethodInfo ExecuteReadOnly);

    private static (ManageDependenciesApi? Api, string? Problem)? manageDependencies;

    /// <summary>Resolves the public route once; Problem says what this Service Studio build lacks.</summary>
    private static (ManageDependenciesApi? Api, string? Problem) ManageDependencies()
    {
        if (manageDependencies is { } known)
        {
            return known;
        }

        try
        {
            var presenterAssembly =
                Reflect.FindType("ServiceStudio.Presenter.RuntimeImplementation", "ServiceStudio.Presenter").Assembly;
            Type Need(string name) =>
                presenterAssembly.GetType(name) ?? throw new BridgeException($"{name} is missing");
            var managerType = Need("ServiceStudio.Presenter.AddRemoveReferences.ReferencesManager");
            var presenterType = Need("ServiceStudio.Presenter.AddRemoveReferencesPresenter");
            var viewInterface = Reflect.FindType("ServiceStudio.View.IAddRemoveReferencesView", "ServiceStudio.View");
            var providerInterface =
                Reflect.FindType("ServiceStudio.View.IViewImplementationProvider", "ServiceStudio.View");
            var providerType = Reflect.FindType("ServiceStudio.View.ViewImplementationProvider", "ServiceStudio.View");
            var createView = (providerInterface.GetMethod("CreateView", Type.EmptyTypes)
                ?? throw new BridgeException("IViewImplementationProvider.CreateView is missing"))
                    .MakeGenericMethod(viewInterface);
            var command = Reflect.FindType("ServiceStudio.Commands.Command", "ServiceStudio.Framework");
            MethodInfo Method(Type type, string name) =>
                type.GetMethod(name, BindingFlags.Public | BindingFlags.Instance)
                    ?? throw new BridgeException($"{type.Name}.{name} is missing");

            var api = new ManageDependenciesApi(
                // ReferencesManager(ITopLevelPresenter, ESpace, bool skipInitialization, CancellationToken,
                // IApplicationInformationService, IReferencesService, DecorationCache)
                managerType.GetConstructors()
                    .Single(
                        c =>
                            c.GetParameters() is { Length: 7 } p && p[2].ParameterType == typeof(bool)
                            && p[3].ParameterType == typeof(CancellationToken)),
                Method(managerType, "InitializeAddReferences"),
                Method(managerType, "CommitRefreshReferences"),
                // AddRemoveReferencesPresenter(string id, IAggregatorPresenter, IAddRemoveReferencesView,
                // ReferencesManager, ObjectKey initialReferenceKey, bool withLoadedRefs, ReferenceListMode)
                presenterType.GetConstructors()
                    .Single(
                        c =>
                            c.GetParameters() is { Length: 7 } p && p[0].ParameterType == typeof(string)
                            && p[2].ParameterType == viewInterface),
                () =>
                    createView.Invoke(
                        Reflect.Static(providerType, "Instance")
                            ?? throw new BridgeException("Service Studio has no view provider yet."),
                        null)!,
                Enum.Parse(Reflect.FindType("ServiceStudio.View.ReferenceListMode", "ServiceStudio.View"), "ShowAll"),
                command.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Single(
                        m =>
                            m.Name == "ExecuteReadOnly" && m.GetParameters() is { Length: 5 } p
                            && p[2].ParameterType == typeof(Action)));
            known = (api, null);
        }
        catch (Exception ex)
        {
            known = (null, Reflect.Unwrap(ex).Message);
        }

        manageDependencies = known;
        return known;
    }

    /// <summary>
    /// Service Studio's Add dependency, step by step: load the producer into a ReferencesManager, tick
    /// the element in a Manage Dependencies presenter that's never shown, and commit, which is one
    /// undoable command. False when the producer or the element isn't among what the module can reference.
    /// </summary>
    private static bool AddThroughManageDependencies(
        ManageDependenciesApi api, object tab, object eSpace, object producerKey, object elementKey)
    {
        var manager = api.NewManager.Invoke([tab, eSpace, true, CancellationToken.None, null, null, null]);
        try
        {
            var producers = Array.CreateInstance(producerKey.GetType(), 1);
            producers.SetValue(producerKey, 0);
            api.InitializeAddReferences.Invoke(manager, [CancellationToken.None, producers]);
            var presenter =
                api.NewPresenter.Invoke(["AddRemoveReferences", tab, api.NewView(), manager, null, true, api.ShowAll]);
            try
            {
                var ticked = false;
                Action tick = () =>
                {
                    var producer = Reflect.Call(presenter, "FindProducerMatch", producerKey);
                    if (producer == null)
                    {
                        return;
                    }

                    var tree =
                        Reflect.Get(presenter, "ReferenceTreePresenter")
                        ?? throw new BridgeException("The Manage Dependencies presenter has no tree.");
                    // AddRoots takes the matches themselves or their tree folders: the overload for the match.
                    var addRoots = tree.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance).First(m =>
                        m.Name == "AddRoots"
                        && m.GetParameters() is [{ ParameterType: { IsGenericType: true } list }]
                        && list.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                        && list.GetGenericArguments()[0].IsInstanceOfType(producer));
                    var roots =
                        Array.CreateInstance(addRoots.GetParameters()[0].ParameterType.GetGenericArguments()[0], 1);
                    roots.SetValue(producer, 0);
                    addRoots.Invoke(tree, [roots]);

                    var target = Reflect.Call(presenter, "FindMatchElementByKey", producer, elementKey);
                    if (target != null)
                    {
                        Reflect.Call(presenter, "SetIsChecked", target, true);
                        ticked = true;
                    }
                };
                api.ExecuteReadOnly.Invoke(
                    null, [Reflect.Call(tab, "GetPresenterContext"), "Add Dependency", tick, false, false]);
                if (ticked)
                {
                    api.Commit.Invoke(manager, ["Add Dependency"]);
                }

                return ticked;
            }
            finally
            {
                (presenter as IDisposable)?.Dispose();
            }
        }
        finally
        {
            (manager as IDisposable)?.Dispose();
        }
    }

    private static MethodInfo? addDependencyRoutine;

    /// <summary>
    /// The fallback: Service Studio's internal routine behind Search in other modules › Add dependency.
    /// Its name is obfuscated and may change between builds, so it's found by its shape: static,
    /// returning an enum, taking (IAggregatorPresenter, ESpace, IEnumerable&lt;ElementProperties&gt;).
    /// </summary>
    private static MethodInfo AddDependencyRoutine()
    {
        if (addDependencyRoutine != null)
        {
            return addDependencyRoutine;
        }

        var assembly =
            Reflect.FindType("ServiceStudio.Presenter.RuntimeImplementation", "ServiceStudio.Presenter").Assembly;
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t != null).Select(t => t!).ToArray();
        }

        var found = types
            .SelectMany(
                t =>
                    t.GetMethods(
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(m => m.ReturnType.IsEnum)
            .Where(m =>
            {
                var p = m.GetParameters();
                return p.Length == 3
                    && p[0].ParameterType.Name == "IAggregatorPresenter"
                    && p[1].ParameterType.Name == "ESpace"
                    && p[2].ParameterType.IsGenericType
                    && p[2].ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                    && p[2].ParameterType.GetGenericArguments()[0].Name == "ElementProperties";
            })
            .ToList();
        if (found.Count != 1)
        {
            throw new BridgeException(
                $"This Service Studio build doesn't have the add-dependency routine oml studio knows ({found.Count} candidates). Add the dependency in Manage Dependencies.");
        }

        return addDependencyRoutine = found[0];
    }
}
