using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    /// <summary>
    /// Opens a module in Service Studio as Open from environment does: Service Studio downloads it
    /// into a new tab itself, so no file is written. Returns once Service Studio has started.
    /// Without a version, Service Studio picks it, as Open from environment does: the module list's
    /// entry, which is the published version (the latest upload when none is published). With one,
    /// the list entry is copied with that version's fields, which is what Open from environment's
    /// version picker hands the same command.
    /// </summary>
    public static object OpenModule(string? host, string module, string? version)
    {
        var connection = Pick(host);
        var found = FindModule(connection, module);
        var name = Reflect.TryGet(found, "Name") as string ?? module;
        var (wanted, _, versions) =
            version == null ? (null, 0, (List<VersionEntry>?)null) : Select(connection, found, version);

        var tab = OpenTab(connection, name);
        if (tab != null)
        {
            // ESpace.Version is the version id the tab was opened from (0 for a module never uploaded).
            var openId = ToInt(Reflect.TryGet(Reflect.TryGet(tab, "OwnerESpace"), "Version"));
            var openVersion =
                (versions ?? Versions(connection, found)).FirstOrDefault(v => v.VersionId == openId)?.Version;
            if (wanted != null && wanted.VersionId != openId)
            {
                throw new BridgeException(
                    $"{name} is already open in Service Studio, on {(openVersion is { } n ? $"version {n}" : "a version the server doesn't list")}, "
                    + $"not version {wanted.Version}: close its tab in Service Studio, then call openModule again.");
            }

            // Busy with no dialog showing: Service Studio holds a prompt for the tab until it's in front.
            // A module the watch already has (its open in progress) is left to it.
            if (Opening.ContainsKey(name) || !IsHeld(tab))
            {
                return Scoped(connection, new { Module = name, Status = "alreadyOpen", Version = openVersion });
            }

            using (TabChange($"Bringing {name}'s tab forward"))
            {
                OnUiThread(() => Reflect.Call(tab, "Activate"));
            }

            WatchForMissingDependencies(
                name, connection.Host, Reflect.TryGet(found, "Key")?.ToString(), promptOnly: true);
            return Scoped(connection, new
            {
                Module = name,
                Status = "alreadyOpen",
                Version = openVersion,
                Note = "Its tab was busy with no dialog showing, which is how a prompt Service Studio holds until the tab is in front looks, "
                    + "so oml studio brought it to the front. For a few minutes it closes the missing-dependencies prompt there if that's what shows "
                    + "(status lists it under AnsweredPrompts); call status to see anything else that showed (Windows) and whether the tab is still busy (Tabs).",
            });
        }

        var (open, published) = OpenFromEnvironment();
        var info = found;
        var source = published;
        if (wanted != null)
        {
            info = RuntimeHelpers.GetObjectValue(found)!;   // a copy of the boxed ModuleInfo
            foreach (var field in new[]
            {
                "VersionId",
                "Version",
                "IsActive",
                "UploadDate",
                "UploaderUsername",
                "UploaderName",
                "CommitMessage"
            })
            {
                SetMember(info, field, Reflect.Get(wanted.Raw, field), required: field is "VersionId" or "Version");
            }

            if (Reflect.TryGet(wanted.Raw, "IsActive") is not true)
            {
                source = Enum.Parse(published.GetType(), "OtherVersion");
            }
        }

        var window = Reflect.TryGet(connection.Presenter, "TopLevelPresenter") ?? connection.Presenter;

        // forceAggregator: a tab of its own, opened in the background, like the File menu's command.
        // Recorded as being opened before the gate opens again, so a closeModule waits for it.
        using (TabChange($"Opening {name}"))
        {
            InContext(
                window, $"Opening {name}", () => open.Invoke(null, [window, info, true, source, null]), wait: false);
            WatchForMissingDependencies(name, connection.Host, Reflect.TryGet(found, "Key")?.ToString());
        }
        return Scoped(connection, new
        {
            Module = name,
            Status = "opening",
            Version = wanted?.Version ?? ToInt(Reflect.TryGet(found, "Version")),
            Note = "Service Studio is downloading it into a new tab. Wait until Service Studio's own server lists it among the open modules before working on it. "
                + "oml studio cancels the reference check Service Studio runs once it has loaded (\"Getting references from …\"), and closes the "
                + "messages that check shows in the module's tab (the missing-dependencies prompt, a communication error, \"not logged in\") "
                + "as their close button does; status lists each under AnsweredPrompts, with what it said.",
        });
    }

    /// <summary>How a module holds another module's element.</summary>
    private enum Holding
    {
        /// <summary>Not at all.</summary>
        None,

        /// <summary>
        /// Only as a hidden stub: an element, most often an entity, that came in with something that
        /// uses it, such as the type of a referenced action's parameter. It is Hidden, an entity has
        /// only its identifier, and the module can't use it: Manage Dependencies shows it unticked.
        /// </summary>
        Stub,

        /// <summary>Ticked: the module can use it.</summary>
        Ticked,
    }

    /// <summary>
    /// How the open module holds the producer's element, read through the public Model API
    /// (OutSystems.Model, the API applyModelApiCode runs): an element under a reference carries a
    /// global key made of the producer's module key and the element's own key. Service Studio's
    /// IGlobalKey only serializes (newer Model APIs also split it), so its text must contain a form
    /// of each key: the ObjectKey text or the GUID. Every reference is searched, not only the one
    /// named after the producer: the keys alone identify the element, and the reference's name can
    /// differ from the producer's, as (System) does from ServiceCenter (SystemProducer). The key reads
    /// "producerKey*elementKey", and an element's children extend it ("…*elementKey.#IdentifierType"),
    /// so the part after the "*" must be the element's key itself. A match whose Hidden is true is a
    /// stub, not a reference.
    /// </summary>
    private static Holding HowReferenced(object eSpace, object producerKey, object elementKey)
    {
        var espaceInterface =
            eSpace.GetType().GetInterfaces().FirstOrDefault(i => i.FullName == "OutSystems.Model.IESpace")
            ?? throw new BridgeException("the module doesn't implement the Model API's IESpace");
        var signature = espaceInterface.Assembly.GetType("OutSystems.Model.IObjectSignature")
            ?? throw new BridgeException("OutSystems.Model.IObjectSignature is missing");
        var descendants =
            (signature.GetMethod("GetAllDescendantsOfType")
            ?? throw new BridgeException("IObjectSignature.GetAllDescendantsOfType is missing"))
            .MakeGenericMethod(signature);
        var globalKey = GlobalKeyProperty(signature);
        var owner = globalKey.DeclaringType ?? signature;
        var serialize =
            espaceInterface.Assembly.GetType("OutSystems.Model.IGlobalKey")?.GetMethod(
                "SerializeToString", Type.EmptyTypes);
        string Text(object? key) =>
            key == null ? string.Empty : (serialize?.Invoke(key, null) as string ?? key.ToString() ?? string.Empty);
        string[] Forms(object key) => new[]
        {
            key.ToString(),
            KeyId(key)
        }.Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).Distinct().ToArray();
        var producerForms = Forms(producerKey);
        var elementForms = Forms(elementKey);

        var references = Reflect.Enumerate(
            (new[]
            {
                espaceInterface
            }.Concat(espaceInterface.GetInterfaces()).Select(t => t.GetProperty("References"))
                .FirstOrDefault(p => p != null)
                ?? throw new BridgeException("IESpace.References is missing")).GetValue(eSpace));
        var stub = false;
        foreach (var reference in references)
        {
            foreach (var item in Reflect.Enumerate(descendants.Invoke(reference, null)).Where(owner.IsInstanceOfType))
            {
                var text = Text(globalKey.GetValue(item));
                var star = text.LastIndexOf('*');
                var own = star < 0 ? text : text[(star + 1)..];
                if (producerForms.Any(f => text.Contains(f, StringComparison.OrdinalIgnoreCase))
                    && elementForms.Any(f => string.Equals(own, f, StringComparison.OrdinalIgnoreCase)))
                {
                    // Every element Service Studio puts under a reference (ServiceStudio.Model's
                    // Reference* classes) has a public Hidden, from ITopLevelReferenceElement; the
                    // V1 interfaces don't declare it in this build. Anything without it reads null.
                    if (Reflect.TryGet(item, "Hidden") is true)
                    {
                        stub = true;
                        continue;
                    }

                    return Holding.Ticked;
                }
            }
        }

        return stub ? Holding.Stub : Holding.None;
    }

    /// <summary>
    /// Service Studio's own MCP server keeps its edit sessions in an IOmlSessionState singleton in its
    /// service container, keyed by the module's InstanceId (ServiceStudio.Mcp isn't obfuscated).
    /// </summary>
    private static (Type Host, FieldInfo App, Type State) McpSessionStateMembers()
    {
        var host = Reflect.FindType("ServiceStudio.Mcp.Host.McpServerHost", "ServiceStudio.Mcp");
        var app =
            host.GetField("app", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new BridgeException("McpServerHost.app is missing");
        var state = Reflect.FindType("ServiceStudio.Mcp.Oml.IOmlSessionState", "ServiceStudio.Mcp");
        _ = state.GetMethod("GetOrCreate") ?? throw new BridgeException("IOmlSessionState.GetOrCreate is missing");
        _ = host.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)
            ?? throw new BridgeException("McpServerHost.Current is missing");
        var entry = Reflect.FindType("ServiceStudio.Mcp.Oml.OmlSessionEntry", "ServiceStudio.Mcp");
        foreach (var member in new[] { "IsOpen", "HasUnmergedChanges" })
        {
            _ = (entry.GetProperty(member, BindingFlags.Public | BindingFlags.Instance) as MemberInfo
                    ?? entry.GetField(member, BindingFlags.Public | BindingFlags.Instance))
                ?? throw new BridgeException($"OmlSessionEntry.{member} is missing");
        }

        return (host, app, state);
    }

    /// <summary>
    /// Whether Service Studio's own MCP server has an edit session open, or unmerged changes, on this
    /// module; null, with the reason, when this build doesn't let oml studio see it.
    /// </summary>
    private static bool? EditSessionOn(object eSpace, out string? problem) =>
        McpSession(eSpace, out problem) is { } session ? session.Open || session.Unmerged : null;

    /// <summary>
    /// Whether Service Studio's own MCP server has an edit session open on this module, and whether it
    /// has changes from applyModelApiCode that aren't merged; null, with the reason, when this build
    /// doesn't let oml studio see it.
    /// </summary>
    private static (bool Open, bool Unmerged)? McpSession(object eSpace, out string? problem)
    {
        problem = null;
        try
        {
            var (hostType, appField, stateType) = McpSessionStateMembers();
            var host = hostType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (host == null || appField.GetValue(host) is not { } app)
            {
                return (false, false);   // the MCP server hasn't started: it has no sessions
            }

            var services =
                Reflect.Get(app, "Services") as IServiceProvider
                ?? throw new BridgeException("the MCP server has no service container");
            var state =
                services.GetService(stateType) ?? throw new BridgeException("the MCP server has no session state");
            var id = Reflect.Get(eSpace, "InstanceId") ?? throw new BridgeException("the module has no InstanceId");
            // GetOrCreate is what every one of its tools calls; a new entry is empty and closed.
            var entry = Reflect.Call(state, "GetOrCreate", id);
            return (Reflect.TryGet(entry, "IsOpen") is true, Reflect.TryGet(entry, "HasUnmergedChanges") is true);
        }
        catch (Exception ex)
        {
            problem = Reflect.Unwrap(ex).Message;
            return null;
        }
    }

    /// <summary>The GlobalKey property, on IObjectSignature or its interfaces, else on IModelObject.</summary>
    private static PropertyInfo GlobalKeyProperty(Type signature)
    {
        PropertyInfo? Find(Type? type) =>
            type == null ? null : new[]
            {
                type
            }.Concat(type.GetInterfaces()).Select(t => t.GetProperty("GlobalKey")).FirstOrDefault(p => p != null);
        var modelObject = signature.Assembly.GetType("OutSystems.Model.IModelObject")
            ?? AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("OutSystems.Model.IModelObject"))
                .FirstOrDefault(t => t != null);
        return Find(signature) ?? Find(modelObject)
            ?? throw new BridgeException("the Model API's GlobalKey is missing");
    }

    /// <summary>The Model API members HowReferenced reads (OutSystems.Model.V1), for status to check without a
    /// module.</summary>
    private static void ReferenceCheckMembers()
    {
        var espace = Reflect.FindType("OutSystems.Model.IESpace", "OutSystems.Model.V1");
        Type ModelType(string name) => espace.Assembly.GetType(name) ?? throw new BridgeException($"{name} is missing");
        bool Has(Type type, string property) => new[]
        {
            type
        }.Concat(type.GetInterfaces()).Any(t => t.GetProperty(property) != null);
        _ = GlobalKeyProperty(ModelType("OutSystems.Model.IObjectSignature"));
        if (!Has(espace, "References")
            || ModelType("OutSystems.Model.IObjectSignature").GetMethod("GetAllDescendantsOfType") == null
            || ModelType("OutSystems.Model.IGlobalKey").GetMethod("SerializeToString", Type.EmptyTypes) == null
            || Reflect.FindType("ServiceStudio.Model.Interfaces.ITopLevelReferenceElement", "ServiceStudio.Framework")
                .GetProperty("Hidden") == null)
        {
            throw new BridgeException("a Model API member addDependency reads to check the reference is missing");
        }
    }

    /// <summary>What openModule needs beyond the command: another version's source, the ModuleInfo fields it sets, and
    /// the open module's version id.</summary>
    private static void OpenModuleMembers()
    {
        var (open, published) = OpenFromEnvironment();
        _ = Enum.Parse(published.GetType(), "OtherVersion");
        var moduleInfo = open.GetParameters()[1].ParameterType;
        if (moduleInfo.GetField("VersionId") == null || moduleInfo.GetField("Version") == null
            || Reflect.FindType("ServiceStudio.Model.ESpace", "ServiceStudio.Framework").GetProperty("Version") == null)
        {
            throw new BridgeException("a member openModule reads to pick or report a version is missing");
        }
    }

    /// <summary>Open from environment's public command, DownloadAndOpen.OpenModuleFromEnvironment, and the source it
    /// reports.</summary>
    private static (MethodInfo Open, object Source) OpenFromEnvironment() =>
        (Reflect.FindType("ServiceStudio.Presenter.Commands.DownloadAndOpen", "ServiceStudio.Presenter")
                .GetMethod("OpenModuleFromEnvironment", BindingFlags.Public | BindingFlags.Static)
                ?? throw new BridgeException("DownloadAndOpen.OpenModuleFromEnvironment is missing"),
            Enum.Parse(
                Reflect.FindType("ServiceStudio.Framework.ESpaceOpenedFromSource", "ServiceStudio.Framework"),
                "PublishedVersion"));

    /// <summary>
    /// Whether this Service Studio build has what the tools that drive it need: "ok", or what's
    /// missing. Service Studio updates itself, so status says it before a tool fails.
    /// </summary>
    private static object Capabilities()
    {
        static string Check(Action resolve)
        {
            try
            {
                resolve();
                return "ok";
            }
            catch (Exception ex)
            {
                return Reflect.Unwrap(ex).Message;
            }
        }

        var (api, problem) = ManageDependencies();
        string addDependency;
        if (api != null)
        {
            addDependency = "ok";
        }
        else
        {
            var fallback = Check(() => AddDependencyRoutine());
            addDependency = fallback == "ok"
                ? $"ok, through the fallback routine (the public route changed in this build: {problem})"
                : $"unavailable in this Service Studio build ({problem}; fallback: {fallback})";
        }

        return new
        {
            OpenModule = Check(OpenModuleMembers),
            CloseModule = Check(() => CloseMembers()),
            CloseDialog = Check(CloseDialogMembers),
            AddDependency = addDependency,
            // addDependency refuses while Service Studio's MCP server has a session on the module.
            EditSessionCheck = Check(() => McpSessionStateMembers()),
            // addDependency reads the module before and after, so it never reports a dependency it didn't add.
            ReferenceCheck = Check(ReferenceCheckMembers),
            LayoutFlows = Check(() => LayoutMembers()),
            // openModule closes the missing-dependencies prompt, and waits name the dialog in their way.
            DialogWatch = Check(DialogMembers),
            // uploadModules runs Service Studio's own Upload command.
            Upload = Check(UploadMembers),
            // getElementConsumers loads the producer and asks the server about one of its elements.
            ElementConsumers = Check(() => ElementConsumersMembers()),
            // With countUsages or part, it searches each consumer as Find Usages in all Modules does.
            UsageCount = Check(() => UsageMembers()),
            // listApplications and listModules report Studio's own ownership predicates (StudioFlags).
            Ownership = OwnershipStatus(),
            // createApplication and updateApplication run Service Studio's application commands.
            Applications = Check(() => ApplicationMembers()),
            // createModule runs the Create Module dialog's commands; cloneModule what Module › Clone runs;
            // convertModule the Module › Convert ones.
            CreateModule = Check(() => CreateModuleMembers()),
            CloneModule = Check(() => CloneModuleMembers()),
            // moveModule makes the server call the application page's Move makes.
            MoveModule = Check(() => MoveModuleMembers()),
            ConvertModule = Check(() => ConvertModuleMembers()),
            // setReferenceTenantIdentifier sets a property of Service Studio's own model object for a referenced
            // entity.
            ReferenceTenantIdentifier = Check(() => ReferenceEntityMembers()),
            // getTrueChange reads Service Studio's own Verify messages; checkJavaScript asks its JavaScript checker.
            TrueChange = Check(() => VerifyMembers()),
            JavaScriptCheck = Check(() => ScriptMembers()),
            // getApplicationApi and listChanges call the provider's read members (and the application service's details
            // and URL): each checked where it is called, and a body that only throws NotImplementedException counts as
            // missing. A member a tool does without at run time (it asks every application, gives no description...) is
            // "ok, with less: ...".
            ApplicationApi = FeedStatus(),
            // pull takes extensions out of the application package.
            AppDownload = Check(
                () =>
                    _ = Reflect.FindType(
                            "ServiceStudio.ServerCommunications.ServiceCenter.DownloadService",
                            "ServiceStudio.ServerCommunications.ServiceCenter")
                        .GetMethod("DownloadApplication")
                    ?? throw new BridgeException("DownloadService.DownloadApplication is missing")),
        };
    }
}
