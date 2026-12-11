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
                            new { op = "delete", element = ElementPaths.PathTo(m, target)
                                ?? Required(edit, "element") })),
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
                            new { op = "delete", element = ElementPaths.PathTo(m, target)
                                ?? Required(edit, "element") })),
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
                () => { foreach (var e in hits) e.Text = ExpressionText.ReplacePath(TextOf(e), from, to); }));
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

    bool EditReplaceWidgets(JsonElement edit, string label)
    {
        // The element at "at" stays (its name, style and events); every widget inside it is replaced.
        var at = Find(edit, "at");
        var screen = new[]
        {
            at
        }.Concat(Ancestors(at))
            .FirstOrDefault(
                o =>
                    o is OutSystems.Model.UI.IScreenSignature or OutSystems.Model.UI.IBlockSignature
                    or OutSystems.Model.UI.IEmail)
            ?? throw new ModelError(
                "'at' must be the path of a screen, block or email, or of a widget or placeholder inside one");
        var area = edit.TryGetProperty("area", out var a) ? a.GetString()! : "children";
        var container = area != "children" ? Reflect.Get(at, area) ?? throw new ModelError($"no content area '{area}'")
            : ReferenceEquals(at, screen) ? screen : Content(at);
        if (!edit.TryGetProperty("widgets", out var given) || given.ValueKind != JsonValueKind.Array)
            throw new ModelError("'widgets' must be an array of widgets");
        if (screen is OutSystems.Model.UI.IEmail) foreach (var w in given.EnumerateArray()) EmailWidget(w);
        if (Reflect.Get(container, "Widgets") is not System.Collections.IEnumerable current
            || !Reflect.Has(container, "CreateWidget"))
            throw new ModelError(
                $"'{Required(edit, "at")}' holds no widgets; set 'at' to a screen, block, email, widget or placeholder (paths in 'oml tree')");
        var old = current.OfType<IObjectSignature>().ToList();
        var (broken, rebound) = WidgetUsages(old, WidgetNames(given));
        if (broken.Count > 0)
            throw new ModelError(
                $"refused: replaceWidgets at '{Required(edit, "at")}' would break what uses the widgets it removes: {string.Join("; ", broken)}. "
                + "Change those usages first (edits set or delete), or replace a smaller part with a deeper \"at\"."
                + (old.Any(w => ElementPaths.Kind(w).Contains("Placeholder", StringComparison.Ordinal))
                    ? " Screens fill this block's Placeholders, so those count as used: replace a widget inside the block that holds no Placeholder, or change single widgets with set on their paths (oml tree)." : ""));
        // A removed Label's link to its input, unless a new Label in "widgets" names the same target.
        var links =
            old.SelectMany(ProductionRules.Walk)
                .Select(w => (label: w, target: Reflect.Get(w, "TargetWidget") as IObjectSignature))
            .Where(l => l.target is not null)
                .Select(l => (label: Model.NameOf(l.label) ?? "a Label", target: Model.NameOf(l.target!) ?? ""))
                .ToList();
        var targets = WidgetNames(given, "targetWidget");
        foreach (var (labelName, targetName) in links.Where(l => !targets.Contains(l.target)))
            Warnings.Add(
                $"replaceWidgets at '{Required(edit, "at")}' removed the Label {labelName}, which pointed at {targetName}; no new Label has \"targetWidget\": \"{targetName}\", so that input lost its label link (screen readers use it)");
        // Widgets lists nested widgets too: the fingerprint walks from the top ones.
        var oldSet = old.ToHashSet(ReferenceEqualityComparer.Instance);
        // At a screen, its layout (a block instance with placeholders) goes too, unless the new widgets bring it back.
        if (ReferenceEquals(container, screen))
            foreach (var layout in old.Where(
                w =>
                    !Ancestors(w).Any(oldSet.Contains)
                    && ElementPaths.Kind(w).Contains("BlockInstance", StringComparison.Ordinal)
                         && old.Any(
                             c =>
                                 Ancestors(c).Contains(w)
                                 && ElementPaths.Kind(c).Contains("Placeholder", StringComparison.Ordinal))))
            {
                var source = Reflect.Get(layout, "SourceBlock") is { } b ? Model.NameOf(b) : null;
                if (source is not null
                    && WidgetNames(given, "sourceBlock")
                        .Any(n => n.EndsWith(source, StringComparison.OrdinalIgnoreCase))) continue;
                var placeholder =
                    old.FirstOrDefault(
                        c =>
                            Ancestors(c).Contains(layout)
                            && ElementPaths.Kind(c).Contains("Placeholder", StringComparison.Ordinal));
                var layoutPath = ElementPaths.Segment(layout, (IObjectSignature)screen);
                var placeholderPath =
                    placeholder?.Parent is IObjectSignature owner && ReferenceEquals(owner, layout)
                    ? "/" + ElementPaths.Segment(placeholder, layout) : "/<placeholder>";
                Warnings.Add(
                    $"replaceWidgets at '{Required(edit, "at")}' removed the layout {source ?? layoutPath}: the screen has no layout now. "
                    + $"To keep it, replace inside its placeholder instead: \"at\": \"{Required(edit, "at")}/{layoutPath}{placeholderPath}\".");
            }
        var fingerprint = ReviewModel.Fingerprint(m, old.Where(w => !Ancestors(w).Any(oldSet.Contains)));
        foreach (var w in old) rules.Delete(w);
        foreach (var w in old) w.Delete();
        var handlers = Elements(Reflect.Get(screen, "ScreenActions")).ToDictionary(x => Model.NameOf(x)!, x => x);
        var made = new List<IObjectSignature>();
        foreach (var widget in given.EnumerateArray())
            if (Widget(container, widget, label, handlers) is IObjectSignature w) made.Add(w);
        // An expression finds the new widget by name; it must be the same kind, or Name.Valid, Name.Id ... change
        // meaning.
        var now =
            made.SelectMany(ProductionRules.Walk).Where(w => Model.NameOf(w) is not null).GroupBy(w => Model.NameOf(w)!)
                .ToDictionary(g => g.Key, g => g.First());
        var retyped = rebound.Where(r => !now.TryGetValue(r.name, out var w) || ElementPaths.Kind(w) != r.kind)
            .Select(r => now.TryGetValue(r.name, out var w)
                ? $"{r.name} was {Article(r.kind)} {r.kind}, now {Article(ElementPaths.Kind(w))} {ElementPaths.Kind(w)}; used by {r.users}"
                : $"{r.name} was {Article(r.kind)} {r.kind} and no new widget has that name; used by {r.users}")
                    .ToList();
        if (retyped.Count > 0)
            throw new ModelError(
                $"refused: replaceWidgets at '{Required(edit, "at")}' gives a used widget name to another kind of widget: {string.Join("; ", retyped)}. Keep the kind; if the new kind is intended, rename the widget or update the usages in the same spec.");
        replacements.Add((int.Parse(label[5..^1], CultureInfo.InvariantCulture), fingerprint, () => made));
        // One entry per element, however the spec writes its path (Home/Box, MainFlow/Home/Box).
        if (replacedAt.Add(at)) Change($"widgets of {Required(edit, "at")}");
        return true;
    }

    bool EditAddVariables(JsonElement edit, string label)
    {
        var action = Find(edit, "action");
        var s = Read<ActionSpec>(edit);
        Variables(action, "CreateInputParameter", s.Inputs, label);
        Variables(action, "CreateOutputParameter", s.Outputs, label);
        Variables(action, "CreateLocalVariable", s.Locals, label);
        return true;
    }

    bool EditAddToAggregate(JsonElement edit, string label)
    {
        // Adds to an existing aggregate with the creation keys. Change or remove its parts with set and delete.
        var aggregate = Find(edit, "aggregate");
        if (Reflect.Get(aggregate, "AsDatabaseAggregate") is null)
            throw new ModelError(
                "aggregate must be the path of an aggregate, such as Action/GetOrders or Screen/GetOrders");
        if (edit.EnumerateObject().Select(p => p.Name)
            .FirstOrDefault(
                k =>
                    k is not ("op" or "aggregate")
                    && (!QueryKeys.Contains(k)
                    || k is "name" or "maxRecords" or "fetch" or "onAfterFetch" or "timeout"
                    or "cacheInMinutes")) is { } other)
            throw new ModelError($"addToAggregate does not take '{other}'; change aggregate properties with set");
        Aggregate(aggregate, edit, label);
        return true;
    }

    bool EditSetArgs(JsonElement edit, string label)
    {
        var node = Find(edit, "element");
        if (!edit.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Object)
            throw new ModelError("'args' must be an object of parameter name to expression");
        Defer(node, ($"{label}.args", () => Arguments(node, args)));
        return true;
    }

    bool EditSet(JsonElement edit, string label)
    {
        var target = Find(edit, "element");
        // A block instance's input by Argument[n]: the index is the model's order, which describe does not show
        // (it lists inputs by name), so a guess saves silently on another input. setArgs names the input.
        if (ElementPaths.Kind(target) == "Argument" && target.Parent is OutSystems.Model.UI.IWidgetSignature instance
            && Reflect.Get(target, "Parameter") is { } parameter && Model.NameOf(parameter) is { } input)
        {
            var value = edit.GetProperty("properties").EnumerateObject().Select(p => p.Value).FirstOrDefault();
            var element = Required(edit, "element");
            var ready = new System.Text.Json.Nodes.JsonObject
            {
                ["op"] = "setArgs",
                ["element"] = element[..element.LastIndexOf('/')],
                ["args"] = new System.Text.Json.Nodes.JsonObject
                {
                    [input] =
                        value.ValueKind == JsonValueKind.Undefined ? ""
                        : System.Text.Json.Nodes.JsonNode.Parse(value.GetRawText())
                }
            };
            throw new ModelError(
                $"'{element}' is the input {input} of {Model.NameOf(instance) ?? ElementPaths.Kind(instance)}; set a block input by its name with setArgs. This edit does it: {ready.ToJsonString()}");
        }
        CheckSetType(target, edit, Required(edit, "element"));
        foreach (var prop in edit.GetProperty("properties").EnumerateObject())
            if (WrongPlace(target, prop.Name) is { } elsewhere) throw new ModelError(elsewhere);
        foreach (var prop in edit.GetProperty("properties").EnumerateObject())
        {
            var p = prop;
            // {"find": "...", "replace": "..."}: one exact part of the property's text changed (a long expression);
            // the find must match once, else the edit is refused with the count.
            if (p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("find", out var find)
                && p.Value.TryGetProperty("replace", out var replaceWith))
            {
                // Text and expressions only: another value's ToString (an element reference, a number) is no text to
                // edit.
                var currentValue = Reflect.Get(target, p.Name);
                var declared = Reflect.Property(target, p.Name)?.PropertyType;
                if (currentValue is not (null or string or IExpression)
                    && !ModelTypes.IsTextLike(currentValue.GetType()) || declared is not null
                    && !ModelTypes.IsTextLike(declared))
                    throw new ModelError(
                        $"{p.Name}: find and replace change a text or an expression, and {p.Name} is {ModelTypes.Short(declared ?? currentValue!.GetType())}: set its whole value");
                var current = currentValue switch
                {
                    IExpression x => x.Text,
                    string t => t,
                    var other => other?.ToString()
                } ?? "";
                var wanted = find.GetString() ?? "";
                var count = ModelTypes.Occurrences(current, wanted);
                if (count != 1)
                    throw new ModelError(
                        $"{p.Name}: find matches {count} times in its text (it must match once); give a longer find, or set the whole value");
                var replaced = current.Replace(wanted, replaceWith.GetString() ?? "");
                var root =
                    JsonElement.Parse(JsonSerializer.Serialize(new Dictionary<string, string> { [p.Name] = replaced }));
                p = root.EnumerateObject().First();
            }
            rules.Set(target, p.Name, p.Value);
            if (p.Name.Equals("name", StringComparison.OrdinalIgnoreCase))
                throw new ModelError("use rename to change names");
            // At once, not with the expressions: a later edit (replaceWidgets) must see the new target.
            if (p.Name.Equals("targetWidget", StringComparison.OrdinalIgnoreCase)
                && p.Value.ValueKind == JsonValueKind.String)
                TargetWidget(target, p.Value.GetString()!);
            // An aggregate's or data action's On After Fetch: a screen action of its screen or block, as in a spec.
            else if (p.Name.Equals("onAfterFetch", StringComparison.OrdinalIgnoreCase)
                && p.Value.ValueKind == JsonValueKind.String
                     && Reflect.Property(target, "OnAfterFetch") is not null)
                AfterFetch(target, p.Value.GetString(), label);
            // A widget's HTML attributes: each named attribute is added or its value replaced; others stay.
            else if (p.Name.Equals("attributes", StringComparison.OrdinalIgnoreCase)
                && p.Value.ValueKind == JsonValueKind.Object)
                Attributes(target, p.Value, label);
            // A widget event (onClick, onChange, ...): a screen action of the same screen or block, else a screen to go
            // to, as when the widget is created. The old handler stays in the module.
            else if (target is OutSystems.Model.UI.IWidgetSignature
                && p.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                     && p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Object
                         && Reflect.Property(target, p.Name) is not null)
                WidgetEventEdit(target, p.Name, p.Value, label);
            else Queue(label, m, target, p.Name, p.Value);
        }
        return true;
    }

    bool EditRename(JsonElement edit, string label)
    {
        var target = Find(edit, "element");
        rules.Rename(target);
        var wanted = Required(edit, "to");
        var name =
            (Reflect.Property(target, "Name", writable: true) ?? Reflect.Property(target, "Label", writable: true))
            ?? throw new ModelError("element cannot be renamed");
        if (target.Parent is { } parent
            && ElementPaths.Children(parent)
                .FirstOrDefault(c => !ReferenceEquals(c, target) && Model.NameOf(c) == wanted) is { } sibling)
            throw new ModelError($"name '{wanted}' already exists in this parent: {NameClash.Describe(sibling)}");
        name.SetValue(target, wanted);
        if (aggregateNames.ContainsKey(target)) aggregateNames[target] = wanted;
        if (Model.NameOf(target) != wanted)
            throw new ModelError(
                ProductionRules.ConsumedClash(target, wanted)
                    ?? $"{NameClash.Taken(target, wanted)}; model renamed to '{Model.NameOf(target)}' instead of '{wanted}'");
        return true;
    }

    bool EditDelete(JsonElement edit, string label)
    {
        var target = Find(edit, "element");
        rules.Delete(target);
        if (target is OutSystems.Model.Data.IEntitySignature or OutSystems.Model.Types.IAttributeSignature)
        {
            dataDeletes.Add((label, () => DeleteData(target, edit)));
            return true;
        }

        if (FieldMappings.Is(target))
            throw new ModelError(
                $"'{Required(edit, "element")}' is a field mapping; it cannot be deleted. Change it with set and \"value\".");
        if (target is OutSystems.Model.Processes.Nodes.IProcessNode)
            ProcessDeleteReconnect(target, Required(edit, "element"));   // the nodes before it go where it went
        if (target is IActionNode)
        {
            var edges = Edges(target.Parent!).ToList();
            var incoming = edges.Where(e => ReferenceEquals(e.to, target)).ToList();
            var outgoing = edges.Where(e => ReferenceEquals(e.from, target)).ToList();
            if (incoming.Count != 1 || outgoing.Count != 1 || ReferenceEquals(outgoing[0].to, target))
                throw new ModelError("flow node deletion requires exactly one incoming and one outgoing connector");
            // A comment arrow is a note, not flow: one that points at the node goes with it.
            foreach (var (comment, arrow) in CommentArrows(target.Parent!)
                .Where(a => ReferenceEquals(Reflect.Get(a.arrow, "TargetNode"), target)).ToList())
            {
                arrow.Delete();
                Warnings.Add(
                    $"{Required(edit, "element")}: removed the comment arrow from {Model.NameOf(comment) ?? "a comment"} that pointed at it");
            }
            Connect(incoming[0].from, incoming[0].property, outgoing[0].to);
            // After the expressions of the same spec are set: a deleted node must have no reader left (checked then).
            // Not for a node without outputs: its name can be a parameter's too (`Item.Code` then reads the parameter).
            if (target is not (IAssignNode or IIfNode or ISwitchNode or IRaiseExceptionNode or IRefreshDataNode
                or IEndNode)
                && Model.NameOf(target) is { } deleted && target.Parent is { } holder)
                dataDeletes.Add((label, () => NodeReaders(holder, deleted, Required(edit, "element"))));
        }
        // Deleting a filter, sort or group of a grouped aggregate can drop its source, with no validation error.
        // Inside an aggregate, check that every other part is still there.
        var db =
            Ancestors(target).Select(a => Reflect.Get(a, "AsDatabaseAggregate")).FirstOrDefault(a => a is not null);
        var all = db is null ? new List<(object part, string what)>() : AggregateParts(db).ToList();
        if (db is not null && !all.Any(p => ReferenceEquals(p.part, target)))
            throw new ModelError(
                $"'{Required(edit, "element")}' is internal structure of an aggregate; delete its sources, joins, filters, sorts, groups or attributes instead");
        var parts = all.Where(p => !ReferenceEquals(p.part, target)).ToList();
        // A widget can take others with it (a table's header cell takes its column's row cell): note every widget of
        // the screen or block and its path first, to report what else went and which paths moved.
        var ui = target is OutSystems.Model.UI.IWidgetSignature
            ? Ancestors(target)
                .FirstOrDefault(a => a.Parent is IObjectSignature up && (up is IESpace || up.Parent is IESpace)) : null;
        var widgetsBefore =
            ui is null ? []
            : ModuleReferences.Descendants(ui)
                .Where(
                    w =>
                        w is OutSystems.Model.UI.IWidgetSignature && !ReferenceEquals(w, target)
                        && !Ancestors(w).Contains(target))
            .Select(w => (widget: w, path: WidgetPath(ui, w))).Where(x => x.path is not null).ToList();
        var targetPath = ui is null ? null : WidgetPath(ui, target);
        try { target.Delete(); }
        catch (Exception e) when (e is not ModelError)
        {
            throw new ModelError(
                $"the model could not delete '{Required(edit, "element")}' ({Innermost(e).Message}); do it in Service Studio");
        }
        if (db is not null)
        {
            HashSet<object> after;
            try { after = AggregateParts(db).Select(p => p.part).ToHashSet(); }
            catch (Exception e) when (e is not ModelError)
            {
                throw new ModelError(
                    $"deleting '{Required(edit, "element")}' left the aggregate unreadable ({Innermost(e).Message}); do it in Service Studio");
            }
            if (parts.FirstOrDefault(
                p => ((IObjectSignature)p.part).WasDeleted || !after.Contains(p.part)) is { what: { } lost })
                throw new ModelError(
                    $"deleting '{Required(edit, "element")}' would also remove {lost} (a model side effect); do it in Service Studio");
        }
        if (widgetsBefore.Count > 0)
            ReportDeletedWidgets(ui!, widgetsBefore, (target, targetPath), Required(edit, "element"));
        return true;
    }

    // What else a widget delete took with it, and which widget paths moved after it.
    void ReportDeletedWidgets(
        IObjectSignature ui,
        List<(IObjectSignature widget, string? path)> widgetsBefore,
        (IObjectSignature widget, string? path) deleted,
        string element)
    {
        var alsoGone =
            widgetsBefore.Where(
                x =>
                    x.widget.WasDeleted
                    && !widgetsBefore.Any(y => y.widget.WasDeleted && Ancestors(x.widget).Contains(y.widget)))
                        .Select(x => x.path!).ToList();
        NoteShifts(ui, widgetsBefore.Select(x => (x.widget, x.path)).Append(deleted), element);
        if (alsoGone.Count > 0)
            Change($"{element}: also removed {string.Join(", ", alsoGone)} (the model deletes them with it)");
        // The widgets whose own index moved (not the ones inside them), in screen order.
        var shifted =
            widgetsBefore.Where(x => !x.widget.WasDeleted && WidgetPath(ui, x.widget) is { } now && now != x.path)
                .ToList();
        var goneParents = alsoGone.Select(g => g[..(g.LastIndexOf('/') + 1)]).ToHashSet();
        var moved = shifted.Where(x => !shifted.Any(y => Ancestors(x.widget).Contains(y.widget)))
            .OrderBy(
                x =>
                    goneParents.Any(
                        g => x.path!.StartsWith(g, StringComparison.Ordinal) && !x.path[g.Length..].Contains('/')) ? 0
                            : 1)
            .ThenBy(
                x => x.path,
                Comparer<string?>.Create(
                    (a, b) =>
                        string.Compare(
                            System.Text.RegularExpressions.Regex.Replace(a ?? "", @"\d+", d => d.Value.PadLeft(6, '0')),
                System.Text.RegularExpressions.Regex.Replace(
                    b ?? "", @"\d+", d => d.Value.PadLeft(6, '0')), StringComparison.Ordinal)))
            .Select(x => $"{x.path} is now {WidgetPath(ui, x.widget)}").ToList();
        if (alsoGone.Count > 0 && moved.Count > 0)
            Warnings.Add(
                $"{element}: deleting it also removed {alsoGone.Count} widget{(alsoGone.Count == 1 ? "" : "s")}, so paths after them moved ({string.Join("; ", moved)}). A later edit of this spec that names one by its old path now finds another widget");
    }
}
