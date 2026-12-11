using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class ScreenTranslator
{
    internal sealed partial class Run
    {
        // Rewrites the identifiers of an expression text by scanning it like the expression lexer does: string
        // literals, #dates# and comments are copied as they are, an identifier after a dot (a member) or before a colon
        // (a named argument) is never touched. What is rewritten: Session.X -> Client.X (when X is a client variable;
        // every X is recorded), <Form>.Record -> the form's local, <Table>.List and <Table>.LineCount -> the aggregate
        // the table shows (a Reactive table is not a data source). The result is checked with the expression parser:
        // when the original parses and the rewrite does not, the original is kept and a Todo says so.
        string Rw(string? text, string at)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            text = ListCalls(text);
            if (!InData) text = StaticReads(text);   // a data action runs on the server, where Get<Entity> works
            var sb = new StringBuilder();
            int i = 0, n = text.Length;
            var last = '\0';
            while (i < n)
            {
                var c = text[i];
                int j;
                if (c == '"')
                {
                    j = i + 1;
                    while (j < n)
                    {
                        if (text[j] == '"')
                        {
                            if (j + 1 < n && text[j + 1] == '"')
                            {
                                j += 2;
                                continue;
                            }
                            break;
                        }
                        j++;
                    }
                    j = Math.Min(j + 1, n);
                }
                else if (c == '#') { j = text.IndexOf('#', i + 1); j = j < 0 ? n : j + 1; }
                else if (c == '/' && i + 1 < n && text[i + 1] == '/') { j = text.IndexOf('\n', i); if (j < 0) j = n; }
                else if (c == '/' && i + 1 < n && text[i + 1] == '*')
                {
                    j = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    j = j < 0 ? n : j + 2;
                }
                else if (char.IsDigit(c))
                {
                    j = i; while (j < n && char.IsDigit(text[j])) j++;
                    if (j + 1 < n && text[j] == '.' && char.IsDigit(text[j + 1]))
                    {
                        j++;
                        while (j < n && char.IsDigit(text[j])) j++;
                    }
                }
                else if (char.IsLetter(c) || c == '_')
                {
                    j = i; while (j < n && (char.IsLetterOrDigit(text[j]) || text[j] == '_')) j++;
                    var id = text[i..j];
                    var k = j; while (k < n && text[k] == ' ') k++;
                    var member = last == '.';
                    var named = k < n && text[k] == ':' && !(k + 1 < n && text[k + 1] == '=');
                    if (!member && !named && Substitute(text, id, j, at, out var replacement, out var end))
                    {
                        sb.Append(replacement);
                        i = end;
                        last = replacement[^1];
                        continue;
                    }
                }
                else { j = i + 1; }
                sb.Append(text, i, j - i);
                if (!char.IsWhiteSpace(text[j - 1])) last = text[j - 1];
                i = j;
            }
            var result = sb.ToString();
            if (result != text && Expressions.TryParse(text).Ok && !Expressions.TryParse(result).Ok)
            {
                Todo(
                    $"the expression {text} in {at} could not be rewritten safely and was left unchanged; check it for a session variable, a form record or a table name");
                return text;
            }
            return result;
        }

        // Site properties and role checks are read on the server. Traditional screens ran there; a Reactive screen runs
        // in the browser, where Site.X and Check<Role>Role() do not exist. Each one a screen reads becomes an output of
        // its data action ServerValues (one request with the screen's data), so Site.X becomes ServerValues.X and
        // CheckXRole() ServerValues.HasXRole. Aggregate filters run on the server and keep them (serverSide). A site
        // property whose name says it is secret is not sent to the browser (a Todo instead), as Service Studio's
        // converter does.
        internal const string ServerValuesName = "ServerValues";
        readonly SortedDictionary<string, (string Expr, string Type)> serverValues =
            new(StringComparer.OrdinalIgnoreCase);
        bool serverSide, inInitialize;
        static readonly Regex SecretName =
            new(
                @"(api|private|access).*?key|token|secret|pass(word|phrase|key)|pwd|credential|encryption|authentication|authorization|client[_-]?id|connection.*?string",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        void ServerRead(string output, string expr, string type, string at)
        {
            serverValues[output] = (expr, type);
            if (inInitialize)
                Todo(
                    $"{at} reads {expr}, now {ServerValuesName}.{output}; onInitialize runs before the data action {ServerValuesName} has fetched, so move this logic to {ServerValuesName}'s onAfterFetch");
        }

        bool InData => daRenames is not null;
        // server functions called in client expressions (_serverFunctions)
        readonly SortedSet<string> usedFunctions = new(StringComparer.OrdinalIgnoreCase);

        // Rewrites every string inside a JSON value that is an expression (keys in `skip` hold names, not expressions).
        JsonNode? RwTree(JsonNode? n, string at, params string[] skip)
        {
            switch (n)
            {
                case JsonObject o:
                    var copy = new JsonObject();
                    foreach (var (k, v) in o) copy[k] =
                        skip.Contains(k, StringComparer.OrdinalIgnoreCase) ? v?.DeepClone() : RwTree(v, at, skip);
                    return copy;
                case JsonArray a: return new JsonArray(a.Select(x => RwTree(x, at, skip)).ToArray());
                case JsonValue v when S(v) is { } s && v.GetValueKind() == System.Text.Json.JsonValueKind.String:
                    return JsonValue.Create(Rw(s, at));
                default: return n?.DeepClone();
            }
        }

        static readonly Regex StartIndexCall =
            new(
                @"\b(?:RichWidgets\.)?List_Navigation_GetStartIndex\s*\(\s*(\w+)\.Id\b[^()]*\)",
                RegexOptions.CultureInvariant);
        static readonly Regex OrderByCall =
            new(
                @"\b(?:RichWidgets\.)?List_SortColumn_GetOrderBy\s*\(\s*(\w+)\.Id\s*,\s*(""(?:[^""]|"""")*"")\s*\)",
                RegexOptions.CultureInvariant);

        // The calls of the RichWidgets list functions for a list that pages or sorts here become its locals.
        // The index of the ")" that closes a call whose one argument starts at start, or null when there are several
        // arguments or no close.
        static int? OneArgument(string text, int start)
        {
            var depth = 0;
            for (var i = start; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '"')
                {
                    i++;
                    while (i < text.Length && !(text[i] == '"' && !(i + 1 < text.Length && text[i + 1] == '"')))
                        i += text[i] == '"' ? 2 : 1;
                }
                else if (c == '(') depth++;
                else if (c == ')') { if (depth == 0) return i; depth--; }
                else if (c == ',' && depth == 0) return null;
            }
            return null;
        }

        string ListCalls(string text)
        {
            if (currentAction is not null && notifyHandlers.Contains(currentAction)
                && text.Contains("NotifyGetMessage", StringComparison.Ordinal))
                text = Regex.Replace(text, @"\b(?:\(System\)\.)?NotifyGetMessage\s*\(\s*\)", "Message");
            if (paging.Count > 0 && text.Contains("List_Navigation_GetStartIndex", StringComparison.Ordinal))
                text =
                    StartIndexCall.Replace(
                        text, m => paging.TryGetValue(m.Groups[1].Value, out var p) ? p.Start : m.Value);
            if (sorting.Count > 0 && text.Contains("List_SortColumn_GetOrderBy", StringComparison.Ordinal))
                text =
                    OrderByCall.Replace(
                        text, m => sorting.TryGetValue(m.Groups[1].Value, out var s) ? s.Local : m.Value);
            return text;
        }

        // Get<Entity>(<id>).<Entity>.<Attribute> of a static entity of the old module. Get<Entity> is an entity action,
        // a server function that a client expression cannot call; static records never change, so a literal record
        // reads its value here (Id is the record itself), and any other id goes through a client function
        // Get<Entity><Attribute>(Id), a Switch over the records, made once for the module.
        static readonly Regex StaticGet =
            new(@"(?<![\w.])(?:\w+\.)?Get(\w+)\(\s*([^()]*?)\s*\)\.(\w+)\.(\w+)(?!\w)", RegexOptions.CultureInvariant);
        // hoisted to the spec's clientActions by the plan (_clientActions)
        readonly List<JsonObject> clientFunctions = [];

        string StaticReads(string text)
        {
            if (cx.StaticRecords is not { Count: > 0 } statics || !text.Contains("Get", StringComparison.Ordinal))
                return text;
            return StaticGet.Replace(text, m =>
            {
                var entity = m.Groups[1].Value;
                if (!m.Groups[3].Value.Equals(entity, StringComparison.OrdinalIgnoreCase)
                    || !statics.TryGetValue(entity, out var records)) return m.Value;
                var arg = m.Groups[2].Value.Trim();
                var attr = m.Groups[4].Value;
                if (Regex.Match(arg, @"^Entities\.(\w+)\.(\w+)$") is { Success: true } lit
                    && lit.Groups[1].Value.Equals(entity, StringComparison.OrdinalIgnoreCase))
                {
                    if (attr.Equals("Id", StringComparison.OrdinalIgnoreCase)) return arg;
                    var rec =
                        records.FirstOrDefault(
                            r => r.Id.Equals(lit.Groups[2].Value, StringComparison.OrdinalIgnoreCase));
                    return rec.Values is not null
                        && rec.Values.FirstOrDefault(kv => kv.Key.Equals(attr, StringComparison.OrdinalIgnoreCase))
                            .Value is { } v
                        ? (Regex.IsMatch(v.Trim(), @"^(""([^""]|"""")*""|-?\d+(\.\d+)?|True|False)$") ? v.Trim()
                            : "(" + v.Trim() + ")") : m.Value;
                }
                if (attr.Equals("Id", StringComparison.OrdinalIgnoreCase)) return arg;
                var values =
                    records.Select(
                        r =>
                            (
                                r.Id,
                                Value: r.Values.FirstOrDefault(
                                    kv => kv.Key.Equals(attr, StringComparison.OrdinalIgnoreCase)).Value)).ToList();
                // a record without that value: left for a person (validation names it)
                if (values.Count == 0 || values.Any(x => x.Value is null)) return m.Value;
                var fn = $"Get{entity}{attr}";
                if (!clientFunctions.Any(f => S(f["name"]) == fn))
                {
                    var type =
                        values.All(x => Regex.IsMatch(x.Value!.Trim(), @"^-?\d+$")) ? "Integer"
                        : values.All(x => Regex.IsMatch(x.Value!.Trim(), @"^-?\d+(\.\d+)?$")) ? "Decimal"
                        : values.All(x => x.Value!.Trim() is "True" or "False") ? "Boolean" : "Text";
                    var flow = new JsonArray(new JsonObject
                    {
                        ["kind"] = "switch",
                        ["name"] = "Which",
                        ["cases"] =
                            new JsonArray(
                                values.Select(
                                    x => (JsonNode?)new JsonObject
                                    {
                                        ["condition"] = $"Id = Entities.{entity}.{x.Id}",
                                        ["next"] = "Is" + x.Id
                                    }).ToArray()),
                        ["otherwise"] = "End"
                    });
                    foreach (var x in values)
                        flow.Add(
                            new JsonObject
                            {
                                ["kind"] = "assign",
                                ["name"] = "Is" + x.Id,
                                ["assign"] = new JsonObject { ["Value"] = x.Value },
                                ["next"] = "End"
                            });
                    clientFunctions.Add(new JsonObject
                    {
                        ["name"] = fn,
                        ["function"] = true,
                        ["description"] =
                            $"The {attr} of a {entity} record, read in the browser from the static records (oml migrate; Get{entity} is server only).",
                        ["inputs"] =
                            new JsonArray(new JsonObject { ["name"] = "Id", ["type"] = entity + " Identifier" }),
                        ["outputs"] = new JsonArray(new JsonObject { ["name"] = "Value", ["type"] = type }),
                        ["flow"] = flow
                    });
                }
                return $"{fn}({arg})";
            });
        }

        // "{Contact}.[Name] DESC" (the SQL spelling of the RichWidgets sort) as an aggregate sort: "Contact.Name DESC".
        static string SortText(string sql) => Regex.Replace(sql, @"\{(\w+)\}\.\[(\w+)\]", "$1.$2");

        string FreeName(string wanted, string table, int count) =>
            count == 1 && !varTypes.ContainsKey(wanted) && !actionNames.Contains(wanted)
                && !extraLocals.ContainsKey(wanted) ? wanted : table + wanted;

        // Before the Preparation is read: a table or list fed by a Preparation aggregate that pages with
        // List_Navigation (its Start Index reads List_Navigation_GetStartIndex, or a List_Navigation instance names it)
        // gets Integer locals StartIndex and MaxRecords (its Line Count), which the aggregate uses, and a GoToPage
        // handler for the OutSystems UI Pagination block. One whose aggregate sorts by List_SortColumn_GetOrderBy gets
        // a Text local TableSort (the default order, as an aggregate sort) and an OnSort handler. With several such
        // lists, names get the table's name first.
        void ListPatterns()
        {
            var prep =
                Objs((el["preparation"] as JsonObject)?["nodes"])
                    .Where(n => NodeKind(n) == "aggregate" && S(n["name"]) is not null)
                .ToDictionary(n => S(n["name"])!, StringComparer.OrdinalIgnoreCase);
            var navTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in widgetByName.Values.Concat(AllWidgets(el["widgets"])))
                if (WType(w) == "blockinstance"
                    && Leaf(S(w["sourceBlock"]) ?? Prop(w, "sourceBlock") ?? "")
                        .Equals("List_Navigation", StringComparison.OrdinalIgnoreCase))
                    foreach (var (k, v) in w["args"] as JsonObject ?? [])
                        if (k.StartsWith("ListWidget", StringComparison.OrdinalIgnoreCase)
                            && Regex.Match(S(v) ?? "", @"^\s*(\w+)\.Id\s*$") is { Success: true } t)
                            navTargets.Add(t.Groups[1].Value);
            var paged = new List<(string table, string agg, string lines)>();
            var sorted = new List<(string table, string agg, string order)>();
            foreach (var (table, source) in tables)
            {
                var agg = source.Split('.')[0];
                if (!prep.TryGetValue(agg, out var def) || !widgetByName.TryGetValue(table, out var w)) continue;
                var lines = Prop(w, "lineCount");
                if (lines is not null && int.TryParse(lines.Trim(), CultureInfo.InvariantCulture, out var n) && n > 0
                    && ((Prop(w, "startIndex") ?? "")
                        .Contains("List_Navigation_GetStartIndex", StringComparison.Ordinal)
                        || navTargets.Contains(table)))
                    paged.Add((table, agg, lines.Trim()));
                foreach (var s in Objs(def["sorts"]))
                    if (OrderByCall.Match(S(s["attribute"]) ?? "") is { Success: true } m
                        && m.Groups[1].Value.Equals(table, StringComparison.OrdinalIgnoreCase))
                    { sorted.Add((table, agg, Literal(m.Groups[2].Value) ?? "")); break; }
            }
            foreach (var (table, agg, lines) in paged)
            {
                string start = FreeName("StartIndex", table, paged.Count), max =
                    FreeName("MaxRecords", table, paged.Count), handler = FreeName("GoToPage", table, paged.Count);
                extraLocals[start] = new JsonObject { ["name"] = start, ["type"] = "Integer", ["default"] = "0" };
                extraLocals[max] = new JsonObject { ["name"] = max, ["type"] = "Integer", ["default"] = lines };
                varTypes[start] = varTypes[max] = "Integer";
                extraActions.Add(new JsonObject
                {
                    ["name"] = handler,
                    ["inputs"] =
                        new JsonArray(
                            new JsonObject { ["name"] = "NewStartIndex", ["type"] = "Integer", ["mandatory"] = true }),
                    ["flow"] = new JsonArray(
                        new JsonObject
                        {
                            ["kind"] = "assign",
                            ["name"] = "SetStartIndex",
                            ["assign"] = new JsonObject { [start] = "NewStartIndex" },
                            ["next"] = "Refresh" + agg
                        },
                        new JsonObject { ["kind"] = "refreshData", ["name"] = "Refresh" + agg, ["dataSource"] = agg }),
                });
                actionNames.Add(handler);
                paging[table] = new Paging(agg, start, max, handler);
            }
            foreach (var (table, agg, order) in sorted)
            {
                string local = FreeName("TableSort", table, sorted.Count), handler =
                    FreeName("OnSort", table, sorted.Count);
                extraLocals[local] = new JsonObject
                {
                    ["name"] = local,
                    ["type"] = "Text",
                    ["default"] = Quote(SortText(order))
                };
                varTypes[local] = "Text";
                var flow = new JsonArray(
                    new JsonObject
                    {
                        ["kind"] = "if",
                        ["name"] = "SameColumn",
                        ["condition"] = $"{local} = ClickedColumn",
                        ["true"] = "Descending",
                        ["false"] = "Ascending"
                    },
                    new JsonObject
                    {
                        ["kind"] = "assign",
                        ["name"] = "Descending",
                        ["assign"] = new JsonObject { [local] = "ClickedColumn + \" DESC\"" },
                        ["next"] = "Refresh" + agg
                    },
                    new JsonObject
                    {
                        ["kind"] = "assign",
                        ["name"] = "Ascending",
                        ["assign"] = new JsonObject { [local] = "ClickedColumn" },
                        ["next"] = "Refresh" + agg
                    },
                    new JsonObject { ["kind"] = "refreshData", ["name"] = "Refresh" + agg, ["dataSource"] = agg });
                if (paging.TryGetValue(table, out var p))   // a new order starts again at the first page
                {
                    ((JsonObject)flow[1]!)["assign"]![p.Start] = "0";
                    ((JsonObject)flow[2]!)["assign"]![p.Start] = "0";
                }
                extraActions.Add(new JsonObject
                {
                    ["name"] = handler,
                    ["inputs"] =
                        new JsonArray(
                            new JsonObject { ["name"] = "ClickedColumn", ["type"] = "Text", ["mandatory"] = true }),
                    ["flow"] = flow,
                });
                actionNames.Add(handler);
                sorting[table] = new Sorting(agg, local, handler, []);
            }
        }
    }
}
