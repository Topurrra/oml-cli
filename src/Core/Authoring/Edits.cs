using System.Globalization;
using System.Text.Json;
using OmlCli.Core.Checks;
using OmlCli.Core.Inspection;
using OmlCli.Core.Reviews;
using OmlCli.Core.Specs;
using OmlCli.Core.Visuals;
using OmlCli.Shared;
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
                    existing.Add(
                        edit.TryGetProperty("at", out var at) ? $"widgets of {at.GetString()} (already as in the spec)"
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

    // A replaceNode kept because its node equals the module's (SkipEdits): the review fingerprint has no connectors, so
    // the links its node gives are still made on the kept node. False when none changes.
    bool SkippedRelink(JsonElement edit, string label)
    {
        if (!edit.TryGetProperty("op", out var op) || op.GetString() != "replaceNode"
            || !edit.TryGetProperty("node", out var node)
            || node.ValueKind != JsonValueKind.Object || !edit.TryGetProperty("element", out var e)
                || e.GetString() is not { } path) return false;
        var relinked = false;
        Try(label, () =>
        {
            if (ElementPaths.Resolve(m, path, write: true) is { Parent: IObjectSignature owner } target
                && target is IActionNode) relinked = Relink(owner, target, node, label);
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
            else if (WidgetPath(ui, w) is { } now && now != path)
                heldBefore.TryAdd(path, (w, $"moved to {now} with {by}"));
        }
    }

    static IObjectSignature? UiOf(IObjectSignature w) =>
        Ancestors(w).FirstOrDefault(a => a.Parent is IObjectSignature up && (up is IESpace || up.Parent is IESpace));

    void EditOne(JsonElement edit, string label)
    {
        var applied = true;
        switch (Required(edit, "op"))
        {
            case "addExceptionHandler": applied = EditAddExceptionHandler(edit, label); break;
            case "setAccess":
                SetAccess(Find(edit, "screen"), Read<AccessSpec>(edit));
                break;
            case "insertNodes": applied = EditInsertNodes(edit, label); break;
            case "replaceNode": applied = EditReplaceNode(edit, label); break;
            case "connect": applied = EditConnect(edit, label); break;
            case "rewrite": applied = EditRewrite(edit, label); break;
            case "repoint": applied = EditRepoint(edit, label); break;
            case "addWidgets": applied = EditAddWidgets(edit, label); break;
            case "replaceWidgets": applied = EditReplaceWidgets(edit, label); break;
            case "addVariables": applied = EditAddVariables(edit, label); break;
            case "addParts": ScreenParts(Find(edit, "screen"), Read<ScreenSpec>(edit), label); break;
            case "addToAggregate": applied = EditAddToAggregate(edit, label); break;
            case "setArgs": applied = EditSetArgs(edit, label); break;
            case "add": AddOp(edit, label); break;
            case "remove": RemoveOp(edit, label); break;
            case "move": MoveOp(edit, label); break;
            case "set": applied = EditSet(edit, label); break;
            case "rename": applied = EditRename(edit, label); break;
            case "delete": applied = EditDelete(edit, label); break;
            default: throw new ModelError($"unknown edit op '{Required(edit, "op")}'");
        }
        created.Add(label);
        if (applied && nestedEdits == 0 && EditReport(edit) is { } report) Change(report);
    }

    static string Required(JsonElement edit, string key) =>
        edit.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
        ? v.GetString()! : throw new ModelError($"'{key}' is required");

    IObjectSignature Find(JsonElement edit, string key)
    {
        var found = ElementPaths.Resolve(m, Required(edit, key), write: true);
        // A path an earlier edit of this change moved: it meant the widget that was there.
        if (found is OutSystems.Model.UI.IWidgetSignature && UiOf(found) is { } foundUi
            && WidgetPath(foundUi, found) is { } now && heldBefore.TryGetValue(now, out var was)
                && !ReferenceEquals(was.who, found))
            throw new ModelError(
                $"'{Required(edit, key)}' named {now}, but that widget {was.what} earlier in this change; the path now names another widget ({ElementPaths.Kind(found)}{(addedNow.Contains(found) ? ", which this change added: set a new widget's values in its addWidgets entry" : "")}). {(was.who.WasDeleted ? "It is gone already: leave this edit out" : $"Name it by {WidgetPath(foundUi, was.who)} (paths in one change are read as the module is after the edits before it), or leave this edit out")}");
        return found;
    }

    static T Read<T>(JsonElement edit) => JsonSerializer.Deserialize<T>(edit.GetRawText(), JsonOutput.CaseInsensitive)!;

    // A setting set on the element that does not carry it, naming the one that does (as the code does,
    // SpecCode.WrongPlace): a local's length, Max Length or Mandatory (the widget bound to it), a variable's label, a
    // widget's default (its variable's). Null when the property belongs there.
    static string? WrongPlace(IObjectSignature target, string key)
    {
        var kind = ElementPaths.Kind(target);
        var name = Model.NameOf(target);
        if (kind.Contains("LocalVariable", StringComparison.Ordinal)
            || kind.Contains("InputParameter", StringComparison.Ordinal)
            && key.ToLowerInvariant() is not ("mandatory" or "ismandatory"))   // an input has Mandatory (IsMandatory)
        {
            var what = kind.Contains("LocalVariable", StringComparison.Ordinal) ? "a local" : "an input";
            var owner =
                Ancestors(target).FirstOrDefault(o => o is OutSystems.Model.UI.IScreenSignature || Inspect.IsBlock(o));
            var widgets =
                owner is null ? [] : ProductionRules.Walk(owner).Where(o => o is OutSystems.Model.UI.IWidgetSignature
                && Reflect.Get(o, "Variable") is OutSystems.Model.IExpression e && e.Text.Trim() == name)
                    .Select(o => Model.NameOf(o) ?? ElementPaths.Kind(o)).ToList();
            var at = widgets.Count > 0 ? ": " + string.Join(", ", widgets) : "";
            switch (key.ToLowerInvariant())
            {
                case "length" or "maxlength":
                    return $"{name}: {what} has no length; the limit is the maxLength of the widget bound to it{at}";
                case "mandatory" or "ismandatory":
                    return $"{name}: {what} has no Mandatory; it is the mandatory of the widget bound to it{at}";
                case "label":
                    return $"{name}: {what} has no label (an entity or structure attribute has); the text the screen shows is a Label widget";
            }
        }
        if (target is OutSystems.Model.UI.IWidgetSignature && key.ToLowerInvariant() is "default" or "defaultvalue")
            return $"{name ?? kind}: a widget has no default; the value it shows first is the default of the variable bound to it"
                + (Reflect.Get(target, "Variable") is OutSystems.Model.IExpression { Text.Length: > 0 } v
                    ? $": {v.Text}" : "");
        return null;
    }

    // What an applied edit changed, for the report's `changed`. replaceNode and replaceWidgets report themselves.
    static string? EditReport(JsonElement edit)
    {
        string Text(string key) =>
            edit.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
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

    // replaceNode on a node of the same kind and name. The keys the spec gives are set on the node; an "assign"
    // replaces its rows; next, true, false and cycle reconnect it. False when the node must be built again (another
    // kind or name, another called action, or a kind with inner structure).
    // The replaceNode edits (by index) whose Ajax Refresh widget could not be set: never "unchanged" (their problem is
    // reported).
    readonly HashSet<int> widgetMissing = new();

    bool ReplaceInPlace(
        IObjectSignature owner, IObjectSignature target, JsonElement node, string label, out string name)
    {
        name =
            node.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()!
            : Model.NameOf(target) ?? "";
        if (name != (Model.NameOf(target) ?? "") || !node.TryGetProperty("kind", out var k)
            || k.ValueKind != JsonValueKind.String) return false;
        var kind = k.GetString()!;
        if (kind.ToLowerInvariant(
            ) is "aggregate" or "sql" or "switch" or "exceptionhandler" or "comment" or "sendemail" or "triggerevent"
                or "start" or "end") return false;
        if (kind.Equals("execute", StringComparison.OrdinalIgnoreCase))
        {
            if (target is not (IExecuteServerActionNode or IExecuteClientActionNode)) return false;
            if (!node.TryGetProperty("action", out var called) || called.ValueKind != JsonValueKind.String)
                return false;
            if (Reflect.Get(target, "Action") is not { } current
                || called.GetString()!.Split('.')[^1] != Model.NameOf(current)) return false;
        }
        else
        {
            Type type;
            try { type = NodeType(kind); } catch (ModelError) { return false; }   // an unknown kind is reported where the node is built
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
                // value set again is parsed again (the model refuses some forms it holds, such as a list literal) and
                // takes the spec's spacing, so an unchanged one stays as it is (see Arguments).
                if (rows.Count == wanted.Count
                    && rows.Zip(wanted).All(p => SameExpression(Describe.Expr(p.First, "Variable"), p.Second.Name)))
                {
                    foreach (var (row, a) in rows.Zip(wanted))
                        if (!SameExpression(Describe.Expr(row, "Value"), a.Value.GetString()))
                            Reflect.Call(row, "SetValue", a.Value.GetString());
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
        if (target is IExecuteServerActionNode or IExecuteClientActionNode
            && node.TryGetProperty("args", out var arguments))
            Defer(target, ($"{where}.args", () => Arguments(target, arguments)));
        if (kind.Equals("javaScript", StringComparison.OrdinalIgnoreCase))
        {
            List<VarSpec>? Vars(string key) => node.TryGetProperty(key, out var v)
                ? JsonSerializer.Deserialize<List<VarSpec>>(v.GetRawText(), JsonOutput.CaseInsensitive) : null;
            ReuseVariables(
                target,
                where,
                null,
                ("inputs", "InputParameters", "CreateInputParameter", Vars("inputs")),
                ("outputs", "OutputParameters", "CreateOutputParameter", Vars("outputs")));
        }
        QueryNode(owner, target, node, kind, where);
        // An Ajax Refresh's widget is a reference to a widget, set by name after every widget exists (as the builder
        // does).
        var ajax = target is OutSystems.Model.Logic.Nodes.IAjaxRefreshNode;
        if (ajax && node.TryGetProperty("widget", out var refreshed) && refreshed.ValueKind == JsonValueKind.String
            && refreshed.GetString() is { } widgetName
                && !(Reflect.Get(target, "WidgetOrWebBlock") is { } refreshing
                && Model.NameOf(refreshing) == widgetName))
            Defer(target, ($"{where}.widget", () =>
            {
                try { AjaxTarget(target, widgetName); }
                catch (ModelError) { widgetMissing.Add(int.Parse(label[5..^1], CultureInfo.InvariantCulture)); throw; }
            }
            ));
        foreach (var p in node.EnumerateObject()
            .Where(p => !FlowKeys.Contains(p.Name) && !(ajax && p.Name == "widget")))
                Queue(where, m, target, p.Name, p.Value);
        foreach (var (key, property) in new[]
        {
            ("next", "Target"),
            ("true", "TrueTarget"),
            ("false", "FalseTarget"),
            ("cycle", "CycleTarget")
        })
            if (node.TryGetProperty(key, out var to) && to.ValueKind == JsonValueKind.String)
            {
                if (Reflect.Property(target, property, writable: true) is null)
                    throw new ModelError($"node has no '{key}' connector");
                var wanted = to.GetString()!;
                var end =
                    wanted == "End" ? NearestEnd(owner, target)
                    ?? throw new ModelError($"{name}: this flow has no End node to connect to") : null;
                targets.Add(
                    ($"{where}.{key}", () => Connect(target, property, end ?? NodeNamed(owner, wanted, nodeName))));
            }
        return true;
    }

    // replaceNode's connector keys on a node changed in place: each that names another node than the one it goes to now
    // is connected there (End: the End nearest to the node). True when any connector changes.
    bool Relink(IObjectSignature owner, IObjectSignature target, JsonElement node, string label)
    {
        var any = false;
        foreach (var key in new[] { "next", "true", "false", "cycle", "otherwise" })
        {
            if (!node.TryGetProperty(key, out var to) || to.ValueKind != JsonValueKind.String
                || to.GetString() is not { Length: > 0 } wanted) continue;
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
        wanted.Equals("End", StringComparison.OrdinalIgnoreCase) ? now is IEndNode : now is not null
            && Model.NameOf(now) == wanted;

    // A node without a name of its own shows a label (describe: "ForEach[0] (label ClaimsList)"). An edit that names
    // the label is told the path to write instead.
    static string LabelHint(IObjectSignature owner, string wanted)
    {
        var root = owner;
        while (root.Parent is IObjectSignature up) root = up;
        var hits = Elements(Reflect.Get(owner, "Nodes")).OfType<IObjectSignature>()
            .Where(x => string.IsNullOrEmpty(Model.NameOf(x)) && Reflect.Get(x, "DisplayName") as string == wanted)
            .Select(x => ElementPaths.PathTo(root, x)?.Split('/')[^1]).Where(p => p is not null).ToList();
        return hits.Count == 0 ? ""
            : $": '{wanted}' is the label of {string.Join(", ", hits)}, a node without a name; write its path: '{hits[0]}'";
    }

    static object NodeNamed(IObjectSignature owner, string wanted, string from)
    {
        var hits = Elements(Reflect.Get(owner, "Nodes")).Where(x => Model.NameOf(x) == wanted).ToList();
        if (hits.Count == 0 && NodeAtPath(owner, wanted) is { } atPath) hits.Add(atPath);   // a node without a name: by its path
        if (hits.Count != 1)
            throw new ModelError(
                hits.Count == 0 ? $"{from}: no node named '{wanted}'" + LabelHint(owner, wanted)
                    : $"ambiguous node target '{wanted}'");
        return hits[0] is IExceptionHandlerNode or ICommentNode
            ? throw new ModelError($"{from}: cannot connect to an exception handler or comment") : hits[0];
    }

    // The End node reached first from a node, following connectors: the End of the main path from a node on the main
    // path, and the handler's End from a node in a handler. Null when no End is reachable.
    internal static object? NearestEnd(IObjectSignature action, object from)
    {
        List<(object from, object to, string property)> edges;
        try { edges = Edges(action).ToList(); } catch (ModelError) { return null; }   // an action whose flow cannot be read reaches no End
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
    (List<string> broken, List<(string name, string kind, string users)> rebound) WidgetUsages(
        List<IObjectSignature> removed, HashSet<string> kept)
    {
        var inside = removed.SelectMany(ProductionRules.Walk).ToHashSet();
        var broken = new SortedSet<string>(StringComparer.Ordinal);
        var rebound = new List<(string, string, string)>();
        foreach (var widget in inside)
        {
            if (Reflect.Property(widget, "Referers") is null)
                throw new ModelError($"cannot safely inspect usages of {widget.GetType().Name} on this build");
            var users = Elements(Reflect.Get(widget, "Referers")).OfType<IObjectSignature>()
                .Where(u => !u.WasDeleted && !inside.Contains(u) && !Ancestors(u).Any(inside.Contains)).ToList();
            if (users.Count == 0) continue;
            var name = Model.NameOf(widget) ?? ElementPaths.Kind(widget);
            var expressions =
                users.Where(u => u is IExpression).Select(UsagePath).Distinct().Order(StringComparer.Ordinal).ToList();
            var references =
                users.Where(u => u is not IExpression).Select(UsagePath).Distinct().Order(StringComparer.Ordinal)
                    .ToList();
            if (references.Count > 0)
                broken.Add(
                    $"{name} is the target of {string.Join(", ", references)} (a reference to this widget itself, which a new widget of the same name does not take over; first point it at another widget, for a Label with set \"targetWidget\": \"<name>\")");
            if (expressions.Count == 0) continue;
            if (Model.NameOf(widget) is { } kept1 && kept.Contains(kept1))
                rebound.Add((kept1, ElementPaths.Kind(widget), string.Join(", ", expressions)));
            else
                broken.Add(
                    $"{name} (used by {string.Join(", ", expressions)}): keep a widget of the same name and kind in \"widgets\"");
        }
        return (broken.ToList(), rebound);
    }

    // The node or widget a usage belongs to, as newErrors name owners (the named path, then Kind[index] when it has no
    // name), when that path means it alone; else the shortest path that does (an unnamed widget's index path may not).
    string UsagePath(IObjectSignature user)
    {
        var real = new[]
        {
            user
        }.Concat(Ancestors(user)).FirstOrDefault(o => o is IActionNode or OutSystems.Model.UI.IWidgetSignature)
            ?? new[] { user }.Concat(Ancestors(user)).FirstOrDefault(o => Model.NameOf(o) is not null) ?? user;
        var named = Model.OwnerName(real) ?? "";
        return ElementPaths.Best(
            m,
            real,
            Model.NameOf(real) is not null || real.Parent is null ? named
                : $"{Model.OwnerName(real.Parent)}/{ElementPaths.Segment(real, real.Parent)}");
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
            if (e.TryGetProperty("type", out _) && e.TryGetProperty(key, out var n)
                && n.ValueKind == JsonValueKind.String) names.Add(n.GetString()!);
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
            catch (System.Reflection.TargetInvocationException e) when (e.InnerException is InvalidCastException)
            {
                continue;
            }
            yield return (s, $"its source {Model.NameOf(source!)}");
        }
        foreach (var (key, what, text) in new[] { ("Joins", "join", "Condition"), ("Filters", "filter", "Condition"), (
            "FiltersInGroupBy", "group filter", "Condition"),
                     ("Sorts", "sort", "Attribute"), ("SortsInGroupBy", "group sort", "Attribute"), (
                         "GroupByAttributes", "group", null),
                     ("AggregateAttributes", "aggregate attribute", null), (
                         "CalculatedAttributes", "calculated attribute", null),
                     ("CalculatedAttributesInGroupBy", "group calculated attribute", null) })
            foreach (var p in Elements(Reflect.Get(db, key)))
                yield return (
                    p, $"its {what} {(text is null ? Model.NameOf(p) : (Reflect.Get(p, text) as IExpression)?.Text)}");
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

    // ifMissing: every named node of the flow exists in the action, and every unnamed refresh has a refresh of its
    // source.
    static bool Present(IObjectSignature action, JsonElement flow)
    {
        var nodes = Elements(Reflect.Get(action, "Nodes")).OfType<IObjectSignature>().ToList();
        var any = false;
        foreach (var step in flow.EnumerateArray())
        {
            // The model stores no name on an End node: after a save they are all "End", so an End says nothing here.
            if (step.TryGetProperty("kind", out var stepKind) && stepKind.ValueKind == JsonValueKind.String
                && stepKind.GetString()!.Equals("end", StringComparison.OrdinalIgnoreCase)) continue;
            if (step.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
            {
                if (!nodes.Any(x => Model.NameOf(x) == name.GetString())) return false;
                any = true;
            }
            else if (step.TryGetProperty("dataSource", out var source) && source.ValueKind == JsonValueKind.String)
            {
                if (!nodes.OfType<IRefreshDataNode>()
                    .Any(x => Reflect.Get(x, "DataSource") is { } ds && Model.NameOf(ds) == source.GetString()))
                        return false;
                any = true;
            }
            else return false; // a node it cannot recognize: insert it
        }
        return any;
    }

    static readonly string[] ConnectorNames = ["next", "true", "false", "cycle", "otherwise"];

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
        foreach (var node in Elements(Reflect.Get(action, "Nodes")).OfType<IObjectSignature>()
            .Where(n => n is not ICommentNode))
        {
            var parts =
                node.Children.Concat(Elements(Reflect.Get(node, "Connectors")).OfType<IObjectSignature>()).Distinct()
                    .ToList();
            // A Switch condition keeps its connector in Link: the edge is the condition, rewired through its Target.
            var links =
                parts.Select(p => Reflect.Get(p, "Link")).Where(l => l is not null)
                    .ToHashSet(ReferenceEqualityComparer.Instance);
            foreach (var edge in parts.Where(p => !links.Contains(p)))
            {
                if (edge is ISwitchCondition)
                {
                    if ((Reflect.Get(edge, "Link") ?? edge) is { } link
                        && Reflect.Get(link, "TargetNode") is { } branch) yield return (edge, branch, "Target");
                    continue;
                }
                if (Reflect.Get(edge, "SourceNode") is not { } from || Reflect.Get(edge, "TargetNode") is not { } to)
                    continue;
                string property;
                try { property = ConnectorProperty(edge.GetType().Name); }
                catch (ModelError)
                {
                    throw new ModelError(
                        $"flow node '{Model.NameOf(node)}' in {Model.OwnerName(action)} has a connector of type '{edge.GetType().Name}' that oml does not know; "
                        + "change this flow in Service Studio");
                }
                yield return (from, to, property);
            }
        }
    }

    static IEnumerable<(IObjectSignature comment, IObjectSignature arrow)> CommentArrows(IObjectSignature action) =>
        Elements(Reflect.Get(action, "Nodes")).OfType<ICommentNode>()
            .SelectMany(
                c =>
                    Elements(Reflect.Get(c, "Connectors")).OfType<IObjectSignature>()
                        .Select(a => ((IObjectSignature)c, a)));

    // A node's outputs are read by name (`Node.List`, `Node.Count`) in expressions anywhere in its action, in the
    // field mappings of arguments and assignments too. Deleting the node would leave those without a source.
    void NodeReaders(IObjectSignature action, string node, string path)
    {
        var readers = FieldMappings.Expressions(action).Where(e => FieldMappings.Reads(e.text, node))
            .Select(e => $"{ElementPaths.PathTo(m, e.owner) ?? Model.OwnerName(e.owner)} ({e.text})").Distinct()
                .Order(StringComparer.Ordinal).ToList();
        if (readers.Count > 0)
            throw new ModelError(
                $"refused: cannot delete '{path}': {readers.Count} expression{(readers.Count == 1 ? " still reads" : "s still read")} its outputs: {string.Join("; ", readers)}"
                + ". Change them first (set), then delete the node.");
    }
}
