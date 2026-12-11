using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    /// <summary>The tabs open in windows signed in to the connection's environment.</summary>
    private static IEnumerable<object> OpenTabs(Connection connection)
    {
        var runtimeType = Reflect.FindType("ServiceStudio.Presenter.RuntimeImplementation", "ServiceStudio.Presenter");
        var runtime =
            Reflect.Static(runtimeType, "Instance")
            ?? throw new BridgeException("Service Studio hasn't finished starting.");
        return Reflect.Enumerate(Reflect.TryGet(runtime, "Aggregators")).Where(a => string.Equals(
            Reflect.TryGet(
                Reflect.TryGet(
                    Reflect.TryGet(Reflect.TryGet(a, "ServerCommunicationsProvider"), "LoginInfo"), "HostInfo"),
                "HostName") as string,
            connection.Host,
            StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// One consumer's usages: as open, when it is and can be read, else its published version loaded
    /// in memory, as Find Usages in all Modules downloads it.
    /// </summary>
    private static UsageResult SearchConsumer(
        Connection connection, UsageApi usage, ConsumerToSearch consumer, object elementKey, PartTarget? part)
    {
        if (consumer.Open != null)
        {
            try
            {
                return new UsageResult(CountIn(usage, consumer.Open, elementKey, part), "open in Service Studio", null);
            }
            catch (Exception ex)
            {
                // An edit under way can change the module while it's read: the published version is read instead.
                Log.Info(
                    $"getElementConsumers: reading {consumer.Name} as open failed ({Reflect.Unwrap(ex).Message}); loading its published version");
            }
        }

        try
        {
            var api = ElementConsumersMembers();
            var (_, bytes) = Timing.Measure("DownloadESpace", () => Download(connection, 0, consumer.Key));
            loadSlot.Wait();
            try
            {
                var eSpace = api.Load.Invoke(null, [bytes, null, null, null, null, null, null])
                    ?? throw new BridgeException("Service Studio loaded nothing from its OML.");
                try
                {
                    return new UsageResult(CountIn(usage, eSpace, elementKey, part), "published version", null);
                }
                finally
                {
                    (eSpace as IDisposable)?.Dispose();
                }
            }
            finally
            {
                loadSlot.Release();
            }
        }
        catch (Exception ex)
        {
            var e = Reflect.Unwrap(ex);
            Log.Info($"getElementConsumers: searching {consumer.Name} failed ({e.GetType().Name}: {e.Message})");
            return new UsageResult(0, string.Empty, e.Message);
        }
    }

    /// <summary>
    /// How many places in the module use the element or its part: none when the module has no
    /// reference to it, or holds it out of sight (Find Usages skips what isn't user-visible).
    /// </summary>
    private static int CountIn(UsageApi usage, object eSpace, object elementKey, PartTarget? part)
    {
        var reference = usage.KeyFind.Invoke(elementKey, [eSpace]);
        if (reference == null)
        {
            return 0;
        }

        var target = part == null
            ? reference
            : Reflect.Enumerate(Reflect.TryGet(reference, part.Collection)).FirstOrDefault(p => part.ActionKind != null
                ? Equals(Reflect.TryGet(p, "AbstractObjectKind"), part.ActionKind)
                : KeyId(Reflect.TryGet(p, "OriginalKey")) == part.OriginalKey);
        if (target == null || usage.UserVisible.GetValue(target) is not true)
        {
            return 0;
        }

        // A reference entity's own Identifier, Label, Order By and indexes point at its attributes: Find Usages
        // lists them for an attribute, but they're the producer's definition, not the consumer's use.
        var search = new UsageSearch(usage, target, part != null ? reference : null);
        foreach (var referer in search.ReferersOf(target))
        {
            if (usage.Calls.Any(t => t.IsInstanceOfType(referer)))
            {
                // A call (or an aggregate's source), then what reads its result, as Find Usages nests them.
                var before = search.Count;
                search.Visit(referer, false, target, 0);
                if (search.Count > before)
                {
                    foreach (var reader in search.ReferersOf(referer))
                    {
                        search.Visit(reader, false, referer, 1);
                    }
                }

                continue;
            }

            // An expression typed by the element (not mentioning it) isn't a usage.
            var typedOnly =
                usage.ObjectExpression?.IsInstanceOfType(referer) == true
                && ReferenceEquals(Reflect.TryGet(referer, "ExpressionType"), target);
            search.Visit(referer, typedOnly, target, 0);
        }

        // Find Usages searches an entity's or structure's attributes with it, an entity's identifier and static
        // records, its entity actions, and a role's exception.
        if (usage.NamedRecord.IsInstanceOfType(target))
        {
            foreach (var attribute in Reflect.Enumerate(usage.Attributes.Invoke(target, null)))
            {
                search.VisitReferers(attribute);
            }

            if (usage.Entity.IsInstanceOfType(target))
            {
                if (usage.IdentifierType.GetValue(target) is { } identifier)
                {
                    foreach (var referer in search.ReferersOf(identifier))
                    {
                        var parent = usage.GetParent.Invoke(referer, null);
                        if (usage.AnonymousAttribute.IsInstanceOfType(referer) || parent == null
                            || usage.UserVisible.GetValue(parent) is true)
                        {
                            search.Visit(referer, true, identifier, 0);
                        }
                    }
                }

                if (usage.IsStaticEntity.GetValue(target) is true)
                {
                    foreach (var record in Reflect.Enumerate(usage.StaticRecords.Invoke(target, null)))
                    {
                        search.VisitReferers(record);
                    }
                }
            }
        }

        foreach (var action in Reflect.Enumerate(usage.DirectChildren.GetValue(target))
            .Where(usage.ElementAction.IsInstanceOfType))
        {
            search.VisitReferers(action);
        }

        if (usage.Role.IsInstanceOfType(target) && usage.RoleException.GetValue(target) is { } roleException)
        {
            search.VisitReferers(roleException);
        }

        return search.Count;
    }

    /// <summary>
    /// The public element with this key: a top-level element of the module, or one in its folders,
    /// as Service Studio's own key lookup finds it.
    /// </summary>
    private static object? FindReferenceable(ElementConsumersApi api, object parent, string elementId, int depth = 0)
    {
        foreach (var child in Reflect.Enumerate(api.Children.GetValue(parent)))
        {
            if (api.Referenceable.IsInstanceOfType(child) && KeyId(Reflect.TryGet(child, "Key")) == elementId)
            {
                return child;
            }

            // Folders hold elements; nothing nests deeper than a few folders.
            if (depth < 16 && api.Container.IsInstanceOfType(child)
                && FindReferenceable(api, child, elementId, depth + 1) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private static ElementConsumersApi? elementConsumers;

    /// <summary>
    /// The public Service Studio members getElementConsumers uses: ESpace's read-only loader, the
    /// interfaces of a referenceable element and of what holds them, and the element overload of the
    /// server's consumer list.
    /// </summary>
    private static ElementConsumersApi ElementConsumersMembers()
    {
        if (elementConsumers != null)
        {
            return elementConsumers;
        }

        var eSpace = Reflect.FindType("ServiceStudio.Model.ESpace", "ServiceStudio.Framework");
        var load = eSpace.GetMethods(BindingFlags.Public | BindingFlags.Static).SingleOrDefault(m =>
                m.Name == "LoadUnregisteredAndReadOnly" && m.GetParameters() is { Length: 7 } p
                    && p[0].ParameterType == typeof(byte[]))
            ?? throw new BridgeException("ESpace.LoadUnregisteredAndReadOnly(byte[], …) is missing");
        var children =
            Reflect.FindType("ServiceStudio.Model.AbstractObject", "ServiceStudio.Framework")
                .GetProperty("DirectChildren")
            ?? throw new BridgeException("AbstractObject.DirectChildren is missing");
        var getConsumers =
            Reflect.FindType(
                "ServiceStudio.ServerCommunications.API.IApplicationManagementService",
                "ServiceStudio.ServerCommunications.API")
                .GetMethod("GetConsumers", [typeof(object)])
            ?? throw new BridgeException("IApplicationManagementService.GetConsumers(object) is missing");
        return elementConsumers = new ElementConsumersApi(
            load,
            Reflect.FindType("ServiceStudio.Model.Interfaces.ITopLevelReferenceableElement", "ServiceStudio.Framework"),
            Reflect.FindType(
                "ServiceStudio.Model.Interfaces.ITopLevelReferenceableElementParent", "ServiceStudio.Framework"),
            children,
            getConsumers);
    }

    private static UsageApi? usageApi;

    /// <summary>The public Service Studio members the usage count reads (getElementConsumers with countUsages or
    /// part).</summary>
    private static UsageApi UsageMembers()
    {
        if (usageApi != null)
        {
            return usageApi;
        }

        const string Framework = "ServiceStudio.Framework";
        const BindingFlags Instance = BindingFlags.Public | BindingFlags.Instance;
        Type T(string name) => Reflect.FindType(name, Framework);
        PropertyInfo Property(Type type, string name, bool declaredOnly = false) =>
            type.GetProperty(name, Instance | (declaredOnly ? BindingFlags.DeclaredOnly : BindingFlags.Default))
            ?? throw new BridgeException($"{type.Name}.{name} is missing");
        MethodInfo Method(Type type, string name, params Type[] parameters) =>
            type.GetMethod(name, Instance, parameters) ?? throw new BridgeException($"{type.Name}.{name} is missing");
        object Descriptor(Type type, string name) =>
            type.GetField(name, BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                ?? throw new BridgeException($"{type.Name}.{name} is missing");

        var abstractObject = T("ServiceStudio.Model.AbstractObject");
        var isBeingUsed =
            T("ServiceStudio.Model.ModelExtensions").GetMethods(BindingFlags.Public | BindingFlags.Static)
                .SingleOrDefault(m =>
                m.Name == "IsBeingUsed" && m.GetParameters() is { Length: 3 } p
                    && p.All(x => x.ParameterType == abstractObject))
            ?? throw new BridgeException(
                "ModelExtensions.IsBeingUsed(AbstractObject, AbstractObject, AbstractObject) is missing");
        var modelObject = T("ServiceStudio.Model.Interfaces.IObject");
        var descriptor = T("ServiceStudio.Model.PropertyDescriptors.PropertyDescriptor");
        var typeRecordDefinition = T("ServiceStudio.Model.PropertyDescriptors.ITypeRecordDefinitionPropertyDescriptor");
        var propertyObject = T("ServiceStudio.Model.Interfaces.IPropertyObject");
        var anonymousAttribute = T("ServiceStudio.Model.AnonymousStructureAttribute");
        var argument = T("ServiceStudio.Model.Argument");
        var eventFilter = T("ServiceStudio.Model.EventFilter");
        var namedRecord = T("ServiceStudio.Model.AbstractNamedRecord");
        var entity = T("ServiceStudio.Model.AbstractEntity");
        var role = T("ServiceStudio.Model.AbstractRole");
        var key = T("ServiceStudio.Model.GlobalCompoundKey");
        var keyCreate = key.GetMethod("Create", BindingFlags.Public | BindingFlags.Static, [abstractObject])
            ?? throw new BridgeException("GlobalCompoundKey.Create(AbstractObject) is missing");
        return usageApi = new UsageApi(
            Property(abstractObject, "Referers"),
            Property(abstractObject, "IsUserVisible"),
            isBeingUsed,
            Method(abstractObject, "GetParent"),
            Property(abstractObject, "DirectChildren"),
            Property(abstractObject, "Properties"),
            Method(descriptor, "IsUserVisible", modelObject),
            Method(descriptor, "GetValue", modelObject),
            typeRecordDefinition,
            Property(typeRecordDefinition, "TypePropertyDescriptor"),
            propertyObject,
            Property(propertyObject, "AssociatedProperty"),
            Property(
                T("ServiceStudio.Model.PropertyDescriptors.IPropertyModelObjectPropertyDescriptor"),
                "AsPropertyDescriptor"),
            Method(propertyObject, "GetReferedObjectLocations", abstractObject),
            T("ServiceStudio.Model.ListType"),
            anonymousAttribute,
            Property(anonymousAttribute, "Parent", declaredOnly: true),
            Type.GetType($"ServiceStudio.Expressions.AbstractObjectExpression, {Framework}"),
            argument,
            Descriptor(argument, "ParameterPropertyDescriptor"),
            Descriptor(T("ServiceStudio.Model.AbstractLink"), "TargetNodePropertyDescriptor"),
            eventFilter,
            Descriptor(eventFilter, "AttributePropertyDescriptor"),
            [
                T("ServiceStudio.Model.Nodes+AbstractExecuteAction"),
                T("ServiceStudio.Model.ScriptNodes+ExecuteScriptAction"),
                T("ServiceStudio.Model.ProcessNodes+ExecuteProcess"),
                T("ServiceStudio.Model.Nodes+AbstractGoToDestinationNode"),
                T("ServiceStudio.Model.SimpleQueryRecord"),
            ],
            namedRecord,
            Method(namedRecord, "GetAttributes"),
            entity,
            Property(entity, "IdentifierType", declaredOnly: true),
            Property(entity, "IsStaticEntity"),
            Method(entity, "GetStaticRecords"),
            T("ServiceStudio.Model.AbstractElementActionSignature"),
            role,
            Property(role, "RoleException"),
            keyCreate,
            Method(key, "TryGetObject", T("ServiceStudio.Model.ESpace")));
    }
}
