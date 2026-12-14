using System.Text.Json;

namespace OmlCli.Specs;

sealed partial class SpecChecker
{
    void Widgets(JsonElement list, string path)
    {
        var i = 0;
        foreach (var w in list.EnumerateArray())
        {
            var at = Item(path, i++);
            if (w.ValueKind != JsonValueKind.Object) { Expect(at, "an object", w); continue; }
            if (!w.TryGetProperty("type", out var type)) Add(at, "missing required key 'type'");
            else if (type.ValueKind != JsonValueKind.String) Expect(Key(at, "type"), "a string", type);
            // Expressions a widget carries: an Expression's value, an If's condition, a BlockInstance's argument
            // values.
            var wType = type.ValueKind == JsonValueKind.String ? type.GetString()! : "";
            if (wType.Equals("Expression", StringComparison.OrdinalIgnoreCase)
                && w.TryGetProperty("value", out var value))
                Expression(Key(at, "value"), value);
            else if (wType.Equals("If", StringComparison.OrdinalIgnoreCase)
                && w.TryGetProperty("condition", out var cond))
                Expression(Key(at, "condition"), cond);
            else if (wType.Equals("BlockInstance", StringComparison.OrdinalIgnoreCase)
                && w.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object)
                foreach (var a in args.EnumerateObject())
                    if (a.Value.ValueKind == JsonValueKind.String) Expression(Key(Key(at, "args"), a.Name), a.Value);
            if (w.TryGetProperty("children", out var children))
            {
                if (children.ValueKind != JsonValueKind.Array) Expect(Key(at, "children"), "an array", children);
                else Widgets(children, Key(at, "children"));
            }
            if (w.TryGetProperty("placeholders", out var holders) && holders.ValueKind == JsonValueKind.Object)
                foreach (var h in holders.EnumerateObject())
                {
                    if (h.Value.ValueKind != JsonValueKind.Array)
                        Expect(Key(Key(at, "placeholders"), h.Name), "an array", h.Value);
                    else Widgets(h.Value, Key(Key(at, "placeholders"), h.Name));
                }
        }
    }

    void Flow(JsonElement list, string path, bool process, bool targets)
    {
        var kinds = process ? SpecShapes.ProcessKinds.Concat(SpecShapes.NodeKinds).ToArray() : SpecShapes.NodeKinds;
        var nodes = new List<(JsonElement node, string at, string name)>();
        var seen = new HashSet<string>();
        var i = 0;
        foreach (var n in list.EnumerateArray())
        {
            var at = Item(path, i++);
            if (n.ValueKind != JsonValueKind.Object) { Expect(at, "an object", n); continue; }
            string? kind = null;
            if (!n.TryGetProperty("kind", out var k)) Add(at, "missing required key 'kind'");
            else if (k.ValueKind != JsonValueKind.String) Expect(Key(at, "kind"), "a string", k);
            else if (!kinds.Contains(kind = k.GetString()!, StringComparer.OrdinalIgnoreCase))
                Add(
                    Key(at, "kind"),
                    $"unknown node kind '{kind}'{Suggest(kind, kinds)}. Other kinds resolve as I<Kind>Node; see 'oml spec model-types \"OutSystems.Model.Logic.Nodes.I*Node\"'.");
            if (kind is not null && SpecShapes.NodeRequired.TryGetValue(kind, out var required) && !process)
                foreach (var key in required.Where(r => !n.TryGetProperty(r, out _)))
                    Add(at, $"missing required key '{key}' for kind '{kind}'");
            if (n.TryGetProperty("name", out var nm) && nm.ValueKind != JsonValueKind.String)
                Expect(Key(at, "name"), "a string", nm);
            if (n.TryGetProperty("assign", out var assign) && assign.ValueKind != JsonValueKind.Object)
                Expect(Key(at, "assign"), "an object", assign);
            if (kind?.Equals("aggregate", StringComparison.OrdinalIgnoreCase) == true) Query(n, at);

            // Expressions a node carries: an if's condition, assignment values and argument values of any node.
            if (kind?.Equals("if", StringComparison.OrdinalIgnoreCase) == true
                && n.TryGetProperty("condition", out var cond))
                Expression(Key(at, "condition"), cond);
            if (n.TryGetProperty("assign", out var assignValues) && assignValues.ValueKind == JsonValueKind.Object)
                foreach (var a in assignValues.EnumerateObject())
                    if (a.Value.ValueKind == JsonValueKind.String) Expression(Key(Key(at, "assign"), a.Name), a.Value);
            if (n.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object)
                foreach (var a in args.EnumerateObject())
                    if (a.Value.ValueKind == JsonValueKind.String) Expression(Key(Key(at, "args"), a.Name), a.Value);

            // A node's name defaults to its kind; an execute node's to the called action.
            var hasName = nm.ValueKind == JsonValueKind.String;
            var name = hasName ? nm.GetString()!
                : kind is null ? "" : kind.Equals("execute", StringComparison.OrdinalIgnoreCase)
                    && n.TryGetProperty("action", out var act) && act.ValueKind == JsonValueKind.String
                    ? act.GetString()![(act.GetString()!.LastIndexOf('.') + 1)..] : kind;
            var isEnd = kind?.Equals("end", StringComparison.OrdinalIgnoreCase) == true && name == "End";
            // Only a node the spec names must be unique; an unnamed one gets a label (an Assign "Set Total"), which is
            // not a name, so several may share it.
            if (hasName && name.Length > 0 && !isEnd && !seen.Add(name))
                Add(Key(at, "name"), $"duplicate node name '{name}'; give each node in a flow a unique name");
            nodes.Add((n, at, name));
        }
        HandlerNames(nodes);
        if (!targets) return;
        var names = nodes.Select(x => x.name).Append("Start").Append("End").ToHashSet();
        foreach (var (n, at, _) in nodes)
        {
            foreach (var key in new[] { "next", "true", "false", "cycle", "otherwise" })
                if (n.TryGetProperty(key, out var t)) Target(t, Key(at, key), names);
            if (!n.TryGetProperty("cases", out var cases)) continue;
            if (cases.ValueKind != JsonValueKind.Array) { Expect(Key(at, "cases"), "an array", cases); continue; }
            var c = 0;
            foreach (var one in cases.EnumerateArray())
            {
                var cat = Item(Key(at, "cases"), c++);
                if (one.ValueKind != JsonValueKind.Object) Expect(cat, "an object", one);
                else
                {
                    if (one.TryGetProperty("next", out var t)) Target(t, Key(cat, "next"), names);
                    else Add(cat, "missing required key 'next'");
                    if (one.TryGetProperty("condition", out var cond)) Expression(Key(cat, "condition"), cond);
                }
            }
        }
    }

    // In a handler's path the exception is read through the handler's name; "AllExceptions" is the exception, not a
    // node.
    void HandlerNames(List<(JsonElement node, string at, string name)> nodes)
    {
        static bool IsHandler(JsonElement n) =>
            n.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String
            && k.GetString()!.Equals("exceptionHandler", StringComparison.OrdinalIgnoreCase);
        if (nodes.Any(n => IsHandler(n.node) && n.name == "AllExceptions")) return; // a handler may really be named so
        string? handler = null;
        foreach (var (node, at, name) in nodes)
        {
            if (IsHandler(node)) { handler = name; continue; }
            if (handler is null) continue;
            void Scan(JsonElement v, string path)
            {
                if (v.ValueKind == JsonValueKind.String)
                {
                    if (System.Text.RegularExpressions.Regex.IsMatch(v.GetString()!, @"\bAllExceptions\."))
                        Add(
                            path,
                            $"'AllExceptions.' is not a name in this flow. In this handler's path write {handler}.ExceptionMessage");
                }
                else if (v.ValueKind == JsonValueKind.Object) foreach (var p in v.EnumerateObject())
                    Scan(p.Value, Key(path, p.Name));
            }
            foreach (var p in node.EnumerateObject().Where(p => p.Name is not ("kind" or "name" or "next")))
                Scan(p.Value, Key(at, p.Name));
        }
    }

    void Target(JsonElement t, string path, HashSet<string> names)
    {
        if (t.ValueKind != JsonValueKind.String) { Expect(path, "a node name (string)", t); return; }
        var target = t.GetString()!;
        if (!names.Contains(target))
            Add(path, $"no node named '{target}' in this flow{Suggest(target, names)}");
    }

    void Edits(JsonElement list, string path)
    {
        var i = 0;
        foreach (var e in list.EnumerateArray())
        {
            var at = Item(path, i++);
            if (e.ValueKind != JsonValueKind.Object) { Expect(at, "an object", e); continue; }
            if (!e.TryGetProperty("op", out var op)) { Add(at, "missing required key 'op'"); continue; }
            if (op.ValueKind != JsonValueKind.String) { Expect(Key(at, "op"), "a string", op); continue; }
            if (!SpecShapes.EditOps.TryGetValue(op.GetString()!, out var def))
            {
                Add(
                    Key(at, "op"),
                    $"unknown edit op '{op.GetString()}'{Suggest(op.GetString()!, SpecShapes.EditOps.Keys)}. Valid: {string.Join(", ", SpecShapes.EditOps.Keys)}");
                continue;
            }
            var own = def.Required.Concat(def.Optional).Append("op").ToList();
            if (def.Typed is not null) Record(e, SpecModel.Type(def.Typed), at, extra: own, requireAll: false);
            else
                foreach (var p in e.EnumerateObject().Where(p => !own.Contains(p.Name)))
                    Add(Key(at, p.Name), $"unknown key '{p.Name}' for op '{op.GetString()}'{Suggest(p.Name, own)}");
            foreach (var key in def.Required.Where(r => !e.TryGetProperty(r, out _)))
                Add(at, $"missing required key '{key}' for op '{op.GetString()}'");
            foreach (var key in own.Where(k => k != "op" && e.TryGetProperty(k, out _)))
            {
                var v = e.GetProperty(key);
                if (SpecShapes.EditValueKinds.TryGetValue(key, out var want))
                {
                    var ok =
                        want == JsonValueKind.True ? v.ValueKind is JsonValueKind.True or JsonValueKind.False
                        : v.ValueKind == want;
                    if (!ok)
                        Expect(
                            Key(at, key),
                            want switch
                            {
                                JsonValueKind.Array => "an array",
                                JsonValueKind.Object => "an object",
                                JsonValueKind.Number => "a number",
                                _ => "true or false"
                            },
                            v);
                }
                else if (v.ValueKind != JsonValueKind.String && !(key == "to" && v.ValueKind == JsonValueKind.Array))
                    Expect(Key(at, key), "a string", v);   // connect: "to" may list several next nodes
            }
            if (def.Required.Contains("flow") || def.Optional.Contains("flow"))
                if (e.TryGetProperty("flow", out var flow) && flow.ValueKind == JsonValueKind.Array)
                    Flow(flow, Key(at, "flow"), process: false, targets: false); // targets may name nodes already in the action
            if (e.TryGetProperty("widgets", out var widgets) && widgets.ValueKind == JsonValueKind.Array)
                Widgets(widgets, Key(at, "widgets"));
            if (op.GetString() == "addToAggregate") Query(e, at);
            if (op.GetString() == "setArgs" && e.TryGetProperty("args", out var args)
                && args.ValueKind == JsonValueKind.Object)
            {
                foreach (var a in args.EnumerateObject()
                    .Where(
                        a =>
                            a.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True
                            or JsonValueKind.False)))
                    Expect(Key(Key(at, "args"), a.Name), "an expression string, a number or true/false", a.Value);
                foreach (var a in args.EnumerateObject().Where(a => a.Value.ValueKind == JsonValueKind.String))
                    Expression(Key(Key(at, "args"), a.Name), a.Value);
            }
        }
    }
}
