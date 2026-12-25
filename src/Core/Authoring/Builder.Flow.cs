using System.Globalization;
using System.Text.Json;
using OmlCli.Core.Inspection;
using OmlCli.Core.Reviews;
using OmlCli.Core.Visuals;
using OmlCli.Shared;
using OutSystems.Model;
using OutSystems.Model.Logic.Nodes;

namespace OmlCli.Core.Authoring;

partial class Builder
{
    // What one Flow call knows about the action it builds into; the steps below read and fill it.
    sealed class FlowState(object action, string label, object? after, string connector, object? successor)
    {
        public object Action => action;
        public string Label => label;
        public object? After => after;
        public string Connector => connector;
        public object? Successor => successor;
        public List<object> Nodes { get; } = [];
        public object? Start { get; set; }
        public Dictionary<string, object> ByName { get; set; } = [];
        public HashSet<string> Ambiguous { get; set; } = [];
        public List<object> Ends { get; set; } = [];
        public object? NearestEnd { get; set; }
        public List<(JsonElement spec, object node, string name, string kind)> Built { get; } = [];
        public HashSet<string> Calls { get; } = [];   // names ByName holds for calls the spec did not name
        public Dictionary<int, object> HandlerEnds { get; } = [];
    }

    void Flow(
        object action,
        List<JsonElement> spec,
        string label,
        object? after = null,
        string connector = "Target",
        object? successor = null,
        bool connectEntry = true)
    {
        var flow = FlowIndex(action, label, after, connector, successor);
        foreach (var original in spec) FlowBuildNode(flow, original);

        // A comment annotates the node that follows it in the list (as a code comment does the line below it): the
        // layout puts a new comment left of that node, on its row.
        for (var i = 0; i < flow.Built.Count; i++)
            if (flow.Built[i].kind == "comment"
                && flow.Built.Skip(i + 1).FirstOrDefault(b => b.kind != "comment") is { node: { } next })
                FlowLayout.Annotate(flow.Built[i].node, next);

        // Connectors: Target reads back null (skill §6.4), so wire every one explicitly.
        if (connectEntry && flow.Start is not null) targets.Add(($"{label}.flow", () =>
        {
            var entry =
                flow.Built.TakeWhile(b => b.kind != "exceptionhandler").FirstOrDefault(b => b.kind != "comment").node;
            Connect(flow.After ?? flow.Start, connector, entry ?? successor ?? FlowEnd(flow));
        }
            ));
        var region = -1;
        for (var i = 0; i < flow.Built.Count; i++)
        {
            if (flow.Built[i].kind == "exceptionhandler") region++;
            QueueFlowLinks(flow, i, region);
        }
    }

    FlowState FlowIndex(object action, string label, object? after, string connector, object? successor)
    {
        var flow = new FlowState(action, label, after, connector, successor);
        flow.Nodes.AddRange(((System.Collections.IEnumerable)Reflect.Get(action, "Nodes")!).Cast<object>());
        var exceptionAction = action is OutSystems.Model.UI.IOnExceptionAction;
        flow.Start = exceptionAction ? null : flow.Nodes.OfType<IStartNode>().FirstOrDefault()
                    ?? NewNode(action, typeof(IStartNode), "Start");
        var named = flow.Nodes.Where(n => Model.NameOf(n) is not null).GroupBy(n => Model.NameOf(n)!).ToList();
        // "End" is worked out by FlowEnd (which End the inserted flow reaches), never taken from a label.
        flow.ByName =
            named.Where(g => g.Count() == 1 && !(g.Key == "End" && g.Single() is IEndNode))
                .ToDictionary(g => g.Key, g => g.Single());
        flow.Ambiguous = named.Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        if (flow.Start is not null) flow.ByName.TryAdd("Start", flow.Start);
        // The model stores no name on an End node: after a save a flow with a handler has several Ends, all "End".
        // "End" means the End reached from where this flow is inserted: the main path's, or the handler's in a handler.
        // Worked out now, while the connectors around the insertion are still in place.
        flow.Ends = flow.Nodes.OfType<IEndNode>().Cast<object>().ToList();
        flow.NearestEnd =
            flow.Ends.Count > 0 && action is IObjectSignature flowOwner && (after ?? flow.Start) is { } origin
            ? NearestEnd(flowOwner, origin) : null;
        return flow;
    }

    object FlowEnd(FlowState flow)
    {
        if (flow.ByName.TryGetValue("End", out var e)) return e;
        return flow.ByName["End"] = flow.NearestEnd ?? FlowMainEnd(flow)
               ?? NewNode(flow.Action, typeof(IEndNode), "End");
    }

    // No End is reached from where the flow goes in (the main path ends in a navigate or a raise): an End that a
    // handler reaches is the handler's, and a handler's path cannot cross the main path, so that one is not reused.
    static object? FlowMainEnd(FlowState flow)
    {
        if (flow.Action is not IObjectSignature owner) return flow.Ends.FirstOrDefault();
        var handlers =
            flow.Nodes.OfType<IExceptionHandlerNode>().Select(h => NearestEnd(owner, h)).OfType<object>()
                .ToHashSet(ReferenceEqualityComparer.Instance);
        return flow.Ends.FirstOrDefault(x => !handlers.Contains(x));
    }

    void FlowBuildNode(FlowState flow, JsonElement original)
    {
        var action = flow.Action;
        var n = original;
        var kind = n.GetProperty("kind").GetString()!;
        // A node the spec gives no name gets the label a developer would see: an Assign a short one as developers
        // write it ("Set Total"), another kind its name in Studio's toolbox ("If", "For Each"), a call its action's
        // name. A label is not a name: such nodes are not kept by name, so two of them in one flow do not clash, and
        // they are linked by their Kind[index] paths. An End or Start without a name keeps today's meaning.
        var hasName = n.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String;
        var unnamed =
            !hasName && !kind.Equals("end", StringComparison.OrdinalIgnoreCase)
            && !kind.Equals("start", StringComparison.OrdinalIgnoreCase);
        var autoLabel =
            !unnamed ? null : kind.Equals("assign", StringComparison.OrdinalIgnoreCase) ? AssignLabel(n)
            ?? KindLabel(kind) : KindLabel(kind);
        var name = hasName ? nm.GetString()! : autoLabel ?? kind;
        var where = $"{flow.Label}/{name}";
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
                type = client ? typeof(IExecuteClientActionNode) : typeof(IExecuteServerActionNode);
                if (!n.TryGetProperty("name", out _)) name = Model.NameOf(callee) ?? target;
            }
            else type = kind.Equals("triggerEvent", StringComparison.OrdinalIgnoreCase) ? typeof(ITriggerNode)
                : kind.Equals("assert", StringComparison.OrdinalIgnoreCase) ? AssertNode : NodeType(kind);

            if (type == typeof(ITriggerNode)) TriggerBlock(action);
            if (!unnamed && (flow.ByName.ContainsKey(name) || flow.Ambiguous.Contains(name))
                && !(name == "End" && type == typeof(IEndNode)))
                throw new ModelError(
                    $"node name '{name}' already exists in this flow{(flow.ByName.GetValueOrDefault(name) is IObjectSignature held ? ": " + NameClash.Describe(held) : "")}");
            // An "End" node reuses the action's existing End, which bare flows and implicit ends also use.
            var node = name == "End" && type == typeof(IEndNode)
                ? FlowEnd(flow)
                    : NewNode(
                        action,
                        type,
                        unnamed && callee is null && !kind.Equals("assign", StringComparison.OrdinalIgnoreCase)
                            ? name.Replace(" ", "") : name);
            if (Reflect.Property(node, "Label", writable: true) is { } labelProperty)
                labelProperty.SetValue(node, name);
            if (!unnamed
                && (Reflect.Property(node, "Name", true) is not null
                || Reflect.Property(node, "Label", true) is not null)
                && !ReferenceEquals(node, flow.ByName.GetValueOrDefault(name)) && !Fresh(node, name, where)) return;
            if (!unnamed) flow.ByName[name] = node;
            else if (callee is not null)
            {
                // A call without a name is still linked by its action's name (the model may number a second one); the
                // same name twice is ambiguous.
                name = Model.NameOf(node) ?? name;
                if (!flow.ByName.ContainsKey(name) && !flow.Ambiguous.Contains(name))
                {
                    flow.ByName[name] = node;
                    flow.Calls.Add(name);
                }
                else if (flow.Calls.Contains(name)) { flow.ByName.Remove(name); flow.Ambiguous.Add(name); }
            }
            flow.Built.Add((n, node, name, kind.ToLowerInvariant()));
            FlowNodeDetails(action, node, n, kind, callee, where);
        }
        catch (Exception e) when (e is ModelError or KeyNotFoundException)
        {
            problems.Add($"{where}: {e.Message}");
        }
    }

    // Everything a built node takes from its spec besides its name and place: variables, arguments, assignments,
    // queries, properties.
    void FlowNodeDetails(object action, object node, JsonElement n, string kind, object? callee, string where)
    {
        if (kind.Equals("javaScript", StringComparison.OrdinalIgnoreCase))
        {
            List<VarSpec>? Vars(string key) => n.TryGetProperty(key, out var v)
                ? JsonSerializer.Deserialize<List<VarSpec>>(v.GetRawText(), JsonOutput.CaseInsensitive) : null;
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
        if (node is ITriggerNode) TriggerEvent(action, node, n);
        var ajax = node is IAjaxRefreshNode;
        if (ajax)
        {
            var widgetName =
                n.TryGetProperty("widget", out var wn) && wn.ValueKind == JsonValueKind.String ? wn.GetString()!
                : throw new ModelError(
                    "ajaxRefresh requires widget: the name of a widget or block instance of this screen to refresh");
            Defer(node, ($"{where}.widget", () => AjaxTarget(node, widgetName)));
        }
        foreach (var p in n.EnumerateObject()
            .Where(
                p =>
                    !FlowKeys.Contains(p.Name) && !(node is ITriggerNode && p.Name == "event")
                    && !(ajax && p.Name == "widget")))
        {
            var value = p.Value;
            if (kind.Equals("javaScript", StringComparison.OrdinalIgnoreCase)
                && p.Name.Equals("javaScript", StringComparison.OrdinalIgnoreCase)
                && value.ValueKind == JsonValueKind.String
                && value.GetString() is { } jsText)
            {
                var formatted = CodeFormat.FormatJsIfMinified(jsText);
                if (!ReferenceEquals(formatted, jsText) && formatted != jsText)
                    value = JsonSerializer.SerializeToElement(formatted);
            }
            Queue(where, m, node, p.Name, value);
        }
        CheckLogicNode(action, node, n, kind, where);
    }

    void QueueFlowLinks(FlowState flow, int i, int handlerRegion) =>
        targets.Add(($"{flow.Label}/{flow.Built[i].name}.flow", () => LinkFlowNode(flow, i, handlerRegion)));

    // Where a node ends the flow: an explicit End inserted into a flow gets its own End node.
    // The End reached from the insertion may also end a loop or the path around it, and one End reached from inside and
    // outside a For Each is "Ambiguous paths to End". A new whole flow shares its End.
    object FlowFinish(FlowState flow, int handlerRegion, bool explicitEnd = false)
    {
        if (handlerRegion < 0)
            return explicitEnd
                ? (flow.After is not null ? NewNode(flow.Action, typeof(IEndNode), "End") : FlowEnd(flow))
                : flow.Successor ?? FlowEnd(flow);
        if (!flow.HandlerEnds.TryGetValue(handlerRegion, out var end))
            flow.HandlerEnds[handlerRegion] = end = NewNode(flow.Action, typeof(IEndNode), "HandlerEnd");
        return end;
    }

    void LinkFlowNode(FlowState flow, int i, int handlerRegion)
    {
        var (n, node, name, kind) = flow.Built[i];
        if (kind is "end" or "raiseexception" or "raise" or "destination" or "download" or "comment") return;
        string? Named(string key) => n.TryGetProperty(key, out var v) ? v.GetString() : null;
        object Resolve(string? target) => FlowTarget(flow, i, handlerRegion, name, target);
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
            if (ReferenceEquals(whenTrue, whenFalse) && whenTrue is IEndNode)
                whenTrue = NewNode(flow.Action, typeof(IEndNode), "End");
            Connect(node, "TrueTarget", whenTrue);
            Connect(node, "FalseTarget", whenFalse);
            return;
        }
        if (Reflect.Property(node, "CycleTarget") is not null)
            Connect(
                node,
                "CycleTarget",
                Resolve(Named("cycle") ?? throw new ModelError($"{name}: 'cycle' target required")));
        if (Reflect.Property(node, "Target") is not null || IsAssert(node))
            Connect(node, "Target", Resolve(Named("next")));
    }

    object FlowTarget(FlowState flow, int i, int handlerRegion, string name, string? target) =>
        target is null ? (flow.Built.Skip(i + 1).SkipWhile(b => b.kind == "comment").FirstOrDefault() is var following
                && following.node is not null && following.kind != "exceptionhandler" ? following.node
                    : FlowFinish(flow, handlerRegion))
        : target == "End" ? FlowFinish(flow, handlerRegion, explicitEnd: true)
        : flow.Ambiguous.Contains(target) ? throw new ModelError($"ambiguous node target '{target}'")
        : flow.ByName.TryGetValue(target, out var t) ? t is IExceptionHandlerNode or ICommentNode
            ? throw new ModelError($"{name}: cannot connect to an exception handler or comment") : t
        : SpecIndexed(flow, target) ?? NodeAtPath(flow.Action, target)
            ?? throw new ModelError(
                $"{name}: no node named '{target}'{(target.Contains('[') ? "" : " (a node without a name of its own is linked by its path, as describe prints it: ForEach[1])")}");

    // Kind[n] among the nodes this flow list builds, counted in the order the spec lists them, when the flow
    // has no other node of that kind: the model's own child order changes from one load to the next, so two
    // unnamed nodes of one kind (ForEach[0], ForEach[1]) could swap and a cycle reach the wrong loop.
    static object? SpecIndexed(FlowState flow, string target)
    {
        var match = System.Text.RegularExpressions.Regex.Match(target, @"^(\w+)\[(\d+)\]$");
        if (!match.Success) return null;
        bool Same(object o) =>
            string.Equals(ElementPaths.Kind(o), match.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
        var ours = flow.Built.Select(b => b.node).Where(o => o is not null && Same(o)).ToList();
        var all = ElementPaths.Children((IObjectSignature)flow.Action).Count(c => Same(c));
        var index = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        return ours.Count == all && index < ours.Count ? ours[index] : null;
    }
}
