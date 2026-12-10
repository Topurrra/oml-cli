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
static partial class ScreenTranslator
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

    internal sealed partial class Run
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

    }
}
