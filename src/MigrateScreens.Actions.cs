using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli;

static partial class ScreenTranslator
{
    internal sealed partial class Run
    {
        static IEnumerable<JsonObject> AllWidgets(JsonNode? list)
        {
            foreach (var w in Objs(list)) { yield return w; foreach (var c in AllWidgets(new JsonArray(Children(w).Select(x => (JsonNode)x.DeepClone()).ToArray()))) yield return c; }
        }

        // A RichWidgets list block for a list that pages or sorts here: List_Navigation becomes the OutSystems UI Pagination block, List_Counter an
        // Expression with the same "x to y of z records" text, List_SortColumn in a header cell goes (the column is noted for the Sort Attribute).
        // Null when the block is not one of these or its list is not known: then the usual translation runs.
        (bool handled, JsonObject? widget) ListBlock(JsonObject w, HashSet<string> used, string source)
        {
            var leaf = Leaf(source);
            var args = w["args"] as JsonObject ?? [];
            string? Arg(string prefix) => args.FirstOrDefault(kv => kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Value is { } v ? S(v) : null;
            string? TableOf(params string[] exprs)
            {
                foreach (var e in exprs.Where(x => x is not null))
                {
                    if (Regex.Match(e, @"^\s*(\w+)\.(Id|LineCount)\s*$") is { Success: true } m && paging.ContainsKey(m.Groups[1].Value)) return m.Groups[1].Value;
                    if (StartIndexCall.Match(e) is { Success: true } c && paging.ContainsKey(c.Groups[1].Value)) return c.Groups[1].Value;
                }
                return null;
            }
            if (leaf.Equals("List_Navigation", StringComparison.OrdinalIgnoreCase) && TableOf(Arg("ListWidget")!, Arg("LineCount")!) is { } nt)
            {
                var p = paging[nt];
                var o = new JsonObject
                {
                    ["type"] = "BlockInstance",
                    ["sourceBlock"] = "OutSystemsUI.Pagination",
                    ["args"] = new JsonObject { ["StartIndex"] = p.Start, ["MaxRecords"] = p.Max, ["TotalCount"] = $"LongIntegerToInteger({p.Agg}.Count)" },
                    ["events"] = new JsonObject { ["OnNavigate"] = p.Handler },
                };
                if (!Blank(S(w["name"]))) o["name"] = S(w["name"]);
                return (true, Wrapped(w, used, o));
            }
            if (leaf.Equals("List_Counter", StringComparison.OrdinalIgnoreCase) && TableOf(Arg("LineCount")!, Arg("StartIndex")!) is { } ct)
            {
                var p = paging[ct];
                var count = $"LongIntegerToInteger({p.Agg}.Count)";
                var o = new JsonObject
                {
                    ["type"] = "Expression",
                    ["value"] = $"If({count} = 0, \"0 records\", ({p.Start} + 1) + \" to \" + Min({p.Start} + {p.Max}, {count}) + \" of \" + {count} + \" records\")",
                };
                if (!Blank(S(w["name"]))) o["name"] = S(w["name"]);
                return (true, Wrapped(w, used, o));
            }
            if (leaf.Equals("List_SortColumn", StringComparison.OrdinalIgnoreCase) && currentTable is not null && sorting.TryGetValue(currentTable, out var st))
            {
                if (Arg("Column") is { } col) st.Columns.Add(SortText(Literal(col) ?? col));
                return (true, null);
            }
            return (false, null);
        }

        public Result Go()
        {
            var kind = S(el["kind"]) ?? "Screen";
            if ((Unsupported(kind) ?? SpecialKind(kind)) is { } early) return early;
            ReadExport();

            var spec = new JsonObject { ["name"] = name, ["flow"] = S(el["flow"]) ?? (block ? "Common" : "MainFlow") };
            if (!block && S(el["title"]) is { Length: > 0 } title) spec["title"] = Rw(title, "the title");
            if (Vars(el["inputs"], true) is { Count: > 0 } inputs) spec["inputs"] = inputs;
            var locals = Vars(el["locals"], false);

            if (!block && el["access"] is JsonObject access) spec["access"] = Access(access);
            var aggs = Preparation(el["preparation"]);

            var actions = new JsonArray();
            foreach (var a in Objs(el["actions"])) actions.Add(Action(a));

            var content = Content(spec);
            foreach (var a in optionAggs.Values) aggs.Add(a);   // the options of Combo Boxes with a Source Entity
            AddSessionValues(spec);
            if (prepAction is not null) { var das = spec["dataActions"] as JsonArray ?? new JsonArray(); das.Add(prepAction); spec["dataActions"] = das; }
            if (prepHandler is not null) actions.Add(prepHandler);
            foreach (var a in extraActions) actions.Add(a);   // list handlers and actions that widgets needed (after the widgets)
            Lifecycle(aggs, actions, spec);
            foreach (var l in extraLocals.Values) locals.Add(l);
            if (locals.Count > 0) spec["locals"] = locals;
            if (aggs.Count > 0) spec["aggregates"] = aggs;
            if (actions.Count > 0) spec["actions"] = actions;
            foreach (var (key, value) in content) spec[key] = value;
            ServerValuesAction(spec);
            AddCollected(spec);
            AddScripts(spec);

            return new Result(spec, kindWord, todo.Count == 0 ? "translated" : "partial", todo, entityActions, session);
        }

        // A kind or module that is not translated becomes a worklist entry; null when the element goes on.
        Result? Unsupported(string kind)
        {
            if (el["error"] is not null) return Worklist(kind, $"{kind} {name}: the export failed ({S(el["error"])}); rebuild it by hand from oml describe.");
            var moduleKind = S(el["moduleKind"]);
            if (moduleKind is not null && !moduleKind.Equals("Traditional", StringComparison.OrdinalIgnoreCase))
                return Worklist(kind, $"{kind} {name}: it comes from a {moduleKind} module, and oml migrate translates only Traditional Web screens, blocks and emails.");
            return null;
        }

        // Emails and exception handlers have their own translation; a kind that is neither screen nor block is a worklist entry.
        Result? SpecialKind(string kind)
        {
            if (kind.Equals("Email", StringComparison.OrdinalIgnoreCase)) return Email();
            if (onException) return OnException();
            if (!kind.Equals("Screen", StringComparison.OrdinalIgnoreCase) && !block)
                return Worklist(kind, $"{kind} {name}: only screens, web blocks and emails can be translated.");
            return null;
        }

        // Reads the names, types and handlers the translation looks up before any widget is translated.
        void ReadExport()
        {
            Collect(el["widgets"]);
            foreach (var a in Objs(el["actions"])) if (S(a["name"]) is { } an) actionNames.Add(an);
            foreach (var v in Objs(el["inputs"]).Concat(Objs(el["locals"]))) if (S(v["name"]) is { } vn) varTypes[vn] = S(v["type"]) ?? "Text";
            ListPatterns();
            foreach (var w in AllWidgets(el["widgets"]))
                if (WType(w) == "blockinstance" && w["events"] is JsonObject evs && evs["Notify"] is { } h && Notifies(S(w["sourceBlock"]) ?? "")
                    && S(h is JsonObject ho ? ho["action"] : h) is { } hn) notifyHandlers.Add(hn);
            // The method of a click is decided in Click (a destination means Navigate, an action means Submit), which says so when it cannot: the note is not repeated.
            foreach (var note in el["notes"] as JsonArray ?? []) if (S(note) is { Length: > 0 } text && !text.Contains("the method of its On Click")) Todo($"the export could read it only in part: {text}");
        }

        // The screen reads stored session variables: a data action, with the key from the client variable.
        void AddSessionValues(JsonObject spec)
        {
            if (storeUsed.Count > 0)
            {
                var outputs = new JsonArray(storeUsed.Select(x => (JsonNode?)new JsonObject { ["name"] = x, ["type"] = cx.StoreVariables![x] }).ToArray());
                var reads = new JsonObject(storeUsed.Select(x => KeyValuePair.Create(x, (JsonNode?)JsonValue.Create($"GetSession_{x}(SessionKey)"))));
                spec["dataActions"] = new JsonArray(new JsonObject
                {
                    ["name"] = SessionValues,
                    ["outputs"] = outputs,
                    ["flow"] = new JsonArray(new JsonObject { ["kind"] = "assign", ["name"] = "Read", ["assign"] = reads, ["next"] = "End" })
                });
                extraLocals["SessionKey"] = new JsonObject { ["name"] = "SessionKey", ["type"] = "Text" };
                initFills.Insert(0, ("SessionKey", "Client.SessionKey"));
            }
        }

        void AddCollected(JsonObject spec)
        {
            if (serverActions.Count > 0) spec["_serverActions"] = new JsonArray(serverActions.Select(x => (JsonNode?)x).ToArray());
            PlainSources(spec);
            if (images.Count > 0) spec["_images"] = new JsonArray(images.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            if (layoutParts.Count > 0) spec["_layoutParts"] = new JsonArray(layoutParts.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            if (clientFunctions.Count > 0) spec["_clientActions"] = new JsonArray(clientFunctions.Select(x => (JsonNode?)x.DeepClone()).ToArray());
            if (usedFunctions.Count > 0) spec["_serverFunctions"] = new JsonArray(usedFunctions.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            if (block && notifies)
                spec["events"] = new JsonArray(new JsonObject
                {
                    ["name"] = "Notify",
                    ["mandatory"] = false,
                    ["inputs"] = new JsonArray(new JsonObject { ["name"] = "Message", ["type"] = "Text", ["mandatory"] = false })
                });
        }

        void AddScripts(JsonObject spec)
        {
            if (S(el["styleSheet"]) is { Length: > 0 } css) spec["styleSheet"] = css;
            // Its own JavaScript becomes a script of the new module that it requires (the plan writes scripts/<Name>Script.js). Reactive loads no jQuery
            // and has no osjs: code that uses them must be rewritten.
            if (S(el["javaScript"]) is { Length: > 0 } js)
            {
                spec["_javaScript"] = js;
                if (Regex.IsMatch(js, @"\bjQuery\b|\bosjs\b|\$\s*\(|\$\.\w"))
                    Todo($"its JavaScript is now the script {name}Script, but it uses jQuery or osjs, which Reactive does not load; rewrite it with plain JavaScript (document.querySelector, addEventListener)");
            }
        }

        Result Worklist(string kind, string line) => new(null, kind, "worklist", [line], [], []);

        // An email: a Reactive email has inputs, locals and widgets, and no Preparation (it sees only its inputs and locals), so one whose
        // Preparation loads data stays on the worklist. Its widgets are translated as a screen's are; the spec's emails key accepts only
        // Container, Expression, If, Image, Link, List, TableRecords (HeaderCell, RowCell) and Text, so another widget leaves it on the worklist too.
        static readonly HashSet<string> EmailWidgets = new(["Container", "Expression", "If", "Image", "Link", "List", "TableRecords", "HeaderCell", "RowCell", "Text"], StringComparer.Ordinal);

        Result Email()
        {
            var subjectText = S(el["subject"]);
            string Rebuild(string why) => $"Email {name}: {why}; build the Reactive email with the spec's emails key (subject{(subjectText is { Length: > 0 } ? " " + subjectText : "")}, inputs, widgets) from the exported content.";
            if (el["preparation"] is JsonObject prep && Objs(prep["nodes"]).Any(n => NodeKind(n) != "comment"))
                return Worklist("Email", Rebuild($"its Preparation ({Summary(Objs(prep["nodes"]).Where(n => NodeKind(n) != "comment").ToList())}) loads data, which a Reactive email cannot; load it in the server action that sends the email and pass it as inputs"));
            Collect(el["widgets"]);
            foreach (var note in el["notes"] as JsonArray ?? []) if (S(note) is { Length: > 0 } text) Todo($"the export could read it only in part: {text}");
            serverSide = true;   // rendered on the server: no ServerValues data action
            var spec = new JsonObject { ["name"] = name, ["flow"] = S(el["flow"]) ?? "Emails", ["subject"] = Rw(subjectText ?? "\"\"", "the subject") };
            if (Vars(el["inputs"], true) is { Count: > 0 } inputs) spec["inputs"] = inputs;
            if (Vars(el["locals"], false) is { Count: > 0 } locals) spec["locals"] = locals;
            var widgets = Ws(el["widgets"]);
            serverSide = false;
            var other = AllWidgetSpecs(widgets).Select(w => S(w["type"]) ?? "?").Where(t => !EmailWidgets.Contains(t)).Distinct().ToList();
            if (other.Count > 0) return Worklist("Email", Rebuild($"its widgets translate to {string.Join(", ", other)}, which a Reactive email cannot hold"));
            if (widgets.Count > 0) spec["widgets"] = widgets;
            if (S(el["styleSheet"]) is { Length: > 0 } css) spec["styleSheet"] = css;
            if (images.Count > 0) spec["_images"] = new JsonArray(images.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            return new Result(spec, "Email", todo.Count == 0 ? "translated" : "partial", todo, entityActions, session);
        }

        // Every widget of a translated list, at any depth.
        static IEnumerable<JsonObject> AllWidgetSpecs(JsonArray widgets)
        {
            foreach (var w in widgets.OfType<JsonObject>())
            {
                yield return w;
                foreach (var key in new[] { "children", "trueBranch", "falseBranch", "headerRow", "row", "widgets" })
                    if (w[key] is JsonArray inner) foreach (var x in AllWidgetSpecs(inner)) yield return x;
            }
        }

        // The data action ServerValues: one output per server read the built screen still has (a merged server action reads them itself).
        void ServerValuesAction(JsonObject spec)
        {
            if (serverValues.Count == 0) return;
            var text = spec.ToJsonString();
            var used = serverValues.Where(kv => Regex.IsMatch(text, @"(?<![\w.])" + ServerValuesName + @"\." + Regex.Escape(kv.Key) + @"(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToList();
            if (used.Count == 0) return;
            var list = spec["dataActions"] as JsonArray ?? new JsonArray();
            list.Add(new JsonObject
            {
                ["name"] = ServerValuesName,
                ["description"] = "Site properties, role checks and user attributes the screen reads, read on the server (oml migrate: Traditional screens read them there).",
                ["outputs"] = new JsonArray(used.Select(kv => (JsonNode?)new JsonObject { ["name"] = kv.Key, ["type"] = kv.Value.Type }).ToArray()),
                ["flow"] = new JsonArray(new JsonObject
                {
                    ["kind"] = "assign",
                    ["name"] = "Read",
                    ["assign"] = new JsonObject(used.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value.Expr)))),
                    ["next"] = "End"
                }),
            });
            spec["dataActions"] = list;
        }

        // ---------- skeleton parts ----------

        JsonArray Vars(JsonNode? list, bool input)
        {
            var result = new JsonArray();
            foreach (var v in Objs(list))
            {
                var o = new JsonObject { ["name"] = S(v["name"]), ["type"] = S(v["type"]) ?? "Text" };
                if (input && Flag(v["mandatory"]) is { } mandatory) o["mandatory"] = mandatory;
                if (S(v["default"]) is { Length: > 0 } d) o["default"] = Rw(d, $"the default of {S(v["name"])}");
                if (S(v["description"]) is { Length: > 0 } description) o["description"] = description;
                result.Add(o);
            }
            return result;
        }

        static JsonObject Access(JsonObject a)
        {
            var o = new JsonObject
            {
                ["anonymous"] = Flag(a["anonymous"]) == true,
                ["registered"] = Flag(a["registered"]) == true,
            };
            if (a["roles"] is JsonArray { Count: > 0 } roles) o["roles"] = new JsonArray(roles.Select(r => (JsonNode?)JsonValue.Create(S(r))).ToArray());
            return o;
        }

        // The Preparation. Aggregates become screen aggregates of the same names (a complete flow always keeps them). A flow with logic is lifted into
        // onInitialize / an aggregate's onAfterFetch only when Lift proves it can be (see there); otherwise the logic is left, with a Todo that says why.
        JsonArray Preparation(JsonNode? preparation)
        {
            var result = new JsonArray();
            if (preparation is not JsonObject p) return result;
            var nodes = Objs(p["nodes"]).ToList();
            if (nodes.Count == 0) return result;
            // AddFaviconTag adds the page's favicon in Traditional; a Reactive app shows the module's icon. The node goes, its connectors pass through.
            foreach (var fav in nodes.Where(n => NodeKind(n) == "execute" && Leaf(S(n["action"]) ?? S(n["_ref"]) ?? "").Equals("AddFaviconTag", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                var fn = S(fav["name"]);
                var after = S(fav["next"]) ?? (nodes.IndexOf(fav) + 1 < nodes.Count ? S(nodes[nodes.IndexOf(fav) + 1]["name"]) : null) ?? "End";
                nodes = nodes.Select(n => (JsonObject)n.DeepClone()).Where(n => S(n["name"]) != fn).ToList();
                foreach (var n in nodes)
                {
                    foreach (var key in Connectors) if (S(n[key]) == fn) n[key] = after;
                    foreach (var cse in Objs(n["cases"])) if (S(cse["next"]) == fn) cse["next"] = after;
                }
                if (nodes.Count == 0) return result;
            }
            var unsupported = Objs(p["unsupported"]).ToList();
            var complete = Complete(p) || (unsupported.Count > 0 && unsupported.All(AjaxEntry));
            // Comments are listed after the main path and change nothing.
            var calls = nodes.Where(n => NodeKind(n) != "comment").ToList();
            if (!complete)
            {
                Todo($"its Preparation could not be read completely ({Summary(calls)}); lift it into one data action that calls one server action (skill/reference/traditional-to-reactive.md)");
                return result;
            }
            foreach (var n in calls.Where(n => NodeKind(n) == "aggregate"))
            {
                var a = new JsonObject();
                serverSide = true;   // a screen aggregate runs on the server: Site.X and role checks stay as they are
                foreach (var key in new[] { "name", "sources", "joins", "filters", "sorts", "groupBy", "aggregates", "calculated", "groupFilters", "groupSorts", "groupCalculated", "maxRecords", "startIndex", "timeout" })
                    if (n[key] is { } v) a[key] = RwTree(v, $"the aggregate {S(n["name"])}", "name", "sources", "type", "function", "as", "left", "right");
                serverSide = false;
                if (paging.Values.FirstOrDefault(pg => pg.Agg.Equals(S(n["name"]), StringComparison.OrdinalIgnoreCase)) is { } pg)
                { a["maxRecords"] = pg.Max; a["startIndex"] = pg.Start; }
                result.Add(a);
                if (S(n["name"]) is { } an) { aggregates.Add(an); aggDefs[an] = n; }
            }
            var logic = calls.Where(n => NodeKind(n) != "aggregate").ToList();
            if (logic.Count == 0) return result;
            var comments = nodes.Where(n => NodeKind(n) == "comment").ToList();
            // Logic that works on the server (SQL, server calls) becomes the data action Preparation (one request, the Traditional order); logic
            // that does not is lifted into client actions when it can be, else it goes to the data action too.
            var serverWork = logic.Any(n => NodeKind(n) == "sql" || NodeKind(n) == "execute" && !Leaf(S(n["action"]) ?? S(n["_ref"]) ?? "").Equals("Feedback_Message", StringComparison.OrdinalIgnoreCase));
            string? dataWhy = null;
            if (serverWork && (dataWhy = DataAction(calls, comments, logic, result)) is null) return result;
            var why = Lift(calls, comments, logic);
            if (why is null) return result;
            if (!serverWork && (dataWhy = DataAction(calls, comments, logic, result)) is null) return result;
            Todo($"its Preparation logic was not translated ({why}; as a data action: {dataWhy}); the aggregates were kept, and the nodes left are {Summary(logic)}; move the logic to a data action by hand and set the screen's data from its outputs (skill/reference/traditional-to-reactive.md)");
            return result;
        }

        // ---------- expression paths (what a node reads) ----------

        // The dotted paths an expression starts: `GetOrders.List.Current.Order.Id` is one path, a member after a dot or a named argument is not
        // one, and string literals, #dates# and comments are skipped (the same scan as Rw).
        static List<string> Chains(string? text)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(text)) return result;
            int i = 0, n = text.Length;
            var last = '\0';
            while (i < n)
            {
                var c = text[i];
                int j;
                if (c == '"')
                {
                    j = i + 1;
                    while (j < n) { if (text[j] == '"') { if (j + 1 < n && text[j + 1] == '"') { j += 2; continue; } break; } j++; }
                    j = Math.Min(j + 1, n);
                }
                else if (c == '#') { j = text.IndexOf('#', i + 1); j = j < 0 ? n : j + 1; }
                else if (c == '/' && i + 1 < n && text[i + 1] == '/') { j = text.IndexOf('\n', i); if (j < 0) j = n; }
                else if (c == '/' && i + 1 < n && text[i + 1] == '*') { j = text.IndexOf("*/", i + 2, StringComparison.Ordinal); j = j < 0 ? n : j + 2; }
                else if (char.IsDigit(c))
                {
                    j = i; while (j < n && char.IsDigit(text[j])) j++;
                    if (j + 1 < n && text[j] == '.' && char.IsDigit(text[j + 1])) { j++; while (j < n && char.IsDigit(text[j])) j++; }
                }
                else if (char.IsLetter(c) || c == '_')
                {
                    j = i; while (j < n && (char.IsLetterOrDigit(text[j]) || text[j] == '_')) j++;
                    var k = j; while (k < n && text[k] == ' ') k++;
                    var named = k < n && text[k] == ':' && !(k + 1 < n && text[k + 1] == '=');
                    if (last != '.' && !named)
                    {
                        while (j + 1 < n && text[j] == '.' && (char.IsLetter(text[j + 1]) || text[j + 1] == '_'))
                        { j++; while (j < n && (char.IsLetterOrDigit(text[j]) || text[j] == '_')) j++; }
                        result.Add(text[i..j]);
                    }
                }
                else j = i + 1;
                if (!char.IsWhiteSpace(text[j - 1])) last = text[j - 1];
                i = j;
            }
            return result;
        }

        // The variable a path names: its first name, and for Session.X the two (a session variable is one variable, not "Session").
        static string Root(string chain)
        {
            var parts = chain.Split('.');
            return parts[0].Equals("Session", StringComparison.OrdinalIgnoreCase) && parts.Length > 1 ? parts[0] + "." + parts[1] : parts[0];
        }

        // The expression texts of a flow node: conditions, messages, lists, assignment targets and values, argument values, case conditions.
        static IEnumerable<string> NodeExprs(JsonObject n)
        {
            foreach (var key in new[] { "condition", "message", "recordList" }) if (S(n[key]) is { } t) yield return t;
            if (n["assign"] is JsonObject a) foreach (var (k, v) in a) { yield return k; if (S(v) is { } t) yield return t; }
            if (n["args"] is JsonObject args) foreach (var (_, v) in args) if (S(v) is { } t) yield return t;
            foreach (var c in Objs(n["cases"])) if (S(c["condition"]) is { } t) yield return t;
        }

        // Every text an aggregate evaluates (filters, sorts, joins, calculated attributes, limits), not its names.
        static IEnumerable<string> AggregateExprs(JsonNode? n)
        {
            switch (n)
            {
                case JsonObject o:
                    foreach (var (k, v) in o)
                        if (!(k is "name" or "sources" or "type" or "function" or "as" or "left" or "right" or "kind" or "next" or "_path"))
                            foreach (var t in AggregateExprs(v)) yield return t;
                    break;
                case JsonArray arr: foreach (var x in arr) foreach (var t in AggregateExprs(x)) yield return t; break;
                case JsonValue v when S(v) is { } s: yield return s; break;
            }
        }

        static readonly string[] LiftKinds = ["assign", "if", "switch", "execute", "destination", "raiseexception"];

        string UniqueAction(string baseName) { var u = baseName; for (var i = 2; actionNames.Contains(u); i++) u = baseName + i; actionNames.Add(u); return u; }

        // Rule 1. The Preparation has logic besides its aggregates. Returns null when the logic was lifted, else why it was not (the caller says so).
        // Reactive aggregates fetch on their own, so the logic cannot run "between" them as in Traditional. The nodes that read no aggregate and come
        // before the first one that does go to onInitialize; the rest go to the onAfterFetch of the ONE aggregate they all read. Anything that would
        // need more than that (two aggregates read, SQL, an order that matters because a node writes what a filter reads, a branch that sends some
        // paths around the aggregates, a flow that cannot be cut cleanly in two) is not translated: a wrong order is worse than a Todo.
        string? Lift(List<JsonObject> calls, List<JsonObject> comments, List<JsonObject> logic)
        {
            if (LiftShape(calls, logic) is { } shape) return shape;
            var graph = new PrepGraph(calls);
            if (LiftReach(graph, calls, logic, out var entry) is { } unreached) return unreached;
            if (LiftOrder(calls, logic, out var writes) is { } clash) return clash;
            if (LiftSplit(graph, calls, logic, entry, out var split) is { } uncut) return uncut;

            // Proven: build the client actions. Every connector is made explicit (through the removed aggregates) and one that leaves the group says End.
            if (split.A.Count > 0) { inInitialize = true; initAction = LiftFlow(graph, UniqueAction("OnInitialize"), split.A, entry, split.InA); inInitialize = false; }
            if (split.B.Count > 0) afterFetch[split.Target!] = LiftFlow(graph, UniqueAction(split.Target + "OnAfterFetch"), split.B, split.BEntry!, split.InB);
            // Comments of the Preparation go to the first handler, after its nodes.
            if ((initAction ?? afterFetch.GetValueOrDefault(split.Target ?? "")) is { } home && home["flow"] is JsonArray hf)
                foreach (var cm in comments) hf.Add(new JsonObject { ["kind"] = "comment", ["text"] = S(cm["text"]) ?? "" });
            foreach (var w in writes) prepWrites.Add(w);
            var calling = logic.Where(n => NodeKind(n) == "execute" && !Leaf(S(n["action"]) ?? S(n["_ref"]) ?? "").Equals("Feedback_Message", StringComparison.OrdinalIgnoreCase)).Select(n => S(n["name"])).ToList();
            if (calling.Count > 0)
            {
                var homes = new[] { initAction is null ? null : $"the client action {S(initAction["name"])} (onInitialize, runs once)", split.B.Count == 0 ? null : $"the client action {S(afterFetch[split.Target!]["name"])} (onAfterFetch of {split.Target}, runs after every fetch)" }.Where(x => x is not null);
                Todo($"its Preparation logic became {string.Join(" and ", homes)} and calls server actions ({string.Join(", ", calling)}): each call costs a request, so these are candidates for a data action");
            }
            return null;
        }

        string? LiftShape(List<JsonObject> calls, List<JsonObject> logic)
        {
            var bad = logic.Where(n => !LiftKinds.Contains(NodeKind(n))).ToList();
            if (bad.Count > 0) return $"{Summary(bad)} cannot be client logic here" + (bad.Any(n => NodeKind(n) == "sql") ? " (a SQL node needs a server action)" : "");
            var names = calls.Select(n => S(n["name"])).ToList();
            if (names.Any(Blank) || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count) return "its nodes have no unique names";
            foreach (var d in logic.Where(n => NodeKind(n) == "destination"))
                if (!External(d) && (S(d["screen"]) is not { Length: > 0 } scr || scr.Contains('.'))) return $"its Destination {S(d["name"])} does not name a screen of this module";   // an External URL is RedirectToURL
            return null;
        }

        // The Preparation's nodes in export order, with the connectors that name no target resolved to the next node.
        sealed class PrepGraph
        {
            readonly List<string> order;
            readonly Dictionary<string, JsonObject> byName;

            public PrepGraph(List<JsonObject> calls)
            {
                byName = calls.ToDictionary(n => S(n["name"])!, StringComparer.OrdinalIgnoreCase);
                order = calls.Select(n => S(n["name"])!).ToList();
            }

            public string Start => order[0];
            public IReadOnlyList<string> Names => order;
            public JsonObject this[string name] => byName[name];
            public bool Has(string name) => byName.ContainsKey(name);

            public string Implicit(JsonObject n) { var i = order.FindIndex(x => x.Equals(S(n["name"]), StringComparison.OrdinalIgnoreCase)); return i + 1 < order.Count ? order[i + 1] : "End"; }

            public List<string> Succ(JsonObject n) => NodeKind(n) switch
            {
                "if" => [S(n["true"]) ?? "End", S(n["false"]) ?? "End"],
                "switch" => Objs(n["cases"]).Select(c => S(c["next"]) ?? "End").Append(S(n["otherwise"]) ?? "End").ToList(),
                "destination" or "raiseexception" => [],
                _ => [S(n["next"]) ?? Implicit(n)],
            };

            public string Resolve(string t) { for (var g = 0; g < 200 && t != "End" && NodeKind(byName[t]) == "aggregate"; g++) t = Succ(byName[t])[0]; return t; }
        }

        // Every connector leads to a node, the first logic node exists, every logic node is reached, and every aggregate sits on every path.
        static string? LiftReach(PrepGraph graph, List<JsonObject> calls, List<JsonObject> logic, out string entry)
        {
            entry = "End";
            if (calls.SelectMany(graph.Succ).Any(t => t != "End" && !graph.Has(t))) return "a connector names a node that is not in the Preparation";
            entry = graph.Resolve(graph.Start);
            if (entry == "End") return "no logic node is reached";

            var reach = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var todo = new Stack<string>(); todo.Push(entry);
            while (todo.Count > 0) { var t = todo.Pop(); if (t == "End" || !reach.Add(t)) continue; foreach (var x in graph.Succ(graph[t])) todo.Push(graph.Resolve(x)); }
            if (logic.FirstOrDefault(n => !reach.Contains(S(n["name"])!)) is { } lost) return $"the node {S(lost["name"])} is not reached";

            // An aggregate on only some paths would be fetched on all of them in Reactive.
            foreach (var g in calls.Where(n => NodeKind(n) == "aggregate"))
            {
                var gn = S(g["name"])!; var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { gn }; var stack = new Stack<string>(); stack.Push(graph.Start); var end = false;
                while (stack.Count > 0) { var t = stack.Pop(); if (t == "End") { end = true; break; } if (!seen.Add(t)) continue; foreach (var x in graph.Succ(graph[t])) stack.Push(x); }
                if (end) return $"the aggregate {gn} is not on every path of the Preparation, and a Reactive aggregate always fetches";
            }
            return null;
        }

        // What the aggregates read must not change under them, nor come from a node of the logic. Gives the roots the logic assigns.
        static string? LiftOrder(List<JsonObject> calls, List<JsonObject> logic, out HashSet<string> writes)
        {
            var logicNames = logic.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var filterRoots = calls.Where(n => NodeKind(n) == "aggregate").SelectMany(n => AggregateExprs(n)).SelectMany(Chains).Select(Root).ToHashSet(StringComparer.OrdinalIgnoreCase);
            writes = logic.Where(n => NodeKind(n) == "assign").SelectMany(n => (n["assign"] as JsonObject ?? []).Select(kv => Chains(kv.Key).FirstOrDefault())).Where(c => c is not null).Select(c => Root(c!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (writes.FirstOrDefault(filterRoots.Contains) is { } clash) return $"it assigns {clash}, which an aggregate reads in its filter or sort, so the order of the assignment and the fetch matters";
            if (logicNames.FirstOrDefault(x => filterRoots.Contains(x)) is { } fromNode) return $"an aggregate reads the output of the node {fromNode}";
            return null;
        }

        static HashSet<string> ReadsOf(IEnumerable<JsonObject> group, HashSet<string> among) =>
            group.SelectMany(NodeExprs).SelectMany(Chains).Select(c => c.Split('.')[0]).Where(among.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The logic before the first node that reads an aggregate (A, onInitialize) and the rest (B, the onAfterFetch of the one aggregate it reads).
        sealed record LiftGroups(List<JsonObject> A, List<JsonObject> B, HashSet<string> InA, HashSet<string> InB, string? BEntry, string? Target);

        static string? LiftSplit(PrepGraph graph, List<JsonObject> calls, List<JsonObject> logic, string entry, out LiftGroups split)
        {
            var aggNames = calls.Where(n => NodeKind(n) == "aggregate").Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var first = logic.FindIndex(n => ReadsOf([n], aggNames).Count > 0);
            var groupA = first < 0 ? logic : logic.Take(first).ToList();
            var groupB = first < 0 ? [] : logic.Skip(first).ToList();
            var inA = groupA.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var inB = groupB.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string? bEntry = null; string? target = null;
            split = new LiftGroups(groupA, groupB, inA, inB, null, null);
            if (groupB.Count > 0)
            {
                var read = ReadsOf(groupB, aggNames);
                if (read.Count != 1) return $"the nodes after the first aggregate read {read.Count} aggregates ({string.Join(", ", read.Order(StringComparer.OrdinalIgnoreCase))}) and a handler belongs to one";
                target = read.First();
                if (groupB.SelectMany(NodeExprs).SelectMany(Chains).Select(c => c.Split('.')[0]).FirstOrDefault(inA.Contains) is { } crossed) return $"the nodes after the first aggregate read the output of {crossed}, which runs earlier";
                if (groupB.Any(n => graph.Succ(n).Select(graph.Resolve).Any(inA.Contains))) return "the flow goes back from the nodes that read an aggregate to the ones that do not";
                if (groupA.Count > 0)
                {
                    if (!inA.Contains(entry)) return "the Preparation starts with a node that reads an aggregate, after others that do not";
                    if (groupA.Any(n => NodeKind(n) is "destination" or "raiseexception")) return "a path of the nodes before the first aggregate ends in a Destination or Raise Exception, so the later nodes would not always run";
                    var exits = groupA.SelectMany(n => graph.Succ(n).Select(graph.Resolve)).Where(t => !inA.Contains(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (exits.Count != 1 || !inB.Contains(exits[0])) return "the nodes before the first aggregate do not all lead into the same node after it, so the flow cannot be cut in two";
                    bEntry = exits[0];
                }
                else bEntry = entry;
            }
            else if (!inA.Contains(entry)) return "no logic node is reached";
            split = new LiftGroups(groupA, groupB, inA, inB, bEntry, target);
            return null;
        }

        JsonObject LiftFlow(PrepGraph graph, string actionName, List<JsonObject> group, string groupEntry, HashSet<string> members)
        {
            string To(string t) { t = t == "End" ? t : graph.Resolve(t); return t != "End" && members.Contains(t) ? S(graph[t]["name"])! : "End"; }
            var flow = new JsonArray();
            foreach (var n in group.OrderBy(n => S(n["name"])!.Equals(groupEntry, StringComparison.OrdinalIgnoreCase) ? 0 : 1))
            {
                var c = (JsonObject)n.DeepClone();
                switch (NodeKind(c))
                {
                    case "if": c["true"] = To(S(c["true"]) ?? "End"); c["false"] = To(S(c["false"]) ?? "End"); break;
                    case "switch":
                        foreach (var cs in Objs(c["cases"])) cs["next"] = To(S(cs["next"]) ?? "End");
                        c["otherwise"] = To(S(c["otherwise"]) ?? "End"); break;
                    case "destination" or "raiseexception": break;
                    default: c["next"] = To(S(c["next"]) ?? graph.Implicit(n)); break;
                }
                flow.Add(Node(c, actionName));
            }
            return new JsonObject { ["name"] = actionName, ["flow"] = flow };
        }

        // Rule 1b. A Preparation whose logic works on the server (SQL, server calls) or cannot be lifted becomes one data action, Preparation: it
        // runs on the server in one request, in the Traditional order, as the Preparation did. Its nodes are the logic, plus the aggregates the logic
        // reads or that read a node's output; the other aggregates stay screen aggregates (one whose filter reads a local the logic sets is fetched
        // on demand, after the data action). A local or input the logic assigns is an output <Name>Value (a data action cannot set screen variables;
        // an output cannot share a local's name): it starts from the local and onAfterFetch copies it back. What the screen reads of a node is an
        // output too: <Query>List (List of the query's one entity or structure; List.Current.<Entity>.X becomes .Current.X), <Query>Count, and
        // <Node>_<Output> of a server action call. Returns null when it was built, else why not (nothing is kept then).
        static readonly HashSet<string> DataKinds = ["assign", "if", "switch", "foreach", "execute", "aggregate", "sql", "raiseexception", "jsonserialize", "jsondeserialize", "exceptionhandler"];
        Dictionary<string, string>? daRenames;   // local -> output, while the data action's nodes are rewritten
        string? daProblem;                       // what the rewrite found that a data action cannot read
        readonly Dictionary<string, (string Kind, string Record)> prepReads = new(StringComparer.OrdinalIgnoreCase);   // node -> what the screen reads of it
        string prepName = "Preparation";
        JsonObject? prepAction, prepHandler;

        static IEnumerable<string> Texts(JsonNode? n, bool skipNames = true)
        {
            switch (n)
            {
                case JsonObject o:
                    foreach (var (k, v) in o) if (!(skipNames && (NameKeys.Contains(k) || k is "sources" or "outputs" or "_path" or "sql" or "left" or "right" or "as" or "function")))
                        foreach (var t in Texts(v, skipNames)) yield return t;
                    break;
                case JsonArray a: foreach (var x in a) foreach (var t in Texts(x, skipNames)) yield return t; break;
                case JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String && S(v) is { } s: yield return s; break;
            }
        }

    }
}
