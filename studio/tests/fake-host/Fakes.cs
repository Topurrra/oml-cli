// Stand-ins for the Service Studio types the add-on's self-test (SelfTest.cs) hands to its code: shaped like Service
// Studio 11.55.99's own (member names, parameter counts, return shapes), read by the add-on through reflection as it
// reads the real ones. FakeServiceCenterService is the ServiceCenter ApplicationManagementService and PublishService of
// that build: they declare GetApplicationAPI, GetApplicationConsumedAPI, ListCommits and GetDeveloperOperations, but
// their bodies only throw NotImplementedException; FakeWebServicesProvider is WebServicesServerCommunicationsProvider,
// which answers them.
#pragma warning disable CA1822 // members are read by name, as Service Studio's are

namespace FakeServiceStudio;

public sealed class FakeKey(Guid id)
{
    public Guid AsGuid { get; } = id;

    public override string ToString() => AsGuid.ToString();
}

/// <summary>
/// OutSystems.Communication.ServiceCenter.PublicElement as GetApplicationAPI and GetApplicationConsumedAPI fill it in
/// 11.55.99: Name, Kind, Key and the hashes only (ProducerName stays null). In a consumed answer Kind is the producer
/// module's kind. </summary>
public sealed class FakeElement
{
    public string Name = "";
    public string Kind = "Action";
    public FakeKey? Key;
    public string? ProducerName;
}

/// <summary>OutSystems.Communication.ServiceCenter.ApplicationModuleAPI: UID (the module's key), Kind, PublicElements;
/// no name.</summary>
public sealed class FakeModuleApi
{
    public Guid UID;
    public string Kind = "eSpace";
    public List<FakeElement> PublicElements = [];
}

public enum FakeReferenceElementKind
{
    Unknown,
    ReferenceAction,
    ReferenceStructure,
    ReferenceWebBlock,
    ReferenceStaticEntity,
}

/// <summary>
/// ServiceStudio.ServerCommunications.API.PublicElement (GetPublicElements): Type is the kind, ApplicationName the
/// producer module (ServiceCenter for the platform's own elements), Description the element's (the API answers never
/// carry one). </summary>
public sealed class FakePublicElementInfo
{
    public FakeKey? Key { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public FakeReferenceElementKind Type { get; set; }
    public string ApplicationName { get; set; } = "";
}

/// <summary>ServiceStudio.ServerCommunications.API.ApplicationInfo as GetApplicationDetails answers it: fields, as the
/// real one has.</summary>
public sealed class FakeApplicationDetails
{
    public string Name = "";
    public string Description = "";
    public FakeKey? FrontOfficeESpaceKey;
    public string? FrontOfficeESpaceName;
    public string ApplicationUrl = "";
    public List<FakeModuleInfo> Modules = [];
}

/// <summary>ServiceStudio.ServerCommunications.API.ApplicationDependency: an application this one depends on.</summary>
public sealed class FakeApplicationDependency
{
    public FakeKey Key = new(Guid.Empty);
    public string Name = "";
}

/// <summary>An application as ListApplications gives it.</summary>
public sealed class FakeApplicationInfo
{
    public FakeKey Key = new(Guid.Empty);
    public string Name = "";
    public string? ApplicationKind;
}

/// <summary>Model objects that hold flows and their nodes, for the layout's flow sources (names as the Model
/// API's).</summary>
public interface IFakeObjectSignature
{
    IEnumerable<T> GetAllDescendantsOfType<T>();
}

public interface IFakeAction
{
    string Name { get; }
    IEnumerable<object> Nodes { get; }
}

public interface IFakeWebScreenAction
{
    string Name { get; }
    IEnumerable<object> Nodes { get; }
}

public interface IPreparation
{
    IEnumerable<object> Nodes { get; }
}

public sealed class FakeAction(string name, params object[] nodes) : IFakeAction
{
    public string Name { get; } = name;
    public IEnumerable<object> Nodes { get; } = nodes;
}

public sealed class FakeWebScreenAction(string name, params object[] nodes) : IFakeWebScreenAction
{
    public string Name { get; } = name;
    public IEnumerable<object> Nodes { get; } = nodes;
}

public sealed class FakeWebPreparation(params object[] nodes) : IPreparation
{
    public IEnumerable<object> Nodes { get; } = nodes;
}

/// <summary>Flows that are not IAction: a data action, a UI flow's OnException (no name of its own), a process
/// callback, a process.</summary>
public interface IFakeDataAction
{
    string Name { get; }
    IEnumerable<object> Nodes { get; }
}

public interface IOnExceptionAction
{
    string Name { get; }
    IEnumerable<object> Nodes { get; }
}

public interface IFakeCallback
{
    IEnumerable<object> Nodes { get; }
}

public interface IFakeProcess
{
    string Name { get; }
    IEnumerable<object> Nodes { get; }
}

public sealed class FakeDataAction(string name, params object[] nodes) : IFakeDataAction
{
    public string Name { get; } = name;
    public IEnumerable<object> Nodes { get; } = nodes;
}

public sealed class FakeOnException(params object[] nodes) : IOnExceptionAction
{
    public string Name => "";
    public IEnumerable<object> Nodes { get; } = nodes;
}

public sealed class FakeCallback(params object[] nodes) : IFakeCallback
{
    public IEnumerable<object> Nodes { get; } = nodes;
}

public sealed class FakeProcess(string name) : IFakeProcess
{
    public string Name { get; } = name;
    public IEnumerable<object> Nodes { get; } = [];
    public IFakeCallback? OnActivityOpen { get; set; }
    public IFakeCallback? OnProcessStart { get; set; }
}

/// <summary>An eSpace: its descendants of a type, as IObjectSignature.GetAllDescendantsOfType gives them.</summary>
public sealed class FakeESpace(params object[] descendants) : IFakeObjectSignature
{
    public IEnumerable<T> GetAllDescendantsOfType<T>() => descendants.OfType<T>().ToList();
}

/// <summary>Flow nodes: an Assign, If or Switch has a Label and no Name; an action call has a Name; Start has
/// neither.</summary>
public sealed class FakeAssignNode
{
    public string Label { get; set; } = "";
}

public sealed class FakeCallNode
{
    public string Name { get; set; } = "";
}

public sealed class FakeStartNode
{
}

public sealed class FakeApplicationApi
{
    public string Name { get; set; } = "";
    public FakeKey Key { get; set; } = new(Guid.Empty);
    public string APIHash { get; set; } = "";
    public List<FakeModuleApi> Modules { get; set; } = [];
}

/// <summary>OutSystems.Communication.ServiceCenter.ModuleInfo: fields, as the real one has.</summary>
public sealed class FakeModuleInfo
{
    public string Name = "";
    public object? Key;
    public string ApplicationName = "";
    public string ModuleKind = "eSpace";
    /// <summary>The real ModuleInfo's Kind (ModuleKind.Extension for an extension); null for the eSpaces
    /// here.</summary>
    public string? Kind;
    public int Version;
    public DateTime UploadDate;
    public string UploaderUsername = "dev@example.com";
    public string CommitMessage = "";
}

public sealed class FakeOperation
{
    public string DeveloperUsername = "";
    public string ESpaceName = "";
}

/// <summary>OutSystems.RuntimeCommon.Pair: modules first, extensions second.</summary>
public sealed class FakePair(IEnumerable<FakeModuleInfo> first, IEnumerable<FakeModuleInfo> second)
{
    public IEnumerable<FakeModuleInfo> First { get; } = first;
    public IEnumerable<FakeModuleInfo> Second { get; } = second;
}

/// <summary>ServiceStudio.ServerCommunications.API.IApplicationManagementService: the members oml studio calls, with
/// Service Studio's parameter counts.</summary>
public interface IFakeApplicationService
{
    FakeApplicationDetails GetApplicationDetails(FakeKey appKey);
    string GetApplicationUrl(FakeKey appKey, CancellationToken cancellationToken);
    IEnumerable<FakeApplicationDependency> GetApplicationDependenciesDetails(FakeKey appKey);
    IEnumerable<FakeModuleInfo> GetModules();
    IEnumerable<FakePublicElementInfo> GetPublicElements(
        string? textFilter = null, string? kindFilter = null, FakeReferenceElementKind? producerApplicationType = null);
    IEnumerable<FakeApplicationInfo> ListApplications();
}

/// <summary>
/// ServiceCenter's ApplicationManagementService and PublishService in 11.55.99: details, URL, dependencies and the
/// lists answer (FakeEnvironment's), the four feed calls are stubs. ModulesFail: GetModules throws, as a module list
/// that can't be read. </summary>
public sealed class FakeServiceCenterService : IFakeApplicationService
{
    public bool ModulesFail { get; init; }

    /// <summary>More modules: in GetModules and in their application's GetApplicationDetails (an extension of Users,
    /// say).</summary>
    public List<FakeModuleInfo> ExtraModules { get; init; } = [];

    /// <summary>GetPublicElements throws, as public elements that can't be read.</summary>
    public bool PublicElementsFail { get; init; }

    /// <summary>Every module of this application (by name) is an extension, in its details and in GetModules.</summary>
    public string? ExtensionsOnly { get; init; }

    FakeModuleInfo Kinded(FakeModuleInfo m)
    {
        if (ExtensionsOnly is not null && m.ApplicationName == ExtensionsOnly) m.Kind = "Extension";
        return m;
    }

    /// <summary>GetApplicationDependenciesDetails answers these for an application (by key) instead of
    /// FakeEnvironment's.</summary>
    public Dictionary<Guid, List<FakeApplicationDependency>> ExtraDependencies { get; init; } = new();

    /// <summary>GetApplicationDependenciesDetails throws for these applications (by key), as a call that
    /// fails.</summary>
    public HashSet<Guid> DependenciesFail { get; init; } = [];

    /// <summary>Each key GetApplicationDependenciesDetails was asked for, in order.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<Guid> DependenciesAsked { get; } = new();

    /// <summary>GetConsumers throws, as module consumers that can't be read.</summary>
    public bool ConsumersFail { get; init; }

    /// <summary>Each module key GetConsumers was asked for, in order.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<Guid> ConsumersAsked { get; } = new();

    public FakeApplicationDetails GetApplicationDetails(FakeKey appKey)
    {
        var details = FakeEnvironment.Details(appKey);
        details.Modules.AddRange(ExtraModules.Where(m => m.ApplicationName == details.Name));
        details.Modules.ForEach(m => Kinded(m));
        return details;
    }

    public string GetApplicationUrl(FakeKey appKey, CancellationToken cancellationToken) =>
        "https://mock-env.example.com/Orders/";

    public IEnumerable<FakeApplicationDependency> GetApplicationDependenciesDetails(FakeKey appKey)
    {
        DependenciesAsked.Enqueue(appKey.AsGuid);
        return DependenciesFail.Contains(appKey.AsGuid)
            ? throw new InvalidOperationException("the server did not answer GetApplicationDependenciesDetails")
            : ExtraDependencies.TryGetValue(appKey.AsGuid, out var extra) ? extra
                : FakeEnvironment.Dependencies(appKey);
    }

    /// <summary>The modules that reference a module (Service Studio's module consumers): FakeEnvironment's.</summary>
    public IEnumerable<FakeModuleInfo> GetConsumers(FakeKey moduleKey)
    {
        ConsumersAsked.Enqueue(moduleKey.AsGuid);
        return ConsumersFail ? throw new InvalidOperationException("the server did not answer GetConsumers")
            : FakeEnvironment.ModuleConsumers(moduleKey.AsGuid);
    }

    public IEnumerable<FakeModuleInfo> GetModules() =>
        ModulesFail ? throw new InvalidOperationException("the server did not answer GetModules")
        : FakeEnvironment.Modules().Cast<FakeModuleInfo>().Concat(ExtraModules).Select(Kinded);

    public IEnumerable<FakePublicElementInfo> GetPublicElements(
        string? textFilter = null,
        string? kindFilter = null,
        FakeReferenceElementKind? producerApplicationType = null) =>
        PublicElementsFail ? throw new InvalidOperationException("the server did not answer GetPublicElements")
            : FakeEnvironment.PublicElements().Cast<FakePublicElementInfo>();

    public IEnumerable<FakeApplicationInfo> ListApplications() =>
        FakeEnvironment.Applications().Cast<FakeApplicationInfo>();

    public FakeApplicationApi GetApplicationAPI(FakeKey appKey) => throw new NotImplementedException();

    public IList<FakeApplicationApi> GetApplicationConsumedAPI(FakeKey appKey) => throw new NotImplementedException();

    public FakePair ListCommits(int eSpacesStartVersion, int extensionsStartVersion, DateTime startDate) =>
        throw new NotImplementedException();

    public IEnumerable<FakeOperation> GetDeveloperOperations(DateTime startDate) => throw new NotImplementedException();
}

/// <summary>An application service whose GetApplicationDetails is a stub, for the canary.</summary>
public sealed class FakeStubDetailsService : IFakeApplicationService
{
    FakeApplicationDetails IFakeApplicationService.GetApplicationDetails(FakeKey appKey) =>
        throw new NotImplementedException();

    public string GetApplicationUrl(FakeKey appKey, CancellationToken cancellationToken) =>
        "https://mock-env.example.com/Orders/";

    public IEnumerable<FakeApplicationDependency> GetApplicationDependenciesDetails(FakeKey appKey) =>
        FakeEnvironment.Dependencies(appKey);

    public IEnumerable<FakeModuleInfo> GetModules() => FakeEnvironment.Modules().Cast<FakeModuleInfo>();

    public IEnumerable<FakePublicElementInfo> GetPublicElements(
        string? textFilter = null,
        string? kindFilter = null,
        FakeReferenceElementKind? producerApplicationType = null) =>
        FakeEnvironment.PublicElements().Cast<FakePublicElementInfo>();

    public IEnumerable<FakeApplicationInfo> ListApplications() =>
        FakeEnvironment.Applications().Cast<FakeApplicationInfo>();
}

/// <summary>A public element of an older shape: no Type, for the canary's data members.</summary>
public sealed class FakeOldPublicElement
{
    public FakeKey? Key { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string ApplicationName { get; set; } = "";
}

/// <summary>An application service whose public elements lack Type, for the canary's data members.</summary>
public interface IFakeOldElementsService
{
    FakeApplicationDetails GetApplicationDetails(FakeKey appKey);
    string GetApplicationUrl(FakeKey appKey, CancellationToken cancellationToken);
    IEnumerable<FakeApplicationDependency> GetApplicationDependenciesDetails(FakeKey appKey);
    IEnumerable<FakeModuleInfo> GetModules();
    IEnumerable<FakeOldPublicElement> GetPublicElements(
        string? textFilter, string? kindFilter, FakeReferenceElementKind? producerApplicationType);
}

/// <summary>An application service of a build without GetApplicationDependenciesDetails, for the canary (api then asks
/// every application).</summary>
public interface IFakeNoDependenciesService
{
    FakeApplicationDetails GetApplicationDetails(FakeKey appKey);
    string GetApplicationUrl(FakeKey appKey, CancellationToken cancellationToken);
    IEnumerable<FakeModuleInfo> GetModules();
    IEnumerable<FakePublicElementInfo> GetPublicElements(
        string? textFilter, string? kindFilter, FakeReferenceElementKind? producerApplicationType);
}

/// <summary>ServerCommunicationsProvider: the four feed calls are abstract here; BaseHostUri is the environment's
/// address.</summary>
public abstract class FakeProviderBase
{
    public Uri BaseHostUri { get; } = new("https://mock-env.example.com/");

    public FakeServiceCenterService ApplicationManagementService { get; init; } = new();

    public FakeServiceCenterService PublishService { get; } = new();

    public abstract FakeApplicationApi GetApplicationAPI(FakeKey appKey);

    public abstract IList<FakeApplicationApi> GetApplicationConsumedAPI(FakeKey appKey);

    public abstract FakePair ListCommits(int eSpacesStartVersion, int extensionsStartVersion, DateTime startDate);

    public abstract IEnumerable<FakeOperation> GetDeveloperOperations(DateTime startDate);
}

/// <summary>
/// The environment of the api and changes checks, shaped as Service Studio 11.55.99 answered on the test account:
/// application Orders (modules Reg, RegTheme with no public elements, RegExt), used by Shop (module ShopUI); Orders
/// uses OutSystems UI (module OutSystemsUI). ListCommits' commits carry no application (the server leaves
/// ApplicationName empty). </summary>
public static class FakeEnvironment
{
    public static readonly FakeKey Orders = new(Guid.Parse("0a000000-0000-0000-0000-000000000001"));
    public static readonly FakeKey Shop = new(Guid.Parse("0a000000-0000-0000-0000-000000000002"));
    public static readonly FakeKey Ui = new(Guid.Parse("0a000000-0000-0000-0000-000000000003"));
    public static readonly Guid Reg = Guid.Parse("0b000000-0000-0000-0000-000000000001");
    public static readonly Guid RegTheme = Guid.Parse("0b000000-0000-0000-0000-000000000002");
    public static readonly Guid RegExt = Guid.Parse("0b000000-0000-0000-0000-000000000003");
    public static readonly Guid ShopUi = Guid.Parse("0b000000-0000-0000-0000-000000000004");
    public static readonly Guid OutSystemsUi = Guid.Parse("0b000000-0000-0000-0000-000000000005");
    public static readonly FakeKey GetOrders = new(Guid.Parse("0c000000-0000-0000-0000-000000000001"));
    public static readonly FakeKey OrderRec = new(Guid.Parse("0c000000-0000-0000-0000-000000000002"));
    public static readonly FakeKey Button = new(Guid.Parse("0c000000-0000-0000-0000-000000000003"));
    public static readonly FakeKey Unlisted = new(Guid.Parse("0c000000-0000-0000-0000-000000000004"));
    public static readonly FakeKey Users = new(Guid.Parse("0a000000-0000-0000-0000-000000000004"));
    public static readonly Guid UsersModule = Guid.Parse("0b000000-0000-0000-0000-000000000006");
    public static readonly FakeKey User = new(Guid.Parse("0c000000-0000-0000-0000-000000000005"));
    public static readonly FakeKey ListAppend = new(Guid.Parse("0c000000-0000-0000-0000-000000000006"));

    /// <summary>Applications neither used by Orders nor system ones: Consumes never asks them (it asked every
    /// application).</summary>
    public static readonly string[] Unrelated = ["Billing", "Crm", "Hr"];

    /// <summary>The key of Unrelated[index], as Applications gives it.</summary>
    public static FakeKey UnrelatedKey(int index) => new(Guid.Parse($"0a000000-0000-0000-0000-0000000001{index:00}"));

    /// <summary>Service Center's own module: the platform's producer, which GetModules (Modules) leaves out, as the
    /// server does.</summary>
    public static readonly Guid ServiceCenterModule = Guid.Parse("0b000000-0000-0000-0000-000000000007");

    /// <summary>GetModules: every module with its key and application.</summary>
    public static List<object> Modules() =>
    [
        new FakeModuleInfo { Name = "Reg", Key = new FakeKey(Reg), ApplicationName = "Orders" },
        new FakeModuleInfo { Name = "RegTheme", Key = new FakeKey(RegTheme), ApplicationName = "Orders" },
        new FakeModuleInfo
        {
            Name = "RegExt",
            Key = new FakeKey(RegExt),
            ApplicationName = "Orders",
            ModuleKind = "Extension"
        },
        new FakeModuleInfo { Name = "ShopUI", Key = new FakeKey(ShopUi), ApplicationName = "Shop" },
        new FakeModuleInfo
        {
            Name = "OutSystemsUI",
            Key = new FakeKey(OutSystemsUi),
            ApplicationName = "OutSystems UI"
        },
        new FakeModuleInfo { Name = "Users", Key = new FakeKey(UsersModule), ApplicationName = "Users" },
    ];

    /// <summary>GetPublicElements: the environment's public elements, with their kinds and producers.</summary>
    public static List<object> PublicElements() =>
    [
        new FakePublicElementInfo
        {
            Key = GetOrders,
            Name = "GetOrders",
            Description = "Lists the orders.",
            Type = FakeReferenceElementKind.ReferenceAction,
            ApplicationName = "Reg"
        },
        new FakePublicElementInfo
        {
            Key = OrderRec,
            Name = "OrderRec",
            Type = FakeReferenceElementKind.ReferenceStructure,
            ApplicationName = "RegExt"
        },
        new FakePublicElementInfo
        {
            Key = Button,
            Name = "Button",
            Description = "A button.",
            Type = FakeReferenceElementKind.ReferenceWebBlock,
            ApplicationName = "OutSystemsUI"
        },
        new FakePublicElementInfo
        {
            Key = User,
            Name = "User",
            Description = "A user.",
            Type = FakeReferenceElementKind.ReferenceStaticEntity,
            ApplicationName = "Users"
        },
        new FakePublicElementInfo
        {
            Key = ListAppend,
            Name = "ListAppend",
            Type = FakeReferenceElementKind.ReferenceAction,
            ApplicationName = "ServiceCenter"
        },
    ];

    /// <summary>ListApplications: Orders, Shop (uses Orders), OutSystems UI (Orders' dependency), Users (a system
    /// application) and three unrelated ones.</summary>
    public static List<object> Applications() =>
    [
        new FakeApplicationInfo { Key = Orders, Name = "Orders", ApplicationKind = "WebResponsive" },
        new FakeApplicationInfo { Key = Shop, Name = "Shop", ApplicationKind = "WebResponsive" },
        new FakeApplicationInfo { Key = Ui, Name = "OutSystems UI", ApplicationKind = "CrossDevice" },
        new FakeApplicationInfo { Key = Users, Name = "Users", ApplicationKind = "Reactive" },
        .. Unrelated.Select(
            (name, i) => (object)new FakeApplicationInfo
            {
                Key = UnrelatedKey(i),
                Name = name,
                ApplicationKind = "Reactive"
            }),
    ];

    /// <summary>GetApplicationDependenciesDetails: Orders depends on OutSystems UI (the server leaves out Users, a
    /// system application).</summary>
    public static List<FakeApplicationDependency> Dependencies(FakeKey appKey) =>
        appKey.AsGuid == Orders.AsGuid ? [new FakeApplicationDependency { Key = Ui, Name = "OutSystems UI" }] : [];

    /// <summary>GetApplicationDetails: the front-office module by key only (FrontOfficeESpaceName empty), its modules
    /// (Users: its own, else Orders').</summary>
    public static FakeApplicationDetails Details(FakeKey appKey) => new()
    {
        Name = appKey.AsGuid == Orders.AsGuid ? "Orders" : appKey.AsGuid == Users.AsGuid ? "Users" : "Other",
        FrontOfficeESpaceKey = new FakeKey(Reg),
        Modules =
            Modules().Cast<FakeModuleInfo>()
                .Where(m => m.ApplicationName == (appKey.AsGuid == Users.AsGuid ? "Users" : "Orders")).ToList(),
    };

    /// <summary>A module that references Users but is in no module list (deleted since, or hidden): its application is
    /// unknown.</summary>
    public static readonly Guid GhostModule = Guid.Parse("0b000000-0000-0000-0000-000000000008");

    /// <summary>
    /// GetConsumers: Users' module is referenced by Reg (Orders, which Users' GetApplicationConsumedAPI answer names),
    /// ShopUI (Shop, which that answer leaves out) and Ghost (in no module list); no other module has consumers here.
    /// </summary>
    public static List<FakeModuleInfo> ModuleConsumers(Guid module) => module == UsersModule
        ?
        [
            new FakeModuleInfo { Name = "Reg", Key = new FakeKey(Reg), ApplicationName = "Orders" },
            new FakeModuleInfo { Name = "ShopUI", Key = new FakeKey(ShopUi), ApplicationName = "Shop" },
            new FakeModuleInfo { Name = "Ghost", Key = new FakeKey(GhostModule) },
        ]
        : [];

    /// <summary>GetApplicationAPI of Orders: its three modules (RegTheme exposes nothing), elements without a
    /// producer.</summary>
    public static FakeApplicationApi OrdersApi() => new()
    {
        Name = "Orders",
        Key = Orders,
        APIHash = "h-orders",
        Modules =
        [
            new FakeModuleApi
            {
                UID = Reg,
                PublicElements = [new FakeElement { Name = "GetOrders", Kind = "Action", Key = GetOrders }]
            },
            new FakeModuleApi { UID = RegTheme },
            new FakeModuleApi
            {
                UID = RegExt,
                Kind = "Extension",
                PublicElements = [new FakeElement { Name = "OrderRec", Kind = "Structure", Key = OrderRec }]
            },
        ],
    };

    /// <summary>
    /// GetApplicationConsumedAPI: who uses the application. One entry per user application (its own Name, Key and
    /// APIHash), with the used application's modules and the elements of them it uses; Kind is the producer module's
    /// kind. </summary>
    public static IList<FakeApplicationApi> ConsumedApi(FakeKey appKey)
    {
        if (appKey.AsGuid == Orders.AsGuid)
        {
            return
            [
                new FakeApplicationApi
                {
                    Name = "Shop", Key = Shop, APIHash = "h-shop",
                    Modules =
                    [
                        new FakeModuleApi
                        {
                            UID = Reg,
                            PublicElements = [new FakeElement { Name = "GetOrders", Kind = "eSpace", Key = GetOrders }]
                        },
                        new FakeModuleApi
                        {
                            UID = RegExt,
                            Kind = "Extension",
                            PublicElements = [new FakeElement { Name = "OrderRec", Kind = "Extension", Key = OrderRec }]
                        },
                    ],
                },
                new FakeApplicationApi
                {
                    Name = "Orders", Key = Orders, APIHash = "h-orders",
                    Modules =
                        [
                            new FakeModuleApi
                            {
                                UID = RegExt,
                                Kind = "Extension",
                                PublicElements =
                                    [new FakeElement { Name = "OrderRec", Kind = "Extension", Key = OrderRec }]
                            }],
                },
            ];
        }

        if (appKey.AsGuid == Users.AsGuid)
        {
            return
            [
                new FakeApplicationApi
                {
                    Name = "Orders", Key = Orders, APIHash = "h-orders",
                    Modules =
                        [
                            new FakeModuleApi
                            {
                                UID = UsersModule,
                                PublicElements = [new FakeElement { Name = "User", Kind = "eSpace", Key = User }]
                            }],
                },
            ];
        }

        if (appKey.AsGuid == Ui.AsGuid)
        {
            return
            [
                new FakeApplicationApi
                {
                    Name = "Orders", Key = Orders, APIHash = "h-orders",
                    Modules =
                        [
                            new FakeModuleApi
                            {
                                UID = OutSystemsUi,
                                PublicElements =
                                    [
                                        new FakeElement { Name = "Button", Kind = "eSpace", Key = Button },
                                        new FakeElement { Name = "Unlisted", Kind = "eSpace", Key = Unlisted }]
                            }],
                },
                new FakeApplicationApi
                {
                    Name = "Shop", Key = Shop, APIHash = "h-shop",
                    Modules =
                        [
                            new FakeModuleApi
                            {
                                UID = OutSystemsUi,
                                PublicElements = [new FakeElement { Name = "Button", Kind = "eSpace", Key = Button }]
                            }],
                },
            ];
        }

        return [];
    }
}

/// <summary>
/// WebServicesServerCommunicationsProvider: the implementations that ask the server. ConsumedAsked: each key
/// GetApplicationConsumedAPI was asked for. Left out: (producer, consumer) entries its answer leaves out, as the live
/// server left out applications that reference the producer (OUIAI from OUI's answer, five of OutSystems UI's seven
/// users). Added: entries appended to a producer's answer (a consumer the application list lacks, as CloudConnectAgent
/// in Service Center's). </summary>
public sealed class FakeWebServicesProvider : FakeProviderBase
{
    public System.Collections.Concurrent.ConcurrentQueue<Guid> ConsumedAsked { get; } = new();

    public HashSet<(Guid Producer, Guid Consumer)> LeftOut { get; init; } = [];

    public Dictionary<Guid, List<FakeApplicationApi>> Added { get; init; } = new();

    public override FakeApplicationApi GetApplicationAPI(FakeKey appKey) => FakeEnvironment.OrdersApi();

    public override IList<FakeApplicationApi> GetApplicationConsumedAPI(FakeKey appKey)
    {
        ConsumedAsked.Enqueue(appKey.AsGuid);
        return
        [
            .. FakeEnvironment.ConsumedApi(appKey).Where(entry => !LeftOut.Contains((appKey.AsGuid, entry.Key.AsGuid))),
            .. (Added.GetValueOrDefault(appKey.AsGuid) ?? []),
        ];
    }

    // As the server answers: ApplicationName empty on every commit; extensions on the second side.
    public override FakePair ListCommits(int eSpacesStartVersion, int extensionsStartVersion, DateTime startDate) =>
        new(
        [
            new FakeModuleInfo
            {
                Name = "Reg",
                Key = new FakeKey(FakeEnvironment.Reg),
                Version = 1,
                UploadDate = startDate.AddMinutes(1),
                CommitMessage = "first"
            },
            new FakeModuleInfo
            {
                Name = "Reg",
                Key = new FakeKey(FakeEnvironment.Reg),
                Version = 2,
                UploadDate = startDate.AddMinutes(2),
                CommitMessage = "second"
            },
        ],
        [
            new FakeModuleInfo
            {
                Name = "RegExt",
                Key = new FakeKey(FakeEnvironment.RegExt),
                Version = 1,
                UploadDate = startDate.AddMinutes(3),
                CommitMessage = "extension"
            }]);

    public override IEnumerable<FakeOperation> GetDeveloperOperations(DateTime startDate) =>
        [new FakeOperation { DeveloperUsername = "dev@example.com", ESpaceName = "Reg" }];
}

/// <summary>A provider build whose GetApplicationAPI is a stub, for the canary.</summary>
public sealed class FakeStubProvider : FakeProviderBase
{
    public override FakeApplicationApi GetApplicationAPI(FakeKey appKey) => throw new NotImplementedException();

    public override IList<FakeApplicationApi> GetApplicationConsumedAPI(FakeKey appKey) => [];

    public override FakePair ListCommits(int eSpacesStartVersion, int extensionsStartVersion, DateTime startDate) =>
        new([], []);

    public override IEnumerable<FakeOperation> GetDeveloperOperations(DateTime startDate) => [];
}

/// <summary>A provider that lacks ListCommits altogether, for the canary.</summary>
public abstract class FakeProviderWithoutCommits
{
    public abstract FakeApplicationApi GetApplicationAPI(FakeKey appKey);

    public abstract IList<FakeApplicationApi> GetApplicationConsumedAPI(FakeKey appKey);

    public abstract IEnumerable<FakeOperation> GetDeveloperOperations(DateTime startDate);
}

/// <summary>A provider build without BaseHostUri, for the canary's data members.</summary>
public abstract class FakeProviderNoBaseUri
{
    public abstract FakeApplicationApi GetApplicationAPI(FakeKey appKey);

    public abstract IList<FakeApplicationApi> GetApplicationConsumedAPI(FakeKey appKey);

    public abstract FakePair ListCommits(int eSpacesStartVersion, int extensionsStartVersion, DateTime startDate);

    public abstract IEnumerable<FakeOperation> GetDeveloperOperations(DateTime startDate);
}

/// <summary>An API module of an older shape: Id instead of UID, for the canary's data members.</summary>
public sealed class FakeOldModuleApi
{
    public Guid Id;
    public List<FakeElement> PublicElements = [];
}

public sealed class FakeOldApplicationApi
{
    public List<FakeOldModuleApi> Modules { get; set; } = [];
}

/// <summary>A provider build whose API modules have no UID, for the canary's data members.</summary>
public abstract class FakeProviderOldApi
{
    public Uri BaseHostUri { get; } = new("https://mock-env.example.com/");

    public abstract FakeOldApplicationApi GetApplicationAPI(FakeKey appKey);

    public abstract IList<FakeApplicationApi> GetApplicationConsumedAPI(FakeKey appKey);

    public abstract FakePair ListCommits(int eSpacesStartVersion, int extensionsStartVersion, DateTime startDate);

    public abstract IEnumerable<FakeOperation> GetDeveloperOperations(DateTime startDate);
}
