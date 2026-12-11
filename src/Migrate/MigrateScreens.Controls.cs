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
    }
}
