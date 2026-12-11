using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class ScreenTranslator
{
    internal sealed partial class Run
    {
        // Button and Link. Navigate -> onClick destination with args; Submit and AjaxSubmit -> onClick calls the client
        // action. The export says the method only when a property of the click event has "Method" in its name
        // (Export.cs 623); without it a screen `destination` means Navigate (Export.cs 619 writes it only for a screen)
        // and an On Click handler without one means a call of a screen action (Submit).
        JsonObject Click(JsonObject w, HashSet<string> used, bool button)
        {
            var at = Label(w);
            // Navigate to an External URL: a link is an HTML a element with href (the spec has no external target); a
            // button runs a client action whose Destination is the External Site RedirectToURL.
            if ((Prop(w, "destination") ?? Prop(w, "onClick")) == "ExternalURL"
                && (w["args"] as JsonObject)?.FirstOrDefault(
                    kv => kv.Key.Equals("URL", StringComparison.OrdinalIgnoreCase)).Value is { } urlNode
                        && S(urlNode) is { } url)
                return ExternalUrlClick(w, used, button, url, at);
            var o = New(button ? "Button" : "Link", w, used); Visible(w, used, o);
            var method = Norm(Prop(w, used, "method"));
            var dest = Prop(w, used, "destination");
            var linkUrl = button ? null : Prop(w, used, "url");
            var onClick = Prop(w, used, "onClick");
            var args = w["args"] as JsonObject;
            if (method == "") method = dest is not null ? "navigate" : onClick is not null ? "submit" : "";
            if (method == "navigate")
            {
                var screen = dest ?? onClick;
                if (screen is null) Todo($"{at} navigates, but the export gives no destination; set its On Click");
                else if (screen.Contains('.') || Regex.IsMatch(screen, @"^\w+://"))
                    Todo(
                        $"{at} navigates to {screen}, which is not a screen of this module (a Reactive screen cannot link to a Traditional screen or a URL this way); set its On Click");
                else
                {
                    var d = new JsonObject { ["destination"] = Leaf(screen) };
                    if (args is { Count: > 0 }) d["args"] = RwTree(args, at);
                    o["onClick"] = d;
                }
            }
            // Ajax and Submit are the same in Reactive: On Click runs a client action
            else if (method is "submit" or "ajaxsubmit" or "ajax")
            {
                if (ActionRef(w, used, "its On Click", "onClick") is { } action)
                {
                    o["onClick"] = action;
                    if (args is { Count: > 0 }) o["args"] = RwTree(args, at);
                }
                else if (onClick is null) Todo($"{at} submits, but the export gives no action; set its On Click");
            }
            else if (method == "" && linkUrl is not null) { }   // its address is carried or reported below
            else if (method == "")
                Todo(
                    $"{at} has no On Click in the export (it could not read the method, and a link to an address is not exported); set its On Click");
            else
                Todo(
                    $"{at} has the method {Prop(w, "method")}, which has no Reactive translation here; set its On Click");
            if (Prop(w, used, "confirm") is { } confirm)
                Carry(
                    o,
                    "confirm",
                    Rw(confirm, at),
                    $"{at} asks the user to confirm with {confirm}, and the spec has no key for a confirmation; add a confirmation popup or a JavaScript confirm before its action");
            if (button && Prop(w, used, "isDefault") is { } isDef && !IsFalse(isDef))
                Carry(
                    o,
                    "isDefault",
                    IsTrue(isDef) ? JsonValue.Create(true) : Rw(isDef, at),
                    $"{at} is the default button of its form, and the spec has no key for that; set it in Service Studio");
            if (linkUrl is not null)
                Carry(
                    o,
                    "linkUrl",
                    Rw(linkUrl, at),
                    $"{at} links to the address {linkUrl}, which the spec cannot set; use an AdvancedHtml widget with tag a and attributes.href (untested), or set the link's address in Service Studio");
            var children = Ws(w["children"]);
            if (children.Count == 0 && Prop(w, used, "label", "text", "value") is { } label)
                children.Add(LabelWidget(label, x => Rw(x, at)));
            if (children.Count > 0) o["children"] = children;
            return o;
        }

        JsonObject ExternalUrlClick(JsonObject w, HashSet<string> used, bool button, string url, string at)
        {
            Prop(w, used, "destination", "onClick", "method");
            if (!button)
            {
                var a = New("AdvancedHtml", w, used);
                a["tag"] = "a";
                var attrs = a["attributes"] as JsonObject ?? new JsonObject();
                attrs["href"] = Rw(url, at);
                a["attributes"] = attrs;
                if (Ws(w["children"]) is { Count: > 0 } kids) a["children"] = kids;
                else if (Prop(w, used, "label", "text", "value") is { } lbl)
                    a["children"] = new JsonArray(LabelWidget(lbl, x => Rw(x, at)));
                return Wrapped(w, used, a);
            }
            var handler = "Open" + (Blank(S(w["name"])) ? "Url" + (extraActions.Count + 1) : S(w["name"]));
            extraActions.Add(new JsonObject
            {
                ["name"] = handler,
                ["flow"] =
                    new JsonArray(
                        new JsonObject
                        {
                            ["kind"] = "destination",
                            ["name"] = "Redirect",
                            ["screen"] = "RedirectToURL",
                            ["args"] = new JsonObject { ["URL"] = Rw(url, at) }
                        }),
            });
            actionNames.Add(handler);
            var b = New("Button", w, used); Visible(w, used, b);
            b["onClick"] = handler;
            if (Ws(w["children"]) is { Count: > 0 } bk) b["children"] = bk;
            else if (Prop(w, used, "label", "text", "value") is { } bl)
                b["children"] = new JsonArray(LabelWidget(bl, x => Rw(x, at)));
            return b;
        }

        // A Traditional HTML Table with its rows and cells: Reactive has no Table widget for layout, so each part is an
        // HTML element (table, tr, td) that keeps its style, size and span. Rows and cells of an Edit Record still move
        // up into the Form.
        JsonObject HtmlTable(JsonObject w, HashSet<string> used)
        {
            JsonObject Element(JsonObject x, HashSet<string> u, string tag)
            {
                var e = New("AdvancedHtml", x, u);
                e["tag"] = tag;
                foreach (var (span, attr) in new[]
                {
                    ("colSpan", "colspan"),
                    ("columnSpan", "colspan"),
                    ("rowSpan", "rowspan")
                })
                    if (Prop(x, u, span) is { } sv && int.TryParse(sv, CultureInfo.InvariantCulture, out var n)
                        && n > 1)
                        (e["attributes"] as JsonObject ?? (JsonObject)(e["attributes"] = new JsonObject()))[attr] =
                            Quote(n.ToString(CultureInfo.InvariantCulture));
                return e;
            }
            var table = Element(w, used, "table");
            var rows = new JsonArray();
            foreach (var r in Objs(w["children"]))
            {
                if (WType(r) is not ("row" or "tablerow")) { One(r, rows); continue; }
                var ru = new HashSet<string>();
                var tr = Element(r, ru, "tr");
                var cells = new JsonArray();
                foreach (var c in Objs(r["children"]))
                {
                    if (WType(c) is not ("cell" or "headercell" or "rowcell" or "tablecell"))
                    {
                        One(c, cells);
                        continue;
                    }
                    var cu = new HashSet<string>();
                    var td = Element(c, cu, WType(c) == "headercell" ? "th" : "td");
                    if (Ws(c["children"]) is { Count: > 0 } kids) td["children"] = kids;
                    Unhandled(c, cu);
                    cells.Add(td);
                }
                if (cells.Count > 0) tr["children"] = cells;
                Unhandled(r, ru);
                rows.Add(tr);
            }
            if (rows.Count > 0) table["children"] = rows;
            return table;
        }

        JsonObject If(JsonObject w, HashSet<string> used)
        {
            var cond = Prop(w, used, "condition");
            if (cond is null) return TodoBox(w, "is an If without a readable condition");
            if (cond.Contains("InWebBlockPreview", StringComparison.Ordinal))
                // the true branch shows only in the block preview
                return new JsonObject { ["type"] = "Container", ["children"] = Ws(w["false"]) };
            var o = new JsonObject { ["type"] = "If", ["condition"] = Rw(cond, Label(w)) };
            if (!Blank(S(w["name"]))) o["name"] = S(w["name"]);
            o["trueBranch"] = Ws(w["true"]);
            if (Ws(w["false"]) is { Count: > 0 } f) o["falseBranch"] = f;
            return o;
        }

        // Combo Box -> Dropdown (list, labels and values are evaluated in the option record, not as List.Current.X.Y).
        JsonObject Combo(JsonObject w, HashSet<string> used)
        {
            var at = Label(w);
            var o = New("Dropdown", w, used); Visible(w, used, o);
            if (Prop(w, used, "variable") is { } v) o["variable"] = Rw(v, at);
            if (Prop(w, used, "mandatory", "isMandatory") is { } m && !IsFalse(m)) o["mandatory"] = Rw(m, at);
            var source = Prop(w, used, "source", "sourceList");
            if (source is not null) o["list"] = Rw(source, at);
            string Option(string expr) => Regex.Replace(Rw(expr, at), @"^\w+\.List\.Current\.", "");
            if (Prop(
                w,
                used,
                "valueAttribute",
                "optionValue",
                "optionsValue",
                "sourceIdentifierAttribute",
                "value") is { } val) o["values"] = Option(val);
            if (Prop(
                w,
                used,
                "labelAttribute",
                "optionLabel",
                "optionsText",
                "sourceAttribute",
                "label",
                "text") is { } lab) o["labels"] = Option(lab);
            // A Source Entity (no record list): the options are a screen aggregate of the entity, its active records in
            // order for a static entity, by label for another; the value is its identifier and the text its label
            // attribute unless a Source Attribute is set.
            var entity = source is null ? Prop(w, used, "sourceEntity") : null;
            var info = entity is null ? null : cx.Entities?.GetValueOrDefault(entity);
            if (entity is not null)
            {
                var agg = OptionsAggregate(entity, info);
                o["list"] = agg + ".List";
                o["values"] ??= $"{entity}.{info?.Identifier ?? "Id"}";
                if (o["labels"] is null && info?.Label is { } label) o["labels"] = $"{entity}.{label}";
                if (info is null)
                    Todo(
                        $"{at} takes its options from the entity {entity}, which the plan does not know; check its aggregate {agg}, Options Value and Options Text");
                else if (o["labels"] is null)
                    Todo(
                        $"{at} takes its options from the entity {entity}, which has no label attribute; set the Dropdown's Options Text");
            }
            // A record list of an entity's records: the value is that entity's identifier, as in Traditional Web.
            if (source is not null && o["values"] is null && S(o["labels"]) is { } shown
                && Regex.Match(shown, @"^(\w+)\.\w+$") is { Success: true } lm
                && cx.Entities?.GetValueOrDefault(lm.Groups[1].Value) is { } listed)
                o["values"] = $"{lm.Groups[1].Value}.{listed.Identifier}";
            if (ActionRef(w, used, "its On Change", "onChange") is { } oc) o["onChange"] = oc;
            if (source is null && entity is null)
                Todo($"{at} has no source list in the export; set its list, labels and values");
            if (Prop(w, used, "emptyValue", "emptyLabel", "emptyCaption", "emptyText") is { } empty)
                Carry(
                    o,
                    "dropdownEmpty",
                    Rw(empty, at),
                    $"{at} has the empty entry {empty}, which the spec cannot express; set the Dropdown's Empty Text in Service Studio");
            if (Prop(w, used, "specialList", "hasSpecialList") is { } special && !IsFalse(special))
                Todo(
                    $"{at} adds the special list {special} to its options, which a Dropdown cannot: build a data action that returns the options with those entries added, and use it as the list");
            return o;
        }

        // A query source of an entity of another module, as the export qualifies it (TraditionalWebSample_CS.Article):
        // its plain name. Apply resolves a plain name to the one reference of that name and names the source after the
        // entity, as the old expressions read it (Article.Title); a qualified source would be named
        // TraditionalWebSample_CS_Article. Two referenced entities of one name make apply refuse.
        static void PlainSources(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                if (o["sources"] is JsonArray sources)
                    for (var i = 0; i < sources.Count; i++)
                        if (sources[i] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String
                            && v.ToString() is var s && s.LastIndexOf('.') is > 0 and var dot)
                            sources[i] = s[(dot + 1)..];
                foreach (var (_, c) in o) PlainSources(c);
            }
            else if (n is JsonArray a) foreach (var x in a) PlainSources(x);
        }

        // The screen aggregate Get<Entity>Options that lists a Combo Box's Source Entity: one per entity, made at the
        // first Combo Box that needs it.
        string OptionsAggregate(string entity, EntityInfo? info)
        {
            if (optionAggs.TryGetValue(entity, out var made)) return S(made["name"])!;
            var nm = $"Get{entity}Options";
            for (var i =
                2; aggregates.Contains(nm) || actionNames.Contains(nm) || varTypes.ContainsKey(nm)
                || widgetByName.ContainsKey(nm); i++) nm = $"Get{entity}Options{i}";
            var a = new JsonObject { ["name"] = nm, ["sources"] = new JsonArray(entity) };
            if (info is { Static: true, IsActive: { } active })
                a["filters"] = new JsonArray($"{entity}.{active} = True");
            if ((info?.Static == true ? info.Order : info?.Label) is { } sortBy)
                a["sorts"] = new JsonArray(new JsonObject { ["attribute"] = $"{entity}.{sortBy}" });
            // A Traditional Combo Box lists every record; a new screen aggregate fetches 50. A static entity's records
            // are known: all of them.
            if (info?.Static == true && cx.StaticRecords?.GetValueOrDefault(entity) is { Count: > 0 } records)
                a["maxRecords"] = records.Count;
            else if (info is { Static: false })
                Todo(
                    $"the aggregate {nm} lists the options of the entity {entity} and fetches at most 50 records (Max Records), where the Traditional Combo Box showed all of them; raise it if {entity} has more");
            aggregates.Add(nm);
            optionAggs[entity] = a;
            return nm;
        }

        // Table Records -> table, List Records -> list, with the same source, header cells and row cells.
        JsonObject Records(JsonObject w, HashSet<string> used, bool table)
        {
            var at = Label(w);
            var source = Prop(w, used, "source", "sourceRecordList");
            if (source is null)
                return TodoBox(w, $"is a {(table ? "Table" : "List")} Records without a readable source");
            var o = New(table ? "TableRecords" : "List", w, used); Visible(w, used, o);
            o["source"] = Rw(source, at);
            var tn = S(w["name"]);
            var paged = tn is not null && paging.ContainsKey(tn);
            // the aggregate pages with the locals (ListPatterns)
            if (paged) { Prop(w, used, "lineCount"); Prop(w, used, "startIndex"); }
            if (table)
            {
                if (Prop(w, used, "sortable", "sortColumn", "sortAttribute") is { } sort)
                    Carry(
                        o,
                        "tableSort",
                        Rw(sort, at),
                        $"{at} sorts by {sort}, which the spec cannot set; set the sorting in Service Studio");
                if (Prop(w, used, "lineCount", "linesPerPage", "pagination") is { } lines && !paged)
                    Todo(
                        $"{at} shows {lines} lines at a time, but no List_Navigation pages it here; set Max. Records of its aggregate, or add the OutSystems UI Pagination block");
                var showHeader = Prop(w, used, "showHeader");
                var before = currentTable; currentTable = tn;
                if (!IsFalse(showHeader) || showHeader is null) o["headerRow"] = Cells(w["header"], "HeaderCell");
                currentTable = before;
                o["row"] = Cells(w["row"], "RowCell");
                if (tn is not null && sorting.TryGetValue(tn, out var st))
                {
                    // the handler gets ClickedColumn, the Sort Attribute of the clicked header cell
                    o["onSort"] = st.Handler;
                    if (st.Columns.Count == 0)
                        Todo(
                            $"{at} sorts by clicking its header, but no column was read: set the Sort Attribute of each sortable header cell");
                }
            }
            else o["children"] = Ws(w["row"] ?? w["children"]);
            // Empty Message: Reactive shows nothing for an empty list; an If shows the text instead.
            if (Prop(w, used, "emptyMessage") is { } empty && Literal(empty) is not "")
            {
                var list = Rw(source, at);
                return new JsonObject
                {
                    ["type"] = "If",
                    ["condition"] = $"{list}.Empty",
                    ["trueBranch"] =
                        new JsonArray(new JsonObject { ["type"] = "Expression", ["value"] = Rw(empty, at) }),
                    ["falseBranch"] = new JsonArray(o),
                };
            }
            return o;
        }

        JsonArray Cells(JsonNode? widgets, string cellType)
        {
            var result = new JsonArray();
            foreach (var w in Objs(widgets))
            {
                if (WType(w).EndsWith("cell", StringComparison.Ordinal))
                {
                    var used = new HashSet<string>();
                    var cell = new JsonObject { ["type"] = cellType };
                    if (Prop(w, used, "style", "styleClasses") is { } st) cell["style"] = StyleText(st);
                    if (Prop(w, used, "verticalAlignment") is { } va && Norm(va) is "top" or "middle" or "bottom")
                        cell["attributes"] = new JsonObject { ["style"] = Quote("vertical-align: " + Norm(va)) };
                    Quiet(w, used);
                    var before =
                        currentTable is not null && sorting.TryGetValue(currentTable, out var sb0) ? sb0.Columns.Count
                        : 0;
                    cell["children"] = Ws(w["children"]);
                    // A List_SortColumn in this header cell (ListBlock noted its column): the cell sorts by that
                    // attribute.
                    if (currentTable is not null && sorting.TryGetValue(currentTable, out var sb1)
                        && sb1.Columns.Count > before && tables.TryGetValue(currentTable, out var tsrc))
                    {
                        cell["source"] = tsrc;
                        cell["sortAttribute"] =
                            Regex.Replace(
                                sb1.Columns[^1],
                                @"\s+DESC\s*$",
                                "",
                                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    }
                    Unhandled(w, used);
                    result.Add(cell);
                }
                else
                    result.Add(new JsonObject { ["type"] = cellType, ["children"] = Ws(new JsonArray(w.DeepClone())) });
            }
            return result;
        }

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
            var layouts =
                Objs(top)
                    .Where(
                        w =>
                            WType(w) == "blockinstance" && w["placeholders"] is JsonObject { Count: > 0 }
                            && IsLayoutInstance(w)
                // next to other widgets, only a block named Layout...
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
