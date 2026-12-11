using OmlCli.Core.Authoring;
using OmlCli.Core.Specs;
using OmlCli.Shared;
using OutSystems.Model;
using OutSystems.Model.Enumerations;

namespace OmlCli.Core.Commands;

// The compatibility probe: instead of a hardcoded list of known builds, every Service Studio build is checked once, on
// this machine, by running the real apply path on a throwaway module (data model, flows with an aggregate, if, for
// each, generated CRUD call and raise, a client action, a block, and a screen with widgets, events and a table),
// reading it back, and finding the Service Studio types oml reaches by name. A build that passes is remembered. The
// full engine tests that need Service Studio live in tests/OmlCli.Tests/WithStudio.
static class SelfTest
{
    static readonly string Store = Path.GetFullPath(Locations.SelfTestRecord);   // absolute: the run changes the working folder

    // Also the module the Service Studio tests start from (tests/OmlCli.Tests, StudioFixture).
    internal const string Spec = """
        {
          "exceptions": ["SelfTestError"],
          "entities": [
            { "name": "Customer", "attributes": [ { "name": "Name", "type": "Text", "length": 50, "mandatory": true } ] },
            { "name": "Order", "attributes": [
                { "name": "CustomerId", "type": "Customer Identifier", "mandatory": true },
                { "name": "Total", "type": "Decimal", "length": 37, "decimals": 2 } ] }
          ],
          "structures": [ { "name": "OrderDto", "attributes": [
              { "name": "Id", "type": "Order Identifier" }, { "name": "Orders", "type": "List of Order" } ] } ],
          "serverActions": [ { "name": "FetchOrder",
              "inputs": [ { "name": "OrderId", "type": "Order Identifier", "mandatory": true } ],
              "outputs": [ { "name": "Result", "type": "OrderDto" }, { "name": "Count", "type": "Integer" } ],
              "locals": [ { "name": "Rec", "type": "Order" } ],
              "flow": [
                { "kind": "aggregate", "name": "GetOrders", "sources": ["Order", "Customer"], "joins": [ { "type": "only with", "left": "Order", "right": "Customer", "condition": "Order.CustomerId = Customer.Id" } ], "filters": ["Order.Id = OrderId"], "maxRecords": 1 },
                { "kind": "if", "name": "Found", "condition": "GetOrders.List.Empty", "true": "Fail", "false": "Loop" },
                { "kind": "forEach", "name": "Loop", "recordList": "GetOrders.List", "cycle": "Copy", "next": "CreateOrUpdateOrder" },
                { "kind": "assign", "name": "Copy", "assign": { "Rec": "GetOrders.List.Current.Order" }, "next": "Loop" },
                { "kind": "execute", "action": "CreateOrUpdateOrder", "args": { "Source": "Rec" } },
                { "kind": "assign", "name": "Out", "assign": { "Count": "GetOrders.Count" }, "next": "End" },
                { "kind": "raiseException", "name": "Fail", "exception": "SelfTestError", "message": "\"none\"" } ] } ],
          "clientActions": [ { "name": "Twice", "inputs": [ { "name": "N", "type": "Integer" } ], "outputs": [ { "name": "R", "type": "Integer" } ],
              "flow": [ { "kind": "assign", "name": "Calc", "assign": { "R": "N * 2" } } ] } ],
          "blocks": [ { "name": "Card", "inputs": [ { "name": "Title", "type": "Text" } ],
              "widgets": [ { "type": "Container", "children": [ { "type": "Expression", "value": "Title" } ] } ] } ],
          "screens": [ { "name": "Detail", "inputs": [ { "name": "CustomerId", "type": "Customer Identifier" } ] }, { "name": "Orders", "title": "\"Orders\"", "locals": [ { "name": "Total", "type": "Decimal" } ],
              "aggregates": [ { "name": "GetOrders", "sources": ["Order"], "maxRecords": 10 } ],
              "actions": [ { "name": "Init", "flow": [ { "kind": "assign", "name": "Reset", "assign": { "Total": "0" } } ] } ],
              "onInitialize": "Init",
              "widgets": [
                { "type": "Link", "onClick": "Detail", "args": { "CustomerId": "NullIdentifier()" }, "children": [ { "type": "Text", "text": "Detail" } ] },
                { "type": "Container", "children": [
                    { "type": "Input", "variable": "Total" },
                    { "type": "Button", "onClick": "Init", "children": [ { "type": "Text", "text": "Reset" } ] } ] },
                { "type": "BlockInstance", "sourceBlock": "Card", "args": { "Title": "\"Hi\"" } },
                { "type": "If", "condition": "GetOrders.List.Empty", "falseBranch": [
                    { "type": "TableRecords", "source": "GetOrders.List",
                      "row": [ { "type": "RowCell", "children": [ { "type": "Expression", "value": "GetOrders.List.Current.Order.Total" } ] } ] } ] } ] } ],
          "edits": [
            { "op": "addVariables", "action": "Twice", "locals": [{"name":"Scratch","type":"Integer"}] },
            { "op": "insertNodes", "action": "Twice", "after": "Start", "flow": [
              {"kind":"assign","name":"Remember","assign":{"Scratch":"N"}} ] },
            { "op": "rename", "element": "Twice/Remember", "to": "RememberN" },
            { "op": "insertNodes", "action": "Twice", "after": "Calc", "flow": [
              {"kind":"assign","name":"Temporary","assign":{"Scratch":"R"}} ] },
            { "op": "delete", "element": "Twice/Temporary" },
            { "op": "addParts", "screen": "MainFlow/Orders", "locals": [{"name":"Caption","default":"\"Ready\""}] },
            { "op": "addWidgets", "screen": "MainFlow/Orders", "parent": "Container[0]", "index": 0,
              "widgets": [{"type":"Expression","name":"CaptionText","value":"Caption"}] },
            { "op": "set", "element": "MainFlow/Orders/CaptionText", "properties": {"value":"\"Edited\""} },
            { "op": "addParts", "screen": "Card", "locals": [{"name":"CardCaption"}] },
            { "op": "addWidgets", "screen": "Card", "widgets": [{"type":"Expression","name":"BlockCaption","value":"CardCaption"}] }
          ]
        }
        """;

    // From the launcher (CoreHost): true makes every project-profile reader in the launcher (ProjectConfig) see
    // no profile, so the commands.* gate and every setting read are the defaults; false gives it back.
    public static Action<bool>? Isolate => Cli.Isolate;

    // What carries a setting or changes what a command decides or writes: the mirrors of approvals, switches, flow
    // layout, expression strictness and the author (the launcher sets them from the project's profile on every run,
    // ProjectConfig.ApplyEnvironment).
    internal static readonly string[] IsolatedMirrors =
    [
        InternalEnv.Author, InternalEnv.AutoApproveInstall, InternalEnv.AutoApproveDeletes, InternalEnv
            .AutoApproveData, InternalEnv.AutoApprovePublish,
        InternalEnv.AutoApproveReferences, InternalEnv.CommandsOff, InternalEnv.FlowLayoutKeep, InternalEnv
            .StrictExpressions,
    ];

    public static bool Passed(string build) =>
        File.Exists(Store) && File.ReadAllLines(Store).Contains(build);

    // True while Run is on the stack. Its `oml batch` step calls commands that call EnsurePassed; on a build not
    // recorded yet that started the self-test again inside itself, without end.
    static bool running;

    // A self-test that never ends (a Service Studio call that waits forever) must not hang the caller.
    // LimitSeconds is set by the hidden test option --selftest-limit (Cli.Run, or the launcher through CoreHost).
    internal static int LimitSeconds;
    static TimeSpan Limit => TimeSpan.FromSeconds(LimitSeconds > 0 ? LimitSeconds : 600);

    // Set by `oml dashboard` (Cli.Capture): a self-test past its limit must not end the server. EnsurePassed then fails
    // the command with Abandoned, and the dashboard refuses every later command with it, because the self-test may
    // still hold the model.
    public static bool KeepProcess;
    public static string Server = "dashboard";   // the long-running command that set KeepProcess: dashboard or mcp
    public static string? Abandoned { get; private set; }

    static void Abandon(string build, TimeSpan limit)
    {
        if (KeepProcess) return;
        // Console.Out may be captured by an `oml batch` step, so write to the real standard output.
        using (var stdout = new StreamWriter(Console.OpenStandardOutput()))
            stdout.WriteLine(JsonOutput.Serialize(new
            {
                error = $"The self-test on Service Studio {build} did not finish in {limit.TotalSeconds:0} s, so oml stopped. "
                + "If Service Studio was just updated, open it once, wait until it has started, close it, and retry. If it stops again, run oml doctor --text and report the output."
            }));
        Environment.Exit(2);
    }

    public static void EnsurePassed()
    {
        if (Abandoned is { } stopped) throw new CliError(stopped, 2);
        var build = Model.InstalledBuild();
        if (running || Passed(build)) return;
        Console.Error.WriteLine($"Service Studio {build} not checked on this machine yet; running self-test...");
        var (code, report) = KeepProcess ? RunWithin(build) : Run();
        if (code != 0)
        {
            Cli.Emit(report);
            throw new CliError(
                $"Self-test failed on Service Studio {build}; the model API changed in a way the CLI does not handle yet. See the report above.",
                2);
        }
    }

    // The dashboard's self-test: on another thread, so that a self-test past its limit fails this command instead of
    // ending the process. The late self-test thread is left to finish or hang on its own.
    static (int code, object report) RunWithin(string build)
    {
        var limit = Limit;
        var task = Task.Run(Run);
        if (!task.Wait(limit))
            throw new CliError(
                Abandoned =
                    $"The self-test on Service Studio {build} did not finish in {limit.TotalSeconds:0} s. oml {Server} keeps running, but it refuses "
                + $"model commands until you restart it. If Service Studio was just updated, open it once, wait until it has started, close it, and restart oml {Server}. "
                + "If it stops again, run oml doctor --text and report the output.", 2);
        return task.GetAwaiter().GetResult();
    }

    public static (int code, object report) Run()
    {
        var build = Model.InstalledBuild();
        var dir = Path.Combine(Path.GetTempPath(), "oml-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var failures = new List<string>();
        var limit = Limit;
        using var watchdog =
            new System.Threading.Timer(_ => Abandon(build, limit), null, limit, Timeout.InfiniteTimeSpan);
        // The self-test checks oml's engine, so it runs on oml's defaults whatever the project, the person or the
        // machine set: no project profile (the launcher ignores .oml/oml-config.json while Isolate is on), none of the
        // variables that carry a setting (below), and a working folder that is empty. Restored in the finally. A build
        // is recorded as checked whichever project ran the test, because no project's settings take part in it.
        var store = Store;
        var savedMirrors = IsolatedMirrors.ToDictionary(v => v, InternalEnv.Get);
        var folder = Environment.CurrentDirectory;
        foreach (var v in savedMirrors.Keys) InternalEnv.Set(v, null);   // also the author: the module is built without one
        Isolate?.Invoke(true);
        Directory.SetCurrentDirectory(dir);
        running = true;
        try
        {
            var services = Model.Services();
            var blank = Path.Combine(dir, "blank.oml");
            using (var module =
                services.CreateESpace(SegmentationKind.CrossDevice, "OmlSelfTest", "", false, services.NewKey()))
                Model.Save(module, blank);

            var spec = Path.Combine(dir, "spec.json");
            File.WriteAllText(spec, Spec);
            var (code, report) = Apply.Execute(blank, spec, Path.Combine(dir, "built.oml"));
            if (code != 0) failures.Add("apply: " + System.Text.Json.JsonSerializer.Serialize(report));
            else CheckBuilt(Path.Combine(dir, "built.oml"), failures);

            using (var module = Model.Load(blank))
                foreach (var missing in MissingNamedTypes(module.GetType().Assembly))
                    failures.Add("model API missing on this build: " + missing);
        }
        catch (Exception e) when (e is not CliError)
        {
            failures.Add($"{e.GetType().Name}: {(e.InnerException ?? e).Message}");
        }
        finally
        {
            running = false;
            try { Directory.SetCurrentDirectory(folder); }
            catch (IOException)
            {
                Directory.SetCurrentDirectory(Path.GetTempPath());
            }
            Isolate?.Invoke(false);
            foreach (var (v, value) in savedMirrors) InternalEnv.Set(v, value);
            BestEffort.DeleteFolder(dir);
        }

        if (failures.Count == 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(store)!);
            if (!Passed(build)) File.AppendAllLines(store, new[] { build });
        }
        return (failures.Count == 0 ? 0 : 1, new { serviceStudio = build, passed = failures.Count == 0, failures });
    }

    // What the spec built must survive a save and a reopen.
    static void CheckBuilt(string builtFile, List<string> failures)
    {
        using var built = Model.Load(builtFile);
        var order = built.Entities.SingleOrDefault(e => e.Name == "Order");
        var fk = order?.Attributes.SingleOrDefault(a => a.Name == "CustomerId");
        if (fk is null || Model.Describe(built, fk.DataType) != "Customer Identifier")
            failures.Add("Order.CustomerId did not round-trip as 'Customer Identifier'");
        // A generic identifier type on Id validates but is not what Service Studio creates; keep Id a real type.
        if (order?.IdentifierAttribute?.DataType is var idType && !ReferenceEquals(idType, built.LongIntegerType)
            && Model.Describe(built, idType) != "Long Integer")
            failures.Add($"Order.Id is '{Model.Describe(built, idType)}', expected 'Long Integer'");
        var twice = ElementPaths.Resolve(built, "Twice");
        if (ElementPaths.Resolve(twice, "RememberN") is not OutSystems.Model.Logic.Nodes.IAssignNode
            || twice.Children.Any(n => Model.NameOf(n) == "Temporary"))
            failures.Add("edited nodes did not round-trip");
        if (ElementPaths.Resolve(built, "MainFlow/Orders/CaptionText") is not OutSystems.Model.UI.IWidgetSignature)
            failures.Add("added widget missing after reopen");
        // A Button/Link seeds its own Text; spec children must replace it, not render after it ("linkGo").
        static IEnumerable<IObjectSignature> Walk(IObjectSignature o) => new[]
        {
            o
        }.Concat(ElementPaths.Children(o).SelectMany(Walk));
        foreach (var button in Walk(built).Where(o => ElementPaths.Kind(o) == "Button"))
            if (Walk(button).Count(o => ElementPaths.Kind(o) == "Text") != 1)
                failures.Add("a Button kept its seeded Text next to the spec's children");
        if (built.ServerActions.Count(a => a.Name == "FetchOrder") != 1)
            failures.Add("FetchOrder missing or duplicated after reopen");
        if (!built.MobileFlows.Any(f => f.Nodes.Any(n => Model.NameOf(n) == "Orders")))
            failures.Add("screen Orders missing after reopen");
    }

    // The Service Studio types oml reaches by name, not through the compiled API, so a build that renamed one fails
    // here and not in the middle of a command: the model implementation's own (framework), then the REST service
    // plugin's.
    static readonly string[] FrameworkTypes =
    [
        "ServiceStudio.Model.API.ModelFactory",
            "ServiceStudio.Model.AbstractObject",
            "ServiceStudio.Model.PluginExtensions",
        "ServiceStudio.Model.Signatures.References",
            "ServiceStudio.Model.Links+Sequence",
            "ServiceStudio.Model.Flows+EntityDiagram",
        "ServiceStudio.Model.Nodes+DiagramEntity",
            "ServiceStudio.Model.TestFlows+TestCase",
            "ServiceStudio.Model.TestNodes+Assert",
    ];
    static readonly string[] RestServiceTypes =
        [
            "ServiceStudio.Plugin.RESTService.RestServiceDescriptor",
            "ServiceStudio.Plugin.RESTService.RestServiceCallbackActionFlowDescriptor"];

    static IEnumerable<string> MissingNamedTypes(System.Reflection.Assembly framework)
    {
        var restService = RestModel.Contract(true).Assembly;
        return FrameworkTypes.Where(t => framework.GetType(t) is null)
            .Concat(RestServiceTypes.Where(t => restService.GetType(t) is null));
    }
}
