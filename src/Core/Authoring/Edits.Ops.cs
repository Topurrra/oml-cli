using System.Globalization;
using System.Text.Json;
using OmlCli.Core.Checks;
using OmlCli.Core.Inspection;
using OmlCli.Core.Reviews;
using OmlCli.Core.Specs;
using OmlCli.Core.Visuals;
using OutSystems.Model;
using OutSystems.Model.Logic.Nodes;

namespace OmlCli.Core.Authoring;

partial class Builder
{
    bool EditAddExceptionHandler(JsonElement edit, string label)
    {
        var action = Find(edit, "action");
        if (!Reflect.Has(action, "CreateNode") || Reflect.Get(action, "Nodes") is null)
            throw new ModelError("action must be an editable action or data action");
        var flow = edit.GetProperty("flow").EnumerateArray().ToList();
        if (flow.Count == 0
            || !flow[0].GetProperty("kind").GetString()!.Equals("exceptionHandler", StringComparison.OrdinalIgnoreCase))
            throw new ModelError("addExceptionHandler requires a flow starting with exceptionHandler");
        Flow(action, flow, label, connectEntry: false);
        return true;
    }

    bool EditInsertNodes(JsonElement edit, string label)
    {
        var action = Find(edit, "action");
        if (action is OutSystems.Model.Processes.IProcess process)   // a process flow (ProcessFlow.cs)
        {
            if (edit.TryGetProperty("ifMissing", out var onceP) && onceP.ValueKind == JsonValueKind.True
                && edit.TryGetProperty("flow", out var wantedP)
                && wantedP.ValueKind == JsonValueKind.Array
                    && wantedP.EnumerateArray()
                        .All(
                            s =>
                                ProcessNodes(process)
                                    .Any(
                                        n =>
                                            string.Equals(
                                                Model.NameOf(n), NodeName(s), StringComparison.OrdinalIgnoreCase))))
            {
                existing.Add($"nodes after {Required(edit, "after")} in {Required(edit, "action")} (already there)");
                return false;
            }
            ProcessInsert(process, edit, label, Required(edit, "after"));
            return true;
        }
        if (!Reflect.Has(action, "CreateNode"))
            throw new ModelError("action must be an editable action or data action");
        // ifMissing: a patch that may run again (a library synced every cycle) inserts only once. The flow is
        // there when each named node exists in the action, and each unnamed refresh has a refresh of its data source.
        if (edit.TryGetProperty("ifMissing", out var once) && once.ValueKind == JsonValueKind.True
            && edit.TryGetProperty("flow", out var wanted) && wanted.ValueKind == JsonValueKind.Array
                && Present(action, wanted))
        {
            existing.Add($"nodes after {Required(edit, "after")} in {Required(edit, "action")} (already there)");
            return false;
        }
        var after = ElementPaths.Resolve(action, Required(edit, "after"));
        if (after is not IActionNode)
            throw new ModelError("after must be a flow node" + LabelHint(action, Required(edit, "after")));
        var branch =
            Reflect.Property(after, "TrueTarget") is not null || Reflect.Property(after, "CycleTarget") is not null;
        var connector = edit.TryGetProperty("connector", out var c) ? c.GetString()! : branch
            ? throw new ModelError("if/forEach requires connector: true, false, cycle or next") : "next";
        var property = ConnectorProperty(connector);
        if (Reflect.Property(after, property, writable: true) is null)
            throw new ModelError($"node has no '{connector}' connector");
        var outgoing = Edges(action).Where(e => ReferenceEquals(e.from, after) && e.property == property).ToList();
        if (outgoing.Count != 1)
            throw new ModelError("insertion requires exactly one existing outgoing connector of the selected kind");
        if (!edit.TryGetProperty("flow", out var flow) || flow.ValueKind != JsonValueKind.Array
            || flow.GetArrayLength() == 0)
            throw new ModelError("insertNodes requires a nonempty flow");
        // The new nodes are placed after the node they follow when the apply ends (FlowLayout.Apply); what is below
        // them moves down by the rows they take, and nothing else moves.
        Flow(action, flow.EnumerateArray().ToList(), label, after, property, outgoing[0].to);
        // An End nothing reaches now (the inserted flow's explicit Ends are its own) goes: the model refuses one.
        var insertOwner = (IObjectSignature)action;
        targets.Add(($"{label}.end", () =>
        {
            var edges = Edges(insertOwner).ToList();
            foreach (var end in FlowLayout.Nodes(insertOwner).OfType<IEndNode>()
                .Where(e => !edges.Any(x => ReferenceEquals(x.to, e))).ToList())
                ((IObjectSignature)end).Delete();
        }
        ));
        return true;
    }

    bool EditReplaceNode(JsonElement edit, string label)
    {
        // One flow node built again from "node" in the same place (one connector in, one out). Use it to update
        // a node of an existing flow (an Assign's values, a call's arguments) where set cannot reach. When the
        // new node equals the old one, apply keeps the old one (see Unchanged), so running it again changes nothing.
        var target = Find(edit, "element");
        if (target is OutSystems.Model.Processes.Nodes.IProcessNode)
        {
            if (!edit.TryGetProperty("node", out var processNode) || processNode.ValueKind != JsonValueKind.Object)
                throw new ModelError("'node' must be one process node, as in a process flow list");
            ProcessReplace(target, processNode, label, Required(edit, "element"));
            Change($"node {Required(edit, "element")}");
            return true;
        }
        if (target is not IActionNode || target.Parent is not IObjectSignature owner
            || !Reflect.Has(owner, "CreateNode"))
            throw new ModelError(
                "element must be a node of an editable action flow or a process (paths in 'oml tree')");
        if (!edit.TryGetProperty("node", out var node) || node.ValueKind != JsonValueKind.Object)
            throw new ModelError("'node' must be one flow node, as in a flow list");
        // The same kind and name: the node is updated where it is. It keeps its key, so what reads its outputs stays
        // valid.
        if (ReplaceInPlace(owner, target, node, label, out var inPlaceName))
        {
            var was = ReviewModel.Fingerprint(m, [target]);
            Change($"node {Required(edit, "element")}");
            // Its connectors (next, true, false, cycle, otherwise) go where the node says, after the builder's own
            // links. A node whose connectors change is never "already as in the spec".
            var relinked = Relink(owner, target, node, label);
            if (!relinked)
                replacements.Add(
                    (
                        int.Parse(label[5..^1], CultureInfo.InvariantCulture),
                        was,
                        () =>
                            inPlaceName.Length == 0 ? [target]
                            : Elements(Reflect.Get(owner, "Nodes")).OfType<IObjectSignature>()
                                .Where(x => Model.NameOf(x) == inPlaceName && !x.WasDeleted).ToList()));
            return true;
        }
        var edges = Edges(owner).ToList();
        var incoming = edges.Where(e => ReferenceEquals(e.to, target)).ToList();
        var outgoing = edges.Where(e => ReferenceEquals(e.from, target)).ToList();
        if (incoming.Count != 1 || outgoing.Count != 1)
            throw new ModelError(
                "replaceNode needs a node with exactly one incoming and one outgoing connector; for others use delete and insertNodes");
        var (from, property) = ((IObjectSignature)incoming[0].from, incoming[0].property);
        var name =
            node.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()!
            : Model.NameOf(target);
        var before = ReviewModel.Fingerprint(m, [target]);
        nestedEdits++;
        try
        {
            if (from is ISwitchCondition condition)
            {
                // A Switch branch: the new node goes on that condition's connector.
                var successor = outgoing[0].to;
                EditOne(
                    JsonElement.Parse(
                        JsonSerializer.Serialize(
                            new
                            {
                                op = "delete",
                                element = ElementPaths.PathTo(m, target)
                                ?? Required(edit, "element")
                            })),
                    label);
                Flow(owner, [node.Clone()], label, condition, "Target", successor);
            }
            else
            {
                var connector = ConnectorNames.First(c => ConnectorProperty(c) == property);
                var actionPath =
                    ElementPaths.PathTo(m, owner)
                    ?? throw new ModelError("the action holding the node has no exact path");
                var fromPath =
                    ElementPaths.PathTo(owner, from)
                    ?? throw new ModelError("the node before it has no exact path; give it a unique name");
                EditOne(
                    JsonElement.Parse(
                        JsonSerializer.Serialize(
                            new
                            {
                                op = "delete",
                                element = ElementPaths.PathTo(m, target)
                                ?? Required(edit, "element")
                            })),
                    label);
                using var insert =
                    JsonDocument.Parse(
                        $$"""{"op":"insertNodes","action":{{JsonSerializer.Serialize(actionPath)}},"after":{{JsonSerializer.Serialize(fromPath)}},"connector":"{{connector}}","flow":[{{node.GetRawText()}}]}""");
                EditOne(insert.RootElement.Clone(), label);
            }
        }
        finally { nestedEdits--; }
        Change($"node {Required(edit, "element")}");
        // Equal to the old node: apply runs again keeping the old one, and makes only its link changes (SkippedRelink).
        if (name is not null)
            replacements.Add(
                (
                    int.Parse(label[5..^1], CultureInfo.InvariantCulture),
                    before,
                    () =>
                        Elements(Reflect.Get(owner, "Nodes")).OfType<IObjectSignature>()
                            .Where(x => Model.NameOf(x) == name && !x.WasDeleted).ToList()));
        return true;
    }

    bool EditConnect(JsonElement edit, string label)
    {
        // Where a process node goes next: { "element": "Process:Approve/Review", "to": "Notify" }; a Decision names its
        // exit with connector. Start and End keep no name in the model: "Process:Approve/Start" is found through the
        // process.
        var elementPath = Required(edit, "element");
        var slash = elementPath.LastIndexOf('/');
        var from =
            slash > 0 && elementPath[(slash + 1)..] is "Start" or "End"
            && ElementPaths.Resolve(
                m, elementPath[..slash], write: true) is OutSystems.Model.Processes.IProcess owningProcess
            ? (IObjectSignature)ProcessNode(owningProcess, elementPath[(slash + 1)..]) : Find(edit, "element");
        if (from is not OutSystems.Model.Processes.Nodes.IProcessNode)
            throw new ModelError(
                "connect is for process nodes; an action flow node is moved with insertNodes, replaceNode or delete");
        if (!edit.TryGetProperty("to", out var toValue)
            || toValue.ValueKind is not (JsonValueKind.String or JsonValueKind.Array))
            throw new ModelError(
                "'to' is required: a node name, or a list of names for branches that run at the same time");
        var tos = Names(toValue).Select(t => ProcessNode(from.Parent!, t)).ToList();
        var cn =
            edit.TryGetProperty("connector", out var cc) && cc.ValueKind == JsonValueKind.String ? cc.GetString()
            : null;
        if (tos.Count == 1) SetNext(from, tos[0], cn, label); else SetNexts(from, tos, label);
        Change($"{Required(edit, "element")} now goes to {string.Join(", ", Names(toValue))}");
        return true;
    }

    bool EditRewrite(JsonElement edit, string label)
    {
        // One identifier path ("Session.UserName") becomes another expression ("UserName") in every expression under
        // the element: conditions, values, arguments, assignments (both sides). String literals, dates, comments and
        // members of another path are not touched. With the other expressions, after every variable of the spec exists.
        var target = Find(edit, "element");
        var from = Required(edit, "from").Trim();
        var to = Required(edit, "to");
        if (!System.Text.RegularExpressions.Regex.IsMatch(from, @"^[A-Za-z_]\w*(\.[A-Za-z_]\w*)*$"))
            throw new ModelError("'from' must be an identifier path such as Session.UserName");
        var expressions = new List<IExpression>();
        void Collect(IObjectSignature o, HashSet<object> seen)
        {
            foreach (var c in ElementPaths.Children(o))
            {
                if (!seen.Add(c) || c is IReference) continue;
                if (c is IExpression e) expressions.Add(e); else Collect(c, seen);
            }
        }
        Collect(target, new HashSet<object>(ReferenceEqualityComparer.Instance));
        static string TextOf(IExpression e) { try { return e.Text ?? ""; } catch (Exception) { return ""; } }   // an expression the model cannot print is left alone
        var hits =
            expressions.Where(e => TextOf(e) is var t && t.Length > 0 && ExpressionText.ReplacePath(t, from, to) != t)
                .ToList();
        if (hits.Count == 0) { existing.Add($"{Required(edit, "element")} (no {from} left)"); return false; }
        Defer(
            target,
            (
                $"{label}.rewrite",
                () => { foreach (var e in hits) e.Text = ExpressionText.ReplacePath(TextOf(e), from, to); }
        ));
        Change($"{Required(edit, "element")}: {from} -> {to} in {hits.Count} expression(s)");
        return true;
    }

    bool EditRepoint(JsonElement edit, string label)
    {
        // The same Execute node calls another action: it keeps its place, name and key, so `Node.Output` keeps its
        // text. The arguments are set again by parameter name; nothing is dropped without a refusal.
        var target = Find(edit, "element");
        if (target is not (IExecuteServerActionNode or IExecuteClientActionNode)
            || target.Parent is not IObjectSignature owner || !Reflect.Has(owner, "CreateNode"))
            throw new ModelError(
                "element must be an Execute (action call) node of an editable action flow (paths in 'oml tree')");
        var wanted = Required(edit, "action");
        var (callee, client) = Callee(owner, wanted);
        if (Reflect.Get(target, "Action") is { } current && Equals(current, callee))
        {
            existing.Add($"node {Required(edit, "element")} (already calls {wanted})");
            return false;
        }
        if (client != (target is IExecuteClientActionNode))
            throw new ModelError(
                $"'{wanted}' is {(client ? "a client" : "a server")} action and '{Required(edit, "element")}' is an Execute {(client ? "Server" : "Client")} Action node; build the call again with replaceNode");
        var old = new Dictionary<string, string>();
        foreach (var argument in Elements(Reflect.Get(target, "Arguments")))
        {
            var text = (Reflect.Get(argument, "Value") as IExpression)?.Text ?? "";
            if (text.Length == 0) continue;
            string parameter;
            try { parameter = Reflect.Get(argument, "Parameter") is { } p ? Model.NameOf(p) ?? "" : ""; }
            catch (Exception e) when (e is System.Reflection.TargetInvocationException or NullReferenceException)
            {
                parameter = "";
            }
            if (parameter.Length == 0)
                throw new ModelError(
                    $"refused: an argument of '{Required(edit, "element")}' ({text}) has no readable parameter; build the call again with replaceNode");
            if (FieldMappings.Suffix(argument) is { Length: > 0 } mappings)
                throw new ModelError(
                    $"refused: argument {parameter}{mappings} of '{Required(edit, "element")}' has per-field record mappings, which repoint does not carry over; build the call again with replaceNode");
            old[parameter] = text;
        }
        var inputs = Elements(Reflect.Get(callee, "InputParameters")).ToList();
        if (old.Keys.FirstOrDefault(k => !inputs.Any(i => Model.NameOf(i) == k)) is { } lost)
            throw new ModelError(
                $"refused: '{wanted}' has no input '{lost}' for the argument {lost} = {old[lost]} of '{Required(edit, "element")}'; repoint to an action with that input, or change the call with replaceNode");
        if (inputs.Where(i => Reflect.Get(i, "IsMandatory") is true).Select(i => Model.NameOf(i))
            .FirstOrDefault(k => k is not null && !old.ContainsKey(k)) is { } missing)
            throw new ModelError(
                $"refused: '{wanted}' has a mandatory input '{missing}' and '{Required(edit, "element")}' has no argument for it; change the call with replaceNode");
        var name = Model.NameOf(target);
        // Setting Action creates the new Arguments; their values are set in the expression pass (skill §9).
        Reflect.Property(target, "Action", writable: true)!.SetValue(target, callee);
        if (name is not null && Model.NameOf(target) != name)
            Reflect.Property(target, "Name", writable: true)!.SetValue(target, name);
        var args = JsonSerializer.SerializeToElement(old);
        Defer(target, ($"{label}.args", () => Arguments(target, args)));
        return true;
    }

    bool EditAddWidgets(JsonElement edit, string label)
    {
        var screen = Find(edit, "screen");
        var parent = edit.TryGetProperty("parent", out var p) ? ElementPaths.Resolve(screen, p.GetString()!) : screen;
        var area = edit.TryGetProperty("area", out var a) ? a.GetString()! : "children";
        var container = area == "children" ? Content(parent) : Reflect.Get(parent, area)
            ?? throw new ModelError($"no content area '{area}'");
        var handlers = Elements(Reflect.Get(screen, "ScreenActions")).ToDictionary(x => Model.NameOf(x)!, x => x);
        var old = Elements(Reflect.Get(container, "Widgets")).ToList();
        var index = edit.TryGetProperty("index", out var ix) ? ix.GetInt32() : old.Count;
        if (index < 0 || index > old.Count) throw new ModelError($"index must be between 0 and {old.Count}");
        var added = new List<object>();
        var siblingsBefore =
            old.OfType<IObjectSignature>().Select(w => (widget: w, path: WidgetPath(screen, w))).ToList();
        foreach (var widget in edit.GetProperty("widgets").EnumerateArray())
            if (Widget(container, widget, label, handlers) is { } made) added.Add(made);
        if (edit.TryGetProperty("index", out _))
        {
            var insertion = index;
            foreach (var widget in added) Reflect.Call(widget, "MoveToIndex", index++);
            var ordered = Elements(Reflect.Get(container, "Widgets")).ToList();
            if (!ordered.Skip(insertion).Take(added.Count).SequenceEqual(added))
                throw new ModelError("model did not preserve the requested widget index");
        }
        addedNow.UnionWith(
            added.OfType<IObjectSignature>().SelectMany(a => ModuleReferences.Descendants(a).Prepend(a)));
        NoteShifts(
            screen,
            siblingsBefore,
            $"addWidgets in {(edit.TryGetProperty("parent", out var pp) ? pp.GetString() : Required(edit, "screen"))}");
        return true;
    }

}
