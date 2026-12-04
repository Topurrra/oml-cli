using System.Globalization;
using System.Reflection;

namespace ServiceStudioBridge;

/// <summary>
/// Two read-only views of the environment that Service Studio's own services answer, both on the connection oml studio
/// already has: what an application exposes, who uses it and what it uses (getApplicationApi), and what was published lately and by whom
/// (listChanges). Members are looked up by name when a call is made: a build that renamed one fails that call with the
/// member named (and status says so under Capabilities), it never takes Service Studio down.
/// </summary>
internal static partial class Studio
{
    private static readonly string[] ModuleRowFields = ["Name", "ApplicationName", "Kind", "ESpaceKind", "Version", "VersionId", "UploadDate", "UploaderUsername", "UploaderName", "CommitMessage", "IsActive"];

    /// <summary>
    /// The members getApplicationApi and listChanges call on the connection's provider (ServerCommunicationsProvider, name and
    /// parameter count). The ServiceCenter services behind Provider.ApplicationManagementService and Provider.PublishService
    /// declare the same four, but in Service Studio 11.55 their bodies only throw NotImplementedException: the provider's own
    /// (WebServicesServerCommunicationsProvider) are the ones that ask the server.
    /// </summary>
    private static readonly (string Name, int Parameters, string Tool)[] ProviderFeedCalls =
        [("GetApplicationAPI", 1, ApiTool), ("GetApplicationConsumedAPI", 1, ApiTool), ("ListCommits", 3, ChangesTool), ("GetDeveloperOperations", 1, ChangesTool)];

    /// <summary>
    /// The members getApplicationApi calls on Provider.ApplicationManagementService (they answer there). Fallback: what
    /// getApplicationApi does without the member (null: it can't answer that part), so a build without it is degraded, not off.
    /// </summary>
    private static readonly (string Name, int Parameters, string? Fallback)[] ServiceFeedCalls =
    [
        ("GetApplicationDetails", 1, null),
        ("GetApplicationUrl", 2, null),
        ("GetApplicationDependenciesDetails", 1, "getApplicationApi then asks every application for consumes, under its deadline, and can't complete ConsumedBy or Consumes from the dependency graph: each says so under problems, exit 1"),
    ];

    private const string ApiTool = "getApplicationApi";
    private const string ChangesTool = "listChanges";

    /// <summary>The provider class Service Studio asks the server through (ServerCommunicationsProvider's implementation in 11.55).</summary>
    private const string WebServicesProvider = "WebServicesServerCommunicationsProvider";

    /// <summary>
    /// The members getApplicationApi and listChanges call, to check without a call: "ok"; "ok, with less: ..." naming each
    /// member a tool does without at run time (and what it does instead); or, thrown, the first member a tool needs that is
    /// missing or only throws, with the tool that calls it.
    /// Each is checked where it is called: declared on the type the call goes through, and, in the class the call reaches
    /// (each signed-in window's own provider and application service, else WebServicesServerCommunicationsProvider and
    /// ServiceCenter's ApplicationManagementService by name), a body that does more than throw NotImplementedException (a
    /// declared stub is no answer). Never every subclass: one Service Studio does not use (offline, test) may well throw.
    /// </summary>
    private static string FeedMembers()
    {
        var provider = Reflect.FindType("ServiceStudio.ServerCommunications.ServerCommunicationsProvider", "ServiceStudio.ServerCommunications");
        var service = Reflect.FindType("ServiceStudio.ServerCommunications.API.IApplicationManagementService", "ServiceStudio.ServerCommunications.API");
        List<object> live = [];
        try
        {
            // A window not signed in yet has no provider: it is left out, never a reason to call the feed off.
            live = Connections().Select(c => c.Provider).Where(p => p != null).ToList();
        }
        catch (Exception ex)
        {
            Log.Info($"No connection's provider for the check: {Reflect.Unwrap(ex).Message}");
        }

        var serviceImplementations = live.Select(p => Reflect.TryGet(p, "ApplicationManagementService")?.GetType()).OfType<Type>().Distinct().ToList();
        if (serviceImplementations.Count == 0)
        {
            try
            {
                if (Type.GetType("ServiceStudio.ServerCommunications.ServiceCenter.ApplicationManagementService, ServiceStudio.ServerCommunications.ServiceCenter") is { } named)
                {
                    serviceImplementations.Add(named);
                }
            }
            catch (Exception ex)
            {
                Log.Info($"ApplicationManagementService's implementation couldn't be loaded for the check: {Reflect.Unwrap(ex).Message}");
            }
        }

        var implementations = ProviderImplementations(provider, live, WebServicesProvider);
        var degraded = FeedMembersOf(provider, implementations, service, serviceImplementations);
        var less = degraded.Count > 0 ? $"; with less: {string.Join("; ", degraded)}" : "";
        if (implementations.Count == 0)
        {
            // A verdict that starts with "ok" reads as working (oml's canary: degraded, not off), not checked.
            return $"ok, but not checked: no window is signed in and this build has no {WebServicesProvider} loaded, so which class "
                + $"getApplicationApi and listChanges reach is unknown (the calls are declared). Sign in to an environment in Service Studio, then ask for status again{less}.";
        }

        return degraded.Count > 0 ? $"ok, with less: {string.Join("; ", degraded)}." : "ok";
    }

    /// <summary>FeedMembers as status shows it: its verdict, or what it threw.</summary>
    private static string FeedStatus()
    {
        try
        {
            return FeedMembers();
        }
        catch (Exception ex)
        {
            return Reflect.Unwrap(ex).Message;
        }
    }

    /// <summary>
    /// The provider classes the feed calls reach: the runtime type of each connection's provider when a window has one, else
    /// the class named name (in the provider's assembly first, then the others loaded); empty when neither is there.
    /// </summary>
    private static List<Type> ProviderImplementations(Type provider, IEnumerable<object> liveProviders, string name)
    {
        var live = liveProviders.Where(p => p != null).Select(p => p.GetType()).Distinct().ToList();
        if (live.Count > 0)
        {
            return live;
        }

        bool Named(Type t) => t.Name == name && t.IsClass && !t.IsAbstract && provider.IsAssignableFrom(t);
        var named = LoadableTypes(provider.Assembly).Where(Named).ToList();
        if (named.Count == 0)
        {
            named = AppDomain.CurrentDomain.GetAssemblies().Where(a => a != provider.Assembly && !a.IsDynamic).SelectMany(LoadableTypes).Where(Named).Distinct().ToList();
        }

        return named;
    }

    /// <summary>
    /// The check behind FeedMembers, on the types given: the provider declares each call and none of its implementations
    /// only throws NotImplementedException; the same for the application service's calls and the service's implementations.
    /// A member a tool needs throws, naming the tool; the members a tool does without at run time are returned (degraded), each
    /// with what the tool does instead.
    /// </summary>
    private static List<string> FeedMembersOf(Type provider, IReadOnlyList<Type> providerImplementations, Type service, IReadOnlyList<Type> serviceImplementations)
    {
        foreach (var (name, count, tool) in ProviderFeedCalls)
        {
            _ = MethodOf(provider, name, count) ?? throw new BridgeException($"{provider.Name}.{name} is missing ({tool} calls it)");
            foreach (var implementation in providerImplementations)
            {
                if (MethodOf(implementation, name, count) is { } method && ThrowsNotImplemented(method))
                {
                    throw new BridgeException($"{implementation.Name}.{name} only throws NotImplementedException in this Service Studio build ({tool} calls it)");
                }
            }
        }

        var degraded = new List<string>();
        foreach (var (name, count, fallback) in ServiceFeedCalls)
        {
            string? Unusable()
            {
                if (MethodOf(service, name, count) is not { } declared)
                {
                    return $"{service.Name}.{name} is missing";
                }

                return serviceImplementations.FirstOrDefault(i => ImplementationOf(i, declared) is { } method && ThrowsNotImplemented(method)) is { } stub
                    ? $"{stub.Name}.{name} only throws NotImplementedException in this Service Studio build"
                    : null;
            }

            if (Unusable() is not { } why)
            {
                continue;
            }

            if (fallback == null)
            {
                throw new BridgeException($"{why} ({ApiTool} calls it)");
            }

            degraded.Add($"{why} ({fallback})");
        }

        degraded.AddRange(FeedDataMembers(provider, service));
        return degraded;
    }

    /// <summary>
    /// The data members getApplicationApi and listChanges read from the answers, on the types the calls declare: a build that
    /// renamed one would name modules, kinds or the address wrong at call time while the calls themselves still answer.
    /// Needed (thrown, naming the tool): GetApplicationAPI's modules (UID, PublicElements) and their elements (Key, Name); the
    /// module list's rows (Key, Name, ApplicationName); the details' Modules. Done without at run time (returned, with what the
    /// tool does instead): the provider's BaseHostUri; the public elements (Key, Type, ApplicationName, Description); the
    /// details' FrontOfficeESpaceKey.
    /// </summary>
    private static List<string> FeedDataMembers(Type provider, Type service)
    {
        var degraded = new List<string>();

        static Type Called(Type owner, string name, int parameters, string tools) =>
            (MethodOf(owner, name, parameters) ?? throw new BridgeException($"{owner.Name}.{name} is missing ({tools})")).ReturnType;

        static Type Require(Type owner, string tools, params string[] members)
        {
            Type? last = null;
            foreach (var member in members)
            {
                last = DataMemberType(owner, member) ?? throw new BridgeException($"{owner.Name}.{member} is missing ({tools})");
            }

            return last!;
        }

        void Optional(Type owner, string fallback, params string[] members)
        {
            var missing = members.Where(m => DataMemberType(owner, m) == null).ToList();
            if (missing.Count > 0)
            {
                degraded.Add($"{string.Join(", ", missing.Select(m => $"{owner.Name}.{m}"))} {(missing.Count == 1 ? "is" : "are")} missing ({fallback})");
            }
        }

        static Type Items(Type owner, Type list, string what) =>
            ElementTypeOf(list) ?? throw new BridgeException($"{owner.Name}'s {what} is no list in this Service Studio build ({list.Name})");

        const string Api = ApiTool + " reads it";
        Optional(provider, ApiTool + " then builds page addresses on https:// and the host's name", "BaseHostUri");
        var api = Called(provider, "GetApplicationAPI", 1, ApiTool + " calls it");
        var moduleApi = Items(api, Require(api, Api, "Modules"), "Modules");
        var element = Items(moduleApi, Require(moduleApi, Api, "UID", "PublicElements"), "PublicElements");
        Require(element, Api, "Key", "Name");
        var listed = Items(service, Called(service, "GetModules", 0, $"{ApiTool} and {ChangesTool} call it"), "GetModules answer");
        Require(listed, $"{ApiTool} and {ChangesTool} read it", "Key", "Name", "ApplicationName");
        const string NoElements = ApiTool + " then gives elements no description, and consumed elements no kind";
        if (MethodOf(service, "GetPublicElements", 3) is not { } publicElements)
        {
            degraded.Add($"{service.Name}.GetPublicElements is missing ({NoElements})");
        }
        else if (ElementTypeOf(publicElements.ReturnType) is not { } publicElement)
        {
            degraded.Add($"{service.Name}'s GetPublicElements answer is no list in this Service Studio build ({publicElements.ReturnType.Name}; {NoElements})");
        }
        else
        {
            Optional(publicElement, NoElements, "Key");
            Optional(publicElement, ApiTool + " then gives consumed elements no kind", "Type");
            Optional(publicElement, ApiTool + " then names a module only by its key where the module list doesn't name it", "ApplicationName");
            Optional(publicElement, ApiTool + " then gives elements no description", "Description");
        }

        var details = Called(service, "GetApplicationDetails", 1, ApiTool + " calls it");
        Require(details, Api, "Modules");
        Optional(details, ApiTool + " then finds the front-office module by its name only", "FrontOfficeESpaceKey");
        return degraded;
    }

    /// <summary>A public instance property's or field's type (an interface's inherited ones too); null when the type has neither.</summary>
    private static Type? DataMemberType(Type type, string name)
    {
        foreach (var t in new[] { type }.Concat(type.IsInterface ? type.GetInterfaces() : []))
        {
            if (t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) is { } property)
            {
                return property.PropertyType;
            }

            if (t.GetField(name, BindingFlags.Public | BindingFlags.Instance) is { } field)
            {
                return field.FieldType;
            }
        }

        return null;
    }

    /// <summary>The item type of a list type (an array, or IEnumerable of T itself or among its interfaces); null for none.</summary>
    private static Type? ElementTypeOf(Type list)
    {
        if (list.IsArray)
        {
            return list.GetElementType();
        }

        static bool Enumerable(Type t) => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>);
        return (Enumerable(list) ? list : list.GetInterfaces().FirstOrDefault(Enumerable))?.GetGenericArguments()[0];
    }

    /// <summary>A public instance method by name and parameter count (an interface's own, or a class's most derived override).</summary>
    private static MethodInfo? MethodOf(Type type, string name, int parameters) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.Instance).FirstOrDefault(m => m.Name == name && m.GetParameters().Length == parameters);

    /// <summary>The method a class runs for an interface method (explicit implementations included); null when it doesn't implement it.</summary>
    private static MethodInfo? ImplementationOf(Type implementation, MethodInfo declared)
    {
        if (declared.DeclaringType is not { IsInterface: true } contract || !contract.IsAssignableFrom(implementation) || implementation.IsInterface)
        {
            return MethodOf(implementation, declared.Name, declared.GetParameters().Length);
        }

        var map = implementation.GetInterfaceMap(contract);
        var index = Array.IndexOf(map.InterfaceMethods, declared);
        return index >= 0 ? map.TargetMethods[index] : null;
    }

    /// <summary>An assembly's types, those that load when some don't.</summary>
    private static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.OfType<Type>();
        }
        catch (Exception ex)
        {
            Log.Info($"{assembly.GetName().Name}'s types couldn't be read for the check: {Reflect.Unwrap(ex).Message}");
            return [];
        }
    }

    /// <summary>
    /// Whether a method's whole body is "throw new NotImplementedException(...)": nops, at most one ldstr, newobj of a
    /// NotImplementedException constructor, throw. That is what a stub compiles to (6 bytes, 73 tt tt tt tt 7a, without a message).
    /// </summary>
    private static bool ThrowsNotImplemented(MethodInfo method)
    {
        byte[]? il;
        try
        {
            il = method.GetMethodBody()?.GetILAsByteArray();
        }
        catch
        {
            return false;
        }

        if (il == null || il.Length == 0 || il.Length > 32)
        {
            return false;
        }

        static int SkipNops(byte[] code, int at)
        {
            while (at < code.Length && code[at] == 0x00)
            {
                at++;
            }

            return at;
        }

        var i = SkipNops(il, 0);
        if (i < il.Length && il[i] == 0x72) // ldstr <token>
        {
            i = SkipNops(il, i + 5);
        }

        if (i + 5 > il.Length || il[i] != 0x73) // newobj <constructor>
        {
            return false;
        }

        var token = BitConverter.ToInt32(il, i + 1);
        i = SkipNops(il, i + 5);
        if (i + 1 != il.Length || il[i] != 0x7a) // throw, and nothing after it
        {
            return false;
        }

        try
        {
            var constructor = method.Module.ResolveMethod(token,
                method.DeclaringType is { IsGenericType: true } owner ? owner.GetGenericArguments() : null,
                method.IsGenericMethod ? method.GetGenericArguments() : null);
            return constructor?.DeclaringType == typeof(NotImplementedException);
        }
        catch
        {
            return false;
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

    /// <summary>
    /// What names the rows of an application's API: each module's name by its key (the module list's Key, which an API
    /// module's UID is), each element's kind, producer module and description by the element's key. The server's API
    /// answers carry none of them: an API module has only UID, Kind, PublicElements and ESpaceType, a consumed element's Kind
    /// holds its producer module's kind (eSpace, Extension), not the element's, and the SOAP converter never fills a public
    /// element's Description, ProducerName or ProducerKey.
    /// </summary>
    private sealed record ApiNames(
        IReadOnlyDictionary<string, string> Modules,
        IReadOnlyDictionary<string, string> ElementKinds,
        IReadOnlyDictionary<string, string> Producers,
        IReadOnlyDictionary<string, string> Descriptions)
    {
        public static readonly ApiNames None = new(new Dictionary<string, string>(), new Dictionary<string, string>(), new Dictionary<string, string>(), new Dictionary<string, string>());
    }

    /// <summary>A key as text to match keys across answers: a GUID (Guid, an ObjectKey's AsGuid or GUID text) as its "D" form, else KeyId; null for none.</summary>
    private static string? IdOf(object? key)
    {
        switch (key)
        {
            case null:
                return null;
            case Guid guid:
                return guid == Guid.Empty ? null : guid.ToString("D");
        }

        if (Reflect.TryGet(key, "AsGuid") is Guid asGuid)
        {
            return asGuid == Guid.Empty ? null : asGuid.ToString("D");
        }

        var text = key as string ?? KeyId(key);
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return Guid.TryParse(text, out var parsed) ? (parsed == Guid.Empty ? null : parsed.ToString("D")) : text;
    }

    /// <summary>Module key to module name, from module lists (the environment's, an application's details).</summary>
    private static Dictionary<string, string> ModuleNamesByKey(IEnumerable<object> modules)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in modules)
        {
            if (IdOf(Reflect.TryGet(module, "Key")) is { } id && Reflect.TryGet(module, "Name") is string { Length: > 0 } name)
            {
                names.TryAdd(id, name);
            }
        }

        return names;
    }

    /// <summary>
    /// Element key to kind, producer module and description, from the environment's public elements (GetPublicElements, what
    /// searchPublicElements reads: Type is the kind, ApplicationName the producer module by its own name: ServiceCenter for the
    /// platform's own elements, which searchPublicElements and Manage Dependencies call (System); Description the only
    /// description any call gives) and, first, from an application's own API answer, whose Kind is the element kind in the same
    /// words as Exposes. The api answer names a module by its own name in every direction (ServiceCenter, with ShownAs (System):
    /// ApplicationApiRow), so a module reads the same whichever application is asked about.
    /// </summary>
    private static ApiNames ElementNames(IReadOnlyDictionary<string, string> modules, object? exposedApi, IEnumerable<object> publicElements)
    {
        var kinds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var producers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (exposedApi != null)
        {
            foreach (var module in Reflect.Enumerate(Reflect.TryGet(exposedApi, "Modules")))
            {
                var moduleName = IdOf(Reflect.TryGet(module, "UID")) is { } uid ? modules.GetValueOrDefault(uid) : null;
                foreach (var element in Reflect.Enumerate(Reflect.TryGet(module, "PublicElements")))
                {
                    if (IdOf(Reflect.TryGet(element, "Key")) is not { } id)
                    {
                        continue;
                    }

                    if (Reflect.TryGet(element, "Kind")?.ToString() is { Length: > 0 } kind)
                    {
                        kinds.TryAdd(id, kind);
                    }

                    if (moduleName != null)
                    {
                        producers.TryAdd(id, moduleName);
                    }

                    if (Reflect.TryGet(element, "Description") is string { Length: > 0 } description && !string.IsNullOrWhiteSpace(description))
                    {
                        descriptions.TryAdd(id, description);
                    }
                }
            }
        }

        foreach (var element in publicElements)
        {
            if (IdOf(Reflect.TryGet(element, "Key")) is not { } id)
            {
                continue;
            }

            if (ElementKind(Reflect.TryGet(element, "Type")?.ToString()) is { Length: > 0 } kind && kind != "Unknown")
            {
                kinds.TryAdd(id, kind);
            }

            if (Reflect.TryGet(element, "ApplicationName") as string is { Length: > 0 } producer)
            {
                producers.TryAdd(id, producer);
            }

            if (Reflect.TryGet(element, "Description") is string { Length: > 0 } description && !string.IsNullOrWhiteSpace(description))
            {
                descriptions.TryAdd(id, description);
            }
        }

        return new ApiNames(modules, kinds, producers, descriptions);
    }

    /// <summary>
    /// A public element of an API answer. consumed: the answer is a consumed one (GetApplicationConsumedAPI), whose Kind is
    /// the producer module's kind: the element's kind comes from names instead, and is left out when names lack it (a module
    /// kind is never given as an element kind).
    /// </summary>
    private static Dictionary<string, object?> PublicElementRow(object element, ApiNames names, bool consumed)
    {
        var row = Reflect.Pick(element, "Name", "Kind", "ProducerName", "ProducerKind", "ESpaceKind", "Description", "CompatibilitySignatureHash", "PublishedProdVersionId");
        foreach (var name in new[] { "ProducerKind", "ESpaceKind" })
        {
            if (row.TryGetValue(name, out var value) && value != null)
            {
                row[name] = value.ToString();
            }
        }

        // A consumed answer fills nothing but the name, kind, key and hashes: the producer fields are defaults, not facts.
        if (consumed)
        {
            row.Remove("ProducerKind");
            row.Remove("ESpaceKind");
            row.Remove("PublishedProdVersionId");
        }

        var id = IdOf(Reflect.TryGet(element, "Key"));
        var known = id != null ? names.ElementKinds.GetValueOrDefault(id) : null;
        if (consumed || row.GetValueOrDefault("Kind") is not string { Length: > 0 })
        {
            row["Kind"] = known;
        }

        if (row.GetValueOrDefault("ProducerName") is not string { Length: > 0 } && id != null && names.Producers.GetValueOrDefault(id) is { } producer)
        {
            row["ProducerName"] = producer;
        }

        // The API answers leave Description empty: the environment's public elements give it, by key.
        if (row.GetValueOrDefault("Description") is not string { Length: > 0 } || string.IsNullOrWhiteSpace(row["Description"] as string))
        {
            row["Description"] = id != null ? names.Descriptions.GetValueOrDefault(id) : null;
        }

        return row;
    }

    /// <summary>
    /// An application's API as the server describes it: its modules and, per module, the public elements, whole. Each module
    /// is named by its UID (the module's key) from names, else by its elements' producer; Key is the UID, so a module that
    /// can't be named can still be told apart. The platform's own module is ServiceCenter in every direction, with ShownAs
    /// (System), the name Manage Dependencies and searchPublicElements give it (it was (System) where the environment's module
    /// list, which lacks it, could not name it, and ServiceCenter where the application's details could). consumed: see
    /// PublicElementRow; a consumed answer (GetApplicationConsumedAPI: SolutionPack_ApplicationDependency.ReferencedModules)
    /// repeats a producer module once per module of the consumer that references it and names that consuming module nowhere
    /// (a referenced module has only UID, Kind, ReferencedAPI and ESpaceType), so its rows are merged by UID, in the order each
    /// first appears: the elements are the union (each once, by key, else name and kind), and ConsumingModules says how many of
    /// the server's rows were merged (how many of the consumer's modules reference it).
    /// </summary>
    private static Dictionary<string, object?> ApplicationApiRow(object api, ApiNames names, bool consumed)
    {
        var row = Reflect.Pick(api, "Name", "Key", "ApplicationKind", "ForgeBaseVersion", "HasLocalChanges", "APIHash", "ContentHash");
        var modules = new List<Dictionary<string, object?>>();
        var merged = new Dictionary<string, (Dictionary<string, object?> Row, List<Dictionary<string, object?>> Elements, HashSet<string> Seen)>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in Reflect.Enumerate(Reflect.TryGet(api, "Modules")))
        {
            var uid = IdOf(Reflect.TryGet(module, "UID"));
            var rawElements = Reflect.Enumerate(Reflect.TryGet(module, "PublicElements"));
            var elements = rawElements.Select(e => PublicElementRow(e, names, consumed)).ToList();
            var name = (uid != null ? names.Modules.GetValueOrDefault(uid) : null)
                ?? elements.Select(e => e.GetValueOrDefault("ProducerName") as string).FirstOrDefault(n => !string.IsNullOrEmpty(n));
            if (consumed && (uid ?? name) is { } group && merged.TryGetValue(group, out var known))
            {
                for (var i = 0; i < rawElements.Count; i++)
                {
                    if (known.Seen.Add(ElementIdentity(rawElements[i], elements[i])))
                    {
                        known.Elements.Add(elements[i]);
                    }
                }

                known.Row["ConsumingModules"] = (known.Row["ConsumingModules"] as int? ?? 1) + 1;
                continue;
            }

            var moduleRow = Reflect.Pick(module, "Kind", "ESpaceType");
            foreach (var field in new[] { "Kind", "ESpaceType" })
            {
                if (moduleRow.TryGetValue(field, out var value) && value != null)
                {
                    moduleRow[field] = value.ToString();
                }
            }

            moduleRow["Module"] = name;
            if (string.Equals(name, SystemModule, StringComparison.OrdinalIgnoreCase))
            {
                moduleRow["ShownAs"] = SystemProducer;
            }

            moduleRow["Key"] = uid;
            var kept = new List<Dictionary<string, object?>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rawElements.Count; i++)
            {
                if (!consumed || seen.Add(ElementIdentity(rawElements[i], elements[i])))
                {
                    kept.Add(elements[i]);
                }
            }

            moduleRow["PublicElements"] = kept;
            if (consumed)
            {
                moduleRow["ConsumingModules"] = 1;
                if ((uid ?? name) is { } first)
                {
                    merged[first] = (moduleRow, kept, seen);
                }
            }

            modules.Add(moduleRow);
        }

        row["Modules"] = modules;
        return row;
    }

    /// <summary>An element once in a merged module: its key, else its name and kind.</summary>
    private static string ElementIdentity(object raw, Dictionary<string, object?> row) =>
        IdOf(Reflect.TryGet(raw, "Key")) ?? $"{row.GetValueOrDefault("Name")}|{row.GetValueOrDefault("Kind")}";

    /// <summary>The keys of the modules in API rows that could not be named (null when every one is).</summary>
    private static string? UnnamedModules(IEnumerable<Dictionary<string, object?>?> apis)
    {
        var unnamed = apis.OfType<Dictionary<string, object?>>()
            .SelectMany(a => (a.GetValueOrDefault("Modules") as List<Dictionary<string, object?>>) ?? [])
            .Where(m => m.GetValueOrDefault("Module") is not string { Length: > 0 })
            .Select(m => m.GetValueOrDefault("Key") as string ?? "(no key)")
            .Distinct()
            .ToList();
        return unnamed.Count == 0 ? null : string.Join(", ", unnamed);
    }

    /// <summary>
    /// The application's address as Service Studio's Open in Browser builds it (GetPageUri): GetApplicationUrl answers the
    /// application's own address prefix, empty when it has none (not "not deployed": empty is Service Studio's normal answer
    /// then); with a prefix the address is base/prefix/frontOffice, without one base/frontOffice/. An absolute answer is kept
    /// as it is. The details' ApplicationUrl stands in for an empty GetApplicationUrl. Null when there is no front-office
    /// module and no address of the application's own, or no base address to build on.
    /// </summary>
    private static (string? Url, string? Source) ApplicationAddress(string? answered, string? detailsUrl, string? frontOffice, string? baseUri)
    {
        var root = string.IsNullOrWhiteSpace(baseUri) ? null : baseUri.Trim().TrimEnd('/');
        var module = string.IsNullOrWhiteSpace(frontOffice) ? null : frontOffice.Trim();
        foreach (var (candidate, source) in new[] { (answered, "GetApplicationUrl"), (detailsUrl, "the details' ApplicationUrl") })
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var text = candidate.Trim();
            if (Uri.TryCreate(text, UriKind.Absolute, out var absolute) && (absolute.Scheme == Uri.UriSchemeHttps || absolute.Scheme == Uri.UriSchemeHttp))
            {
                return (text, source);
            }

            if (root != null)
            {
                var prefix = text.Trim('/');
                return (module != null ? $"{root}/{prefix}/{module}" : $"{root}/{prefix}/",
                    $"{source} (the application's address prefix \"{prefix}\") on the environment's address" + (module != null ? $", then the front-office module {module}, as Service Studio's Open in Browser builds it" : ""));
            }
        }

        if (module != null && root != null)
        {
            return ($"{root}/{module}/", $"the front-office module's address ({root}/{module}/): GetApplicationUrl answered no address of the application's own, "
                + "and Service Studio's Open in Browser then builds the address from the module's name");
        }

        return (null, null);
    }

    /// <summary>The environment's address Service Studio builds page addresses on (the provider's BaseHostUri), else https://host.</summary>
    private static string? BaseAddress(Connection connection) =>
        Reflect.TryGet(connection.Provider, "BaseHostUri") is Uri { IsAbsoluteUri: true } uri ? uri.AbsoluteUri
        : string.IsNullOrEmpty(connection.Host) ? null : "https://" + connection.Host;

    /// <summary>
    /// What an application exposes (its public elements per module), who uses it (ConsumedBy: each application that uses its
    /// elements, with which ones), what it uses (Consumes: each application whose elements it uses, with which ones), its
    /// details and its address: the calls Service Studio makes for its application pages. Which applications use it, and which
    /// it uses, is completed from the dependency graph (getApplicationDependencies): one the server's API answers leave out is
    /// listed with FromDependencies and an ElementDetail instead of modules. Read only.
    /// </summary>
    public static object GetApplicationApi(string? host, string application, bool refresh) => ApplicationApi(Pick(host), application, refresh);

    /// <summary>GetApplicationApi on one connection (the self-test hands it a stand-in).</summary>
    private static object ApplicationApi(Connection connection, string application, bool refresh)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var applications = Applications(connection, refresh);
        var app = applications.FirstOrDefault(a => string.Equals(Reflect.TryGet(a, "Name") as string, application, StringComparison.OrdinalIgnoreCase))
            ?? throw new BridgeException($"No application named {application}.");
        var key = Reflect.Get(app, "Key") ?? throw new BridgeException("The application has no key.");
        var appName = Reflect.TryGet(app, "Name") as string ?? application;
        var service = ApplicationService(connection);
        var problems = new List<Dictionary<string, object?>>();
        var notes = new List<string>();
        void Problem(string part, string reason) => problems.Add(new Dictionary<string, object?> { ["Part"] = part, ["Reason"] = reason });

        object? rawDetails = null;
        var details = Part(problems, "Details", () =>
        {
            var d = Run(() => Reflect.Call(service, "GetApplicationDetails", key), what: "GetApplicationDetails") ?? throw new BridgeException("GetApplicationDetails answered nothing.");
            rawDetails = d;
            var row = Reflect.Pick(d, "Name", "Description", "ApplicationKind", "ForgeBaseVersion", "IsIsolated", "HasLocalChanges", "Revision", "ApplicationUrl", "FrontOfficeESpaceName", "BackOfficeESpaceName");
            if (row.TryGetValue("ApplicationKind", out var kind) && kind != null)
            {
                row["ApplicationKind"] = kind.ToString();
            }

            row["Modules"] = Reflect.Enumerate(Reflect.TryGet(d, "Modules")).Select(ModuleRow).ToList();
            return row;
        });

        // Module names: the environment's module list (every application's modules, by key), and the details' own.
        // listedModules: the keys the environment's module list has (null when it couldn't be read).
        var moduleNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? listedModules = null;
        List<object>? environmentModuleRows = null;
        try
        {
            environmentModuleRows = Modules(connection, refresh);
            var environmentModules = ModuleNamesByKey(environmentModuleRows);
            listedModules = environmentModules.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, name) in environmentModules)
            {
                moduleNames.TryAdd(id, name);
            }
        }
        catch (Exception ex)
        {
            Problem("ModuleNames", $"The module list couldn't be read to name the modules of Exposes, ConsumedBy and Consumes ({Reflect.Unwrap(ex).Message}): a module "
                + "keeps its Key, and its name only where its elements name their producer.");
        }

        foreach (var (id, name) in ModuleNamesByKey(Reflect.Enumerate(Reflect.TryGet(rawDetails, "Modules"))))
        {
            moduleNames.TryAdd(id, name);
        }

        // GetApplicationUrl answers an empty text for an application with no address of its own: Service Studio then builds
        // the address from the front-office module. Only a call that fails is a problem.
        var answeredUrl = Part(problems, "Url", () => Run(() => Reflect.Call(service, "GetApplicationUrl", key, CancellationToken.None), what: "GetApplicationUrl") as string ?? string.Empty);
        // The front-office module by name, else by its key (FrontOfficeESpaceKey) in the module list.
        var frontOffice = (details?.GetValueOrDefault("FrontOfficeESpaceName") as string) is { Length: > 0 } frontOfficeName ? frontOfficeName
            : IdOf(Reflect.TryGet(rawDetails, "FrontOfficeESpaceKey")) is { } frontOfficeKey ? moduleNames.GetValueOrDefault(frontOfficeKey) : null;
        var (url, urlSource) = ApplicationAddress(answeredUrl, details?.GetValueOrDefault("ApplicationUrl") as string, frontOffice, BaseAddress(connection));
        string? urlNote = null;
        if (url == null && answeredUrl != null && details == null)
        {
            Problem("Url", "GetApplicationUrl answered no address of the application's own, and without the details (see the Details problem) the front-office module's address can't be built.");
        }
        else if (url == null && answeredUrl != null && details != null)
        {
            if (string.IsNullOrWhiteSpace(frontOffice))
            {
                urlNote = "No address: GetApplicationUrl answered none of the application's own, and Service Studio's details name no front-office module for it "
                    + "(the module Service Studio's Open in Browser builds the address from).";
            }
            else
            {
                Problem("Url", $"GetApplicationUrl answered no address of the application's own, and Service Studio's connection gives no environment address to build the front-office module's (/{frontOffice}/) on.");
            }
        }

        // The environment's public elements name each element's kind, producer and description (one call, then kept): the
        // API answers give no description at all.
        List<object> publicElements;
        var publicElementsRead = true;
        try
        {
            publicElements = PublicElements(connection, refresh);
        }
        catch (Exception ex)
        {
            publicElements = [];
            publicElementsRead = false;
            Problem("ElementNames", $"The environment's public elements couldn't be read to give the elements of Exposes, ConsumedBy and Consumes their description, and those "
                + $"Exposes doesn't name their kind ({Reflect.Unwrap(ex).Message}): such an element has no description and no Kind.");
        }

        var appId = IdOf(key);
        var others = applications.Where(a => !ReferenceEquals(a, app) && IdOf(Reflect.TryGet(a, "Key")) != appId).ToList();
        // A system application (Studio's IsSystemApplication: Users, Service Center, System Components): the dependency graph
        // leaves those out in both directions, so no other application's dependencies list it. Only that flag: the read-only
        // and Forge ones (OutSystems UI) are in the graph (live on 11.55.99, OutSystems UI used by 7 applications by it).
        var systemFlag = applicationFlags(key) is { } ownFlags && ownFlags.Contains(SystemApplicationFlag, StringComparer.Ordinal);
        // The dependency graph (getApplicationDependencies, what oml studio deps reads): this application's dependencies are
        // what it uses, and each other application's tell whether it uses this one. It leaves out the system applications.
        List<object>? dependencyRows = null;
        string? dependenciesError = null;
        try
        {
            dependencyRows = ApplicationDependencies(connection, key, refresh);
        }
        catch (Exception ex)
        {
            dependenciesError = Reflect.Unwrap(ex).Message;
        }

        var dependencies = dependencyRows?.Select(d => IdOf(Reflect.TryGet(d, "Key"))).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

        var (exposedApi, consumedByApi) = ExposesAndConsumedBy(connection.Provider, key, problems);
        var names = ElementNames(moduleNames, exposedApi, publicElements);
        var exposes = exposedApi == null ? null : ApplicationApiRow(exposedApi, names, consumed: false);
        var consumedBy = consumedByApi == null ? null : ConsumedByRows(appId, appName, consumedByApi, names);
        string? consumedBySource = null;
        if (consumedBy != null)
        {
            // A consumer the server names that the environment's application list lacks: kept (the server's answer is true
            // data), marked, and said once.
            var unlisted = UnlistedConsumers(consumedBy, applications);
            if (unlisted.Count > 0)
            {
                notes.Add($"{unlisted.Count} consumer{(unlisted.Count == 1 ? " is" : "s are")} not in the environment's application list (ListApplications): {string.Join(", ", unlisted)}. "
                    + $"The server's GetApplicationConsumedAPI answer names {(unlisted.Count == 1 ? "it" : "them")}, so {(unlisted.Count == 1 ? "it is" : "they are")} kept, marked Listed: false; "
                    + "the read-only calls don't tell whether such an application is hidden from the list (a platform or cloud one) or was deleted since, and oml studio api can't be asked about it.");
            }
        }

        // One deadline for every application ConsumedBy and Consumes ask, counted from the start of this call: two of their
        // own (120 s each, and a call under way still finishes within its 120 s) could pass the CLI's 600 s, and the whole
        // answer was lost. Consumes goes first: it asks only the applications this one may use, ConsumedBy may ask every other.
        TimeSpan Remaining() => apiDeadline - clock.Elapsed;

        string? consumesSource = null;
        var consumes = Part(problems, "Consumes", () =>
        {
            // The applications that can be used by this one: its dependencies, and the system applications getApplicationDependencies leaves out.
            var (candidates, ownershipUnknown) = ConsumesCandidates(others, dependencies, applicationFlags);
            var (answers, notAsked) = ConsumedApis(connection, candidates, refresh, Remaining());
            var asked = candidates.Count - notAsked.Count;
            var (rows, failed) = ConsumesRows(appId, appName, answers, names);
            if (dependencyRows == null)
            {
                // Without this application's dependencies, a producer whose answer has no entry for it can't be added: said, never
                // only in consumesSource.
                Problem("Consumes", $"getApplicationDependencies of {appName} failed ({dependenciesError}), so Consumes can't list an application {appName} depends on whose "
                    + $"GetApplicationConsumedAPI answer has no entry for {appName} (the server's answers leave some out): every other application was asked instead, and Consumes "
                    + $"has only those whose answer names {appName}. Ask again (refresh) to retry it.");
            }

            if (failed.Count > 0)
            {
                Problem("Consumes", $"GetApplicationConsumedAPI failed for {failed.Count} of the {asked} application{(asked == 1 ? "" : "s")} asked, so Consumes may lack what {appName} uses from them: "
                    + string.Join("; ", failed) + ". Ask again (refresh) to retry them.");
            }

            if (notAsked.Count > 0)
            {
                // Those whose ownership couldn't be read are asked last, so a deadline cuts them first: said, never dropped in silence.
                var unknownCut = notAsked.Count(ownershipUnknown.Contains);
                Problem("Consumes", $"Consumes stopped asking at the deadline ({DeadlineText}): {notAsked.Count} of the {candidates.Count} applications {appName} may use "
                    + $"were not asked, so Consumes may lack what it uses from them: {string.Join(", ", notAsked)}."
                    + (unknownCut > 0 ? $" {unknownCut} of them {(unknownCut == 1 ? "is" : "are")} asked only because Service Studio's ownership predicates couldn't be read (status, Capabilities.Ownership), "
                        + "so they couldn't be told apart as system applications (which getApplicationDependencies leaves out)." : "")
                    + " Ask again without refresh: the answers read so far are kept, so the next call gets further.");
            }

            // Each dependency is used, whatever its answer says: one whose answer has no entry for this application (or that
            // failed, or wasn't asked) is listed from the graph, without element detail (see ConsumedBy below).
            List<(string Label, string Why)> missing = dependencyRows == null ? [] : DependencyGaps(appId, appName, dependencyRows, rows, answers, others);
            var unanswered = missing.Where(m => m.Why == GapAnswered).Select(m => m.Label).ToList();
            if (unanswered.Count > 0)
            {
                notes.Add($"consumes lists {unanswered.Count} dependenc{(unanswered.Count == 1 ? "y" : "ies")} (getApplicationDependencies of {appName}) whose GetApplicationConsumedAPI answer has no entry for {appName}: "
                    + $"{string.Join(", ", unanswered)}. Each has FromDependencies: true and an ElementDetail saying the modules and elements {appName} uses from it are not available "
                    + "(no modules listed): that answer is the only source of element detail, and Service Studio itself uses it only in its Forge update check, not as a list of references.");
            }

            // A failed answer and one past the deadline are Consumes problems (above); one not in the application list wasn't
            // asked at all, and no problem says so: each is said where it is.
            var unread = missing.Where(m => m.Why is GapFailed or GapNotAsked).Select(m => m.Label).ToList();
            if (unread.Count > 0)
            {
                notes.Add($"consumes lists {unread.Count} dependenc{(unread.Count == 1 ? "y" : "ies")} without element detail because {(unread.Count == 1 ? "its" : "their")} GetApplicationConsumedAPI "
                    + $"failed or wasn't asked before the deadline: {string.Join(", ", unread)} (each ElementDetail says which; the Consumes problems name them).");
            }

            var notListed = missing.Where(m => m.Why == GapUnlisted).Select(m => m.Label).ToList();
            if (notListed.Count > 0)
            {
                var one = notListed.Count == 1;
                notes.Add($"consumes lists {notListed.Count} dependenc{(one ? "y" : "ies")} (getApplicationDependencies of {appName}) not in the environment's application list (ListApplications), "
                    + $"so {(one ? "its" : "their")} GetApplicationConsumedAPI wasn't asked and {(one ? "it has" : "they have")} no element detail: {string.Join(", ", notListed)}. "
                    + "The read-only calls don't tell whether such an application is hidden from the list or was deleted since.");
            }

            var unknownPart = ownershipUnknown.Count == 0 ? ""
                : $", then the {ownershipUnknown.Count} whose ownership Service Studio's predicates couldn't tell (status, Capabilities.Ownership), since they may be system applications";
            consumesSource = dependencies != null
                ? $"GetApplicationConsumedAPI of each application {appName} may use ({asked} of the {others.Count} others asked: its dependencies, from getApplicationDependencies, and "
                    + $"the system applications, such as Users and System Components, which that leaves out{unknownPart}), kept where the user is this application: the server has no call that lists what an application uses. "
                    + "Each dependency is listed even where that answer has no entry for this application (FromDependencies, without element detail). "
                    + $"A system application is never a dependency there, so one whose answer has no entry for {appName} can't be added: for those the server's answer is the only source."
                : $"GetApplicationConsumedAPI of each other application ({asked} of the {others.Count} asked): getApplicationDependencies failed ({dependenciesError}), so every application was asked, "
                    + "kept where the user is this application: the server has no call that lists what an application uses. No dependency could be added from the graph (see the Consumes problem).";
            return rows;
        });

        if (consumedBy != null)
        {
            // GetApplicationConsumedAPI is the only source of element detail, but not of who uses the application: it leaves out
            // applications that reference it (live on 11.55.99: OutSystems UI used by 7 applications by the dependency graph and
            // Studio's consumers, the answer named 2; OUI used by OUIAI, the answer named nobody). Why it leaves them out can't
            // be read on this side: Service Studio's client (OutSystems.Communication ServiceCenterAPI.GetApplicationConsumedAPI)
            // passes the server's App_GetConsumedPublicElements answer (SolutionPack_ApplicationDependency[]) on unfiltered, and
            // the server's implementation is not in any Service Studio assembly. Service Studio calls it in one place only:
            // CheckDependencyStatus, when an installed Forge component is outdated, to feed PackageManager.CheckConsumerStatus
            // (whether the consumers stay compatible with the new version), and its shape is the solution pack's: it is not used as
            // a list of references anywhere. So which applications use this one comes from the dependency graph too:
            // each other application the answer doesn't name is asked for its dependencies (the call oml studio deps makes,
            // kept as deps keeps it), and one that lists this application is a consumer, listed without element detail.
            // That needs only the other applications' dependencies: this application's own call failing changes nothing here.
            var serverKeys = consumedBy.Select(r => IdOf(r.GetValueOrDefault("Key"))).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var serverNames = consumedBy.Select(r => r.GetValueOrDefault("Consumer") as string).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool Named(object a) => (IdOf(Reflect.TryGet(a, "Key")) is { } id && serverKeys.Contains(id)) || (Reflect.TryGet(a, "Name") is string n && serverNames.Contains(n));
            if (systemFlag)
            {
                // No other application's dependencies list a system application, so asking them (one call each, about 30 on a
                // large environment) can find nothing. Studio's module consumers (GetConsumers of each of its modules, what
                // oml studio consumers reads) name the modules that reference it, and the module list names their application.
                var found = ConsumersByModules(connection, appName, rawDetails, environmentModuleRows, Remaining(), refresh);
                var fromModules = new List<string>();
                foreach (var (consumerApp, label, consumerModules, usedModules) in found.Consumers)
                {
                    if (consumerApp != null && (ReferenceEquals(consumerApp, app) || IdOf(Reflect.TryGet(consumerApp, "Key")) == appId || Named(consumerApp))
                        || consumerApp == null && (serverNames.Contains(label) || string.Equals(label, appName, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    fromModules.Add(label);
                    var row = ConsumerOnlyRow(ModuleConsumersMark, label, consumerApp,
                        $"Not available: Studio's module consumers (GetConsumers) list {string.Join(", ", consumerModules)} of {label} as referencing {string.Join(", ", usedModules)} of {appName}, "
                        + $"but the server's GetApplicationConsumedAPI answer for {appName} has no entry for {label}, so which elements it uses is not known here "
                        + "(oml studio consumers <Module> --element <Name> checks one element).");
                    if (consumerApp == null)
                    {
                        row["Listed"] = false;
                    }

                    consumedBy.Add(row);
                }

                if (fromModules.Count > 0)
                {
                    notes.Add($"consumedBy lists {fromModules.Count} application{(fromModules.Count == 1 ? "" : "s")} from Studio's module consumers that the server's GetApplicationConsumedAPI answer for {appName} "
                        + $"leaves out: {string.Join(", ", fromModules)}. Each has FromModuleConsumers: true and an ElementDetail naming its modules and the modules of {appName} they reference; "
                        + "the elements it uses are not available (no modules listed).");
                }

                if (found.NoApplication.Count > 0)
                {
                    notes.Add($"{found.NoApplication.Count} module{(found.NoApplication.Count == 1 ? "" : "s")} that reference {appName} (GetConsumers) {(found.NoApplication.Count == 1 ? "is" : "are")} not in the environment's "
                        + $"module list, so {(found.NoApplication.Count == 1 ? "its" : "their")} application is not known and consumedBy can't name it: {string.Join(", ", found.NoApplication)}.");
                }

                var moduleAsked = found.Modules - found.NotAsked.Count;
                var extensionCount = found.Extensions.Count;
                if (extensionCount > 0)
                {
                    notes.Add($"The extension{(extensionCount == 1 ? "" : "s")} of {appName} ({string.Join(", ", found.Extensions)}) {(extensionCount == 1 ? "has" : "have")} no consumer list on the server "
                        + "(oml studio consumers says notCovered for an extension), so an application that uses only "
                        + $"{(extensionCount == 1 ? "it" : "them")} and that the server's GetApplicationConsumedAPI answer leaves out is not in consumedBy.");
                }

                if (found.Modules == 0 && extensionCount == 0)
                {
                    Problem("ConsumedBy", $"{appName} is a system application, which getApplicationDependencies leaves out (no other application's dependencies list it), and none of its modules "
                        + "could be read (its details and the module list name none; see the Details and ModuleNames problems), so Studio's module consumers couldn't be asked either: ConsumedBy is the "
                        + $"server's GetApplicationConsumedAPI answer alone and may lack applications it leaves out. oml studio consumers <Module> lists the modules that reference one of {appName}'s.");
                }
                else if (found.Modules == 0)
                {
                    // Every module of it is an extension: none could be asked, so nothing completed the server's answer (it read as complete, exit 0).
                    Problem("ConsumedBy", $"{appName} is a system application, which getApplicationDependencies leaves out (no other application's dependencies list it), and all its modules are extensions "
                        + $"({string.Join(", ", found.Extensions)}), which have no consumer list on the server, so Studio's module consumers couldn't be asked either: ConsumedBy is the "
                        + "server's GetApplicationConsumedAPI answer alone and may lack applications it leaves out. In Service Studio, Find Usages on an extension's element lists who uses it.");
                }

                if (found.Failed.Count > 0)
                {
                    Problem("ConsumedBy", $"GetConsumers failed for {found.Failed.Count} of the {moduleAsked} module{(moduleAsked == 1 ? "" : "s")} of {appName} asked who references them, so ConsumedBy may lack "
                        + $"applications that use {(found.Failed.Count == 1 ? "it" : "them")} where the server's answer leaves them out: {string.Join("; ", found.Failed)}. Ask again (refresh) to retry them.");
                }

                if (found.NotAsked.Count > 0)
                {
                    Problem("ConsumedBy", $"ConsumedBy stopped asking at the deadline ({DeadlineText}): {found.NotAsked.Count} of the {found.Modules} modules of {appName} were not asked who references "
                        + $"them, so ConsumedBy may lack applications that use them: {string.Join(", ", found.NotAsked)}. Ask again without refresh: the answers read so far are kept, so the next call gets further.");
                }

                consumedBySource = found.Modules == 0
                    ? $"The server's GetApplicationConsumedAPI answer for {appName} (element detail) alone: {appName} is a system application, which getApplicationDependencies leaves out, and "
                        + (extensionCount > 0 ? $"its only modules are extensions ({string.Join(", ", found.Extensions)}), which the server keeps no consumer list for" : "none of its modules could be read")
                        + ", so nothing completed it (see the ConsumedBy problem)."
                    : $"The server's GetApplicationConsumedAPI answer for {appName} (element detail), completed from Studio's module consumers: {appName} is a system application, which "
                    + "getApplicationDependencies leaves out (no other application's dependencies list it), so the dependency graph can't complete it and wasn't asked. GetConsumers of each of its modules "
                    + $"({moduleAsked} of the {found.Modules} asked) names the modules that reference it, and each application of theirs that answer doesn't name is a consumer (FromModuleConsumers)."
                    + (extensionCount > 0 ? $" Its {extensionCount} extension{(extensionCount == 1 ? " is" : "s are")} not asked and not covered: the server keeps no consumer list for extensions ({string.Join(", ", found.Extensions)}; see notes)." : "");
            }
            else if (appId == null)
            {
                Problem("ConsumedBy", $"{appName}'s key has no id to look for in the other applications' dependencies, so ConsumedBy is the server's GetApplicationConsumedAPI answer alone "
                    + "and may lack applications it leaves out. oml studio consumers <Module> lists the modules that reference one.");
                consumedBySource = $"The server's GetApplicationConsumedAPI answer for {appName} alone: its key has no id, so the dependency graph couldn't complete it (see the ConsumedBy problem).";
            }
            else
            {
                var graphCandidates = others.Where(a => !Named(a)).ToList();
                var (graphConsumers, graphNotAsked, graphFailed) = ConsumersByDependencies(connection, graphCandidates, appId, refresh, Remaining());
                var fromGraph = new List<string>();
                foreach (var consumer in graphConsumers)
                {
                    var label = ApplicationLabel(consumer);
                    fromGraph.Add(label);
                    consumedBy.Add(ConsumerOnlyRow(DependenciesMark, label, consumer,
                        $"Not available: getApplicationDependencies of {label} lists {appName}, but the server's GetApplicationConsumedAPI answer for {appName} has no entry for {label}, "
                        + $"so which of {appName}'s modules and elements it uses is not known here (oml studio consumers <Module> lists the modules that reference one)."));
                }

                if (fromGraph.Count > 0)
                {
                    notes.Add($"consumedBy lists {fromGraph.Count} application{(fromGraph.Count == 1 ? "" : "s")} from the dependency graph that the server's GetApplicationConsumedAPI answer for {appName} "
                        + $"leaves out: {string.Join(", ", fromGraph)}. Each has FromDependencies: true and an ElementDetail saying the modules and elements it uses are not available "
                        + "(no modules listed): that answer is the only source of element detail, and Service Studio itself uses it only in its Forge update check, not as a list of references. "
                        + "oml studio consumers <Module> lists the modules that reference one.");
                }

                var graphAsked = graphCandidates.Count - graphNotAsked.Count;
                if (graphFailed.Count > 0)
                {
                    Problem("ConsumedBy", $"getApplicationDependencies failed for {graphFailed.Count} of the {graphAsked} application{(graphAsked == 1 ? "" : "s")} asked whether they use {appName}, "
                        + $"so ConsumedBy may lack {(graphFailed.Count == 1 ? "it" : "them")} where the server's answer leaves {(graphFailed.Count == 1 ? "it" : "them")} out: "
                        + string.Join("; ", graphFailed) + ". Ask again (refresh) to retry them.");
                }

                if (graphNotAsked.Count > 0)
                {
                    Problem("ConsumedBy", $"ConsumedBy stopped asking at the deadline ({DeadlineText}): {graphNotAsked.Count} of the {graphCandidates.Count} applications "
                        + $"the server's answer doesn't name were not asked for their dependencies, so ConsumedBy may lack those that use {appName}: {string.Join(", ", graphNotAsked)}. "
                        + "Ask again without refresh: the answers read so far are kept, so the next call gets further.");
                }

                consumedBySource = $"The server's GetApplicationConsumedAPI answer for {appName} (element detail), completed from the dependency graph: getApplicationDependencies of each "
                    + $"other application that answer doesn't name ({graphAsked} of the {graphCandidates.Count} asked), and each that lists {appName} is a consumer (FromDependencies). "
                    + "getApplicationDependencies leaves out the system applications, so a system application that uses it is here only where the server's answer names it.";
            }
        }

        if (UnnamedModules([exposes, .. consumedBy ?? [], .. consumes ?? []]) is { } unnamed)
        {
            Problem("ModuleNames", $"Some modules couldn't be named (their UID matches no module in the environment's module list, and they name no producer): {unnamed}. "
                + "Each keeps its Key (the UID); oml studio modules --details lists every module's Key.");
        }

        if (listedModules != null && UnlistedModules(listedModules, rawDetails, [exposes, .. consumedBy ?? [], .. consumes ?? []]) is { Count: > 0 } notListed)
        {
            var one = notListed.Count == 1;
            notes.Add($"{notListed.Count} module{(one ? " here is" : "s here are")} not in the environment's module list: {string.Join(", ", notListed)}. Service Studio's GetModules passes the server's "
                + "list on unfiltered (ListModules, or ListEspaces and ListExtensions), and the server leaves some modules out (Service Center's own ServiceCenter module, the platform's producer, "
                + $"(System) in Manage Dependencies, is one), so oml studio modules, apps, consumers and versions don't know {(one ? "it" : "them")}; this answer names {(one ? "it" : "them")} from the application's details "
                + "or the elements' producer. A module added after the kept module list was read is missing from it too, until refresh reads it again.");
        }

        notes.AddRange(ElementNotes(exposes, consumedBy, consumes, publicElementsRead));
        if (MergedModules([.. consumedBy ?? [], .. consumes ?? []]) is > 0 and var mergedRows)
        {
            notes.Add($"{mergedRows} module row{(mergedRows == 1 ? "" : "s")} of consumedBy and consumes merge the server's repeats: its answer lists a module once per module of the consumer that "
                + "references it, and names that consuming module nowhere. ConsumingModules says how many were merged, the elements are their union; oml studio consumers <Module> names the consuming modules.");
        }

        return Scoped(connection, new
        {
            Application = Reflect.TryGet(app, "Name"),
            Key = KeyId(key),
            Url = url,
            UrlSource = urlSource,
            UrlNote = urlNote,
            Details = details,
            Exposes = exposes,
            ConsumedBy = consumedBy,
            ConsumedBySource = consumedBy == null ? null : consumedBySource,
            Consumes = consumes,
            ConsumesSource = consumes == null ? null : consumesSource,
            Notes = notes,
            Problems = problems,
        });
    }

    /// <summary>
    /// How long, from the start of getApplicationApi, Consumes and ConsumedBy may go on starting calls (one deadline for both): a
    /// call under way still finishes within its own 120 s, so the answer comes back well within the CLI's 600 s.
    /// </summary>
    private static TimeSpan apiDeadline = TimeSpan.FromSeconds(240);

    /// <summary>The deadline as the problems name it.</summary>
    private static string DeadlineText => $"{apiDeadline.TotalSeconds:0} s from the start of the call, one for Consumes and ConsumedBy together";

    /// <summary>Studio's ownership predicate of the system applications (Users, Service Center, System Components), which getApplicationDependencies leaves out.</summary>
    private const string SystemApplicationFlag = "IsSystemApplication";

    /// <summary>The marks of a row found outside the server's GetApplicationConsumedAPI answer: by the dependency graph, or by Studio's module consumers.</summary>
    private const string DependenciesMark = "FromDependencies";
    private const string ModuleConsumersMark = "FromModuleConsumers";

    /// <summary>Why a dependency has no element detail (DependencyGaps).</summary>
    private const string GapAnswered = "answered", GapFailed = "failed", GapNotAsked = "notAsked", GapUnlisted = "unlisted";

    /// <summary>
    /// An application found only in the dependency graph (getApplicationDependencies): role is Consumer (it uses this one) or
    /// Producer (this one uses it). Modules is null (the server's answer gives no element detail for it, and an empty list
    /// would read as "uses nothing"); FromDependencies marks it and ElementDetail says why there is none.
    /// </summary>
    private static Dictionary<string, object?> DependencyOnlyRow(string role, string label, object? application, string elementDetail, string mark = DependenciesMark) => new()
    {
        ["Name"] = label,
        [role] = label,
        ["Key"] = application == null ? null : Reflect.TryGet(application, "Key"),
        ["ApplicationKind"] = application == null ? null : Reflect.TryGet(application, "ApplicationKind")?.ToString(),
        ["Modules"] = null,
        [mark] = true,
        ["ElementDetail"] = elementDetail,
    };

    /// <summary>A ConsumedBy row found outside the server's answer (mark: FromDependencies or FromModuleConsumers), as DependencyOnlyRow.</summary>
    private static Dictionary<string, object?> ConsumerOnlyRow(string mark, string label, object? application, string elementDetail) =>
        DependencyOnlyRow("Consumer", label, application, elementDetail, mark);

    /// <summary>
    /// Who references a system application's modules, by Studio's module consumers (GetConsumers, kept as oml studio consumers
    /// keeps it), asked several at once until the deadline. Its modules: those of its details, then those the module list puts in
    /// it (by key, each once). Consumers: each application whose modules reference them, in the order found, with its modules and
    /// the application's own modules they reference (Application null when the module list names an application the
    /// application list lacks); NoApplication: referencing modules the module list lacks, as "Name (key)"; Failed: each module
    /// that failed, with the reason; NotAsked: those not started before the deadline; Modules: how many there are to ask;
    /// Extensions: its extensions, never asked (the server keeps no consumer list for extensions, as oml studio consumers says).
    /// </summary>
    private static (List<(object? Application, string Label, List<string> ConsumerModules, List<string> UsedModules)> Consumers, List<string> NoApplication,
        List<string> Failed, List<string> NotAsked, int Modules, List<string> Extensions) ConsumersByModules(Connection connection, string appName, object? rawDetails, List<object>? moduleRows,
        TimeSpan deadline, bool refresh)
    {
        var own = new List<(object Key, string Id, string Name)>();
        var extensions = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in Reflect.Enumerate(Reflect.TryGet(rawDetails, "Modules"))
            .Concat((moduleRows ?? []).Where(m => string.Equals(Reflect.TryGet(m, "ApplicationName") as string, appName, StringComparison.OrdinalIgnoreCase))))
        {
            if (Reflect.TryGet(module, "Key") is { } moduleKey && KeyId(moduleKey) is { } id && seen.Add(id))
            {
                var name = Reflect.TryGet(module, "Name") as string ?? id;
                if (string.Equals(Reflect.TryGet(module, "Kind")?.ToString(), "Extension", StringComparison.OrdinalIgnoreCase))
                {
                    extensions.Add(name);
                }
                else
                {
                    own.Add((moduleKey, id, name));
                }
            }
        }

        var answers = new List<object>?[own.Count];
        var errors = new string?[own.Count];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Parallel.For(0, own.Count, new ParallelOptions { MaxDegreeOfParallelism = ConsumedApiWorkers }, i =>
        {
            if (clock.Elapsed >= deadline)
            {
                return;
            }

            try
            {
                var kept = refresh ? null : TryKeptModuleConsumers(connection, own[i].Id);
                var consumers = kept ?? Ungated("GetConsumers", () => Reflect.Enumerate(Reflect.Call(ApplicationService(connection), "GetConsumers", own[i].Key)));
                if (kept == null)
                {
                    KeepModuleConsumers(connection, own[i].Id, consumers);
                }

                answers[i] = consumers;
            }
            catch (Exception ex)
            {
                errors[i] = Reflect.Unwrap(ex).Message;
                answers[i] = [];
            }
        });

        var applicationOfModule = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in moduleRows ?? [])
        {
            if (KeyId(Reflect.TryGet(row, "Key")) is { } id)
            {
                applicationOfModule.TryAdd(id, Reflect.TryGet(row, "ApplicationName") as string);
            }
        }

        var byApplication = new Dictionary<string, (List<string> ConsumerModules, List<string> UsedModules)>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        var noApplication = new List<string>();
        for (var i = 0; i < own.Count; i++)
        {
            foreach (var consumer in answers[i] ?? [])
            {
                var consumerId = KeyId(Reflect.TryGet(consumer, "Key"));
                var consumerName = Reflect.TryGet(consumer, "Name") as string ?? consumerId ?? "(unnamed)";
                if (consumerId == null || !applicationOfModule.TryGetValue(consumerId, out var applicationName) || string.IsNullOrEmpty(applicationName))
                {
                    var text = $"{consumerName} ({consumerId ?? "no key"})";
                    if (!noApplication.Contains(text))
                    {
                        noApplication.Add(text);
                    }

                    continue;
                }

                if (!byApplication.TryGetValue(applicationName, out var entry))
                {
                    entry = ([], []);
                    byApplication[applicationName] = entry;
                    order.Add(applicationName);
                }

                if (!entry.ConsumerModules.Contains(consumerName))
                {
                    entry.ConsumerModules.Add(consumerName);
                }

                if (!entry.UsedModules.Contains(own[i].Name))
                {
                    entry.UsedModules.Add(own[i].Name);
                }
            }
        }

        var applications = Applications(connection);
        var consumersFound = order.Select(name => (
            Application: applications.FirstOrDefault(a => string.Equals(Reflect.TryGet(a, "Name") as string, name, StringComparison.OrdinalIgnoreCase)),
            Label: name, byApplication[name].ConsumerModules, byApplication[name].UsedModules)).ToList();
        var failed = own.Select((m, i) => errors[i] == null ? null : $"{m.Name}: {errors[i]}").OfType<string>().ToList();
        var notAsked = own.Where((_, i) => answers[i] == null).Select(m => m.Name).ToList();
        return (consumersFound, noApplication, failed, notAsked, own.Count, extensions);
    }

    /// <summary>
    /// The consumers (ConsumedBy rows) the environment's application list lacks, by key, else name: each is marked Listed
    /// false and named in the order the server gave them.
    /// </summary>
    private static List<string> UnlistedConsumers(List<Dictionary<string, object?>> consumedBy, IEnumerable<object> applications)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var application in applications)
        {
            if (IdOf(Reflect.TryGet(application, "Key")) is { } id)
            {
                ids.Add(id);
            }

            if (Reflect.TryGet(application, "Name") is string { Length: > 0 } name)
            {
                names.Add(name);
            }
        }

        var unlisted = new List<string>();
        foreach (var row in consumedBy)
        {
            var id = IdOf(row.GetValueOrDefault("Key"));
            var name = row.GetValueOrDefault("Consumer") as string ?? row.GetValueOrDefault("Name") as string;
            if ((id != null && ids.Contains(id)) || (name != null && names.Contains(name)))
            {
                continue;
            }

            row["Listed"] = false;
            unlisted.Add(name ?? id ?? "(unnamed)");
        }

        return unlisted;
    }

    /// <summary>
    /// Which of the candidates list the application among their dependencies (getApplicationDependencies, kept as oml studio
    /// deps keeps it), asked several at once until the deadline: Consumers in the candidates' order, NotAsked those not started
    /// before it, Failed each that failed with the reason (never left out in silence).
    /// </summary>
    private static (List<object> Consumers, List<string> NotAsked, List<string> Failed) ConsumersByDependencies(
        Connection connection, IReadOnlyList<object> candidates, string appId, bool refresh, TimeSpan deadline)
    {
        var uses = new bool?[candidates.Count];
        var errors = new string?[candidates.Count];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Parallel.For(0, candidates.Count, new ParallelOptions { MaxDegreeOfParallelism = ConsumedApiWorkers }, i =>
        {
            if (clock.Elapsed >= deadline)
            {
                return;
            }

            try
            {
                var key = Reflect.Get(candidates[i], "Key") ?? throw new BridgeException("it has no key");
                uses[i] = DependenciesUngated(connection, key, refresh).Any(d => string.Equals(IdOf(Reflect.TryGet(d, "Key")), appId, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                errors[i] = Reflect.Unwrap(ex).Message;
                uses[i] = false;
            }
        });
        var consumers = candidates.Where((_, i) => uses[i] == true).ToList();
        var notAsked = candidates.Where((_, i) => uses[i] == null).Select(ApplicationLabel).ToList();
        var failed = candidates.Select((c, i) => errors[i] == null ? null : $"{ApplicationLabel(c)}: {errors[i]}").OfType<string>().ToList();
        return (consumers, notAsked, failed);
    }

    /// <summary>An application's dependencies (GetApplicationDependenciesDetails), kept under the key oml studio deps keeps them, outside the one-at-a-time gate.</summary>
    private static List<object> DependenciesUngated(Connection connection, object key, bool refresh) =>
        Cached(connection, "applicationDependencies:" + KeyId(key), refresh, c => Ungated("GetApplicationDependenciesDetails",
            () => Reflect.Enumerate(Reflect.Call(ApplicationService(c), "GetApplicationDependenciesDetails", key)))).Data;

    /// <summary>A server call outside the one-at-a-time gate (several at once, as bulk work does), still with Run's 120 s timeout.</summary>
    private static T Ungated<T>(string what, Func<T> body) => Timing.Measure(what, () =>
    {
        var task = Task.Run(body);
        if (!task.Wait(TimeSpan.FromSeconds(120)))
        {
            throw new BridgeException($"Service Studio didn't answer {what} within 120 s.");
        }

        return task.Result;
    });

    /// <summary>
    /// The dependencies (getApplicationDependencies of this application) that Consumes rows lack, each added to rows as a
    /// Producer from the graph with the reason it has no element detail; rows are sorted by name again. Why: answered (its
    /// GetApplicationConsumedAPI answered, with no entry for this application), failed, notAsked (not before the deadline) or
    /// unlisted (not in the application list, so not asked).
    /// </summary>
    private static List<(string Label, string Why)> DependencyGaps(string? appId, string appName, IEnumerable<object> dependencyRows,
        List<Dictionary<string, object?>> rows, IEnumerable<(object Producer, List<object>? Users, string? Error)> answers, IReadOnlyList<object> others)
    {
        var have = rows.Select(r => IdOf(r.GetValueOrDefault("Key"))).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var answered = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (producer, _, error) in answers)
        {
            if (IdOf(Reflect.TryGet(producer, "Key")) is { } id)
            {
                answered.TryAdd(id, error);
            }
        }

        var missing = new List<(string Label, string Why)>();
        foreach (var dependency in dependencyRows)
        {
            if (IdOf(Reflect.TryGet(dependency, "Key")) is not { } id || string.Equals(id, appId, StringComparison.OrdinalIgnoreCase) || !have.Add(id))
            {
                continue;
            }

            var application = others.FirstOrDefault(a => string.Equals(IdOf(Reflect.TryGet(a, "Key")), id, StringComparison.OrdinalIgnoreCase));
            var label = ApplicationLabel(application ?? dependency);
            var isAnswered = answered.TryGetValue(id, out var error) && error == null;
            var why = isAnswered ? $"its GetApplicationConsumedAPI answer has no entry for {appName}"
                : answered.ContainsKey(id) ? $"its GetApplicationConsumedAPI failed ({error}; see the Consumes problem)"
                : application == null ? "it is not in the environment's application list (ListApplications), so it wasn't asked"
                : "it wasn't asked before the deadline (see the Consumes problem)";
            rows.Add(DependencyOnlyRow("Producer", label, application ?? dependency,
                $"Not available: getApplicationDependencies of {appName} lists {label}, but {why}, so which of its modules and elements {appName} uses is not known here "
                + "(oml studio consumers <Module> lists the modules that reference one)."));
            missing.Add((label, isAnswered ? GapAnswered : answered.ContainsKey(id) ? GapFailed : application == null ? GapUnlisted : GapNotAsked));
        }

        rows.Sort((a, b) => string.Compare(a["Name"] as string, b["Name"] as string, StringComparison.OrdinalIgnoreCase));
        return missing;
    }

    /// <summary>
    /// The modules of API rows and of the application's details that the environment's module list lacks, as "Name (key)",
    /// each once: those with a name (the unnamed ones are the ModuleNames problem).
    /// </summary>
    private static List<string> UnlistedModules(ISet<string> listed, object? rawDetails, IEnumerable<Dictionary<string, object?>?> apis)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unlisted = new List<string>();
        void Add(string? id, string? name)
        {
            if (id != null && !string.IsNullOrEmpty(name) && !listed.Contains(id) && seen.Add(id))
            {
                unlisted.Add($"{name} ({id})");
            }
        }

        foreach (var module in Reflect.Enumerate(Reflect.TryGet(rawDetails, "Modules")))
        {
            Add(IdOf(Reflect.TryGet(module, "Key")), Reflect.TryGet(module, "Name") as string);
        }

        foreach (var module in apis.OfType<Dictionary<string, object?>>().SelectMany(a => (a.GetValueOrDefault("Modules") as List<Dictionary<string, object?>>) ?? []))
        {
            Add(module.GetValueOrDefault("Key") as string, module.GetValueOrDefault("Module") as string);
        }

        return unlisted;
    }

    /// <summary>How many module rows of consumed API rows merge more than one of the server's rows (ConsumingModules above 1).</summary>
    private static int MergedModules(IEnumerable<Dictionary<string, object?>> apis) =>
        apis.SelectMany(a => (a.GetValueOrDefault("Modules") as List<Dictionary<string, object?>>) ?? []).Count(m => m.GetValueOrDefault("ConsumingModules") is int n && n > 1);

    /// <summary>Studio's ownership flags of an application by its key (StudioFlags; the self-test hands in its own).</summary>
    private static Func<object?, string[]?> applicationFlags = key => StudioFlags(key, application: true);

    /// <summary>
    /// The applications Consumes asks, in the order it asks them: those whose elements this one can use. With dependencies (the
    /// keys getApplicationDependencies answers), each dependency and each application Studio's ownership predicates flag (system,
    /// read-only, OutSystems: what getApplicationDependencies leaves out), then the others whose flags couldn't be read (they may
    /// be system applications, so they are asked too, last, under the same deadline); OwnershipUnknown names those. Without
    /// dependencies (that call failed), every application.
    /// </summary>
    private static (List<object> Candidates, List<string> OwnershipUnknown) ConsumesCandidates(IReadOnlyList<object> others, ISet<string>? dependencies, Func<object?, string[]?> flagsOf)
    {
        if (dependencies == null)
        {
            return (others.ToList(), []);
        }

        var candidates = new List<object>();
        var unknown = new List<object>();
        foreach (var other in others)
        {
            var otherKey = Reflect.TryGet(other, "Key");
            if (IdOf(otherKey) is { } id && dependencies.Contains(id))
            {
                candidates.Add(other);
                continue;
            }

            switch (flagsOf(otherKey))
            {
                case { Length: > 0 }:
                    candidates.Add(other);
                    break;
                case null:
                    unknown.Add(other);
                    break;
            }
        }

        return ([.. candidates, .. unknown], unknown.Select(ApplicationLabel).ToList());
    }

    /// <summary>An application's name for a message: its Name, else its key, else "(unnamed)".</summary>
    private static string ApplicationLabel(object application) =>
        Reflect.TryGet(application, "Name") as string ?? KeyId(Reflect.TryGet(application, "Key")) ?? "(unnamed)";

    /// <summary>
    /// What the answer says once about its elements: how many have no description (the API answers never give one; the
    /// environment's public elements give it where there is one), and how many consumed elements' kinds are not known.
    /// </summary>
    private static List<string> ElementNotes(Dictionary<string, object?>? exposes, List<Dictionary<string, object?>>? consumedBy, List<Dictionary<string, object?>>? consumes,
        bool publicElementsRead = true)
    {
        // Each element once: an exposed element is listed again under each application that uses it, so rows are grouped by
        // module (its Key, else its name) and element name.
        static List<Dictionary<string, object?>> ElementsOf(IEnumerable<Dictionary<string, object?>?> apis) => apis.OfType<Dictionary<string, object?>>()
            .SelectMany(a => (a.GetValueOrDefault("Modules") as List<Dictionary<string, object?>>) ?? [])
            .SelectMany(m => ((m.GetValueOrDefault("PublicElements") as List<Dictionary<string, object?>>) ?? [])
                .Select(e => (Id: $"{m.GetValueOrDefault("Key") as string ?? m.GetValueOrDefault("Module") as string}|{e.GetValueOrDefault("Name")}", Element: e)))
            .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Select(x => x.Element).FirstOrDefault(e => e.GetValueOrDefault("Description") is string { Length: > 0 })
                ?? g.Select(x => x.Element).FirstOrDefault(e => e.GetValueOrDefault("Kind") is string { Length: > 0 }) ?? g.First().Element)
            .ToList();
        static string Elements(int n) => $"{n} element{(n == 1 ? "" : "s")}";
        var all = ElementsOf([exposes, .. consumedBy ?? [], .. consumes ?? []]);
        var consumed = ElementsOf([.. consumedBy ?? [], .. consumes ?? []]);
        var notes = new List<string>();
        var undescribed = all.Count(e => e.GetValueOrDefault("Description") is not string { Length: > 0 });
        if (undescribed > 0)
        {
            notes.Add((undescribed == all.Count ? $"No element here has a description ({Elements(all.Count)})" : $"{undescribed} of the {Elements(all.Count)} have no description")
                + ": the environment's public elements (GetPublicElements) are where a description comes from (the API answers never carry one), and "
                + (publicElementsRead ? "they give none for " + (undescribed == 1 ? "it." : "them.") : "they couldn't be read (see the ElementNames problem)."));
        }

        var kindless = consumed.Count(e => e.GetValueOrDefault("Kind") is not string { Length: > 0 });
        if (kindless > 0)
        {
            notes.Add($"{kindless} of the {consumed.Count} used elements (consumedBy, consumes) have no kind: "
                + (publicElementsRead ? "neither Exposes nor the environment's public elements name " + (kindless == 1 ? "it" : "them") + " by key"
                    : "Exposes doesn't name " + (kindless == 1 ? "it" : "them") + " by key and the environment's public elements couldn't be read (see the ElementNames problem)")
                + ", and the server's answer gives the producer module's kind, not the element's.");
        }

        return notes;
    }

    /// <summary>
    /// The provider's GetApplicationConsumedAPI for one application, kept as the module list is. It answers who uses the
    /// application: one entry per application that uses its elements (Name, Key, APIHash and ApplicationKind are that
    /// user's), each with the application's own modules and the elements of them it uses.
    /// </summary>
    private static List<object> ConsumedApi(Connection connection, object appKey, bool refresh, bool gated = true)
    {
        List<object> Fetch(Connection c)
        {
            List<object> Raw() => Reflect.Enumerate(Reflect.Call(c.Provider, "GetApplicationConsumedAPI", appKey));
            if (gated)
            {
                return Run(Raw, what: "GetApplicationConsumedAPI");
            }

            // Several at once, outside the one-at-a-time gate, as bulk work does; still with Run's timeout.
            return Timing.Measure("GetApplicationConsumedAPI", () =>
            {
                var task = Task.Run(Raw);
                if (!task.Wait(TimeSpan.FromSeconds(120)))
                {
                    throw new BridgeException("Service Studio didn't answer GetApplicationConsumedAPI within 120 s.");
                }

                return task.Result;
            });
        }

        return Cached(connection, "consumedApi:" + IdOf(appKey), refresh, Fetch).Data;
    }

    /// <summary>How many applications' GetApplicationConsumedAPI Consumes asks at once.</summary>
    private const int ConsumedApiWorkers = 4;

    /// <summary>
    /// Each application's GetApplicationConsumedAPI answer, or why it failed, in the applications' order; NotAsked names those
    /// not started before the deadline (never left out in silence).
    /// </summary>
    private static (List<(object Producer, List<object>? Users, string? Error)> Answers, List<string> NotAsked) ConsumedApis(
        Connection connection, IReadOnlyList<object> applications, bool refresh, TimeSpan deadline)
    {
        var answers = new (object Producer, List<object>? Users, string? Error)?[applications.Count];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Parallel.For(0, applications.Count, new ParallelOptions { MaxDegreeOfParallelism = ConsumedApiWorkers }, i =>
        {
            if (clock.Elapsed >= deadline)
            {
                return;
            }

            var producer = applications[i];
            try
            {
                var key = Reflect.Get(producer, "Key") ?? throw new BridgeException("it has no key");
                answers[i] = (producer, ConsumedApi(connection, key, refresh, gated: false), null);
            }
            catch (Exception ex)
            {
                answers[i] = (producer, null, Reflect.Unwrap(ex).Message);
            }
        });
        var notAsked = applications.Where((_, i) => answers[i] == null).Select(a => Reflect.TryGet(a, "Name") as string ?? KeyId(Reflect.TryGet(a, "Key")) ?? "(unnamed)").ToList();
        return (answers.OfType<(object Producer, List<object>? Users, string? Error)>().ToList(), notAsked);
    }
    /// <summary>
    /// ConsumedBy: the application's GetApplicationConsumedAPI answer, one row per application that uses its elements:
    /// Consumer (and Name) is that application, Modules the used application's own modules with the elements it uses.
    /// InApplication marks the application's use of its own elements (one module of it using another). ApplicationApi then
    /// marks consumers the application list lacks (Listed false) and adds those the dependency graph finds (FromDependencies).
    /// </summary>
    private static List<Dictionary<string, object?>> ConsumedByRows(string? appId, string appName, IEnumerable<object> answer, ApiNames names) =>
        answer.Select(entry =>
        {
            var row = ApplicationApiRow(entry, names, consumed: true);
            row["Consumer"] = row.GetValueOrDefault("Name");
            var entryId = IdOf(Reflect.TryGet(entry, "Key"));
            if (entryId != null ? entryId == appId : string.Equals(row.GetValueOrDefault("Name") as string, appName, StringComparison.OrdinalIgnoreCase))
            {
                row["InApplication"] = true;
            }

            return row;
        }).ToList();

    /// <summary>
    /// Consumes: from each other application's GetApplicationConsumedAPI answer, the entry whose user is this application:
    /// Producer (and Name, Key, ApplicationKind) is the application used, Modules its modules with the elements this one uses.
    /// The entry's own hashes and kind are the user's (this application's), so they are not carried. Failed: each
    /// application whose answer failed, with the reason. Sorted by producer.
    /// </summary>
    private static (List<Dictionary<string, object?>> Rows, List<string> Failed) ConsumesRows(
        string? appId, string appName, IEnumerable<(object Producer, List<object>? Users, string? Error)> answers, ApiNames names)
    {
        var rows = new List<Dictionary<string, object?>>();
        var failed = new List<string>();
        foreach (var (producer, users, error) in answers)
        {
            var producerName = Reflect.TryGet(producer, "Name") as string;
            if (users == null)
            {
                failed.Add($"{producerName ?? "(unnamed)"}: {error ?? "no answer"}");
                continue;
            }

            foreach (var entry in users)
            {
                var entryId = IdOf(Reflect.TryGet(entry, "Key"));
                var isThis = entryId != null ? entryId == appId : string.Equals(Reflect.TryGet(entry, "Name") as string, appName, StringComparison.OrdinalIgnoreCase);
                if (!isThis)
                {
                    continue;
                }

                var used = ApplicationApiRow(entry, names, consumed: true);
                var row = new Dictionary<string, object?>
                {
                    ["Name"] = producerName,
                    ["Producer"] = producerName,
                    ["Key"] = Reflect.TryGet(producer, "Key"),
                    ["ApplicationKind"] = Reflect.TryGet(producer, "ApplicationKind")?.ToString(),
                    ["Modules"] = used["Modules"],
                };
                rows.Add(row);
            }
        }

        rows.Sort((a, b) => string.Compare(a["Name"] as string, b["Name"] as string, StringComparison.OrdinalIgnoreCase));
        return (rows, failed);
    }

    /// <summary>
    /// What an application exposes and who uses it, as the server answers them, asked of the connection's provider
    /// (ServerCommunicationsProvider's GetApplicationAPI and GetApplicationConsumedAPI, what Service Studio's application pages
    /// call): the ServiceCenter ApplicationManagementService declares both, but there they only throw NotImplementedException.
    /// GetApplicationConsumedAPI answers the applications that use this one's elements (not the ones it uses): it becomes
    /// ConsumedBy. A part that fails is named in problems and comes back null.
    /// </summary>
    private static (object? ExposedApi, List<object>? ConsumedBy) ExposesAndConsumedBy(object provider, object key, List<Dictionary<string, object?>> problems)
    {
        var exposed = Part(problems, "Exposes", () =>
            Run(() => Reflect.Call(provider, "GetApplicationAPI", key), what: "GetApplicationAPI") ?? throw new BridgeException("GetApplicationAPI answered nothing."));
        var consumedBy = Part(problems, "ConsumedBy", () =>
            Run(() => Reflect.Enumerate(Reflect.Call(provider, "GetApplicationConsumedAPI", key)), what: "GetApplicationConsumedAPI"));
        return (exposed, consumedBy);
    }

    /// <summary>
    /// The commits since start (both sides of ListCommits' pair: modules and extensions) and the developer operations, asked of
    /// the connection's provider (ServerCommunicationsProvider's ListCommits and GetDeveloperOperations): the ServiceCenter
    /// PublishService behind Provider.PublishService declares both, but there they only throw NotImplementedException. A part
    /// that fails is named in problems and comes back null.
    /// </summary>
    private static (List<object>? Commits, List<Dictionary<string, object?>>? Operations) CommitsAndOperations(
        object provider, DateTime start, List<Dictionary<string, object?>> problems)
    {
        var commits = Part(problems, "ListCommits", () =>
        {
            var pair = Run(() => Reflect.Call(provider, "ListCommits", 0, 0, start), what: "ListCommits") ?? throw new BridgeException("ListCommits answered nothing.");
            var all = new List<object>();
            foreach (var side in new[] { "First", "Second" })
            {
                all.AddRange(Reflect.Enumerate(Reflect.TryGet(pair, side)));
            }

            return all;
        });

        var operations = Part(problems, "DeveloperOperations", () =>
            Run(() => Reflect.Enumerate(Reflect.Call(provider, "GetDeveloperOperations", start)), what: "GetDeveloperOperations")
                .Select(o => Reflect.Pick(o, "DeveloperUsername", "ESpaceName"))
                .ToList());
        return (commits, operations);
    }

    /// <summary>
    /// Each module's application, from a module list (the environment's): by module key, else by name when only one
    /// application has a module of that name.
    /// </summary>
    private sealed record ModuleApplications(IReadOnlyDictionary<string, string> ByKey, IReadOnlyDictionary<string, string> ByName)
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

        var byName = names.Where(n => n.Value.Count == 1).ToDictionary(n => n.Key, n => n.Value.First(), StringComparer.OrdinalIgnoreCase);
        return new ModuleApplications(byKey, byName);
    }

    /// <summary>
    /// The change rows, newest first. ListCommits' commits carry no application (the server leaves ApplicationName empty):
    /// each gets its module's from the module list, by key, else by name. Unknown: the modules whose application is in
    /// neither (deleted since, or a list that couldn't be read), each once.
    /// </summary>
    private static (List<Dictionary<string, object?>> Rows, List<string> Unknown) ChangeRows(IEnumerable<object> commits, ModuleApplications applications)
    {
        var rows = commits
            .OrderByDescending(m => Reflect.TryGet(m, "UploadDate") is DateTime uploaded ? uploaded : DateTime.MinValue)
            .Select(m =>
            {
                var row = ModuleRow(m);
                if (row.GetValueOrDefault("ApplicationName") is not string { Length: > 0 }
                    && applications.Of(Reflect.TryGet(m, "Key"), row.GetValueOrDefault("Name") as string) is { } application)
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
    /// What was published since a date, newest first: module, application, version, who, when and the commit message, as the
    /// server lists commits (ListCommits), each with its module's application from the module list. Where that call is
    /// missing or fails, each module's latest upload from the module list stands in (the answer says so). The developer
    /// operations Service Studio reports since that date come along, each with its module's application too.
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
            commits = modules.Where(m => Reflect.TryGet(m, "UploadDate") is DateTime uploaded && uploaded >= start).ToList();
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

        // Not a problem here: the changes are whole. oml studio changes makes it one with --app, where it can leave changes out.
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
