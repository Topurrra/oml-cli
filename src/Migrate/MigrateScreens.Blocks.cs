using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class ScreenTranslator
{
    internal sealed partial class Run
    {
        // Whether the block an instance shows has a Notify event in Reactive: a block of this module that calls Notify,
        // or a migrated producer's block with one.
        bool Notifies(string source) =>
            cx.ProducerBlocks?.TryGetValue(source, out var pb) == true ? pb!.Events.Contains("Notify")
                : cx.NotifyingBlocks?.Contains(Leaf(source)) == true;

        // Web block instances. Same name for a block of this module, or the same block of the Reactive module a
        // producer was migrated to; a Traditional block of another module cannot be used.
        JsonObject? Instance(JsonObject w, HashSet<string> used)
        {
            var at = Label(w);
            // the fact repeats the widget's own sourceBlock key (Export.cs 632)
            var viaProp = Prop(w, used, "sourceBlock");
            var source = S(w["sourceBlock"]) ?? viaProp ?? "";
            var dot = source.IndexOf('.');
            var local =
                dot > 0 && source[..dot].Equals(cx.OldModule, StringComparison.OrdinalIgnoreCase) ? source[(dot + 1)..]
                : source;
            var producer = cx.ProducerBlocks?.GetValueOrDefault(source);
            if (Regex.IsMatch(
                Leaf(source),
                @"^Popup(_Editor|_Info|_Help)?$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) && dot > 0 && !cx.LocalBlocks.Contains(local)
                    && producer is null)
            {
                var inner = new JsonArray();
                if (w["placeholders"] is JsonObject ph) foreach (var (_, list) in ph) foreach (var c in Objs(list))
                    inner.Add(c.DeepClone());
                return Popup(w, used, inner);
            }
            if (producer is null && ListBlock(w, used, source) is { handled: true } lb) return lb.widget;
            var isLocal =
                !local.Contains('.') && cx.LocalBlocks.Any(b => b.Equals(local, StringComparison.OrdinalIgnoreCase));
            if (!isLocal && producer is null && UiLibraryMap.IsLibrary(source)
                && UiLibraryMap.Block(source) is { } mapped) return Library(w, used, source, mapped);
            if (!isLocal && producer is null)
                return TodoBox(
                    w,
                    $"is an instance of {(Blank(source) ? "an unknown block" : source)}, which is not a web block of this module, and a Traditional block cannot be used in a Reactive screen; replace it with a Reactive block or widget (if its module was migrated to Reactive, plan again with that module under --in, or --migrated)");
            var o = new JsonObject { ["type"] = "BlockInstance" };
            if (!Blank(S(w["name"]))) o["name"] = S(w["name"]);
            o["sourceBlock"] =
                producer?.Target ?? cx.LocalBlocks.First(b => b.Equals(local, StringComparison.OrdinalIgnoreCase));
            if (w["args"] is JsonObject args && args.Count > 0)
            {
                // A migrated producer's block keeps the Traditional inputs it was translated with; one it does not have
                // is a Todo.
                var keep = new JsonObject();
                foreach (var (k, v) in args)
                    if (producer is null || producer.Inputs.Contains(k)) keep[k] = v?.DeepClone();
                    else
                        Todo(
                            $"{at} passes {k} = {S(v)} to {producer.Target}, which has no input {k}; pass it another way or add the input to the block");
                if (keep.Count > 0) o["args"] = RwTree(keep, at);
            }
            if (w["placeholders"] is JsonObject phs && phs.Count > 0)
            {
                var map = new JsonObject();
                foreach (var (k, list) in phs) map[k] = Ws(list);
                o["placeholders"] = map;
            }
            // An event handler of the instance: `events` {event: handler | {action,args}} (Export.cs 605), or a prop
            // named after an Events entry.
            var handlers =
                (w["events"] as JsonObject ?? []).Select(
                    kv => (name: kv.Key, handler: S(kv.Value is JsonObject h ? h["action"] : kv.Value))).ToList();
            if (Prop(w, used, "notify", "onNotify") is { } notify) handlers.Add(("Notify", notify));
            var notifyBlock = Notifies(source);
            foreach (var (evt, handler) in handlers.Where(
                h => notifyBlock && h.name.Equals("Notify", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                var ev = (w["events"] as JsonObject)?["Notify"];
                o["events"] = new JsonObject
                {
                    ["Notify"] = ev is JsonObject ej && ej["args"] is JsonObject ea && ea.Count > 0
                    ? new JsonObject { ["action"] = handler, ["args"] = RwTree(ea, at) } : JsonValue.Create(handler)
                };
                handlers.Remove((evt, handler));
            }
            foreach (var (evt, handler) in handlers)
                Todo(
                    $"{at} handles {(evt.StartsWith("On", StringComparison.OrdinalIgnoreCase) ? evt : "On" + evt)} with {handler}, which cannot be translated by rule; create an event on the block {(producer is null ? local : producer.Target + " in its module")} (the spec's events key), fire it with triggerEvent where the block called Notify, and set events on this instance to call {handler}");
            return Wrapped(w, used, o);
        }

        // A block of a Traditional UI library (OutSystemsUIWeb, RichWidgets, OutSystemsChartsWeb), by the map in
        // UiLibraryMap. A block that Reactive does not need is dropped (its content, if any, stays in a Container). A
        // block with a checked Reactive counterpart becomes that block, with its inputs and placeholders renamed; what
        // has no counterpart is a Todo that says what to do. Others are a Todo box with the map's note. The Reactive
        // library must be referenced by the new module (the plan lists it).
        JsonObject? Library(JsonObject w, HashSet<string> used, string source, UiLibraryMap.Row map)
        {
            var at = Label(w);
            var phs = w["placeholders"] as JsonObject ?? [];
            if (map.Dropped)
            {
                var kept = new JsonArray();
                foreach (var (_, list) in phs) foreach (var c in Ws(list).OfType<JsonObject>()) kept.Add(c.DeepClone());
                return kept.Count == 0 ? null : new JsonObject { ["type"] = "Container", ["children"] = kept };
            }
            if (map.Reactive == "Icon" && map.ReactiveKind == "widget")
            {
                var name =
                    (w["args"] as JsonObject)?.FirstOrDefault(
                        kv => kv.Key.Equals("Name", StringComparison.OrdinalIgnoreCase)).Value is { } nv ? S(nv) : null;
                if (name is not null
                    && Regex.Match(name.Trim(), @"^Entities\.IconName\.(\w+)$") is { Success: true } icon)
                {
                    var iw = new JsonObject { ["type"] = "Icon" };
                    if (!Blank(S(w["name"]))) iw["name"] = S(w["name"]);
                    Carry(
                        iw,
                        "icon",
                        icon.Groups[1].Value.Replace('_', '-'),
                        $"{at} shows the icon {icon.Groups[1].Value}, which the spec cannot set; choose it in Service Studio");
                    if ((w["args"] as JsonObject)?.Any(
                        kv => kv.Key.Equals("Size", StringComparison.OrdinalIgnoreCase)) == true)
                        Todo(
                            $"{at} sets the icon size; set Size on the Icon widget in Service Studio (Reactive's default is 2x, Traditional's 1x)");
                    return Wrapped(w, used, iw);
                }
            }
            if (!map.ByCode)
                return TodoBox(
                    w,
                    $"is an instance of {source}; in Reactive use {map.Reactive ?? "nothing like it"} ({map.ReactiveKind}). {map.Notes}".TrimEnd());
            var o = new JsonObject { ["type"] = "BlockInstance" };
            if (!Blank(S(w["name"]))) o["name"] = S(w["name"]);
            o["sourceBlock"] = map.Reactive;
            var args = new JsonObject();
            var ruleSaid = false;
            foreach (var (k, v) in w["args"] as JsonObject ?? [])
            {
                var value = S(v);
                if (Blank(value)) continue;
                var target = map.Inputs.FirstOrDefault(kv => kv.Key.Equals(k, StringComparison.OrdinalIgnoreCase));
                if (target.Key is null)
                {
                    Todo(
                        $"{at} ({source}) passes {k} = {value}, an input the map does not know; check it against {map.Reactive}");
                    continue;
                }
                if (S(target.Value) is not { Length: > 0 } to)
                {
                    Todo(
                        $"{at} ({source}) passes {k} = {value}, which {map.Reactive} has no input for. {map.Notes}"
                            .TrimEnd());
                    continue;
                }
                if ((map.Values?.FirstOrDefault(kv => kv.Key.Equals(k, StringComparison.OrdinalIgnoreCase))
                    .Value as JsonObject)?.FirstOrDefault(kv => kv.Key == value!.Trim()).Value is { } mapped)
                // a value the map translates (Entities.Orientation.Horizontal -> True)
                { args[to] = S(mapped); continue; }
                args[to] = Rw(value!, at);
                if (!ruleSaid && map.Rules.Length > 0 && value!.Contains("Entities.", StringComparison.Ordinal))
                {
                    Todo($"{at} ({source} -> {map.Reactive}) passes static entity values; check them: {map.Rules}");
                    ruleSaid = true;
                }
            }
            // a mandatory Reactive input the old instance did not set
            foreach (var (input, value) in map.Defaults ?? []) if (!args.ContainsKey(input)) args[input] = S(value);
            if (args.Count > 0) o["args"] = args;
            var outPh = new JsonObject();
            var orphans = new JsonArray();
            foreach (var (k, list) in phs)
            {
                var content = Ws(list);
                if (content.Count == 0) continue;
                var target =
                    map.Placeholders.FirstOrDefault(kv => kv.Key.Equals(k, StringComparison.OrdinalIgnoreCase));
                if (S(target.Value) is { Length: > 0 } to) { outPh[to] = content; continue; }
                Todo(
                    $"{at} ({source}) has content in its placeholder {k}, which {map.Reactive} has no place for; it was kept next to the block. {map.Notes}".TrimEnd());
                foreach (var c in content) orphans.Add(c?.DeepClone());
            }
            if (outPh.Count > 0) o["placeholders"] = outPh;
            foreach (var (evt, _) in w["events"] as JsonObject ?? [])
                Todo($"{at} ({source}) handles {evt}; set the matching event of {map.Reactive} by hand");
            var built = Wrapped(w, used, o);
            return orphans.Count == 0 ? built : new JsonObject
            {
                ["type"] = "Container",
                ["children"] = new JsonArray(new JsonNode?[] { built }.Concat(orphans).ToArray())
            };
        }

        // Edit Record, Show Record and Form become a Form with a local variable for the record.
        JsonObject Form(JsonObject w, HashSet<string> used)
        {
            var at = Label(w);
            var formName = !Blank(S(w["name"])) ? S(w["name"])! : "Form";
            var local = formName + "Record";
            var source = Prop(w, used, "source", "sourceRecord");
            // bound to the aggregate's record (Collect)
            if (source is not null && forms.TryGetValue(formName, out var bound) && bound == source.Trim())
            {
                var f = New("Form", w, used); Visible(w, used, f);
                f["children"] = Ws(w["children"]);
                return f;
            }
            string? type = null;   // the record type is the type of the source expression; the export does not give it
            if (type is null && source is not null)
            {
                if (varTypes.TryGetValue(source.Trim(), out var vt)) type = vt;
                else if (Regex.Match(source.Trim(), @"^\w+\.List\.Current\.(\w+)$") is { Success: true } m)
                    type = m.Groups[1].Value;
            }
            var l = new JsonObject { ["name"] = local, ["type"] = type ?? "Text" };
            // How the record gets filled, when that can be proven: an input of the same type is the local's default; a
            // local (that the Preparation does not assign) is copied at onInitialize; a record of a screen aggregate
            // whose entity is one of its sources is copied in the aggregate's onAfterFetch.
            var src = source?.Trim();
            var filled = false;
            if (src is not null && Regex.IsMatch(src, @"^\w+$") && varTypes.ContainsKey(src))
            {
                if (IsInput(src)) { l["default"] = src; filled = true; }
                else if (!prepWrites.Contains(src)) { initFills.Add((local, src)); filled = true; }
            }
            else if (src is not null && Regex.Match(src, @"^(\w+)\.List\.Current\.(\w+)$") is { Success: true } am
                && aggDefs.TryGetValue(am.Groups[1].Value, out var def) && EntityOf(def, am.Groups[2].Value))
            { afterFills.Add((S(def["name"])!, local, Rw(src, at))); filled = true; }
            extraLocals[local] = l;
            varTypes[local] = type ?? "Text";
            if (type is null)
                Todo(
                    $"{at} needs the local variable {local} for its record, but the export gives no record type; set the type of {local}");
            if (source is not null && !filled)
                Todo(Regex.IsMatch(src!, @"^\w+\.List\.Current$")
                    ? $"{at} shows the record {source}, whose type is the aggregate's own record structure, which a local variable cannot have; fill the local variable {local} from {source}.<the entity> after the data is fetched, for example in the aggregate's onAfterFetch action"
                    : $"{at} shows the record {source}; fill the local variable {local} from it after the data is fetched, for example in the aggregate's onAfterFetch action");
            var o = New("Form", w, used); Visible(w, used, o);
            o["children"] = Ws(w["children"]);
            return o;
        }

        bool PrepAggregate(string name) =>
            Objs((el["preparation"] as JsonObject)?["nodes"])
                .Any(
                    n =>
                        NodeKind(n) == "aggregate"
                        && string.Equals(S(n["name"]), name, StringComparison.OrdinalIgnoreCase));

        // Is `entity` one of the plain sources of the aggregate (not a grouped one), so that List.Current.<entity> is a
        // record of that entity?
        static bool EntityOf(JsonObject aggregateNode, string entity) =>
            aggregateNode["groupBy"] is not JsonArray { Count: > 0 }
                && aggregateNode["aggregates"] is not JsonArray { Count: > 0 }
            && aggregateNode["sources"] is JsonArray sources
                && sources.Any(
                    x => S(x) is { } t && t.Split(' ')[0].Equals(entity, StringComparison.OrdinalIgnoreCase));

        bool IsInput(string variable) =>
            Objs(el["inputs"]).Any(i => S(i["name"])?.Equals(variable, StringComparison.OrdinalIgnoreCase) == true);

        // Popup has a Reactive widget, shown by a Boolean local.
        JsonObject Popup(JsonObject w, HashSet<string> used, JsonNode? content)
        {
            var popupName = !Blank(S(w["name"])) ? S(w["name"])! : "Popup";
            var show = popupName + "Show";
            extraLocals[show] = new JsonObject { ["name"] = show, ["type"] = "Boolean", ["default"] = "False" };
            var o = new JsonObject { ["type"] = "Popup", ["name"] = popupName, ["showPopup"] = show };
            var children = Ws(content);
            if (children.Count > 0) o["children"] = children;
            Todo(
                $"{Label(w)} was built as a Popup shown by the new local variable {show}; set {show} to True in the action that opens it and to False to close it, and carry over its title and size by hand");
            used.UnionWith(w["props"] is JsonObject props ? props.Select(kv => kv.Key.ToLowerInvariant()) : []);
            return o;
        }

        // The widgets of the element as spec keys: `widgets`, or `layout` with `placeholders`.
        List<(string key, JsonNode value)> Content(JsonObject spec)
        {
            var result = new List<(string, JsonNode)>();
            var top = el["widgets"] as JsonArray ?? [];
            var groups = new List<(string ph, JsonArray widgets)>();
            // The layout: the one top-level block instance with placeholders that is a layout; widgets next to it go to
            // the main content.
            // next to other widgets, only a block named Layout...
            var layouts =
                Objs(top)
                    .Where(
                        w =>
                            WType(w) == "blockinstance" && w["placeholders"] is JsonObject { Count: > 0 }
                            && IsLayoutInstance(w)
                            && (top.Count == 1
                                || Leaf(S(w["sourceBlock"]) ?? Prop(w, "sourceBlock") ?? "")
                                    .Contains("layout", StringComparison.OrdinalIgnoreCase))).ToList();
            var wrapper = layouts.Count == 1 ? layouts[0] : null;
            if (wrapper is not null)
            {
                foreach (var (k, list) in (JsonObject)wrapper["placeholders"]!) groups.Add(
                    (k, list as JsonArray ?? []));
                if (top.Count > 1)
                    groups.Add(
                        (
                            "",
                            new JsonArray(
                                Objs(top).Where(w => !ReferenceEquals(w, wrapper)).Select(w => (JsonNode?)w.DeepClone())
                                    .ToArray())));
            }
            else
            {
                if (el["placeholders"] is JsonObject given)
                    foreach (var (k, list) in given) groups.Add((k, list as JsonArray ?? []));
                groups.Add(("", top));
            }
            if (block || cx.Layout is null)
            {
                var all = new JsonArray();
                foreach (var (_, ws) in groups) Many(Objs(ws), all);
                if (all.Count > 0) result.Add(("widgets", all));
                return result;
            }
            var main =
                cx.LayoutPlaceholders.FirstOrDefault(
                    p =>
                        Regex.IsMatch(
                            p,
                            @"^(MainContent|Content|Main)$",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) ?? "MainContent";
            var placeholders = new JsonObject();
            foreach (var (ph, ws) in groups)
            {
                var target =
                    cx.LayoutPlaceholders.FirstOrDefault(p => p.Equals(ph, StringComparison.OrdinalIgnoreCase));
                if (target is null && ph.Length > 0 && cx.LayoutParts is { Count: > 0 } parts
                    && Objs(ws).ToList() is { Count: > 0 } header && header.Count == ws.Count
                    && header.All(
                        w =>
                            WType(w) == "blockinstance"
                            && parts.Contains(Leaf(S(w["sourceBlock"]) ?? Prop(w, "sourceBlock") ?? ""))))
                {
                    layoutParts.Add(
                        $"{ph}: {string.Join(", ", header.Select(w => Leaf(S(w["sourceBlock"]) ?? Prop(w, "sourceBlock")!)))}");
                    continue;
                }
                if (target is null)
                {
                    target = main;
                    if (ph.Length > 0
                        && !Regex.IsMatch(
                            ph,
                            @"^(MainContent|Content|Main)$",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        Todo(
                            $"the content of the layout placeholder {ph} has no placeholder of that name in the layout {cx.Layout} and was put into {main}; move it");
                }
                if (placeholders[target] is not JsonArray list) placeholders[target] = list = new JsonArray();
                Many(Objs(ws), list);
            }
            result.Add(("layout", JsonValue.Create(cx.Layout)!));
            var filled = new JsonObject();
            foreach (var (k, v) in placeholders) if (v is JsonArray { Count: > 0 } a) filled[k] = a.DeepClone();
            if (filled.Count > 0) result.Add(("placeholders", filled));
            return result;
        }

        bool IsLayoutInstance(JsonObject w)
        {
            var source = S(w["sourceBlock"]) ?? Prop(w, "sourceBlock") ?? "";
            return Leaf(source).Contains("layout", StringComparison.OrdinalIgnoreCase)
                || !cx.LocalBlocks.Any(b => b.Equals(Leaf(source), StringComparison.OrdinalIgnoreCase));
        }
    }
}
