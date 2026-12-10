// KEYS OF `oml export` READ HERE. Source of truth: src/Core/Specs/Export.cs (E, line numbers) and Describe.WidgetFacts (D). Check both sides against this table.
// The compact JSON drops null, empty arrays and {} (JsonOutput.Prune): EVERY key may be absent, absent = null/empty. Values are TEXT (expressions as typed:
// "\"x\"", True), a JSON boolean only where marked (bool).
// element  kind Screen|Block|Email, name, flow, path, moduleKind Traditional|Mobile|Reactive, title (expr), subject (Email, expr), styleSheet, javaScript (expr),
//          inputs/locals [{name,type,default,mandatory (bool, inputs),description}], access {anonymous,registered (bool),roles[]} (not Email), preparation (a flow),
//          actions [{name,inputs,locals,outputs,flow,_path}], widgets [widget], notes [text] (E 128-164). Reactive-only keys (aggregates, dataActions, onX, events) are not read.
// flow     {nodes[], complete (bool, written whenever there is a flow; = unsupported empty), unsupported [{path,kind,why}]}. Main path from Start first, comments, then
//          handlers; End nodes are not listed, a connector to one says "End"; unnamed nodes and all comments get made-up names (AssignNode -> Assign1) (E 234-298).
// node     kind = a spec kind (assign if switch forEach execute aggregate sql raiseException destination triggerEvent sendEmail refreshData javaScript message comment
//          exceptionHandler jsonSerialize jsonDeserialize ...) or, for a kind the spec lacks, the real one (AjaxRefreshNode) with _props {Property: text} and an
//          "unsupported" entry; name; next|true|false|cycle|otherwise = node name or "End"; condition; cases [{condition,next}]; assign {variable: expr}; recordList;
//          action + _ref (name, or Module.Name); args {parameter: expr}; screen; exception; message (expr); type (message: info|success|warning|error); text (comment);
//          javaScript/inputs/outputs; _async (bool, javaScript); _path. `_reads` does not exist. A Destination or Raise Exception node has no next (E 311-452).
// aggregate (preparation node): sources[] joins[{type,left,right,condition}] filters[] sorts[{attribute,descending,dynamic}] groupBy[{attribute,as}]
//          aggregates[{name,function,attribute}] calculated[{name,expression}] groupFilters groupSorts groupCalculated maxRecords startIndex (text) timeout (int) (E 486-550).
// widget   kind = CLR type name (WebContainer; a Reactive descriptor name), type = spec type (Container Input BlockInstance TableRecords Cell Row If ...: the interface name
//          without Web/Mobile and Widget, E 657-666), name (real names only), path, props {key: text}, attrs {html attribute: expr}, args {parameter: expr}, events
//          {event: handler | {action,args}} (block instance), sourceBlock, children[], true[] false[] (If), header[] row[] (table), placeholders {slot: [widget]} (empty
//          slots are absent) (E 590-653). The translator decides from `type`, then `kind` without Web/Mobile/Widget.
// props    facts (D 99-145): value text variable source sourceBlock visible (not "True") condition targetWidget style inlineStyle tag icon marginLeft inputType (not Text)
//          prompt mandatory (not "False") enabled (not "True") isDefault confirm image url (Image only) onClick onChange (handler names) and one key per Events entry;
//          Combo Box: source (record list) or sourceEntity, sourceAttribute and sourceIdentifierAttribute (Entity.Attribute), specialList (its entries' texts);
//          then destination (screen an On Click goes to, E 619), method (a property of the click event with "Method" in its name, E 623: often absent), then every other
//          readable property named with letters only, first letter lowered (E 621). Those generic names (label, sourceRecordList, sourceRecord, ...) are not checkable here.
// _targets (optional, a node the spec cannot express): {property: element name | [names]}, what an AjaxRefreshNode refreshes; inspect's session variable rows may have `default` (optional).
// NOT in the export: the widgets an Ajax Refresh refreshes when `_targets` is absent, the click method when no property says it, a Link's own
// Url (Export.cs 53 lists Url in FactSources, so only an Image's url is written), a node's reads (`_reads`), End nodes, a block's Reactive events.

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli;

// The screen translator of `oml migrate`: a PURE function from the structured export of one Traditional Web screen, web block or
// email (`oml export`, the keys are in the table above) to the spec entry of the same thing in a Reactive Web module, plus an
// honest list of what is left to do. Nothing here reads a file, starts a process or touches a model. The rules are the owner's: build
// what can be built without guessing, build a stub where a part cannot be translated, and say so in one plain Todo sentence that
// names the element and the widget or action. A spec key is only emitted when skill/reference/spec.md has it.
static class ScreenTranslator
{
    // What the translator needs to know about the migration as a whole.
    internal sealed record Context(
        string OldModule,                                   // name of the old module, for "OldModule.Wrapper" calls
        IReadOnlyDictionary<string, string> Wrappers,       // entity action name ("CreateOrUpdateOrder") -> wrapper name ("Order_CreateOrUpdate")
        IReadOnlySet<string> ClientVariables,               // session variables that become client variables (Session.X -> Client.X)
        IReadOnlySet<string> LocalBlocks,                   // web blocks of the old module (they are translated too, same name)
        string? Layout,                                     // Reactive layout block to use, or null for none
        IReadOnlyList<string> LayoutPlaceholders,           // its placeholder names
        IReadOnlySet<string>? NotifyingBlocks = null,       // blocks of the old module that call Notify (they get a Notify event)
                                                            // Server actions a translated screen may call, as it calls them (a copied action "Name", a wrapper "Old.Order_Create"): output name -> type.
                                                            // Consecutive calls of these in a screen action are merged into one server action (one request).
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? ServerOutputs = null,
        // Copied server actions that read a session variable through an input now (MigratePlan.ThreadSession): action -> (input, variable).
        // A screen's call passes Client.<variable>.
        IReadOnlyDictionary<string, List<(string input, string variable)>>? SessionInputs = null,
        IReadOnlyDictionary<string, string>? ClientTypes = null,          // client variable -> its type, for merged server calls that read one
                                                                          // The old module's static entities and their records (identifier -> attribute -> value expression): Get<Entity>(...) in a screen is
                                                                          // a server function, so its reads become literals or a generated client function (StaticReads).
        IReadOnlyDictionary<string, IReadOnlyList<(string Id, IReadOnlyDictionary<string, string> Values)>>? StaticRecords = null,
        // Session variables kept in the server store (MigratePlan.StoreSessions): name -> type. A screen reads them through its data action
        // SessionValues and writes them with SetSession_<Name>.
        IReadOnlyDictionary<string, string>? StoreVariables = null,
        // The old module's site properties (name -> type) and roles. Site.X and Check<Role>Role() are server only: in a screen they become
        // outputs of the data action ServerValues (ServerReads).
        IReadOnlyDictionary<string, string>? SiteProperties = null,
        IReadOnlySet<string>? Roles = null,
        // The old module's server functions. One a screen calls in a client expression is listed in _serverFunctions; the plan copies it as a
        // client function of the same name (ClientFunctions), so the expression stays as it is.
        IReadOnlySet<string>? ServerFunctions = null,
        // Blocks of Traditional producers migrated earlier ("Old.Block"): an instance uses the same block of the Reactive module (Target "New.Block").
        IReadOnlyDictionary<string, ProducerBlock>? ProducerBlocks = null,
        // The old module's entities (inspect): a Combo Box with a Source Entity becomes a Dropdown over an aggregate of it.
        IReadOnlyDictionary<string, EntityInfo>? Entities = null,
        // Blocks the template's layout shows itself (ApplicationTitle, Menu, UserInfo, and LoginInfo for UserInfo): an old layout placeholder
        // the template's layout lacks that holds only these is left out (_layoutParts says which), not moved into the main content.
        IReadOnlySet<string>? LayoutParts = null);

    // An entity's special attributes, as inspect names them (null: not set): identifier, label, order and is-active.
    internal sealed record EntityInfo(bool Static, string Identifier, string? Label, string? Order, string? IsActive);

    // A migrated producer's block: "New.Block", its inputs and its events (Notify when the block called Notify).
    internal sealed record ProducerBlock(string Target, IReadOnlySet<string> Inputs, IReadOnlySet<string> Events);

    // The blocks among the exports whose actions call Notify (or Deprecated_Notify): in Reactive each gets a Notify event.
    internal static HashSet<string> NotifyingBlocks(IEnumerable<JsonObject> exports) =>
        new(exports.Where(e => string.Equals(Run.S(e["kind"]), "Block", StringComparison.OrdinalIgnoreCase) && Run.S(e["name"]) is not null
                && (e["actions"] as JsonArray ?? []).OfType<JsonObject>().Any(a => ((a["flow"] as JsonObject)?["nodes"] as JsonArray ?? []).OfType<JsonObject>().Any(Run.IsNotify)))
            .Select(e => Run.S(e["name"])!), StringComparer.OrdinalIgnoreCase);

    internal sealed record Result(
        JsonObject? Spec,                                   // one entry for the spec's `screens` or `blocks` list; null when nothing could be built
        string Kind,                                        // "Screen" | "Block" | "Email"
        string Status,                                      // "translated" (nothing left) | "partial" (built, with TODO stubs) | "worklist" (not built)
        List<string> Todo,                                  // what a person or agent must still do, one plain sentence each
        List<string> EntityActions,                         // entity actions its logic calls ("CreateOrUpdateOrder"), for the wrapper list
        List<string> SessionVariables);                     // session variables it reads or writes

    // A UI flow's OnException action (oml export kind OnException). Its nodes go through the screen-action translation: exception handlers,
    // destinations, Feedback_Message as a message node, server calls merged into one server action, queries in a server action. The spec is
    // an entry of the spec's onException ({ name, flow, locals, nodes }); Kind is "UI flow" and its Todos start with the flow's name.
    internal static Result TranslateOnException(JsonObject export, Context context)
    {
        var flow = Run.S(export["uiFlow"]) ?? "MainFlow";
        var el = new JsonObject
        {
            ["kind"] = "OnException",
            ["name"] = flow,
            ["flow"] = flow,
            ["moduleKind"] = export["moduleKind"]?.DeepClone(),
            ["error"] = export["error"]?.DeepClone(),
            ["actions"] = new JsonArray(new JsonObject { ["name"] = Run.S(export["name"]) ?? "OnException", ["locals"] = export["locals"]?.DeepClone(), ["flow"] = export["flow"]?.DeepClone() }),
        };
        return Translate(el, context);
    }

    internal static Result Translate(JsonObject element, Context context)
    {
        try { return new Run(element, context).Go(); }
        catch (Exception e) when (e is InvalidOperationException or InvalidCastException or NullReferenceException or ArgumentException or FormatException or KeyNotFoundException)
        {
            // An export that does not follow the contract is not a crash of the whole migration: it is a worklist entry.
            var kind = Run.S(element["kind"]) is { Length: > 0 } k ? k : "Screen";
            return new Result(null, kind, "worklist", [$"{kind} {Run.S(element["name"]) ?? "?"}: the export could not be read ({e.Message}); rebuild it by hand from oml describe."], [], []);
        }
    }

    // For the plan: is this exported widget a Placeholder (of a layout block)? Decided like every widget, by `type` then `kind`.
    internal static bool IsPlaceholder(JsonObject widget) => Run.WType(widget) == "placeholder";

    // ---------- one translation ----------

    // The user exception that merged server actions raise when the user lacks the screen's roles; the plan adds it to the new module.
    internal const string AccessDenied = "AccessDenied";

    internal sealed class Run
    {
        readonly JsonObject el;
        readonly Context cx;
        readonly string name, kindWord;
        readonly bool onException;   // the element is a UI flow's OnException action (TranslateOnException)
        readonly bool block;
        readonly List<string> todo = [], entityActions = [], session = [];
        readonly HashSet<string> seen = new(StringComparer.Ordinal);
        readonly Dictionary<string, string> forms = new(StringComparer.OrdinalIgnoreCase);    // Form name -> its record local
        readonly Dictionary<string, string> tables = new(StringComparer.OrdinalIgnoreCase);   // table or list name -> its source ("GetOrders.List")
        readonly Dictionary<string, JsonObject> widgetByName = new(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> aggregates = new(StringComparer.OrdinalIgnoreCase);          // screen aggregates built from the Preparation
        readonly HashSet<string> actionNames = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> varTypes = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, JsonObject> extraLocals = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, JsonObject> aggDefs = new(StringComparer.OrdinalIgnoreCase);              // aggregate name -> its Preparation node
        readonly Dictionary<string, JsonObject> optionAggs = new(StringComparer.OrdinalIgnoreCase);           // entity -> the aggregate of a Combo Box's Source Entity
        readonly HashSet<string> prepWrites = new(StringComparer.OrdinalIgnoreCase);                          // variables the lifted Preparation logic assigns
        JsonObject? initAction;                                                                               // the client action behind onInitialize: { name, flow }
        readonly Dictionary<string, JsonObject> afterFetch = new(StringComparer.OrdinalIgnoreCase);           // aggregate name -> the client action behind its onAfterFetch
        readonly List<(string agg, string form, string expr)> afterFills = [];                                // form record = aggregate record, after each fetch
        readonly List<(string form, string expr)> initFills = [];                                             // form record = input or local, at initialize
        // Lists that page or sort the RichWidgets way (List_Navigation, List_Counter, List_SortColumn): table name -> the locals and handlers built.
        sealed record Paging(string Agg, string Start, string Max, string Handler);
        sealed record Sorting(string Agg, string Local, string Handler, List<string> Columns);
        readonly Dictionary<string, Paging> paging = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Sorting> sorting = new(StringComparer.OrdinalIgnoreCase);
        readonly List<JsonObject> extraActions = [];
        string? currentTable;
        bool notifies;                                                                                        // a block action calls Notify: the block gets the Notify event
        readonly HashSet<string> notifyHandlers = new(StringComparer.OrdinalIgnoreCase);                      // actions that handle a block's Notify
        string? currentAction;
        const string SessionValues = "SessionValues";
        readonly SortedSet<string> images = new(StringComparer.OrdinalIgnoreCase);                             // images of the old module the widgets show                                                         // the data action that reads stored session variables
        readonly List<string> layoutParts = [];                                                 // "Placeholder: Block, Block" left out for the template's layout (_layoutParts)
        readonly SortedSet<string> storeUsed = new(StringComparer.OrdinalIgnoreCase);                                                                                 // the table whose header cells are being built

        public Run(JsonObject element, Context context)
        {
            el = element; cx = context;
            block = string.Equals(S(el["kind"]), "Block", StringComparison.OrdinalIgnoreCase);
            onException = string.Equals(S(el["kind"]), "OnException", StringComparison.OrdinalIgnoreCase);
            kindWord = block ? "Block" : onException ? "UI flow" : "Screen";
            name = S(el["name"]) ?? throw new InvalidOperationException("the element has no name");
        }

        // ---------- small helpers ----------

        internal static string? S(JsonNode? n) => n is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString().Trim('"')) : null;
        static string Norm(string? s) => new string((s ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        static bool Blank(string? s) => string.IsNullOrWhiteSpace(s);
        static bool IsTrue(string? v) => v is not null && v.Trim().Equals("True", StringComparison.OrdinalIgnoreCase);
        static bool IsFalse(string? v) => Blank(v) || v!.Trim().Equals("False", StringComparison.OrdinalIgnoreCase);
        static string Leaf(string s) => s[(s.LastIndexOfAny(['.', '/']) + 1)..];
        static string Quote(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";
        static IEnumerable<JsonObject> Objs(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        // A flag as the export writes it: a JSON boolean (mandatory, complete, _async) or the text True/False of an expression.
        static bool? Flag(JsonNode? n) => n is JsonValue v ? v.TryGetValue<bool>(out var b) ? b : S(v) is { } t && bool.TryParse(t.Trim(), out var tb) ? tb : null : null;
        // The widget kind that decides its translation: `type` (the spec's name, Export.WidgetType), else `kind` without the Web or Mobile
        // prefix and the Widget suffix (the CLR or interface name), compared without case, spaces and punctuation.
        internal static string WType(JsonObject w)
        {
            var raw = S(w["type"]);
            if (Norm(raw) is "web" or "mobile") raw = null;   // an older export named some widgets only by their prefix: the kind is the widget
            var t = Norm(raw is { Length: > 0 } ? raw : S(w["kind"]));
            foreach (var prefix in new[] { "web", "mobile" }) if (t.StartsWith(prefix, StringComparison.Ordinal) && t.Length > prefix.Length) { t = t[prefix.Length..]; break; }
            return t.EndsWith("widget", StringComparison.Ordinal) && t.Length > 6 ? t[..^6] : t;
        }
        // A node kind without the Node suffix: a spec kind (assign, forEach) or the real kind of an unsupported node (AjaxRefreshNode).
        static string NodeKind(JsonObject n) { var k = Norm(S(n["kind"])); return k.EndsWith("node", StringComparison.Ordinal) && k.Length > 4 ? k[..^4] : k; }
        // Export writes `complete` whenever there is a flow, and means "nothing unsupported"; read it that way when it is missing.
        static bool Complete(JsonObject flow) => Flag(flow["complete"]) ?? !Objs(flow["unsupported"]).Any();

        void Todo(string text)
        {
            var line = $"{kindWord} {name}: {text.TrimEnd('.', ' ')}.";
            if (seen.Add(line)) todo.Add(line);
        }

        // The literal a quoted expression holds, or null when it is not a plain string literal.
        static string? Literal(string expr)
        {
            var e = expr.Trim();
            if (e.Length < 2 || e[0] != '"' || e[^1] != '"') return null;
            var inner = e[1..^1];
            for (var i = 0; i < inner.Length; i++)
                if (inner[i] == '"') { if (i + 1 < inner.Length && inner[i + 1] == '"') i++; else return null; }
            return inner.Replace("\"\"", "\"");
        }

        // ---------- expression rewriting ----------

        // Rewrites the identifiers of an expression text by scanning it like the expression lexer does: string literals, #dates# and comments are
        // copied as they are, an identifier after a dot (a member) or before a colon (a named argument) is never touched. What is rewritten:
        // Session.X -> Client.X (when X is a client variable; every X is recorded), <Form>.Record -> the form's local, <Table>.List and
        // <Table>.LineCount -> the aggregate the table shows (a Reactive table is not a data source). The result is checked with the
        // expression parser: when the original parses and the rewrite does not, the original is kept and a Todo says so.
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
                    var id = text[i..j];
                    var k = j; while (k < n && text[k] == ' ') k++;
                    var member = last == '.';
                    var named = k < n && text[k] == ':' && !(k + 1 < n && text[k + 1] == '=');
                    if (!member && !named && Substitute(text, id, j, at, out var replacement, out var end)) { sb.Append(replacement); i = end; last = replacement[^1]; continue; }
                }
                else { j = i + 1; }
                sb.Append(text, i, j - i);
                if (!char.IsWhiteSpace(text[j - 1])) last = text[j - 1];
                i = j;
            }
            var result = sb.ToString();
            if (result != text && Expressions.TryParse(text).Ok && !Expressions.TryParse(result).Ok)
            {
                Todo($"the expression {text} in {at} could not be rewritten safely and was left unchanged; check it for a session variable, a form record or a table name");
                return text;
            }
            return result;
        }

        // Site properties and role checks are read on the server. Traditional screens ran there; a Reactive screen runs in the browser, where
        // Site.X and Check<Role>Role() do not exist. Each one a screen reads becomes an output of its data action ServerValues (one request
        // with the screen's data), so Site.X becomes ServerValues.X and CheckXRole() ServerValues.HasXRole. Aggregate filters run on the server
        // and keep them (serverSide). A site property whose name says it is secret is not sent to the browser (a Todo instead), as Service
        // Studio's converter does.
        internal const string ServerValuesName = "ServerValues";
        readonly SortedDictionary<string, (string Expr, string Type)> serverValues = new(StringComparer.OrdinalIgnoreCase);
        bool serverSide, inInitialize;
        static readonly Regex SecretName = new(@"(api|private|access).*?key|token|secret|pass(word|phrase|key)|pwd|credential|encryption|authentication|authorization|client[_-]?id|connection.*?string",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        void ServerRead(string output, string expr, string type, string at)
        {
            serverValues[output] = (expr, type);
            if (inInitialize) Todo($"{at} reads {expr}, now {ServerValuesName}.{output}; onInitialize runs before the data action {ServerValuesName} has fetched, so move this logic to {ServerValuesName}'s onAfterFetch");
        }

        bool InData => daRenames is not null;
        readonly SortedSet<string> usedFunctions = new(StringComparer.OrdinalIgnoreCase);   // server functions called in client expressions (_serverFunctions)

        // A query of the Preparation data action read on the screen: <Q>.List is the output <Q>List, whose records are the entity itself
        // (List.Current.<Entity>.X is List.Current.X); <Q>.Count is <Q>Count.
        bool PrepQuery(string text, string q, int after, out string replacement, out int end)
        {
            replacement = ""; end = after;
            var m = Regex.Match(text[after..], @"^\s*\.\s*(List|Count)(?!\w)");
            if (!m.Success || prepReads.GetValueOrDefault(q) is not { Kind: "query" } read) return false;
            if (m.Groups[1].Value.Equals("Count", StringComparison.OrdinalIgnoreCase)) { replacement = $"{prepName}.{q}Count"; end = after + m.Length; return true; }
            replacement = $"{prepName}.{q}List"; end = after + m.Length;
            var cur = Regex.Match(text[end..], @"^\s*\.\s*Current\s*\.\s*(\w+)(?!\w)");
            if (cur.Success && cur.Groups[1].Value.Equals(Leaf(read.Record), StringComparison.OrdinalIgnoreCase)) { replacement += ".Current"; end += cur.Length; }
            return true;
        }

        // One identifier that starts a path (not a member): the rewrite, and where the scan resumes.
        bool Substitute(string text, string id, int after, string at, out string replacement, out int end)
        {
            replacement = ""; end = after;
            if (InData)
            {
                // In the Preparation data action: what the logic writes is the output that stands for it; the browser's names are refused.
                if (daRenames!.TryGetValue(id, out var renamed)) { replacement = renamed; return true; }
                if (id.Equals("Session", StringComparison.OrdinalIgnoreCase) && after < text.Length && text[after] == '.') daProblem ??= $"{at} reads a session variable, which a data action cannot";
                else if (forms.ContainsKey(id) || tables.ContainsKey(id) || widgetByName.ContainsKey(id)) daProblem ??= $"{at} reads the widget {id}, which a data action cannot";
                return false;
            }
            if (!serverSide && cx.ServerFunctions?.FirstOrDefault(f => f.Equals(id, StringComparison.OrdinalIgnoreCase)) is { } fn && Regex.IsMatch(text[after..], @"^\s*\("))
            { usedFunctions.Add(fn); return false; }   // the browser calls the client copy of the same name
            if (prepReads.TryGetValue(id, out var pr))
            {
                if (pr.Kind == "query") return PrepQuery(text, id, after, out replacement, out end);
                var cm = Regex.Match(text[after..], @"^\s*\.\s*(\w+)");
                if (cm.Success) { replacement = $"{prepName}.{id}_{cm.Groups[1].Value}"; end = after + cm.Length; return true; }
                return false;
            }
            if (!serverSide && id.Equals("Site", StringComparison.OrdinalIgnoreCase) && after < text.Length && text[after] == '.' && cx.SiteProperties is { Count: > 0 } sites)
            {
                var m = Regex.Match(text[(after + 1)..], @"^[A-Za-z_]\w*");
                if (!m.Success || sites.Keys.FirstOrDefault(k => k.Equals(m.Value, StringComparison.OrdinalIgnoreCase)) is not { } prop) return false;
                if (SecretName.IsMatch(prop))
                {
                    Todo($"{at} reads the site property Site.{prop}, which only the server can read, and its name says it is secret, so it is not sent to the browser; read it in a server action and return only what the screen needs");
                    return false;
                }
                ServerRead(prop, "Site." + prop, sites[prop], at);
                replacement = ServerValuesName; return true;   // ".X" follows as it is
            }
            if (!serverSide && cx.Roles is { Count: > 0 } roles && Regex.Match(id, @"^Check(\w+)Role$") is { Success: true } rm
                && roles.FirstOrDefault(r => r.Equals(rm.Groups[1].Value, StringComparison.OrdinalIgnoreCase)) is { } role)
            {
                var call = Regex.Match(text[after..], @"^\s*\(\s*(?:GetUserId\s*\(\s*\)\s*)?\)");
                if (!call.Success)
                {
                    Todo($"{at} calls {id} for a user that may not be the current one, which only the server can check; check it in a server action");
                    return false;
                }
                ServerRead($"Has{role}Role", $"Check{role}Role()", "Boolean", at);
                replacement = $"{ServerValuesName}.Has{role}Role"; end = after + call.Length; return true;
            }
            // Traditional-only built-ins: GetExceptionURL() and GetPersonalAreaName() have no Reactive counterpart and become "" with a Todo.
            // GetUser(GetUserId()).User.X calls an entity action, which runs on the server only: it becomes ServerValues.UserX.
            if (Regex.IsMatch(id, "^(GetExceptionURL|GetPersonalAreaName)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) && Regex.Match(text[after..], @"^\s*\(\s*\)") is { Success: true } none)
            {
                Todo($"{at} calls {id}(), which Reactive does not have ({(id.StartsWith("GetE", StringComparison.OrdinalIgnoreCase) ? "the address that raised the exception is not known" : "there are no personal areas")}); it is \"\" now, so check what the logic does with it");
                replacement = "\"\""; end = after + none.Length; return true;
            }
            // A server function of a Traditional UI library (RichWidgets Date_PrettyFormat) that the map replaces: Reactive cannot reference the library.
            if ((UiLibraryMap.Action("RichWidgets." + id) ?? UiLibraryMap.Action("OutSystemsUIWeb." + id)) is { Replace: { } template } lib
                && Regex.Match(text[after..], @"^\s*\(") is { Success: true } open && OneArgument(text, after + open.Length) is { } close)
            {
                var arg = Rw(text[(after + open.Length)..close].Trim(), at);
                replacement = template.Replace("{0}", arg); end = close + 1;
                Todo($"{at} calls {lib.Traditional}, which Reactive cannot reference; it is {replacement} now, without the library's wording: write a function of your own for that, or use FormatDateTime");
                return true;
            }
            if (!serverSide && id.Equals("GetUser", StringComparison.OrdinalIgnoreCase)
                && Regex.Match(text[after..], @"^\s*\(\s*GetUserId\s*\(\s*\)\s*\)\s*\.\s*User\s*\.\s*(Name|Username|Email|MobilePhone|External_Id|Is_Active)(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) is { Success: true } user)
            {
                var attr = user.Groups[1].Value;
                ServerRead("User" + attr, $"GetUser(GetUserId()).User.{attr}", attr.Equals("Is_Active", StringComparison.OrdinalIgnoreCase) ? "Boolean" : "Text", at);
                replacement = $"{ServerValuesName}.User{attr}"; end = after + user.Length; return true;
            }
            if (id.Equals("Session", StringComparison.OrdinalIgnoreCase) && after < text.Length && text[after] == '.')
            {
                var m = Regex.Match(text[(after + 1)..], @"^[A-Za-z_]\w*");
                if (!m.Success) return false;
                var variable = m.Value;
                if (!session.Contains(variable, StringComparer.OrdinalIgnoreCase)) session.Add(variable);
                if (cx.ClientVariables.Any(v => v.Equals(variable, StringComparison.OrdinalIgnoreCase))) { replacement = "Client"; return true; }
                if (cx.StoreVariables?.Keys.FirstOrDefault(v => v.Equals(variable, StringComparison.OrdinalIgnoreCase)) is { } stored)
                { storeUsed.Add(stored); replacement = SessionValues; return true; }
                Todo($"{at} uses the session variable Session.{variable}, which is not one of the client variables, so it is left as it is; keep it on the server (read it in a data action or server action) or add it to the client variables");
                return false;
            }
            if (forms.TryGetValue(id, out var local) && text.AsSpan(after).StartsWith(".Record", StringComparison.OrdinalIgnoreCase)
                && (after + 7 >= text.Length || !(char.IsLetterOrDigit(text[after + 7]) || text[after + 7] == '_')))
            { replacement = local; end = after + 7; return true; }
            if (paging.TryGetValue(id, out var pg) && text.AsSpan(after).StartsWith(".LineCount", StringComparison.OrdinalIgnoreCase)
                && (after + 10 >= text.Length || !(char.IsLetterOrDigit(text[after + 10]) || text[after + 10] == '_')))
            { replacement = pg.Max; end = after + 10; return true; }
            if (tables.TryGetValue(id, out var source))
            {
                // A table on a query of the Preparation data action: <Table>.List is that query's list output.
                if (Regex.Match(source, @"^(\w+)\.List$") is { Success: true } tq && prepReads.GetValueOrDefault(tq.Groups[1].Value) is { Kind: "query" }
                    && text.AsSpan(after).StartsWith(".List", StringComparison.OrdinalIgnoreCase))
                    return PrepQuery(text, tq.Groups[1].Value, after, out replacement, out end);
                if (text.AsSpan(after).StartsWith(".List", StringComparison.OrdinalIgnoreCase) && (after + 5 >= text.Length || !(char.IsLetterOrDigit(text[after + 5]) || text[after + 5] == '_')))
                { replacement = source; end = after + 5; return true; }
                if (text.AsSpan(after).StartsWith(".LineCount", StringComparison.OrdinalIgnoreCase) && (after + 10 >= text.Length || !(char.IsLetterOrDigit(text[after + 10]) || text[after + 10] == '_')))
                { replacement = source + ".Length"; end = after + 10; return true; }
            }
            return false;
        }

        // Rewrites every string inside a JSON value that is an expression (keys in `skip` hold names, not expressions).
        JsonNode? RwTree(JsonNode? n, string at, params string[] skip)
        {
            switch (n)
            {
                case JsonObject o:
                    var copy = new JsonObject();
                    foreach (var (k, v) in o) copy[k] = skip.Contains(k, StringComparer.OrdinalIgnoreCase) ? v?.DeepClone() : RwTree(v, at, skip);
                    return copy;
                case JsonArray a: return new JsonArray(a.Select(x => RwTree(x, at, skip)).ToArray());
                case JsonValue v when S(v) is { } s && v.GetValueKind() == System.Text.Json.JsonValueKind.String: return JsonValue.Create(Rw(s, at));
                default: return n?.DeepClone();
            }
        }

        // ---------- lists that page and sort (RichWidgets List_Navigation, List_Counter, List_SortColumn) ----------

        static readonly Regex StartIndexCall = new(@"\b(?:RichWidgets\.)?List_Navigation_GetStartIndex\s*\(\s*(\w+)\.Id\b[^()]*\)", RegexOptions.CultureInvariant);
        static readonly Regex OrderByCall = new(@"\b(?:RichWidgets\.)?List_SortColumn_GetOrderBy\s*\(\s*(\w+)\.Id\s*,\s*(""(?:[^""]|"""")*"")\s*\)", RegexOptions.CultureInvariant);

        // The calls of the RichWidgets list functions for a list that pages or sorts here become its locals.
        // The index of the ")" that closes a call whose one argument starts at start, or null when there are several arguments or no close.
        static int? OneArgument(string text, int start)
        {
            var depth = 0;
            for (var i = start; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '"') { i++; while (i < text.Length && !(text[i] == '"' && !(i + 1 < text.Length && text[i + 1] == '"'))) i += text[i] == '"' ? 2 : 1; }
                else if (c == '(') depth++;
                else if (c == ')') { if (depth == 0) return i; depth--; }
                else if (c == ',' && depth == 0) return null;
            }
            return null;
        }

        string ListCalls(string text)
        {
            if (currentAction is not null && notifyHandlers.Contains(currentAction) && text.Contains("NotifyGetMessage", StringComparison.Ordinal))
                text = Regex.Replace(text, @"\b(?:\(System\)\.)?NotifyGetMessage\s*\(\s*\)", "Message");
            if (paging.Count > 0 && text.Contains("List_Navigation_GetStartIndex", StringComparison.Ordinal))
                text = StartIndexCall.Replace(text, m => paging.TryGetValue(m.Groups[1].Value, out var p) ? p.Start : m.Value);
            if (sorting.Count > 0 && text.Contains("List_SortColumn_GetOrderBy", StringComparison.Ordinal))
                text = OrderByCall.Replace(text, m => sorting.TryGetValue(m.Groups[1].Value, out var s) ? s.Local : m.Value);
            return text;
        }

        // Get<Entity>(<id>).<Entity>.<Attribute> of a static entity of the old module. Get<Entity> is an entity action, a server function that a
        // client expression cannot call; static records never change, so a literal record reads its value here (Id is the record itself), and
        // any other id goes through a client function Get<Entity><Attribute>(Id), a Switch over the records, made once for the module.
        static readonly Regex StaticGet = new(@"(?<![\w.])(?:\w+\.)?Get(\w+)\(\s*([^()]*?)\s*\)\.(\w+)\.(\w+)(?!\w)", RegexOptions.CultureInvariant);
        readonly List<JsonObject> clientFunctions = [];   // hoisted to the spec's clientActions by the plan (_clientActions)

        string StaticReads(string text)
        {
            if (cx.StaticRecords is not { Count: > 0 } statics || !text.Contains("Get", StringComparison.Ordinal)) return text;
            return StaticGet.Replace(text, m =>
            {
                var entity = m.Groups[1].Value;
                if (!m.Groups[3].Value.Equals(entity, StringComparison.OrdinalIgnoreCase) || !statics.TryGetValue(entity, out var records)) return m.Value;
                var arg = m.Groups[2].Value.Trim();
                var attr = m.Groups[4].Value;
                if (Regex.Match(arg, @"^Entities\.(\w+)\.(\w+)$") is { Success: true } lit && lit.Groups[1].Value.Equals(entity, StringComparison.OrdinalIgnoreCase))
                {
                    if (attr.Equals("Id", StringComparison.OrdinalIgnoreCase)) return arg;
                    var rec = records.FirstOrDefault(r => r.Id.Equals(lit.Groups[2].Value, StringComparison.OrdinalIgnoreCase));
                    return rec.Values is not null && rec.Values.FirstOrDefault(kv => kv.Key.Equals(attr, StringComparison.OrdinalIgnoreCase)).Value is { } v
                        ? (Regex.IsMatch(v.Trim(), @"^(""([^""]|"""")*""|-?\d+(\.\d+)?|True|False)$") ? v.Trim() : "(" + v.Trim() + ")") : m.Value;
                }
                if (attr.Equals("Id", StringComparison.OrdinalIgnoreCase)) return arg;
                var values = records.Select(r => (r.Id, Value: r.Values.FirstOrDefault(kv => kv.Key.Equals(attr, StringComparison.OrdinalIgnoreCase)).Value)).ToList();
                if (values.Count == 0 || values.Any(x => x.Value is null)) return m.Value;   // a record without that value: left for a person (validation names it)
                var fn = $"Get{entity}{attr}";
                if (!clientFunctions.Any(f => S(f["name"]) == fn))
                {
                    var type = values.All(x => Regex.IsMatch(x.Value!.Trim(), @"^-?\d+$")) ? "Integer" : values.All(x => Regex.IsMatch(x.Value!.Trim(), @"^-?\d+(\.\d+)?$")) ? "Decimal"
                        : values.All(x => x.Value!.Trim() is "True" or "False") ? "Boolean" : "Text";
                    var flow = new JsonArray(new JsonObject
                    {
                        ["kind"] = "switch",
                        ["name"] = "Which",
                        ["cases"] = new JsonArray(values.Select(x => (JsonNode?)new JsonObject { ["condition"] = $"Id = Entities.{entity}.{x.Id}", ["next"] = "Is" + x.Id }).ToArray()),
                        ["otherwise"] = "End"
                    });
                    foreach (var x in values) flow.Add(new JsonObject { ["kind"] = "assign", ["name"] = "Is" + x.Id, ["assign"] = new JsonObject { ["Value"] = x.Value }, ["next"] = "End" });
                    clientFunctions.Add(new JsonObject
                    {
                        ["name"] = fn,
                        ["function"] = true,
                        ["description"] = $"The {attr} of a {entity} record, read in the browser from the static records (oml migrate; Get{entity} is server only).",
                        ["inputs"] = new JsonArray(new JsonObject { ["name"] = "Id", ["type"] = entity + " Identifier" }),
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
            count == 1 && !varTypes.ContainsKey(wanted) && !actionNames.Contains(wanted) && !extraLocals.ContainsKey(wanted) ? wanted : table + wanted;

        // Before the Preparation is read: a table or list fed by a Preparation aggregate that pages with List_Navigation (its Start Index reads
        // List_Navigation_GetStartIndex, or a List_Navigation instance names it) gets Integer locals StartIndex and MaxRecords (its Line Count), which
        // the aggregate uses, and a GoToPage handler for the OutSystems UI Pagination block. One whose aggregate sorts by List_SortColumn_GetOrderBy
        // gets a Text local TableSort (the default order, as an aggregate sort) and an OnSort handler. With several such lists, names get the table's name first.
        void ListPatterns()
        {
            var prep = Objs((el["preparation"] as JsonObject)?["nodes"]).Where(n => NodeKind(n) == "aggregate" && S(n["name"]) is not null)
                .ToDictionary(n => S(n["name"])!, StringComparer.OrdinalIgnoreCase);
            var navTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in widgetByName.Values.Concat(AllWidgets(el["widgets"])))
                if (WType(w) == "blockinstance" && Leaf(S(w["sourceBlock"]) ?? Prop(w, "sourceBlock") ?? "").Equals("List_Navigation", StringComparison.OrdinalIgnoreCase))
                    foreach (var (k, v) in w["args"] as JsonObject ?? [])
                        if (k.StartsWith("ListWidget", StringComparison.OrdinalIgnoreCase) && Regex.Match(S(v) ?? "", @"^\s*(\w+)\.Id\s*$") is { Success: true } t) navTargets.Add(t.Groups[1].Value);
            var paged = new List<(string table, string agg, string lines)>();
            var sorted = new List<(string table, string agg, string order)>();
            foreach (var (table, source) in tables)
            {
                var agg = source.Split('.')[0];
                if (!prep.TryGetValue(agg, out var def) || !widgetByName.TryGetValue(table, out var w)) continue;
                var lines = Prop(w, "lineCount");
                if (lines is not null && int.TryParse(lines.Trim(), CultureInfo.InvariantCulture, out var n) && n > 0
                    && ((Prop(w, "startIndex") ?? "").Contains("List_Navigation_GetStartIndex", StringComparison.Ordinal) || navTargets.Contains(table)))
                    paged.Add((table, agg, lines.Trim()));
                foreach (var s in Objs(def["sorts"]))
                    if (OrderByCall.Match(S(s["attribute"]) ?? "") is { Success: true } m && m.Groups[1].Value.Equals(table, StringComparison.OrdinalIgnoreCase))
                    { sorted.Add((table, agg, Literal(m.Groups[2].Value) ?? "")); break; }
            }
            foreach (var (table, agg, lines) in paged)
            {
                string start = FreeName("StartIndex", table, paged.Count), max = FreeName("MaxRecords", table, paged.Count), handler = FreeName("GoToPage", table, paged.Count);
                extraLocals[start] = new JsonObject { ["name"] = start, ["type"] = "Integer", ["default"] = "0" };
                extraLocals[max] = new JsonObject { ["name"] = max, ["type"] = "Integer", ["default"] = lines };
                varTypes[start] = varTypes[max] = "Integer";
                extraActions.Add(new JsonObject
                {
                    ["name"] = handler,
                    ["inputs"] = new JsonArray(new JsonObject { ["name"] = "NewStartIndex", ["type"] = "Integer", ["mandatory"] = true }),
                    ["flow"] = new JsonArray(
                        new JsonObject { ["kind"] = "assign", ["name"] = "SetStartIndex", ["assign"] = new JsonObject { [start] = "NewStartIndex" }, ["next"] = "Refresh" + agg },
                        new JsonObject { ["kind"] = "refreshData", ["name"] = "Refresh" + agg, ["dataSource"] = agg }),
                });
                actionNames.Add(handler);
                paging[table] = new Paging(agg, start, max, handler);
            }
            foreach (var (table, agg, order) in sorted)
            {
                string local = FreeName("TableSort", table, sorted.Count), handler = FreeName("OnSort", table, sorted.Count);
                extraLocals[local] = new JsonObject { ["name"] = local, ["type"] = "Text", ["default"] = Quote(SortText(order)) };
                varTypes[local] = "Text";
                var flow = new JsonArray(
                    new JsonObject { ["kind"] = "if", ["name"] = "SameColumn", ["condition"] = $"{local} = ClickedColumn", ["true"] = "Descending", ["false"] = "Ascending" },
                    new JsonObject { ["kind"] = "assign", ["name"] = "Descending", ["assign"] = new JsonObject { [local] = "ClickedColumn + \" DESC\"" }, ["next"] = "Refresh" + agg },
                    new JsonObject { ["kind"] = "assign", ["name"] = "Ascending", ["assign"] = new JsonObject { [local] = "ClickedColumn" }, ["next"] = "Refresh" + agg },
                    new JsonObject { ["kind"] = "refreshData", ["name"] = "Refresh" + agg, ["dataSource"] = agg });
                if (paging.TryGetValue(table, out var p))   // a new order starts again at the first page
                {
                    ((JsonObject)flow[1]!)["assign"]![p.Start] = "0";
                    ((JsonObject)flow[2]!)["assign"]![p.Start] = "0";
                }
                extraActions.Add(new JsonObject
                {
                    ["name"] = handler,
                    ["inputs"] = new JsonArray(new JsonObject { ["name"] = "ClickedColumn", ["type"] = "Text", ["mandatory"] = true }),
                    ["flow"] = flow,
                });
                actionNames.Add(handler);
                sorting[table] = new Sorting(agg, local, handler, []);
            }
        }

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

        // ---------- the entry point ----------

        public Result Go()
        {
            var kind = S(el["kind"]) ?? "Screen";
            if (el["error"] is not null) return Worklist(kind, $"{kind} {name}: the export failed ({S(el["error"])}); rebuild it by hand from oml describe.");
            var moduleKind = S(el["moduleKind"]);
            if (moduleKind is not null && !moduleKind.Equals("Traditional", StringComparison.OrdinalIgnoreCase))
                return Worklist(kind, $"{kind} {name}: it comes from a {moduleKind} module, and oml migrate translates only Traditional Web screens, blocks and emails.");
            if (kind.Equals("Email", StringComparison.OrdinalIgnoreCase)) return Email();
            if (onException) return OnException();
            if (!kind.Equals("Screen", StringComparison.OrdinalIgnoreCase) && !block)
                return Worklist(kind, $"{kind} {name}: only screens, web blocks and emails can be translated.");

            Collect(el["widgets"]);
            foreach (var a in Objs(el["actions"])) if (S(a["name"]) is { } an) actionNames.Add(an);
            foreach (var v in Objs(el["inputs"]).Concat(Objs(el["locals"]))) if (S(v["name"]) is { } vn) varTypes[vn] = S(v["type"]) ?? "Text";
            ListPatterns();
            foreach (var w in AllWidgets(el["widgets"]))
                if (WType(w) == "blockinstance" && w["events"] is JsonObject evs && evs["Notify"] is { } h && Notifies(S(w["sourceBlock"]) ?? "")
                    && S(h is JsonObject ho ? ho["action"] : h) is { } hn) notifyHandlers.Add(hn);
            // The method of a click is decided in Click (a destination means Navigate, an action means Submit), which says so when it cannot: the note is not repeated.
            foreach (var note in el["notes"] as JsonArray ?? []) if (S(note) is { Length: > 0 } text && !text.Contains("the method of its On Click")) Todo($"the export could read it only in part: {text}");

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
            if (storeUsed.Count > 0)   // the screen reads stored session variables: a data action, with the key from the client variable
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
            if (S(el["styleSheet"]) is { Length: > 0 } css) spec["styleSheet"] = css;
            // Its own JavaScript becomes a script of the new module that it requires (the plan writes scripts/<Name>Script.js). Reactive loads no jQuery
            // and has no osjs: code that uses them must be rewritten.
            if (S(el["javaScript"]) is { Length: > 0 } js)
            {
                spec["_javaScript"] = js;
                if (Regex.IsMatch(js, @"\bjQuery\b|\bosjs\b|\$\s*\(|\$\.\w"))
                    Todo($"its JavaScript is now the script {name}Script, but it uses jQuery or osjs, which Reactive does not load; rewrite it with plain JavaScript (document.querySelector, addEventListener)");
            }

            return new Result(spec, kindWord, todo.Count == 0 ? "translated" : "partial", todo, entityActions, session);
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
            var bad = logic.Where(n => !LiftKinds.Contains(NodeKind(n))).ToList();
            if (bad.Count > 0) return $"{Summary(bad)} cannot be client logic here" + (bad.Any(n => NodeKind(n) == "sql") ? " (a SQL node needs a server action)" : "");
            var names = calls.Select(n => S(n["name"])).ToList();
            if (names.Any(Blank) || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count) return "its nodes have no unique names";
            foreach (var d in logic.Where(n => NodeKind(n) == "destination"))
                if (!External(d) && (S(d["screen"]) is not { Length: > 0 } scr || scr.Contains('.'))) return $"its Destination {S(d["name"])} does not name a screen of this module";   // an External URL is RedirectToURL
            var byName = calls.ToDictionary(n => S(n["name"])!, StringComparer.OrdinalIgnoreCase);
            var order = names.Select(x => x!).ToList();

            string Implicit(JsonObject n) { var i = order.FindIndex(x => x.Equals(S(n["name"]), StringComparison.OrdinalIgnoreCase)); return i + 1 < order.Count ? order[i + 1] : "End"; }
            List<string> Succ(JsonObject n) => NodeKind(n) switch
            {
                "if" => [S(n["true"]) ?? "End", S(n["false"]) ?? "End"],
                "switch" => Objs(n["cases"]).Select(c => S(c["next"]) ?? "End").Append(S(n["otherwise"]) ?? "End").ToList(),
                "destination" or "raiseexception" => [],
                _ => [S(n["next"]) ?? Implicit(n)],
            };
            if (calls.SelectMany(Succ).Any(t => t != "End" && !byName.ContainsKey(t))) return "a connector names a node that is not in the Preparation";
            string Resolve(string t) { for (var g = 0; g < 200 && t != "End" && NodeKind(byName[t]) == "aggregate"; g++) t = Succ(byName[t])[0]; return t; }
            var entry = Resolve(order[0]);
            if (entry == "End") return "no logic node is reached";

            var reach = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var todo = new Stack<string>(); todo.Push(entry);
            while (todo.Count > 0) { var t = todo.Pop(); if (t == "End" || !reach.Add(t)) continue; foreach (var x in Succ(byName[t])) todo.Push(Resolve(x)); }
            if (logic.FirstOrDefault(n => !reach.Contains(S(n["name"])!)) is { } lost) return $"the node {S(lost["name"])} is not reached";

            // An aggregate on only some paths would be fetched on all of them in Reactive.
            foreach (var g in calls.Where(n => NodeKind(n) == "aggregate"))
            {
                var gn = S(g["name"])!; var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { gn }; var stack = new Stack<string>(); stack.Push(order[0]); var end = false;
                while (stack.Count > 0) { var t = stack.Pop(); if (t == "End") { end = true; break; } if (!seen.Add(t)) continue; foreach (var x in Succ(byName[t])) stack.Push(x); }
                if (end) return $"the aggregate {gn} is not on every path of the Preparation, and a Reactive aggregate always fetches";
            }

            var aggNames = calls.Where(n => NodeKind(n) == "aggregate").Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var logicNames = logic.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            HashSet<string> ReadsOf(IEnumerable<JsonObject> group, HashSet<string> among) =>
                group.SelectMany(NodeExprs).SelectMany(Chains).Select(c => c.Split('.')[0]).Where(among.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // What the aggregates read must not change under them, nor come from a node of the logic.
            var filterRoots = calls.Where(n => NodeKind(n) == "aggregate").SelectMany(n => AggregateExprs(n)).SelectMany(Chains).Select(Root).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var writes = logic.Where(n => NodeKind(n) == "assign").SelectMany(n => (n["assign"] as JsonObject ?? []).Select(kv => Chains(kv.Key).FirstOrDefault())).Where(c => c is not null).Select(c => Root(c!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (writes.FirstOrDefault(filterRoots.Contains) is { } clash) return $"it assigns {clash}, which an aggregate reads in its filter or sort, so the order of the assignment and the fetch matters";
            if (logicNames.FirstOrDefault(x => filterRoots.Contains(x)) is { } fromNode) return $"an aggregate reads the output of the node {fromNode}";

            var first = logic.FindIndex(n => ReadsOf([n], aggNames).Count > 0);
            var groupA = first < 0 ? logic : logic.Take(first).ToList();
            var groupB = first < 0 ? [] : logic.Skip(first).ToList();
            var inA = groupA.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var inB = groupB.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string? bEntry = null; string? target = null;
            if (groupB.Count > 0)
            {
                var read = ReadsOf(groupB, aggNames);
                if (read.Count != 1) return $"the nodes after the first aggregate read {read.Count} aggregates ({string.Join(", ", read.Order(StringComparer.OrdinalIgnoreCase))}) and a handler belongs to one";
                target = read.First();
                if (groupB.SelectMany(NodeExprs).SelectMany(Chains).Select(c => c.Split('.')[0]).FirstOrDefault(inA.Contains) is { } crossed) return $"the nodes after the first aggregate read the output of {crossed}, which runs earlier";
                if (groupB.Any(n => Succ(n).Select(Resolve).Any(inA.Contains))) return "the flow goes back from the nodes that read an aggregate to the ones that do not";
                if (groupA.Count > 0)
                {
                    if (!inA.Contains(entry)) return "the Preparation starts with a node that reads an aggregate, after others that do not";
                    if (groupA.Any(n => NodeKind(n) is "destination" or "raiseexception")) return "a path of the nodes before the first aggregate ends in a Destination or Raise Exception, so the later nodes would not always run";
                    var exits = groupA.SelectMany(n => Succ(n).Select(Resolve)).Where(t => !inA.Contains(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (exits.Count != 1 || !inB.Contains(exits[0])) return "the nodes before the first aggregate do not all lead into the same node after it, so the flow cannot be cut in two";
                    bEntry = exits[0];
                }
                else bEntry = entry;
            }
            else if (!inA.Contains(entry)) return "no logic node is reached";

            // Proven: build the client actions. Every connector is made explicit (through the removed aggregates) and one that leaves the group says End.
            JsonObject Flow(string actionName, List<JsonObject> group, string groupEntry, HashSet<string> members)
            {
                string To(string t) { t = t == "End" ? t : Resolve(t); return t != "End" && members.Contains(t) ? S(byName[t]["name"])! : "End"; }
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
                        default: c["next"] = To(S(c["next"]) ?? Implicit(n)); break;
                    }
                    flow.Add(Node(c, actionName));
                }
                return new JsonObject { ["name"] = actionName, ["flow"] = flow };
            }
            if (groupA.Count > 0) { inInitialize = true; initAction = Flow(UniqueAction("OnInitialize"), groupA, entry, inA); inInitialize = false; }
            if (groupB.Count > 0) afterFetch[target!] = Flow(UniqueAction(target + "OnAfterFetch"), groupB, bEntry!, inB);
            // Comments of the Preparation go to the first handler, after its nodes.
            if ((initAction ?? afterFetch.GetValueOrDefault(target ?? "")) is { } home && home["flow"] is JsonArray hf)
                foreach (var cm in comments) hf.Add(new JsonObject { ["kind"] = "comment", ["text"] = S(cm["text"]) ?? "" });
            foreach (var w in writes) prepWrites.Add(w);
            var calling = logic.Where(n => NodeKind(n) == "execute" && !Leaf(S(n["action"]) ?? S(n["_ref"]) ?? "").Equals("Feedback_Message", StringComparison.OrdinalIgnoreCase)).Select(n => S(n["name"])).ToList();
            if (calling.Count > 0)
            {
                var homes = new[] { initAction is null ? null : $"the client action {S(initAction["name"])} (onInitialize, runs once)", groupB.Count == 0 ? null : $"the client action {S(afterFetch[target!]["name"])} (onAfterFetch of {target}, runs after every fetch)" }.Where(x => x is not null);
                Todo($"its Preparation logic became {string.Join(" and ", homes)} and calls server actions ({string.Join(", ", calling)}): each call costs a request, so these are candidates for a data action");
            }
            return null;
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

        string? DataAction(List<JsonObject> calls, List<JsonObject> comments, List<JsonObject> logic, JsonArray screenAggs)
        {
            var bad = logic.Where(n => !DataKinds.Contains(NodeKind(n))).ToList();
            if (bad.Count > 0) return $"{Summary(bad)} cannot run in a data action, which runs on the server and cannot navigate or show a message";
            foreach (var x in logic.Where(n => NodeKind(n) == "execute"))
            {
                var act = S(x["action"]) ?? S(x["_ref"]) ?? "";
                if (IsNotify(x) || Leaf(act).Equals("Feedback_Message", StringComparison.OrdinalIgnoreCase)
                    || (UiLibraryMap.IsLibrary(act) || !act.Contains('.')) && UiLibraryMap.Action(act.Contains('.') ? act : "RichWidgets." + Leaf(act)) is { ReactiveKind: "clientAction" })
                    return $"it calls {act}, which runs in the browser";
            }
            var names = calls.Select(n => S(n["name"])).ToList();
            if (names.Any(Blank) || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count) return "its nodes have no unique names";
            var byName = calls.ToDictionary(n => S(n["name"])!, StringComparer.OrdinalIgnoreCase);
            var order = names.Select(x => x!).ToList();
            string Implicit(JsonObject n) { var i = order.FindIndex(x => x.Equals(S(n["name"]), StringComparison.OrdinalIgnoreCase)); return i + 1 < order.Count ? order[i + 1] : "End"; }
            if (calls.Any(n => Connectors.Select(k => S(n[k])).Concat(Objs(n["cases"]).Select(c => S(c["next"]))).Any(t => t is not null && t != "End" && !byName.ContainsKey(t))))
                return "a connector names a node that is not in the Preparation";

            var aggNames = calls.Where(n => NodeKind(n) == "aggregate").Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var logicNames = logic.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            HashSet<string> RootsIn(IEnumerable<string> texts, HashSet<string> among) => texts.SelectMany(Chains).Select(Root).Where(among.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Locals and inputs the logic assigns; Session.X cannot be written from a data action.
            var targets = logic.Where(n => NodeKind(n) == "assign").SelectMany(n => (n["assign"] as JsonObject ?? []).Select(kv => Chains(kv.Key).FirstOrDefault())).OfType<string>().Select(Root).ToList();
            if (targets.FirstOrDefault(t => t.StartsWith("Session.", StringComparison.OrdinalIgnoreCase)) is { } sw) return $"it sets {sw}, which a data action cannot";
            if (targets.FirstOrDefault(t => !varTypes.ContainsKey(t) && !t.Equals("Site", StringComparison.OrdinalIgnoreCase)) is { } unknown) return $"it assigns {unknown}, which is not an input or local of the screen";
            var written = targets.Where(varTypes.ContainsKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // The aggregates that go in: read by the logic, or reading a node's output. The others stay; one that reads an assigned local refetches after.
            var moved = RootsIn(logic.SelectMany(n => Texts(n)), aggNames);
            var refetch = new List<string>();
            foreach (var a in calls.Where(n => NodeKind(n) == "aggregate" && !moved.Contains(S(n["name"])!)))
            {
                var roots = AggregateExprs(a).SelectMany(Chains).Select(Root).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (roots.Any(logicNames.Contains)) moved.Add(S(a["name"])!);
                else if (roots.Any(written.Contains)) refetch.Add(S(a["name"])!);
            }
            foreach (var m in moved)
            {
                if (paging.Values.Any(p => p.Agg.Equals(m, StringComparison.OrdinalIgnoreCase)) || sorting.Values.Any(s => s.Agg.Equals(m, StringComparison.OrdinalIgnoreCase)))
                    return $"the aggregate {m} pages or sorts a list and its logic reads it";
                if (afterFills.Any(f => f.agg.Equals(m, StringComparison.OrdinalIgnoreCase)) || forms.Values.Any(f => f.StartsWith(m + ".", StringComparison.OrdinalIgnoreCase)))
                    return $"a form shows a record of the aggregate {m}, which its logic reads";
            }

            // What the screen reads of the nodes that go in: every text outside the Preparation, and the aggregates that stay.
            var outside = Texts(el["widgets"]).Concat(Texts(el["actions"])).Concat(S(el["title"]) is { } tt ? [tt] : [])
                .Concat(calls.Where(n => NodeKind(n) == "aggregate" && !moved.Contains(S(n["name"])!)).SelectMany(n => AggregateExprs(n)));
            var inside = moved.Concat(logicNames).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var outputs = new List<(string Name, string Type, string Value)>();
            var reads = new Dictionary<string, (string Kind, string Record)>(StringComparer.OrdinalIgnoreCase);
            foreach (var chain in outside.SelectMany(Chains).Where(c => inside.Contains(c.Split('.')[0])).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
            {
                var parts = chain.Split('.');
                var node = byName[parts[0]];
                var nn = S(node["name"])!;
                switch (NodeKind(node))
                {
                    case "aggregate" or "sql":
                        if (parts.Length < 2) continue;
                        var record = QueryRecord(node);
                        if (record is null) return $"the screen reads {nn}, whose records hold several entities or computed values, which a data action output cannot hold";
                        reads[nn] = ("query", record);
                        if (parts[1].Equals("List", StringComparison.OrdinalIgnoreCase) && !outputs.Any(o => o.Name.Equals(nn + "List", StringComparison.OrdinalIgnoreCase)))
                            outputs.Add((nn + "List", "List of " + record, nn + ".List"));
                        else if (parts[1].Equals("Count", StringComparison.OrdinalIgnoreCase) && NodeKind(node) == "aggregate" && !outputs.Any(o => o.Name.Equals(nn + "Count", StringComparison.OrdinalIgnoreCase)))
                            outputs.Add((nn + "Count", "Long Integer", nn + ".Count"));
                        else if (!parts[1].Equals("List", StringComparison.OrdinalIgnoreCase) && !parts[1].Equals("Count", StringComparison.OrdinalIgnoreCase))
                            return $"the screen reads {chain}, which a data action output does not give";
                        break;
                    case "execute":
                        if (parts.Length < 2) continue;
                        var act = S(node["action"]) ?? S(node["_ref"]) ?? "";
                        if (cx.ServerOutputs?.GetValueOrDefault(act)?.FirstOrDefault(kv => kv.Key.Equals(parts[1], StringComparison.OrdinalIgnoreCase)) is not { Key: { } ok, Value: { } type })
                            return $"the screen reads {chain}, an output of {act} whose type is not known here";
                        reads[nn] = ("call", "");
                        if (!outputs.Any(o => o.Name.Equals($"{nn}_{ok}", StringComparison.OrdinalIgnoreCase))) outputs.Add(($"{nn}_{ok}", type, $"{nn}.{ok}"));
                        break;
                    default: return $"the screen reads {chain}, a node of the Preparation";
                }
            }

            // The data action: the start values of what the logic writes, the nodes (connectors made explicit, around the aggregates that stay),
            // the outputs the screen reads, then End.
            var taken = new HashSet<string>(varTypes.Keys.Concat(order).Concat(outputs.Select(o => o.Name)), StringComparer.OrdinalIgnoreCase);
            var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in written.Order(StringComparer.OrdinalIgnoreCase)) { var r = w + "Value"; for (var i = 2; !taken.Add(r); i++) r = w + "Value" + i; renames[w] = r; }
            string Resolve(string t) { for (var g = 0; g < 200 && t != "End" && NodeKind(byName[t]) == "aggregate" && !moved.Contains(t); g++) t = S(byName[t]["next"]) ?? Implicit(byName[t]); return t; }
            const string SetOutputs = "SetOutputs";
            var hasOutputs = outputs.Count > 0;
            string To(string? t, JsonObject n) { t = Resolve(t ?? Implicit(n)); return t == "End" && hasOutputs ? SetOutputs : t == "End" ? "End" : S(byName[t]["name"])!; }
            var entry = Resolve(order[0]);

            var mark = (todo: todo.Count, actions: entityActions.Count, server: new SortedDictionary<string, (string, string)>(serverValues, StringComparer.OrdinalIgnoreCase));
            var an = UniqueAction("Preparation");
            var flow = new JsonArray();
            if (renames.Count > 0)
                flow.Add(new JsonObject
                {
                    ["kind"] = "assign",
                    ["name"] = UniqueIn(taken, "Start" + "Values"),
                    ["assign"] = new JsonObject(renames.Select(kv => KeyValuePair.Create(kv.Value, (JsonNode?)JsonValue.Create(kv.Key)))),
                    ["next"] = entry == "End" && hasOutputs ? SetOutputs : entry
                });
            daRenames = renames; serverSide = true; daProblem = null;
            try
            {
                foreach (var n in calls.Where(n => NodeKind(n) != "aggregate" || moved.Contains(S(n["name"])!)))
                {
                    var c = (JsonObject)n.DeepClone();
                    JsonObject o;
                    switch (NodeKind(c))
                    {
                        case "aggregate" or "sql":
                            o = QueryNode(c);
                            o["next"] = To(S(c["next"]), c);
                            break;
                        case "jsonserialize" or "jsondeserialize":
                            o = (JsonObject)RwTree(c, $"the node {S(c["name"])}", [.. NameKeys, "sql", "outputs", "_path", "dataType"])!;
                            o.Remove("_path");
                            o["next"] = To(S(c["next"]), c);
                            break;
                        default:
                            switch (NodeKind(c))
                            {
                                case "if": c["true"] = To(S(c["true"]), c); c["false"] = To(S(c["false"]), c); break;
                                case "switch": foreach (var cs in Objs(c["cases"])) cs["next"] = To(S(cs["next"]), c); c["otherwise"] = To(S(c["otherwise"]), c); break;
                                case "foreach": c["cycle"] = To(S(c["cycle"]), c); c["next"] = To(S(c["next"]), c); break;
                                case "raiseexception": break;
                                default: c["next"] = To(S(c["next"]), c); break;
                            }
                            o = Node(c, an);
                            break;
                    }
                    flow.Add(o);
                }
            }
            finally { daRenames = null; serverSide = false; }
            if (daProblem is { } problem)
            {
                todo.RemoveRange(mark.todo, todo.Count - mark.todo); entityActions.RemoveRange(mark.actions, entityActions.Count - mark.actions);
                serverValues.Clear(); foreach (var (k, v) in mark.server) serverValues[k] = v;
                actionNames.Remove(an);
                return problem;
            }
            if (hasOutputs)
                flow.Add(new JsonObject { ["kind"] = "assign", ["name"] = SetOutputs, ["assign"] = new JsonObject(outputs.Select(o => KeyValuePair.Create(o.Name, (JsonNode?)JsonValue.Create(o.Value)))), ["next"] = "End" });
            foreach (var cm in comments) flow.Add(new JsonObject { ["kind"] = "comment", ["text"] = S(cm["text"]) ?? "" });
            var outs = renames.Select(kv => (Name: kv.Value, Type: varTypes[kv.Key])).Concat(outputs.Select(o => (o.Name, o.Type)));
            prepName = an;
            prepAction = new JsonObject
            {
                ["name"] = an,
                ["description"] = "The Preparation of the Traditional screen, on the server in one request (oml migrate).",
                ["outputs"] = new JsonArray(outs.Select(o => (JsonNode?)new JsonObject { ["name"] = o.Name, ["type"] = o.Type }).ToArray()),
                ["flow"] = flow,
            };
            foreach (var (k, v) in reads) prepReads[k] = v;
            // Back on the screen: the moved aggregates go, the locals take the values, the aggregates that read them fetch again.
            foreach (var a in screenAggs.OfType<JsonObject>().Where(a => moved.Contains(S(a["name"]) ?? "")).ToList()) screenAggs.Remove(a);
            foreach (var m in moved) { aggregates.Remove(m); aggDefs.Remove(m); }
            if (renames.Count > 0 || refetch.Count > 0)
            {
                var hflow = new JsonArray();
                var steps = new List<JsonObject>();
                if (renames.Count > 0) steps.Add(new JsonObject { ["kind"] = "assign", ["name"] = "TakeValues", ["assign"] = new JsonObject(renames.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create($"{an}.{kv.Value}")))) });
                foreach (var r in refetch)
                {
                    steps.Add(new JsonObject { ["kind"] = "refreshData", ["name"] = "Refresh" + r, ["dataSource"] = r });
                    if (screenAggs.OfType<JsonObject>().FirstOrDefault(a => string.Equals(S(a["name"]), r, StringComparison.OrdinalIgnoreCase)) is { } sa) sa["fetch"] = "onDemand";
                }
                for (var i = 0; i < steps.Count; i++) { steps[i]["next"] = i + 1 < steps.Count ? S(steps[i + 1]["name"]) : "End"; hflow.Add(steps[i]); }
                prepHandler = new JsonObject { ["name"] = UniqueAction(an + "OnAfterFetch"), ["flow"] = hflow };
                prepAction["onAfterFetch"] = S(prepHandler["name"]);
            }
            return null;
        }

        static string UniqueIn(HashSet<string> taken, string wanted) { var u = wanted; for (var i = 2; !taken.Add(u); i++) u = wanted + i; return u; }

        // Rule 2 and the lifecycle: a form record filled from an input or local at initialize, or from an aggregate after its fetch, becomes an assign
        // at the start of the handler (made if there is none); then the handlers are added to the actions and named by their keys.
        void Lifecycle(JsonArray aggs, JsonArray actions, JsonObject spec)
        {
            JsonObject Prepend(JsonObject? action, string baseName, List<(string form, string expr)> fills)
            {
                action ??= new JsonObject { ["name"] = UniqueAction(baseName), ["flow"] = new JsonArray() };
                var flow = (JsonArray)action["flow"]!;
                var used = flow.OfType<JsonObject>().Select(n => S(n["name"])).Where(x => x is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var made = new List<JsonObject>();
                foreach (var (form, expr) in fills)
                {
                    var nm = "Fill" + form; for (var i = 2; !used.Add(nm); i++) nm = "Fill" + form + i;
                    made.Add(new JsonObject { ["kind"] = "assign", ["name"] = nm, ["assign"] = new JsonObject { [form] = expr } });
                }
                for (var i = 0; i < made.Count; i++)
                {
                    var next = i + 1 < made.Count ? S(made[i + 1]["name"]) : flow.Count > 0 ? S(flow[0]!["name"]) : null;
                    if (next is not null) made[i]["next"] = next;
                }
                for (var i = made.Count - 1; i >= 0; i--) flow.Insert(0, made[i]);
                return action;
            }
            if (initFills.Count > 0) initAction = Prepend(initAction, "OnInitialize", initFills);
            foreach (var g in afterFills.GroupBy(f => f.agg, StringComparer.OrdinalIgnoreCase))
                afterFetch[g.Key] = Prepend(afterFetch.GetValueOrDefault(g.Key), g.Key + "OnAfterFetch", g.Select(f => (f.form, f.expr)).ToList());
            foreach (var a in aggs.OfType<JsonObject>())
                if (S(a["name"]) is { } an && afterFetch.TryGetValue(an, out var act)) { a["onAfterFetch"] = S(act["name"]); actions.Add(act); }
            if (initAction is not null) { actions.Add(initAction); spec["onInitialize"] = S(initAction["name"]); }
        }

        static string Summary(List<JsonObject> nodes)
        {
            var parts = nodes.Select(n =>
            {
                var kind = S(n["kind"]) ?? "node";
                var target = S(n["action"]) ?? S(n["screen"]) ?? S(n["_ref"]);
                var nm = S(n["name"]);
                return string.Join(' ', new[] { kind, nm, target is not null && target != nm ? $"({target})" : null }.Where(x => !Blank(x)));
            });
            return string.Join(", ", parts);
        }

        // A UI flow's OnException: the one action, translated as a screen action is (the Traditional abort-transaction flag goes: a client
        // action has no transaction, and a merged server action rolls back on its own). It must start with an exception handler; a stub
        // (what could not be translated) gives no spec, so the template's or the module's own handler is not replaced by an empty one.
        Result OnException()
        {
            var a = Objs(el["actions"]).First();
            var act = Action(a);
            var nodes = act["flow"] as JsonArray ?? [];
            var first = nodes.OfType<JsonObject>().FirstOrDefault(n => S(n["kind"]) != "comment");
            if (first is null || S(first["kind"]) != "exceptionHandler")
            {
                if (first is not null) Todo($"its OnException does not start with an exception handler after the translation; build it by hand");
                return new Result(null, kindWord, "worklist", todo, entityActions, session);
            }
            var spec = new JsonObject { ["name"] = S(act["name"]), ["flow"] = name };
            if (act["locals"] is JsonArray { Count: > 0 } locals) spec["locals"] = locals.DeepClone();
            spec["nodes"] = nodes.DeepClone();
            if (serverActions.Count > 0) spec["_serverActions"] = new JsonArray(serverActions.Select(x => (JsonNode?)x.DeepClone()).ToArray());
            if (usedFunctions.Count > 0) spec["_serverFunctions"] = new JsonArray(usedFunctions.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            return new Result(spec, kindWord, todo.Count == 0 ? "translated" : "partial", todo, entityActions, session);
        }

        // ---------- screen and block actions ----------

        static readonly HashSet<string> ActionKinds = ["assign", "if", "switch", "foreach", "execute", "destination", "raiseexception", "message", "comment", "javascript", "end", "ajaxrefresh", "exceptionhandler", "refreshdata", "download"];

        JsonObject Action(JsonObject a)
        {
            var an = S(a["name"]) ?? "Action";
            currentAction = an;
            var o = new JsonObject { ["name"] = an };
            if (Vars(a["inputs"], true) is { Count: > 0 } i) o["inputs"] = i;
            if (notifyHandlers.Contains(an) && (a["flow"]?.ToJsonString() ?? "").Contains("NotifyGetMessage", StringComparison.Ordinal))
            {
                var ins = o["inputs"] as JsonArray ?? new JsonArray();
                if (!ins.OfType<JsonObject>().Any(x => string.Equals(S(x["name"]), "Message", StringComparison.OrdinalIgnoreCase)))
                    ins.Add(new JsonObject { ["name"] = "Message", ["type"] = "Text", ["mandatory"] = false });
                o["inputs"] = ins;
            }
            if (Vars(a["outputs"], false) is { Count: > 0 } outs) o["outputs"] = outs;
            if (Vars(a["locals"], false) is { Count: > 0 } l) o["locals"] = l;
            var mark = (todo: todo.Count, actions: entityActions.Count, server: serverActions.Count, values: new SortedDictionary<string, (string, string)>(serverValues, StringComparer.OrdinalIgnoreCase));
            var (flow, why) = ActionFlow(an, a);
            currentAction = null;
            string? mergeWhy = null;
            if (flow is not null)
            {
                // The queries go into a server action with the server calls next to them (Merge); when one cannot, nothing of the flow is kept.
                o["flow"] = flow; StoreWrites(o);
                mergeWhy = Merge(o);
                if (mergeWhy is null && (o["flow"] as JsonArray)!.OfType<JsonObject>().Any(n => S(n["kind"]) is "aggregate" or "sql")) mergeWhy = "a query node has no name";
                if (mergeWhy is not null)
                {
                    todo.RemoveRange(mark.todo, todo.Count - mark.todo); entityActions.RemoveRange(mark.actions, entityActions.Count - mark.actions);
                    serverActions.RemoveRange(mark.server, serverActions.Count - mark.server);
                    serverValues.Clear(); foreach (var (k, v) in mark.values) serverValues[k] = v;
                    flow = null;
                }
            }
            if (flow is null)
            {
                o["flow"] = new JsonArray(new JsonObject { ["kind"] = "comment", ["text"] = $"TODO migrate: {why ?? $"its queries could not be moved into a server action ({mergeWhy})"}" });
                var nodes = Objs((a["flow"] as JsonObject)?["nodes"]).ToList();
                var did = nodes.Count > 0 ? $"; the original did: {Summary(nodes)}" : "";
                var notify = nodes.Any(IsNotify);
                var queries = nodes.Where(n => NodeKind(n) is "aggregate" or "sql").ToList();
                if (block && notify)
                    Todo($"the action {an} calls Notify, which Reactive does not have; create a block event (the spec's events key, for example OnNotify), fire it in this action with a triggerEvent node and handle it on every instance with events{did}");
                else if (queries.Count > 0 && mergeWhy is not null)
                {
                    // What the later nodes read from the queries: the paths that start with a query node's name, as typed.
                    var queryNames = queries.Select(n => S(n["name"])).Where(x => !Blank(x)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var reads = nodes.Where(n => NodeKind(n) is not ("aggregate" or "sql")).SelectMany(NodeExprs).SelectMany(Chains).Where(c => queryNames.Contains(c.Split('.')[0])).Distinct().ToList();
                    Todo($"the action {an} was created as a stub because it contains {Summary(queries)}, which need a server action, and they could not be moved into one ({mergeWhy}); create a server action that runs this query and returns what the later nodes read ({(reads.Count > 0 ? string.Join(", ", reads) : "nothing is read from it")}), call it here, and replace those reads{did}");
                }
                else Todo($"the action {an} was created as a stub because {why}{did}");
            }
            return o;
        }

        internal static bool IsNotify(JsonObject n) => NodeKind(n) == "execute" && Leaf(S(n["action"]) ?? S(n["_ref"]) ?? "") is var l && (l.Equals("Notify", StringComparison.OrdinalIgnoreCase) || l.Equals("Deprecated_Notify", StringComparison.OrdinalIgnoreCase));

        // The Ajax Refresh node is the one unsupported thing that is handled (DropRefreshes); its entry says so in `why` (Export.cs 445), so another
        // reason on a node of that kind (a repeated name) still makes a stub.
        bool Handled(JsonObject u) => AjaxEntry(u)
            || NodeKind(u) == "refreshdata" && Regex.Match(S(u["why"]) ?? "", @"^it refreshes (\w+), which is not an aggregate or data action of a screen or block \(a Preparation aggregate\)") is { Success: true } m && aggregates.Contains(m.Groups[1].Value);

        static bool AjaxEntry(JsonObject u) => NodeKind(u) == "ajaxrefresh" && (S(u["why"]) ?? "").Contains("Ajax Refresh node", StringComparison.Ordinal)
            || NodeKind(u) == "destination" && (S(u["why"]) ?? "").Contains("ExternalURL", StringComparison.Ordinal);   // it becomes RedirectToURL
        static bool External(JsonObject n) => NodeKind(n) == "destination" && S(n["_ref"]) == "ExternalURL";

        (JsonArray? flow, string? why) ActionFlow(string an, JsonObject a)
        {
            if (a["flow"] is not JsonObject f) return (null, "its flow could not be read from the export");
            var nodes = Objs(f["nodes"]).ToList();
            var unsupported = Objs(f["unsupported"]).ToList();
            if (unsupported.FirstOrDefault(u => !Handled(u)) is { } bad)
                return (null, $"it contains {S(bad["kind"])} ({S(bad["why"]) ?? "unsupported"}) at {S(bad["path"])}");
            if (!Complete(f) && unsupported.Count == 0) return (null, "the export marks its flow as incomplete");
            foreach (var n in nodes)
            {
                var kind = NodeKind(n);
                var nn = S(n["name"]) ?? S(n["kind"]);
                if (!ActionKinds.Contains(kind) && kind is not ("aggregate" or "sql"))   // a query goes into a server action (Merge)
                    return (null, $"it contains a {S(n["kind"])} node ({nn}) that has no client equivalent here");
                if (IsNotify(n) && !block) return (null, $"it calls Notify at {nn}");
                if (kind == "destination" && !External(n) && (S(n["screen"]) is not { Length: > 0 } scr || scr.Contains('.')))
                    return (null, $"its Destination {nn} does not name a screen of this module");
            }
            if (nodes.Any(n => NodeKind(n) == "ajaxrefresh")) nodes = DropRefreshes(nodes, an);
            var result = new JsonArray();
            foreach (var n in nodes) result.Add(NodeKind(n) is "aggregate" or "sql" ? QueryNode(n) : Node(n, an));
            return (result, null);
        }

        static readonly string[] AggregateKeys = ["sources", "joins", "filters", "sorts", "groupBy", "aggregates", "calculated", "groupFilters", "groupSorts", "groupCalculated", "maxRecords", "startIndex", "timeout"];

        // A query copied for a server action or a data action: its expressions rewritten as on the server (Site.X stays), its connector kept.
        JsonObject QueryNode(JsonObject c)
        {
            var keep = serverSide; serverSide = true;
            try
            {
                JsonObject o;
                if (NodeKind(c) == "aggregate")
                {
                    o = new JsonObject { ["kind"] = "aggregate", ["name"] = S(c["name"]) };
                    foreach (var key in AggregateKeys)
                        if (c[key] is { } v) o[key] = RwTree(v, $"the aggregate {S(c["name"])}", "name", "sources", "type", "function", "as", "left", "right");
                }
                else { o = (JsonObject)RwTree(c, $"the node {S(c["name"])}", [.. NameKeys, "sql", "outputs", "_path", "dataType"])!; o.Remove("_path"); o.Remove("next"); }
                if (S(c["next"]) is { } nx) o["next"] = nx;
                return o;
            }
            finally { serverSide = keep; }
        }

        // The record of a query's list when it is one entity or structure (List.Current.<Record>.X), else null (several entities, groups, computed values).
        static string? QueryRecord(JsonObject node) => NodeKind(node) == "sql"
            ? (node["outputs"] as JsonArray is { Count: 1 } so ? S(so[0]) : null)
            : (node["sources"] as JsonArray is { Count: 1 } src && !new[] { "groupBy", "aggregates", "calculated" }.Any(k => node[k] is JsonArray { Count: > 0 }) ? S(src[0])?.Split(' ')[0] : null);

        // The names a query's own expressions start with: its entities and aliases, joined entities, group and computed names.
        static HashSet<string> QueryNames(JsonObject n)
        {
            var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in (n["sources"] as JsonArray ?? []).Concat(n["outputs"] as JsonArray ?? []).Select(x => S(x)).OfType<string>())
                foreach (var w in s.Split(' ', StringSplitOptions.RemoveEmptyEntries)) if (!w.Equals("as", StringComparison.OrdinalIgnoreCase)) own.Add(Leaf(w));
            foreach (var j in Objs(n["joins"])) foreach (var k in new[] { "left", "right" }) if (S(j[k]) is { } e) own.Add(Leaf(e.Split(' ')[0]));
            foreach (var g in Objs(n["groupBy"])) if (S(g["as"]) is { } x) own.Add(x);
            foreach (var g in Objs(n["aggregates"]).Concat(Objs(n["calculated"])).Concat(Objs(n["groupCalculated"]))) if (S(g["name"]) is { } x) own.Add(x);
            if (S(n["dataType"]) is { } dt) own.Add(Leaf(dt));
            return own;
        }

        // Ajax Refresh nodes. The export cannot express them, but names in `_targets` (when the export has them) say which widgets they refresh. A table or
        // list fed by a screen aggregate, or a widget that holds such widgets or shows an aggregate's values, becomes a refreshData node for each of those
        // aggregates; a widget fed by nothing that needs refreshing (Reactive re-renders bound values by itself) removes the node silently; with no `_targets`,
        // or a name that is not found, the node is removed with a Todo. Every default "next" is made explicit first, so changing a node cannot change the path.
        List<JsonObject> DropRefreshes(List<JsonObject> source, string an)
        {
            var nodes = source.Select(n => (JsonObject)n.DeepClone()).ToList();
            static bool Defaults(JsonObject n) => NodeKind(n) is "assign" or "execute" or "message" or "foreach" or "javascript" or "ajaxrefresh";
            string? Following(int index) => nodes.Skip(index + 1).FirstOrDefault(x => NodeKind(x) != "comment") is { } nx ? S(nx["name"]) : null;
            for (var i = 0; i < nodes.Count; i++)
                if (Defaults(nodes[i]) && nodes[i]["next"] is null && Following(i) is { } follow) nodes[i]["next"] = follow;
            foreach (var r in nodes.Where(n => NodeKind(n) == "ajaxrefresh").ToList())
            {
                var rName = S(r["name"])!;
                var target = S(r["next"]) ?? "End";
                var (aggs, unknown, known) = RefreshTargets(r);
                aggs.RemoveAll(a => nodes.Any(x => NodeKind(x) == "refreshdata" && string.Equals(S(x["dataSource"]), a, StringComparison.OrdinalIgnoreCase)));
                if (!known)
                    Todo($"the action {an} had the Ajax Refresh node {rName}, which was removed because the export cannot read which widgets it refreshed (a Reactive aggregate refetches only when its inputs change); if a table or list no longer updates, add a refreshData node for the aggregate behind it");
                else if (unknown.Count > 0)
                    Todo($"the action {an} had the Ajax Refresh node {rName}, whose target {string.Join(", ", unknown)} could not be matched to a widget of this {kindWord.ToLowerInvariant()} that is safe to read; {(aggs.Count > 0 ? "the others became refreshData nodes, " : "the node was removed, ")}so if something no longer updates, add a refreshData node for the aggregate behind it");
                var at = nodes.IndexOf(r);
                var made = aggs.Select((agg, i) => new JsonObject { ["kind"] = "refreshData", ["name"] = aggs.Count == 1 ? rName : $"{rName}_{agg}", ["dataSource"] = agg }).ToList();
                for (var i = 0; i < made.Count; i++) made[i]["next"] = i + 1 < made.Count ? S(made[i + 1]["name"]) : target;
                var entry = made.Count > 0 ? S(made[0]["name"])! : target;
                foreach (var n in nodes)
                {
                    foreach (var key in new[] { "next", "true", "false", "cycle", "otherwise" }) if (S(n[key]) == rName) n[key] = entry;
                    if (n["cases"] is JsonArray cs) foreach (var cse in Objs(cs)) if (S(cse["next"]) == rName) cse["next"] = entry;
                }
                nodes.RemoveAt(at);
                nodes.InsertRange(at, made);
                if (at == 0 && made.Count == 0 && nodes.FindIndex(n => S(n["name"]) == target) is var t and > 0) { var first = nodes[t]; nodes.RemoveAt(t); nodes.Insert(0, first); }
            }
            return nodes;
        }

        // The screen aggregates an Ajax Refresh node refreshes, from its `_targets` {property: name | [names]}: known is false when there are no targets to
        // read. `unknown` lists the names that cannot be decided: not a widget of this element, or a widget that holds a block instance, a table or list
        // whose source is not readable, or one fed by an aggregate that was not built.
        (List<string> aggs, List<string> unknown, bool known) RefreshTargets(JsonObject r)
        {
            var aggs = new List<string>(); var unknown = new List<string>();
            var names = new List<string>();
            if (r["_targets"] is JsonObject t)
                foreach (var (_, v) in t.Where(kv => !kv.Key.Equals("target", StringComparison.OrdinalIgnoreCase)))   // target is the next node
                    if (v is JsonArray a) names.AddRange(a.Select(x => S(x)).Where(x => !Blank(x))!);
                    else if (S(v) is { Length: > 0 } one) names.Add(one);
            if (names.Count == 0) return (aggs, unknown, false);
            foreach (var nm in names.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!widgetByName.TryGetValue(nm, out var w)) { unknown.Add(nm); continue; }
                var found = new List<string>(); var ok = true;
                void Walk(JsonObject x)
                {
                    var kind = WType(x);
                    // A block of this module may hold data of its own; the list and library blocks hold none (ListBlock, UiLibraryMap).
                    if (kind == "blockinstance" && S(x["sourceBlock"]) is var sb && !(UiLibraryMap.IsLibrary(sb ?? "") || Regex.IsMatch(Leaf(sb ?? ""), "^List_(Navigation|Counter|SortColumn)$")))
                        ok = false;
                    if (kind is "tablerecords" or "listrecords")
                    {
                        var src = Prop(x, "source", "sourceRecordList");
                        var head = src is null ? null : Chains(src).FirstOrDefault()?.Split('.')[0];
                        if (src is null || (head is not null && Regex.IsMatch(src.Trim(), @"^\w+\.List$") && !aggregates.Contains(head))) ok = false;
                    }
                    foreach (var text in (x["props"] as JsonObject ?? []).Concat(x["attrs"] as JsonObject ?? []).Concat(x["args"] as JsonObject ?? []).Select(kv => S(kv.Value)))
                        foreach (var c in Chains(text))
                        {
                            var head = c.Split('.')[0];
                            if (aggregates.Contains(head)) found.Add(aggregates.First(g => g.Equals(head, StringComparison.OrdinalIgnoreCase)));
                            else if (tables.TryGetValue(head, out var tsrc) && aggregates.Contains(tsrc.Split('.')[0])) found.Add(tsrc.Split('.')[0]);
                        }
                    foreach (var child in Children(x)) Walk(child);
                }
                Walk(w);
                if (!ok) { unknown.Add(nm); continue; }
                foreach (var g in found) if (!aggs.Contains(g, StringComparer.OrdinalIgnoreCase)) aggs.Add(g);
            }
            return (aggs, unknown, true);
        }

        static readonly string[] Connectors = ["next", "true", "false", "cycle", "otherwise"];

        // One node of a translatable client flow, in the spec's own shape (keys of that kind only, no `_` facts).
        JsonObject Node(JsonObject n, string an)
        {
            var kind = NodeKind(n);
            var at = $"the action {an}";
            var o = new JsonObject();
            void Copy(params string[] keys) { foreach (var k in keys) if (n[k] is { } v && S(v) is not { Length: 0 }) o[k] = v.DeepClone(); }
            void Expr(string key) { if (S(n[key]) is { } s) o[key] = Rw(s, at); }
            void Args()
            {
                if (n["args"] is JsonObject args && args.Count > 0) o["args"] = RwTree(args, at);
            }
            switch (kind)
            {
                case "assign":
                    o["kind"] = "assign"; Copy("name");
                    var map = new JsonObject();
                    foreach (var (k, v) in n["assign"] as JsonObject ?? [])
                    {
                        if (!serverSide && Regex.IsMatch(k, @"^\s*Site\.\w+\s*$"))   // a site property is set on the server only
                        {
                            Todo($"{at} sets the site property {k.Trim()}, which a screen action cannot do in Reactive; set it in a server action that the action calls");
                            map[k] = Rw(S(v), at);
                            continue;
                        }
                        map[Rw(k, at)] = Rw(S(v), at);
                    }
                    o["assign"] = map; Copy("next");
                    break;
                case "if": o["kind"] = "if"; Copy("name"); Expr("condition"); Copy("true", "false"); break;
                case "switch":
                    o["kind"] = "switch"; Copy("name");
                    var cases = new JsonArray();
                    foreach (var c in Objs(n["cases"])) cases.Add(new JsonObject { ["condition"] = Rw(S(c["condition"]), at), ["next"] = S(c["next"]) });
                    o["cases"] = cases; Copy("otherwise");
                    break;
                case "foreach": o["kind"] = "forEach"; Copy("name"); Expr("recordList"); Copy("cycle", "next"); break;
                case "download":   // Reactive downloads from a client action too (the content still comes from the server: an aggregate or a call before it)
                    o["kind"] = "download"; Copy("name"); Expr("fileContent"); Expr("fileName"); Expr("mimeType"); Copy("saveToDisk"); break;
                case "execute": Execute(n, o, at); break;
                case "destination" when External(n):   // Reactive opens an address with a Destination to the External Site (System) RedirectToURL
                    o["kind"] = "destination"; Copy("name"); o["screen"] = "RedirectToURL";
                    o["args"] = new JsonObject { ["URL"] = Rw(S((n["args"] as JsonObject)?["URL"]) ?? "\"\"", at) };
                    break;
                case "destination": o["kind"] = "destination"; Copy("name"); o["screen"] = Leaf(S(n["screen"])!); Args(); break;
                case "exceptionhandler": o["kind"] = "exceptionHandler"; Copy("name", "exception", "logError", "next"); break;   // client actions have handlers too (and Log Error); abort transaction is server only
                case "raiseexception": o["kind"] = "raiseException"; Copy("name", "exception"); Expr("message"); break;
                case "message": o["kind"] = "message"; Copy("name"); Expr("message"); Copy("type", "next"); if (o["type"] is null) o["type"] = "info"; break;
                case "comment": o["kind"] = "comment"; o["text"] = S(n["text"]) ?? ""; break;   // its name is made up (Comment1) and nothing connects to it
                case "javascript":
                    o["kind"] = "javaScript"; Copy("name", "javaScript", "inputs", "outputs"); Args(); Copy("next");
                    if (Flag(n["_async"]) == true) Todo($"{at} has the JavaScript node {S(n["name"])}, which is asynchronous in the original; the spec has no key for that, so set it in Service Studio");
                    break;
                case "end": o["kind"] = "end"; Copy("name"); break;
                case "refreshdata": o["kind"] = "refreshData"; Copy("name", "dataSource", "next"); Args(); break;
            }
            return o;
        }

        // ---------- stored session variables written in a screen action ----------

        // An Assign of a screen action that writes SessionValues.<X> (the rewrite of Session.<X> for a stored variable) writes a screen local
        // Session<X> instead: it is loaded from SessionValues before the Assign, saved with SetSession_<X> after it, and SessionValues is
        // refreshed, so what the screen shows follows.
        void StoreWrites(JsonObject action)
        {
            if (cx.StoreVariables is not { Count: > 0 } || action["flow"] is not JsonArray flow) return;
            foreach (var n in flow.OfType<JsonObject>().Where(x => S(x["kind"]) == "assign").ToList())
            {
                if (n["assign"] is not JsonObject map) continue;
                var written = map.Select(kv => Regex.Match(kv.Key, @"^SessionValues\.(\w+)")).Where(m => m.Success).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (written.Count == 0) continue;
                var name0 = S(n["name"]) ?? "Assign";
                var after = S(n["next"]) ?? (flow.IndexOf(n) + 1 < flow.Count ? S(((JsonObject)flow[flow.IndexOf(n) + 1]!)["name"]) ?? "End" : "End");
                var fixedMap = new JsonObject();
                string Local(string text) => written.Aggregate(text, (t, x) => Regex.Replace(t, @"(?<![\w.])SessionValues\." + Regex.Escape(x) + @"(?!\w)", "Session" + x));
                foreach (var (k, v) in map) fixedMap[Local(k)] = v is JsonValue jv && jv.GetValueKind() == System.Text.Json.JsonValueKind.String ? Local(jv.ToString()) : v?.DeepClone();
                n["assign"] = fixedMap;
                var load = new JsonObject { ["kind"] = "assign", ["name"] = "Load" + name0, ["assign"] = new JsonObject(written.Select(x => KeyValuePair.Create("Session" + x, (JsonNode?)JsonValue.Create($"{SessionValues}.{x}")))), ["next"] = name0 };
                var chain = new List<JsonObject>();
                foreach (var x in written)
                {
                    extraLocals["Session" + x] = new JsonObject { ["name"] = "Session" + x, ["type"] = cx.StoreVariables[x] };
                    varTypes["Session" + x] = cx.StoreVariables[x];
                    chain.Add(new JsonObject { ["kind"] = "execute", ["name"] = $"Save{x}{name0}", ["action"] = $"SetSession_{x}", ["args"] = new JsonObject { ["SessionKey"] = "Client.SessionKey", ["Value"] = "Session" + x } });
                }
                chain.Add(new JsonObject { ["kind"] = "refreshData", ["name"] = "Refresh" + name0, ["dataSource"] = SessionValues });
                for (var i = 0; i < chain.Count; i++) chain[i]["next"] = i + 1 < chain.Count ? S(chain[i + 1]["name"]) : after;
                n["next"] = S(chain[0]["name"]);
                foreach (var other in flow.OfType<JsonObject>())
                {
                    foreach (var key in Connectors) if (S(other[key]) == name0 && !ReferenceEquals(other, n)) other[key] = "Load" + name0;
                    foreach (var cse in Objs(other["cases"])) if (S(cse["next"]) == name0) cse["next"] = "Load" + name0;
                }
                var at = flow.IndexOf(n);
                flow.Insert(at, load);
                for (var i = 0; i < chain.Count; i++) flow.Insert(at + 2 + i, chain[i]);
            }
        }

        // ---------- consecutive server calls become one server action ----------

        readonly List<JsonObject> serverActions = [];   // the merged server actions, hoisted to the spec's serverActions by the plan (_serverActions)
        static readonly string[] NameKeys = ["kind", "name", "next", "true", "false", "cycle", "otherwise", "action", "dataSource", "event", "screen", "exception", "type"];

        // A Traditional screen action ran its server calls in one request and one transaction; a Reactive client action that calls server actions
        // one after another pays a request for each and commits each on its own. Two or more calls in a row (each reached only from the one before)
        // become one server action, as Service Studio's converter does. A query (aggregate or SQL) cannot run in the browser at all, so it goes into
        // a server action even alone, with the calls next to it. Its inputs are the screen and action variables the nodes read (by name and type),
        // and outputs of calls that ran before (<Node>_<Output>); its outputs are what later nodes read: <Node>_<Output> of a call, <Query>_List
        // (List of the query's one entity or structure: List.Current.<Entity>.X becomes .Current.X) and <Query>_Count. It starts with the screen's
        // access check, because a server action that a screen calls is a public endpoint. A run of calls that reads anything else (a widget, an
        // aggregate of the screen, a client variable) stays as it is. The Assigns and Ifs (and Switches) between the server nodes go in too, as the
        // converter keeps a Traditional action's server logic in one place: the run is a part of the flow with one way in and one way out, and a
        // variable it assigns comes back as the output <Var>Value, which the client action copies into the variable after the call.
        // Returns null, or why a query could not be moved (the caller makes a stub).
        string? Merge(JsonObject action)
        {
            if (action["flow"] is not JsonArray flow) return null;
            var outs = cx.ServerOutputs ?? new Dictionary<string, IReadOnlyDictionary<string, string>>();
            var an = S(action["name"]) ?? "Action";
            var nodes = flow.OfType<JsonObject>().ToList();
            var real = nodes.Where(n => S(n["kind"]) != "comment").ToList();
            string NextOf(JsonObject n) => S(n["next"]) ?? (real.IndexOf(n) + 1 < real.Count ? S(real[real.IndexOf(n) + 1]["name"]) ?? "End" : "End");
            IEnumerable<string> Targets(JsonObject n)
            {
                switch (S(n["kind"]))
                {
                    case "if": yield return S(n["true"]) ?? "End"; yield return S(n["false"]) ?? "End"; break;
                    case "switch": foreach (var c in Objs(n["cases"])) yield return S(c["next"]) ?? "End"; yield return S(n["otherwise"]) ?? "End"; break;
                    case "forEach": yield return S(n["cycle"]) ?? "End"; yield return NextOf(n); break;
                    case "destination" or "raiseException" or "download" or "end": break;
                    default: yield return NextOf(n); break;
                }
            }
            bool IsServer(JsonObject n) => IsQuery(n) || S(n["kind"]) == "execute" && S(n["name"]) is not null && S(n["action"]) is { } a && outs.ContainsKey(a);
            if (!real.Any(IsServer)) return null;
            var preds = new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in real) foreach (var t in Targets(n)) { if (!preds.TryGetValue(t, out var l)) preds[t] = l = []; l.Add(n); }
            var byName = real.Where(n => S(n["name"]) is not null).GroupBy(n => S(n["name"])!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in Objs(action["inputs"]).Concat(Objs(action["outputs"])).Concat(Objs(action["locals"]))) if (S(v["name"]) is { } vn) inputs[vn] = S(v["type"]) ?? "Text";
            var made = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);   // call -> outputs of the server actions made here
            var used = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
            var count = 0;
            string? why = null;
            // An Assign joins when every target is a variable of the action or the screen; an If or a Switch always (its reads are checked like any node's).
            bool IsLogic(JsonObject n) => S(n["kind"]) switch
            {
                "if" or "switch" => true,
                "assign" => n["assign"] is JsonObject m && m.Count > 0 && m.All(kv => AssignRoot(kv.Key) is { } r && (inputs.ContainsKey(r) || varTypes.ContainsKey(r))),
                _ => false,
            };
            HashSet<string> NamesOf(IEnumerable<JsonObject> ns) => ns.Select(x => S(x["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int Exits(List<JsonObject> part) { var names = NamesOf(part); return part.SelectMany(Targets).Where(t => !names.Contains(t)).Distinct(StringComparer.OrdinalIgnoreCase).Count(); }
            foreach (var start in real.ToList())
            {
                if (used.Contains(start) || S(start["name"]) is not { } startName || !(IsServer(start) || S(start["kind"]) is "if" or "switch")) continue;
                if (!IsServer(start) && NodeReads(start, [], NamesOf([start]), real, inputs, outs, made, new RunReads()) is not null) continue;
                // Grow: a node joins when the run reaches it, every node that leads to it is in the run, and the server can read what it reads.
                var run = new List<JsonObject> { start };
                for (var grew = true; grew;)
                {
                    grew = false;
                    foreach (var t in run.SelectMany(Targets).ToList())
                    {
                        if (t == "End" || !byName.TryGetValue(t, out var nn) || run.Contains(nn) || used.Contains(nn) || !(IsServer(nn) || IsLogic(nn))) continue;
                        if (preds.GetValueOrDefault(t)?.All(run.Contains) != true) continue;
                        if (NodeReads(nn, run, NamesOf(run.Append(nn)), real, inputs, outs, made, new RunReads()) is not null) continue;
                        run.Add(nn); grew = true;
                    }
                }
                // The longest part with one way out, without the logic after its last server node.
                while (run.Count > 1 && Exits(run) != 1) run.RemoveAt(run.Count - 1);
                while (run.Count > 1 && !IsServer(run[^1]) && Exits(run[..^1]) == 1) run.RemoveAt(run.Count - 1);
                if (run.Count(IsServer) < 2 && !run.Any(IsQuery)) continue;
                var after = run.SelectMany(Targets).First(t => !NamesOf(run).Contains(t));
                foreach (var n in run) used.Add(n);
                if (MergeRun(an, flow, real, run, inputs, outs, made, NextOf, after, ++count) is { } no) { count--; if (run.Any(IsQuery)) why ??= no; }
            }
            return why;
        }

        static bool IsQuery(JsonObject n) => S(n["kind"]) is "aggregate" or "sql" && S(n["name"]) is not null;

        // The name from -> to in an expression, outside its string literals ("Left: " + Left -> "Left: " + LeftValue) and not after a dot.
        static string RenameOutsideStrings(string text, string from, string to) =>
            string.Concat(Regex.Split(text, "(\"(?:[^\"]|\"\")*\")").Select(part => part.StartsWith('"') ? part
                : Regex.Replace(part, @"(?<![\w.])" + Regex.Escape(from) + @"(?!\w)", to, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)));

        // The variable an assignment target writes: Total, or Order of Order.Total; null for anything else (an indexed list, a call).
        static string? AssignRoot(string target) => Regex.Match(target, @"^\s*(\w+)(?:\.\w+)*\s*$") is { Success: true } m ? m.Groups[1].Value : null;

        // What a merged server action needs for its nodes: its inputs, the argument that fills each one, the client variables among them, and
        // the outputs of calls before the run that it reads (<Node>_<Output>).
        sealed class RunReads
        {
            public readonly SortedDictionary<string, string> Inputs = new(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string> Args = new(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> ClientInputs = new(StringComparer.OrdinalIgnoreCase);
            public readonly List<(string node, string output, string input)> NodeInputs = [];
        }

        // Whether a server action can read what one node reads, given the run's nodes before it (before) and all of its nodes (runNames):
        // null when it can (and what it needs is added to r), else why not.
        string? NodeReads(JsonObject n, IReadOnlyList<JsonObject> before, IReadOnlySet<string> runNames, List<JsonObject> real, Dictionary<string, string> actionVars,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> outs, Dictionary<string, IReadOnlyDictionary<string, string>> made, RunReads r)
        {
            var serverRoots = new[] { "Entities", "Site", "Roles", "Resources", "True", "False" };
            // The output of a call before the run: one of a server action's (known types) or of a server action made here.
            (string Name, string Type)? Earlier(string node, string output)
            {
                IReadOnlyDictionary<string, string>? sig = made.GetValueOrDefault(node);
                if (sig is null && real.FirstOrDefault(x => S(x["kind"]) == "execute" && string.Equals(S(x["name"]), node, StringComparison.OrdinalIgnoreCase)) is { } ex && S(ex["action"]) is { } act) sig = outs.GetValueOrDefault(act);
                return sig?.FirstOrDefault(kv => kv.Key.Equals(output, StringComparison.OrdinalIgnoreCase)) is { Key: { } k, Value: { } t } ? (k, t) : null;
            }
            var own = IsQuery(n) ? QueryNames(n) : null;
            foreach (var text in own is not null ? Texts(n) : Strings(n))
                foreach (var chain in Chains(text))
                {
                    var root = chain.Split('.')[0];
                    if (Regex.IsMatch(text, @"(?<![\w.])" + Regex.Escape(chain) + @"\s*\(")) continue;   // a function call
                    if (serverRoots.Contains(root, StringComparer.OrdinalIgnoreCase) || own?.Contains(root) == true) continue;
                    if (runNames.Contains(root))
                    {
                        if (!before.Any(x => string.Equals(S(x["name"]), root, StringComparison.OrdinalIgnoreCase))) return $"{S(n["name"])} reads {root}, which runs after it";
                        continue;
                    }
                    if (actionVars.TryGetValue(root, out var t) || varTypes.TryGetValue(root, out t)) { r.Inputs[root] = t; r.Args[root] = root; continue; }
                    // A client variable reaches the server action as an input of its name (Client.X -> X).
                    if (root.Equals("Client", StringComparison.OrdinalIgnoreCase) && chain.Split('.') is [_, var cv, ..] && cx.ClientTypes?.TryGetValue(cv, out var ct) == true
                        && !actionVars.ContainsKey(cv) && !varTypes.ContainsKey(cv))
                    { r.Inputs[cv] = ct!; r.Args[cv] = "Client." + cv; r.ClientInputs.Add(cv); continue; }
                    if (root.Equals(ServerValuesName, StringComparison.OrdinalIgnoreCase) && chain.Split('.') is [_, var sv, ..] && serverValues.ContainsKey(sv)) continue;   // read on the server again
                    if (chain.Split('.') is [_, var o, ..] && Earlier(root, o) is { } eo)
                    {
                        var input = $"{root}_{eo.Name}";
                        r.Inputs[input] = eo.Type; r.Args[input] = $"{root}.{eo.Name}";
                        if (!r.NodeInputs.Any(x => x.input.Equals(input, StringComparison.OrdinalIgnoreCase))) r.NodeInputs.Add((root, eo.Name, input));
                        continue;
                    }
                    var what = aggregates.Contains(root) || root.Equals(prepName, StringComparison.OrdinalIgnoreCase) || root.Equals(SessionValues, StringComparison.OrdinalIgnoreCase) ? $"the screen's data {root}"
                        : widgetByName.ContainsKey(root) || forms.ContainsKey(root) || tables.ContainsKey(root) ? $"the widget {root}" : chain;
                    return $"{S(n["name"])} reads {what}, which a server action cannot get as an input";
                }
            return null;
        }

        // One run: returns why not (and changes nothing) when the nodes read something a server action cannot get as an input, or later nodes
        // read something of them an output cannot give.
        string? MergeRun(string an, JsonArray flow, List<JsonObject> real, List<JsonObject> run, Dictionary<string, string> actionVars,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> outs, Dictionary<string, IReadOnlyDictionary<string, string>> made, Func<JsonObject, string> nextOf, string after, int index)
        {
            var runNames = run.Select(n => S(n["name"])!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rr = new RunReads();
            for (var i = 0; i < run.Count; i++)
                if (NodeReads(run[i], run.Take(i).ToList(), runNames, real, actionVars, outs, made, rr) is { } no) return no;
            var (inputs, args, clientInputs, nodeInputs) = (rr.Inputs, rr.Args, rr.ClientInputs, rr.NodeInputs);
            // The variables its Assigns write: each one is an input (a branch may leave it as it was) and comes back as the output <Var>Value.
            var written = new SortedDictionary<string, (string type, string output)>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in run.Where(x => S(x["kind"]) == "assign"))
                foreach (var (k, _) in (JsonObject)n["assign"]!)
                    if (AssignRoot(k) is { } w && !written.ContainsKey(w))
                    {
                        var type = actionVars.TryGetValue(w, out var vt) ? vt : varTypes[w];
                        inputs[w] = type; args[w] = w;
                        written[w] = (type, w + "Value");
                    }
            // What later nodes read of the run: Node.Output of a call, Query.List and Query.Count, each one an output of the server action.
            var outputs = new SortedDictionary<string, (string node, string output, string type)>(StringComparer.OrdinalIgnoreCase);
            var queries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // query -> its record ("" when only Count is read)
            foreach (var n in real.Where(x => !run.Contains(x)))
                foreach (var text in Strings(n))
                    foreach (var chain in Chains(text))
                    {
                        var parts = chain.Split('.');
                        if (parts.Length < 2 || !runNames.Contains(parts[0])) continue;
                        var node = run.First(x => S(x["name"])!.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
                        var nn = S(node["name"])!;
                        if (IsQuery(node))
                        {
                            if (parts[1].Equals("List", StringComparison.OrdinalIgnoreCase))
                            {
                                if (QueryRecord(node) is not { } record) return $"a later node reads {nn}.List, whose records hold several entities or computed values, which a server action output cannot hold";
                                outputs[$"{nn}_List"] = (nn, "List", "List of " + record); queries[nn] = record;
                            }
                            else if (parts[1].Equals("Count", StringComparison.OrdinalIgnoreCase) && S(node["kind"]) == "aggregate")
                            { outputs[$"{nn}_Count"] = (nn, "Count", "Long Integer"); queries.TryAdd(nn, ""); }
                            else return $"a later node reads {chain}, which a server action output does not give";
                            continue;
                        }
                        if (S(node["kind"]) != "execute") continue;   // an Assign or an If has no outputs
                        if (!outs.TryGetValue(S(node["action"])!, out var sig) || sig.FirstOrDefault(kv => kv.Key.Equals(parts[1], StringComparison.OrdinalIgnoreCase)) is not { Key: { } ok, Value: { } type })
                            return $"a later node reads {chain}, an output whose type is not known here";
                        outputs[$"{nn}_{ok}"] = (nn, ok, type);
                    }
            var hasQuery = run.Any(IsQuery);
            var hasLogic = run.Any(x => !IsQuery(x) && S(x["kind"]) != "execute");
            foreach (var w in written.Keys.ToList())
            {
                var o = written[w].output;
                for (var i = 2; inputs.ContainsKey(o) || outputs.ContainsKey(o) || written.Any(x => x.Key != w && x.Value.output.Equals(o, StringComparison.OrdinalIgnoreCase)); i++) o = w + "Value" + i;
                written[w] = (written[w].type, o);
            }
            var serverName = UniqueServer($"{name}_{an}" + (index > 1 ? index.ToString(CultureInfo.InvariantCulture) : ""));
            var callName = an + "OnServer" + (index > 1 ? index.ToString(CultureInfo.InvariantCulture) : "");
            string FreeName(string wanted, IEnumerable<string> taken) { var nm = wanted; for (var i = 2; taken.Contains(nm, StringComparer.OrdinalIgnoreCase); i++) nm = wanted + i; return nm; }
            // The server action: the access check, the written variables taken from the inputs, the nodes (their names and connectors kept; a
            // connector out of the run goes to the outputs), the outputs.
            var exit = outputs.Count > 0 ? "SetOutputs" : "End";
            string Map(string? t) => t is not null && runNames.Contains(t) ? t : exit;
            var initName = written.Count > 0 ? FreeName("TakeInputs", runNames) : null;
            var body = new JsonArray();
            foreach (var check in AccessCheck(initName ?? S(run[0]["name"])!)) body.Add(check);
            if (initName is not null)
                body.Add(new JsonObject { ["kind"] = "assign", ["name"] = initName, ["assign"] = new JsonObject(written.Select(kv => KeyValuePair.Create(kv.Value.output, (JsonNode?)JsonValue.Create(kv.Key)))), ["next"] = S(run[0]["name"]) });
            for (var i = 0; i < run.Count; i++)
            {
                var c = (JsonObject)run[i].DeepClone();
                if (written.Count > 0)
                {
                    // In the server action a written variable is its output (an input cannot be assigned); the names of a call's parameters stay.
                    var argKeys = (c["args"] as JsonObject)?.Select(kv => kv.Key).ToList();
                    foreach (var (w, (_, o)) in written) ReplaceText(c, text => RenameOutsideStrings(text, w, o));
                    if (argKeys is not null && c["args"] is JsonObject na) c["args"] = new JsonObject(na.Select((kv, j) => KeyValuePair.Create(argKeys[j], kv.Value?.DeepClone())));
                }
                foreach (var cv in clientInputs) ReplaceClient(c, cv);
                foreach (var (node, output, input) in nodeInputs)
                    ReplaceText(c, text => Regex.Replace(text, @"(?<![\w.])" + Regex.Escape(node) + @"\." + Regex.Escape(output) + @"(?!\w)", input, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
                ReplaceServerValues(c);
                switch (S(c["kind"]))
                {
                    case "if": c["true"] = Map(S(run[i]["true"]) ?? "End"); c["false"] = Map(S(run[i]["false"]) ?? "End"); break;
                    case "switch":
                        foreach (var cse in Objs(c["cases"])) cse["next"] = Map(S(cse["next"]) ?? "End");
                        c["otherwise"] = Map(S(run[i]["otherwise"]) ?? "End"); break;
                    default: c["next"] = Map(nextOf(run[i])); break;
                }
                body.Add(c);
            }
            if (outputs.Count > 0)
                body.Add(new JsonObject { ["kind"] = "assign", ["name"] = "SetOutputs", ["assign"] = new JsonObject(outputs.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create($"{kv.Value.node}.{kv.Value.output}")))), ["next"] = "End" });
            var what = (hasQuery ? "queries and server calls" : "server calls") + (hasLogic ? " and the logic between them" : "");
            var sa = new JsonObject { ["name"] = serverName, ["description"] = $"The {what} of the screen action {an} of {name}, in one request (oml migrate)." };
            if (inputs.Count > 0) sa["inputs"] = new JsonArray(inputs.Select(kv => (JsonNode?)new JsonObject { ["name"] = kv.Key, ["type"] = kv.Value, ["mandatory"] = false }).ToArray());
            var allOutputs = outputs.Select(kv => (kv.Key, kv.Value.type)).Concat(written.Values.Select(v => (Key: v.output, v.type))).ToList();
            if (allOutputs.Count > 0) sa["outputs"] = new JsonArray(allOutputs.Select(o => (JsonNode?)new JsonObject { ["name"] = o.Key, ["type"] = o.type }).ToArray());
            sa["flow"] = body;
            serverActions.Add(sa);
            made[callName] = allOutputs.ToDictionary(o => o.Key, o => o.type, StringComparer.OrdinalIgnoreCase);
            // The client action: one call where the run was (then the written variables copied back); connectors to the run's first node and
            // reads of its outputs follow.
            var call = new JsonObject { ["kind"] = "execute", ["name"] = callName, ["action"] = serverName };
            if (inputs.Count > 0) call["args"] = new JsonObject(inputs.Keys.Select(k => KeyValuePair.Create(k, (JsonNode?)JsonValue.Create(args[k]))));
            JsonObject? back = null;
            if (written.Count > 0)
            {
                var backName = FreeName(callName + "Values", flow.OfType<JsonObject>().Where(x => !run.Contains(x)).Select(x => S(x["name"]) ?? "").Append(callName));
                back = new JsonObject { ["kind"] = "assign", ["name"] = backName, ["assign"] = new JsonObject(written.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create($"{callName}.{kv.Value.output}")))), ["next"] = after };
                call["next"] = backName;
            }
            else call["next"] = after;
            var at = flow.IndexOf(run[0]);
            foreach (var n in run) flow.Remove(n);
            flow.Insert(at, call);
            if (back is not null) flow.Insert(at + 1, back);
            var startName = S(run[0]["name"])!;
            var callReads = outputs.Values.Where(o => !queries.ContainsKey(o.node)).Select(o => (o.node, o.output)).ToList();
            foreach (var n in flow.OfType<JsonObject>().Where(x => !ReferenceEquals(x, call) && !ReferenceEquals(x, back)))
            {
                foreach (var key in Connectors) if (S(n[key]) is { } t && t.Equals(startName, StringComparison.OrdinalIgnoreCase)) n[key] = callName;
                foreach (var cse in Objs(n["cases"])) if (S(cse["next"]) is { } t2 && t2.Equals(startName, StringComparison.OrdinalIgnoreCase)) cse["next"] = callName;
                if (queries.Count > 0) ReplaceQueryReads(n, queries, callName);
                if (callReads.Count > 0) ReplaceReads(n, callReads, callName);
            }
            return null;
        }

        // Query.List (and Query.List.Current.<Record>) -> Call.Query_List (.Current), Query.Count -> Call.Query_Count, in every expression of a node.
        static void ReplaceQueryReads(JsonObject n, Dictionary<string, string> queries, string call) =>
            ReplaceText(n, text =>
            {
                foreach (var (q, record) in queries)
                {
                    var cur = record.Length > 0 ? @"(?<cur>\.Current\." + Regex.Escape(Leaf(record)) + @"(?!\w))?" : "";
                    text = Regex.Replace(text, @"(?<![\w.])" + Regex.Escape(q) + @"\.(?:List" + cur + @"|(?<count>Count))(?!\w)",
                        m => m.Groups["count"].Success ? $"{call}.{q}_Count" : $"{call}.{q}_List" + (m.Groups["cur"].Success ? ".Current" : ""), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                }
                return text;
            });

        // The access check at the start of a merged server action: no signed-in user raises NotRegisteredException; a user without one of the
        // screen's roles raises the user exception AccessDenied, which the plan adds to the new module (a Raise Exception node cannot raise
        // SecurityException, and a spec cannot name a role's Not<Role> exception). An anonymous screen has none; a block does not know its screens' roles, so it says so.
        List<JsonObject> AccessCheck(string firstNode)
        {
            var checks = new List<JsonObject>();
            if (block) { Todo($"a merged server action of this block has no access check: add the roles of the screens that use the block"); return checks; }
            var access = el["access"] as JsonObject;
            if (access is null || Flag(access["anonymous"]) == true) return checks;
            var roles = (access["roles"] as JsonArray ?? []).Select(r => S(r)).Where(r => !Blank(r)).Select(r => Leaf(r!)).ToList();
            checks.Add(new JsonObject { ["kind"] = "if", ["name"] = "SignedIn", ["condition"] = "GetUserId() <> NullIdentifier()", ["true"] = roles.Count > 0 ? "HasRole" : firstNode, ["false"] = "NotSignedIn" });
            checks.Add(new JsonObject { ["kind"] = "raiseException", ["name"] = "NotSignedIn", ["exception"] = "NotRegisteredException", ["message"] = "\"Sign in first.\"" });
            if (roles.Count > 0)
            {
                checks.Add(new JsonObject { ["kind"] = "if", ["name"] = "HasRole", ["condition"] = string.Join(" or ", roles.Select(r => $"Check{r}Role()")), ["true"] = firstNode, ["false"] = "NoRole" });
                checks.Add(new JsonObject { ["kind"] = "raiseException", ["name"] = "NoRole", ["exception"] = AccessDenied, ["message"] = "\"You cannot do this.\"" });
            }
            return checks;
        }

        string UniqueServer(string wanted)
        {
            var nm = wanted; var i = 2;
            while (cx.ServerOutputs?.ContainsKey(nm) == true || serverActions.Any(s => string.Equals(S(s["name"]), nm, StringComparison.OrdinalIgnoreCase))) nm = wanted + i++;
            return nm;
        }

        // Every expression text of a spec node (names, connectors and kinds are not expressions).
        static IEnumerable<string> Strings(JsonNode? n, string? key = null)
        {
            switch (n)
            {
                case JsonObject o: foreach (var (k, v) in o) { if (key is null && NameKeys.Contains(k)) continue; foreach (var s in Strings(v, k)) yield return s; } break;
                case JsonArray a: foreach (var x in a) foreach (var s in Strings(x, key)) yield return s; break;
                case JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String: yield return v.ToString(); break;
            }
        }

        // Client.X -> X in every expression of a node (a merged server action gets the client variable as the input X).
        static void ReplaceClient(JsonObject n, string variable) =>
            ReplaceText(n, text => Regex.Replace(text, @"(?<![\w.])Client\." + Regex.Escape(variable) + @"(?!\w)", variable));

        // In a merged server action, ServerValues.X is read on the server again (Site.X, CheckXRole()).
        void ReplaceServerValues(JsonObject n) =>
            ReplaceText(n, text => Regex.Replace(text, @"(?<![\w.])" + ServerValuesName + @"\.(\w+)(?!\w)", m => serverValues.TryGetValue(m.Groups[1].Value, out var sv) ? sv.Expr : m.Value));

        // Every expression string of a node (names kept), the keys and strings of its maps (assign targets and values, arguments), and its lists.
        static void ReplaceText(JsonObject n, Func<string, string> Fix)
        {
            foreach (var (k, v) in n.ToList())
            {
                if (NameKeys.Contains(k)) continue;
                if (v is JsonValue jv && jv.GetValueKind() == System.Text.Json.JsonValueKind.String) n[k] = Fix(jv.ToString());
                else if (v is JsonObject jo)
                {
                    var copy = new JsonObject();
                    foreach (var (k2, v2) in jo) copy[Fix(k2)] = v2 is JsonValue sv && sv.GetValueKind() == System.Text.Json.JsonValueKind.String ? Fix(sv.ToString()) : v2?.DeepClone();
                    n[k] = copy;
                }
                else if (v is JsonArray ja)   // a query's filters, sorts, joins and parameters
                    for (var i = 0; i < ja.Count; i++)
                        if (ja[i] is JsonValue av && av.GetValueKind() == System.Text.Json.JsonValueKind.String) ja[i] = Fix(av.ToString());
                        else if (ja[i] is JsonObject ao) ReplaceText(ao, Fix);
            }
        }

        // Node.Output -> Call.Node_Output in every expression of a node (keys of an assign map are expressions too).
        static void ReplaceReads(JsonObject n, List<(string node, string output)> reads, string call)
        {
            string Fix(string text)
            {
                foreach (var (node, output) in reads)
                    text = Regex.Replace(text, @"(?<![\w.])" + Regex.Escape(node) + @"\." + Regex.Escape(output) + @"(?!\w)", $"{call}.{node}_{output}");
                return text;
            }
            foreach (var (k, v) in n.ToList())
            {
                if (NameKeys.Contains(k)) continue;
                if (v is JsonValue jv && jv.GetValueKind() == System.Text.Json.JsonValueKind.String) n[k] = Fix(jv.ToString());
                else if (v is JsonObject jo)
                {
                    var copy = new JsonObject();
                    foreach (var (k2, v2) in jo) copy[Fix(k2)] = v2 is JsonValue sv && sv.GetValueKind() == System.Text.Json.JsonValueKind.String ? Fix(sv.ToString()) : v2?.DeepClone();
                    n[k] = copy;
                }
            }
        }

        static readonly Regex EntityAction = new(@"^(CreateOrUpdate|Create|Update|Delete)([A-Za-z][A-Za-z0-9_]*)$", RegexOptions.CultureInvariant);

        // System actions of a Traditional request that mean nothing in a client action, and what to do instead.
        static readonly Dictionary<string, string> PageOnly = new(StringComparer.OrdinalIgnoreCase)
        {
            ["RunJavaScript"] = "use a JavaScript node with the same code",
            ["AddJavaScriptTag"] = "add the script to the module's Scripts and require it on the screen",
            ["AddStyleSheetTag"] = "move the style sheet to the screen's or the theme's style sheet",
            ["AddMetaTag"] = "set meta tags in the layout or with a JavaScript node",
            ["AddFavicon"] = "the module's icon is the favicon in Reactive; remove the call",
            ["AddPostProcessingFilter"] = "there is no rendered HTML to filter; remove the call",
            ["CommitTransaction"] = "each server call commits on its own in Reactive; remove the call, or commit inside the server action that does the work",
            ["AbortTransaction"] = "abort inside the server action that does the work, or raise an exception there",
        };

        void Execute(JsonObject n, JsonObject o, string at)
        {
            var action = S(n["action"]) ?? S(n["_ref"]) ?? "";
            var nodeName = S(n["name"]);
            var leaf = Leaf(action);
            if (block && IsNotify(n))   // the block's Notify event (Go adds it): the parent's handler gets the message as the input Message
            {
                o["kind"] = "triggerEvent";
                if (nodeName is not null) o["name"] = nodeName;
                o["event"] = "Notify";
                if ((n["args"] as JsonObject)?.FirstOrDefault().Value is { } msg && S(msg) is { Length: > 0 } mt) o["args"] = new JsonObject { ["Message"] = Rw(mt, at) };
                if (S(n["next"]) is { } tn) o["next"] = tn;
                notifies = true;
                return;
            }
            if (leaf.Equals("Feedback_Message", StringComparison.OrdinalIgnoreCase))
            {
                var args = n["args"] as JsonObject;
                string? Arg(string key) => args?.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value is { } v ? S(v) : null;
                var typeArg = Arg("Type") ?? Arg("MessageType");   // the RichWidgets action names its inputs MessageText and MessageType
                var type = MessageType(typeArg);
                o["kind"] = "message";
                if (nodeName is not null) o["name"] = nodeName;
                o["message"] = Rw(Arg("Message") ?? Arg("MessageText") ?? "\"\"", at);
                o["type"] = type ?? "info";
                if (type is null && typeArg is { } raw) Todo($"{at} shows a message whose type {raw} is not Info, Success, Warning or Error, so it was built as info; set the type");
                if (S(n["next"]) is { } nx) o["next"] = nx;
                return;
            }
            // A Traditional UI library action with an OutSystems UI client action (by the map), called directly or through a local copy of RichWidgets.
            if ((UiLibraryMap.IsLibrary(action) || !action.Contains('.')) && UiLibraryMap.Action(action.Contains('.') ? action : "RichWidgets." + leaf) is { ReactiveKind: "clientAction", Reactive: { Length: > 0 } ra } row)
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
                    else Todo($"{at} calls Input_FocusFirstInvalid, now {ra}: set its WidgetId to the Id of the form or container to search");
                }
                if (mapped.Count > 0) o["args"] = mapped;
                if (S(n["next"]) is { } ln) o["next"] = ln;
                return;
            }
            if (leaf.Equals("List_Navigation_ResetStartIndex", StringComparison.OrdinalIgnoreCase)
                && (n["args"] as JsonObject)?.Select(kv => Regex.Match(S(kv.Value) ?? "", @"^\s*(\w+)\.Id\s*$")).FirstOrDefault(x => x.Success && paging.ContainsKey(x.Groups[1].Value)) is { } rt)
            {
                o["kind"] = "assign";
                if (nodeName is not null) o["name"] = nodeName;
                o["assign"] = new JsonObject { [paging[rt.Groups[1].Value].Start] = "0" };
                if (S(n["next"]) is { } rn) o["next"] = rn;
                return;
            }
            o["kind"] = "execute";
            if (nodeName is not null) o["name"] = nodeName;
            var argKeys = (n["args"] as JsonObject)?.Select(kv => kv.Key).ToList() ?? [];
            var wrapper = cx.Wrappers.FirstOrDefault(kv => kv.Key.Equals(action, StringComparison.OrdinalIgnoreCase));
            var m = EntityAction.Match(action);
            var isEntity = wrapper.Key is not null
                || (m.Success && !action.Contains('.') && argKeys.Count == 1 && (m.Groups[1].Value == "Delete" ? argKeys[0] == "Id" : argKeys[0] == "Source"));
            if (isEntity)
            {
                var entityName = wrapper.Key ?? action;
                if (!entityActions.Contains(entityName, StringComparer.OrdinalIgnoreCase)) entityActions.Add(entityName);
                if (wrapper.Key is not null) o["action"] = $"{cx.OldModule}.{wrapper.Value}";
                else
                {
                    o["action"] = action;
                    Todo($"{at} calls the entity action {action}, which a Reactive module does not have and for which no wrapper is known; add the wrapper {m.Groups[2].Value}_{m.Groups[1].Value} to the old module and call it as {cx.OldModule}.{m.Groups[2].Value}_{m.Groups[1].Value}");
                }
                o["name"] = nodeName ?? action;
            }
            else
            {
                o["action"] = action;
                // Calls that would be built but do nothing, or nothing right, from a client action: said here rather than left to a person to find.
                if (UiLibraryMap.IsLibrary(action))
                    Todo($"{at} calls {action} of a Traditional UI library, which the new module does not reference" + (UiLibraryMap.Action(action) is { } lib
                        ? (lib.Reactive is { Length: > 0 } r ? $"; the map gives {r} ({lib.ReactiveKind}): {lib.Notes}" : $"; {lib.Notes}") : "; replace or remove the call"));
                else if (!InData && PageOnly.TryGetValue(leaf, out var instead) && (!action.Contains('.') || action.StartsWith("(System).", StringComparison.OrdinalIgnoreCase) || action.StartsWith("System.", StringComparison.OrdinalIgnoreCase)))
                    Todo($"{at} calls {leaf}, which works on the page a Traditional server request renders; a Reactive screen action runs in the browser: {instead}");
            }
            if (n["args"] is JsonObject args2 && args2.Count > 0) o["args"] = RwTree(args2, at);
            if (cx.SessionInputs?.GetValueOrDefault(action) is { Count: > 0 } carried)   // the client variable that used to be a session variable
            {
                if (InData) daProblem ??= $"{at} calls {action}, which takes a client variable that a data action cannot read";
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

        // ---------- widgets ----------

        // WIDGET FACTS AND THE SPEC: for every fact of a widget that the translator reads, the spec key that carries it, or null when the spec has none
        // (then a Todo says what to set by hand). The widget code asks Carry, so turning a fact on is one line here: put the key's name in the table.
        // A widget key is the model property name with its first letter lowered, set through the generic path (Core's finding). Null stays a Todo with a hint.
        // radioGroup would be a widget type (the key's value is the type of the widget that replaces a Radio Button), imageSize is the attributes map
        // (width and height are written inside it), the others are property keys.
        internal static readonly Dictionary<string, string?> SpecKeys = new(StringComparer.Ordinal)
        {
            ["confirm"] = "confirmationMessage", // Button, Link: the confirmation text (expression)
            ["linkUrl"] = null,             // Link: an external address
            ["icon"] = "icon",                // Icon: the icon name (plain text)
            ["radioGroup"] = "RadioGroup",  // Radio Button: a Radio Group widget (Ws groups the buttons of a variable)
            ["moreInputTypes"] = "inputType",  // Input: types other than Password, Email, Number (Phone Number, ...), passed through as typed
            ["prompt"] = "prompt",          // Input: the prompt (placeholder) text
            ["maxLength"] = "maxLength",    // Input, Text Area: the maximum length
            ["validationMessage"] = null,   // Input: the validation message
            ["isDefault"] = "isDefault",      // Button: the default button of the form (true/false)
            ["imageUrl"] = null,            // Image: an address as its source
            ["imageSize"] = "attributes",   // Image: its width and height, as attributes.width / attributes.height
            ["tableSort"] = null,           // Table Records: sorting by a column
            ["tablePaging"] = null,         // Table Records: lines per page
            ["dropdownEmpty"] = "emptyValue",  // Dropdown: the text of the empty entry (a special list with values has no key)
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
            foreach (var key in new[] { "children", "true", "false", "header", "row" }) foreach (var c in Objs(w[key])) yield return c;
            if (w["placeholders"] is JsonObject ph) foreach (var (_, list) in ph) foreach (var c in Objs(list)) yield return c;
        }

        // Before anything is translated: names that rewrites and refreshes need (forms, tables and lists, every widget by name).
        void Collect(JsonNode? list)
        {
            foreach (var w in Objs(list))
            {
                var wn = S(w["name"]);
                var kind = WType(w);
                if (!Blank(wn))
                {
                    widgetByName[wn!] = w;
                    // A form on the whole record of a Preparation aggregate binds to it, as Reactive scaffolding does (no local); others get a local.
                    if (kind is "form" or "editrecord" or "showrecord")
                        forms[wn!] = Prop(w, "source", "sourceRecord")?.Trim() is { } fs && Regex.Match(fs, @"^(\w+)\.List\.Current$") is { Success: true } fm && PrepAggregate(fm.Groups[1].Value) ? fs : wn + "Record";
                    if (kind is "tablerecords" or "listrecords" && Prop(w, "source", "sourceRecordList") is { } src && Regex.IsMatch(src, @"^\w+\.List$")) tables[wn!] = src;
                }
                foreach (var c in Children(w)) Collect(new JsonArray(c.DeepClone()));
            }
        }

        // A property of the widget as text (the first of the names with a value, case-insensitive).
        static string? Prop(JsonObject w, params string[] names) => Prop(w, null, names);

        static string? Prop(JsonObject w, HashSet<string>? used, params string[] names)
        {
            if (w["props"] is not JsonObject p) return null;
            foreach (var nm in names) foreach (var kv in p) if (kv.Key.Equals(nm, StringComparison.OrdinalIgnoreCase)) used?.Add(kv.Key.ToLowerInvariant());
            foreach (var nm in names) foreach (var kv in p) if (kv.Key.Equals(nm, StringComparison.OrdinalIgnoreCase) && S(kv.Value) is { } s && !Blank(s)) return s;
            return null;
        }

        string Label(JsonObject w)
        {
            var kind = S(w["type"]) ?? S(w["kind"]) ?? "widget";
            return !Blank(S(w["name"])) ? $"the widget {S(w["name"])} ({kind})" : S(w["path"]) is { Length: > 0 } p ? $"the {kind} widget at {p}" : $"a {kind} widget";
        }

        // Properties that were read but have no key in the spec: one Todo per widget.
        void Unhandled(JsonObject w, HashSet<string> used)
        {
            if (w["props"] is not JsonObject p) return;
            var left = p.Where(kv => !used.Contains(kv.Key.ToLowerInvariant()) && !Blank(S(kv.Value))).Select(kv => kv.Key).ToList();
            if (left.Count > 0) Todo($"{Label(w)} has the properties {string.Join(", ", left)}, which were not carried over because the spec has no key for them");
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
                if (k.Equals("id", StringComparison.OrdinalIgnoreCase)) { Todo($"{at} has an HTML attribute id, which Reactive refuses (the platform sets it); use the widget name in expressions instead"); continue; }
                if (S(v) is { } s) attrs[k] = Rw(s, at);
            }
            if (Prop(w, used, "inlineStyle") is { } inline) attrs["style"] = StyleText(inline);
            var css = new List<string>();
            if (Prop(w, used, "width") is { } wd && Css("width", wd) is { } cw) css.Add(cw);
            if (Prop(w, used, "height") is { } ht && Css("height", ht) is { } ch) css.Add(ch);
            if (Prop(w, used, "verticalAlignment") is { } va && Norm(va) is "top" or "middle" or "bottom") css.Add("vertical-align: " + Norm(va));
            if (Prop(w, used, "marginLeft") is { } ml && Regex.IsMatch(ml.Trim(), @"^[1-9]\d*(px|%)?$")) css.Add("margin-left: " + (Regex.IsMatch(ml.Trim(), @"^\d+$") ? ml.Trim() + "px" : ml.Trim()));
            if (css.Count > 0)
            {
                var add = string.Join("; ", css);
                attrs["style"] = S(attrs["style"]) is not { } had ? Quote(add)
                    : Literal(had) is { } lit ? Quote(lit.TrimEnd().TrimEnd(';') + "; " + add) : had + " + " + Quote("; " + add);
            }
            if (Prop(w, used, "align") is { } al && Norm(al) is "left" or "center" or "right" or "justify") AddClass(o, "text-align-" + Norm(al));
            if (Prop(w, used, "title") is { } ti) attrs["title"] = Rw(ti, at);
            Quiet(w, used);
            if (attrs.Count > 0) o["attributes"] = attrs;
            return o;
        }

        // Style Classes and the inline style of a Traditional widget are plain text; in Reactive both are expressions: "btn btn-primary" in quotes.
        // A value that is a string literal already is kept.
        static string StyleText(string value) => Literal(value.Trim()) is not null ? value.Trim() : Quote(value.Trim());

        // A Traditional width or height as CSS: 40char is 40ch, a number is pixels, px and % stay. (fill parent) and empty are the Reactive default.
        static string? Css(string prop, string value)
        {
            var v = value.Trim();
            if (Regex.Match(v, @"^(\d+)\s*char$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) is { Success: true } m) return prop == "width" ? $"{prop}: {m.Groups[1].Value}ch" : null;
            if (Regex.IsMatch(v, @"^\d+(\.\d+)?(px|%)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return prop == "height" && v.EndsWith('%') ? null : $"{prop}: {v}";
            if (prop == "width" && Regex.IsMatch(v, @"^\d+$")) return $"{prop}: {v}px";
            return null;   // (fill parent), Null, an Input height in lines: nothing to carry
        }

        // A class added to the widget's Style Classes, whether that is a literal or an expression.
        static void AddClass(JsonObject o, string cls)
        {
            var had = S(o["style"]);
            o["style"] = had is null ? Quote(cls) : Literal(had) is { } lit ? Quote((lit + " " + cls).Trim()) : had + " + " + Quote(" " + cls);
        }

        // Properties with no Reactive meaning: design-time text, Ajax and validation-parent settings, Edit Record and table layout, values that are the default.
        static readonly string[] Dropped = ["example", "isAjaxRefreshed", "validationParent", "cellSpacing", "displayColumns", "lineSeparator", "effectiveCaptionWidth", "effectiveValueWidth", "masterEntity",
            "description", "marginLeft", "isEditable", "labelsPosition"];   // a widget description is a design note; Adaptive and 0 margins are the default
        static readonly string[] DefaultStyles = ["evenLineStyle=TableRecords_EvenLine", "oddLineStyle=TableRecords_OddLine", "headerStyle=TableRecords_Header",
            "labelStyle=EditRecord_Label", "labelStyle=EditRecord_Caption", "valueStyle=EditRecord_Value", "labelStyle=ShowRecord_Label", "valueStyle=ShowRecord_Value"];
        void Quiet(JsonObject w, HashSet<string> used)
        {
            if (w["props"] is not JsonObject p) return;
            foreach (var (k, v) in p)
            {
                var val = S(v)?.Trim() ?? "";
                if (Dropped.Contains(k, StringComparer.OrdinalIgnoreCase)
                    || k.Equals("align", StringComparison.OrdinalIgnoreCase) || k.Equals("verticalAlignment", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("width", StringComparison.OrdinalIgnoreCase) || k.Equals("height", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("display", StringComparison.OrdinalIgnoreCase) && IsTrue(val)
                    || k.Equals("textLines", StringComparison.OrdinalIgnoreCase) && val == "1"
                    || k.Equals("startIndex", StringComparison.OrdinalIgnoreCase) && val == "0"
                    || k.Equals("lineCount", StringComparison.OrdinalIgnoreCase) && WType(w) == "listrecords"
                    || k.Equals("type", StringComparison.OrdinalIgnoreCase) && WType(w) == "image"
                    // the record type of a list or form (the source decides it in Reactive), and the default Traditional styles of tables and records
                    || k.Equals("type", StringComparison.OrdinalIgnoreCase) && val.StartsWith("List of ", StringComparison.Ordinal)
                    || k.Equals("recordDefinition", StringComparison.OrdinalIgnoreCase)
                    || DefaultStyles.Contains(k + "=" + val.Trim('"'), StringComparer.OrdinalIgnoreCase)
                    // an input's Null Value that is the type's own null: Reactive shows an empty input for it
                    || k.Equals("nullValue", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(val, @"^(Null\w*\(\)|#1900-01-01( 00:00:00)?#|#00:00:00#|0|""""|)$"))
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
                return new JsonObject { ["type"] = "Container", ["visible"] = Rw(v, Label(w)), ["children"] = new JsonArray(o) };
            return o;
        }

        JsonObject TodoBox(JsonObject w, string what, bool withChildren = true)
        {
            Todo($"{Label(w)} {what}");
            var children = new JsonArray(new JsonObject { ["type"] = "Text", ["text"] = $"TODO migrate: {Label(w)} {what}" });
            if (withChildren) Many(Children(w), children);
            var o = new JsonObject { ["type"] = "Container" };
            if (!Blank(S(w["name"]))) o["name"] = S(w["name"]);
            o["children"] = children;
            return o;
        }

        // A widget label (a Text or an Expression) from an expression text.
        static JsonObject LabelWidget(string expr, Func<string, string> rewrite) =>
            Literal(expr) is { } lit ? new JsonObject { ["type"] = "Text", ["text"] = lit } : new JsonObject { ["type"] = "Expression", ["value"] = rewrite(expr) };

        JsonArray Ws(JsonNode? widgets) { var a = new JsonArray(); Many(Objs(widgets), a); return a; }

        // Sibling widgets, in order, into a list.
        void Many(IEnumerable<JsonObject> widgets, JsonArray a)
        {
            var list = widgets.ToList();
            for (var i = 0; i < list.Count; i++)
            {
                // Traditional Radio Buttons are loose widgets that share a variable; Reactive puts them in a Radio Group that holds it. The group
                // takes the siblings from the first Radio Button of a variable to its last one, so the labels between them stay in place.
                if (WType(list[i]) == "radiobutton" && SpecKeys["radioGroup"] is { } groupType && !inRadioGroup && Prop(list[i], "variable") is { Length: > 0 } variable)
                {
                    var last = list.FindLastIndex(x => WType(x) == "radiobutton" && string.Equals(Prop(x, "variable")?.Trim(), variable.Trim(), StringComparison.OrdinalIgnoreCase));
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
            // A Radio Group holds Radio Buttons only: the widgets after a button (its label, in Traditional) become the button's content.
            var kids = new JsonArray();
            JsonArray? label = null;
            inRadioGroup = true;
            foreach (var m in members)
            {
                if (WType(m) == "radiobutton")
                {
                    if (!group.ContainsKey("onChange") && Prop(m, "onChange") is not null && ActionRef(m, [], "its On Change", "onChange") is { } change) group["onChange"] = change;
                    One(m, kids);
                    if (kids[^1] is JsonObject button && S(button["type"]) == "RadioButton") { label = new JsonArray(); button["children"] = label; }
                    continue;
                }
                One(m, label ?? kids);
            }
            foreach (var b in kids.OfType<JsonObject>()) if (b["children"] is JsonArray { Count: 0 }) b.Remove("children");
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
                case "expression":
                    o = New("Expression", w, used);
                    o["value"] = Rw(Prop(w, used, "value") ?? "\"\"", Label(w));
                    if (Prop(w, used, "escapeContent", "escape") is { } esc && (esc.Trim().Equals("No", StringComparison.OrdinalIgnoreCase) || esc.Trim().Equals("False", StringComparison.OrdinalIgnoreCase)))
                        Todo($"{Label(w)} has escaping turned off, so it shows unescaped content (an XSS risk) and was built as an ordinary Expression; sanitize the content or build an unescaped expression block by hand");
                    o = Wrapped(w, used, o);
                    break;
                case "text":
                    o = New("Text", w, used); o["text"] = Prop(w, used, "text", "value") ?? ""; o = Wrapped(w, used, o);
                    break;
                case "label":
                    o = New("Label", w, used);
                    o["children"] = new JsonArray(Prop(w, used, "text") is { } lt ? new JsonObject { ["type"] = "Text", ["text"] = lt } : LabelWidget(Prop(w, used, "value", "label") ?? "\"\"", x => Rw(x, Label(w))));
                    if (Prop(w, used, "targetWidget") is { } target)
                    {
                        if (widgetByName.ContainsKey(target)) o["targetWidget"] = target;
                        else Todo($"{Label(w)} describes the input {target}, which is not a widget of this {kindWord.ToLowerInvariant()}; set its targetWidget");
                    }
                    break;
                case "input":
                case "textarea":   // an Input of more than one line is a Text Area in Reactive
                    var multi = Prop(w, used, "textLines") is { } tl && int.TryParse(tl.Trim(), CultureInfo.InvariantCulture, out var lines) && lines > 1;
                    o = Input(w, used, kind == "textarea" || multi); break;
                case "inputpassword":   // a Password Input of Traditional Web is an Input of type Password
                    o = Input(w, used, false); o["inputType"] = "Password"; used.Add("passwordtype"); break;
                case "customplaceholder":
                case "placeholdercontent":   // the content area of a Form or a block instance: its widgets move up
                    Many(Objs(w["children"]), into);
                    return;
                case "button": case "link": o = Click(w, used, kind == "button"); break;
                case "if": o = If(w, used); break;
                case "image":
                    o = New("Image", w, used);
                    if (Prop(w, used, "image", "resource", "imageName") is { } image)
                    {
                        o["image"] = image;
                        if (image.Contains('.')) Todo($"{Label(w)} shows the image {image} of another module, which the new module must reference or have");
                        else images.Add(image);   // the plan copies it into the new module (3-new-module.json)
                    }
                    if (Prop(w, used, "url") is { } url) Carry(o, "imageUrl", Rw(url, Label(w)), $"{Label(w)} shows the image at {url}, which the spec cannot set; set the source in Service Studio");
                    var sizes = new JsonObject();
                    foreach (var dim in new[] { "width", "height" }) if (Prop(w, used, dim) is { } dv) sizes[dim] = dv;
                    if (sizes.Count > 0)
                    {
                        if (Run.SpecKeys["imageSize"] is { } sizeKey) { var map = o[sizeKey] as JsonObject ?? new JsonObject(); o[sizeKey] = map; foreach (var (dk, dv2) in sizes) map[dk] = Rw(S(dv2), Label(w)); }
                        else Todo($"{Label(w)} has the size {string.Join(", ", sizes.Select(kv => kv.Key + " " + kv.Value))}, which the spec cannot set; set it in Service Studio");
                    }
                    if (Prop(w, used, "alt", "altText", "alternativeText") is { } alt) o["attributes"] = new JsonObject { ["alt"] = Rw(alt, Label(w)) };
                    Visible(w, used, o);
                    break;
                case "icon":
                    o = New("Icon", w, used); Visible(w, used, o);
                    if (Prop(w, used, "icon") is { } icon) Carry(o, "icon", icon, $"{Label(w)} shows the icon {icon}, which the spec cannot set; choose it in Service Studio");
                    break;
                case "placeholder": o = New("Placeholder", w, used); break;
                case "upload":
                case "fileupload":
                    o = New("Upload", w, used); Visible(w, used, o);
                    if (Prop(w, used, "fileContent", "variable") is { } fc) o["fileContent"] = Rw(fc, Label(w));
                    if (Prop(w, used, "fileName", "filename") is { } fnm) o["fileName"] = Rw(fnm, Label(w));
                    if (ActionRef(w, used, "its On Change", "onChange") is { } up) o["onChange"] = up;
                    break;
                case "checkbox":
                    o = New("Checkbox", w, used); Visible(w, used, o);
                    if (Prop(w, used, "variable") is { } cv) o["variable"] = Rw(cv, Label(w));
                    if (ActionRef(w, used, "its On Change", "onChange") is { } cc) o["onChange"] = cc;
                    break;
                case "combobox": case "combo": case "dropdown": o = Combo(w, used); break;
                case "radiobutton" when SpecKeys["radioGroup"] is not null && inRadioGroup:   // inside the Radio Group that Ws made, which holds the variable and On Change
                    o = New("RadioButton", w, used); Visible(w, used, o);
                    Prop(w, used, "variable"); Prop(w, used, "onChange"); Prop(w, used, "radioGroup", "groupName");
                    if (Prop(w, used, "value", "valueText") is { } rval) o["value"] = Rw(rval, Label(w));
                    break;
                case "radiobutton":
                case "radiogroup":
                    o = TodoBox(w, $"is a Radio Button (variable {Prop(w, "variable") ?? "none"}, value {Prop(w, "value", "valueText") ?? "none"}); " + (SpecKeys["radioGroup"] is null
                        ? "the spec has no Radio Group widget, so build the group in Service Studio" : "it has no variable to group it by, so put it in a Radio Group by hand"), false);
                    used.UnionWith(["variable", "value", "valuetext", "style", "visible", "enabled", "display", "onchange", "mandatory"]);
                    break;
                case "tablerecords": o = Records(w, used, true); break;
                case "listrecords": o = Records(w, used, false); break;
                case "blockinstance": o = Instance(w, used); if (o is null) return; break;   // a library block Reactive does not need
                case "form": case "editrecord": case "showrecord": o = Form(w, used); break;
                case "popup": o = Popup(w, used, w["children"]); break;
                case "editabletable": o = TodoBox(w, "is an Editable Table, which Reactive does not have; rebuild it as a Table with inputs"); break;
                case "listbox": o = TodoBox(w, "is a List Box, which Reactive does not have; rebuild it as a list of Checkboxes"); break;
                case "comment": return;
                case "table": o = HtmlTable(w, used); break;   // a plain HTML table (layout): the same table as HTML elements
                case "row":
                case "tablerow":
                case "cell":
                case "headercell":
                case "rowcell":
                case "tablecell":
                    Many(Objs(w["children"]), into);   // a Reactive Form has no rows and cells: the content moves up
                    return;
                default:
                    o = TodoBox(w, $"is a {S(w["type"]) ?? S(w["kind"])} widget that has no Reactive translation here; rebuild it (its content is kept inside)");
                    used.UnionWith(w["props"] is JsonObject props ? props.Select(kv => kv.Key.ToLowerInvariant()) : []);
                    break;
            }
            if (kind is not ("editabletable" or "listbox" or "popup") && !(kind is "radiobutton" or "radiogroup" && SpecKeys["radioGroup"] is null)) Unhandled(w, used);
            into.Add(o);
        }

        // Rule 7: mandatory and the input type are carried; other validation types and messages are not.
        JsonObject Input(JsonObject w, HashSet<string> used, bool area)
        {
            var at = Label(w);
            var o = New(area ? "TextArea" : "Input", w, used); Visible(w, used, o);
            if (Prop(w, used, "variable") is { } v) o["variable"] = Rw(v, at);
            if (Prop(w, used, "mandatory", "isMandatory") is { } m && !IsFalse(m)) o["mandatory"] = Rw(m, at);
            if (Prop(w, used, "prompt") is { } pr) Carry(o, "prompt", Rw(pr, at), $"{at} has the prompt {pr}, which the spec cannot set; set it in Service Studio");
            if (Prop(w, used, "maxLength") is { } ml && int.TryParse(ml, CultureInfo.InvariantCulture, out var len)) Carry(o, "maxLength", len, $"{at} has the maximum length {len}, which the spec cannot set; set it in Service Studio");
            if (ActionRef(w, used, "its On Change", "onChange") is { } oc) o["onChange"] = oc;
            if (area && Prop(w, used, "type", "inputType") is { } at2 && Norm(at2) is not ("text" or "")) Todo($"{at} has the input type {at2}, which a Text Area does not have");
            if (!area)
            {
                string? type = null;
                foreach (var raw in new[] { Prop(w, used, "inputType", "type"), Prop(w, used, "validationType") })   // inputType is a fact, the others generic properties
                {
                    if (Blank(raw)) continue;
                    var t = Norm(raw);
                    var mapped = t switch { "password" => "Password", "email" => "Email", "number" or "integer" or "decimal" or "longinteger" => "Number", _ => null };
                    if (mapped is not null) type ??= mapped;
                    else if (t is not ("text" or "none" or "default" or "noneselected")) Carry(o, "moreInputTypes", raw, $"{at} has the input or validation type {raw}, which the spec cannot express (it has Password, Email and Number); set it in Service Studio");
                }
                if (type is not null) o["inputType"] = type;
            }
            if (Prop(w, used, "validationMessage") is { } vm) Carry(o, "validationMessage", Rw(vm, at), $"{at} has the validation message {vm}, which is not a widget property; assign <Input>.ValidationMessage in a client action instead");
            return o;
        }

        // Rule 5: Button and Link. Navigate -> onClick destination with args; Submit and AjaxSubmit -> onClick calls the client action. The export says the
        // method only when a property of the click event has "Method" in its name (Export.cs 623); without it a screen `destination` means Navigate
        // (Export.cs 619 writes it only for a screen) and an On Click handler without one means a call of a screen action (Submit).
        JsonObject Click(JsonObject w, HashSet<string> used, bool button)
        {
            var at = Label(w);
            // Navigate to an External URL: a link is an HTML a element with href (the spec has no external target); a button runs a client
            // action whose Destination is the External Site RedirectToURL.
            if ((Prop(w, "destination") ?? Prop(w, "onClick")) == "ExternalURL" && (w["args"] as JsonObject)?.FirstOrDefault(kv => kv.Key.Equals("URL", StringComparison.OrdinalIgnoreCase)).Value is { } urlNode && S(urlNode) is { } url)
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
                    else if (Prop(w, used, "label", "text", "value") is { } lbl) a["children"] = new JsonArray(LabelWidget(lbl, x => Rw(x, at)));
                    return Wrapped(w, used, a);
                }
                var handler = "Open" + (Blank(S(w["name"])) ? "Url" + (extraActions.Count + 1) : S(w["name"]));
                extraActions.Add(new JsonObject
                {
                    ["name"] = handler,
                    ["flow"] = new JsonArray(new JsonObject { ["kind"] = "destination", ["name"] = "Redirect", ["screen"] = "RedirectToURL", ["args"] = new JsonObject { ["URL"] = Rw(url, at) } }),
                });
                actionNames.Add(handler);
                var b = New("Button", w, used); Visible(w, used, b);
                b["onClick"] = handler;
                if (Ws(w["children"]) is { Count: > 0 } bk) b["children"] = bk;
                else if (Prop(w, used, "label", "text", "value") is { } bl) b["children"] = new JsonArray(LabelWidget(bl, x => Rw(x, at)));
                return b;
            }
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
                    Todo($"{at} navigates to {screen}, which is not a screen of this module (a Reactive screen cannot link to a Traditional screen or a URL this way); set its On Click");
                else
                {
                    var d = new JsonObject { ["destination"] = Leaf(screen) };
                    if (args is { Count: > 0 }) d["args"] = RwTree(args, at);
                    o["onClick"] = d;
                }
            }
            else if (method is "submit" or "ajaxsubmit" or "ajax")   // Ajax and Submit are the same in Reactive: On Click runs a client action
            {
                if (ActionRef(w, used, "its On Click", "onClick") is { } action)
                {
                    o["onClick"] = action;
                    if (args is { Count: > 0 }) o["args"] = RwTree(args, at);
                }
                else if (onClick is null) Todo($"{at} submits, but the export gives no action; set its On Click");
            }
            else if (method == "" && linkUrl is not null) { }   // its address is carried or reported below
            else if (method == "") Todo($"{at} has no On Click in the export (it could not read the method, and a link to an address is not exported); set its On Click");
            else Todo($"{at} has the method {Prop(w, "method")}, which has no Reactive translation here; set its On Click");
            if (Prop(w, used, "confirm") is { } confirm) Carry(o, "confirm", Rw(confirm, at), $"{at} asks the user to confirm with {confirm}, and the spec has no key for a confirmation; add a confirmation popup or a JavaScript confirm before its action");
            if (button && Prop(w, used, "isDefault") is { } isDef && !IsFalse(isDef)) Carry(o, "isDefault", IsTrue(isDef) ? JsonValue.Create(true) : Rw(isDef, at), $"{at} is the default button of its form, and the spec has no key for that; set it in Service Studio");
            if (linkUrl is not null) Carry(o, "linkUrl", Rw(linkUrl, at), $"{at} links to the address {linkUrl}, which the spec cannot set; use an AdvancedHtml widget with tag a and attributes.href (untested), or set the link's address in Service Studio");
            var children = Ws(w["children"]);
            if (children.Count == 0 && Prop(w, used, "label", "text", "value") is { } label) children.Add(LabelWidget(label, x => Rw(x, at)));
            if (children.Count > 0) o["children"] = children;
            return o;
        }

        // A Traditional HTML Table with its rows and cells: Reactive has no Table widget for layout, so each part is an HTML element
        // (table, tr, td) that keeps its style, size and span. Rows and cells of an Edit Record still move up into the Form.
        JsonObject HtmlTable(JsonObject w, HashSet<string> used)
        {
            JsonObject Element(JsonObject x, HashSet<string> u, string tag)
            {
                var e = New("AdvancedHtml", x, u);
                e["tag"] = tag;
                foreach (var (span, attr) in new[] { ("colSpan", "colspan"), ("columnSpan", "colspan"), ("rowSpan", "rowspan") })
                    if (Prop(x, u, span) is { } sv && int.TryParse(sv, CultureInfo.InvariantCulture, out var n) && n > 1)
                        (e["attributes"] as JsonObject ?? (JsonObject)(e["attributes"] = new JsonObject()))[attr] = Quote(n.ToString(CultureInfo.InvariantCulture));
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
                    if (WType(c) is not ("cell" or "headercell" or "rowcell" or "tablecell")) { One(c, cells); continue; }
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
                return new JsonObject { ["type"] = "Container", ["children"] = Ws(w["false"]) };   // the true branch shows only in the block preview
            var o = new JsonObject { ["type"] = "If", ["condition"] = Rw(cond, Label(w)) };
            if (!Blank(S(w["name"]))) o["name"] = S(w["name"]);
            o["trueBranch"] = Ws(w["true"]);
            if (Ws(w["false"]) is { Count: > 0 } f) o["falseBranch"] = f;
            return o;
        }

        // Rule 5: Combo Box -> Dropdown (list, labels and values are evaluated in the option record, not as List.Current.X.Y).
        JsonObject Combo(JsonObject w, HashSet<string> used)
        {
            var at = Label(w);
            var o = New("Dropdown", w, used); Visible(w, used, o);
            if (Prop(w, used, "variable") is { } v) o["variable"] = Rw(v, at);
            if (Prop(w, used, "mandatory", "isMandatory") is { } m && !IsFalse(m)) o["mandatory"] = Rw(m, at);
            var source = Prop(w, used, "source", "sourceList");
            if (source is not null) o["list"] = Rw(source, at);
            string Option(string expr) => Regex.Replace(Rw(expr, at), @"^\w+\.List\.Current\.", "");
            if (Prop(w, used, "valueAttribute", "optionValue", "optionsValue", "sourceIdentifierAttribute", "value") is { } val) o["values"] = Option(val);
            if (Prop(w, used, "labelAttribute", "optionLabel", "optionsText", "sourceAttribute", "label", "text") is { } lab) o["labels"] = Option(lab);
            // A Source Entity (no record list): the options are a screen aggregate of the entity, its active records in order for a static
            // entity, by label for another; the value is its identifier and the text its label attribute unless a Source Attribute is set.
            var entity = source is null ? Prop(w, used, "sourceEntity") : null;
            var info = entity is null ? null : cx.Entities?.GetValueOrDefault(entity);
            if (entity is not null)
            {
                var agg = OptionsAggregate(entity, info);
                o["list"] = agg + ".List";
                o["values"] ??= $"{entity}.{info?.Identifier ?? "Id"}";
                if (o["labels"] is null && info?.Label is { } label) o["labels"] = $"{entity}.{label}";
                if (info is null) Todo($"{at} takes its options from the entity {entity}, which the plan does not know; check its aggregate {agg}, Options Value and Options Text");
                else if (o["labels"] is null) Todo($"{at} takes its options from the entity {entity}, which has no label attribute; set the Dropdown's Options Text");
            }
            // A record list of an entity's records: the value is that entity's identifier, as in Traditional Web.
            if (source is not null && o["values"] is null && S(o["labels"]) is { } shown && Regex.Match(shown, @"^(\w+)\.\w+$") is { Success: true } lm
                && cx.Entities?.GetValueOrDefault(lm.Groups[1].Value) is { } listed)
                o["values"] = $"{lm.Groups[1].Value}.{listed.Identifier}";
            if (ActionRef(w, used, "its On Change", "onChange") is { } oc) o["onChange"] = oc;
            if (source is null && entity is null) Todo($"{at} has no source list in the export; set its list, labels and values");
            if (Prop(w, used, "emptyValue", "emptyLabel", "emptyCaption", "emptyText") is { } empty)
                Carry(o, "dropdownEmpty", Rw(empty, at), $"{at} has the empty entry {empty}, which the spec cannot express; set the Dropdown's Empty Text in Service Studio");
            if (Prop(w, used, "specialList", "hasSpecialList") is { } special && !IsFalse(special))
                Todo($"{at} adds the special list {special} to its options, which a Dropdown cannot: build a data action that returns the options with those entries added, and use it as the list");
            return o;
        }

        // A query source of an entity of another module, as the export qualifies it (TraditionalWebSample_CS.Article): its plain name. Apply
        // resolves a plain name to the one reference of that name and names the source after the entity, as the old expressions read it
        // (Article.Title); a qualified source would be named TraditionalWebSample_CS_Article. Two referenced entities of one name make apply refuse.
        static void PlainSources(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                if (o["sources"] is JsonArray sources)
                    for (var i = 0; i < sources.Count; i++)
                        if (sources[i] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String && v.ToString() is var s && s.LastIndexOf('.') is > 0 and var dot)
                            sources[i] = s[(dot + 1)..];
                foreach (var (_, c) in o) PlainSources(c);
            }
            else if (n is JsonArray a) foreach (var x in a) PlainSources(x);
        }

        // The screen aggregate Get<Entity>Options that lists a Combo Box's Source Entity: one per entity, made at the first Combo Box that needs it.
        string OptionsAggregate(string entity, EntityInfo? info)
        {
            if (optionAggs.TryGetValue(entity, out var made)) return S(made["name"])!;
            var nm = $"Get{entity}Options";
            for (var i = 2; aggregates.Contains(nm) || actionNames.Contains(nm) || varTypes.ContainsKey(nm) || widgetByName.ContainsKey(nm); i++) nm = $"Get{entity}Options{i}";
            var a = new JsonObject { ["name"] = nm, ["sources"] = new JsonArray(entity) };
            if (info is { Static: true, IsActive: { } active }) a["filters"] = new JsonArray($"{entity}.{active} = True");
            if ((info?.Static == true ? info.Order : info?.Label) is { } sortBy) a["sorts"] = new JsonArray(new JsonObject { ["attribute"] = $"{entity}.{sortBy}" });
            // A Traditional Combo Box lists every record; a new screen aggregate fetches 50. A static entity's records are known: all of them.
            if (info?.Static == true && cx.StaticRecords?.GetValueOrDefault(entity) is { Count: > 0 } records) a["maxRecords"] = records.Count;
            else if (info is { Static: false }) Todo($"the aggregate {nm} lists the options of the entity {entity} and fetches at most 50 records (Max Records), where the Traditional Combo Box showed all of them; raise it if {entity} has more");
            aggregates.Add(nm);
            optionAggs[entity] = a;
            return nm;
        }

        // Rule 5: Table Records -> table, List Records -> list, with the same source, header cells and row cells.
        JsonObject Records(JsonObject w, HashSet<string> used, bool table)
        {
            var at = Label(w);
            var source = Prop(w, used, "source", "sourceRecordList");
            if (source is null) return TodoBox(w, $"is a {(table ? "Table" : "List")} Records without a readable source");
            var o = New(table ? "TableRecords" : "List", w, used); Visible(w, used, o);
            o["source"] = Rw(source, at);
            var tn = S(w["name"]);
            var paged = tn is not null && paging.ContainsKey(tn);
            if (paged) { Prop(w, used, "lineCount"); Prop(w, used, "startIndex"); }   // the aggregate pages with the locals (ListPatterns)
            if (table)
            {
                if (Prop(w, used, "sortable", "sortColumn", "sortAttribute") is { } sort) Carry(o, "tableSort", Rw(sort, at), $"{at} sorts by {sort}, which the spec cannot set; set the sorting in Service Studio");
                if (Prop(w, used, "lineCount", "linesPerPage", "pagination") is { } lines && !paged)
                    Todo($"{at} shows {lines} lines at a time, but no List_Navigation pages it here; set Max. Records of its aggregate, or add the OutSystems UI Pagination block");
                var showHeader = Prop(w, used, "showHeader");
                var before = currentTable; currentTable = tn;
                if (!IsFalse(showHeader) || showHeader is null) o["headerRow"] = Cells(w["header"], "HeaderCell");
                currentTable = before;
                o["row"] = Cells(w["row"], "RowCell");
                if (tn is not null && sorting.TryGetValue(tn, out var st))
                {
                    o["onSort"] = st.Handler;   // the handler gets ClickedColumn, the Sort Attribute of the clicked header cell
                    if (st.Columns.Count == 0) Todo($"{at} sorts by clicking its header, but no column was read: set the Sort Attribute of each sortable header cell");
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
                    ["trueBranch"] = new JsonArray(new JsonObject { ["type"] = "Expression", ["value"] = Rw(empty, at) }),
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
                    var before = currentTable is not null && sorting.TryGetValue(currentTable, out var sb0) ? sb0.Columns.Count : 0;
                    cell["children"] = Ws(w["children"]);
                    // A List_SortColumn in this header cell (ListBlock noted its column): the cell sorts by that attribute.
                    if (currentTable is not null && sorting.TryGetValue(currentTable, out var sb1) && sb1.Columns.Count > before && tables.TryGetValue(currentTable, out var tsrc))
                    {
                        cell["source"] = tsrc;
                        cell["sortAttribute"] = Regex.Replace(sb1.Columns[^1], @"\s+DESC\s*$", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    }
                    Unhandled(w, used);
                    result.Add(cell);
                }
                else result.Add(new JsonObject { ["type"] = cellType, ["children"] = Ws(new JsonArray(w.DeepClone())) });
            }
            return result;
        }

        // Whether the block an instance shows has a Notify event in Reactive: a block of this module that calls Notify, or a migrated producer's block with one.
        bool Notifies(string source) =>
            cx.ProducerBlocks?.TryGetValue(source, out var pb) == true ? pb!.Events.Contains("Notify") : cx.NotifyingBlocks?.Contains(Leaf(source)) == true;

        // Rule 5 and 8: web block instances. Same name for a block of this module, or the same block of the Reactive module a producer was
        // migrated to; a Traditional block of another module cannot be used.
        JsonObject? Instance(JsonObject w, HashSet<string> used)
        {
            var at = Label(w);
            var viaProp = Prop(w, used, "sourceBlock");   // the fact repeats the widget's own sourceBlock key (Export.cs 632)
            var source = S(w["sourceBlock"]) ?? viaProp ?? "";
            var dot = source.IndexOf('.');
            var local = dot > 0 && source[..dot].Equals(cx.OldModule, StringComparison.OrdinalIgnoreCase) ? source[(dot + 1)..] : source;
            var producer = cx.ProducerBlocks?.GetValueOrDefault(source);
            if (Regex.IsMatch(Leaf(source), @"^Popup(_Editor|_Info|_Help)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) && dot > 0 && !cx.LocalBlocks.Contains(local) && producer is null)
            {
                var inner = new JsonArray();
                if (w["placeholders"] is JsonObject ph) foreach (var (_, list) in ph) foreach (var c in Objs(list)) inner.Add(c.DeepClone());
                return Popup(w, used, inner);
            }
            if (producer is null && ListBlock(w, used, source) is { handled: true } lb) return lb.widget;
            var isLocal = !local.Contains('.') && cx.LocalBlocks.Any(b => b.Equals(local, StringComparison.OrdinalIgnoreCase));
            if (!isLocal && producer is null && UiLibraryMap.IsLibrary(source) && UiLibraryMap.Block(source) is { } mapped) return Library(w, used, source, mapped);
            if (!isLocal && producer is null)
                return TodoBox(w, $"is an instance of {(Blank(source) ? "an unknown block" : source)}, which is not a web block of this module, and a Traditional block cannot be used in a Reactive screen; replace it with a Reactive block or widget (if its module was migrated to Reactive, plan again with that module under --in, or --migrated)");
            var o = new JsonObject { ["type"] = "BlockInstance" };
            if (!Blank(S(w["name"]))) o["name"] = S(w["name"]);
            o["sourceBlock"] = producer?.Target ?? cx.LocalBlocks.First(b => b.Equals(local, StringComparison.OrdinalIgnoreCase));
            if (w["args"] is JsonObject args && args.Count > 0)
            {
                // A migrated producer's block keeps the Traditional inputs it was translated with; one it does not have is a Todo.
                var keep = new JsonObject();
                foreach (var (k, v) in args)
                    if (producer is null || producer.Inputs.Contains(k)) keep[k] = v?.DeepClone();
                    else Todo($"{at} passes {k} = {S(v)} to {producer.Target}, which has no input {k}; pass it another way or add the input to the block");
                if (keep.Count > 0) o["args"] = RwTree(keep, at);
            }
            if (w["placeholders"] is JsonObject phs && phs.Count > 0)
            {
                var map = new JsonObject();
                foreach (var (k, list) in phs) map[k] = Ws(list);
                o["placeholders"] = map;
            }
            // An event handler of the instance: `events` {event: handler | {action,args}} (Export.cs 605), or a prop named after an Events entry.
            var handlers = (w["events"] as JsonObject ?? []).Select(kv => (name: kv.Key, handler: S(kv.Value is JsonObject h ? h["action"] : kv.Value))).ToList();
            if (Prop(w, used, "notify", "onNotify") is { } notify) handlers.Add(("Notify", notify));
            var notifyBlock = Notifies(source);
            foreach (var (evt, handler) in handlers.Where(h => notifyBlock && h.name.Equals("Notify", StringComparison.OrdinalIgnoreCase)).ToList())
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
                Todo($"{at} handles {(evt.StartsWith("On", StringComparison.OrdinalIgnoreCase) ? evt : "On" + evt)} with {handler}, which cannot be translated by rule; create an event on the block {(producer is null ? local : producer.Target + " in its module")} (the spec's events key), fire it with triggerEvent where the block called Notify, and set events on this instance to call {handler}");
            return Wrapped(w, used, o);
        }

        // A block of a Traditional UI library (OutSystemsUIWeb, RichWidgets, OutSystemsChartsWeb), by the map in UiLibraryMap. A block that
        // Reactive does not need is dropped (its content, if any, stays in a Container). A block with a checked Reactive counterpart becomes
        // that block, with its inputs and placeholders renamed; what has no counterpart is a Todo that says what to do. Others are a Todo box
        // with the map's note. The Reactive library must be referenced by the new module (the plan lists it).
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
                var name = (w["args"] as JsonObject)?.FirstOrDefault(kv => kv.Key.Equals("Name", StringComparison.OrdinalIgnoreCase)).Value is { } nv ? S(nv) : null;
                if (name is not null && Regex.Match(name.Trim(), @"^Entities\.IconName\.(\w+)$") is { Success: true } icon)
                {
                    var iw = new JsonObject { ["type"] = "Icon" };
                    if (!Blank(S(w["name"]))) iw["name"] = S(w["name"]);
                    Carry(iw, "icon", icon.Groups[1].Value.Replace('_', '-'), $"{at} shows the icon {icon.Groups[1].Value}, which the spec cannot set; choose it in Service Studio");
                    if ((w["args"] as JsonObject)?.Any(kv => kv.Key.Equals("Size", StringComparison.OrdinalIgnoreCase)) == true)
                        Todo($"{at} sets the icon size; set Size on the Icon widget in Service Studio (Reactive's default is 2x, Traditional's 1x)");
                    return Wrapped(w, used, iw);
                }
            }
            if (!map.ByCode)
                return TodoBox(w, $"is an instance of {source}; in Reactive use {map.Reactive ?? "nothing like it"} ({map.ReactiveKind}). {map.Notes}".TrimEnd());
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
                if (target.Key is null) { Todo($"{at} ({source}) passes {k} = {value}, an input the map does not know; check it against {map.Reactive}"); continue; }
                if (S(target.Value) is not { Length: > 0 } to) { Todo($"{at} ({source}) passes {k} = {value}, which {map.Reactive} has no input for. {map.Notes}".TrimEnd()); continue; }
                if ((map.Values?.FirstOrDefault(kv => kv.Key.Equals(k, StringComparison.OrdinalIgnoreCase)).Value as JsonObject)?.FirstOrDefault(kv => kv.Key == value!.Trim()).Value is { } mapped)
                { args[to] = S(mapped); continue; }   // a value the map translates (Entities.Orientation.Horizontal -> True)
                args[to] = Rw(value!, at);
                if (!ruleSaid && map.Rules.Length > 0 && value!.Contains("Entities.", StringComparison.Ordinal))
                {
                    Todo($"{at} ({source} -> {map.Reactive}) passes static entity values; check them: {map.Rules}");
                    ruleSaid = true;
                }
            }
            foreach (var (input, value) in map.Defaults ?? []) if (!args.ContainsKey(input)) args[input] = S(value);   // a mandatory Reactive input the old instance did not set
            if (args.Count > 0) o["args"] = args;
            var outPh = new JsonObject();
            var orphans = new JsonArray();
            foreach (var (k, list) in phs)
            {
                var content = Ws(list);
                if (content.Count == 0) continue;
                var target = map.Placeholders.FirstOrDefault(kv => kv.Key.Equals(k, StringComparison.OrdinalIgnoreCase));
                if (S(target.Value) is { Length: > 0 } to) { outPh[to] = content; continue; }
                Todo($"{at} ({source}) has content in its placeholder {k}, which {map.Reactive} has no place for; it was kept next to the block. {map.Notes}".TrimEnd());
                foreach (var c in content) orphans.Add(c?.DeepClone());
            }
            if (outPh.Count > 0) o["placeholders"] = outPh;
            foreach (var (evt, _) in w["events"] as JsonObject ?? [])
                Todo($"{at} ({source}) handles {evt}; set the matching event of {map.Reactive} by hand");
            var built = Wrapped(w, used, o);
            return orphans.Count == 0 ? built : new JsonObject { ["type"] = "Container", ["children"] = new JsonArray(new JsonNode?[] { built }.Concat(orphans).ToArray()) };
        }

        // Rule 6: Edit Record, Show Record and Form become a Form with a local variable for the record.
        JsonObject Form(JsonObject w, HashSet<string> used)
        {
            var at = Label(w);
            var formName = !Blank(S(w["name"])) ? S(w["name"])! : "Form";
            var local = formName + "Record";
            var source = Prop(w, used, "source", "sourceRecord");
            if (source is not null && forms.TryGetValue(formName, out var bound) && bound == source.Trim())   // bound to the aggregate's record (Collect)
            {
                var f = New("Form", w, used); Visible(w, used, f);
                f["children"] = Ws(w["children"]);
                return f;
            }
            string? type = null;   // the record type is the type of the source expression; the export does not give it
            if (type is null && source is not null)
            {
                if (varTypes.TryGetValue(source.Trim(), out var vt)) type = vt;
                else if (Regex.Match(source.Trim(), @"^\w+\.List\.Current\.(\w+)$") is { Success: true } m) type = m.Groups[1].Value;
            }
            var l = new JsonObject { ["name"] = local, ["type"] = type ?? "Text" };
            // How the record gets filled, when that can be proven: an input of the same type is the local's default; a local (that the Preparation does not
            // assign) is copied at onInitialize; a record of a screen aggregate whose entity is one of its sources is copied in the aggregate's onAfterFetch.
            var src = source?.Trim();
            var filled = false;
            if (src is not null && Regex.IsMatch(src, @"^\w+$") && varTypes.ContainsKey(src))
            {
                if (IsInput(src)) { l["default"] = src; filled = true; }
                else if (!prepWrites.Contains(src)) { initFills.Add((local, src)); filled = true; }
            }
            else if (src is not null && Regex.Match(src, @"^(\w+)\.List\.Current\.(\w+)$") is { Success: true } am && aggDefs.TryGetValue(am.Groups[1].Value, out var def) && EntityOf(def, am.Groups[2].Value))
            { afterFills.Add((S(def["name"])!, local, Rw(src, at))); filled = true; }
            extraLocals[local] = l;
            varTypes[local] = type ?? "Text";
            if (type is null) Todo($"{at} needs the local variable {local} for its record, but the export gives no record type; set the type of {local}");
            if (source is not null && !filled)
                Todo(Regex.IsMatch(src!, @"^\w+\.List\.Current$")
                    ? $"{at} shows the record {source}, whose type is the aggregate's own record structure, which a local variable cannot have; fill the local variable {local} from {source}.<the entity> after the data is fetched, for example in the aggregate's onAfterFetch action"
                    : $"{at} shows the record {source}; fill the local variable {local} from it after the data is fetched, for example in the aggregate's onAfterFetch action");
            var o = New("Form", w, used); Visible(w, used, o);
            o["children"] = Ws(w["children"]);
            return o;
        }

        bool PrepAggregate(string name) => Objs((el["preparation"] as JsonObject)?["nodes"]).Any(n => NodeKind(n) == "aggregate" && string.Equals(S(n["name"]), name, StringComparison.OrdinalIgnoreCase));

        // Is `entity` one of the plain sources of the aggregate (not a grouped one), so that List.Current.<entity> is a record of that entity?
        static bool EntityOf(JsonObject aggregateNode, string entity) =>
            aggregateNode["groupBy"] is not JsonArray { Count: > 0 } && aggregateNode["aggregates"] is not JsonArray { Count: > 0 }
            && aggregateNode["sources"] is JsonArray sources && sources.Any(x => S(x) is { } t && t.Split(' ')[0].Equals(entity, StringComparison.OrdinalIgnoreCase));

        bool IsInput(string variable) => Objs(el["inputs"]).Any(i => S(i["name"])?.Equals(variable, StringComparison.OrdinalIgnoreCase) == true);

        // Rule 5: Popup has a Reactive widget, shown by a Boolean local.
        JsonObject Popup(JsonObject w, HashSet<string> used, JsonNode? content)
        {
            var popupName = !Blank(S(w["name"])) ? S(w["name"])! : "Popup";
            var show = popupName + "Show";
            extraLocals[show] = new JsonObject { ["name"] = show, ["type"] = "Boolean", ["default"] = "False" };
            var o = new JsonObject { ["type"] = "Popup", ["name"] = popupName, ["showPopup"] = show };
            var children = Ws(content);
            if (children.Count > 0) o["children"] = children;
            Todo($"{Label(w)} was built as a Popup shown by the new local variable {show}; set {show} to True in the action that opens it and to False to close it, and carry over its title and size by hand");
            used.UnionWith(w["props"] is JsonObject props ? props.Select(kv => kv.Key.ToLowerInvariant()) : []);
            return o;
        }

        // ---------- top level content and layout ----------

        // The widgets of the element as spec keys: `widgets`, or `layout` with `placeholders` (rule 1).
        List<(string key, JsonNode value)> Content(JsonObject spec)
        {
            var result = new List<(string, JsonNode)>();
            var top = el["widgets"] as JsonArray ?? [];
            var groups = new List<(string ph, JsonArray widgets)>();
            // The layout: the one top-level block instance with placeholders that is a layout; widgets next to it go to the main content.
            var layouts = Objs(top).Where(w => WType(w) == "blockinstance" && w["placeholders"] is JsonObject { Count: > 0 } && IsLayoutInstance(w)
                && (top.Count == 1 || Leaf(S(w["sourceBlock"]) ?? Prop(w, "sourceBlock") ?? "").Contains("layout", StringComparison.OrdinalIgnoreCase))).ToList();   // next to other widgets, only a block named Layout...
            var wrapper = layouts.Count == 1 ? layouts[0] : null;
            if (wrapper is not null)
            {
                foreach (var (k, list) in (JsonObject)wrapper["placeholders"]!) groups.Add((k, list as JsonArray ?? []));
                if (top.Count > 1) groups.Add(("", new JsonArray(Objs(top).Where(w => !ReferenceEquals(w, wrapper)).Select(w => (JsonNode?)w.DeepClone()).ToArray())));
            }
            else
            {
                if (el["placeholders"] is JsonObject given) foreach (var (k, list) in given) groups.Add((k, list as JsonArray ?? []));
                groups.Add(("", top));
            }
            if (block || cx.Layout is null)
            {
                var all = new JsonArray();
                foreach (var (_, ws) in groups) Many(Objs(ws), all);
                if (all.Count > 0) result.Add(("widgets", all));
                return result;
            }
            var main = cx.LayoutPlaceholders.FirstOrDefault(p => Regex.IsMatch(p, @"^(MainContent|Content|Main)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) ?? "MainContent";
            var placeholders = new JsonObject();
            foreach (var (ph, ws) in groups)
            {
                var target = cx.LayoutPlaceholders.FirstOrDefault(p => p.Equals(ph, StringComparison.OrdinalIgnoreCase));
                if (target is null && ph.Length > 0 && cx.LayoutParts is { Count: > 0 } parts && Objs(ws).ToList() is { Count: > 0 } header && header.Count == ws.Count
                    && header.All(w => WType(w) == "blockinstance" && parts.Contains(Leaf(S(w["sourceBlock"]) ?? Prop(w, "sourceBlock") ?? ""))))
                {
                    layoutParts.Add($"{ph}: {string.Join(", ", header.Select(w => Leaf(S(w["sourceBlock"]) ?? Prop(w, "sourceBlock")!)))}");
                    continue;
                }
                if (target is null)
                {
                    target = main;
                    if (ph.Length > 0 && !Regex.IsMatch(ph, @"^(MainContent|Content|Main)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        Todo($"the content of the layout placeholder {ph} has no placeholder of that name in the layout {cx.Layout} and was put into {main}; move it");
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
