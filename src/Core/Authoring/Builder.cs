using System.Globalization;
using System.Text.Json;
using OmlCli.Core.Checks;
using OmlCli.Core.Inspection;
using OmlCli.Core.Reviews;
using OmlCli.Core.Specs;
using OmlCli.Core.Visuals;
using OmlCli.Shared;
using OutSystems.Model;
using OutSystems.Model.Enumerations;
using OutSystems.Model.UI.Mobile;

namespace OmlCli.Core.Authoring;

// Mandatory: null keeps the model default (mandatory, as in Service Studio); true or false sets it.
record VarSpec(string Name, string Type = "Text", bool? Mandatory = null, string? Default = null, string? Description = null);
record ActionSpec(string Name, List<VarSpec>? Inputs = null, List<VarSpec>? Outputs = null, List<VarSpec>? Locals = null,
    List<JsonElement>? Flow = null, bool? Public = null, bool Function = false, string? Description = null);
record ScreenSpec(string Name, string Flow = "MainFlow", JsonElement? Title = null,
    List<VarSpec>? Inputs = null, List<VarSpec>? Locals = null, List<JsonElement>? Aggregates = null,
    List<DataActionSpec>? DataActions = null, List<ActionSpec>? Actions = null, List<JsonElement>? Widgets = null,
    string? OnInitialize = null, string? OnReady = null, string? OnRender = null, string? OnDestroy = null,
    string? Layout = null, Dictionary<string, List<JsonElement>>? Placeholders = null, string? Template = null, string? Entity = null,
    AccessSpec? Access = null, List<JsonElement>? Preparation = null, string? StyleSheet = null, bool IsDefault = false,
    List<string>? RequiredScripts = null,
    List<EventSpec>? Events = null, string? OnParametersChanged = null, bool? Public = null, string? Description = null,
    Dictionary<string, string>? LayoutArgs = null);

/// Builds actions, flows, screens and widgets in the order the model needs (skill §9.2):
/// create everything -> wire references and types -> wire connectors -> widgets -> expressions and arguments.
partial class Builder(IESpace m, IModelServices services, List<string> created, List<string> existing, List<string> problems, ProductionRules rules)
{
    readonly Dictionary<object, string?> aggregateNames = new();
    readonly List<(string label, Action apply)> flows = new(), references = new(), targets = new(), widgets = new(), expressions = new(), picks = new();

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
            // problem of its deferred step, labelled edit[i]/<node>.<key>): the node is unchanged only because that value
            // failed, and the retry without the edit would drop the refusal (the apply then ends in a verify difference).
            // A problem of the edit itself (edit[i]: ...) is not one: the retry without the edit is what clears it.
            if (now.Count > 0 && now.All(w => !w.WasDeleted) && ReviewModel.Fingerprint(m, now) == before
                && !widgetMissing.Contains(index) && !problems.Any(p => p.StartsWith($"edit[{index}]/", StringComparison.Ordinal))) Unchanged.Add(index);
        }
    }

    readonly List<Action> flowChecks = new();
    readonly List<(int index, string before, Func<List<IObjectSignature>> made)> replacements = new();
    // The edits (by index) whose replaceWidgets or replaceNode built the same widgets or node the module had. Apply builds again without them
    // (SkipEdits), so the module keeps its widgets and their keys: a review, a merge and a publish then see no change.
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
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KeyNotFoundException or JsonException or FormatException or OverflowException or System.Reflection.TargetInvocationException)
        {
            problems.Add($"{label}: {(e.InnerException ?? e).Message}");
        }
        // Any other model failure (an internal Service Studio exception) is a problem too, never a crash without a report.
        catch (Exception e) when (e is not CliError)
        {
            problems.Add($"{label}: the model could not do this ({Innermost(e).GetType().Name}: {Innermost(e).Message}); do it in Service Studio");
        }
    }

    // References apply in the reference stage, or at once when that stage has already run (widgets).
    void Queue(string label, IESpace module, object target, string key, JsonElement value, bool referencesDone = false)
    {
        try
        {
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
        var taken = ProductionRules.ConsumedClash(created, requested) is { } consumed ? consumed : $"{NameClash.Taken(created, requested)}; the model would rename it {actual}";
        ((IObjectSignature)created).Delete();
        problems.Add($"{label}: {taken}");
        return false;
    }

    // Fresh for a step that cannot go on: the same message, as an error of the step.
    static void FreshOrThrow(object created, string requested, string what)
    {
        var actual = Model.NameOf(created);
        if (actual == requested) return;
        var taken = ProductionRules.ConsumedClash(created, requested) is { } consumed ? consumed : $"{NameClash.Taken(created, requested)}; the model would rename it {actual}";
        ((IObjectSignature)created).Delete();
        throw new ModelError($"{what} {requested}: {taken}");
    }

    // ---- actions ----

    public void Action(string kind, ActionSpec s) => Try($"{kind} {s.Name}", () => CreateAction(kind, s));

    void CreateAction(string kind, ActionSpec s)
    {
        var all = kind switch { "serverAction" => m.ServerActions.Cast<object>(), "serviceAction" => m.ServiceActions, _ => m.ClientActions };
        if (all.FirstOrDefault(a => Model.NameOf(a) == s.Name) is { } found) { ReuseAction(kind, found, s); existing.Add($"{kind} {s.Name}"); return; }
        object action = kind switch
        {
            "serverAction" => m.CreateServerAction(s.Name, services.NewKey()),
            "serviceAction" => m.CreateServiceAction(s.Name, services.NewKey()),
            _ => m.CreateClientAction(s.Name, services.NewKey()),
        };
        if (!Fresh(action, s.Name, $"{kind} {s.Name}")) return;
        if (s.Public is { } isPublic && Reflect.Property(action, "Public", writable: true) is { } pub) pub.SetValue(action, isPublic);
        if (s.Function && Reflect.Property(action, "Function", writable: true) is { } fn) fn.SetValue(action, true);
        Body(action, s, $"{kind} {s.Name}");
        created.Add($"{kind} {s.Name}");
    }

    void Body(object action, ActionSpec s, string label)
    {
        if (s.Description is not null && Reflect.Property(action, "Description", writable: true) is { } d) d.SetValue(action, s.Description);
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
                var what = factory switch { "CreateInputParameter" => "input", "CreateOutputParameter" => "output", _ => "local" };
                if (!Fresh(p, v.Name, $"{label}: {what} {v.Name}")) continue;
                Reflect.Property(p, "DataType", writable: true)!.SetValue(p, type);
                if (v.Mandatory is { } mandatory && Reflect.Property(p, "IsMandatory", writable: true) is { } mand) mand.SetValue(p, mandatory);
                if (v.Description is not null && Reflect.Property(p, "Description", writable: true) is { } desc) desc.SetValue(p, v.Description);
                if (v.Default is not null) Defer(p, ($"{where}.default", () => Reflect.Call(p, "SetDefaultValue", v.Default)));
            }
            catch (ModelError e) when (factory == "CreateOutputParameter" && e.Message.Contains("not implemented", StringComparison.OrdinalIgnoreCase))
            {
                // A screen or block action has no outputs in OutSystems; the model only throws NotImplementedException.
                problems.Add($"{where}: a screen action cannot have outputs. Put the result in a local variable of the screen, "
                    + "or move the logic to a client action (clientActions) or a client function (\"function\": true) that returns it, and call that.");
            }
            catch (ModelError e) { problems.Add($"{where}: {e.Message}"); }
        }
    }

    // ---- flows ----

    static readonly HashSet<string> FlowKeys = new(StringComparer.OrdinalIgnoreCase)
        { "kind", "name", "next", "true", "false", "cycle", "assign", "action", "args", "sources", "filters", "sorts", "maxRecords", "joins", "groupBy", "aggregates", "calculated", "groupFilters", "groupSorts", "groupCalculated", "fetch", "onAfterFetch", "timeout", "cacheInMinutes", "screen", "dataSource", "cases", "otherwise", "sql", "params", "outputs", "inputs", "attributeSelection" };

    static Type NodeType(string kind) =>
        Reflect.Types(typeof(OutSystems.Model.Logic.Nodes.IActionNode).Assembly).FirstOrDefault(t =>
            t.IsInterface && t.Namespace == "OutSystems.Model.Logic.Nodes"
            && t.Name.Equals($"I{kind}Node", StringComparison.OrdinalIgnoreCase))
        ?? throw new ModelError($"unknown node kind '{kind}' (see 'oml spec model-types \"OutSystems.Model.Logic.Nodes.I*Node\"'){SpecHelp.Hint(kind, NodeKinds())}");

    static IEnumerable<string> NodeKinds() => Reflect.Types(typeof(OutSystems.Model.Logic.Nodes.IActionNode).Assembly)
        .Where(t => t.IsInterface && t.Namespace == "OutSystems.Model.Logic.Nodes" && t.Name.StartsWith('I') && t.Name.EndsWith("Node", StringComparison.Ordinal))
        .Select(t => char.ToLowerInvariant(t.Name[1]) + t.Name[2..^4]).Where(k => k.Length > 0).Append("triggerEvent").Distinct();

    // A node of this action by its path (ForEach[1], or Action/ForEach[1]): how a node without a name of its own is linked.
    internal static object? NodeAtPath(object action, string path)
    {
        if (!path.Contains('[')) return null;
        try
        {
            var owner = Model.NameOf(action);
            var inner = owner is not null && path.StartsWith(owner + "/", StringComparison.Ordinal) ? path[(owner.Length + 1)..] : path;
            if (inner.Contains(':') && inner.Contains('/')) inner = inner[(inner.IndexOf('/') + 1)..];
            return action is IObjectSignature owned && ElementPaths.Resolve(owned, inner) is OutSystems.Model.Logic.Nodes.IActionNode node
                && ((System.Collections.IEnumerable)Reflect.Get(action, "Nodes")!).Cast<object>().Contains(node) ? node : null;
        }
        catch (ModelError) { return null; }
    }

    // The label a developer gives an Assign, from its targets as written: "Set Total" for one, "Set Total, Count" for two,
    // "Set Total and 2 more" beyond; a target loses long prefixes (GetOrders.List.Current.Order.Total is Order.Total), and
    // targets that are all fields of one record are that record (Rec.Name and Rec.Code: Set Rec). Null when the Assign has no targets.
    internal static string? AssignLabel(JsonElement node)
    {
        if (!node.TryGetProperty("assign", out var assign) || assign.ValueKind != JsonValueKind.Object) return null;
        var targets = assign.EnumerateObject().Select(p => System.Text.RegularExpressions.Regex.Replace(p.Name.Trim(), @"\[[^\]]*\]", "")).Where(t => t.Length > 0).ToList();
        if (targets.Count == 0) return null;
        static string[] Parts(string t) => t.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        static string Short(string t) => Parts(t) is { Length: > 2 } p ? string.Join(".", p[^2..]) : string.Join(".", Parts(t));
        if (targets.Count > 1 && targets.All(t => Parts(t).Length >= 2) && targets.Select(t => string.Join(".", Parts(t)[..^1])).Distinct().Count() == 1)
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
        _ => System.Text.RegularExpressions.Regex.Replace(char.ToUpperInvariant(kind[0]) + kind[1..], "(?<=[a-z])(?=[A-Z])", " "),
    };

    void Flow(object action, List<JsonElement> spec, string label, object? after = null, string connector = "Target", object? successor = null, bool connectEntry = true)
    {
        var nodes = ((System.Collections.IEnumerable)Reflect.Get(action, "Nodes")!).Cast<object>().ToList();
        var exceptionAction = action is OutSystems.Model.UI.IOnExceptionAction;
        var start = exceptionAction ? null : nodes.OfType<OutSystems.Model.Logic.Nodes.IStartNode>().FirstOrDefault()
                    ?? NewNode(action, typeof(OutSystems.Model.Logic.Nodes.IStartNode), "Start");
        var named = nodes.Where(n => Model.NameOf(n) is not null).GroupBy(n => Model.NameOf(n)!).ToList();
        // "End" is worked out by End() below (which End the inserted flow reaches), never taken from a label.
        var byName = named.Where(g => g.Count() == 1 && !(g.Key == "End" && g.Single() is OutSystems.Model.Logic.Nodes.IEndNode)).ToDictionary(g => g.Key, g => g.Single());
        var ambiguous = named.Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        if (start is not null) byName.TryAdd("Start", start);
        // The model stores no name on an End node: after a save a flow with a handler has several Ends, all "End".
        // "End" means the End reached from where this flow is inserted: the main path's, or the handler's in a handler.
        // Worked out now, while the connectors around the insertion are still in place.
        var ends = nodes.OfType<OutSystems.Model.Logic.Nodes.IEndNode>().ToList();
        var nearestEnd = ends.Count > 0 && action is IObjectSignature flowOwner && (after ?? start) is { } origin ? NearestEnd(flowOwner, origin) : null;
        object End()
        {
            if (byName.TryGetValue("End", out var e)) return e;
            return byName["End"] = nearestEnd ?? MainEnd()
                   ?? NewNode(action, typeof(OutSystems.Model.Logic.Nodes.IEndNode), "End");
        }
        // No End is reached from where the flow goes in (the main path ends in a navigate or a raise): an End that a
        // handler reaches is the handler's, and a handler's path cannot cross the main path, so that one is not reused.
        object? MainEnd()
        {
            if (action is not IObjectSignature owner) return ends.FirstOrDefault();
            var handlers = nodes.OfType<OutSystems.Model.Logic.Nodes.IExceptionHandlerNode>().Select(h => NearestEnd(owner, h)).OfType<object>().ToHashSet(ReferenceEqualityComparer.Instance);
            return ends.FirstOrDefault(x => !handlers.Contains(x));
        }

        var built = new List<(JsonElement spec, object node, string name, string kind)>();
        var calls = new HashSet<string>();   // names byName holds for calls the spec did not name
        foreach (var original in spec)
        {
            var n = original;
            var kind = n.GetProperty("kind").GetString()!;
            // A node the spec gives no name gets the label a developer would see: an Assign a short one as developers
            // write it ("Set Total"), another kind its name in Studio's toolbox ("If", "For Each"), a call its action's
            // name. A label is not a name: such nodes are not kept by name, so two of them in one flow do not clash, and
            // they are linked by their Kind[index] paths. An End or Start without a name keeps today's meaning.
            var hasName = n.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String;
            var unnamed = !hasName && !kind.Equals("end", StringComparison.OrdinalIgnoreCase) && !kind.Equals("start", StringComparison.OrdinalIgnoreCase);
            var autoLabel = !unnamed ? null : kind.Equals("assign", StringComparison.OrdinalIgnoreCase) ? AssignLabel(n) ?? KindLabel(kind) : KindLabel(kind);
            var name = hasName ? nm.GetString()! : autoLabel ?? kind;
            var where = $"{label}/{name}";
            try
            {
                if (kind.Equals("sendEmail", StringComparison.OrdinalIgnoreCase) && !WebUi.IsTraditional(m))
                    (n, kind) = (ReactiveSendEmail(action, n), "execute");
                object? callee = null;
                Type type;
                if (kind.Equals("execute", StringComparison.OrdinalIgnoreCase))
                {
                    var target = n.GetProperty("action").GetString()!;
                    var (found, client) = Callee(action, target);
                    callee = found;
                    type = client ? typeof(OutSystems.Model.Logic.Nodes.IExecuteClientActionNode) : typeof(OutSystems.Model.Logic.Nodes.IExecuteServerActionNode);
                    if (!n.TryGetProperty("name", out _)) name = Model.NameOf(callee) ?? target;
                }
                else type = kind.Equals("triggerEvent", StringComparison.OrdinalIgnoreCase) ? typeof(OutSystems.Model.Logic.Nodes.ITriggerNode)
                    : kind.Equals("assert", StringComparison.OrdinalIgnoreCase) ? AssertNode : NodeType(kind);

                if (type == typeof(OutSystems.Model.Logic.Nodes.ITriggerNode)) TriggerBlock(action);
                if (!unnamed && (byName.ContainsKey(name) || ambiguous.Contains(name))
                    && !(name == "End" && type == typeof(OutSystems.Model.Logic.Nodes.IEndNode)))
                    throw new ModelError($"node name '{name}' already exists in this flow{(byName.GetValueOrDefault(name) is IObjectSignature held ? ": " + NameClash.Describe(held) : "")}");
                // An "End" node reuses the action's existing End, which bare flows and implicit ends also use.
                var node = name == "End" && type == typeof(OutSystems.Model.Logic.Nodes.IEndNode)
                    ? End() : NewNode(action, type, unnamed && callee is null && !kind.Equals("assign", StringComparison.OrdinalIgnoreCase) ? name.Replace(" ", "") : name);
                if (Reflect.Property(node, "Label", writable: true) is { } labelProperty) labelProperty.SetValue(node, name);
                if (!unnamed && (Reflect.Property(node, "Name", true) is not null || Reflect.Property(node, "Label", true) is not null)
                    && !ReferenceEquals(node, byName.GetValueOrDefault(name)) && !Fresh(node, name, where)) continue;
                if (!unnamed) byName[name] = node;
                else if (callee is not null)
                {
                    // A call without a name is still linked by its action's name (the model may number a second one); the
                    // same name twice is ambiguous.
                    name = Model.NameOf(node) ?? name;
                    if (!byName.ContainsKey(name) && !ambiguous.Contains(name)) { byName[name] = node; calls.Add(name); }
                    else if (calls.Contains(name)) { byName.Remove(name); ambiguous.Add(name); }
                }
                built.Add((n, node, name, kind.ToLowerInvariant()));
                if (kind.Equals("javaScript", StringComparison.OrdinalIgnoreCase))
                {
                    List<VarSpec>? Vars(string key) => n.TryGetProperty(key, out var v)
                        ? JsonSerializer.Deserialize<List<VarSpec>>(v.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) : null;
                    Variables(node, "CreateInputParameter", Vars("inputs"), where);
                    Variables(node, "CreateOutputParameter", Vars("outputs"), where);
                }

                if (callee is not null)
                {
                    Reflect.Property(node, "Action", writable: true)!.SetValue(node, callee);
                    if (n.TryGetProperty("args", out var args))
                        Defer(node, ($"{where}.args", () => Arguments(node, args)));
                }
                else if (n.TryGetProperty("args", out var nodeArgs))
                    Defer(node, ($"{where}.args", () => Arguments(node, nodeArgs)));
                if (n.TryGetProperty("assign", out var assign))
                    Defer(node, ($"{where}.assign", () =>
                    {
                        foreach (var a in assign.EnumerateObject())
                        {
                            var assignment = Reflect.Call(node, "CreateAssignment")!;
                            Reflect.Call(assignment, "SetVariable", a.Name);
                            Reflect.Call(assignment, "SetValue", a.Value.GetString());
                        }
                    }
                    ));
                if (kind.Equals("aggregate", StringComparison.OrdinalIgnoreCase)) Aggregate(node, n, where);
                if (kind.Equals("sql", StringComparison.OrdinalIgnoreCase)) Sql(node, n, where);
                QueryNode(action, node, n, kind, where);
                if (node is OutSystems.Model.Logic.Nodes.ITriggerNode) TriggerEvent(action, node, n);
                var ajax = node is OutSystems.Model.Logic.Nodes.IAjaxRefreshNode;
                if (ajax)
                {
                    var widgetName = n.TryGetProperty("widget", out var wn) && wn.ValueKind == JsonValueKind.String ? wn.GetString()!
                        : throw new ModelError("ajaxRefresh requires widget: the name of a widget or block instance of this screen to refresh");
                    Defer(node, ($"{where}.widget", () => AjaxTarget(node, widgetName)));
                }
                foreach (var p in n.EnumerateObject().Where(p => !FlowKeys.Contains(p.Name) && !(node is OutSystems.Model.Logic.Nodes.ITriggerNode && p.Name == "event") && !(ajax && p.Name == "widget")))
                    Queue(where, m, node, p.Name, p.Value);
                CheckLogicNode(action, node, n, kind, where);
            }
            catch (Exception e) when (e is ModelError or KeyNotFoundException)
            {
                problems.Add($"{where}: {e.Message}");
            }
        }

        // A comment annotates the node that follows it in the list (as a code comment does the line below it): the layout
        // puts a new comment left of that node, on its row.
        for (var i = 0; i < built.Count; i++)
            if (built[i].kind == "comment" && built.Skip(i + 1).FirstOrDefault(b => b.kind != "comment") is { node: { } next })
                FlowLayout.Annotate(built[i].node, next);

        // Connectors: Target reads back null (skill §6.4), so wire every one explicitly.
        if (connectEntry && start is not null) targets.Add(($"{label}.flow", () =>
        {
            var entry = built.TakeWhile(b => b.kind != "exceptionhandler").FirstOrDefault(b => b.kind != "comment").node;
            Connect(after ?? start, connector, entry ?? successor ?? End());
        }
            ));
        var handlerEnds = new Dictionary<int, object>();
        var region = -1;
        for (var index = 0; index < built.Count; index++)
        {
            var i = index;
            if (built[i].kind == "exceptionhandler") region++;
            var handlerRegion = region;
            object Finish(bool explicitEnd = false)
            {
                // Inserted into a flow (insertNodes, replaceSpan): an explicit End gets its own End node (Fable's ruling,
                // held-out 6). The End reached from the insertion may also end a loop or the path around it, and one End
                // reached from inside and outside a For Each is "Ambiguous paths to End". A new whole flow shares its End.
                if (handlerRegion < 0) return explicitEnd ? (after is not null ? NewNode(action, typeof(OutSystems.Model.Logic.Nodes.IEndNode), "End") : End()) : successor ?? End();
                if (!handlerEnds.TryGetValue(handlerRegion, out var end))
                    handlerEnds[handlerRegion] = end = NewNode(action, typeof(OutSystems.Model.Logic.Nodes.IEndNode), "HandlerEnd");
                return end;
            }
            targets.Add(($"{label}/{built[i].name}.flow", () =>
            {
                var (n, node, name, kind) = built[i];
                if (kind is "end" or "raiseexception" or "raise" or "destination" or "download" or "comment") return;
                string? Named(string key) => n.TryGetProperty(key, out var v) ? v.GetString() : null;
                object Resolve(string? target) => target is null ? (built.Skip(i + 1).SkipWhile(b => b.kind == "comment").FirstOrDefault() is var following
                        && following.node is not null && following.kind != "exceptionhandler" ? following.node : Finish())
                    : target == "End" ? Finish(explicitEnd: true)
                    : ambiguous.Contains(target) ? throw new ModelError($"ambiguous node target '{target}'")
                    : byName.TryGetValue(target, out var t) ? t is OutSystems.Model.Logic.Nodes.IExceptionHandlerNode or OutSystems.Model.Logic.Nodes.ICommentNode
                        ? throw new ModelError($"{name}: cannot connect to an exception handler or comment") : t
                    : SpecIndexed(target) ?? NodeAtPath(action, target) ?? throw new ModelError($"{name}: no node named '{target}'{(target.Contains('[') ? "" : " (a node without a name of its own is linked by its path, as describe prints it: ForEach[1])")}");
                // Kind[n] among the nodes this flow list builds, counted in the order the spec lists them, when the flow
                // has no other node of that kind: the model's own child order changes from one load to the next, so two
                // unnamed nodes of one kind (ForEach[0], ForEach[1]) could swap and a cycle reach the wrong loop.
                object? SpecIndexed(string target)
                {
                    var match = System.Text.RegularExpressions.Regex.Match(target, @"^(\w+)\[(\d+)\]$");
                    if (!match.Success) return null;
                    bool Same(object o) => string.Equals(ElementPaths.Kind(o), match.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
                    var ours = built.Select(b => b.node).Where(o => o is not null && Same(o)).ToList();
                    var all = ElementPaths.Children((IObjectSignature)action).Count(c => Same(c));
                    var index = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                    return ours.Count == all && index < ours.Count ? ours[index] : null;
                }
                if (kind == "switch")
                {
                    SwitchTargets(node, n, Resolve);
                    return;
                }
                if (Reflect.Property(node, "TrueTarget") is not null)
                {
                    var whenTrue = Resolve(Named("true") ?? throw new ModelError($"{name}: 'true' target required"));
                    var whenFalse = Resolve(Named("false") ?? throw new ModelError($"{name}: 'false' target required"));
                    // Both branches end the flow (`if X: return` as the last statement): an If cannot take both to one
                    // node, so the true branch gets an End of its own.
                    if (ReferenceEquals(whenTrue, whenFalse) && whenTrue is OutSystems.Model.Logic.Nodes.IEndNode)
                        whenTrue = NewNode(action, typeof(OutSystems.Model.Logic.Nodes.IEndNode), "End");
                    Connect(node, "TrueTarget", whenTrue);
                    Connect(node, "FalseTarget", whenFalse);
                    return;
                }
                if (Reflect.Property(node, "CycleTarget") is not null)
                    Connect(node, "CycleTarget", Resolve(Named("cycle") ?? throw new ModelError($"{name}: 'cycle' target required")));
                if (Reflect.Property(node, "Target") is not null || IsAssert(node)) Connect(node, "Target", Resolve(Named("next")));
            }
            ));
        }
    }

    // The action an execute node in the flow of `action` calls for a spec name (`Name` or `Module.Name`), and whether it
    // is a client action (an Execute Client Action node calls it). Used by the flow builder and by the repoint edit.
    (object callee, bool client) Callee(object action, string target)
    {
        // A screen or block action calls another action of the same screen or block by its name.
        var callee = (action as IObjectSignature)?.Parent is { } owner && Reflect.Get(owner, "ScreenActions") is System.Collections.IEnumerable siblings
            ? siblings.Cast<object>().FirstOrDefault(s => !ReferenceEquals(s, action) && Model.NameOf(s) == target) : null;
        var clientFlow = action.GetType().GetInterfaces().Any(i => i.Name is "IClientActionSignature" or "IScreenActionSignature" || i.Name.Contains("ScreenAction"));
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
            && action.GetType().GetInterfaces().Any(i => i.Name is "IClientActionSignature" or "IScreenActionSignature" || i.Name.Contains("ScreenAction"))
            && Refs.All(m).Select(r => r.element).FirstOrDefault(e => Model.NameOf(e) == Model.NameOf(callee)
                && e.GetType().GetInterfaces().Any(i => i.Name == "IClientActionSignature")) is { } clientTwin)
            callee = clientTwin;
        return (callee, callee.GetType().GetInterfaces().Any(i => i.Name == "IClientActionSignature"));
    }

    static void Connect(object from, string property, object to)
    {
        if (Reflect.Property(from, property, writable: true) is { } target && target.PropertyType.IsInstanceOfType(to)) { target.SetValue(from, to); return; }
        // An assert node (test flows) is no public node type: link it as the public Target does, with a Sequence link.
        var link = property == "Target" ? from.GetType().Assembly.GetType("ServiceStudio.Model.Links+Sequence") : null;
        var ctor = link?.GetConstructors().FirstOrDefault(c => c.GetParameters() is [{ } p0, { } p1] && p0.ParameterType.IsInstanceOfType(from) && p1.ParameterType.IsInstanceOfType(to))
            ?? throw new ModelError($"{Model.NameOf(from) ?? from.GetType().Name} cannot go to {Model.NameOf(to) ?? to.GetType().Name}");
        ctor.Invoke([from, to]);
    }

    static bool IsAssert(object node) => node.GetType().FullName == "ServiceStudio.Model.TestNodes+Assert";

    // Bind by parameter name, never by position (skill §9).
    static void Arguments(object owner, JsonElement args)
    {
        var values = Reflect.Get(owner, "Arguments") as System.Collections.IEnumerable
            ?? throw new ModelError("node does not accept arguments");
        var list = values.Cast<object>().ToList();
        var given = args.EnumerateObject().Select(a => (a, arg: list.FirstOrDefault(x => Reflect.Get(x, "Parameter") is { } p && Model.NameOf(p) == a.Name)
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
            // An argument that already holds this text keeps it: setting it again parses it again, and the model's parser
            // refuses some forms it holds (a list literal, `[ { Id: 1 } ]`), so an unchanged one would fail a changed call.
            // The same text in other spacing or keyword case (`1+2` held, `1 + 2` in the spec) is the same text.
            if (SameExpression(Describe.Expr(arg, "Value"), text)) continue;
            Reflect.Call(arg, "SetValue", text);
        }
    }

    // An argument for an input the called action (or the triggered event, or the block) does not have: one line that names
    // the callee and its inputs, so an agent sees that the callee must get the input first (it is another element).
    static string NoParameter(object owner, string name, List<object> arguments)
    {
        object? callee = null;
        try { callee = Reflect.Get(owner, "Action") ?? Reflect.Get(owner, "Event") ?? Reflect.Get(owner, "SourceBlock"); }
        catch (Exception e) when (e is System.Reflection.TargetInvocationException or InvalidOperationException) { }
        var inputs = arguments.Select(x => Reflect.Get(x, "Parameter") is { } p ? Model.NameOf(p) : null).OfType<string>().ToList();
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
        foreach (var source in spec.TryGetProperty("sources", out var ss) ? ss.EnumerateArray() : Enumerable.Empty<JsonElement>())
        {
            var name = source.GetString()!;
            // "JWT.Supplier" finds the entity of that module; the source is named Supplier, as Service Studio names it.
            references.Add(($"{where}.sources", () =>
                Reflect.Call(db, "CreateSource", Refs.Find(m, name, typeof(OutSystems.Model.Logic.Aggregates.IDataSource)), Refs.Unqualified(name))));
        }
        QueryAttributes(db, spec, where);
        foreach (var filter in spec.TryGetProperty("filters", out var fs) ? fs.EnumerateArray() : Enumerable.Empty<JsonElement>())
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
            if (Model.NameOf(aggregate) != wanted) Reflect.Property(aggregate, "Name", writable: true)!.SetValue(aggregate, wanted);
        }
        ));
    }

    // ---- screens and blocks ----

    public void Screen(ScreenSpec s, bool block) => Try($"{(block ? "block" : "screen")} {s.Name}", () => CreateScreen(s, block));

    void CreateScreen(ScreenSpec s, bool block)
    {
        // A screen or block with a referenced one's name would shadow it, not change it: refuse with the same message.
        foreach (var reference in m.References)
            if (ModuleReferences.Elements(reference).FirstOrDefault(e => (e is OutSystems.Model.UI.IScreenSignature || Inspect.IsBlock(e))
                    && string.Equals(Model.NameOf(e), s.Name, StringComparison.OrdinalIgnoreCase)) is { } held)
                throw ProductionRules.Consumed(held);
        if (WebUi.IsTraditional(m)) { CreateWebScreen(s, block); return; }
        if (s.Preparation is not null) throw new ModelError("preparation requires a Traditional Web module; use aggregates or lifecycle actions for Reactive/Mobile");
        var label = $"{(block ? "block" : "screen")} {s.Name}";
        s = s with { Flow = FlowFor(Flows(m, web: false), s.Name, n => IsScreenOrBlock(n, block), s.Flow, "MainFlow", label) };
        var flow = m.MobileFlows.FirstOrDefault(f => f.Name == s.Flow) ?? NewMobileFlow(s.Flow);
        if (flow.Nodes.FirstOrDefault(n => Model.NameOf(n) == s.Name) is { } found) { ReuseScreen(found, s, block, label); existing.Add(label); return; }
        object screen = block ? flow.CreateBlock(s.Name, services.NewKey()) : flow.CreateScreen(s.Name, services.NewKey());
        if (!Fresh(screen, s.Name, label)) return;
        created.Add(label);
        if (s.Public is { } isPublic) Set(screen, "Public", isPublic);
        // A themed screen factory may seed a layout; explicit content replaces that starter tree.
        if (s.Layout is not null || s.Widgets is not null)
            foreach (var seeded in Elements(Reflect.Get(screen, "Widgets")).OfType<IObjectSignature>().ToList()) seeded.Delete();

        ScreenParts(screen, s, label);
    }

    // The UI flow to use for a screen, block or email the spec names. Listed again without "flow" (the default flow), an
    // element that lives in another UI flow is changed there: creating it in the default flow made a second element with
    // the same name (and a new flow when there was none). With another flow named, a copy is refused.
    static string FlowFor(IEnumerable<(string Name, IEnumerable<object> Nodes)> flows, string name, Func<object, bool> isKind,
        string wanted, string defaultFlow, string label)
    {
        var all = flows.ToList();
        if (all.Any(f => f.Name == wanted && f.Nodes.Any(n => Model.NameOf(n) == name))) return wanted;
        var other = all.Where(f => f.Name != wanted && f.Nodes.Any(n => Model.NameOf(n) == name && isKind(n))).Select(f => f.Name).ToList();
        if (other.Count == 0) return wanted;
        if (other.Count == 1 && wanted == defaultFlow) return other[0];
        throw new ModelError($"{label} already exists in UI flow {string.Join(", ", other)}. Set \"flow\": \"{other[0]}\" to change it; "
            + $"another {label.Split(' ')[0]} named {name} in {wanted} would be a copy.");
    }

    // Every element of each UI flow: its nodes (screens, blocks) and its other children (emails are not nodes).
    static IEnumerable<(string, IEnumerable<object>)> Flows(IESpace m, bool web) => web
        ? m.WebFlows.Select(f => (f.Name, f.Nodes.Cast<object>().Concat(ElementPaths.Children(f)).Distinct(ReferenceEqualityComparer.Instance)))
        : m.MobileFlows.Select(f => (f.Name, f.Nodes.Cast<object>().Concat(ElementPaths.Children(f)).Distinct(ReferenceEqualityComparer.Instance)));

    static bool IsScreenOrBlock(object n, bool block) => block ? Inspect.IsBlock(n) : n is OutSystems.Model.UI.IScreenSignature;

    // The model silently renames a flow whose name is taken, for example by a referenced module's MainFlow.
    IMobileFlow NewMobileFlow(string name)
    {
        var flow = m.CreateMobileFlow(name, services.NewKey());
        if (flow.Name != name)
        {
            var given = flow.Name;
            var holder = NameClash.Holder(flow, name) ?? "an element oml cannot see, for example a flow of a referenced module";
            flow.Delete();
            throw new ModelError($"UI flow name '{name}' is taken by {holder}; the model would name it {given}. Set \"flow\" to a free name.");
        }
        created.Add($"flow {name}");
        return flow;
    }

    void ScreenParts(object screen, ScreenSpec s, string label)
    {
        OmlCli.Core.Specs.Content.RequireScripts(m, screen, s.RequiredScripts);
        if (s.StyleSheet is not null) Queue(label, m, screen, "StyleSheet", JsonSerializer.SerializeToElement(s.StyleSheet));
        if (s.Description is not null && Reflect.Property(screen, "Description", writable: true) is { } description) description.SetValue(screen, s.Description);
        // Reactive and Mobile start at the module's DefaultScreen; Traditional Web starts at the default Entry of a UI flow,
        // and its compiler stops ("Invalid compiler output. Condition is false") when DefaultScreen is set.
        if (s.IsDefault) references.Add(($"{label}.isDefault", () => { if (WebUi.IsTraditional(m)) DefaultEntry(screen, label); else Set(m, "DefaultScreen", screen); }));
        if (s.Access is { } access) references.Add(($"{label}.access", () => SetAccess(screen, access)));
        if (WebUi.IsTraditional(m)) { WebScreenParts(screen, s, label); return; }
        if (s.Title is { ValueKind: JsonValueKind.String } title)
            Defer(screen, ($"{label}.title", () => Reflect.Call(screen, "SetTitle", title.GetString())));
        Variables(screen, "CreateInputParameter", s.Inputs, label);
        Variables(screen, "CreateLocalVariable", s.Locals, label);
        BlockEvents(screen, s.Events, label);

        foreach (var a in s.Aggregates ?? new())
        {
            var name = a.GetProperty("name").GetString()!;
            try
            {
                var aggregate = Reflect.Call(screen, "CreateScreenAggregate", false, name, services.NewKey())!;
                if (!Fresh(aggregate, name, label)) continue;
                Aggregate(aggregate, a, $"{label}/{name}");
                foreach (var p in a.EnumerateObject().Where(p => !QueryKeys.Contains(p.Name)))
                    Queue($"{label}/{name}", m, aggregate, p.Name, p.Value);
            }
            catch (ModelError e) { problems.Add($"{label}/{name}: {e.Message}"); }
        }

        foreach (var d in s.DataActions ?? new())
        {
            var action = Reflect.Call(screen, "CreateDataAction", d.Name, services.NewKey())!;
            if (!Fresh(action, d.Name, label)) continue;
            // The factory seeds an Out1 output (skill §8.1); the spec's outputs replace it.
            foreach (var seeded in ((System.Collections.IEnumerable)Reflect.Get(action, "OutputParameters")!).Cast<IObjectSignature>().ToList())
                seeded.Delete();
            Body(action, d, $"{label}/{d.Name}");
            if (d.Fetch is not null) Fetch(action, d.Fetch, $"{label}/{d.Name}");
            if (d.Timeout is { } timeout) Set(action, "ServerRequestTimeout", timeout);
            if (d.OnAfterFetch is not null) AfterFetch(action, d.OnAfterFetch, $"{label}/{d.Name}");
        }

        var screenActions = Elements(Reflect.Get(screen, "ScreenActions")).ToDictionary(a => Model.NameOf(a)!, a => a);
        foreach (var a in s.Actions ?? new())
        {
            var action = Reflect.Call(screen, "CreateScreenAction", a.Name, services.NewKey())!;
            if (!Fresh(action, a.Name, label)) continue;
            screenActions[a.Name] = action;
            Body(action, a, $"{label}/{a.Name}");
        }

        foreach (var (evt, handler) in new[] { ("OnInitialize", s.OnInitialize), ("OnReady", s.OnReady), ("OnRender", s.OnRender), ("OnDestroy", s.OnDestroy), ("OnParametersChanged", s.OnParametersChanged) })
            if (handler is not null)
                references.Add(($"{label}.{evt}", () =>
                {
                    if (evt == "OnParametersChanged" && !Inspect.IsBlock(screen)) throw new ModelError("onParametersChanged is only for blocks");
                    var lifecycle = Reflect.Get(screen, evt) ?? throw new ModelError($"no {evt} on this build");
                    var target = screenActions.GetValueOrDefault(handler) ?? throw new ModelError($"no screen action '{handler}'");
                    Reflect.Property(lifecycle, "Destination", writable: true)!.SetValue(lifecycle, target);
                }
                ));

        widgets.Add(($"{label}.widgets", () =>
        {
            if (s.Layout is null)
            {
                if (s.Placeholders is { Count: > 0 } || s.Title is { ValueKind: JsonValueKind.Array })
                    throw new ModelError("placeholder content requires a layout block");
                foreach (var w in s.Widgets ?? new()) Widget(screen, w, label, screenActions);
                return;
            }
            var content = new Dictionary<string, List<JsonElement>>(s.Placeholders ?? new(), StringComparer.OrdinalIgnoreCase);
            if (s.Widgets is not null) content.TryAdd("MainContent", s.Widgets);
            if (s.Title is { ValueKind: JsonValueKind.Array } items) content.TryAdd("Title", items.EnumerateArray().ToList());
            // layoutArgs: the layout block's inputs (expressions), as args on any block instance.
            var instance = new Dictionary<string, object?> { ["type"] = "BlockInstance", ["sourceBlock"] = s.Layout, ["placeholders"] = content };
            if (s.LayoutArgs is { Count: > 0 }) instance["args"] = s.LayoutArgs;
            Widget(screen, JsonSerializer.SerializeToElement(instance), label, screenActions);
        }
        ));
    }

    static object? Descriptor(string type) => ServiceStudio.PluginAPI.PluginProvider.Implementations.FirstOrDefault(d =>
        d.GetType().Name.Equals(type + "Descriptor", StringComparison.OrdinalIgnoreCase)
        && d.GetType().Assembly == typeof(ServiceStudio.Plugin.NRWidgets.IExpression).Assembly);

    // A new widget's Margin Left is "Adaptive": the app then adds ThemeGrid_MarginGutter (a 20 px left margin) to each inline
    // widget after another, which breaks gap-based layouts. No margin unless the spec sets marginLeft.
    static void NoMarginLeft(object widget, JsonElement? w)
    {
        if (w is { } spec && spec.TryGetProperty("marginLeft", out _)) return;
        if (Reflect.Property(widget, "MarginLeft", writable: true) is { PropertyType: var marginType } margin && marginType == typeof(string) && margin.GetValue(widget) as string == "Adaptive")
            try { margin.SetValue(widget, null); } catch (System.Reflection.TargetInvocationException) { }
    }

    static Type? BuiltinWidget(string type) =>
        Reflect.Types(typeof(OutSystems.Model.UI.Mobile.Widgets.IIfWidget).Assembly).FirstOrDefault(t =>
            t.IsInterface && t.Namespace == "OutSystems.Model.UI.Mobile.Widgets"
            && (t.Name.Equals($"I{type}Widget", StringComparison.OrdinalIgnoreCase)
                || t.Name.Equals($"IMobile{type}Widget", StringComparison.OrdinalIgnoreCase)));

    object? Widget(object parent, JsonElement w, string label, Dictionary<string, object> screenActions)
    {
        if (WebUi.IsTraditional(m)) return WebWidget(parent, w, label, screenActions);
        var type = w.GetProperty("type").GetString()!;
        var name = w.TryGetProperty("name", out var nm) ? nm.GetString() : null;
        var where = $"{label}/{name ?? type}";
        object widget;
        try
        {
            // Built-in widgets (If, Text, BlockInstance) come from the typed factory; Reactive plugin widgets from
            // their descriptor (skill §11.2), whose factory takes no name or key.
            if (BuiltinWidget(type) is { } builtin)
                widget = Reflect.CallGeneric(parent, "CreateWidget", builtin, name, services.NewKey())!;
            else
            {
                var descriptor = Descriptor(type) ?? throw new ModelError($"unknown widget type '{type}' (see 'oml spec widget-types')");
                widget = Reflect.Call(parent, "CreateWidget", descriptor)!;
                if (name is not null) Reflect.Property(widget, "Name", writable: true)!.SetValue(widget, name);
                // Like Service Studio's toolbox, a descriptor seeds default content (a Link gets a Text "link").
                // When the spec gives children, they replace that content instead of rendering after it.
                if (w.TryGetProperty("children", out var given) && given.ValueKind == JsonValueKind.Array)
                    foreach (var seeded in Elements(Reflect.Get(Content(widget), "Widgets")).OfType<IObjectSignature>().ToList())
                        seeded.Delete();
            }
        }
        catch (ModelError e) { problems.Add($"{where}: {e.Message}"); return null; }

        if (name is not null && !Fresh(widget, name, where)) return null;
        ReactiveChecks(type, w, where);
        NoMarginLeft(widget, w);
        if (w.TryGetProperty("args", out var args))
            Defer(widget, ($"{where}.args", () => Arguments(
                w.TryGetProperty("onClick", out var click) && click.ValueKind == JsonValueKind.String
                    ? Reflect.Get(widget, "OnClick") ?? throw new ModelError("widget has no OnClick event") : widget, args)));
        // Setting SourceBlock materializes PlaceholdersContent; do it before filling any content.
        if (w.TryGetProperty("sourceBlock", out var sourceBlock))
            Queue(where, m, widget, "sourceBlock", sourceBlock, referencesDone: true);
        if (w.TryGetProperty("placeholders", out var content))
            foreach (var area in content.EnumerateObject())
            {
                var slots = Reflect.Get(widget, "PlaceholdersContent") as System.Collections.IEnumerable;
                var slot = slots?.Cast<object>().FirstOrDefault(x => Reflect.Get(x, "Placeholder") is { } p
                    && string.Equals(Model.NameOf(p), area.Name, StringComparison.OrdinalIgnoreCase));
                if (slot is null) { problems.Add($"{where}: unknown placeholder '{area.Name}' in block '{sourceBlock}'"); continue; }
                foreach (var child in area.Value.EnumerateArray()) Widget(slot, child, label, screenActions);
            }
        if (widget is OutSystems.Model.UI.Mobile.Widgets.IMobileBlockInstanceWidget)
            Try($"{where}.events", () => BlockInstanceEvents(widget, w, where, screenActions));
        else if (w.TryGetProperty("events", out var jsEvents)) Try($"{where}.events", () => WidgetEvents(widget, jsEvents, where, screenActions));
        foreach (var p in w.EnumerateObject().Where(p => p.Name is not ("type" or "name" or "args" or "sourceBlock" or "placeholders" or "events")))
        {
            if (p.Value.ValueKind == JsonValueKind.Array)
            {
                // "children" go into the widget, or its first placeholder for plugin widgets (skill §11.1);
                // any other array names a content area (trueBranch, row, headerRow, ...).
                var container = p.Name == "children" ? Content(widget) : Reflect.Get(widget, p.Name);
                if (container is null) { problems.Add($"{where}: no content area '{p.Name}' on this build"); continue; }
                foreach (var child in p.Value.EnumerateArray()) Widget(container, child, label, screenActions);
            }
            // An event names a screen action, or a screen to navigate to (with "args" on the widget).
            else if (p.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                Try($"{where}.{p.Name}", () =>
                {
                    var handler = screenActions.GetValueOrDefault(p.Value.GetString()!)
                        ?? Refs.Destination(m, p.Value.GetString()!);
                    Event(widget, p.Name, handler);
                    // A built-in event that gives its handler a value: the handler's input of that name gets it (OnSort: ClickedColumn).
                    if (EventValues.TryGetValue(p.Name, out var given) && Reflect.Get(widget, p.Name) is { } builtin
                        && Elements(Reflect.Get(handler, "InputParameters")).Select(x => Model.NameOf(x)).Intersect(given, StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } bound)
                        Defer(widget, ($"{where}.{p.Name}.args", () => Arguments(builtin, JsonSerializer.SerializeToElement(bound.ToDictionary(b => b!, b => b!)))));
                });
            // Object form: { "destination": "<Screen or screen action>", "args": { ... } } ("action" is the same key).
            else if (p.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object)
                Try($"{where}.{p.Name}", () =>
                {
                    var evt = Reflect.Get(widget, p.Name) ?? throw new ModelError($"no event '{p.Name}'");
                    var target = (p.Value.TryGetProperty("destination", out var d) ? d : p.Value.TryGetProperty("action", out var a) ? a : default).GetString()
                        ?? throw new ModelError($"{p.Name} needs \"destination\" (a screen or screen action) or \"action\"");
                    var destination = screenActions.GetValueOrDefault(target) ?? Refs.Find(m, target, typeof(IObjectSignature));
                    Reflect.Property(evt, "Destination", writable: true)!.SetValue(evt, destination);
                    if (p.Value.TryGetProperty("args", out var eventArgs)) Defer(widget, ($"{where}.{p.Name}.args", () => Arguments(evt, eventArgs)));
                });
            // HTML attributes (Service Studio's Attributes list): { "aria-label": "\"Close\"", "style": "\"width:\" + Value + \"%\"" }.
            // Reactive drops CSS custom properties (--x) from style; ReactiveChecks warns.
            else if (p.Name.Equals("attributes", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object)
                Try($"{where}.attributes", () => Attributes(widget, p.Value, where));
            else if (p.Name.Equals("targetWidget", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                Defer(widget, ($"{where}.targetWidget", () => TargetWidget(widget, p.Value.GetString()!)));
            // Binding the variable (an expression, set late) gives an input the attribute's length: Max Length is set after
            // every expression queued so far, the binding included, whatever the order of the keys.
            else if (p.Name.Equals("maxLength", StringComparison.OrdinalIgnoreCase))
            {
                var (key, value) = (p.Name, p.Value.Clone());
                Defer(widget, ($"{where}.{key}", () => Defer(widget, ($"{where}.{key}", () => Queue(where, m, widget, key, value, referencesDone: true)))));
            }
            else
                Queue(where, m, widget, p.Name, p.Value, referencesDone: true);
        }
        // Binding the variable renames a TextArea after it (TextArea_<variable>): the name the spec gives comes back after
        // every expression queued so far, as Max Length does.
        if (name is not null)
            Defer(widget, ($"{where}.name", () => Defer(widget, ($"{where}.name", () =>
            {
                if (Model.NameOf(widget) != name) Reflect.Property(widget, "Name", writable: true)?.SetValue(widget, name);
            }
            ))));
        return widget;
    }

    // Reactive settings the model stores but the app ignores or renders differently: refused, or warned, with the fix.
    void ReactiveChecks(string type, JsonElement w, string where)
    {
        bool Has(string key) => w.EnumerateObject().Any(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (type.Equals("Expression", StringComparison.OrdinalIgnoreCase) && Has("visible"))
            Warnings.Add($"{where}: Reactive ignores Visible on an Expression (the app shows the text anyway). Put the Expression in a Container with \"visible\", or hide it with a style class");
        if (type.Equals("BlockInstance", StringComparison.OrdinalIgnoreCase) && Has("visible"))
            throw new ModelError("a BlockInstance has no Visible. Put it in a Container with \"visible\"");
        // HTML Element tags the platform refuses at validation ("not a valid HTML tag"): say what to use instead.
        if (type.Equals("AdvancedHtml", StringComparison.OrdinalIgnoreCase) && w.TryGetProperty("tag", out var tagValue) && tagValue.ValueKind == JsonValueKind.String
            && tagValue.GetString()!.Trim('"', ' ').ToLowerInvariant() is var tag)
        {
            if (tag is "svg" or "path" or "circle" or "rect" or "line" or "polyline" or "polygon" or "g" or "use" or "symbol")
                throw new ModelError($"an HTML Element cannot be '{tag}' (the platform refuses SVG tags). Draw icons with CSS: a span with mask-image: url(\"data:image/svg+xml,...\") and background: currentColor, or use an Icon widget");
            if (tag is "dialog")
                throw new ModelError("an HTML Element cannot be 'dialog'. Use a div with the popover attribute (\"attributes\": { \"popover\": \"\\\"auto\\\"\" }) and a Button with popovertarget = <Panel>.Id, or a Popup widget");
        }
        // A Button or Link without children keeps the platform's default text ("Button", "link") in the app.
        if (type is "Button" or "Link" && !(w.TryGetProperty("children", out var kids) && kids.ValueKind == JsonValueKind.Array))
            Warnings.Add($"{where}: a {type} without \"children\" shows the default text \"{(type == "Button" ? "Button" : "link")}\" in the app. Give it children: a Text, or an empty Expression for an icon-only or dot button ([{{ \"type\": \"Expression\", \"value\": \"\\\"\\\"\" }}])");
        // Reactive drops CSS custom properties (--name: value) from a style attribute; plain properties (width:) stay.
        if (w.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
            foreach (var a in attrs.EnumerateObject())
                if (a.Name.Equals("style", StringComparison.OrdinalIgnoreCase) && a.Value.ValueKind == JsonValueKind.String
                    && System.Text.RegularExpressions.Regex.IsMatch(a.Value.GetString()!, @"(^|[;""\s])--[A-Za-z]"))
                    Warnings.Add($"{where}: Reactive drops CSS custom properties (--name) from the style attribute, so the app never gets them. Put the declarations in a data- attribute and set them from a Script with element.style.setProperty, or use plain properties (width, height) in style");
    }

    // Ajax Refresh (Traditional Web screen actions): the widget or block instance it refreshes, by name, in the screen or block that
    // owns the action, found after every widget exists.
    static void AjaxTarget(object node, string name)
    {
        var owner = Ancestors((IObjectSignature)node).FirstOrDefault(o => o is OutSystems.Model.UI.IScreenSignature or OutSystems.Model.UI.IBlockSignature)
            ?? throw new ModelError("ajaxRefresh runs in a Traditional Web screen or block action");
        var property = Reflect.Property(node, "WidgetOrWebBlock", writable: true) ?? throw new ModelError("Ajax Refresh has no settable widget on this build");
        var hits = ProductionRules.Walk(owner).Where(o => o is OutSystems.Model.UI.IWidgetSignature && Model.NameOf(o) == name).ToList();
        if (hits.Count == 0)
        {
            // The widgets it can refresh: the named ones of the screen or block that Ajax Refresh takes (its property's type).
            var valid = ProductionRules.Walk(owner).Where(o => o is OutSystems.Model.UI.IWidgetSignature && property.PropertyType.IsInstanceOfType(o))
                .Select(Model.NameOf).Where(n => !string.IsNullOrEmpty(n)).Distinct().Order(StringComparer.Ordinal).ToList();
            throw new ModelError($"widget: no widget named '{name}' in {Model.NameOf(owner)}; "
                + (valid.Count == 0 ? "give the widget (a Container, a Table Records, a block instance, ...) a name"
                    : $"the named widgets it can refresh are {string.Join(", ", valid)}"));
        }
        if (hits.Count > 1) throw new ModelError($"widget: several widgets named '{name}'");
        try { property.SetValue(node, hits[0]); }
        catch (Exception e) when (e is ArgumentException or InvalidCastException or System.Reflection.TargetInvocationException)
        { throw new ModelError($"widget: '{name}' is {ElementPaths.Kind(hits[0])}, which Ajax Refresh cannot refresh"); }
    }

    // A Label's target widget, by name: a widget of the same screen, block or email, found after every widget exists.
    // An empty name clears the target.
    static void TargetWidget(object widget, string name)
    {
        var property = Reflect.Property(widget, "TargetWidget", writable: true) ?? throw new ModelError("this widget has no target widget (only a Label has one)");
        if (name.Length == 0) { property.SetValue(widget, null); return; }
        var owner = Ancestors((IObjectSignature)widget).FirstOrDefault(o => o is OutSystems.Model.UI.IScreenSignature or OutSystems.Model.UI.IBlockSignature or OutSystems.Model.UI.IEmail)
            ?? throw new ModelError("the widget is not inside a screen, block or email");
        var hits = ProductionRules.Walk(owner).Where(o => o is OutSystems.Model.UI.IWidgetSignature && !ReferenceEquals(o, widget) && Model.NameOf(o) == name).ToList();
        if (hits.Count != 1) throw new ModelError(hits.Count == 0 ? $"targetWidget: no widget named '{name}' in {Model.NameOf(owner)}" : $"targetWidget: several widgets named '{name}'");
        if (!property.PropertyType.IsInstanceOfType(hits[0])) throw new ModelError($"targetWidget: '{name}' is {ElementPaths.Kind(hits[0])}, which a Label cannot target; name an input widget");
        property.SetValue(widget, hits[0]);
    }

    // Widget HTML attributes. The name is set now; the value is an expression, set with the other expressions.
    void Attributes(object widget, JsonElement attributes, string where)
    {
        var existing = Describe.List(widget, "ExtendedProperties").ToList();
        foreach (var a in attributes.EnumerateObject())
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(a.Name, @"^[a-zA-Z_:][-a-zA-Z0-9_:.]*$"))
                throw new ModelError($"attribute name '{a.Name}' is not a valid HTML attribute name");
            if (a.Value.ValueKind != JsonValueKind.String) throw new ModelError($"attribute '{a.Name}': the value is an expression in a string, for example \"\\\"Close\\\"\"");
            var property = existing.FirstOrDefault(x => string.Equals(Reflect.Get(x, "Property") as string, a.Name, StringComparison.OrdinalIgnoreCase));
            // "" (no expression) takes the attribute out.
            if (a.Value.GetString() == "")
            {
                if (property is not null) { Reflect.Call(property, "Delete"); existing.Remove(property); }
                continue;
            }
            if (property is null)
            {
                if (!Reflect.Has(widget, "CreateExtendedProperty"))
                    throw new ModelError(ElementPaths.Kind(widget).Contains("BlockInstance", StringComparison.Ordinal)
                        ? $"a block instance takes no HTML attributes ('{a.Name}'): only the inputs its block declares. Wrap it in a Container that has the attribute, or add an input to the block"
                        : $"this {ElementPaths.Kind(widget)} has no HTML attributes on this build ('{a.Name}')");
                property = Reflect.Call(widget, "CreateExtendedProperty") ?? throw new ModelError("this widget has no attributes on this build");
                if (Reflect.Property(property, "Property", writable: true) is { } name) name.SetValue(property, a.Name);
                else Reflect.Call(property, "SetProperty", a.Name);
                existing.Add(property);
            }
            var value = a.Value.GetString()!;
            var target = property;
            Defer(widget, ($"{where}.attributes.{a.Name}", () => Reflect.Call(target, "SetValue", value)));
        }
    }

    static object Content(object widget) =>
        Reflect.Get(widget, "Placeholders") is System.Collections.IEnumerable placeholders
        && placeholders.Cast<object>().FirstOrDefault() is { } first ? first : widget;

    // Prefer the typed event; retain the descriptor fallback for builds that expose only a handler setter.
    // The widget's Events list (Service Studio: Events, in the widget's properties): JavaScript events such as onblur, onkeyup or onmouseover,
    // each with a screen action as its handler. { "events": { "onblur": "Check", "onkeyup": { "action": "Count", "args": { ... } } } }. An event
    // already on the widget gets the new handler, so the same spec applied again changes nothing.
    void WidgetEvents(object widget, JsonElement events, string where, Dictionary<string, object> screenActions)
    {
        if (events.ValueKind != JsonValueKind.Object) throw new ModelError("events must be an object: { \"onblur\": \"<screen action>\" }");
        if (!Reflect.Has(widget, "CreateEvent")) throw new ModelError("this widget has no Events list on this build (block events go on a BlockInstance)");
        foreach (var e in events.EnumerateObject()) Try($"{where}.events.{e.Name}", () =>
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(e.Name, "^on[a-z]+$"))
                throw new ModelError($"'{e.Name}' is not a JavaScript event name (onclick, onblur, onkeyup, onmouseover, ...); a block event such as OnSelect goes in events of a BlockInstance");
            var (actionName, args) = e.Value.ValueKind switch
            {
                JsonValueKind.String => (e.Value.GetString()!, (JsonElement?)null),
                JsonValueKind.Object when e.Value.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String
                    => (a.GetString()!, e.Value.TryGetProperty("args", out var given) ? given : (JsonElement?)null),
                _ => throw new ModelError("a handler is a screen action name, or { \"action\": \"<screen action>\", \"args\": { ... } }"),
            };
            var action = screenActions.GetValueOrDefault(actionName)
                ?? throw new ModelError($"no screen action '{actionName}' in this screen or block; the handler must be one of its client actions");
            var evt = Elements(Reflect.Get(widget, "Events")).FirstOrDefault(x => string.Equals(Reflect.Get(x, "Event") as string, e.Name, StringComparison.OrdinalIgnoreCase))
                ?? Reflect.Call(widget, "CreateEvent") ?? throw new ModelError("the widget did not create an event");
            Reflect.Property(evt, "Event", writable: true)!.SetValue(evt, e.Name);
            Reflect.Property(evt, "Handler", writable: true)!.SetValue(evt, action);
            if (args is { ValueKind: JsonValueKind.Object } given2) Defer(widget, ($"{where}.events.{e.Name}.args", () => Arguments(evt, given2)));
        });
    }

    static readonly Dictionary<string, string[]> EventValues = new(StringComparer.OrdinalIgnoreCase) { ["onSort"] = ["ClickedColumn"] };

    static void Event(object widget, string evt, object handler)
    {
        if (Reflect.Get(widget, evt) is { } builtin
            && Reflect.Property(builtin, "Destination", writable: true) is { } destination)
        {
            destination.SetValue(builtin, handler);
            return;
        }
        var descriptor = Reflect.Get(widget, "CustomWidgetDescriptor");
        var setter = descriptor?.GetType().GetMethods().FirstOrDefault(x =>
            x.Name.Equals($"Set{evt}Handler", StringComparison.OrdinalIgnoreCase) && x.GetParameters().Length == 2);
        if (setter is null) throw new ModelError($"no {evt} handler setter on this build");
        try { setter.Invoke(descriptor, new[] { widget, handler }); }
        catch (Exception e) when (e is ArgumentException or System.Reflection.TargetInvocationException)
        {
            throw new ModelError($"{evt}: {(e.InnerException ?? e).Message}");
        }
    }
}
