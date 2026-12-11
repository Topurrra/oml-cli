using System.Globalization;
using System.Reflection;

namespace ServiceStudioBridge;

/// <summary>
/// Two read-only views of the environment that Service Studio's own services answer, both on the connection oml studio
/// already has: what an application exposes, who uses it and what it uses (getApplicationApi), and what was published
/// lately and by whom (listChanges). Members are looked up by name when a call is made: a build that renamed one fails
/// that call with the member named (and status says so under Capabilities), it never takes Service Studio down.
/// </summary>
internal static partial class Studio
{
    private static readonly string[] ModuleRowFields =
        [
            "Name",
            "ApplicationName",
            "Kind",
            "ESpaceKind",
            "Version",
            "VersionId",
            "UploadDate",
            "UploaderUsername",
            "UploaderName",
            "CommitMessage",
            "IsActive"];

    /// <summary>
    /// The members getApplicationApi and listChanges call on the connection's provider (ServerCommunicationsProvider,
    /// name and parameter count). The ServiceCenter services behind Provider.ApplicationManagementService and
    /// Provider.PublishService declare the same four, but in Service Studio 11.55 their bodies only throw
    /// NotImplementedException: the provider's own (WebServicesServerCommunicationsProvider) are the ones that ask the
    /// server. </summary>
    private static readonly (string Name, int Parameters, string Tool)[] ProviderFeedCalls =
        [
            ("GetApplicationAPI", 1, ApiTool),
            ("GetApplicationConsumedAPI", 1, ApiTool),
            ("ListCommits", 3, ChangesTool),
            ("GetDeveloperOperations", 1, ChangesTool)];

    /// <summary>
    /// The members getApplicationApi calls on Provider.ApplicationManagementService (they answer there). Fallback: what
    /// getApplicationApi does without the member (null: it can't answer that part), so a build without it is degraded,
    /// not off. </summary>
    private static readonly (string Name, int Parameters, string? Fallback)[] ServiceFeedCalls =
    [
        ("GetApplicationDetails", 1, null),
        ("GetApplicationUrl", 2, null),
        (
            "GetApplicationDependenciesDetails",
            1,
            "getApplicationApi then asks every application for consumes, under its deadline, and can't complete ConsumedBy or Consumes from the dependency graph: each says so under problems, exit 1"),
    ];

    private const string ApiTool = "getApplicationApi";
    private const string ChangesTool = "listChanges";

    /// <summary>The provider class Service Studio asks the server through (ServerCommunicationsProvider's
    /// implementation in 11.55).</summary>
    private const string WebServicesProvider = "WebServicesServerCommunicationsProvider";

    /// <summary>
    /// The members getApplicationApi and listChanges call, to check without a call: "ok"; "ok, with less: ..." naming
    /// each member a tool does without at run time (and what it does instead); or, thrown, the first member a tool
    /// needs that is missing or only throws, with the tool that calls it.
    /// Each is checked where it is called: declared on the type the call goes through, and, in the class the call
    /// reaches (each signed-in window's own provider and application service, else
    /// WebServicesServerCommunicationsProvider and ServiceCenter's ApplicationManagementService by name), a body that
    /// does more than throw NotImplementedException (a declared stub is no answer). Never every subclass: one Service
    /// Studio does not use (offline, test) may well throw. </summary>
    private static string FeedMembers()
    {
        var provider =
            Reflect.FindType(
                "ServiceStudio.ServerCommunications.ServerCommunicationsProvider",
                "ServiceStudio.ServerCommunications");
        var service =
            Reflect.FindType(
                "ServiceStudio.ServerCommunications.API.IApplicationManagementService",
                "ServiceStudio.ServerCommunications.API");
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

        var serviceImplementations =
            live.Select(p => Reflect.TryGet(p, "ApplicationManagementService")?.GetType()).OfType<Type>().Distinct()
                .ToList();
        if (serviceImplementations.Count == 0)
        {
            try
            {
                if (Type.GetType(
                    "ServiceStudio.ServerCommunications.ServiceCenter.ApplicationManagementService, ServiceStudio.ServerCommunications.ServiceCenter") is { } named)
                {
                    serviceImplementations.Add(named);
                }
            }
            catch (Exception ex)
            {
                Log.Info(
                    $"ApplicationManagementService's implementation couldn't be loaded for the check: {Reflect.Unwrap(ex).Message}");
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
    /// The provider classes the feed calls reach: the runtime type of each connection's provider when a window has one,
    /// else the class named name (in the provider's assembly first, then the others loaded); empty when neither is
    /// there. </summary>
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
            named =
                AppDomain.CurrentDomain.GetAssemblies().Where(a => a != provider.Assembly && !a.IsDynamic)
                    .SelectMany(LoadableTypes).Where(Named).Distinct().ToList();
        }

        return named;
    }

    /// <summary>
    /// The check behind FeedMembers, on the types given: the provider declares each call and none of its
    /// implementations only throws NotImplementedException; the same for the application service's calls and the
    /// service's implementations. A member a tool needs throws, naming the tool; the members a tool does without at run
    /// time are returned (degraded), each with what the tool does instead.
    /// </summary>
    private static List<string> FeedMembersOf(
        Type provider,
        IReadOnlyList<Type> providerImplementations,
        Type service,
        IReadOnlyList<Type> serviceImplementations)
    {
        foreach (var (name, count, tool) in ProviderFeedCalls)
        {
            _ =
                MethodOf(provider, name, count)
                ?? throw new BridgeException($"{provider.Name}.{name} is missing ({tool} calls it)");
            foreach (var implementation in providerImplementations)
            {
                if (MethodOf(implementation, name, count) is { } method && ThrowsNotImplemented(method))
                {
                    throw new BridgeException(
                        $"{implementation.Name}.{name} only throws NotImplementedException in this Service Studio build ({tool} calls it)");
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

                return serviceImplementations.FirstOrDefault(
                    i => ImplementationOf(i, declared) is { } method && ThrowsNotImplemented(method)) is { } stub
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
    /// The data members getApplicationApi and listChanges read from the answers, on the types the calls declare: a
    /// build that renamed one would name modules, kinds or the address wrong at call time while the calls themselves
    /// still answer. Needed (thrown, naming the tool): GetApplicationAPI's modules (UID, PublicElements) and their
    /// elements (Key, Name); the module list's rows (Key, Name, ApplicationName); the details' Modules. Done without at
    /// run time (returned, with what the tool does instead): the provider's BaseHostUri; the public elements (Key,
    /// Type, ApplicationName, Description); the details' FrontOfficeESpaceKey.
    /// </summary>
    private static List<string> FeedDataMembers(Type provider, Type service)
    {
        var degraded = new List<string>();

        static Type Called(Type owner, string name, int parameters, string tools) =>
            (MethodOf(owner, name, parameters)
                ?? throw new BridgeException($"{owner.Name}.{name} is missing ({tools})")).ReturnType;

        static Type Require(Type owner, string tools, params string[] members)
        {
            Type? last = null;
            foreach (var member in members)
            {
                last =
                    DataMemberType(owner, member)
                    ?? throw new BridgeException($"{owner.Name}.{member} is missing ({tools})");
            }

            return last!;
        }

        void Optional(Type owner, string fallback, params string[] members)
        {
            var missing = members.Where(m => DataMemberType(owner, m) == null).ToList();
            if (missing.Count > 0)
            {
                degraded.Add(
                    $"{string.Join(", ", missing.Select(m => $"{owner.Name}.{m}"))} {(missing.Count == 1 ? "is" : "are")} missing ({fallback})");
            }
        }

        static Type Items(Type owner, Type list, string what) =>
            ElementTypeOf(list)
                ?? throw new BridgeException(
                    $"{owner.Name}'s {what} is no list in this Service Studio build ({list.Name})");

        const string Api = ApiTool + " reads it";
        Optional(provider, ApiTool + " then builds page addresses on https:// and the host's name", "BaseHostUri");
        var api = Called(provider, "GetApplicationAPI", 1, ApiTool + " calls it");
        var moduleApi = Items(api, Require(api, Api, "Modules"), "Modules");
        var element = Items(moduleApi, Require(moduleApi, Api, "UID", "PublicElements"), "PublicElements");
        Require(element, Api, "Key", "Name");
        var listed =
            Items(
                service, Called(service, "GetModules", 0, $"{ApiTool} and {ChangesTool} call it"), "GetModules answer");
        Require(listed, $"{ApiTool} and {ChangesTool} read it", "Key", "Name", "ApplicationName");
        const string NoElements = ApiTool + " then gives elements no description, and consumed elements no kind";
        if (MethodOf(service, "GetPublicElements", 3) is not { } publicElements)
        {
            degraded.Add($"{service.Name}.GetPublicElements is missing ({NoElements})");
        }
        else if (ElementTypeOf(publicElements.ReturnType) is not { } publicElement)
        {
            degraded.Add(
                $"{service.Name}'s GetPublicElements answer is no list in this Service Studio build ({publicElements.ReturnType.Name}; {NoElements})");
        }
        else
        {
            Optional(publicElement, NoElements, "Key");
            Optional(publicElement, ApiTool + " then gives consumed elements no kind", "Type");
            Optional(
                publicElement,
                ApiTool + " then names a module only by its key where the module list doesn't name it",
                "ApplicationName");
            Optional(publicElement, ApiTool + " then gives elements no description", "Description");
        }

        var details = Called(service, "GetApplicationDetails", 1, ApiTool + " calls it");
        Require(details, Api, "Modules");
        Optional(details, ApiTool + " then finds the front-office module by its name only", "FrontOfficeESpaceKey");
        return degraded;
    }

    /// <summary>A public instance property's or field's type (an interface's inherited ones too); null when the type
    /// has neither.</summary>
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

    /// <summary>The item type of a list type (an array, or IEnumerable of T itself or among its interfaces); null for
    /// none.</summary>
    private static Type? ElementTypeOf(Type list)
    {
        if (list.IsArray)
        {
            return list.GetElementType();
        }

        static bool Enumerable(Type t) => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>);
        return (Enumerable(list) ? list : list.GetInterfaces().FirstOrDefault(Enumerable))?.GetGenericArguments()[0];
    }

    /// <summary>A public instance method by name and parameter count (an interface's own, or a class's most derived
    /// override).</summary>
    private static MethodInfo? MethodOf(Type type, string name, int parameters) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == parameters);

    /// <summary>The method a class runs for an interface method (explicit implementations included); null when it
    /// doesn't implement it.</summary>
    private static MethodInfo? ImplementationOf(Type implementation, MethodInfo declared)
    {
        if (declared.DeclaringType is not { IsInterface: true } contract || !contract.IsAssignableFrom(implementation)
            || implementation.IsInterface)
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
    /// NotImplementedException constructor, throw. That is what a stub compiles to (6 bytes, 73 tt tt tt tt 7a, without
    /// a message). </summary>
    private static bool ThrowsNotImplemented(MethodInfo method)
    {
        byte[]? il;
        try
        {
            il = method.GetMethodBody()?.GetILAsByteArray();
        }
        catch
        {
            // No readable body: not a throwing stub.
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
            // A token that does not resolve is not a NotImplementedException constructor.
            return false;
        }
    }

    /// <summary>One part of an answer: its value, or why it could not be read (the answer still carries the other
    /// parts).</summary>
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
}
