using System.Globalization;
using System.Text.Json;
using OmlCli.Core.Inspection;
using OmlCli.Core.Reviews;
using OmlCli.Core.Visuals;
using OmlCli.Shared;
using OutSystems.Model;
using OutSystems.Model.Enumerations;
using OutSystems.Model.UI.Mobile;

namespace OmlCli.Core.Authoring;

// Mandatory: null keeps the model default (mandatory, as in Service Studio); true or false sets it.
record VarSpec(
    string Name, string Type = "Text", bool? Mandatory = null, string? Default = null, string? Description = null);
record ActionSpec(
    string Name,
    List<VarSpec>? Inputs = null,
    List<VarSpec>? Outputs = null,
    List<VarSpec>? Locals = null,
    List<JsonElement>? Flow = null, bool? Public = null, bool Function = false, string? Description = null);
record ScreenSpec(string Name, string Flow = "MainFlow", JsonElement? Title = null,
    List<VarSpec>? Inputs = null, List<VarSpec>? Locals = null, List<JsonElement>? Aggregates = null,
    List<DataActionSpec>? DataActions = null, List<ActionSpec>? Actions = null, List<JsonElement>? Widgets = null,
    string? OnInitialize = null, string? OnReady = null, string? OnRender = null, string? OnDestroy = null,
    string? Layout = null, Dictionary<string, List<JsonElement>>? Placeholders = null, string? Template =
        null, string? Entity = null,
    AccessSpec? Access = null, List<JsonElement>? Preparation = null, string? StyleSheet = null, bool IsDefault = false,
    List<string>? RequiredScripts = null,
    List<EventSpec>? Events = null, string? OnParametersChanged = null, bool? Public = null, string? Description = null,
    Dictionary<string, string>? LayoutArgs = null,
    string? Html = null, string? Css = null, string? Js = null);

/// Builds actions, flows, screens and widgets in the order the model needs (skill §9.2):
/// create everything -> wire references and types -> wire connectors -> widgets -> expressions and arguments.
partial class Builder(
    IESpace m,
    IModelServices services,
    List<string> created,
    List<string> existing,
    List<string> problems,
    ProductionRules rules)
{
    readonly Dictionary<object, string?> aggregateNames = new();
    readonly List<(string label, Action apply)> flows = new(), references = new(), targets = new(), widgets =
        new(), expressions = new(), picks = new();

    public void Run(List<JsonElement>? edits = null)
    {
        // Flows run after every action signature exists, so a flow can call an action defined later in the spec.
        foreach (var stage in new[] { flows, references, targets, widgets })
            for (var i = 0; i < stage.Count; i++) // widgets append expressions while running
                Try(stage[i].label, stage[i].apply);
        Edit(edits);
        // Existing flows are compared after the edits, so a flow the edits patch to match the spec is no problem.
        foreach (var check in flowChecks) check();
        // A replaceWidgets whose new widgets equal the removed ones changed nothing but the widgets' keys.
        foreach (var (index, before, made) in replacements)
        {
            var now = made();
            // Not when its Ajax Refresh widget was not found: the node is unchanged, and the problem must be reported.
            // Nor when a value of the node was refused (an argument for an input the called action does not have: the
            // problem of its deferred step, labelled edit[i]/<node>.<key>): the node is unchanged only because that
            // value failed, and the retry without the edit would drop the refusal (the apply then ends in a verify
            // difference). A problem of the edit itself (edit[i]: ...) is not one: the retry without the edit is what
            // clears it.
            if (now.Count > 0 && now.All(w => !w.WasDeleted) && ReviewModel.Fingerprint(m, now) == before
                && !widgetMissing.Contains(index)
                    && !problems.Any(p => p.StartsWith($"edit[{index}]/", StringComparison.Ordinal)))
                Unchanged.Add(index);
        }
    }

    readonly List<Action> flowChecks = new();
    readonly List<(int index, string before, Func<List<IObjectSignature>> made)> replacements = new();
    // The edits (by index) whose replaceWidgets or replaceNode built the same widgets or node the module had. Apply
    // builds again without them (SkipEdits), so the module keeps its widgets and their keys: a review, a merge and a
    // publish then see no change.
    internal readonly HashSet<int> Unchanged = new();
    internal HashSet<int> SkipEdits { get; init; } = new();

    void Defer(object owner, (string label, Action apply) step) => expressions.Add((step.label, () =>
    {
        if (owner is IObjectSignature o && o.WasDeleted) return;
        step.apply();
    }
    ));

    void Try(string label, Action apply)
    {
        try { apply(); }
        catch (ModelError e) { problems.Add($"{label}: {e.Message}"); }
        // The model refuses some edits by throwing (e.g. a service action in a module type that cannot hold one).
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException
            or KeyNotFoundException or JsonException or FormatException or OverflowException
            or System.Reflection.TargetInvocationException)
        {
            problems.Add($"{label}: {(e.InnerException ?? e).Message}");
        }
        // Any other model failure (an internal Service Studio exception) is a problem too, never a crash without a
        // report.
        catch (Exception e) when (e is not CliError)
        {
            problems.Add(
                $"{label}: the model could not do this ({Innermost(e).GetType().Name}: {Innermost(e).Message}); do it in Service Studio");
        }
    }

    // References apply in the reference stage, or at once when that stage has already run (widgets).
    void Queue(string label, IESpace module, object target, string key, JsonElement value, bool referencesDone = false)
    {
        try
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                var raw = value.GetString()!;
                var formatted =
                    key.Equals("StyleSheet", StringComparison.OrdinalIgnoreCase) ? CodeFormat.FormatCssIfMinified(raw)
                    : key.Equals("JavaScript", StringComparison.OrdinalIgnoreCase) ? CodeFormat.FormatJsIfMinified(raw)
                    : raw;
                if (!ReferenceEquals(formatted, raw))
                    value = JsonSerializer.SerializeToElement(formatted);
            }
            rules.Set(target, key, value);
            var (stage, apply) = Reflect.Plan(module, target, key, value);
            if (stage == Reflect.Stage.Expression) Defer(target, ($"{label}.{key}", apply));
            else if (referencesDone) Try($"{label}.{key}", apply);
            else references.Add(($"{label}.{key}", apply));
        }
        catch (ModelError e) { problems.Add($"{label}.{key}: {e.Message}"); }
    }

    bool Fresh(object created, string requested, string label)
    {
        var actual = Model.NameOf(created);
        if (actual == requested) return true;
        var taken =
            ProductionRules.ConsumedClash(created, requested) is { } consumed ? consumed
            : $"{NameClash.Taken(created, requested)}; the model would rename it {actual}";
        ((IObjectSignature)created).Delete();
        problems.Add($"{label}: {taken}");
        return false;
    }

    // Fresh for a step that cannot go on: the same message, as an error of the step.
    static void FreshOrThrow(object created, string requested, string what)
    {
        var actual = Model.NameOf(created);
        if (actual == requested) return;
        var taken =
            ProductionRules.ConsumedClash(created, requested) is { } consumed ? consumed
            : $"{NameClash.Taken(created, requested)}; the model would rename it {actual}";
        ((IObjectSignature)created).Delete();
        throw new ModelError($"{what} {requested}: {taken}");
    }

    public void Action(string kind, ActionSpec s) => Try($"{kind} {s.Name}", () => CreateAction(kind, s));

    void CreateAction(string kind, ActionSpec s)
    {
        var all = kind switch
        {
            "serverAction" => m.ServerActions.Cast<object>(),
            "serviceAction" => m.ServiceActions,
            _ => m.ClientActions
        };
        if (all.FirstOrDefault(a => Model.NameOf(a) == s.Name) is { } found)
        {
            ReuseAction(kind, found, s);
            existing.Add($"{kind} {s.Name}");
            return;
        }
        object action = kind switch
        {
            "serverAction" => m.CreateServerAction(s.Name, services.NewKey()),
            "serviceAction" => m.CreateServiceAction(s.Name, services.NewKey()),
            _ => m.CreateClientAction(s.Name, services.NewKey()),
        };
        if (!Fresh(action, s.Name, $"{kind} {s.Name}")) return;
        if (s.Public is { } isPublic && Reflect.Property(action, "Public", writable: true) is { } pub)
            pub.SetValue(action, isPublic);
        if (s.Function && Reflect.Property(action, "Function", writable: true) is { } fn) fn.SetValue(action, true);
        Body(action, s, $"{kind} {s.Name}");
        created.Add($"{kind} {s.Name}");
    }

    void Body(object action, ActionSpec s, string label)
    {
        if (s.Description is not null && Reflect.Property(action, "Description", writable: true) is { } d)
            d.SetValue(action, s.Description);
        Variables(action, "CreateInputParameter", s.Inputs, label);
        Variables(action, "CreateOutputParameter", s.Outputs, label);
        Variables(action, "CreateLocalVariable", s.Locals, label);
        flows.Add((label, () => Flow(action, s.Flow ?? new(), label)));
    }

    void Variables(object owner, string factory, List<VarSpec>? vars, string label)
    {
        foreach (var v in vars ?? new())
        {
            var where = $"{label}.{v.Name}";
            if (Model.Resolve(m, v.Type, problems, where) is not { } type) continue;
            try
            {
                var p = Reflect.Call(owner, factory, v.Name, services.NewKey())!;
                // "block LatticeLoader: local Status: name taken by ...": the label first, as in every problem.
                var what = factory switch
                {
                    "CreateInputParameter" => "input",
                    "CreateOutputParameter" => "output",
                    _ => "local"
                };
                if (!Fresh(p, v.Name, $"{label}: {what} {v.Name}")) continue;
                Reflect.Property(p, "DataType", writable: true)!.SetValue(p, type);
                if (v.Mandatory is { } mandatory && Reflect.Property(p, "IsMandatory", writable: true) is { } mand)
                    mand.SetValue(p, mandatory);
                if (v.Description is not null && Reflect.Property(p, "Description", writable: true) is { } desc)
                    desc.SetValue(p, v.Description);
                if (v.Default is not null)
                    Defer(p, ($"{where}.default", () => Reflect.Call(p, "SetDefaultValue", v.Default)));
            }
            catch (ModelError e) when (factory == "CreateOutputParameter" && ModelFaults.IsNotImplemented(e))
            {
                // A screen or block action has no outputs in OutSystems; the model only throws NotImplementedException.
                problems.Add(
                    $"{where}: a screen action cannot have outputs. Put the result in a local variable of the screen, "
                    + "or move the logic to a client action (clientActions) or a client function (\"function\": true) that returns it, and call that.");
            }
            catch (ModelError e) { problems.Add($"{where}: {e.Message}"); }
        }
    }

    static readonly HashSet<string> FlowKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "kind",
            "name",
            "next",
            "true",
            "false",
            "cycle",
            "assign",
            "action",
            "args",
            "sources",
            "filters",
            "sorts",
            "maxRecords",
            "joins",
            "groupBy",
            "aggregates",
            "calculated",
            "groupFilters",
            "groupSorts",
            "groupCalculated",
            "fetch",
            "onAfterFetch",
            "timeout",
            "cacheInMinutes",
            "screen",
            "dataSource",
            "cases",
            "otherwise",
            "sql",
            "params",
            "outputs",
            "inputs",
            "attributeSelection"
        };

    static Type NodeType(string kind) =>
        Reflect.Types(typeof(OutSystems.Model.Logic.Nodes.IActionNode).Assembly).FirstOrDefault(t =>
            t.IsInterface && t.Namespace == "OutSystems.Model.Logic.Nodes"
            && t.Name.Equals($"I{kind}Node", StringComparison.OrdinalIgnoreCase))
        ?? throw new ModelError(
            $"unknown node kind '{kind}' (see 'oml spec model-types \"OutSystems.Model.Logic.Nodes.I*Node\"'){SpecHelp.Hint(kind, NodeKinds())}");

    static IEnumerable<string> NodeKinds() => Reflect.Types(typeof(OutSystems.Model.Logic.Nodes.IActionNode).Assembly)
        .Where(
            t =>
                t.IsInterface && t.Namespace == "OutSystems.Model.Logic.Nodes" && t.Name.StartsWith('I')
                && t.Name.EndsWith("Node", StringComparison.Ordinal))
        .Select(t => char.ToLowerInvariant(t.Name[1]) + t.Name[2..^4]).Where(k => k.Length > 0).Append("triggerEvent")
            .Distinct();

    // A node of this action by its path (ForEach[1], or Action/ForEach[1]): how a node without a name of its own is
    // linked.
    internal static object? NodeAtPath(object action, string path)
    {
        if (!path.Contains('[')) return null;
        try
        {
            var owner = Model.NameOf(action);
            var inner =
                owner is not null && path.StartsWith(owner + "/", StringComparison.Ordinal) ? path[(owner.Length + 1)..]
                : path;
            if (inner.Contains(':') && inner.Contains('/')) inner = inner[(inner.IndexOf('/') + 1)..];
            return action is IObjectSignature owned
                && ElementPaths.Resolve(owned, inner) is OutSystems.Model.Logic.Nodes.IActionNode node
                && ((System.Collections.IEnumerable)Reflect.Get(action, "Nodes")!).Cast<object>().Contains(node) ? node
                    : null;
        }
        catch (ModelError) { return null; }
    }

    // The label a developer gives an Assign, from its targets as written: "Set Total" for one, "Set Total, Count" for
    // two, "Set Total and 2 more" beyond; a target loses long prefixes (GetOrders.List.Current.Order.Total is
    // Order.Total), and targets that are all fields of one record are that record (Rec.Name and Rec.Code: Set Rec).
    // Null when the Assign has no targets.
    internal static string? AssignLabel(JsonElement node)
    {
        if (!node.TryGetProperty("assign", out var assign) || assign.ValueKind != JsonValueKind.Object) return null;
        var targets =
            assign.EnumerateObject()
                .Select(p => System.Text.RegularExpressions.Regex.Replace(p.Name.Trim(), @"\[[^\]]*\]", ""))
                .Where(t => t.Length > 0).ToList();
        if (targets.Count == 0) return null;
        static string[] Parts(string t) =>
            t.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        static string Short(string t) =>
            Parts(t) is { Length: > 2 } p ? string.Join(".", p[^2..]) : string.Join(".", Parts(t));
        if (targets.Count > 1 && targets.All(t => Parts(t).Length >= 2)
            && targets.Select(t => string.Join(".", Parts(t)[..^1])).Distinct().Count() == 1)
            return "Set " + Parts(targets[0])[^2];
        var names = targets.Select(Short).Distinct().ToList();
        var label = names.Count switch
        {
            1 => "Set " + names[0],
            2 => $"Set {names[0]}, {names[1]}",
            _ => $"Set {names[0]} and {names.Count - 1} more",
        };
        // Kept short: Studio shows it under the node.
        if (label.Length > 30 && names.Count == 2) label = $"Set {names[0]} and 1 more";
        if (label.Length > 30) label = label.Replace(names[0], Parts(names[0])[^1]);
        return label;
    }

    // A node kind as Studio's toolbox names it: forEach is "For Each", raiseException "Raise Exception".
    internal static string KindLabel(string kind) => kind.ToLowerInvariant() switch
    {
        "javascript" => "JavaScript",
        "sql" => "SQL",
        "foreach" => "For Each",
        "if" => "If",
        "switch" => "Switch",
        _ => System.Text.RegularExpressions.Regex.Replace(
            char.ToUpperInvariant(kind[0]) + kind[1..], "(?<=[a-z])(?=[A-Z])", " "),
    };

    // The action an execute node in the flow of `action` calls for a spec name (`Name` or `Module.Name`), and whether
    // it is a client action (an Execute Client Action node calls it). Used by the flow builder and by the repoint edit.
    (object callee, bool client) Callee(object action, string target)
    {
        // A screen or block action calls another action of the same screen or block by its name.
        var callee =
            (action as IObjectSignature)?.Parent is { } owner
            && Reflect.Get(owner, "ScreenActions") is System.Collections.IEnumerable siblings
            ? siblings.Cast<object>().FirstOrDefault(s => !ReferenceEquals(s, action) && Model.NameOf(s) == target)
                : null;
        var clientFlow =
            action.GetType().GetInterfaces()
                .Any(
                    i =>
                        i.Name is "IClientActionSignature" or "IScreenActionSignature"
                        || i.Name.Contains("ScreenAction"));
        if (callee is null)
            try { callee = Refs.Find(m, target, typeof(IObjectSignature)); }
            catch (ModelError)
            {
                // A (System) action the module does not reference yet (ListAppend, LogMessage, ...): see SystemActions.
                if (!SystemActions.TryImport(m, target, clientFlow, created, existing, problems, Warnings)) throw;
                callee = Refs.Find(m, target, typeof(IObjectSignature));
            }
        // A client flow calls the client action when a client and a server action share the name
        // (System's ListAppend, ListClear, ...): the server one is a request per call.
        if (!callee.GetType().GetInterfaces().Any(i => i.Name == "IClientActionSignature")
            && action.GetType().GetInterfaces()
                .Any(
                    i =>
                        i.Name is "IClientActionSignature" or "IScreenActionSignature"
                        || i.Name.Contains("ScreenAction"))
            && Refs.All(m).Select(r => r.element).FirstOrDefault(e => Model.NameOf(e) == Model.NameOf(callee)
                && e.GetType().GetInterfaces().Any(i => i.Name == "IClientActionSignature")) is { } clientTwin)
            callee = clientTwin;
        return (callee, callee.GetType().GetInterfaces().Any(i => i.Name == "IClientActionSignature"));
    }

    static void Connect(object from, string property, object to)
    {
        if (Reflect.Property(from, property, writable: true) is { } target && target.PropertyType.IsInstanceOfType(to))
        {
            target.SetValue(from, to);
            return;
        }
        // An assert node (test flows) is no public node type: link it as the public Target does, with a Sequence link.
        var link = property == "Target" ? from.GetType().Assembly.GetType("ServiceStudio.Model.Links+Sequence") : null;
        var ctor =
            link?.GetConstructors()
                .FirstOrDefault(
                    c =>
                        c.GetParameters() is [{ } p0, { } p1] && p0.ParameterType.IsInstanceOfType(from)
                        && p1.ParameterType.IsInstanceOfType(to))
            ?? throw new ModelError(
                $"{Model.NameOf(from) ?? from.GetType().Name} cannot go to {Model.NameOf(to) ?? to.GetType().Name}");
        ctor.Invoke([from, to]);
    }

    static bool IsAssert(object node) => node.GetType().FullName == "ServiceStudio.Model.TestNodes+Assert";

    // Bind by parameter name, never by position (skill §9).
    static void Arguments(object owner, JsonElement args)
    {
        var values = Reflect.Get(owner, "Arguments") as System.Collections.IEnumerable
            ?? throw new ModelError("node does not accept arguments");
        var list = values.Cast<object>().ToList();
        var given =
            args.EnumerateObject()
                .Select(
                    a =>
                        (a, arg: list.FirstOrDefault(
                            x => Reflect.Get(x, "Parameter") is { } p && Model.NameOf(p) == a.Name)
                      ?? throw new ModelError(NoParameter(owner, a.Name, list)))).ToList();
        // A list action's Condition or By is read per element of its list (ListLambdas): the list is set first.
        foreach (var (a, arg) in given.OrderBy(g => ListLambdas.IsLambda(g.arg)))
        {
            var value = a.Value.ValueKind switch
            {
                JsonValueKind.String => a.Value.GetString()!,
                JsonValueKind.Number => a.Value.GetRawText(), // a number is its own expression
                JsonValueKind.True => "True",
                JsonValueKind.False => "False",
                _ => throw new ModelError($"argument '{a.Name}' must be an expression string, a number or true/false"),
            };
            var text = ListLambdas.IsLambda(arg) ? ListLambdas.Rewrite(value, ListLambdas.ListText(list)) : value;
            // An argument that already holds this text keeps it: setting it again parses it again, and the model's
            // parser refuses some forms it holds (a list literal, `[ { Id: 1 } ]`), so an unchanged one would fail a
            // changed call. The same text in other spacing or keyword case (`1+2` held, `1 + 2` in the spec) is the
            // same text.
            if (SameExpression(Describe.Expr(arg, "Value"), text)) continue;
            Reflect.Call(arg, "SetValue", text);
        }
    }

    // An argument for an input the called action (or the triggered event, or the block) does not have: one line that
    // names the callee and its inputs, so an agent sees that the callee must get the input first (it is another
    // element).
    static string NoParameter(object owner, string name, List<object> arguments)
    {
        object? callee = null;
        try
        {
            callee = Reflect.Get(owner, "Action") ?? Reflect.Get(owner, "Event") ?? Reflect.Get(owner, "SourceBlock");
        }
        catch (Exception e) when (e is System.Reflection.TargetInvocationException or InvalidOperationException) { }   // no callee to name: the message below then lists no inputs
        var inputs =
            arguments.Select(x => Reflect.Get(x, "Parameter") is { } p ? Model.NameOf(p) : null).OfType<string>()
                .ToList();
        var what = callee is not null && Model.NameOf(callee) is { } c ? $"'{c}'" : "the called element";
        return $"no parameter '{name}': {what} has no input {name} ({(inputs.Count == 0 ? "it has no inputs" : "its inputs: " + string.Join(", ", inputs))}). "
            + "Add the input to that element first (a change of its own), or leave the argument out";
    }

    // Two expression texts that read the same: equal, or equal once spacing and keyword case are normalized (as review
    // compares them). A held text that is the same keeps its own form when a node is changed around it.
    internal static bool SameExpression(string? held, string? wanted) =>
        held is not null && wanted is not null
        && (held == wanted || Expressions.Canonical(held) is { } a && a == Expressions.Canonical(wanted));

    void Aggregate(object aggregate, JsonElement spec, string where)
    {
        var db = Reflect.Get(aggregate, "AsDatabaseAggregate") ?? throw new ModelError("not a database aggregate");
        if (QueryShapes.Problems(spec) is { Count: > 0 } shape) throw new ModelError(string.Join("; ", shape));
        Numbers(aggregate, spec, where);
        // Sources must exist before join endpoints and query expressions are bound.
        foreach (var source in spec.TryGetProperty("sources", out var ss) ? ss.EnumerateArray()
            : Enumerable.Empty<JsonElement>())
        {
            var name = source.GetString()!;
            // "JWT.Supplier" finds the entity of that module; the source is named Supplier, as Service Studio names it.
            references.Add(($"{where}.sources", () =>
                Reflect.Call(
                    db,
                    "CreateSource",
                    Refs.Find(m, name, typeof(OutSystems.Model.Logic.Aggregates.IDataSource)),
                    Refs.Unqualified(name))));
        }
        QueryAttributes(db, spec, where);
        foreach (var filter in spec.TryGetProperty("filters", out var fs) ? fs.EnumerateArray()
            : Enumerable.Empty<JsonElement>())
            Defer(aggregate, ($"{where}.filters", () => Reflect.Call(db, "CreateFilter", filter.GetString())));
        Sorts(db, spec, "sorts", "CreateSort", where);
        if (spec.TryGetProperty("fetch", out var fetch)) Fetch(aggregate, fetch.GetString(), where);
        if (spec.TryGetProperty("onAfterFetch", out var after)) AfterFetch(aggregate, after.GetString(), where);
        if (spec.TryGetProperty("maxRecords", out var max))
            Defer(aggregate, ($"{where}.maxRecords", () => Reflect.Call(aggregate, "SetMaxRecords", max.ToString())));
        // The model auto-names an aggregate from its source and filters (GetOrders -> GetOrdersByCustomerId), as
        // Service Studio does. Restore the spec's name before any later expression refers to it.
        aggregateNames[aggregate] = Model.NameOf(aggregate);
        Defer(aggregate, ($"{where}.name", () =>
        {
            var wanted = aggregateNames[aggregate];
            if (Model.NameOf(aggregate) != wanted)
                Reflect.Property(aggregate, "Name", writable: true)!.SetValue(aggregate, wanted);
        }
        ));
    }
}
