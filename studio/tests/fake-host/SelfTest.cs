// The add-on's own code on stand-ins (Fakes.cs), run inside this fake ServiceStudio after the startup hook loaded the
// add-on: FAKE_HOST_SELFTEST names the file for the results, one line each ("ok <check>" or "FAIL <check>: <what was
// seen>"). It calls the add-on's private helpers by name through reflection, so it needs no reference to the add-on and
// no Service Studio: tests/studio-addin-check.ps1 runs it. Each check guards a bug a live check against Service Studio
// 11.55.99 found.
using System.Reflection;
using System.Text.Json;
using FakeServiceStudio;

internal static class SelfTest
{
    private static readonly List<string> Results = [];

    public static List<string> Run(Assembly bridge)
    {
        var studio = bridge.GetType("ServiceStudioBridge.Studio", throwOnError: true)!;
        Guard("api reads exposes and who uses it from the provider", () => ExposesAndConsumedBy(studio));
        Guard(
            "api names modules and element kinds; consumedBy and consumes the right way round", () => ApiRows(studio));
        Guard("api builds the address as Service Studio does", () => ApplicationAddress(studio));
        Guard(
            "api end to end on a stand-in connection: consumes asks only what can be used, within a deadline",
            () => ApiEndToEnd(studio));
        Guard(
            "api lists every user and every dependency, merges repeated modules, marks unlisted consumers and modules",
            () => ApiComplete(studio));
        Guard(
            "api: the consumer graph runs when the application's own dependencies fail; a system application by module consumers; one deadline",
            () => ApiGraphAndSystem(studio));
        Guard("changes end to end on a stand-in connection", () => ChangesEndToEnd(studio));
        Guard("changes give each commit its application", () => ChangeApplications(studio));
        Guard(
            "layout reads Traditional Web flows, labels, and refuses an unknown flow name", () => LayoutFlows(studio));
        Guard("getFlowLayout end to end on flows as they are read", () => FlowLayoutEndToEnd(studio));
        Guard("changes reads commits and operations from the provider", () => CommitsAndOperations(studio));
        Guard("the canary checks the members called, stubs included", () => Canary(studio));
        Guard("the checker's syntaxError gives line, column and message", () => SyntaxReply(studio));
        Guard("a module the environment lacks is not called not open", () => NotOpen(studio));
        Guard("an unknown element's step fits every caller", () => NoPublicElement(studio));
        Guard("check --keys takes the keys check prints", () => TrueChangeKeys(studio));
        return Results;
    }

    private static void Guard(string name, Action body)
    {
        try
        {
            body();
        }
        catch (Exception ex)
        {
            Fail(name, $"threw {Unwrap(ex).GetType().Name}: {Unwrap(ex).Message}");
        }
    }

    private static void Check(string name, bool condition, string seen) =>
        Results.Add(condition ? $"ok   {name}" : $"FAIL {name}: {seen}");

    private static void Fail(string name, string seen) => Results.Add($"FAIL {name}: {seen}");

    private static Exception Unwrap(Exception ex) =>
        ex is TargetInvocationException { InnerException: { } inner } ? Unwrap(inner) : ex;

    private static object? Call(Type studio, string name, params object?[] args)
    {
        var method = studio.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMethodException(studio.FullName, name);
        try
        {
            return method.Invoke(null, args);
        }
        catch (TargetInvocationException ex)
        {
            throw Unwrap(ex);
        }
    }

    /// <summary>A value tuple's item (the add-on returns named tuples; at run time they are Item1, Item2...).</summary>
    private static object? Item(object? tuple, int index) => tuple?.GetType().GetField($"Item{index}")?.GetValue(tuple);

    private static object? Prop(object? target, string name) => target?.GetType().GetProperty(name)?.GetValue(target);

    private static string Json(object? value)
    {
        try
        {
            return JsonSerializer.Serialize(value);
        }
        catch (Exception ex)
        {
            return $"({value?.GetType().Name}: {ex.Message})";
        }
    }

    private static List<Dictionary<string, object?>> Problems() => [];

    private static Dictionary<string, object?>? Dict(object? value) => value as Dictionary<string, object?>;

    private static List<Dictionary<string, object?>> Rows(object? value) =>
        (value as System.Collections.IEnumerable)?.Cast<object?>().OfType<Dictionary<string, object?>>().ToList() ?? [];

    // oml studio api: Exposes and Consumes failed with "not implemented" because the add-on called the ServiceCenter
    // ApplicationManagementService's stubs. They are asked of the provider now; the stub service still fails both
    // parts.
    private static void ExposesAndConsumedBy(Type studio)
    {
        var problems = Problems();
        var answer =
            Call(studio, "ExposesAndConsumedBy", new FakeWebServicesProvider(), FakeEnvironment.Orders, problems);
        var exposed = Item(answer, 1) as FakeApplicationApi;
        var consumedBy = Item(answer, 2) as System.Collections.IList;
        Check(
            "api: exposes from the provider's GetApplicationAPI",
            problems.Count == 0 && exposed?.Name == "Orders",
            $"exposed {Json(exposed?.Name)}, problems {Json(problems)}");
        Check(
            "api: who uses it from the provider's GetApplicationConsumedAPI",
            consumedBy is { Count: 2 },
            $"consumedBy {consumedBy?.Count}");

        var stubProblems = Problems();
        var stub =
            Call(studio, "ExposesAndConsumedBy", new FakeServiceCenterService(), FakeEnvironment.Orders, stubProblems);
        Check(
            "api: the ServiceCenter service's stubs fail both parts (what was called before)",
            Item(stub, 1) == null && Item(stub, 2) == null
            && stubProblems.Count == 2
                && stubProblems.All(
                    p =>
                        (p.GetValueOrDefault("Reason") as string ?? "")
                            .Contains("not implemented", StringComparison.OrdinalIgnoreCase)),
            $"problems {Json(stubProblems)}");
    }

    // The live check on 11.55.99: GetApplicationConsumedAPI answers who uses the application (its "consumes" listed the
    // users: Users' had Independent Modules with User_Login...), API modules carry no name (only UID: every module row
    // was unnamed), and a consumed element's Kind is its producer module's kind (eSpace, Extension). Now: ConsumedBy is
    // that answer, Consumes is worked out from the other applications' answers, modules are named by UID, element kinds
    // by key.
    private static void ApiRows(Type studio)
    {
        var ordersId = FakeEnvironment.Orders.AsGuid.ToString("D");
        var modules = Call(studio, "ModuleNamesByKey", FakeEnvironment.Modules());
        var own = Call(studio, "ElementNames", modules, FakeEnvironment.OrdersApi(), new List<object>());
        var exposes = Dict(Call(studio, "ApplicationApiRow", FakeEnvironment.OrdersApi(), own, false));
        var exposedModules = Rows(exposes?.GetValueOrDefault("Modules"));
        var moduleNames = string.Join(",", exposedModules.Select(m => m.GetValueOrDefault("Module")));
        Check(
            "api: exposes names every module by its UID, one without elements too",
            moduleNames == "Reg,RegTheme,RegExt"
            && exposedModules.All(
                m => m.GetValueOrDefault("Key") is string { Length: 36 }),
                    $"modules {moduleNames}, {Json(exposedModules.Select(m => m.GetValueOrDefault("Key")))}");
        var exposedKinds =
            string.Join(
                ",",
                exposedModules.SelectMany(m => Rows(m.GetValueOrDefault("PublicElements")))
                    .Select(e => $"{e.GetValueOrDefault("Name")}:{e.GetValueOrDefault("Kind")}"));
        Check(
            "api: exposed elements keep their kind",
            exposedKinds == "GetOrders:Action,OrderRec:Structure",
            exposedKinds);

        // description was missing on every element (the API answers never fill it): the environment's public elements
        // give it, by key.
        var described =
            Call(studio, "ElementNames", modules, FakeEnvironment.OrdersApi(), FakeEnvironment.PublicElements());
        var describedRow = Dict(Call(studio, "ApplicationApiRow", FakeEnvironment.OrdersApi(), described, false));
        var descriptions =
            string.Join(
                ",",
                Rows(describedRow?.GetValueOrDefault("Modules"))
                    .SelectMany(m => Rows(m.GetValueOrDefault("PublicElements")))
            .Select(e => $"{e.GetValueOrDefault("Name")}:{e.GetValueOrDefault("Description") ?? "(none)"}"));
        Check(
            "api: an element's description comes from the public elements, none where they have none",
            descriptions == "GetOrders:Lists the orders.,OrderRec:(none)",
            descriptions);

        // The platform's own module was (System) in consumes (named from its elements' producer, the environment's
        // module list lacking it) and ServiceCenter in Service Center's own exposes and consumedBy (named from its
        // details): the same key, two names. Now ServiceCenter in every direction, with ShownAs (System) (Manage
        // Dependencies' and the producer filters' name).
        var platform = new FakeApplicationApi
        {
            Name = "Orders",
            Key = FakeEnvironment.Orders,
            Modules =
                [
                    new FakeModuleApi
                    {
                        UID = FakeEnvironment.ServiceCenterModule,
                        PublicElements =
                            [new FakeElement { Name = "ListAppend", Kind = "eSpace", Key = FakeEnvironment.ListAppend }]
                    }]
        };
        var platformRow = Dict(Call(studio, "ApplicationApiRow", platform, described, true));
        var platformModuleRow = Rows(platformRow?.GetValueOrDefault("Modules")).FirstOrDefault();
        var withDetails = Call(studio, "ElementNames", Call(studio, "ModuleNamesByKey", new List<object>
            {
                new FakeModuleInfo
                {
                    Name = "ServiceCenter",
                    Key = new FakeKey(FakeEnvironment.ServiceCenterModule),
                    ApplicationName = "Service Center"
                }
            }), null, FakeEnvironment.PublicElements());
        var ownRow =
            Rows(Dict(Call(studio, "ApplicationApiRow", platform, withDetails, false))?.GetValueOrDefault("Modules"))
                .FirstOrDefault();
        string Named(Dictionary<string, object?>? m) =>
            $"{m?.GetValueOrDefault("Module")}/{m?.GetValueOrDefault("ShownAs")}";
        Check("api: the platform's module is ServiceCenter (ShownAs (System)) whichever application is asked about",
            Named(platformModuleRow) == "ServiceCenter/(System)"
                && Named(
                    ownRow) == "ServiceCenter/(System)", $"consumed {Named(platformModuleRow)}, own {Named(ownRow)}");

        var names =
            Call(studio, "ElementNames", modules, FakeEnvironment.OrdersApi(), FakeEnvironment.PublicElements());
        var consumedBy =
            Rows(
                Call(
                    studio,
                    "ConsumedByRows",
                    ordersId,
                    "Orders",
                    FakeEnvironment.ConsumedApi(FakeEnvironment.Orders).Cast<object>().ToList(),
                    names));
        var shop = consumedBy.FirstOrDefault();
        var shopElements =
            Rows(shop?.GetValueOrDefault("Modules")).Select(m => $"{m.GetValueOrDefault("Module")}/" + string.Join("+",
            Rows(m.GetValueOrDefault("PublicElements"))
                .Select(e => $"{e.GetValueOrDefault("Name")}:{e.GetValueOrDefault("Kind")}")));
        var shopText = string.Join(",", shopElements);
        Check(
            "api: consumedBy is who uses the application, with its own modules and the elements used",
            shop?.GetValueOrDefault("Consumer") as string == "Shop"
            && shopText
                == "Reg/GetOrders:Action,RegExt/OrderRec:Structure",
                $"{shop?.GetValueOrDefault("Consumer")} {shopText}");
        Check(
            "api: consumedBy marks the application's use of its own elements",
            consumedBy.Count == 2 && consumedBy[1].GetValueOrDefault("InApplication") is true
            && shop?.ContainsKey("InApplication") == false, Json(
                consumedBy.Select(r => r.GetValueOrDefault("InApplication"))));

        var answers = new List<(object Producer, List<object>? Users, string? Error)>
        {
            (
                FakeEnvironment.Applications()[1],
                FakeEnvironment.ConsumedApi(FakeEnvironment.Shop).Cast<object>().ToList(),
                null),
            (
                FakeEnvironment.Applications()[2],
                FakeEnvironment.ConsumedApi(FakeEnvironment.Ui).Cast<object>().ToList(),
                null),
            (
                new FakeApplicationInfo { Key = new FakeKey(Guid.NewGuid()), Name = "Broken" },
                null,
                "the server did not answer"),
        };
        var consumesNames = Call(studio, "ElementNames", modules, null, FakeEnvironment.PublicElements());
        var consumesAnswer = Call(studio, "ConsumesRows", ordersId, "Orders", answers, consumesNames);
        var consumes = Rows(Item(consumesAnswer, 1));
        var failed = Item(consumesAnswer, 2) as List<string> ?? [];
        var ui = consumes.FirstOrDefault();
        var uiModule = Rows(ui?.GetValueOrDefault("Modules")).FirstOrDefault();
        var uiElements = Rows(uiModule?.GetValueOrDefault("PublicElements"));
        var uiText =
            string.Join(
                ",",
                uiElements.Select(e => $"{e.GetValueOrDefault("Name")}:{e.GetValueOrDefault("Kind") ?? "(none)"}"));
        Check(
            "api: consumes is what the application uses, from the producers' answers",
            consumes.Count == 1 && ui?.GetValueOrDefault("Producer") as string == "OutSystems UI"
            && ui?.GetValueOrDefault("Name") as string == "OutSystems UI"
                && uiModule?.GetValueOrDefault("Module") as string == "OutSystemsUI",
            $"{consumes.Count} rows, {ui?.GetValueOrDefault("Producer")}, module {uiModule?.GetValueOrDefault("Module")}");
        Check(
            "api: a consumed element's kind is the element's, never the module's (none when unknown)",
            uiText == "Button:WebBlock,Unlisted:(none)",
            uiText);
        Check("api: consumes carries no hash of the user's own", ui?.ContainsKey("APIHash") == false, Json(ui?.Keys));
        Check(
            "api: a producer whose answer failed is named with the reason",
            failed.Count == 1 && failed[0] == "Broken: the server did not answer",
            Json(failed));

        var stranger = new FakeApplicationApi
        {
            Name = "Orders",
            Key = FakeEnvironment.Orders,
            Modules = [new FakeModuleApi { UID = Guid.Parse("0d000000-0000-0000-0000-000000000001") }]
        };
        var strangerRow = Dict(Call(studio, "ApplicationApiRow", stranger, own, false));
        var unnamed =
            Call(studio, "UnnamedModules", new List<Dictionary<string, object?>?> { strangerRow, exposes }) as string;
        Check(
            "api: a module that can't be named keeps its key and is listed",
            unnamed == "0d000000-0000-0000-0000-000000000001",
            unnamed ?? "(none)");
    }

    // api Users: no url and a Url problem guessing "not deployed": GetApplicationUrl answers an empty text for an
    // application with no address of its own, and Service Studio then builds the address from the front-office module
    // (GetPageUri).
    private static void ApplicationAddress(Type studio)
    {
        string Address(string? answered, string? details, string? frontOffice, string? baseUri)
        {
            var r = Call(studio, "ApplicationAddress", answered, details, frontOffice, baseUri);
            return $"{Item(r, 1)}|{(Item(r, 2) as string)?.Length > 0}";
        }

        const string env = "https://mock-env.example.com/";
        var users = Address("", null, "Users", env);
        Check(
            "address: empty answer and a front-office module: /<module>/",
            users == "https://mock-env.example.com/Users/|True",
            users);
        var none = Address("", "", null, env);
        Check("address: empty answer and no front-office module: none", none == "|False", none);
        var prefix = Address("orders", null, "Reg", env);
        Check(
            "address: an address prefix: base/prefix/module, as Open in Browser",
            prefix == "https://mock-env.example.com/orders/Reg|True",
            prefix);
        var absolute = Address("https://apps.example.com/Orders/", null, "Reg", env);
        Check("address: an absolute answer is kept", absolute == "https://apps.example.com/Orders/|True", absolute);
        var fromDetails = Address("", "https://apps.example.com/Shop/", "ShopUI", env);
        Check(
            "address: the details' ApplicationUrl stands in for an empty answer",
            fromDetails == "https://apps.example.com/Shop/|True",
            fromDetails);
        var noBase = Address("", null, "Users", null);
        Check("address: no environment address to build on: none", noBase == "|False", noBase);
    }

    // changes --app matched nothing: ListCommits' commits carry no application (the server leaves ApplicationName
    // empty), so every row was dropped by an application filter. Each commit gets its module's application from the
    // module list.
    private static void ChangeApplications(Type studio)
    {
        var listed = FakeEnvironment.Modules();
        listed.Add(new FakeModuleInfo { Name = "Dup", Key = new FakeKey(Guid.NewGuid()), ApplicationName = "Shop" });
        listed.Add(new FakeModuleInfo { Name = "Dup", Key = new FakeKey(Guid.NewGuid()), ApplicationName = "Orders" });
        var applications = Call(studio, "ApplicationsOfModules", listed);
        var at = new DateTime(2026, 11, 29, 8, 0, 0, DateTimeKind.Local);
        var commits = new List<object>
        {
            new FakeModuleInfo
            {
                Name = "Reg",
                Key = new FakeKey(FakeEnvironment.Reg),
                Version = 3,
                UploadDate = at.AddMinutes(4)
            },
            new FakeModuleInfo { Name = "RegExt", Version = 1, UploadDate = at.AddMinutes(3) },
            new FakeModuleInfo { Name = "Dup", Version = 1, UploadDate = at.AddMinutes(2) },
            new FakeModuleInfo
            {
                Name = "Gone",
                Key = new FakeKey(Guid.NewGuid()),
                Version = 7,
                UploadDate = at.AddMinutes(1)
            },
            new FakeModuleInfo { Name = "ShopUI", ApplicationName = "Shop", Version = 2, UploadDate = at },
        };
        var answer = Call(studio, "ChangeRows", commits, applications);
        var rows = Rows(Item(answer, 1));
        var unknown = Item(answer, 2) as List<string> ?? [];
        var text =
            string.Join(
                ",", rows.Select(r => $"{r.GetValueOrDefault("Name")}={r.GetValueOrDefault("ApplicationName")}"));
        Check(
            "changes: each commit's application from the module list, by key, then by a name only one application has",
            text == "Reg=Orders,RegExt=Orders,Dup=,Gone=,ShopUI=Shop",
            text);
        Check(
            "changes: the modules whose application is unknown are named",
            string.Join(",", unknown) == "Dup,Gone",
            Json(unknown));
    }

    // layout of a Traditional Web module gave no flows (screen and block preparations and actions are not IAction),
    // Assign, If and Switch nodes had no name (they keep it in Label), and --flows dropped a name that matched nothing
    // when another did.
    private static void LayoutFlows(Type studio)
    {
        var all = new Dictionary<string, Type>
        {
            ["OutSystems.Model.Logic.IAction"] = typeof(IFakeAction),
            ["OutSystems.Model.UI.Web.IScreenAction"] = typeof(IFakeWebScreenAction),
            ["OutSystems.Model.UI.Web.IPreparation"] = typeof(IPreparation),
            ["OutSystems.Model.UI.Mobile.IDataAction"] = typeof(IFakeDataAction),
            ["OutSystems.Model.UI.IOnExceptionAction"] = typeof(IOnExceptionAction),
            ["OutSystems.Model.Logic.ICallback"] = typeof(IFakeCallback),
            ["OutSystems.Model.Processes.IProcess"] = typeof(IFakeProcess),
        };
        Func<string, Type?> resolve = n => all.GetValueOrDefault(n);
        var found = Call(studio, "FlowSources", typeof(IFakeObjectSignature), resolve);
        var sources = Item(found, 1);
        var missing = Item(found, 2) as List<string> ?? [];
        var skipped = Item(found, 3);
        var callback = new FakeCallback(new FakeStartNode());
        var process = new FakeProcess("Approve") { OnProcessStart = callback };
        var eSpace =
            new FakeESpace(
                new FakeAction("Customer_Save", new FakeStartNode(), new FakeAssignNode()),
                new FakeWebScreenAction("Save", new FakeStartNode(), new FakeCallNode(), new FakeStartNode()),
            new FakeWebPreparation(new FakeStartNode()), new FakeDataAction(
                "GetUserNameFromServer",
                new FakeStartNode(),
                new FakeCallNode()), new FakeOnException(new FakeStartNode(), new FakeCallNode(), new FakeStartNode()),
            callback, process);
        var flows =
            (Call(studio, "FlowElements", eSpace, sources) as System.Collections.IList)?.Cast<object>().ToList() ?? [];
        var counts =
            string.Join(
                ",",
                flows.Select(f => $"{Item(f, 1)?.GetType().Name}:{(Item(f, 2) as System.Collections.IList)?.Count}"));
        // Live (Oml222Theme): 495 flows read of 498; the data actions and Common/OnException were left out, with no
        // NotRead.
        Check(
            "layout: actions, Traditional Web screen actions and preparations, data actions, OnException and process callbacks are all read",
            missing.Count == 1 && missing[0].Contains("system events", StringComparison.Ordinal)
            && counts
                == "FakeAction:2,FakeWebScreenAction:3,FakeWebPreparation:1,FakeDataAction:2,FakeOnException:3,FakeCallback:1", $"{counts}; missing {Json(missing)}");
        var notRead = Call(studio, "NotReadOf", eSpace, missing, skipped) as List<string> ?? [];
        Check(
            "layout: a module's processes are named under NotRead (layout doesn't read their activities)",
            notRead.Count == 2 && notRead[1].StartsWith("1 process flows", StringComparison.Ordinal),
            Json(notRead));
        var path =
            $"{Call(studio, "PathName", new FakeWebPreparation())}|{Call(studio, "PathName", new FakeWebScreenAction("Save"))}|{Call(studio, "PathName", new FakeOnException())}"
            + $"|{Call(studio, "PathName", new FakeDataAction("GetUserNameFromServer"))}|{Call(studio, "SlotName", process, callback)}";
        Check(
            "layout: a preparation's path step is Preparation, a UI flow's handler OnException, a callback its slot",
            path == "Preparation|Save|OnException|GetUserNameFromServer|OnProcessStart",
            path);

        var older =
            Call(
                studio,
                "FlowSources",
                typeof(IFakeObjectSignature),
                (Func<string, Type?>)(n => n == "OutSystems.Model.Logic.IAction" ? typeof(IFakeAction) : null));
        var olderMissing = Item(older, 2) as List<string> ?? [];
        Check(
            "layout: flow kinds a build lacks are named, not left out in silence",
            olderMissing.Count == 6
                && olderMissing.Count(m => m.Contains("Traditional Web", StringComparison.Ordinal)) == 2
            && olderMissing.Any(m => m.Contains("data actions", StringComparison.Ordinal))
                && olderMissing.Any(m => m.Contains("OnException", StringComparison.Ordinal)), Json(olderMissing));

        var labels =
            $"{Call(studio, "NodeName", new FakeAssignNode { Label = "Map1" })}|{Call(studio, "NodeName", new FakeCallNode { Name = "GetOrders" })}|{Call(studio, "NodeName", new FakeStartNode()) ?? "(none)"}";
        Check("layout: a node's name, else its label (Assign, If, Switch)", labels == "Map1|GetOrders|(none)", labels);

        var paths = new List<string> { "/RouteKind", "/MainFlow/TScreen/Save", "/MainFlow/TScreen/Preparation" };
        var unmatched =
            Call(
                studio,
                "UnmatchedFlows",
                paths,
                new[] { "RouteKind", "NoSuchFlow", "/MainFlow/TScreen/Preparation" }) as List<string> ?? [];
        Check(
            "layout: a flows name that matches nothing is found next to one that matches",
            string.Join(",", unmatched) == "NoSuchFlow",
            Json(unmatched));
        var refusal = (Call(studio, "NoSuchFlows", "Oml222Flows", unmatched, paths) as Exception)?.Message ?? "";
        Check(
            "layout: the refusal names it and lists the module's flows",
            refusal.StartsWith("Oml222Flows has no logic flow NoSuchFlow.", StringComparison.Ordinal)
            && refusal.Contains(
                "its 3 flows: /RouteKind, /MainFlow/TScreen/Save, /MainFlow/TScreen/Preparation.",
                StringComparison.Ordinal), refusal);
        // Live: the refusal named the add-on's tool (getFlowLayout) to people at oml's command line, with an example
        // path the module lacks.
        Check(
            "layout: the refusal names no tool, and its example is one of the module's flows",
            !refusal.Contains("getFlowLayout", StringComparison.Ordinal)
            && !refusal.Contains("layoutFlows", StringComparison.Ordinal)
                && refusal.Contains(
                    "as each flow's path gives them (\"/RouteKind\")", StringComparison.Ordinal), refusal);
    }

    // check --keys with a key check printed itself ("<key>.#StyleSheet", a theme's style sheet) returned its messages
    // but called the key missing (exit 1, "reopen the module"): the descendants list leaves such parts out.
    private static void TrueChangeKeys(Type studio)
    {
        var wanted =
            new HashSet<string>(["M*Theme.#StyleSheet", "M*Save", "M*Gone", "M*Them.#X"], StringComparer.Ordinal);
        var present = new HashSet<string>(StringComparer.Ordinal);
        Call(studio, "MarkPresent", wanted, "M*Theme", present);
        Call(studio, "MarkPresent", wanted, "M*Save", present);
        Call(studio, "MarkPresent", wanted, "M*ThemeX", present);
        Check(
            "check --keys: a part's key counts as found when its element is found",
            string.Join(",", present.Order(StringComparer.Ordinal)) == "M*Save,M*Theme.#StyleSheet",
            Json(present));
        var fromRow = new HashSet<string>(StringComparer.Ordinal);
        Call(studio, "MarkPresent", wanted, "M*Theme.#StyleSheet", fromRow);
        Check(
            "check --keys: a message's own key counts as found",
            fromRow.SetEquals(["M*Theme.#StyleSheet"]),
            Json(fromRow));
        // A cached message list (Service Studio refused to verify, or --cached) can name elements the open copy no
        // longer has: only fresh messages vouch for a key, or keysMissing would not flag a stale copy.
        var rowType = studio.GetNestedType("VerifyRow", BindingFlags.NonPublic)!;
        var ctor = rowType.GetConstructors().Single();
        var row =
            ctor.Invoke(
                ctor.GetParameters()
                    .Select(
                        p => p.Name == "Keys" ? (object)new[]
                        {
                            "M*Gone"
                        } : p.ParameterType == typeof(bool) ? false : null).ToArray());
        var rowList = Array.CreateInstance(rowType, 1);
        rowList.SetValue(row, 0);
        int Fresh(string how) =>
            ((System.Collections.IEnumerable)Call(studio, "FreshRows", how, rowList)!).Cast<object>().Count();
        Check(
            "check --keys: only fresh messages vouch for a key",
            Fresh("verified") == 1 && Fresh("verified (without the model feature messages)") == 1
            && Fresh("cached") == 0
                && Fresh(
                    "cached: Service Studio could not verify now (x)") == 0, $"{Fresh("verified")} {Fresh("cached")}");
    }

    // oml studio changes: ListCommits and DeveloperOperations failed and fell back to the module list (earlier versions
    // and commit messages lost). Asked of the provider now: every commit, both sides of the pair, and the operations.
    private static void CommitsAndOperations(Type studio)
    {
        var start = new DateTime(2026, 11, 29, 6, 0, 0, DateTimeKind.Local);
        var problems = Problems();
        var answer = Call(studio, "CommitsAndOperations", new FakeWebServicesProvider(), start, problems);
        var commits = Item(answer, 1) as System.Collections.IList;
        var operations = Item(answer, 2) as System.Collections.IList;
        var messages = commits?.Cast<object>().Select(c => (c as FakeModuleInfo)?.CommitMessage).ToList() ?? [];
        Check(
            "changes: every commit from the provider's ListCommits, both versions and the extension",
            problems.Count == 0 && commits is { Count: 3 }
            && messages.SequenceEqual(new[] { "first", "second", "extension" }),
            $"commits {Json(messages)}, problems {Json(problems)}");
        Check(
            "changes: developer operations from the provider",
            operations is { Count: 1 }
                && (operations[0] as Dictionary<string, object?>)?.GetValueOrDefault("ESpaceName") as string == "Reg",
            $"operations {Json(operations)}");

        var stubProblems = Problems();
        var stub = Call(studio, "CommitsAndOperations", new FakeServiceCenterService(), start, stubProblems);
        Check(
            "changes: the ServiceCenter publish service's stubs fail (what was called before)",
            Item(stub, 1) == null && Item(stub, 2) == null && stubProblems.Count == 2,
            $"problems {Json(stubProblems)}");
    }

    // The canary said ApplicationApi "ok" because it only looked for the interface declarations; the members called are
    // the provider's, and a body that only throws NotImplementedException is no member.
    private static void Canary(Type studio)
    {
        string Verdict(Type provider, Type[] implementations, Type service, Type[] serviceImplementations)
        {
            try
            {
                // What status shows: ok, or ok with less (each member a tool does without at run time), as FeedMembers
                // words it.
                var less =
                    Call(
                        studio,
                        "FeedMembersOf",
                        provider,
                        implementations,
                        service,
                        serviceImplementations) as List<string> ?? [];
                return less.Count == 0 ? "ok" : $"ok, with less: {string.Join("; ", less)}.";
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        var ok =
            Verdict(
                typeof(FakeProviderBase),
                [typeof(FakeWebServicesProvider)],
                typeof(IFakeApplicationService),
                [typeof(FakeServiceCenterService)]);
        Check("canary: ok when the provider implements the calls", ok == "ok", ok);
        var stub =
            Verdict(
                typeof(FakeProviderBase),
                [typeof(FakeWebServicesProvider), typeof(FakeStubProvider)],
                typeof(IFakeApplicationService),
                [typeof(FakeServiceCenterService)]);
        Check(
            "canary: a provider member that only throws NotImplementedException is reported",
            stub.Contains("FakeStubProvider.GetApplicationAPI only throws NotImplementedException"),
            stub);
        var details =
            Verdict(
                typeof(FakeProviderBase),
                [typeof(FakeWebServicesProvider)],
                typeof(IFakeApplicationService),
                [typeof(FakeStubDetailsService)]);
        Check(
            "canary: a service member that only throws (explicit implementation) is reported",
            details.Contains("FakeStubDetailsService.GetApplicationDetails only throws NotImplementedException"),
            details);
        var missing = Verdict(typeof(FakeProviderWithoutCommits), [], typeof(IFakeApplicationService), []);
        // Each member names the tool that calls it ("getApplicationApi and listChanges read it" blamed listChanges for
        // api's members).
        Check(
            "canary: a member the provider lacks is reported with the tool that calls it",
            missing == "FakeProviderWithoutCommits.ListCommits is missing (listChanges calls it)",
            missing);
        Check(
            "canary: a needed service member's stub names getApplicationApi",
            details.EndsWith("(getApplicationApi calls it)", StringComparison.Ordinal),
            details);

        // It checked only methods: a renamed data member (UID, Type, BaseHostUri...) showed up only as a ModuleNames
        // problem at call time while status said ApplicationApi ok. The members read from the answers are checked too.
        // A member api does without at run time (an address on https://host, no kinds, no descriptions, asking every
        // application) is degraded ("ok, with less"), not failing: status called api off for it.
        var noBase = Verdict(typeof(FakeProviderNoBaseUri), [], typeof(IFakeApplicationService), []);
        Check(
            "canary: a provider without BaseHostUri is degraded, with what api does instead",
            noBase.StartsWith(
                "ok, with less: FakeProviderNoBaseUri.BaseHostUri is missing (getApplicationApi then builds",
                StringComparison.Ordinal),
            noBase);
        var noUid = Verdict(typeof(FakeProviderOldApi), [], typeof(IFakeApplicationService), []);
        Check(
            "canary: an API module without UID fails, naming getApplicationApi only",
            noUid == "FakeOldModuleApi.UID is missing (getApplicationApi reads it)",
            noUid);
        var noType =
            Verdict(typeof(FakeProviderBase), [typeof(FakeWebServicesProvider)], typeof(IFakeOldElementsService), []);
        Check(
            "canary: a public element without Type is degraded (consumed elements get no kind)",
            noType
                == "ok, with less: FakeOldPublicElement.Type is missing (getApplicationApi then gives consumed elements no kind).",
            noType);
        var noDependencies =
            Verdict(
                typeof(FakeProviderBase), [typeof(FakeWebServicesProvider)], typeof(IFakeNoDependenciesService), []);
        Check(
            "canary: no GetApplicationDependenciesDetails is degraded (api asks every application)",
            noDependencies.StartsWith(
                "ok, with less: IFakeNoDependenciesService.GetApplicationDependenciesDetails is missing (getApplicationApi then asks every application",
                StringComparison.Ordinal),
            noDependencies);

        // It checked every concrete subclass, so a provider Service Studio does not use (FakeStubProvider here: an
        // offline or test one) turned api and changes off. Only the class the calls reach: the connection's own, else
        // the one by name.
        string Classes(object[] live, string name) =>
            string.Join(
                ",",
                ((IEnumerable<Type>)Call(studio, "ProviderImplementations", typeof(FakeProviderBase), live, name)!)
                    .Select(t => t.Name));
        var byName = Classes([], nameof(FakeWebServicesProvider));
        Check(
            "canary: not signed in, only the provider class by name (not every subclass)",
            byName == nameof(FakeWebServicesProvider),
            byName);
        var connected = Classes([new FakeStubProvider(), new FakeStubProvider()], nameof(FakeWebServicesProvider));
        Check(
            "canary: signed in, the connection's own provider class, once",
            connected == nameof(FakeStubProvider),
            connected);
        // A window not signed in yet has a null provider: it is left out (it threw NullReferenceException, and status
        // called the feed off).
        var withNull = Classes([null!, new FakeStubProvider()], nameof(FakeWebServicesProvider));
        Check("canary: a connection without a provider is left out", withNull == nameof(FakeStubProvider), withNull);
        var onlyNull = Classes([null!], nameof(FakeWebServicesProvider));
        Check(
            "canary: only connections without a provider, the class by name",
            onlyNull == nameof(FakeWebServicesProvider),
            onlyNull);
        var none = Classes([], "NoSuchProvider");
        Check("canary: neither, no class (status says ok, but not checked)", none == "", none);
        var reached =
            Verdict(
                typeof(FakeProviderBase),
                [typeof(FakeStubProvider)],
                typeof(IFakeApplicationService),
                [typeof(FakeServiceCenterService)]);
        Check(
            "canary: a stub in the class the calls reach is reported",
            reached.Contains("FakeStubProvider.GetApplicationAPI only throws NotImplementedException"),
            reached);
    }

    /// <summary>The add-on's Connection record for a stand-in provider, signed in to host as dev@example.com.</summary>
    private static object Connection(Type studio, object provider, string host)
    {
        var type =
            studio.GetNestedType("Connection", BindingFlags.NonPublic)
            ?? throw new MissingMemberException(studio.FullName, "Connection");
        return type.GetConstructors().Single()
            .Invoke([provider, host, "Mock", "dev@example.com", null, new object(), true]);
    }

    private static System.Text.Json.Nodes.JsonNode? Answer(object? scoped) =>
        System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(scoped))?["Result"];

    private static string Text(System.Text.Json.Nodes.JsonNode? node) => node?.ToString() ?? "";

    private static void SetStatic(Type studio, string name, object? value) =>
        (studio.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingFieldException(studio.FullName, name)).SetValue(null, value);

    private static object? GetStatic(Type studio, string name) =>
        (studio.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingFieldException(studio.FullName, name)).GetValue(null);

    // api Consumes asked GetApplicationConsumedAPI of every application in the environment (hundreds of calls on a
    // large one, past the CLI's timeout): it asks Orders' dependencies (OutSystems UI) and the system applications
    // (Users) only, and stops starting calls at its deadline, naming each application not asked. The whole tool, on a
    // stand-in connection.
    private static void ApiEndToEnd(Type studio)
    {
        var savedFlags = GetStatic(studio, "applicationFlags");
        var savedDeadline = GetStatic(studio, "apiDeadline");
        try
        {
            var usersId = FakeEnvironment.Users.AsGuid;
            SetStatic(
                studio,
                "applicationFlags",
                (Func<object?, string[]?>)(key =>
                    key is FakeKey k && k.AsGuid == usersId ? ["IsSystemApplication"] : []));
            var provider = new FakeWebServicesProvider();
            var answer =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(studio, provider, "api-e2e.example.com"),
                        "orders",
                        false));
            var others = provider.ConsumedAsked.Where(k => k != FakeEnvironment.Orders.AsGuid).ToList();
            var appsTotal = FakeEnvironment.Applications().Count;
            Check(
                "api e2e: consumes asks the dependencies and system applications only (calls before: every other application)",
                others.Count == 2 && others.Contains(FakeEnvironment.Ui.AsGuid) && others.Contains(usersId),
                $"asked {others.Count} of the {appsTotal - 1} others: {Json(others)}");
            var consumes =
                (answer?["Consumes"] as System.Text.Json.Nodes.JsonArray)?.Select(c => Text(c?["Producer"])).ToList()
                ?? [];
            Check(
                "api e2e: consumes names OutSystems UI and Users",
                string.Join(",", consumes) == "OutSystems UI,Users",
                $"{Json(consumes)}; problems {answer?["Problems"]?.ToJsonString()}");
            var problems = (answer?["Problems"] as System.Text.Json.Nodes.JsonArray) ?? [];
            Check("api e2e: no problem when every part answered", problems.Count == 0, problems.ToJsonString());
            Check(
                "api e2e: the url and the front-office module by key",
                Text(answer?["Url"]) == "https://mock-env.example.com/Orders/",
                Text(answer?["Url"]));
            Check(
                "api e2e: consumesSource says which applications were asked",
                Text(answer?["ConsumesSource"]).Contains("2 of the 6 others", StringComparison.Ordinal),
                Text(answer?["ConsumesSource"]));
            var exposed = answer?["Exposes"]?["Modules"]?[0]?["PublicElements"]?[0];
            Check(
                "api e2e: an exposed element's description",
                Text(exposed?["Description"]) == "Lists the orders.",
                exposed?.ToJsonString() ?? "(none)");
            var notes = ((answer?["Notes"] as System.Text.Json.Nodes.JsonArray) ?? []).Select(Text).ToList();
            // Each element counted once: GetOrders and OrderRec are in Exposes and again under Shop (and Orders) in
            // ConsumedBy; the counts were rows ("4 of the 8", "1 of the 6"). Distinct: GetOrders, OrderRec, Button,
            // Unlisted, User.
            Check("api e2e: the notes count distinct elements (one for descriptions, one for kinds)", notes.Count == 2
                && notes[0].StartsWith("2 of the 5 elements have no description", StringComparison.Ordinal)
                    && notes[0].Contains("they give none for them", StringComparison.Ordinal)
                && notes[1].StartsWith(
                    "1 of the 5 used elements (consumedBy, consumes) have no kind",
                    StringComparison.Ordinal), Json(notes));

            // The deadline: nothing started after it, each candidate named under a Consumes problem (never a silent
            // cut).
            SetStatic(studio, "apiDeadline", TimeSpan.Zero);
            var late = new FakeWebServicesProvider();
            var lateAnswer =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(studio, late, "api-deadline.example.com"),
                        "Orders",
                        false));
            var lateProblem =
                ((lateAnswer?["Problems"] as System.Text.Json.Nodes.JsonArray) ?? []).Where(
                    p => Text(p?["Part"]) == "Consumes").Select(p => Text(p?["Reason"]))
                        .FirstOrDefault(r => r.Contains("deadline", StringComparison.Ordinal)) ?? "";
            Check(
                "api e2e: past the deadline, the applications not asked are named",
                lateProblem.Contains("2 of the 2 applications Orders may use were not asked", StringComparison.Ordinal)
                && lateProblem.Contains("OutSystems UI, Users", StringComparison.Ordinal)
                    && late.ConsumedAsked.All(k => k == FakeEnvironment.Orders.AsGuid), lateProblem);
            Check(
                "api e2e: past the deadline, consumesSource counts only those asked",
                Text(lateAnswer?["ConsumesSource"]).Contains("0 of the 6 others asked", StringComparison.Ordinal),
                Text(lateAnswer?["ConsumesSource"]));

            // Ownership predicates that can't be read: the applications not told apart may be system ones (Users here),
            // so they are asked too, after the dependencies (they were named and not asked, so Consumes lost Users). No
            // problem when all answered.
            SetStatic(studio, "apiDeadline", savedDeadline);
            SetStatic(studio, "applicationFlags", (Func<object?, string[]?>)(_ => null));
            var unknownProvider = new FakeWebServicesProvider();
            var unknown =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(studio, unknownProvider, "api-unknown.example.com"),
                        "Orders",
                        false));
            var unknownAsked = unknownProvider.ConsumedAsked.Where(k => k != FakeEnvironment.Orders.AsGuid).ToList();
            var unknownConsumes =
                (unknown?["Consumes"] as System.Text.Json.Nodes.JsonArray)?.Select(c => Text(c?["Producer"])).ToList()
                ?? [];
            var unknownProblems = (unknown?["Problems"] as System.Text.Json.Nodes.JsonArray) ?? [];
            Check(
                "api e2e: applications whose ownership can't be read are asked too, so Users is found",
                unknownAsked.Count == 6
                && string.Join(",", unknownConsumes) == "OutSystems UI,Users"
                    && unknownProblems.Count
                    == 0,
                    $"asked {unknownAsked.Count}, consumes {Json(unknownConsumes)}, problems {unknownProblems.ToJsonString()}");
            Check(
                "api e2e: consumesSource says those whose ownership couldn't be told were asked",
                Text(unknown?["ConsumesSource"]).Contains("6 of the 6 others asked", StringComparison.Ordinal)
                && Text(unknown?["ConsumesSource"])
                    .Contains("then the 5 whose ownership", StringComparison.Ordinal), Text(
                        unknown?["ConsumesSource"]));

            // They are asked after the dependencies and the flagged ones: a deadline cuts them first.
            var otherApps = FakeEnvironment.Applications().Skip(1).ToList();
            var flags =
                (Func<object?, string[]?>)(key =>
                key is not FakeKey k ? null : k.AsGuid == usersId ? ["IsSystemApplication"]
                : k.AsGuid == FakeEnvironment.Shop.AsGuid ? [] : null);
            var picked =
                Call(
                    studio,
                    "ConsumesCandidates",
                    otherApps,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { FakeEnvironment.Ui.AsGuid.ToString("D") },
                    flags);
            var order =
                ((Item(picked, 1) as System.Collections.IEnumerable)?.Cast<object>() ?? [])
                    .Select(a => (a as FakeApplicationInfo)?.Name).ToList();
            var unknownNames = Item(picked, 2) as List<string> ?? [];
            Check(
                "api: ownership unknown are asked last; a user application (no flag) is not asked",
                string.Join(",", order) == "OutSystems UI,Users,Billing,Crm,Hr"
                && string.Join(",", unknownNames) == "Billing,Crm,Hr", $"{Json(order)} unknown {Json(unknownNames)}");

            // Under a deadline with ownership unknown: the problem names every application not asked and says why those
            // were asked.
            SetStatic(studio, "apiDeadline", TimeSpan.Zero);
            var cut =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(studio, new FakeWebServicesProvider(), "api-unknown-cut.example.com"),
                        "Orders",
                        false));
            var cutProblem =
                ((cut?["Problems"] as System.Text.Json.Nodes.JsonArray) ?? []).Where(
                    p => Text(p?["Part"]) == "Consumes").Select(p => Text(p?["Reason"]))
                        .FirstOrDefault(r => r.Contains("deadline", StringComparison.Ordinal)) ?? "";
            Check(
                "api e2e: a deadline that cuts applications of unknown ownership names them and says why they were asked",
                cutProblem.Contains("OutSystems UI, Shop, Users, Billing, Crm, Hr", StringComparison.Ordinal)
                    && cutProblem.Contains("5 of them are asked only because", StringComparison.Ordinal), cutProblem);
            SetStatic(studio, "apiDeadline", savedDeadline);
            SetStatic(studio, "applicationFlags", savedFlags);

            // Public elements that can't be read: the ElementNames problem says so, and the notes no longer say they
            // "give none".
            var noElements = new FakeWebServicesProvider
            {
                ApplicationManagementService = new FakeServiceCenterService { PublicElementsFail = true }
            };
            var unread =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(studio, noElements, "api-no-elements.example.com"),
                        "Orders",
                        false));
            var unreadNotes = ((unread?["Notes"] as System.Text.Json.Nodes.JsonArray) ?? []).Select(Text).ToList();
            var unreadParts =
                ((unread?["Problems"] as System.Text.Json.Nodes.JsonArray) ?? []).Select(p => Text(p?["Part"]))
                    .ToList();
            Check(
                "api e2e: public elements not read: the notes say not read, not none",
                unreadParts.Contains("ElementNames") && unreadNotes.Count == 2
                && unreadNotes.All(
                    n =>
                        n.Contains("couldn't be read (see the ElementNames problem)", StringComparison.Ordinal)
                        && !n.Contains("give none", StringComparison.Ordinal)),
                        $"{Json(unreadNotes)} {Json(unreadParts)}");
        }
        finally
        {
            SetStatic(studio, "applicationFlags", savedFlags);
            SetStatic(studio, "apiDeadline", savedDeadline);
        }
    }

    // The third live check on 11.55.99. (1) GetApplicationConsumedAPI leaves out applications that reference the
    // producer (OutSystems UI: 7 applications by the dependency graph and Studio's consumers, the answer named 2; OUI:
    // used by OUIAI, the answer named nobody), and api passed that on as the whole list. ConsumedBy and Consumes are
    // completed from the dependency graph: an application found only there is listed with FromDependencies, no modules
    // and an ElementDetail, and a note names it. (2) The answer repeats a producer module once per consuming module
    // without naming it (600 of 1198 rows looked like duplicates): merged by UID with ConsumingModules. (3) Consumers
    // the application list lacks (CloudConnectAgent) were shown as ordinary ones: Listed false and a note. (4) A module
    // the environment's module list lacks (ServiceCenter): a note.
    private static void ApiComplete(Type studio)
    {
        // (2) Repeats merged: Reg three times (one byte-identical repeat, one with an element more), RegExt once.
        var modules = Call(studio, "ModuleNamesByKey", FakeEnvironment.Modules());
        var names =
            Call(studio, "ElementNames", modules, FakeEnvironment.OrdersApi(), FakeEnvironment.PublicElements());
        var cancel = new FakeKey(Guid.Parse("0c000000-0000-0000-0000-000000000007"));
        FakeElement GetOrders() => new() { Name = "GetOrders", Kind = "eSpace", Key = FakeEnvironment.GetOrders };
        var repeated = new FakeApplicationApi
        {
            Name = "Shop",
            Key = FakeEnvironment.Shop,
            APIHash = "h-shop",
            Modules =
            [
                new FakeModuleApi { UID = FakeEnvironment.Reg, PublicElements = [GetOrders()] },
                new FakeModuleApi { UID = FakeEnvironment.Reg, PublicElements = [GetOrders()] },
                new FakeModuleApi
                {
                    UID = FakeEnvironment.RegExt,
                    Kind = "Extension",
                    PublicElements =
                        [new FakeElement { Name = "OrderRec", Kind = "Extension", Key = FakeEnvironment.OrderRec }]
                },
                new FakeModuleApi
                {
                    UID = FakeEnvironment.Reg,
                    PublicElements = [GetOrders(), new FakeElement { Name = "Cancel", Kind = "eSpace", Key = cancel }]
                },
            ],
        };
        var merged = Rows(Dict(Call(studio, "ApplicationApiRow", repeated, names, true))?.GetValueOrDefault("Modules"));
        var mergedText =
            string.Join(
                ",",
                merged.Select(m => $"{m.GetValueOrDefault("Module")}x{m.GetValueOrDefault("ConsumingModules")}/"
            + string.Join("+", Rows(m.GetValueOrDefault("PublicElements")).Select(e => e.GetValueOrDefault("Name")))));
        Check(
            "api: a module the server repeats per consuming module is one row, the union of its elements, with ConsumingModules",
            mergedText == "Regx3/GetOrders+Cancel,RegExtx1/OrderRec", mergedText);
        var exposedRows =
            Rows(Dict(Call(studio, "ApplicationApiRow", repeated, names, false))?.GetValueOrDefault("Modules"));
        Check(
            "api: exposes is not merged and has no ConsumingModules",
            exposedRows.Count == 4 && exposedRows.All(m => !m.ContainsKey("ConsumingModules")),
            $"{exposedRows.Count} rows");

        // (3) A consumer the application list lacks is kept and marked.
        var consumedBy = new List<Dictionary<string, object?>>
        {
            new() { ["Name"] = "Shop", ["Consumer"] = "Shop", ["Key"] = FakeEnvironment.Shop },
            new()
            {
                ["Name"] = "CloudConnectAgent",
                ["Consumer"] = "CloudConnectAgent",
                ["Key"] = new FakeKey(Guid.Parse("0a000000-0000-0000-0000-000000000099"))
            },
        };
        var unlisted =
            Call(studio, "UnlistedConsumers", consumedBy, FakeEnvironment.Applications()) as List<string> ?? [];
        Check(
            "api: a consumer the application list lacks is kept, marked Listed false and named",
            string.Join(",", unlisted) == "CloudConnectAgent"
            && consumedBy[1].GetValueOrDefault("Listed") is false
                && !consumedBy[0].ContainsKey(
                    "Listed"), $"{Json(unlisted)} {Json(consumedBy.Select(r => r.GetValueOrDefault("Listed")))}");

        // (4) A module the environment's module list lacks is named once, with its key.
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { FakeEnvironment.Reg.ToString("D") };
        var platformRows = new List<Dictionary<string, object?>?>
        {
            new()
            {
                ["Modules"] = new List<Dictionary<string, object?>>
                {
                    new() { ["Module"] = "ServiceCenter", ["Key"] = FakeEnvironment.ServiceCenterModule.ToString("D") },
                    new() { ["Module"] = "Reg", ["Key"] = FakeEnvironment.Reg.ToString("D") }
                }
            },
            new()
            {
                ["Modules"] = new List<Dictionary<string, object?>>
                {
                    new() { ["Module"] = "ServiceCenter", ["Key"] = FakeEnvironment.ServiceCenterModule.ToString("D") }
                }
            },
        };
        var notListed = Call(studio, "UnlistedModules", listed, null, platformRows) as List<string> ?? [];
        Check(
            "api: a module the environment's module list lacks is named once with its key",
            string.Join(",", notListed) == $"ServiceCenter ({FakeEnvironment.ServiceCenterModule:D})",
            Json(notListed));

        // (1) End to end: Crm depends on Orders by the graph, and Orders' answer has no entry for it; Orders depends on
        // OutSystems UI, and UI's answer leaves Orders out; Orders' answer also names CloudConnectAgent, which the
        // application list lacks.
        var savedFlags = GetStatic(studio, "applicationFlags");
        var savedDeadline = GetStatic(studio, "apiDeadline");
        try
        {
            var usersId = FakeEnvironment.Users.AsGuid;
            SetStatic(
                studio,
                "applicationFlags",
                (Func<object?, string[]?>)(key =>
                    key is FakeKey k && k.AsGuid == usersId ? ["IsSystemApplication"] : []));
            var crm = FakeEnvironment.UnrelatedKey(1);
            FakeWebServicesProvider Provider() => new()
            {
                ApplicationManagementService = new FakeServiceCenterService
                {
                    ExtraDependencies =
                    {
                        [crm.AsGuid] = [new FakeApplicationDependency { Key = FakeEnvironment.Orders, Name = "Orders" }]
                    }
                },
                LeftOut = { (FakeEnvironment.Ui.AsGuid, FakeEnvironment.Orders.AsGuid) },
                Added =
                {
                    [FakeEnvironment.Orders.AsGuid] =
                        [
                            new FakeApplicationApi
                            {
                                Name = "CloudConnectAgent",
                                Key = new FakeKey(Guid.Parse("0a000000-0000-0000-0000-000000000099")),
                                APIHash = "h-cca"
                            }]
                },
            };
            var answer =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(studio, Provider(), "api-complete.example.com"),
                        "Orders",
                        false));
            var users = (answer?["ConsumedBy"] as System.Text.Json.Nodes.JsonArray) ?? [];
            var crmRow = users.FirstOrDefault(u => Text(u?["Consumer"]) == "Crm");
            Check(
                "api e2e: a consumer by the dependency graph that the server's answer leaves out is listed (it was dropped)",
                crmRow != null && crmRow["FromDependencies"]?.GetValue<bool>() == true && crmRow["Modules"] == null
                && Text(crmRow["ElementDetail"])
                    .Contains("getApplicationDependencies of Crm lists Orders", StringComparison.Ordinal),
                users.ToJsonString());
            Check(
                "api e2e: the server's consumers keep their element detail",
                string.Join(",", users.Select(u => Text(u?["Consumer"]))) == "Shop,Orders,CloudConnectAgent,Crm"
                && users[0]?["Modules"] is System.Text.Json.Nodes.JsonArray { Count: 2 }, string.Join(
                    ",", users.Select(u => Text(u?["Consumer"]))));
            var cca = users.FirstOrDefault(u => Text(u?["Consumer"]) == "CloudConnectAgent");
            Check(
                "api e2e: a consumer the application list lacks is marked",
                cca?["Listed"]?.GetValue<bool>() == false && users[0]?["Listed"] == null,
                cca?.ToJsonString() ?? "(none)");
            var used = (answer?["Consumes"] as System.Text.Json.Nodes.JsonArray) ?? [];
            var uiRow = used.FirstOrDefault(u => Text(u?["Producer"]) == "OutSystems UI");
            Check("api e2e: a dependency whose answer has no entry for the application is listed (it was dropped)",
                string.Join(",", used.Select(u => Text(u?["Producer"]))) == "OutSystems UI,Users"
                    && uiRow?["FromDependencies"]?.GetValue<bool>() == true && uiRow["Modules"] == null
                && Text(uiRow["ElementDetail"])
                    .Contains(
                        "its GetApplicationConsumedAPI answer has no entry for Orders",
                        StringComparison.Ordinal), used.ToJsonString());
            var notes = ((answer?["Notes"] as System.Text.Json.Nodes.JsonArray) ?? []).Select(Text).ToList();
            Check(
                "api e2e: the notes name the graph-only consumer, the graph-only dependency and the unlisted consumer",
                notes.Any(
                    n =>
                        n.StartsWith(
                            "consumedBy lists 1 application from the dependency graph",
                            StringComparison.Ordinal) && n.Contains(": Crm.", StringComparison.Ordinal))
                && notes.Any(
                    n =>
                        n.StartsWith("consumes lists 1 dependency", StringComparison.Ordinal)
                        && n.Contains("OutSystems UI", StringComparison.Ordinal))
                && notes.Any(
                    n =>
                        n.StartsWith(
                            "1 consumer is not in the environment's application list",
                            StringComparison.Ordinal) && n.Contains("CloudConnectAgent", StringComparison.Ordinal)),
                                Json(notes));
            var problems = (answer?["Problems"] as System.Text.Json.Nodes.JsonArray) ?? [];
            Check(
                "api e2e: a gap the graph fills is no problem (every part answered)",
                problems.Count == 0,
                problems.ToJsonString());
            Check("api e2e: consumedBySource says the graph completed it and how many were asked",
                Text(answer?["ConsumedBySource"])
                    .Contains("completed from the dependency graph", StringComparison.Ordinal)
                    && Text(answer?["ConsumedBySource"]).Contains("(5 of the 5 asked)", StringComparison.Ordinal),
                Text(answer?["ConsumedBySource"]));

            // Past ConsumedBy's deadline: each application not asked for its dependencies is named under a ConsumedBy
            // problem.
            SetStatic(studio, "apiDeadline", TimeSpan.Zero);
            var late =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(studio, Provider(), "api-complete-deadline.example.com"),
                        "Orders",
                        false));
            var lateProblem =
                ((late?["Problems"] as System.Text.Json.Nodes.JsonArray) ?? []).Where(
                    p => Text(p?["Part"]) == "ConsumedBy").Select(p => Text(p?["Reason"])).FirstOrDefault() ?? "";
            Check(
                "api e2e: past ConsumedBy's deadline, the applications not asked are named",
                lateProblem.Contains("5 of the 5 applications", StringComparison.Ordinal)
                && lateProblem.Contains(
                    "OutSystems UI, Users, Billing, Crm, Hr", StringComparison.Ordinal), lateProblem);
        }
        finally
        {
            SetStatic(studio, "applicationFlags", savedFlags);
            SetStatic(studio, "apiDeadline", savedDeadline);
        }
    }

    // The review of the third live check. (M1) This application's own getApplicationDependencies failing skipped
    // ConsumedBy's graph too (it needs only the others' dependencies) and left one sentence in a source, exit 0: the
    // graph runs, and Consumes has a problem. (M2) A system application is in no application's dependencies, so ~30
    // dependency calls found nothing: they are not made, Studio's module consumers complete ConsumedBy. (L1) One
    // deadline for Consumes and ConsumedBy. (L2) A dependency the application list lacks pointed at a Consumes problem
    // that doesn't exist.
    private static void ApiGraphAndSystem(Type studio)
    {
        var savedFlags = GetStatic(studio, "applicationFlags");
        var savedDeadline = GetStatic(studio, "apiDeadline");
        static List<string> Parts(System.Text.Json.Nodes.JsonNode? answer) =>
            ((answer?["Problems"] as System.Text.Json.Nodes.JsonArray) ?? []).Select(p => Text(p?["Part"])).ToList();
        static string Reason(System.Text.Json.Nodes.JsonNode? answer, string part, string contains) =>
            ((answer?["Problems"] as System.Text.Json.Nodes.JsonArray) ?? []).Where(p => Text(p?["Part"]) == part)
                .Select(p => Text(p?["Reason"])).FirstOrDefault(r => r.Contains(contains, StringComparison.Ordinal))
                ?? "";
        static List<string> NotesOf(System.Text.Json.Nodes.JsonNode? answer) =>
            ((answer?["Notes"] as System.Text.Json.Nodes.JsonArray) ?? []).Select(Text).ToList();
        try
        {
            var usersId = FakeEnvironment.Users.AsGuid;
            SetStatic(
                studio,
                "applicationFlags",
                (Func<object?, string[]?>)(key =>
                    key is FakeKey k && k.AsGuid == usersId ? ["IsSystemApplication"] : []));
            var crm = FakeEnvironment.UnrelatedKey(1);

            // (M1) Orders' own dependencies fail: Crm (which depends on Orders) is still found, and Consumes says what
            // it lacks.
            var ownFails = new FakeServiceCenterService
            {
                DependenciesFail = { FakeEnvironment.Orders.AsGuid },
                ExtraDependencies =
                {
                    [crm.AsGuid] = [new FakeApplicationDependency { Key = FakeEnvironment.Orders, Name = "Orders" }]
                }
            };
            var answer =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(
                            studio,
                            new FakeWebServicesProvider { ApplicationManagementService = ownFails },
                            "api-own-deps-fail.example.com"),
                        "Orders",
                        false));
            var users =
                ((answer?["ConsumedBy"] as System.Text.Json.Nodes.JsonArray) ?? []).Select(u => Text(u?["Consumer"]))
                    .ToList();
            Check("api: own dependencies failed, the consumer graph still runs (Crm found)", users.Contains("Crm")
                && Text(answer?["ConsumedBySource"])
                    .Contains(
                        "completed from the dependency graph",
                        StringComparison.Ordinal), $"{Json(users)} {Text(answer?["ConsumedBySource"])}");
            var ownProblem = Reason(answer, "Consumes", "getApplicationDependencies of Orders failed");
            Check(
                "api: own dependencies failed is a Consumes problem (exit 1), not only a source sentence",
                ownProblem.Contains(
                    "the server did not answer GetApplicationDependenciesDetails", StringComparison.Ordinal)
                && Parts(answer).All(p => p == "Consumes")
                    && Text(answer?["ConsumesSource"])
                        .Contains(
                            "see the Consumes problem",
                            StringComparison.Ordinal), $"{Json(Parts(answer))} {ownProblem}");

            // (M1) A build where every dependency call fails (the canary's degraded GetApplicationDependenciesDetails):
            // ConsumedBy names every one.
            var allFail = new FakeServiceCenterService
            {
                DependenciesFail =
                    FakeEnvironment.Applications().Cast<FakeApplicationInfo>().Select(a => ((FakeKey)a.Key!).AsGuid)
                        .ToHashSet()
            };
            var degraded =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(
                            studio,
                            new FakeWebServicesProvider { ApplicationManagementService = allFail },
                            "api-deps-degraded.example.com"),
                        "Orders",
                        false));
            var graphProblem = Reason(degraded, "ConsumedBy", "getApplicationDependencies failed for");
            Check(
                "api: every dependency call failing is a ConsumedBy problem naming each application, and a Consumes one",
                graphProblem.Contains("failed for 5 of the 5 applications", StringComparison.Ordinal) && new[]
                {
                    "OutSystems UI",
                    "Users",
                    "Billing",
                    "Crm",
                    "Hr"
                }.All(n => graphProblem.Contains(n + ":", StringComparison.Ordinal))
                && Parts(degraded).Contains("Consumes"), $"{Json(Parts(degraded))} {graphProblem}");

            // (M2) A system application: no dependency call for the graph, Studio's module consumers find Shop (the
            // server's answer names Orders only).
            var system = new FakeServiceCenterService();
            var users2 =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(
                            studio,
                            new FakeWebServicesProvider { ApplicationManagementService = system },
                            "api-system.example.com"),
                        "Users",
                        false));
            var rows = (users2?["ConsumedBy"] as System.Text.Json.Nodes.JsonArray) ?? [];
            var shop = rows.FirstOrDefault(u => Text(u?["Consumer"]) == "Shop");
            Check(
                "api: a system application's consumers come from Studio's module consumers (Shop, which the server's answer leaves out)",
                string.Join(",", rows.Select(u => Text(u?["Consumer"]))) == "Orders,Shop"
                    && shop?["FromModuleConsumers"]?.GetValue<bool>() == true && shop["Modules"] == null
                    && shop["FromDependencies"] == null
                && Text(shop["ElementDetail"])
                    .Contains(
                        "list ShopUI of Shop as referencing Users of Users",
                        StringComparison.Ordinal), rows.ToJsonString());
            var asked = system.DependenciesAsked.Where(k => k != usersId).ToList();
            Check(
                "api: a system application asks no other application for its dependencies (the graph can't see it), only its module's consumers",
                asked.Count == 0
                    && system.ConsumersAsked.SequenceEqual(
                        [FakeEnvironment.UsersModule]),
                            $"dependencies asked {Json(asked)}, consumers asked {Json(system.ConsumersAsked)}");
            var systemNotes = NotesOf(users2);
            Check(
                "api: a system application's source, notes (the consumer found, the module in no list) and no problem",
                Text(users2?["ConsumedBySource"]).Contains("Users is a system application", StringComparison.Ordinal)
                    && Text(users2?["ConsumedBySource"]).Contains("(1 of the 1 asked)", StringComparison.Ordinal)
                && systemNotes.Any(
                    n =>
                        n.StartsWith(
                            "consumedBy lists 1 application from Studio's module consumers",
                            StringComparison.Ordinal) && n.Contains(": Shop.", StringComparison.Ordinal))
                && systemNotes.Any(
                    n =>
                        n.Contains(
                            $"Ghost ({Call(studio, "KeyId", new FakeKey(FakeEnvironment.GhostModule))})",
                            StringComparison.Ordinal))
                && Parts(users2)
                    .Count == 0, $"{Text(users2?["ConsumedBySource"])} {Json(systemNotes)} {Json(Parts(users2))}");
            // An extension of a system application: not asked (the server keeps no consumer list for extensions), and
            // the source and a note say it is not covered (it counted as asked, "2 of the 2", while oml studio
            // consumers calls it notCovered).
            var withExtension = new FakeServiceCenterService
            {
                ExtraModules =
                    [
                        new FakeModuleInfo
                        {
                            Name = "UsersAuth",
                            Key = new FakeKey(Guid.Parse("0b000000-0000-0000-0000-000000000019")),
                            ApplicationName = "Users",
                            Kind = "Extension"
                        }]
            };
            var usersExt =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(
                            studio,
                            new FakeWebServicesProvider { ApplicationManagementService = withExtension },
                            "api-system-ext.example.com"),
                        "Users",
                        false));
            var extSource = Text(usersExt?["ConsumedBySource"]);
            Check(
                "api: a system application's extension is not counted as asked; its source and a note say it is not covered",
                extSource.Contains("(1 of the 1 asked)", StringComparison.Ordinal)
                    && extSource.Contains("Its 1 extension is not asked and not covered", StringComparison.Ordinal)
                    && extSource.Contains("(UsersAuth;", StringComparison.Ordinal)
                && NotesOf(usersExt)
                    .Any(
                        n =>
                            n.StartsWith(
                                "The extension of Users (UsersAuth) has no consumer list on the server",
                                StringComparison.Ordinal))
                && withExtension.ConsumersAsked.SequenceEqual([FakeEnvironment.UsersModule])
                    && Parts(usersExt).Count == 0,
                $"{extSource} {Json(NotesOf(usersExt))} {Json(withExtension.ConsumersAsked)} {Json(Parts(usersExt))}");
            // A system application whose modules are all extensions: none could be asked, so ConsumedBy is a problem
            // (exit 1 in oml), and the source says the server's answer is alone (it was a note only, "0 of the 0
            // asked", no problem).
            var allExtensions = new FakeServiceCenterService { ExtensionsOnly = "Users" };
            var usersAllExt =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(
                            studio,
                            new FakeWebServicesProvider { ApplicationManagementService = allExtensions },
                            "api-system-allext.example.com"),
                        "Users",
                        false));
            var allExtProblem = Reason(usersAllExt, "ConsumedBy", "all its modules are extensions");
            var allExtSource = Text(usersAllExt?["ConsumedBySource"]);
            Check(
                "api: a system application of extensions only is a ConsumedBy problem, and its source says the server's answer is alone",
                allExtProblem.Contains("all its modules are extensions (Users)", StringComparison.Ordinal)
                    && allExtensions.ConsumersAsked.IsEmpty
                && !allExtSource.Contains("0 of the 0", StringComparison.Ordinal)
                    && allExtSource.Contains("alone", StringComparison.Ordinal),
                $"{allExtProblem} | {allExtSource} | {Json(Parts(usersAllExt))}");
            var consumersFail =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(
                            studio,
                            new FakeWebServicesProvider
                            {
                                ApplicationManagementService = new FakeServiceCenterService { ConsumersFail = true }
                            },
                            "api-system-fail.example.com"),
                        "Users",
                        false));
            var consumersProblem = Reason(consumersFail, "ConsumedBy", "GetConsumers failed");
            Check(
                "api: a system application's module consumers that fail are a ConsumedBy problem",
                consumersProblem.Contains("for 1 of the 1 module of Users", StringComparison.Ordinal)
                && consumersProblem.Contains(
                    "Users: the server did not answer GetConsumers", StringComparison.Ordinal), consumersProblem);

            // (L2) A dependency the application list lacks: a note that says it wasn't asked, never "see the Consumes
            // problems".
            var ghostApp = new FakeKey(Guid.Parse("0a000000-0000-0000-0000-000000000077"));
            var unlistedDeps = new FakeServiceCenterService
            {
                ExtraDependencies =
                {
                    [FakeEnvironment.Orders.AsGuid] =
                        [
                            new FakeApplicationDependency { Key = FakeEnvironment.Ui, Name = "OutSystems UI" },
                            new FakeApplicationDependency { Key = ghostApp, Name = "Gone" }]
                }
            };
            var gone =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(
                            studio,
                            new FakeWebServicesProvider { ApplicationManagementService = unlistedDeps },
                            "api-unlisted-dep.example.com"),
                        "Orders",
                        false));
            var goneNotes = NotesOf(gone);
            Check(
                "api: a dependency not in the application list is a note that says it wasn't asked (no Consumes problem is pointed at)",
                goneNotes.Any(
                    n =>
                        n.Contains(
                            "not in the environment's application list (ListApplications), so its GetApplicationConsumedAPI wasn't asked",
                            StringComparison.Ordinal) && n.Contains("Gone", StringComparison.Ordinal))
                && !goneNotes.Any(
                    n =>
                        n.Contains("see the Consumes problems", StringComparison.Ordinal)
                        || n.Contains("the Consumes problems name them", StringComparison.Ordinal))
                        && Parts(gone).Count == 0, $"{Json(goneNotes)} {Json(Parts(gone))}");

            // (L1) One deadline: past it, Consumes and ConsumedBy both say so, naming the same shared deadline.
            SetStatic(studio, "apiDeadline", TimeSpan.Zero);
            var late =
                Answer(
                    Call(
                        studio,
                        "ApplicationApi",
                        Connection(studio, new FakeWebServicesProvider(), "api-one-deadline.example.com"),
                        "Orders",
                        false));
            var lateConsumes = Reason(late, "Consumes", "deadline");
            var lateConsumedBy = Reason(late, "ConsumedBy", "deadline");
            Check(
                "api: one deadline for Consumes and ConsumedBy together",
                lateConsumes.Contains("one for Consumes and ConsumedBy together", StringComparison.Ordinal)
                && lateConsumedBy.Contains(
                    "one for Consumes and ConsumedBy together",
                    StringComparison.Ordinal), $"{lateConsumes} | {lateConsumedBy}");
        }
        finally
        {
            SetStatic(studio, "applicationFlags", savedFlags);
            SetStatic(studio, "apiDeadline", savedDeadline);
        }
    }

    private static Func<T, string?> TypedOf<T>(Func<object, string?> f) => x => f(x!);

    /// <summary>A Func of the add-on's type (FlowNode here) to string, from one on object.</summary>
    private static Delegate Typed(Type argument, Func<object, string?> f) =>
        (Delegate)typeof(SelfTest).GetMethod(nameof(TypedOf), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(argument).Invoke(null, [f])!;

    // getFlowLayout had no end-to-end check: everything after the flows are read (the refusal of a name that matches no
    // flow, before any row; every flow or the named ones; node kinds, names and branch targets; notes with their links
    // and estimated size; the flow kinds this build can't read), on flows built as ReadFlows builds them. (Not open,
    // and the module list read again once for a name it lacks: the NotOpen guard.)
    private static void FlowLayoutEndToEnd(Type studio)
    {
        var flowType = studio.Assembly.GetType("ServiceStudioBridge.Layout.Flow", throwOnError: true)!;
        var nodeType = studio.Assembly.GetType("ServiceStudioBridge.Layout.FlowNode", throwOnError: true)!;
        var kindType = studio.Assembly.GetType("ServiceStudioBridge.Layout.NodeKind", throwOnError: true)!;
        var labels = new Dictionary<object, (string Kind, string? Name)>(ReferenceEqualityComparer.Instance);
        object Node(string kind, string? name, int x, int y, string? text = null)
        {
            var node = Activator.CreateInstance(nodeType)!;
            nodeType.GetProperty("Kind")!
                .SetValue(
                    node, Enum.Parse(kindType, kind == "Comment" || kind == "Start" || kind == "End" ? kind : "Other"));
            nodeType.GetProperty("X")!.SetValue(node, x);
            nodeType.GetProperty("Y")!.SetValue(node, y);
            nodeType.GetProperty("Text")!.SetValue(node, text);
            labels[node] = (kind, name);
            return node;
        }

        void Link(object from, object to) =>
            ((System.Collections.IList)nodeType.GetProperty("Targets")!.GetValue(from)!).Add(to);
        object Flow(string path, params object[] nodes)
        {
            var flow = Activator.CreateInstance(flowType)!;
            flowType.GetProperty("Path")!.SetValue(flow, path);
            var list = (System.Collections.IList)flowType.GetProperty("Nodes")!.GetValue(flow)!;
            foreach (var n in nodes)
            {
                list.Add(n);
            }

            return flow;
        }

        var start = Node("Start", null, 100, 50);
        var assign = Node("Assign", "Map1", 100, 300);
        var end = Node("End", null, 100, 550);
        var note = Node("Comment", null, 600, 300, "one\ntwo");
        Link(start, assign);
        Link(assign, end);
        Link(note, assign);
        var model = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(flowType))!;
        model.Add(Flow("/RouteKind", start, assign, end, note));
        model.Add(Flow("/MainFlow/TScreen/Preparation", Node("Start", null, 0, 0)));
        var kindOf = Typed(nodeType, n => labels[n].Kind);
        var nameOf = Typed(nodeType, n => labels[n].Name);
        System.Text.Json.Nodes.JsonNode? Layout(string? flows, List<string>? missing = null) =>
            System.Text.Json.Nodes.JsonNode.Parse(
                JsonSerializer.Serialize(
                    Call(studio, "FlowLayoutAnswer", "Oml222Flows", model, kindOf, nameOf, missing ?? [], flows)));

        string refusal;
        try
        {
            Layout("RouteKind, NoSuchFlow");
            refusal = "(no refusal)";
        }
        catch (Exception ex)
        {
            refusal = ex.Message;
        }

        Check(
            "layout e2e: a flows name that matches nothing is refused next to one that matches, listing the module's flows",
            refusal.StartsWith("Oml222Flows has no logic flow NoSuchFlow.", StringComparison.Ordinal)
                && refusal.Contains(
                    "its 2 flows: /RouteKind, /MainFlow/TScreen/Preparation.", StringComparison.Ordinal), refusal);

        var all = Layout(null);
        var first = all?["Flows"]?[0];
        var rows =
            string.Join(
                ",",
                ((first?["Nodes"] as System.Text.Json.Nodes.JsonArray) ?? []).Select(
                    n =>
                        $"{Text(n?["Index"])}:{Text(n?["Kind"])}:{Text(n?["Name"])}->{n?["Targets"]?.ToJsonString()}"));
        Check(
            "layout e2e: every flow, nodes with kind, name and branch targets by index",
            Text(all?["FlowCount"]) == "2" && Text(all?["NodeCount"]) == "4" && Text(all?["CommentCount"]) == "1"
            && rows == "0:Start:->[1],1:Assign:Map1->[2],2:End:->[]", $"{rows} {all?.ToJsonString()}");
        var comment = first?["Comments"]?[0];
        Check(
            "layout e2e: a note keeps its text, its links, no width but an estimated one",
            Text(comment?["Text"]) == "one\ntwo" && comment?["LinksTo"]?.ToJsonString() == "[1]"
            && comment?["Width"] == null && comment?["EstimatedWidth"]?.GetValue<int>() > 0
                && all?["NotRead"] == null, comment?.ToJsonString() ?? "(none)");
        var named = Layout("/MainFlow/TScreen/Preparation", ["Traditional Web screen and block actions (missing)"]);
        Check(
            "layout e2e: only the flows named; the kinds not read are said",
            Text(named?["FlowCount"]) == "1" && Text(named?["Flows"]?[0]?["Path"]) == "/MainFlow/TScreen/Preparation"
            && named?["NotRead"]?[0]?.ToString() == "Traditional Web screen and block actions (missing)"
                && Text(named?["NotReadNote"]).Length > 0, named?.ToJsonString() ?? "(none)");
    }

    // changes: the whole tool on a stand-in connection: each commit's application from the module list; a module list
    // that can't be read is a note (the changes are whole), never a problem of the add-on's.
    private static void ChangesEndToEnd(Type studio)
    {
        var start = new DateTime(2026, 11, 29, 6, 0, 0, DateTimeKind.Local);
        var answer =
            Answer(
                Call(
                    studio,
                    "ChangesSince",
                    Connection(studio, new FakeWebServicesProvider(), "changes-e2e.example.com"),
                    start,
                    null,
                    false));
        var rows =
            ((answer?["Changes"]?["Items"] as System.Text.Json.Nodes.JsonArray) ?? []).Select(
                r => $"{Text(r?["Name"])}={Text(r?["ApplicationName"])}").ToList();
        Check(
            "changes e2e: every commit, newest first, each with its application",
            string.Join(",", rows) == "RegExt=Orders,Reg=Orders,Reg=Orders",
            Json(rows));
        var operation = answer?["DeveloperOperations"]?[0];
        Check(
            "changes e2e: an operation's application",
            Text(operation?["ApplicationName"]) == "Orders",
            operation?.ToJsonString() ?? "(none)");

        var broken = new FakeWebServicesProvider
        {
            ApplicationManagementService = new FakeServiceCenterService { ModulesFail = true }
        };
        var unread =
            Answer(
                Call(
                    studio,
                    "ChangesSince",
                    Connection(studio, broken, "changes-unread.example.com"),
                    start,
                    null,
                    false));
        var unreadProblems = (unread?["Problems"] as System.Text.Json.Nodes.JsonArray) ?? [];
        Check(
            "changes e2e: a module list that can't be read is a note, not a problem",
            unreadProblems.Count == 0
                && Text(unread?["ApplicationsNote"]).Contains("GetModules", StringComparison.Ordinal)
            && (unread?["Changes"]?["Items"] as System.Text.Json.Nodes.JsonArray)?.Count
                == 3, $"{unreadProblems.ToJsonString()} {Text(unread?["ApplicationsNote"])}");
    }

    // uses passed on the add-on's "name its entity as element and the record, attribute or action as part", which oml
    // studio uses and consumers cannot pass: the step names the entity for them and part for getElementConsumers.
    private static void NoPublicElement(Type studio)
    {
        var bare = (Call(studio, "NoPublicElement", "Status", "Customer", null, null) as Exception)?.Message ?? "";
        Check(
            "unknown element: the name, producer and the search",
            bare.StartsWith(
                "No module exposes a public element named Status in Customer. searchPublicElements (oml studio search)",
                StringComparison.Ordinal),
            bare);
        Check(
            "unknown element: uses and consumers are told to ask about the entity",
            bare.Contains("oml studio uses and consumers take the entity's name")
            && bare.Contains("getElementConsumers takes the entity as element"), bare);
        var withPart =
            (Call(studio, "NoPublicElement", "Customer", null, "Entity", "Status") as Exception)?.Message ?? "";
        Check(
            "unknown element with a part: no step about parts",
            withPart
                == "No module exposes a public element named Customer of kind Entity. searchPublicElements (oml studio search) finds names that are close.",
            withPart);
    }

    // Service Studio's checker verdict came back as "invalid" with no position: its node bundle answers syntaxError
    // {lineNumber, column, message}, -1 and "" for none, and the add-on looked for ErrorDetails only.
    private static void SyntaxReply(Type studio)
    {
        string Read(string reply)
        {
            var r = Call(studio, "SyntaxReply", 0, "javascript", reply);
            return $"{Prop(r, "Valid")}|{Prop(r, "Line")}|{Prop(r, "Column")}|{Prop(r, "Error")}";
        }

        var positioned =
            Read(
                """{"Reply":{"isValid":false,"syntaxError":{"lineNumber":3,"column":16,"message":"Unexpected token ;"}}}""");
        Check(
            "checker: syntaxError's line, column and message",
            positioned == "False|3|16|Unexpected token ;",
            positioned);
        var none = Read("""{"Reply":{"isValid":false,"syntaxError":{"lineNumber":-1,"column":-1,"message":""}}}""");
        Check("checker: -1 and an empty message are no position and no message", none == "False|||", none);
        var valid = Read("""{"Reply":{"isValid":true,"syntaxError":null}}""");
        Check("checker: a valid text", valid == "True|||", valid);
        var legacy =
            Read(
                """{"Reply":{"IsValid":false,"ErrorDetails":{"LineNumber":2,"Column":5,"Message":"Unexpected end of input"}}}""");
        Check(
            "checker: the C# reply type's ErrorDetails is still read",
            legacy == "False|2|5|Unexpected end of input",
            legacy);
        // A build that reports the year itself (2017) keeps it (it gave ES4026), as oml's own mapping does.
        var editions =
            $"{Call(studio, "EsEdition", (int?)8)}|{Call(studio, "EsEdition", (int?)5)}|{Call(studio, "EsEdition", new object?[] { null })}|{Call(studio, "EsEdition", (int?)2017)}";
        Check("checker: the ECMAScript edition the answer names", editions == "ES2017|ES5||ES2017", editions);
    }

    // check and layout of a module that does not exist said "isn't open, open it first": the environment's module list
    // tells a missing module (no open to ask for) from one that is only closed.
    private static void NotOpen(Type studio)
    {
        var reg = new FakeModuleInfo
        {
            Name = "Reg",
            Key = new FakeKey(Guid.Parse("11111111-2222-3333-4444-555555555555"))
        };
        var regSvc = new FakeModuleInfo { Name = "RegSvc", Key = new FakeKey(Guid.NewGuid()) };
        var newOne = new FakeModuleInfo { Name = "NewOne", Key = new FakeKey(Guid.NewGuid()) };
        var refreshes = 0;
        string Say(string module, List<object> kept, int? age, List<object>? fresh = null, bool broken = false)
        {
            refreshes = 0;
            Func<bool, (List<object>, int?)> modules = refresh =>
            {
                if (broken)
                {
                    throw new InvalidOperationException("the server did not answer");
                }

                if (refresh)
                {
                    refreshes++;
                    return (fresh ?? kept, null);
                }

                return (kept, age);
            };
            return (Call(studio, "NotOpenOrMissing", module, "mock-env.example.com", modules) as Exception)?.Message
                ?? "(no refusal)";
        }

        List<object> list = [reg, regSvc];
        var missing = Say("NoSuchModuleXyz", list, 42);
        Check(
            "not open: a name the environment lacks says so, after reading the list again",
            missing.StartsWith("No module named NoSuchModuleXyz on mock-env.example.com", StringComparison.Ordinal)
            && !missing.Contains("isn't open") && !missing.Contains("Open it first")
                && refreshes == 1, $"{missing} (refreshes {refreshes})");
        var fetched = Say("NoSuchModuleXyz", list, null);
        Check(
            "not open: a list just fetched is not fetched again",
            fetched.StartsWith("No module named", StringComparison.Ordinal) && refreshes == 0,
            $"{fetched} (refreshes {refreshes})");
        var close = Say("Re", list, null);
        Check("not open: close matches named", close.Contains("Close matches: Reg, RegSvc."), close);
        // A misspelt name: the nearest spelling, as oml's ClosestNames finds it (substring matching found none).
        var misspelt = Say("Rge", list, null);
        Check(
            "not open: a misspelt name gets the closest",
            misspelt.Contains("Close matches: Reg.") && !misspelt.Contains("RegSvc"),
            misspelt);
        var closed = Say("reg", list, 42);
        Check(
            "not open: a module that exists, in any case, is not open",
            closed.StartsWith(
                "reg isn't open in Service Studio (signed in to mock-env.example.com). Open it first.",
                StringComparison.Ordinal) && refreshes == 0,
            $"{closed} (refreshes {refreshes})");
        var byKey = Say("11111111222233334444555555555555", list, 42);
        Check("not open: a key the environment has is not open", byKey.Contains("isn't open"), byKey);
        var created = Say("NewOne", list, 42, [reg, regSvc, newOne]);
        Check(
            "not open: a module created since the list was kept is found on the second read",
            created.Contains("isn't open") && refreshes == 1,
            $"{created} (refreshes {refreshes})");
        var tab = Say("1/abc", list, 42);
        Check(
            "not open: a tabId keeps the tab text",
            tab.Contains("isn't open") && tab.Contains("A tabId stops matching"),
            tab);
        var unread = Say("NoSuchModuleXyz", list, 42, broken: true);
        Check(
            "not open: a list that can't be read says not open (nothing sure to say)",
            unread.Contains("isn't open"),
            unread);
    }
}
