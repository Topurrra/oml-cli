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
    static IEnumerable<object> Elements(object? value) => value is System.Collections.IEnumerable list
        ? list.Cast<object>() : Enumerable.Empty<object>();

    void Edit(List<JsonElement>? edits)
    {
        foreach (var stage in new[] { flows, references, targets, widgets }) stage.Clear();
        var index = 0;
        foreach (var edit in edits ?? new())
        {
            var label = $"edit[{index++}]";
            if (SkipEdits.Contains(index - 1))
            {
                if (!SkippedRelink(edit, label))
                {
                    existing.Add(edit.TryGetProperty("at", out var at) ? $"widgets of {at.GetString()} (already as in the spec)"
                        : $"node {(edit.TryGetProperty("element", out var e) ? e.GetString() : label)} (already as in the spec)");
                    continue;
                }
            }
            else Try(label, () => EditOne(edit, label));
            // Finish topology before resolving the next edit, while keeping expressions last.
            foreach (var stage in new[] { flows, references, targets, widgets })
            {
                for (var i = 0; i < stage.Count; i++) Try(stage[i].label, stage[i].apply);
                stage.Clear();
            }
        }
        for (var i = 0; i < expressions.Count; i++) Try(expressions[i].label, expressions[i].apply);   // an expression may queue one more (maxLength after the binding)
        foreach (var pick in picks) Try(pick.label, pick.apply);   // after the expressions they depend on (a source record list)
        foreach (var deletion in dataDeletes) Try(deletion.label, deletion.apply);
    }

    // A replaceNode kept because its node equals the module's (SkipEdits): the review fingerprint has no connectors, so the
    // links its node gives are still made on the kept node. False when none changes.
    bool SkippedRelink(JsonElement edit, string label)
    {
        if (!edit.TryGetProperty("op", out var op) || op.GetString() != "replaceNode" || !edit.TryGetProperty("node", out var node)
            || node.ValueKind != JsonValueKind.Object || !edit.TryGetProperty("element", out var e) || e.GetString() is not { } path) return false;
        var relinked = false;
        Try(label, () =>
        {
            if (ElementPaths.Resolve(m, path, write: true) is { Parent: IObjectSignature owner } target && target is IActionNode) relinked = Relink(owner, target, node, label);
        });
        return relinked;
    }

    int nestedEdits; // replaceNode runs delete and insertNodes through EditOne: only the replaceNode itself is reported
    // Paths an earlier edit of this change emptied or moved (a delete, a column a delete took, an insert before them):
    // the widget that held each, and what happened to it. A later edit by that path would hit another widget.
    readonly Dictionary<string, (IObjectSignature who, string what)> heldBefore = new(StringComparer.Ordinal);
    readonly HashSet<IObjectSignature> addedNow = new(ReferenceEqualityComparer.Instance);

    // After an edit that removed or added widgets: which paths now name another widget.
    void NoteShifts(IObjectSignature ui, IEnumerable<(IObjectSignature widget, string? path)> before, string by)
    {
        foreach (var (w, path) in before)
        {
            if (path is null) continue;
            if (w.WasDeleted) heldBefore.TryAdd(path, (w, $"was removed by {by}"));
            else if (WidgetPath(ui, w) is { } now && now != path) heldBefore.TryAdd(path, (w, $"moved to {now} with {by}"));
        }
    }

    static IObjectSignature? UiOf(IObjectSignature w) => Ancestors(w).FirstOrDefault(a => a.Parent is IObjectSignature up && (up is IESpace || up.Parent is IESpace));

    void EditOne(JsonElement edit, string label)
    {
        var applied = true;
        string Required(string key) => edit.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()! : throw new ModelError($"'{key}' is required");
        IObjectSignature Find(string key)
        {
            var found = ElementPaths.Resolve(m, Required(key), write: true);
            // A path an earlier edit of this change moved: it meant the widget that was there.
            if (found is OutSystems.Model.UI.IWidgetSignature && UiOf(found) is { } foundUi
                && WidgetPath(foundUi, found) is { } now && heldBefore.TryGetValue(now, out var was) && !ReferenceEquals(was.who, found))
                throw new ModelError($"'{Required(key)}' named {now}, but that widget {was.what} earlier in this change; the path now names another widget ({ElementPaths.Kind(found)}{(addedNow.Contains(found) ? ", which this change added: set a new widget's values in its addWidgets entry" : "")}). {(was.who.WasDeleted ? "It is gone already: leave this edit out" : $"Name it by {WidgetPath(foundUi, was.who)} (paths in one change are read as the module is after the edits before it), or leave this edit out")}");
            return found;
        }
        T Read<T>() => JsonSerializer.Deserialize<T>(edit.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        switch (Required("op"))
        {
            case "addExceptionHandler":
            {
                var action = Find("action");
                if (!Reflect.Has(action, "CreateNode") || Reflect.Get(action, "Nodes") is null)
                    throw new ModelError("action must be an editable action or data action");
                var flow = edit.GetProperty("flow").EnumerateArray().ToList();
                if (flow.Count == 0 || !flow[0].GetProperty("kind").GetString()!.Equals("exceptionHandler", StringComparison.OrdinalIgnoreCase))
                    throw new ModelError("addExceptionHandler requires a flow starting with exceptionHandler");
                Flow(action, flow, label, connectEntry: false);
                break;
            }
            case "setAccess":
                SetAccess(Find("screen"), Read<AccessSpec>());
                break;

            case "insertNodes":
            {
                var action = Find("action");
                if (action is OutSystems.Model.Processes.IProcess process)   // a process flow (ProcessFlow.cs)
                {
                    if (edit.TryGetProperty("ifMissing", out var onceP) && onceP.ValueKind == JsonValueKind.True && edit.TryGetProperty("flow", out var wantedP)
                        && wantedP.ValueKind == JsonValueKind.Array && wantedP.EnumerateArray().All(s => ProcessNodes(process).Any(n => string.Equals(Model.NameOf(n), NodeName(s), StringComparison.OrdinalIgnoreCase))))
                    {
                        existing.Add($"nodes after {Required("after")} in {Required("action")} (already there)");
                        applied = false;
                        break;
                    }
                    ProcessInsert(process, edit, label, Required("after"));
                    break;
                }
                if (!Reflect.Has(action, "CreateNode")) throw new ModelError("action must be an editable action or data action");
                // ifMissing: a patch that may run again (a library synced every cycle) inserts only once. The flow is
                // there when each named node exists in the action, and each unnamed refresh has a refresh of its data source.
                if (edit.TryGetProperty("ifMissing", out var once) && once.ValueKind == JsonValueKind.True
                    && edit.TryGetProperty("flow", out var wanted) && wanted.ValueKind == JsonValueKind.Array && Present(action, wanted))
                {
                    existing.Add($"nodes after {Required("after")} in {Required("action")} (already there)");
                    applied = false;
                    break;
                }
                var after = ElementPaths.Resolve(action, Required("after"));
                if (after is not IActionNode) throw new ModelError("after must be a flow node" + LabelHint(action, Required("after")));
                var branch = Reflect.Property(after, "TrueTarget") is not null || Reflect.Property(after, "CycleTarget") is not null;
                var connector = edit.TryGetProperty("connector", out var c) ? c.GetString()! : branch
                    ? throw new ModelError("if/forEach requires connector: true, false, cycle or next") : "next";
                var property = ConnectorProperty(connector);
                if (Reflect.Property(after, property, writable: true) is null) throw new ModelError($"node has no '{connector}' connector");
                var outgoing = Edges(action).Where(e => ReferenceEquals(e.from, after) && e.property == property).ToList();
                if (outgoing.Count != 1) throw new ModelError("insertion requires exactly one existing outgoing connector of the selected kind");
                if (!edit.TryGetProperty("flow", out var flow) || flow.ValueKind != JsonValueKind.Array || flow.GetArrayLength() == 0)
                    throw new ModelError("insertNodes requires a nonempty flow");
                // The new nodes are placed after the node they follow when the apply ends (FlowLayout.Apply); what is below
                // them moves down by the rows they take, and nothing else moves.
                Flow(action, flow.EnumerateArray().ToList(), label, after, property, outgoing[0].to);
                // An End nothing reaches now (the inserted flow's explicit Ends are its own) goes: the model refuses one.
                var insertOwner = (IObjectSignature)action;
                targets.Add(($"{label}.end", () =>
                {
                    var edges = Edges(insertOwner).ToList();
                    foreach (var end in FlowLayout.Nodes(insertOwner).OfType<IEndNode>().Where(e => !edges.Any(x => ReferenceEquals(x.to, e))).ToList())
                        ((IObjectSignature)end).Delete();
                }
                ));
                break;
            }
            case "replaceNode":
            {
                // One flow node built again from "node" in the same place (one connector in, one out). Use it to update
                // a node of an existing flow (an Assign's values, a call's arguments) where set cannot reach. When the
                // new node equals the old one, apply keeps the old one (see Unchanged), so running it again changes nothing.
                var target = Find("element");
                if (target is OutSystems.Model.Processes.Nodes.IProcessNode)
                {
                    if (!edit.TryGetProperty("node", out var processNode) || processNode.ValueKind != JsonValueKind.Object)
                        throw new ModelError("'node' must be one process node, as in a process flow list");
                    ProcessReplace(target, processNode, label, Required("element"));
                    Change($"node {Required("element")}");
                    break;
                }
                if (target is not IActionNode || target.Parent is not IObjectSignature owner || !Reflect.Has(owner, "CreateNode"))
                    throw new ModelError("element must be a node of an editable action flow or a process (paths in 'oml tree')");
                if (!edit.TryGetProperty("node", out var node) || node.ValueKind != JsonValueKind.Object)
                    throw new ModelError("'node' must be one flow node, as in a flow list");
                // The same kind and name: the node is updated where it is. It keeps its key, so what reads its outputs stays valid.
                if (ReplaceInPlace(owner, target, node, label, out var inPlaceName))
                {
                    var was = ReviewModel.Fingerprint(m, [target]);
                    Change($"node {Required("element")}");
                    // Its connectors (next, true, false, cycle, otherwise) go where the node says, after the builder's own
                    // links. A node whose connectors change is never "already as in the spec".
                    var relinked = Relink(owner, target, node, label);
                    if (!relinked)
                        replacements.Add((int.Parse(label[5..^1], CultureInfo.InvariantCulture), was, () => inPlaceName.Length == 0 ? [target] : Elements(Reflect.Get(owner, "Nodes")).OfType<IObjectSignature>().Where(x => Model.NameOf(x) == inPlaceName && !x.WasDeleted).ToList()));
                    break;
                }
                var edges = Edges(owner).ToList();
                var incoming = edges.Where(e => ReferenceEquals(e.to, target)).ToList();
                var outgoing = edges.Where(e => ReferenceEquals(e.from, target)).ToList();
                if (incoming.Count != 1 || outgoing.Count != 1)
                    throw new ModelError("replaceNode needs a node with exactly one incoming and one outgoing connector; for others use delete and insertNodes");
                var (from, property) = ((IObjectSignature)incoming[0].from, incoming[0].property);
                var name = node.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : Model.NameOf(target);
                var before = ReviewModel.Fingerprint(m, [target]);
                nestedEdits++;
                try
                {
                    if (from is ISwitchCondition condition)
                    {
                        // A Switch branch: the new node goes on that condition's connector.
                        var successor = outgoing[0].to;
                        EditOne(JsonElement.Parse(JsonSerializer.Serialize(new { op = "delete", element = ElementPaths.PathTo(m, target) ?? Required("element") })), label);
                        Flow(owner, [node.Clone()], label, condition, "Target", successor);
                    }
                    else
                    {
                        var connector = new[] { "next", "true", "false", "cycle", "otherwise" }.First(c => ConnectorProperty(c) == property);
                        var actionPath = ElementPaths.PathTo(m, owner) ?? throw new ModelError("the action holding the node has no exact path");
                        var fromPath = ElementPaths.PathTo(owner, from) ?? throw new ModelError("the node before it has no exact path; give it a unique name");
                        EditOne(JsonElement.Parse(JsonSerializer.Serialize(new { op = "delete", element = ElementPaths.PathTo(m, target) ?? Required("element") })), label);
                        using var insert = JsonDocument.Parse($$"""{"op":"insertNodes","action":{{JsonSerializer.Serialize(actionPath)}},"after":{{JsonSerializer.Serialize(fromPath)}},"connector":"{{connector}}","flow":[{{node.GetRawText()}}]}""");
                        EditOne(insert.RootElement.Clone(), label);
                    }
                }
                finally { nestedEdits--; }
                Change($"node {Required("element")}");
                // Equal to the old node: apply runs again keeping the old one, and makes only its link changes (SkippedRelink).
                if (name is not null)
                    replacements.Add((int.Parse(label[5..^1], CultureInfo.InvariantCulture), before, () => Elements(Reflect.Get(owner, "Nodes")).OfType<IObjectSignature>().Where(x => Model.NameOf(x) == name && !x.WasDeleted).ToList()));
                break;
            }
            case "connect":
            {
                // Where a process node goes next: { "element": "Process:Approve/Review", "to": "Notify" }; a Decision names its exit with connector.
                // Start and End keep no name in the model: "Process:Approve/Start" is found through the process.
                var elementPath = Required("element");
                var slash = elementPath.LastIndexOf('/');
                var from = slash > 0 && elementPath[(slash + 1)..] is "Start" or "End" && ElementPaths.Resolve(m, elementPath[..slash], write: true) is OutSystems.Model.Processes.IProcess owningProcess
                    ? (IObjectSignature)ProcessNode(owningProcess, elementPath[(slash + 1)..]) : Find("element");
                if (from is not OutSystems.Model.Processes.Nodes.IProcessNode) throw new ModelError("connect is for process nodes; an action flow node is moved with insertNodes, replaceNode or delete");
                if (!edit.TryGetProperty("to", out var toValue) || toValue.ValueKind is not (JsonValueKind.String or JsonValueKind.Array)) throw new ModelError("'to' is required: a node name, or a list of names for branches that run at the same time");
                var tos = Names(toValue).Select(t => ProcessNode(from.Parent!, t)).ToList();
                var cn = edit.TryGetProperty("connector", out var cc) && cc.ValueKind == JsonValueKind.String ? cc.GetString() : null;
                if (tos.Count == 1) SetNext(from, tos[0], cn, label); else SetNexts(from, tos, label);
                Change($"{Required("element")} now goes to {string.Join(", ", Names(toValue))}");
                break;
            }
            case "rewrite":
            {
                // One identifier path ("Session.UserName") becomes another expression ("UserName") in every expression under the element:
                // conditions, values, arguments, assignments (both sides). String literals, dates, comments and members of another path are
                // not touched. With the other expressions, after every variable of the spec exists.
                var target = Find("element");
                var from = Required("from").Trim();
                var to = Required("to");
                if (!System.Text.RegularExpressions.Regex.IsMatch(from, @"^[A-Za-z_]\w*(\.[A-Za-z_]\w*)*$")) throw new ModelError("'from' must be an identifier path such as Session.UserName");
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
                var hits = expressions.Where(e => TextOf(e) is var t && t.Length > 0 && ExpressionText.ReplacePath(t, from, to) != t).ToList();
                if (hits.Count == 0) { existing.Add($"{Required("element")} (no {from} left)"); applied = false; break; }
                Defer(target, ($"{label}.rewrite", () => { foreach (var e in hits) e.Text = ExpressionText.ReplacePath(TextOf(e), from, to); }));
                Change($"{Required("element")}: {from} -> {to} in {hits.Count} expression(s)");
                break;
            }
            case "repoint":
            {
                // The same Execute node calls another action: it keeps its place, name and key, so `Node.Output` keeps its
                // text. The arguments are set again by parameter name; nothing is dropped without a refusal.
                var target = Find("element");
                if (target is not (IExecuteServerActionNode or IExecuteClientActionNode) || target.Parent is not IObjectSignature owner || !Reflect.Has(owner, "CreateNode"))
                    throw new ModelError("element must be an Execute (action call) node of an editable action flow (paths in 'oml tree')");
                var wanted = Required("action");
                var (callee, client) = Callee(owner, wanted);
                if (Reflect.Get(target, "Action") is { } current && Equals(current, callee))
                {
                    existing.Add($"node {Required("element")} (already calls {wanted})");
                    applied = false;
                    break;
                }
                if (client != (target is IExecuteClientActionNode))
                    throw new ModelError($"'{wanted}' is {(client ? "a client" : "a server")} action and '{Required("element")}' is an Execute {(client ? "Server" : "Client")} Action node; build the call again with replaceNode");
                var old = new Dictionary<string, string>();
                foreach (var argument in Elements(Reflect.Get(target, "Arguments")))
                {
                    var text = (Reflect.Get(argument, "Value") as IExpression)?.Text ?? "";
                    if (text.Length == 0) continue;
                    string parameter;
                    try { parameter = Reflect.Get(argument, "Parameter") is { } p ? Model.NameOf(p) ?? "" : ""; }
                    catch (Exception e) when (e is System.Reflection.TargetInvocationException or NullReferenceException) { parameter = ""; }
                    if (parameter.Length == 0)
                        throw new ModelError($"refused: an argument of '{Required("element")}' ({text}) has no readable parameter; build the call again with replaceNode");
                    if (FieldMappings.Suffix(argument) is { Length: > 0 } mappings)
                        throw new ModelError($"refused: argument {parameter}{mappings} of '{Required("element")}' has per-field record mappings, which repoint does not carry over; build the call again with replaceNode");
                    old[parameter] = text;
                }
                var inputs = Elements(Reflect.Get(callee, "InputParameters")).ToList();
                if (old.Keys.FirstOrDefault(k => !inputs.Any(i => Model.NameOf(i) == k)) is { } lost)
                    throw new ModelError($"refused: '{wanted}' has no input '{lost}' for the argument {lost} = {old[lost]} of '{Required("element")}'; repoint to an action with that input, or change the call with replaceNode");
                if (inputs.Where(i => Reflect.Get(i, "IsMandatory") is true).Select(i => Model.NameOf(i)).FirstOrDefault(k => k is not null && !old.ContainsKey(k)) is { } missing)
                    throw new ModelError($"refused: '{wanted}' has a mandatory input '{missing}' and '{Required("element")}' has no argument for it; change the call with replaceNode");
                var name = Model.NameOf(target);
                // Setting Action creates the new Arguments; their values are set in the expression pass (skill §9).
                Reflect.Property(target, "Action", writable: true)!.SetValue(target, callee);
                if (name is not null && Model.NameOf(target) != name) Reflect.Property(target, "Name", writable: true)!.SetValue(target, name);
                var args = JsonSerializer.SerializeToElement(old);
                Defer(target, ($"{label}.args", () => Arguments(target, args)));
                break;
            }
            case "addWidgets":
            {
                var screen = Find("screen");
                var parent = edit.TryGetProperty("parent", out var p) ? ElementPaths.Resolve(screen, p.GetString()!) : screen;
                var area = edit.TryGetProperty("area", out var a) ? a.GetString()! : "children";
                var container = area == "children" ? Content(parent) : Reflect.Get(parent, area)
                    ?? throw new ModelError($"no content area '{area}'");
                var handlers = Elements(Reflect.Get(screen, "ScreenActions")).ToDictionary(x => Model.NameOf(x)!, x => x);
                var old = Elements(Reflect.Get(container, "Widgets")).ToList();
                var index = edit.TryGetProperty("index", out var ix) ? ix.GetInt32() : old.Count;
                if (index < 0 || index > old.Count) throw new ModelError($"index must be between 0 and {old.Count}");
                var added = new List<object>();
                var siblingsBefore = old.OfType<IObjectSignature>().Select(w => (widget: w, path: WidgetPath(screen, w))).ToList();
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
                addedNow.UnionWith(added.OfType<IObjectSignature>().SelectMany(a => ModuleReferences.Descendants(a).Prepend(a)));
                NoteShifts(screen, siblingsBefore, $"addWidgets in {(edit.TryGetProperty("parent", out var pp) ? pp.GetString() : Required("screen"))}");
                break;
            }
            case "replaceWidgets":
            {
                // The element at "at" stays (its name, style and events); every widget inside it is replaced.
                var at = Find("at");
                var screen = new[] { at }.Concat(Ancestors(at)).FirstOrDefault(o => o is OutSystems.Model.UI.IScreenSignature or OutSystems.Model.UI.IBlockSignature or OutSystems.Model.UI.IEmail)
                    ?? throw new ModelError("'at' must be the path of a screen, block or email, or of a widget or placeholder inside one");
                var area = edit.TryGetProperty("area", out var a) ? a.GetString()! : "children";
                var container = area != "children" ? Reflect.Get(at, area) ?? throw new ModelError($"no content area '{area}'")
                    : ReferenceEquals(at, screen) ? screen : Content(at);
                if (!edit.TryGetProperty("widgets", out var given) || given.ValueKind != JsonValueKind.Array) throw new ModelError("'widgets' must be an array of widgets");
                if (screen is OutSystems.Model.UI.IEmail) foreach (var w in given.EnumerateArray()) EmailWidget(w);
                if (Reflect.Get(container, "Widgets") is not System.Collections.IEnumerable current || !Reflect.Has(container, "CreateWidget"))
                    throw new ModelError($"'{Required("at")}' holds no widgets; set 'at' to a screen, block, email, widget or placeholder (paths in 'oml tree')");
                var old = current.OfType<IObjectSignature>().ToList();
                var (broken, rebound) = WidgetUsages(old, WidgetNames(given));
                if (broken.Count > 0)
                    throw new ModelError($"refused: replaceWidgets at '{Required("at")}' would break what uses the widgets it removes: {string.Join("; ", broken)}. "
                        + "Change those usages first (edits set or delete), or replace a smaller part with a deeper \"at\"."
                        + (old.Any(w => ElementPaths.Kind(w).Contains("Placeholder", StringComparison.Ordinal))
                            ? " Screens fill this block's Placeholders, so those count as used: replace a widget inside the block that holds no Placeholder, or change single widgets with set on their paths (oml tree)." : ""));
                // A removed Label's link to its input, unless a new Label in "widgets" names the same target.
                var links = old.SelectMany(ProductionRules.Walk).Select(w => (label: w, target: Reflect.Get(w, "TargetWidget") as IObjectSignature))
                    .Where(l => l.target is not null).Select(l => (label: Model.NameOf(l.label) ?? "a Label", target: Model.NameOf(l.target!) ?? "")).ToList();
                var targets = WidgetNames(given, "targetWidget");
                foreach (var (labelName, targetName) in links.Where(l => !targets.Contains(l.target)))
                    Warnings.Add($"replaceWidgets at '{Required("at")}' removed the Label {labelName}, which pointed at {targetName}; no new Label has \"targetWidget\": \"{targetName}\", so that input lost its label link (screen readers use it)");
                // Widgets lists nested widgets too: the fingerprint walks from the top ones.
                var oldSet = old.ToHashSet(ReferenceEqualityComparer.Instance);
                // At a screen, its layout (a block instance with placeholders) goes too, unless the new widgets bring it back.
                if (ReferenceEquals(container, screen))
                    foreach (var layout in old.Where(w => !Ancestors(w).Any(oldSet.Contains) && ElementPaths.Kind(w).Contains("BlockInstance", StringComparison.Ordinal)
                                 && old.Any(c => Ancestors(c).Contains(w) && ElementPaths.Kind(c).Contains("Placeholder", StringComparison.Ordinal))))
                    {
                        var source = Reflect.Get(layout, "SourceBlock") is { } b ? Model.NameOf(b) : null;
                        if (source is not null && WidgetNames(given, "sourceBlock").Any(n => n.EndsWith(source, StringComparison.OrdinalIgnoreCase))) continue;
                        var placeholder = old.FirstOrDefault(c => Ancestors(c).Contains(layout) && ElementPaths.Kind(c).Contains("Placeholder", StringComparison.Ordinal));
                        var layoutPath = ElementPaths.Segment(layout, (IObjectSignature)screen);
                        var placeholderPath = placeholder?.Parent is IObjectSignature owner && ReferenceEquals(owner, layout) ? "/" + ElementPaths.Segment(placeholder, layout) : "/<placeholder>";
                        Warnings.Add($"replaceWidgets at '{Required("at")}' removed the layout {source ?? layoutPath}: the screen has no layout now. "
                            + $"To keep it, replace inside its placeholder instead: \"at\": \"{Required("at")}/{layoutPath}{placeholderPath}\".");
                    }
                var fingerprint = ReviewModel.Fingerprint(m, old.Where(w => !Ancestors(w).Any(oldSet.Contains)));
                foreach (var w in old) rules.Delete(w);
                foreach (var w in old) w.Delete();
                var handlers = Elements(Reflect.Get(screen, "ScreenActions")).ToDictionary(x => Model.NameOf(x)!, x => x);
                var made = new List<IObjectSignature>();
                foreach (var widget in given.EnumerateArray()) if (Widget(container, widget, label, handlers) is IObjectSignature w) made.Add(w);
                // An expression finds the new widget by name; it must be the same kind, or Name.Valid, Name.Id ... change meaning.
                var now = made.SelectMany(ProductionRules.Walk).Where(w => Model.NameOf(w) is not null).GroupBy(w => Model.NameOf(w)!).ToDictionary(g => g.Key, g => g.First());
                var retyped = rebound.Where(r => !now.TryGetValue(r.name, out var w) || ElementPaths.Kind(w) != r.kind)
                    .Select(r => now.TryGetValue(r.name, out var w)
                        ? $"{r.name} was {Article(r.kind)} {r.kind}, now {Article(ElementPaths.Kind(w))} {ElementPaths.Kind(w)}; used by {r.users}"
                        : $"{r.name} was {Article(r.kind)} {r.kind} and no new widget has that name; used by {r.users}").ToList();
                if (retyped.Count > 0)
                    throw new ModelError($"refused: replaceWidgets at '{Required("at")}' gives a used widget name to another kind of widget: {string.Join("; ", retyped)}. Keep the kind; if the new kind is intended, rename the widget or update the usages in the same spec.");
                replacements.Add((int.Parse(label[5..^1], CultureInfo.InvariantCulture), fingerprint, () => made));
                // One entry per element, however the spec writes its path (Home/Box, MainFlow/Home/Box).
                if (replacedAt.Add(at)) Change($"widgets of {Required("at")}");
                break;
            }
            case "addVariables":
            {
                var action = Find("action");
                var s = Read<ActionSpec>();
                Variables(action, "CreateInputParameter", s.Inputs, label);
                Variables(action, "CreateOutputParameter", s.Outputs, label);
                Variables(action, "CreateLocalVariable", s.Locals, label);
                break;
            }
            case "addParts": ScreenParts(Find("screen"), Read<ScreenSpec>(), label); break;
            case "addToAggregate":
            {
                // Adds to an existing aggregate with the creation keys. Change or remove its parts with set and delete.
                var aggregate = Find("aggregate");
                if (Reflect.Get(aggregate, "AsDatabaseAggregate") is null) throw new ModelError("aggregate must be the path of an aggregate, such as Action/GetOrders or Screen/GetOrders");
                if (edit.EnumerateObject().Select(p => p.Name).FirstOrDefault(k => k is not ("op" or "aggregate") && (!QueryKeys.Contains(k) || k is "name" or "maxRecords" or "fetch" or "onAfterFetch" or "timeout" or "cacheInMinutes")) is { } other)
                    throw new ModelError($"addToAggregate does not take '{other}'; change aggregate properties with set");
                Aggregate(aggregate, edit, label);
                break;
            }
            case "setArgs":
            {
                var node = Find("element");
                if (!edit.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Object) throw new ModelError("'args' must be an object of parameter name to expression");
                Defer(node, ($"{label}.args", () => Arguments(node, args)));
                break;
            }
            case "add": AddOp(edit, label); break;
            case "remove": RemoveOp(edit, label); break;
            case "move": MoveOp(edit, label); break;
            case "set":
            {
                var target = Find("element");
                // A block instance's input by Argument[n]: the index is the model's order, which describe does not show
                // (it lists inputs by name), so a guess saves silently on another input. setArgs names the input.
                if (ElementPaths.Kind(target) == "Argument" && target.Parent is OutSystems.Model.UI.IWidgetSignature instance
                    && Reflect.Get(target, "Parameter") is { } parameter && Model.NameOf(parameter) is { } input)
                {
                    var value = edit.GetProperty("properties").EnumerateObject().Select(p => p.Value).FirstOrDefault();
                    var element = Required("element");
                    var ready = new System.Text.Json.Nodes.JsonObject
                    {
                        ["op"] = "setArgs",
                        ["element"] = element[..element.LastIndexOf('/')],
                        ["args"] = new System.Text.Json.Nodes.JsonObject { [input] = value.ValueKind == JsonValueKind.Undefined ? "" : System.Text.Json.Nodes.JsonNode.Parse(value.GetRawText()) }
                    };
                    throw new ModelError($"'{element}' is the input {input} of {Model.NameOf(instance) ?? ElementPaths.Kind(instance)}; set a block input by its name with setArgs. This edit does it: {ready.ToJsonString()}");
                }
                CheckSetType(target, edit, Required("element"));
                foreach (var prop in edit.GetProperty("properties").EnumerateObject())
                    if (WrongPlace(target, prop.Name) is { } elsewhere) throw new ModelError(elsewhere);
                foreach (var prop in edit.GetProperty("properties").EnumerateObject())
                {
                    var p = prop;
                    // {"find": "...", "replace": "..."}: one exact part of the property's text changed (a long expression);
                    // the find must match once, else the edit is refused with the count.
                    if (p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("find", out var find) && p.Value.TryGetProperty("replace", out var replaceWith))
                    {
                        // Text and expressions only: another value's ToString (an element reference, a number) is no text to edit.
                        var currentValue = Reflect.Get(target, p.Name);
                        var declared = Reflect.Property(target, p.Name)?.PropertyType;
                        if (currentValue is not (null or string or IExpression) && !ModelTypes.IsTextLike(currentValue.GetType()) || declared is not null && !ModelTypes.IsTextLike(declared))
                            throw new ModelError($"{p.Name}: find and replace change a text or an expression, and {p.Name} is {ModelTypes.Short(declared ?? currentValue!.GetType())}: set its whole value");
                        var current = currentValue switch { IExpression x => x.Text, string t => t, var other => other?.ToString() } ?? "";
                        var wanted = find.GetString() ?? "";
                        var count = ModelTypes.Occurrences(current, wanted);
                        if (count != 1)
                            throw new ModelError($"{p.Name}: find matches {count} times in its text (it must match once); give a longer find, or set the whole value");
                        var replaced = current.Replace(wanted, replaceWith.GetString() ?? "");
                        var root = JsonElement.Parse(JsonSerializer.Serialize(new Dictionary<string, string> { [p.Name] = replaced }));
                        p = root.EnumerateObject().First();
                    }
                    rules.Set(target, p.Name, p.Value);
                    if (p.Name.Equals("name", StringComparison.OrdinalIgnoreCase)) throw new ModelError("use rename to change names");
                    // At once, not with the expressions: a later edit (replaceWidgets) must see the new target.
                    if (p.Name.Equals("targetWidget", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                        TargetWidget(target, p.Value.GetString()!);
                    // An aggregate's or data action's On After Fetch: a screen action of its screen or block, as in a spec.
                    else if (p.Name.Equals("onAfterFetch", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String
                             && Reflect.Property(target, "OnAfterFetch") is not null)
                        AfterFetch(target, p.Value.GetString(), label);
                    // A widget's HTML attributes: each named attribute is added or its value replaced; others stay.
                    else if (p.Name.Equals("attributes", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object)
                        Attributes(target, p.Value, label);
                    // A widget event (onClick, onChange, ...): a screen action of the same screen or block, else a screen to go to,
                    // as when the widget is created. The old handler stays in the module.
                    else if (target is OutSystems.Model.UI.IWidgetSignature && p.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                             && p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Object && Reflect.Property(target, p.Name) is not null)
                        WidgetEventEdit(target, p.Name, p.Value, label);
                    else Queue(label, m, target, p.Name, p.Value);
                }
                break;
            }
            case "rename":
            {
                var target = Find("element");
                rules.Rename(target);
                var wanted = Required("to");
                var name = (Reflect.Property(target, "Name", writable: true) ?? Reflect.Property(target, "Label", writable: true)) ?? throw new ModelError("element cannot be renamed");
                if (target.Parent is { } parent && ElementPaths.Children(parent).FirstOrDefault(c => !ReferenceEquals(c, target) && Model.NameOf(c) == wanted) is { } sibling)
                    throw new ModelError($"name '{wanted}' already exists in this parent: {NameClash.Describe(sibling)}");
                name.SetValue(target, wanted);
                if (aggregateNames.ContainsKey(target)) aggregateNames[target] = wanted;
                if (Model.NameOf(target) != wanted) throw new ModelError(ProductionRules.ConsumedClash(target, wanted) ?? $"{NameClash.Taken(target, wanted)}; model renamed to '{Model.NameOf(target)}' instead of '{wanted}'");
                break;
            }
            case "delete":
            {
                var target = Find("element");
                rules.Delete(target);
                if (target is OutSystems.Model.Data.IEntitySignature or OutSystems.Model.Types.IAttributeSignature)
                {
                    dataDeletes.Add((label, () => DeleteData(target, edit)));
                    break;
                }

                if (FieldMappings.Is(target))
                    throw new ModelError($"'{Required("element")}' is a field mapping; it cannot be deleted. Change it with set and \"value\".");
                if (target is OutSystems.Model.Processes.Nodes.IProcessNode) ProcessDeleteReconnect(target, Required("element"));   // the nodes before it go where it went
                if (target is IActionNode)
                {
                    var edges = Edges(target.Parent!).ToList();
                    var incoming = edges.Where(e => ReferenceEquals(e.to, target)).ToList();
                    var outgoing = edges.Where(e => ReferenceEquals(e.from, target)).ToList();
                    if (incoming.Count != 1 || outgoing.Count != 1 || ReferenceEquals(outgoing[0].to, target))
                        throw new ModelError("flow node deletion requires exactly one incoming and one outgoing connector");
                    // A comment arrow is a note, not flow: one that points at the node goes with it.
                    foreach (var (comment, arrow) in CommentArrows(target.Parent!).Where(a => ReferenceEquals(Reflect.Get(a.arrow, "TargetNode"), target)).ToList())
                    {
                        arrow.Delete();
                        Warnings.Add($"{Required("element")}: removed the comment arrow from {Model.NameOf(comment) ?? "a comment"} that pointed at it");
                    }
                    Connect(incoming[0].from, incoming[0].property, outgoing[0].to);
                    // After the expressions of the same spec are set: a deleted node must have no reader left (checked then).
                    // Not for a node without outputs: its name can be a parameter's too (`Item.Code` then reads the parameter).
                    if (target is not (IAssignNode or IIfNode or ISwitchNode or IRaiseExceptionNode or IRefreshDataNode or IEndNode)
                        && Model.NameOf(target) is { } deleted && target.Parent is { } holder)
                        dataDeletes.Add((label, () => NodeReaders(holder, deleted, Required("element"))));
                }
                // Deleting a filter, sort or group of a grouped aggregate can drop its source, with no validation error.
                // Inside an aggregate, check that every other part is still there.
                var db = Ancestors(target).Select(a => Reflect.Get(a, "AsDatabaseAggregate")).FirstOrDefault(a => a is not null);
                var all = db is null ? new List<(object part, string what)>() : AggregateParts(db).ToList();
                if (db is not null && !all.Any(p => ReferenceEquals(p.part, target)))
                    throw new ModelError($"'{Required("element")}' is internal structure of an aggregate; delete its sources, joins, filters, sorts, groups or attributes instead");
                var parts = all.Where(p => !ReferenceEquals(p.part, target)).ToList();
                // A widget can take others with it (a table's header cell takes its column's row cell): note every widget of
                // the screen or block and its path first, to report what else went and which paths moved.
                var ui = target is OutSystems.Model.UI.IWidgetSignature
                    ? Ancestors(target).FirstOrDefault(a => a.Parent is IObjectSignature up && (up is IESpace || up.Parent is IESpace)) : null;
                var widgetsBefore = ui is null ? [] : ModuleReferences.Descendants(ui).Where(w => w is OutSystems.Model.UI.IWidgetSignature && !ReferenceEquals(w, target) && !Ancestors(w).Contains(target))
                    .Select(w => (widget: w, path: WidgetPath(ui, w))).Where(x => x.path is not null).ToList();
                var targetPath = ui is null ? null : WidgetPath(ui, target);
                try { target.Delete(); }
                catch (Exception e) when (e is not ModelError)
                {
                    throw new ModelError($"the model could not delete '{Required("element")}' ({Innermost(e).Message}); do it in Service Studio");
                }
                if (db is not null)
                {
                    HashSet<object> after;
                    try { after = AggregateParts(db).Select(p => p.part).ToHashSet(); }
                    catch (Exception e) when (e is not ModelError)
                    {
                        throw new ModelError($"deleting '{Required("element")}' left the aggregate unreadable ({Innermost(e).Message}); do it in Service Studio");
                    }
                    if (parts.FirstOrDefault(p => ((IObjectSignature)p.part).WasDeleted || !after.Contains(p.part)) is { what: { } lost })
                        throw new ModelError($"deleting '{Required("element")}' would also remove {lost} (a model side effect); do it in Service Studio");
                }
                if (widgetsBefore.Count > 0)
                {
                    var alsoGone = widgetsBefore.Where(x => x.widget.WasDeleted && !widgetsBefore.Any(y => y.widget.WasDeleted && Ancestors(x.widget).Contains(y.widget))).Select(x => x.path!).ToList();
                    NoteShifts(ui!, widgetsBefore.Select(x => (x.widget, x.path)).Append((target, targetPath)), Required("element"));
                    if (alsoGone.Count > 0) Change($"{Required("element")}: also removed {string.Join(", ", alsoGone)} (the model deletes them with it)");
                    // The widgets whose own index moved (not the ones inside them), in screen order.
                    var shifted = widgetsBefore.Where(x => !x.widget.WasDeleted && WidgetPath(ui!, x.widget) is { } now && now != x.path).ToList();
                    var goneParents = alsoGone.Select(g => g[..(g.LastIndexOf('/') + 1)]).ToHashSet();
                    var moved = shifted.Where(x => !shifted.Any(y => Ancestors(x.widget).Contains(y.widget)))
                        .OrderBy(x => goneParents.Any(g => x.path!.StartsWith(g, StringComparison.Ordinal) && !x.path[g.Length..].Contains('/')) ? 0 : 1)
                        .ThenBy(x => x.path, Comparer<string?>.Create((a, b) => string.Compare(System.Text.RegularExpressions.Regex.Replace(a ?? "", @"\d+", d => d.Value.PadLeft(6, '0')),
                            System.Text.RegularExpressions.Regex.Replace(b ?? "", @"\d+", d => d.Value.PadLeft(6, '0')), StringComparison.Ordinal)))
                        .Select(x => $"{x.path} is now {WidgetPath(ui!, x.widget)}").ToList();
                    if (alsoGone.Count > 0 && moved.Count > 0)
                        Warnings.Add($"{Required("element")}: deleting it also removed {alsoGone.Count} widget{(alsoGone.Count == 1 ? "" : "s")}, so paths after them moved ({string.Join("; ", moved)}). A later edit of this spec that names one by its old path now finds another widget");
                }
                break;
            }
            default: throw new ModelError($"unknown edit op '{Required("op")}'");
        }
        created.Add(label);
        if (applied && nestedEdits == 0 && EditReport(edit) is { } report) Change(report);
    }

    // A setting set on the element that does not carry it, naming the one that does (as the code does, SpecCode.WrongPlace):
    // a local's length, Max Length or Mandatory (the widget bound to it), a variable's label, a widget's default (its
    // variable's). Null when the property belongs there.
    static string? WrongPlace(IObjectSignature target, string key)
    {
        var kind = ElementPaths.Kind(target);
        var name = Model.NameOf(target);
        if (kind.Contains("LocalVariable", StringComparison.Ordinal) || kind.Contains("InputParameter", StringComparison.Ordinal) && key.ToLowerInvariant() is not ("mandatory" or "ismandatory"))   // an input has Mandatory (IsMandatory)
        {
            var what = kind.Contains("LocalVariable", StringComparison.Ordinal) ? "a local" : "an input";
            var owner = Ancestors(target).FirstOrDefault(o => o is OutSystems.Model.UI.IScreenSignature || Inspect.IsBlock(o));
            var widgets = owner is null ? [] : ProductionRules.Walk(owner).Where(o => o is OutSystems.Model.UI.IWidgetSignature
                && Reflect.Get(o, "Variable") is OutSystems.Model.IExpression e && e.Text.Trim() == name).Select(o => Model.NameOf(o) ?? ElementPaths.Kind(o)).ToList();
            var at = widgets.Count > 0 ? ": " + string.Join(", ", widgets) : "";
            switch (key.ToLowerInvariant())
            {
                case "length" or "maxlength": return $"{name}: {what} has no length; the limit is the maxLength of the widget bound to it{at}";
                case "mandatory" or "ismandatory": return $"{name}: {what} has no Mandatory; it is the mandatory of the widget bound to it{at}";
                case "label": return $"{name}: {what} has no label (an entity or structure attribute has); the text the screen shows is a Label widget";
            }
        }
        if (target is OutSystems.Model.UI.IWidgetSignature && key.ToLowerInvariant() is "default" or "defaultvalue")
            return $"{name ?? kind}: a widget has no default; the value it shows first is the default of the variable bound to it"
                + (Reflect.Get(target, "Variable") is OutSystems.Model.IExpression { Text.Length: > 0 } v ? $": {v.Text}" : "");
        return null;
    }

    // What an applied edit changed, for the report's `changed`. replaceNode and replaceWidgets report themselves.
    static string? EditReport(JsonElement edit)
    {
        string Text(string key) => edit.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        return Text("op") switch
        {
            "insertNodes" => $"nodes after {Text("after")} in {Text("action")}",
            "addExceptionHandler" => $"exception handler in {Text("action")}",
            "setAccess" => $"access of {Text("screen")}",
            "addWidgets" => $"widgets added to {(Text("parent").Length > 0 ? Text("screen") + "/" + Text("parent") : Text("screen"))}",
            "addVariables" => $"variables of {Text("action")}",
            "addParts" => $"parts of {Text("screen")}",
            "addToAggregate" => $"aggregate {Text("aggregate")}",
            "setArgs" => $"arguments of {Text("element")}",
            "set" => $"{Text("element")}: {string.Join(", ", edit.GetProperty("properties").EnumerateObject().Select(p => p.Name))}",
            "rename" => $"{Text("element")} renamed to {Text("to")}",
            "add" => $"{(Text("type").Length > 0 ? Text("type") : Text("factory"))} {Text("name")} added to {(Text("parent").Length > 0 ? Text("parent") : "the module")}".Replace("  ", " "),
            "remove" => $"{Text("element")} removed",
            "move" => $"{Text("element")} moved",
            "delete" => $"{Text("element")} deleted",
            "repoint" => $"node {Text("element")} now calls {Text("action")}",
            "rewrite" => $"{Text("element")}: {Text("from")} -> {Text("to")}",
            "connect" => $"{Text("element")} now goes to {(edit.TryGetProperty("to", out var t) && t.ValueKind == JsonValueKind.Array ? string.Join(", ", t.EnumerateArray().Select(x => x.GetString())) : Text("to"))}",
            _ => null,
        };
    }

    // replaceNode on a node of the same kind and name. The keys the spec gives are set on the node; an "assign" replaces
    // its rows; next, true, false and cycle reconnect it. False when the node must be built again (another kind or name,
    // another called action, or a kind with inner structure).
    // The replaceNode edits (by index) whose Ajax Refresh widget could not be set: never "unchanged" (their problem is reported).
    readonly HashSet<int> widgetMissing = new();

    bool ReplaceInPlace(IObjectSignature owner, IObjectSignature target, JsonElement node, string label, out string name)
    {
        name = node.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : Model.NameOf(target) ?? "";
        if (name != (Model.NameOf(target) ?? "") || !node.TryGetProperty("kind", out var k) || k.ValueKind != JsonValueKind.String) return false;
        var kind = k.GetString()!;
        if (kind.ToLowerInvariant() is "aggregate" or "sql" or "switch" or "exceptionhandler" or "comment" or "sendemail" or "triggerevent" or "start" or "end") return false;
        if (kind.Equals("execute", StringComparison.OrdinalIgnoreCase))
        {
            if (target is not (IExecuteServerActionNode or IExecuteClientActionNode)) return false;
            if (!node.TryGetProperty("action", out var called) || called.ValueKind != JsonValueKind.String) return false;
            if (Reflect.Get(target, "Action") is not { } current || called.GetString()!.Split('.')[^1] != Model.NameOf(current)) return false;
        }
        else
        {
            Type type;
            try { type = NodeType(kind); } catch (ModelError) { return false; }
            if (!type.IsInstanceOfType(target)) return false;
        }
        var nodeName = name;
        var where = $"{label}/{nodeName}";
        if (node.TryGetProperty("assign", out var assign) && assign.ValueKind == JsonValueKind.Object)
            Defer(target, ($"{where}.assign", () =>
            {
                var rows = Elements(Reflect.Get(target, "Assignments")).OfType<IObjectSignature>().ToList();
                var wanted = assign.EnumerateObject().ToList();
                // The same variables in the same order: each row is kept, and only a value whose text changed is set. A
                // value set again is parsed again (the model refuses some forms it holds, such as a list literal) and takes
                // the spec's spacing, so an unchanged one stays as it is (see Arguments).
                if (rows.Count == wanted.Count && rows.Zip(wanted).All(p => SameExpression(Describe.Expr(p.First, "Variable"), p.Second.Name)))
                {
                    foreach (var (row, a) in rows.Zip(wanted))
                        if (!SameExpression(Describe.Expr(row, "Value"), a.Value.GetString())) Reflect.Call(row, "SetValue", a.Value.GetString());
                    return;
                }
                foreach (var row in rows) row.Delete();
                foreach (var a in assign.EnumerateObject())
                {
                    var assignment = Reflect.Call(target, "CreateAssignment")!;
                    Reflect.Call(assignment, "SetVariable", a.Name);
                    Reflect.Call(assignment, "SetValue", a.Value.GetString());
                }
            }
            ));
        if (target is IExecuteServerActionNode or IExecuteClientActionNode && node.TryGetProperty("args", out var arguments))
            Defer(target, ($"{where}.args", () => Arguments(target, arguments)));
        if (kind.Equals("javaScript", StringComparison.OrdinalIgnoreCase))
        {
            List<VarSpec>? Vars(string key) => node.TryGetProperty(key, out var v)
                ? JsonSerializer.Deserialize<List<VarSpec>>(v.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) : null;
            ReuseVariables(target, where, null, ("inputs", "InputParameters", "CreateInputParameter", Vars("inputs")), ("outputs", "OutputParameters", "CreateOutputParameter", Vars("outputs")));
        }
        QueryNode(owner, target, node, kind, where);
        // An Ajax Refresh's widget is a reference to a widget, set by name after every widget exists (as the builder does).
        var ajax = target is OutSystems.Model.Logic.Nodes.IAjaxRefreshNode;
        if (ajax && node.TryGetProperty("widget", out var refreshed) && refreshed.ValueKind == JsonValueKind.String
            && refreshed.GetString() is { } widgetName && !(Reflect.Get(target, "WidgetOrWebBlock") is { } refreshing && Model.NameOf(refreshing) == widgetName))
            Defer(target, ($"{where}.widget", () =>
            {
                try { AjaxTarget(target, widgetName); }
                catch (ModelError) { widgetMissing.Add(int.Parse(label[5..^1], CultureInfo.InvariantCulture)); throw; }
            }
            ));
        foreach (var p in node.EnumerateObject().Where(p => !FlowKeys.Contains(p.Name) && !(ajax && p.Name == "widget"))) Queue(where, m, target, p.Name, p.Value);
        foreach (var (key, property) in new[] { ("next", "Target"), ("true", "TrueTarget"), ("false", "FalseTarget"), ("cycle", "CycleTarget") })
            if (node.TryGetProperty(key, out var to) && to.ValueKind == JsonValueKind.String)
            {
                if (Reflect.Property(target, property, writable: true) is null) throw new ModelError($"node has no '{key}' connector");
                var wanted = to.GetString()!;
                var end = wanted == "End" ? NearestEnd(owner, target) ?? throw new ModelError($"{name}: this flow has no End node to connect to") : null;
                targets.Add(($"{where}.{key}", () => Connect(target, property, end ?? NodeNamed(owner, wanted, nodeName))));
            }
        return true;
    }

    // replaceNode's connector keys on a node changed in place: each that names another node than the one it goes to now is
    // connected there (End: the End nearest to the node). True when any connector changes.
    bool Relink(IObjectSignature owner, IObjectSignature target, JsonElement node, string label)
    {
        var any = false;
        foreach (var key in new[] { "next", "true", "false", "cycle", "otherwise" })
        {
            if (!node.TryGetProperty(key, out var to) || to.ValueKind != JsonValueKind.String || to.GetString() is not { Length: > 0 } wanted) continue;
            var property = ConnectorProperty(key);
            if (Reflect.Property(target, property) is null)
                throw new ModelError($"'{key}': a {ElementPaths.Kind(target)} has no {key} connector");
            if (GoesTo(Reflect.Get(target, property), wanted)) continue;
            any = true;
            targets.Add(($"{label}.{key}", () =>
            {
                var destination = wanted.Equals("End", StringComparison.OrdinalIgnoreCase)
                    ? NearestEnd(owner, target) ?? throw new ModelError("this flow has no End node to connect to")
                    : NodeNamed(owner, wanted, label);
                Connect(target, property, destination);
            }
            ));
            Change($"node {ElementPaths.PathTo(m, target) ?? Model.NameOf(target)}: {key} goes to {wanted}");
        }
        return any;
    }

    // A connector's node as a replaceNode link names it: End, or the node's name.
    static bool GoesTo(object? now, string wanted) =>
        wanted.Equals("End", StringComparison.OrdinalIgnoreCase) ? now is IEndNode : now is not null && Model.NameOf(now) == wanted;

    // A node without a name of its own shows a label (describe: "ForEach[0] (label ClaimsList)"). An edit that names the
    // label is told the path to write instead.
    static string LabelHint(IObjectSignature owner, string wanted)
    {
        var root = owner;
        while (root.Parent is IObjectSignature up) root = up;
        var hits = Elements(Reflect.Get(owner, "Nodes")).OfType<IObjectSignature>()
            .Where(x => string.IsNullOrEmpty(Model.NameOf(x)) && Reflect.Get(x, "DisplayName") as string == wanted)
            .Select(x => ElementPaths.PathTo(root, x)?.Split('/')[^1]).Where(p => p is not null).ToList();
        return hits.Count == 0 ? "" : $": '{wanted}' is the label of {string.Join(", ", hits)}, a node without a name; write its path: '{hits[0]}'";
    }

    static object NodeNamed(IObjectSignature owner, string wanted, string from)
    {
        var hits = Elements(Reflect.Get(owner, "Nodes")).Where(x => Model.NameOf(x) == wanted).ToList();
        if (hits.Count == 0 && NodeAtPath(owner, wanted) is { } atPath) hits.Add(atPath);   // a node without a name: by its path
        if (hits.Count != 1) throw new ModelError(hits.Count == 0 ? $"{from}: no node named '{wanted}'" + LabelHint(owner, wanted) : $"ambiguous node target '{wanted}'");
        return hits[0] is IExceptionHandlerNode or ICommentNode ? throw new ModelError($"{from}: cannot connect to an exception handler or comment") : hits[0];
    }

    // The End node reached first from a node, following connectors: the End of the main path from a node on the main
    // path, and the handler's End from a node in a handler. Null when no End is reachable.
    internal static object? NearestEnd(IObjectSignature action, object from)
    {
        List<(object from, object to, string property)> edges;
        try { edges = Edges(action).ToList(); } catch (ModelError) { return null; }
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance) { from };
        var pending = new Queue<object>([from]);
        while (pending.TryDequeue(out var node))
        {
            if (node is IEndNode) return node;
            // A Switch branch starts at the condition, which belongs to the Switch node.
            foreach (var e in edges.Where(e => ReferenceEquals(e.from is ISwitchCondition c ? c.Parent : e.from, node)))
                if (seen.Add(e.to)) pending.Enqueue(e.to);
        }
        return null;
    }

    // What uses the widgets a replaceWidgets removes, from outside them. An expression finds a widget by name, so a new
    // widget with the same name (and kind, checked after the build) keeps it working: those are "rebound". Any other
    // reference (a Label's target widget, ...) points at the old widget itself and always breaks.
    (List<string> broken, List<(string name, string kind, string users)> rebound) WidgetUsages(List<IObjectSignature> removed, HashSet<string> kept)
    {
        var inside = removed.SelectMany(ProductionRules.Walk).ToHashSet();
        var broken = new SortedSet<string>(StringComparer.Ordinal);
        var rebound = new List<(string, string, string)>();
        foreach (var widget in inside)
        {
            if (Reflect.Property(widget, "Referers") is null) throw new ModelError($"cannot safely inspect usages of {widget.GetType().Name} on this build");
            var users = Elements(Reflect.Get(widget, "Referers")).OfType<IObjectSignature>()
                .Where(u => !u.WasDeleted && !inside.Contains(u) && !Ancestors(u).Any(inside.Contains)).ToList();
            if (users.Count == 0) continue;
            var name = Model.NameOf(widget) ?? ElementPaths.Kind(widget);
            var expressions = users.Where(u => u is IExpression).Select(UsagePath).Distinct().Order(StringComparer.Ordinal).ToList();
            var references = users.Where(u => u is not IExpression).Select(UsagePath).Distinct().Order(StringComparer.Ordinal).ToList();
            if (references.Count > 0)
                broken.Add($"{name} is the target of {string.Join(", ", references)} (a reference to this widget itself, which a new widget of the same name does not take over; first point it at another widget, for a Label with set \"targetWidget\": \"<name>\")");
            if (expressions.Count == 0) continue;
            if (Model.NameOf(widget) is { } kept1 && kept.Contains(kept1)) rebound.Add((kept1, ElementPaths.Kind(widget), string.Join(", ", expressions)));
            else broken.Add($"{name} (used by {string.Join(", ", expressions)}): keep a widget of the same name and kind in \"widgets\"");
        }
        return (broken.ToList(), rebound);
    }

    // The node or widget a usage belongs to, as newErrors name owners (the named path, then Kind[index] when it has no
    // name), when that path means it alone; else the shortest path that does (an unnamed widget's index path may not).
    string UsagePath(IObjectSignature user)
    {
        var real = new[] { user }.Concat(Ancestors(user)).FirstOrDefault(o => o is IActionNode or OutSystems.Model.UI.IWidgetSignature)
            ?? new[] { user }.Concat(Ancestors(user)).FirstOrDefault(o => Model.NameOf(o) is not null) ?? user;
        var named = Model.OwnerName(real) ?? "";
        return ElementPaths.Best(m, real, Model.NameOf(real) is not null || real.Parent is null ? named : $"{Model.OwnerName(real.Parent)}/{ElementPaths.Segment(real, real.Parent)}");
    }

    static string Article(string word) => "AEIOU".Contains(char.ToUpperInvariant(word[0])) ? "an" : "a";

    // The names a widget spec gives (or the values of another key, such as targetWidget), at any depth.
    static HashSet<string> WidgetNames(JsonElement spec, string key = "name")
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) Walk(x);
            if (e.ValueKind != JsonValueKind.Object) return;
            if (e.TryGetProperty("type", out _) && e.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.String) names.Add(n.GetString()!);
            foreach (var p in e.EnumerateObject()) Walk(p.Value);
        }
        Walk(spec);
        return names;
    }

    // The parts of an aggregate that its result depends on. A grouped aggregate also has a source for the group
    // itself; its Source getter throws, and it is not a part a person added, so it is left out.
    static IEnumerable<(object part, string what)> AggregateParts(object db)
    {
        foreach (var s in Elements(Reflect.Get(db, "Sources")))
        {
            object? source;
            try { source = Reflect.Get(s, "Source"); }
            catch (System.Reflection.TargetInvocationException e) when (e.InnerException is InvalidCastException) { continue; }
            yield return (s, $"its source {Model.NameOf(source!)}");
        }
        foreach (var (key, what, text) in new[] { ("Joins", "join", "Condition"), ("Filters", "filter", "Condition"), ("FiltersInGroupBy", "group filter", "Condition"),
                     ("Sorts", "sort", "Attribute"), ("SortsInGroupBy", "group sort", "Attribute"), ("GroupByAttributes", "group", null),
                     ("AggregateAttributes", "aggregate attribute", null), ("CalculatedAttributes", "calculated attribute", null),
                     ("CalculatedAttributesInGroupBy", "group calculated attribute", null) })
            foreach (var p in Elements(Reflect.Get(db, key)))
                yield return (p, $"its {what} {(text is null ? Model.NameOf(p) : (Reflect.Get(p, text) as IExpression)?.Text)}");
    }

    static Exception Innermost(Exception e)
    {
        while (e.InnerException is not null) e = e.InnerException;
        return e;
    }

    // A widget's path from its screen or block, as edits take it (Screen/... , the shortest exact form inside).
    static string? WidgetPath(IObjectSignature ui, IObjectSignature w) =>
        ElementPaths.PathTo(ui, w) is { } inner ? Model.NameOf(ui) + "/" + inner : null;

    static IEnumerable<IObjectSignature> Ancestors(IObjectSignature o)
    {
        for (var p = o.Parent; p is not null; p = p.Parent) yield return p;
    }

    // ifMissing: every named node of the flow exists in the action, and every unnamed refresh has a refresh of its source.
    static bool Present(IObjectSignature action, JsonElement flow)
    {
        var nodes = Elements(Reflect.Get(action, "Nodes")).OfType<IObjectSignature>().ToList();
        var any = false;
        foreach (var step in flow.EnumerateArray())
        {
            // The model stores no name on an End node: after a save they are all "End", so an End says nothing here.
            if (step.TryGetProperty("kind", out var stepKind) && stepKind.ValueKind == JsonValueKind.String && stepKind.GetString()!.Equals("end", StringComparison.OrdinalIgnoreCase)) continue;
            if (step.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
            {
                if (!nodes.Any(x => Model.NameOf(x) == name.GetString())) return false;
                any = true;
            }
            else if (step.TryGetProperty("dataSource", out var source) && source.ValueKind == JsonValueKind.String)
            {
                if (!nodes.OfType<IRefreshDataNode>().Any(x => Reflect.Get(x, "DataSource") is { } ds && Model.NameOf(ds) == source.GetString())) return false;
                any = true;
            }
            else return false; // a node it cannot recognize: insert it
        }
        return any;
    }

    static string ConnectorProperty(string connector) => connector.ToLowerInvariant() switch
    {
        "true" => "TrueTarget",
        "false" => "FalseTarget",
        "cycle" => "CycleTarget",
        "next" or "sequence" => "Target",
        "otherwise" => "OtherwiseTarget",
        _ => throw new ModelError($"unknown connector '{connector}'"),
    };

    // The flow connectors of an action. A comment's arrows are notes: they are not edges (see CommentArrows).
    static IEnumerable<(object from, object to, string property)> Edges(IObjectSignature action)
    {
        foreach (var node in Elements(Reflect.Get(action, "Nodes")).OfType<IObjectSignature>().Where(n => n is not ICommentNode))
        {
            var parts = node.Children.Concat(Elements(Reflect.Get(node, "Connectors")).OfType<IObjectSignature>()).Distinct().ToList();
            // A Switch condition keeps its connector in Link: the edge is the condition, rewired through its Target.
            var links = parts.Select(p => Reflect.Get(p, "Link")).Where(l => l is not null).ToHashSet(ReferenceEqualityComparer.Instance);
            foreach (var edge in parts.Where(p => !links.Contains(p)))
            {
                if (edge is ISwitchCondition)
                {
                    if ((Reflect.Get(edge, "Link") ?? edge) is { } link && Reflect.Get(link, "TargetNode") is { } branch) yield return (edge, branch, "Target");
                    continue;
                }
                if (Reflect.Get(edge, "SourceNode") is not { } from || Reflect.Get(edge, "TargetNode") is not { } to) continue;
                string property;
                try { property = ConnectorProperty(edge.GetType().Name); }
                catch (ModelError)
                {
                    throw new ModelError($"flow node '{Model.NameOf(node)}' in {Model.OwnerName(action)} has a connector of type '{edge.GetType().Name}' that oml does not know; "
                        + "change this flow in Service Studio");
                }
                yield return (from, to, property);
            }
        }
    }

    static IEnumerable<(IObjectSignature comment, IObjectSignature arrow)> CommentArrows(IObjectSignature action) =>
        Elements(Reflect.Get(action, "Nodes")).OfType<ICommentNode>()
            .SelectMany(c => Elements(Reflect.Get(c, "Connectors")).OfType<IObjectSignature>().Select(a => ((IObjectSignature)c, a)));

    // A node's outputs are read by name (`Node.List`, `Node.Count`) in expressions anywhere in its action, in the
    // field mappings of arguments and assignments too. Deleting the node would leave those without a source.
    void NodeReaders(IObjectSignature action, string node, string path)
    {
        var readers = FieldMappings.Expressions(action).Where(e => FieldMappings.Reads(e.text, node))
            .Select(e => $"{ElementPaths.PathTo(m, e.owner) ?? Model.OwnerName(e.owner)} ({e.text})").Distinct().Order(StringComparer.Ordinal).ToList();
        if (readers.Count > 0)
            throw new ModelError($"refused: cannot delete '{path}': {readers.Count} expression{(readers.Count == 1 ? " still reads" : "s still read")} its outputs: {string.Join("; ", readers)}"
                + ". Change them first (set), then delete the node.");
    }
}
