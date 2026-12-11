using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class ScreenTranslator
{
    internal sealed partial class Run
    {
        void Execute(JsonObject n, JsonObject o, string at)
        {
            var action = S(n["action"]) ?? S(n["_ref"]) ?? "";
            var nodeName = S(n["name"]);
            var leaf = Leaf(action);
            if (block && IsNotify(n)) { ExecuteNotify(n, o, at, nodeName); return; }
            if (leaf.Equals("Feedback_Message", StringComparison.OrdinalIgnoreCase))
            {
                ExecuteMessage(n, o, at, nodeName);
                return;
            }
            // A Traditional UI library action with an OutSystems UI client action (by the map), called directly or
            // through a local copy of RichWidgets.
            if ((UiLibraryMap.IsLibrary(action) || !action.Contains('.'))
                && UiLibraryMap.Action(
                    action.Contains('.') ? action
                        : "RichWidgets." + leaf) is { ReactiveKind: "clientAction", Reactive: { Length: > 0 } ra } row)
            {
                ExecuteLibrary(n, o, at, nodeName, action, leaf, ra, row);
                return;
            }
            if (leaf.Equals("List_Navigation_ResetStartIndex", StringComparison.OrdinalIgnoreCase)
                && (n["args"] as JsonObject)?.Select(kv => Regex.Match(S(kv.Value) ?? "", @"^\s*(\w+)\.Id\s*$"))
                    .FirstOrDefault(x => x.Success && paging.ContainsKey(x.Groups[1].Value)) is { } rt)
            {
                o["kind"] = "assign";
                if (nodeName is not null) o["name"] = nodeName;
                o["assign"] = new JsonObject { [paging[rt.Groups[1].Value].Start] = "0" };
                if (S(n["next"]) is { } rn) o["next"] = rn;
                return;
            }
            ExecuteCall(n, o, at, nodeName, action, leaf);
        }

        // The block's Notify event (Go adds it): the parent's handler gets the message as the input Message.
        void ExecuteNotify(JsonObject n, JsonObject o, string at, string? nodeName)
        {
            o["kind"] = "triggerEvent";
            if (nodeName is not null) o["name"] = nodeName;
            o["event"] = "Notify";
            if ((n["args"] as JsonObject)?.FirstOrDefault().Value is { } msg && S(msg) is { Length: > 0 } mt)
                o["args"] = new JsonObject { ["Message"] = Rw(mt, at) };
            if (S(n["next"]) is { } tn) o["next"] = tn;
            notifies = true;
        }

        void ExecuteMessage(JsonObject n, JsonObject o, string at, string? nodeName)
        {
            var args = n["args"] as JsonObject;
            string? Arg(string key) =>
                args?.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value is { } v ? S(v)
                : null;
            // the RichWidgets action names its inputs MessageText and MessageType
            var typeArg = Arg("Type") ?? Arg("MessageType");
            var type = MessageType(typeArg);
            o["kind"] = "message";
            if (nodeName is not null) o["name"] = nodeName;
            o["message"] = Rw(Arg("Message") ?? Arg("MessageText") ?? "\"\"", at);
            o["type"] = type ?? "info";
            if (type is null && typeArg is { } raw)
                Todo(
                    $"{at} shows a message whose type {raw} is not Info, Success, Warning or Error, so it was built as info; set the type");
            if (S(n["next"]) is { } nx) o["next"] = nx;
        }

        void ExecuteLibrary(
            JsonObject n,
            JsonObject o,
            string at,
            string? nodeName,
            string action,
            string leaf,
            string ra,
            UiLibraryMap.Row row)
        {
            o["kind"] = "execute";
            if (nodeName is not null) o["name"] = nodeName;
            o["action"] = ra;
            var mapped = new JsonObject();
            foreach (var (k, v) in n["args"] as JsonObject ?? [])
            {
                var target = row.Inputs.FirstOrDefault(kv => kv.Key.Equals(k, StringComparison.OrdinalIgnoreCase));
                if (S(target.Value) is { Length: > 0 } to) mapped[to] = Rw(S(v), at);
                else Todo($"{at} calls {action} with {k} = {S(v)}, which {ra} has no input for");
            }
            if (leaf.Equals("Input_FocusFirstInvalid", StringComparison.OrdinalIgnoreCase))
            {
                if (forms.Count == 1) mapped["WidgetId"] = forms.Keys.First() + ".Id";
                else
                    Todo(
                        $"{at} calls Input_FocusFirstInvalid, now {ra}: set its WidgetId to the Id of the form or container to search");
            }
            if (mapped.Count > 0) o["args"] = mapped;
            if (S(n["next"]) is { } ln) o["next"] = ln;
        }

        void ExecuteCall(JsonObject n, JsonObject o, string at, string? nodeName, string action, string leaf)
        {
            o["kind"] = "execute";
            if (nodeName is not null) o["name"] = nodeName;
            var argKeys = (n["args"] as JsonObject)?.Select(kv => kv.Key).ToList() ?? [];
            var wrapper = cx.Wrappers.FirstOrDefault(kv => kv.Key.Equals(action, StringComparison.OrdinalIgnoreCase));
            var m = EntityAction.Match(action);
            var isEntity = wrapper.Key is not null
                || (m.Success && !action.Contains('.') && argKeys.Count == 1
                    && (m.Groups[1].Value == "Delete" ? argKeys[0] == "Id" : argKeys[0] == "Source"));
            if (isEntity)
            {
                var entityName = wrapper.Key ?? action;
                if (!entityActions.Contains(entityName, StringComparer.OrdinalIgnoreCase))
                    entityActions.Add(entityName);
                if (wrapper.Key is not null) o["action"] = $"{cx.OldModule}.{wrapper.Value}";
                else
                {
                    o["action"] = action;
                    Todo(
                        $"{at} calls the entity action {action}, which a Reactive module does not have and for which no wrapper is known; add the wrapper {m.Groups[2].Value}_{m.Groups[1].Value} to the old module and call it as {cx.OldModule}.{m.Groups[2].Value}_{m.Groups[1].Value}");
                }
                o["name"] = nodeName ?? action;
            }
            else
            {
                o["action"] = action;
                // Calls that would be built but do nothing, or nothing right, from a client action: said here rather
                // than left to a person to find.
                if (UiLibraryMap.IsLibrary(action))
                    Todo(
                        $"{at} calls {action} of a Traditional UI library, which the new module does not reference"
                            + (UiLibraryMap.Action(action) is { } lib
                        ? (lib.Reactive is { Length: > 0 } r ? $"; the map gives {r} ({lib.ReactiveKind}): {lib.Notes}"
                            : $"; {lib.Notes}") : "; replace or remove the call"));
                else if (!InData && PageOnly.TryGetValue(leaf, out var instead)
                    && (!action.Contains('.') || action.StartsWith("(System).", StringComparison.OrdinalIgnoreCase)
                    || action.StartsWith("System.", StringComparison.OrdinalIgnoreCase)))
                    Todo(
                        $"{at} calls {leaf}, which works on the page a Traditional server request renders; a Reactive screen action runs in the browser: {instead}");
            }
            if (n["args"] is JsonObject args2 && args2.Count > 0) o["args"] = RwTree(args2, at);
            // the client variable that used to be a session variable
            if (cx.SessionInputs?.GetValueOrDefault(action) is { Count: > 0 } carried)
            {
                if (InData)
                    daProblem ??= $"{at} calls {action}, which takes a client variable that a data action cannot read";
                var a3 = o["args"] as JsonObject ?? new JsonObject();
                foreach (var (input, variable) in carried) if (!a3.ContainsKey(input)) a3[input] = "Client." + variable;
                o["args"] = a3;
            }
            if (S(n["next"]) is { } next) o["next"] = next;
        }

        static string? MessageType(string? expr)
        {
            if (expr is null) return null;
            var t = (Literal(expr) ?? Leaf(expr.Trim())).Trim().ToLowerInvariant();
            return t is "info" or "success" or "warning" or "error" ? t : null;
        }

        // WIDGET FACTS AND THE SPEC: for every fact of a widget that the translator reads, the spec key that carries
        // it, or null when the spec has none (then a Todo says what to set by hand). The widget code asks Carry, so
        // turning a fact on is one line here: put the key's name in the table. A widget key is the model property name
        // with its first letter lowered, set through the generic path (Core's finding). Null stays a Todo with a hint.
        // radioGroup would be a widget type (the key's value is the type of the widget that replaces a Radio Button),
        // imageSize is the attributes map (width and height are written inside it), the others are property keys.
        internal static readonly Dictionary<string, string?> SpecKeys = new(StringComparer.Ordinal)
        {
            ["confirm"] = "confirmationMessage", // Button, Link: the confirmation text (expression)
            ["linkUrl"] = null,             // Link: an external address
            ["icon"] = "icon",                // Icon: the icon name (plain text)
            ["radioGroup"] = "RadioGroup",  // Radio Button: a Radio Group widget (Ws groups the buttons of a variable)
            // Input: types other than Password, Email, Number (Phone Number, ...), passed through as typed
            ["moreInputTypes"] = "inputType",
            ["prompt"] = "prompt",          // Input: the prompt (placeholder) text
            ["maxLength"] = "maxLength",    // Input, Text Area: the maximum length
            ["validationMessage"] = null,   // Input: the validation message
            ["isDefault"] = "isDefault",      // Button: the default button of the form (true/false)
            ["imageUrl"] = null,            // Image: an address as its source
            ["imageSize"] = "attributes",   // Image: its width and height, as attributes.width / attributes.height
            ["tableSort"] = null,           // Table Records: sorting by a column
            ["tablePaging"] = null,         // Table Records: lines per page
            // Dropdown: the text of the empty entry (a special list with values has no key)
            ["dropdownEmpty"] = "emptyValue",
        };

        // Writes the fact under its spec key when there is one (true), else says in a Todo what was left (false).
        bool Carry(JsonObject o, string fact, JsonNode? value, string todo)
        {
            if (SpecKeys[fact] is { } key) { o[key] = value; return true; }
            Todo(todo);
            return false;
        }

        static IEnumerable<JsonObject> Children(JsonObject w)
        {
            foreach (var key in new[] { "children", "true", "false", "header", "row" }) foreach (var c in Objs(w[key]))
                yield return c;
            if (w["placeholders"] is JsonObject ph) foreach (var (_, list) in ph) foreach (var c in Objs(list))
                yield return c;
        }

        // Before anything is translated: names that rewrites and refreshes need (forms, tables and lists, every widget
        // by name).
        void Collect(JsonNode? list)
        {
            foreach (var w in Objs(list))
            {
                var wn = S(w["name"]);
                var kind = WType(w);
                if (!Blank(wn))
                {
                    widgetByName[wn!] = w;
                    // A form on the whole record of a Preparation aggregate binds to it, as Reactive scaffolding does
                    // (no local); others get a local.
                    if (kind is "form" or "editrecord" or "showrecord")
                        forms[wn!] =
                            Prop(w, "source", "sourceRecord")?.Trim() is { } fs
                            && Regex.Match(fs, @"^(\w+)\.List\.Current$") is { Success: true } fm
                            && PrepAggregate(fm.Groups[1].Value) ? fs : wn + "Record";
                    if (kind is "tablerecords" or "listrecords" && Prop(w, "source", "sourceRecordList") is { } src
                        && Regex.IsMatch(src, @"^\w+\.List$")) tables[wn!] = src;
                }
                foreach (var c in Children(w)) Collect(new JsonArray(c.DeepClone()));
            }
        }

        // A property of the widget as text (the first of the names with a value, case-insensitive).
        static string? Prop(JsonObject w, params string[] names) => Prop(w, null, names);

        static string? Prop(JsonObject w, HashSet<string>? used, params string[] names)
        {
            if (w["props"] is not JsonObject p) return null;
            foreach (var nm in names) foreach (var kv in p) if (kv.Key.Equals(nm, StringComparison.OrdinalIgnoreCase))
                used?.Add(kv.Key.ToLowerInvariant());
            foreach (var nm in names) foreach (var kv in p)
                if (kv.Key.Equals(nm, StringComparison.OrdinalIgnoreCase) && S(kv.Value) is { } s && !Blank(s))
                    return s;
            return null;
        }

        static string Label(JsonObject w)
        {
            var kind = S(w["type"]) ?? S(w["kind"]) ?? "widget";
            return !Blank(S(w["name"])) ? $"the widget {S(w["name"])} ({kind})" : S(w["path"]) is { Length: > 0 } p
                ? $"the {kind} widget at {p}" : $"a {kind} widget";
        }

        // Properties that were read but have no key in the spec: one Todo per widget.
        void Unhandled(JsonObject w, HashSet<string> used)
        {
            if (w["props"] is not JsonObject p) return;
            var left =
                p.Where(kv => !used.Contains(kv.Key.ToLowerInvariant()) && !Blank(S(kv.Value))).Select(kv => kv.Key)
                    .ToList();
            if (left.Count > 0)
                Todo(
                    $"{Label(w)} has the properties {string.Join(", ", left)}, which were not carried over because the spec has no key for them");
        }

        JsonObject New(string type, JsonObject w, HashSet<string> used)
        {
            var o = new JsonObject { ["type"] = type };
            if (!Blank(S(w["name"]))) o["name"] = S(w["name"]);
            var at = Label(w);
            if (Prop(w, used, "style") is { } style) o["style"] = StyleText(style);
            var attrs = new JsonObject();
            foreach (var (k, v) in w["attrs"] as JsonObject ?? [])
            {
                if (k.Equals("id", StringComparison.OrdinalIgnoreCase))
                {
                    Todo(
                        $"{at} has an HTML attribute id, which Reactive refuses (the platform sets it); use the widget name in expressions instead");
                    continue;
                }
                if (S(v) is { } s) attrs[k] = Rw(s, at);
            }
            if (Prop(w, used, "inlineStyle") is { } inline) attrs["style"] = StyleText(inline);
            var css = new List<string>();
            if (Prop(w, used, "width") is { } wd && Css("width", wd) is { } cw) css.Add(cw);
            if (Prop(w, used, "height") is { } ht && Css("height", ht) is { } ch) css.Add(ch);
            if (Prop(w, used, "verticalAlignment") is { } va && Norm(va) is "top" or "middle" or "bottom")
                css.Add("vertical-align: " + Norm(va));
            if (Prop(w, used, "marginLeft") is { } ml && Regex.IsMatch(ml.Trim(), @"^[1-9]\d*(px|%)?$"))
                css.Add("margin-left: " + (Regex.IsMatch(ml.Trim(), @"^\d+$") ? ml.Trim() + "px" : ml.Trim()));
            if (css.Count > 0)
            {
                var add = string.Join("; ", css);
                attrs["style"] = S(attrs["style"]) is not { } had ? Quote(add)
                    : Literal(had) is { } lit ? Quote(lit.TrimEnd().TrimEnd(';') + "; " + add)
                        : had + " + " + Quote("; " + add);
            }
            if (Prop(w, used, "align") is { } al && Norm(al) is "left" or "center" or "right" or "justify")
                AddClass(o, "text-align-" + Norm(al));
            if (Prop(w, used, "title") is { } ti) attrs["title"] = Rw(ti, at);
            Quiet(w, used);
            if (attrs.Count > 0) o["attributes"] = attrs;
            return o;
        }

        // Style Classes and the inline style of a Traditional widget are plain text; in Reactive both are expressions:
        // "btn btn-primary" in quotes. A value that is a string literal already is kept.
        static string StyleText(string value) => Literal(value.Trim()) is not null ? value.Trim() : Quote(value.Trim());

        // A Traditional width or height as CSS: 40char is 40ch, a number is pixels, px and % stay. (fill parent) and
        // empty are the Reactive default.
        static string? Css(string prop, string value)
        {
            var v = value.Trim();
            if (Regex.Match(
                v,
                @"^(\d+)\s*char$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) is { Success: true } m)
                return prop == "width" ? $"{prop}: {m.Groups[1].Value}ch" : null;
            if (Regex.IsMatch(v, @"^\d+(\.\d+)?(px|%)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return prop == "height" && v.EndsWith('%') ? null : $"{prop}: {v}";
            if (prop == "width" && Regex.IsMatch(v, @"^\d+$")) return $"{prop}: {v}px";
            return null;   // (fill parent), Null, an Input height in lines: nothing to carry
        }

        // A class added to the widget's Style Classes, whether that is a literal or an expression.
        static void AddClass(JsonObject o, string cls)
        {
            var had = S(o["style"]);
            o["style"] =
                had is null ? Quote(cls) : Literal(had) is { } lit ? Quote((lit + " " + cls).Trim())
                : had + " + " + Quote(" " + cls);
        }

        // Properties with no Reactive meaning: design-time text, Ajax and validation-parent settings, Edit Record and
        // table layout, values that are the default.
        static readonly string[] Dropped =
            ["example",
            "isAjaxRefreshed",
            "validationParent",
            "cellSpacing",
            "displayColumns",
            "lineSeparator",
            "effectiveCaptionWidth",
            "effectiveValueWidth",
            "masterEntity",
            // a widget description is a design note; Adaptive and 0 margins are the default
            "description", "marginLeft", "isEditable", "labelsPosition"];
        static readonly string[] DefaultStyles =
            ["evenLineStyle=TableRecords_EvenLine",
            "oddLineStyle=TableRecords_OddLine",
            "headerStyle=TableRecords_Header",
            "labelStyle=EditRecord_Label",
                "labelStyle=EditRecord_Caption",
                "valueStyle=EditRecord_Value",
                "labelStyle=ShowRecord_Label",
                "valueStyle=ShowRecord_Value"];
        static void Quiet(JsonObject w, HashSet<string> used)
        {
            if (w["props"] is not JsonObject p) return;
            foreach (var (k, v) in p)
            {
                var val = S(v)?.Trim() ?? "";
                if (Dropped.Contains(k, StringComparer.OrdinalIgnoreCase)
                    || k.Equals("align", StringComparison.OrdinalIgnoreCase)
                        || k.Equals("verticalAlignment", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("width", StringComparison.OrdinalIgnoreCase)
                        || k.Equals("height", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("display", StringComparison.OrdinalIgnoreCase) && IsTrue(val)
                    || k.Equals("textLines", StringComparison.OrdinalIgnoreCase) && val == "1"
                    || k.Equals("startIndex", StringComparison.OrdinalIgnoreCase) && val == "0"
                    || k.Equals("lineCount", StringComparison.OrdinalIgnoreCase) && WType(w) == "listrecords"
                    || k.Equals("type", StringComparison.OrdinalIgnoreCase) && WType(w) == "image"
                    // the record type of a list or form (the source decides it in Reactive), and the default
                    // Traditional styles of tables and records
                    || k.Equals("type", StringComparison.OrdinalIgnoreCase)
                        && val.StartsWith("List of ", StringComparison.Ordinal)
                    || k.Equals("recordDefinition", StringComparison.OrdinalIgnoreCase)
                    || DefaultStyles.Contains(k + "=" + val.Trim('"'), StringComparer.OrdinalIgnoreCase)
                    // an input's Null Value that is the type's own null: Reactive shows an empty input for it
                    || k.Equals("nullValue", StringComparison.OrdinalIgnoreCase)
                        && Regex.IsMatch(val, @"^(Null\w*\(\)|#1900-01-01( 00:00:00)?#|#00:00:00#|0|""""|)$"))
                    used.Add(k.ToLowerInvariant());
            }
        }

        void Visible(JsonObject w, HashSet<string> used, JsonObject o)
        {
            if (Prop(w, used, "visible", "display") is { } v && !IsTrue(v)) o["visible"] = Rw(v, Label(w));
            if (Prop(w, used, "enabled") is { } e && !IsTrue(e)) o["enabled"] = Rw(e, Label(w));
        }

        // Expression, Text and BlockInstance have no Visible in Reactive: a Container carries it.
        JsonObject Wrapped(JsonObject w, HashSet<string> used, JsonObject o)
        {
            if (Prop(w, used, "visible", "display") is { } v && !IsTrue(v))
                return new JsonObject
                {
                    ["type"] = "Container",
                    ["visible"] = Rw(v, Label(w)),
                    ["children"] = new JsonArray(o)
                };
            return o;
        }

        JsonObject TodoBox(JsonObject w, string what, bool withChildren = true)
        {
            Todo($"{Label(w)} {what}");
            var children =
                new JsonArray(new JsonObject { ["type"] = "Text", ["text"] = $"TODO migrate: {Label(w)} {what}" });
            if (withChildren) Many(Children(w), children);
            var o = new JsonObject { ["type"] = "Container" };
            if (!Blank(S(w["name"]))) o["name"] = S(w["name"]);
            o["children"] = children;
            return o;
        }

        // A widget label (a Text or an Expression) from an expression text.
        static JsonObject LabelWidget(string expr, Func<string, string> rewrite) =>
            Literal(expr) is { } lit ? new JsonObject { ["type"] = "Text", ["text"] = lit } : new JsonObject
            {
                ["type"] = "Expression",
                ["value"] = rewrite(expr)
            };

        JsonArray Ws(JsonNode? widgets) { var a = new JsonArray(); Many(Objs(widgets), a); return a; }

        // Sibling widgets, in order, into a list.
        void Many(IEnumerable<JsonObject> widgets, JsonArray a)
        {
            var list = widgets.ToList();
            for (var i = 0; i < list.Count; i++)
            {
                // Traditional Radio Buttons are loose widgets that share a variable; Reactive puts them in a Radio
                // Group that holds it. The group takes the siblings from the first Radio Button of a variable to its
                // last one, so the labels between them stay in place.
                if (WType(list[i]) == "radiobutton" && SpecKeys["radioGroup"] is { } groupType && !inRadioGroup
                    && Prop(list[i], "variable") is { Length: > 0 } variable)
                {
                    var last =
                        list.FindLastIndex(
                            x =>
                                WType(x) == "radiobutton"
                                && string.Equals(
                                    Prop(x, "variable")?.Trim(), variable.Trim(), StringComparison.OrdinalIgnoreCase));
                    a.Add(RadioGroup(groupType, list.GetRange(i, last - i + 1), variable));
                    i = last;
                    continue;
                }
                One(list[i], a);
            }
        }

        bool inRadioGroup;
        JsonObject RadioGroup(string type, List<JsonObject> members, string variable)
        {
            var at = Label(members[0]);
            var group = new JsonObject { ["type"] = type, ["variable"] = Rw(variable, at) };
            // A Radio Group holds Radio Buttons only: the widgets after a button (its label, in Traditional) become the
            // button's content.
            var kids = new JsonArray();
            JsonArray? label = null;
            inRadioGroup = true;
            foreach (var m in members)
            {
                if (WType(m) == "radiobutton")
                {
                    if (!group.ContainsKey("onChange") && Prop(m, "onChange") is not null
                        && ActionRef(m, [], "its On Change", "onChange") is { } change) group["onChange"] = change;
                    One(m, kids);
                    if (kids[^1] is JsonObject button && S(button["type"]) == "RadioButton")
                    {
                        label = new JsonArray();
                        button["children"] = label;
                    }
                    continue;
                }
                One(m, label ?? kids);
            }
            foreach (var b in kids.OfType<JsonObject>()) if (b["children"] is JsonArray { Count: 0 })
                b.Remove("children");
            inRadioGroup = false;
            group["children"] = kids;
            return group;
        }

        // A name of an action of this element for an event (onClick, onChange), or null when there is none.
        string? ActionRef(JsonObject w, HashSet<string> used, string at, params string[] names)
        {
            var a = Prop(w, used, names);
            if (a is null) return null;
            a = Leaf(a);
            if (actionNames.Contains(a)) return actionNames.First(x => x.Equals(a, StringComparison.OrdinalIgnoreCase));
            Todo($"{Label(w)} calls {a} from {at}, but this {kindWord.ToLowerInvariant()} has no action of that name");
            return null;
        }

        void One(JsonObject w, JsonArray into)
        {
            var used = new HashSet<string>();
            var kind = WType(w);
            JsonObject? o;
            switch (kind)
            {
                case "container":
                    o = New("Container", w, used); Visible(w, used, o);
                    if (Ws(w["children"]) is { Count: > 0 } kids) o["children"] = kids;
                    break;
                case "expression": o = ExpressionWidget(w, used); break;
                case "text":
                    o = New("Text", w, used); o["text"] = Prop(w, used, "text", "value") ?? ""; o = Wrapped(w, used, o);
                    break;
                case "label": o = LabelOf(w, used); break;
                case "input":
                case "textarea":   // an Input of more than one line is a Text Area in Reactive
                    var multi =
                        Prop(w, used, "textLines") is { } tl
                        && int.TryParse(tl.Trim(), CultureInfo.InvariantCulture, out var lines) && lines > 1;
                    o = Input(w, used, kind == "textarea" || multi); break;
                case "inputpassword":   // a Password Input of Traditional Web is an Input of type Password
                    o = Input(w, used, false); o["inputType"] = "Password"; used.Add("passwordtype"); break;
                case "customplaceholder":
                case "placeholdercontent":   // the content area of a Form or a block instance: its widgets move up
                    Many(Objs(w["children"]), into);
                    return;
                case "button": case "link": o = Click(w, used, kind == "button"); break;
                case "if": o = If(w, used); break;
                case "image": o = ImageWidget(w, used); break;
                case "icon":
                    o = New("Icon", w, used); Visible(w, used, o);
                    if (Prop(w, used, "icon") is { } icon)
                        Carry(
                            o,
                            "icon",
                            icon,
                            $"{Label(w)} shows the icon {icon}, which the spec cannot set; choose it in Service Studio");
                    break;
                case "placeholder": o = New("Placeholder", w, used); break;
                case "upload":
                case "fileupload": o = UploadWidget(w, used); break;
                case "checkbox":
                    o = New("Checkbox", w, used); Visible(w, used, o);
                    if (Prop(w, used, "variable") is { } cv) o["variable"] = Rw(cv, Label(w));
                    if (ActionRef(w, used, "its On Change", "onChange") is { } cc) o["onChange"] = cc;
                    break;
                case "combobox": case "combo": case "dropdown": o = Combo(w, used); break;
                // inside the Radio Group that Ws made, which holds the variable and On Change
                case "radiobutton" when SpecKeys["radioGroup"] is not null && inRadioGroup:
                    o = New("RadioButton", w, used); Visible(w, used, o);
                    Prop(w, used, "variable"); Prop(w, used, "onChange"); Prop(w, used, "radioGroup", "groupName");
                    if (Prop(w, used, "value", "valueText") is { } rval) o["value"] = Rw(rval, Label(w));
                    break;
                case "radiobutton":
                case "radiogroup":
                    o =
                        TodoBox(
                            w,
                            $"is a Radio Button (variable {Prop(w, "variable") ?? "none"}, value {Prop(w, "value", "valueText") ?? "none"}); " + (SpecKeys["radioGroup"] is null
                        ? "the spec has no Radio Group widget, so build the group in Service Studio"
                            : "it has no variable to group it by, so put it in a Radio Group by hand"), false);
                    used.UnionWith(
                        [
                            "variable",
                            "value",
                            "valuetext",
                            "style",
                            "visible",
                            "enabled",
                            "display",
                            "onchange",
                            "mandatory"]);
                    break;
                case "tablerecords": o = Records(w, used, true); break;
                case "listrecords": o = Records(w, used, false); break;
                // a library block Reactive does not need
                case "blockinstance": o = Instance(w, used); if (o is null) return; break;
                case "form": case "editrecord": case "showrecord": o = Form(w, used); break;
                case "popup": o = Popup(w, used, w["children"]); break;
                case "editabletable":
                    o =
                        TodoBox(
                            w, "is an Editable Table, which Reactive does not have; rebuild it as a Table with inputs");
                    break;
                case "listbox":
                    o = TodoBox(w, "is a List Box, which Reactive does not have; rebuild it as a list of Checkboxes");
                    break;
                case "comment": return;
                // a plain HTML table (layout): the same table as HTML elements
                case "table": o = HtmlTable(w, used); break;
                case "row":
                case "tablerow":
                case "cell":
                case "headercell":
                case "rowcell":
                case "tablecell":
                    Many(Objs(w["children"]), into);   // a Reactive Form has no rows and cells: the content moves up
                    return;
                default:
                    o =
                        TodoBox(
                            w,
                            $"is a {S(w["type"]) ?? S(w["kind"])} widget that has no Reactive translation here; rebuild it (its content is kept inside)");
                    used.UnionWith(w["props"] is JsonObject props ? props.Select(kv => kv.Key.ToLowerInvariant()) : []);
                    break;
            }
            if (kind is not ("editabletable" or "listbox" or "popup")
                && !(kind is "radiobutton" or "radiogroup" && SpecKeys["radioGroup"] is null)) Unhandled(w, used);
            into.Add(o);
        }

        JsonObject ExpressionWidget(JsonObject w, HashSet<string> used)
        {
            var o = New("Expression", w, used);
            o["value"] = Rw(Prop(w, used, "value") ?? "\"\"", Label(w));
            if (Prop(w, used, "escapeContent", "escape") is { } esc
                && (esc.Trim().Equals("No", StringComparison.OrdinalIgnoreCase)
                || esc.Trim().Equals("False", StringComparison.OrdinalIgnoreCase)))
                Todo(
                    $"{Label(w)} has escaping turned off, so it shows unescaped content (an XSS risk) and was built as an ordinary Expression; sanitize the content or build an unescaped expression block by hand");
            return Wrapped(w, used, o);
        }

        JsonObject UploadWidget(JsonObject w, HashSet<string> used)
        {
            var o = New("Upload", w, used); Visible(w, used, o);
            if (Prop(w, used, "fileContent", "variable") is { } fc) o["fileContent"] = Rw(fc, Label(w));
            if (Prop(w, used, "fileName", "filename") is { } fnm) o["fileName"] = Rw(fnm, Label(w));
            if (ActionRef(w, used, "its On Change", "onChange") is { } up) o["onChange"] = up;
            return o;
        }

        JsonObject LabelOf(JsonObject w, HashSet<string> used)
        {
            var o = New("Label", w, used);
            o["children"] =
                new JsonArray(
                    Prop(w, used, "text") is { } lt ? new JsonObject
                    {
                        ["type"] = "Text",
                        ["text"] = lt
                    } : LabelWidget(Prop(w, used, "value", "label") ?? "\"\"", x => Rw(x, Label(w))));
            if (Prop(w, used, "targetWidget") is { } target)
            {
                if (widgetByName.ContainsKey(target)) o["targetWidget"] = target;
                else
                    Todo(
                        $"{Label(w)} describes the input {target}, which is not a widget of this {kindWord.ToLowerInvariant()}; set its targetWidget");
            }
            return o;
        }

        JsonObject ImageWidget(JsonObject w, HashSet<string> used)
        {
            var o = New("Image", w, used);
            if (Prop(w, used, "image", "resource", "imageName") is { } image)
            {
                o["image"] = image;
                if (image.Contains('.'))
                    Todo(
                        $"{Label(w)} shows the image {image} of another module, which the new module must reference or have");
                else images.Add(image);   // the plan copies it into the new module (3-new-module.json)
            }
            if (Prop(w, used, "url") is { } url)
                Carry(
                    o,
                    "imageUrl",
                    Rw(url, Label(w)),
                    $"{Label(w)} shows the image at {url}, which the spec cannot set; set the source in Service Studio");
            var sizes = new JsonObject();
            foreach (var dim in new[] { "width", "height" }) if (Prop(w, used, dim) is { } dv) sizes[dim] = dv;
            if (sizes.Count > 0)
            {
                if (Run.SpecKeys["imageSize"] is { } sizeKey)
                {
                    var map = o[sizeKey] as JsonObject ?? new JsonObject();
                    o[sizeKey] = map;
                    foreach (var (dk, dv2) in sizes) map[dk] = Rw(S(dv2), Label(w));
                }
                else
                    Todo(
                        $"{Label(w)} has the size {string.Join(", ", sizes.Select(kv => kv.Key + " " + kv.Value))}, which the spec cannot set; set it in Service Studio");
            }
            if (Prop(w, used, "alt", "altText", "alternativeText") is { } alt)
                o["attributes"] = new JsonObject { ["alt"] = Rw(alt, Label(w)) };
            Visible(w, used, o);
            return o;
        }

        // Mandatory and the input type are carried; other validation types and messages are not.
        JsonObject Input(JsonObject w, HashSet<string> used, bool area)
        {
            var at = Label(w);
            var o = New(area ? "TextArea" : "Input", w, used); Visible(w, used, o);
            if (Prop(w, used, "variable") is { } v) o["variable"] = Rw(v, at);
            if (Prop(w, used, "mandatory", "isMandatory") is { } m && !IsFalse(m)) o["mandatory"] = Rw(m, at);
            if (Prop(w, used, "prompt") is { } pr)
                Carry(
                    o,
                    "prompt",
                    Rw(pr, at),
                    $"{at} has the prompt {pr}, which the spec cannot set; set it in Service Studio");
            if (Prop(w, used, "maxLength") is { } ml && int.TryParse(ml, CultureInfo.InvariantCulture, out var len))
                Carry(
                    o,
                    "maxLength",
                    len,
                    $"{at} has the maximum length {len}, which the spec cannot set; set it in Service Studio");
            if (ActionRef(w, used, "its On Change", "onChange") is { } oc) o["onChange"] = oc;
            if (area && Prop(w, used, "type", "inputType") is { } at2 && Norm(at2) is not ("text" or ""))
                Todo($"{at} has the input type {at2}, which a Text Area does not have");
            if (!area)
            {
                string? type = null;
                // inputType is a fact, the others generic properties
                foreach (var raw in new[] { Prop(w, used, "inputType", "type"), Prop(w, used, "validationType") })
                {
                    if (Blank(raw)) continue;
                    var t = Norm(raw);
                    var mapped = t switch
                    {
                        "password" => "Password",
                        "email" => "Email",
                        "number" or "integer" or "decimal" or "longinteger" => "Number",
                        _ => null
                    };
                    if (mapped is not null) type ??= mapped;
                    else if (t is not ("text" or "none" or "default" or "noneselected"))
                        Carry(
                            o,
                            "moreInputTypes",
                            raw,
                            $"{at} has the input or validation type {raw}, which the spec cannot express (it has Password, Email and Number); set it in Service Studio");
                }
                if (type is not null) o["inputType"] = type;
            }
            if (Prop(w, used, "validationMessage") is { } vm)
                Carry(
                    o,
                    "validationMessage",
                    Rw(vm, at),
                    $"{at} has the validation message {vm}, which is not a widget property; assign <Input>.ValidationMessage in a client action instead");
            return o;
        }

    }
}
