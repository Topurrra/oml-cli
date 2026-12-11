// KEYS OF `oml export` READ HERE. Source of truth: src/Core/Specs/Export.cs (E, line numbers) and Describe.WidgetFacts
// (D). Check both sides against this table. The compact JSON drops null, empty arrays and {} (JsonOutput.Prune): EVERY
// key may be absent, absent = null/empty. Values are TEXT (expressions as typed: "\"x\"", True), a JSON boolean only
// where marked (bool). element kind Screen|Block|Email, name, flow, path, moduleKind Traditional|Mobile|Reactive, title
// (expr), subject (Email, expr), styleSheet, javaScript (expr),
//          inputs/locals [{name,type,default,mandatory (bool, inputs),description}], access {anonymous,registered
//          (bool),roles[]} (not Email), preparation (a flow), actions [{name,inputs,locals,outputs,flow,_path}],
//          widgets [widget], notes [text] (E 128-164). Reactive-only keys (aggregates, dataActions, onX, events) are
//          not read.
// flow {nodes[], complete (bool, written whenever there is a flow; = unsupported empty), unsupported
// [{path,kind,why}]}. Main path from Start first, comments, then
//          handlers; End nodes are not listed, a connector to one says "End"; unnamed nodes and all comments get
//          made-up names (AssignNode -> Assign1) (E 234-298).
// node kind = a spec kind (assign if switch forEach execute aggregate sql raiseException destination triggerEvent
// sendEmail refreshData javaScript message comment
//          exceptionHandler jsonSerialize jsonDeserialize ...) or, for a kind the spec lacks, the real one
//          (AjaxRefreshNode) with _props {Property: text} and an "unsupported" entry; name;
//          next|true|false|cycle|otherwise = node name or "End"; condition; cases [{condition,next}]; assign {variable:
//          expr}; recordList; action + _ref (name, or Module.Name); args {parameter: expr}; screen; exception; message
//          (expr); type (message: info|success|warning|error); text (comment); javaScript/inputs/outputs; _async (bool,
//          javaScript); _path. `_reads` does not exist. A Destination or Raise Exception node has no next (E 311-452).
// aggregate (preparation node): sources[] joins[{type,left,right,condition}] filters[]
// sorts[{attribute,descending,dynamic}] groupBy[{attribute,as}]
//          aggregates[{name,function,attribute}] calculated[{name,expression}] groupFilters groupSorts groupCalculated
//          maxRecords startIndex (text) timeout (int) (E 486-550).
// widget kind = CLR type name (WebContainer; a Reactive descriptor name), type = spec type (Container Input
// BlockInstance TableRecords Cell Row If ...: the interface name
//          without Web/Mobile and Widget, E 657-666), name (real names only), path, props {key: text}, attrs {html
//          attribute: expr}, args {parameter: expr}, events {event: handler | {action,args}} (block instance),
//          sourceBlock, children[], true[] false[] (If), header[] row[] (table), placeholders {slot: [widget]} (empty
//          slots are absent) (E 590-653). The translator decides from `type`, then `kind` without Web/Mobile/Widget.
// props facts (D 99-145): value text variable source sourceBlock visible (not "True") condition targetWidget style
// inlineStyle tag icon marginLeft inputType (not Text)
//          prompt mandatory (not "False") enabled (not "True") isDefault confirm image url (Image only) onClick
//          onChange (handler names) and one key per Events entry; Combo Box: source (record list) or sourceEntity,
//          sourceAttribute and sourceIdentifierAttribute (Entity.Attribute), specialList (its entries' texts); then
//          destination (screen an On Click goes to, E 619), method (a property of the click event with "Method" in its
//          name, E 623: often absent), then every other readable property named with letters only, first letter lowered
//          (E 621). Those generic names (label, sourceRecordList, sourceRecord, ...) are not checkable here.
// _targets (optional, a node the spec cannot express): {property: element name | [names]}, what an AjaxRefreshNode
// refreshes; inspect's session variable rows may have `default` (optional). NOT in the export: the widgets an Ajax
// Refresh refreshes when `_targets` is absent, the click method when no property says it, a Link's own Url (Export.cs
// 53 lists Url in FactSources, so only an Image's url is written), a node's reads (`_reads`), End nodes, a block's
// Reactive events.

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

// The screen translator of `oml migrate`: a PURE function from the structured export of one Traditional Web screen, web
// block or email (`oml export`, the keys are in the table above) to the spec entry of the same thing in a Reactive Web
// module, plus an honest list of what is left to do. Nothing here reads a file, starts a process or touches a model.
// The rules: build what can be built without guessing, build a stub where a part cannot be translated, and say so in
// one plain Todo sentence that names the element and the widget or action. A spec key is only emitted when
// skill/reference/spec.md has it.
static partial class ScreenTranslator
{
    // What the translator needs to know about the migration as a whole.
    internal sealed record Context(
        string OldModule,                                   // name of the old module, for "OldModule.Wrapper" calls
                                                            // entity action name ("CreateOrUpdateOrder") -> wrapper name ("Order_CreateOrUpdate")
        IReadOnlyDictionary<string, string> Wrappers,
        // session variables that become client variables (Session.X -> Client.X)
        IReadOnlySet<string> ClientVariables,
        // web blocks of the old module (they are translated too, same name)
        IReadOnlySet<string> LocalBlocks,
        string? Layout,                                     // Reactive layout block to use, or null for none
        IReadOnlyList<string> LayoutPlaceholders,           // its placeholder names
                                                            // blocks of the old module that call Notify (they get a Notify event)
        IReadOnlySet<string>? NotifyingBlocks = null,
        // Server actions a translated screen may call, as it calls
        // them (a copied action "Name", a wrapper
        // "Old.Order_Create"): output name -> type. Consecutive
        // calls of these in a screen action are merged into one
        // server action (one request).
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? ServerOutputs = null,
        // Copied server actions that read a session variable through an input now (MigratePlan.ThreadSession): action
        // -> (input, variable). A screen's call passes Client.<variable>.
        IReadOnlyDictionary<string, List<(string input, string variable)>>? SessionInputs = null,
        // client variable -> its type, for merged server calls that read one
        IReadOnlyDictionary<string, string>? ClientTypes = null,
        // The old module's static entities and their
        // records (identifier -> attribute -> value
        // expression): Get<Entity>(...) in a screen
        // is a server function, so its reads become
        // literals or a generated client function
        // (StaticReads).
        IReadOnlyDictionary<string, IReadOnlyList<(string Id, IReadOnlyDictionary<string, string> Values)>>?
            StaticRecords = null,
        // Session variables kept in the server store (MigratePlan.StoreSessions): name -> type. A screen reads them
        // through its data action SessionValues and writes them with SetSession_<Name>.
        IReadOnlyDictionary<string, string>? StoreVariables = null,
        // The old module's site properties (name -> type) and roles. Site.X and Check<Role>Role() are server only: in a
        // screen they become outputs of the data action ServerValues (ServerReads).
        IReadOnlyDictionary<string, string>? SiteProperties = null,
        IReadOnlySet<string>? Roles = null,
        // The old module's server functions. One a screen calls in a client expression is listed in _serverFunctions;
        // the plan copies it as a client function of the same name (ClientFunctions), so the expression stays as it is.
        IReadOnlySet<string>? ServerFunctions = null,
        // Blocks of Traditional producers migrated earlier ("Old.Block"): an instance uses the same block of the
        // Reactive module (Target "New.Block").
        IReadOnlyDictionary<string, ProducerBlock>? ProducerBlocks = null,
        // The old module's entities (inspect): a Combo Box with a Source Entity becomes a Dropdown over an aggregate of
        // it.
        IReadOnlyDictionary<string, EntityInfo>? Entities = null,
        // Blocks the template's layout shows itself (ApplicationTitle, Menu, UserInfo, and LoginInfo for UserInfo): an
        // old layout placeholder the template's layout lacks that holds only these is left out (_layoutParts says
        // which), not moved into the main content.
        IReadOnlySet<string>? LayoutParts = null);

    // An entity's special attributes, as inspect names them (null: not set): identifier, label, order and is-active.
    internal sealed record EntityInfo(bool Static, string Identifier, string? Label, string? Order, string? IsActive);

    // A migrated producer's block: "New.Block", its inputs and its events (Notify when the block called Notify).
    internal sealed record ProducerBlock(string Target, IReadOnlySet<string> Inputs, IReadOnlySet<string> Events);

    // The blocks among the exports whose actions call Notify (or Deprecated_Notify): in Reactive each gets a Notify
    // event.
    internal static HashSet<string> NotifyingBlocks(IEnumerable<JsonObject> exports) =>
        new(
            exports.Where(
                e =>
                    string.Equals(Run.S(e["kind"]), "Block", StringComparison.OrdinalIgnoreCase)
                    && Run.S(e["name"]) is not null
                && (e["actions"] as JsonArray ?? []).OfType<JsonObject>()
                    .Any(
                        a =>
                            ((a["flow"] as JsonObject)?["nodes"] as JsonArray ?? []).OfType<JsonObject>()
                                .Any(Run.IsNotify)))
            .Select(e => Run.S(e["name"])!), StringComparer.OrdinalIgnoreCase);

    internal sealed record Result(
        // one entry for the spec's `screens` or `blocks` list; null when nothing could be built
        JsonObject? Spec,
        string Kind,                                        // "Screen" | "Block" | "Email"
                                                            // "translated" (nothing left) | "partial" (built, with TODO stubs) | "worklist" (not built)
        string Status,
        // what a person or agent must still do, one plain sentence each
        List<string> Todo,
        // entity actions its logic calls ("CreateOrUpdateOrder"), for the wrapper list
        List<string> EntityActions,
        List<string> SessionVariables);                     // session variables it reads or writes

    // A UI flow's OnException action (oml export kind OnException). Its nodes go through the screen-action translation:
    // exception handlers, destinations, Feedback_Message as a message node, server calls merged into one server action,
    // queries in a server action. The spec is an entry of the spec's onException ({ name, flow, locals, nodes }); Kind
    // is "UI flow" and its Todos start with the flow's name.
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
            ["actions"] =
                new JsonArray(
                    new JsonObject
                    {
                        ["name"] = Run.S(export["name"]) ?? "OnException",
                        ["locals"] = export["locals"]?.DeepClone(),
                        ["flow"] = export["flow"]?.DeepClone()
                    }),
        };
        return Translate(el, context);
    }

    internal static Result Translate(JsonObject element, Context context)
    {
        try { return new Run(element, context).Go(); }
        catch (Exception e) when (e is InvalidOperationException or InvalidCastException or NullReferenceException
            or ArgumentException or FormatException or KeyNotFoundException)
        {
            // An export that does not follow the contract is not a crash of the whole migration: it is a worklist
            // entry.
            var kind = Run.S(element["kind"]) is { Length: > 0 } k ? k : "Screen";
            return new Result(
                null,
                kind,
                "worklist",
                [
                    $"{kind} {Run.S(element["name"]) ?? "?"}: the export could not be read ({e.Message}); rebuild it by hand from oml describe."],
                [],
                []);
        }
    }

    // For the plan: is this exported widget a Placeholder (of a layout block)? Decided like every widget, by `type`
    // then `kind`.
    internal static bool IsPlaceholder(JsonObject widget) => Run.WType(widget) == "placeholder";

    // The user exception that merged server actions raise when the user lacks the screen's roles; the plan adds it to
    // the new module.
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
        // Form name -> its record local
        readonly Dictionary<string, string> forms = new(StringComparer.OrdinalIgnoreCase);
        // table or list name -> its source ("GetOrders.List")
        readonly Dictionary<string, string> tables = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, JsonObject> widgetByName = new(StringComparer.OrdinalIgnoreCase);
        // screen aggregates built from the Preparation
        readonly HashSet<string> aggregates = new(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> actionNames = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> varTypes = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, JsonObject> extraLocals = new(StringComparer.OrdinalIgnoreCase);
        // aggregate name -> its Preparation node
        readonly Dictionary<string, JsonObject> aggDefs = new(StringComparer.OrdinalIgnoreCase);
        // entity -> the aggregate of a Combo Box's Source Entity
        readonly Dictionary<string, JsonObject> optionAggs = new(StringComparer.OrdinalIgnoreCase);
        // variables the lifted Preparation logic assigns
        readonly HashSet<string> prepWrites = new(StringComparer.OrdinalIgnoreCase);
        // the client action behind onInitialize: { name, flow }
        JsonObject? initAction;
        // aggregate name -> the client action behind its onAfterFetch
        readonly Dictionary<string, JsonObject> afterFetch = new(StringComparer.OrdinalIgnoreCase);
        // form record = aggregate record, after each fetch
        readonly List<(string agg, string form, string expr)> afterFills = [];
        // form record = input or local, at initialize
        readonly List<(string form, string expr)> initFills = [];
        // Lists that page or sort the RichWidgets way (List_Navigation, List_Counter, List_SortColumn): table name ->
        // the locals and handlers built.
        sealed record Paging(string Agg, string Start, string Max, string Handler);
        sealed record Sorting(string Agg, string Local, string Handler, List<string> Columns);
        readonly Dictionary<string, Paging> paging = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Sorting> sorting = new(StringComparer.OrdinalIgnoreCase);
        readonly List<JsonObject> extraActions = [];
        string? currentTable;
        // a block action calls Notify: the block gets the Notify event
        bool notifies;
        // actions that handle a block's Notify
        readonly HashSet<string> notifyHandlers = new(StringComparer.OrdinalIgnoreCase);
        string? currentAction;
        const string SessionValues = "SessionValues";
        // images of the old module the widgets show // the data action that reads stored session variables
        readonly SortedSet<string> images = new(StringComparer.OrdinalIgnoreCase);
        // "Placeholder: Block, Block" left out for the template's layout (_layoutParts)
        readonly List<string> layoutParts = [];
        // the table whose header cells are being built
        readonly SortedSet<string> storeUsed = new(StringComparer.OrdinalIgnoreCase);

        public Run(JsonObject element, Context context)
        {
            el = element; cx = context;
            block = string.Equals(S(el["kind"]), "Block", StringComparison.OrdinalIgnoreCase);
            onException = string.Equals(S(el["kind"]), "OnException", StringComparison.OrdinalIgnoreCase);
            kindWord = block ? "Block" : onException ? "UI flow" : "Screen";
            name = S(el["name"]) ?? throw new InvalidOperationException("the element has no name");
        }

        internal static string? S(JsonNode? n) =>
            n is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString().Trim('"')) : null;
        static string Norm(string? s) => new string((s ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        static bool Blank(string? s) => string.IsNullOrWhiteSpace(s);
        static bool IsTrue(string? v) => v is not null && v.Trim().Equals("True", StringComparison.OrdinalIgnoreCase);
        static bool IsFalse(string? v) => Blank(v) || v!.Trim().Equals("False", StringComparison.OrdinalIgnoreCase);
        static string Leaf(string s) => s[(s.LastIndexOfAny(['.', '/']) + 1)..];
        static string Quote(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";
        static IEnumerable<JsonObject> Objs(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        // A flag as the export writes it: a JSON boolean (mandatory, complete, _async) or the text True/False of an
        // expression.
        static bool? Flag(JsonNode? n) =>
            n is JsonValue v ? v.TryGetValue<bool>(out var b) ? b : S(v) is { } t && bool.TryParse(t.Trim(), out var tb)
            ? tb : null : null;
        // The widget kind that decides its translation: `type` (the spec's name, Export.WidgetType), else `kind`
        // without the Web or Mobile prefix and the Widget suffix (the CLR or interface name), compared without case,
        // spaces and punctuation.
        internal static string WType(JsonObject w)
        {
            var raw = S(w["type"]);
            // an older export named some widgets only by their prefix: the kind is the widget
            if (Norm(raw) is "web" or "mobile") raw = null;
            var t = Norm(raw is { Length: > 0 } ? raw : S(w["kind"]));
            foreach (var prefix in new[] { "web", "mobile" })
                if (t.StartsWith(prefix, StringComparison.Ordinal) && t.Length > prefix.Length)
                {
                    t = t[prefix.Length..];
                    break;
                }
            return t.EndsWith("widget", StringComparison.Ordinal) && t.Length > 6 ? t[..^6] : t;
        }
        // A node kind without the Node suffix: a spec kind (assign, forEach) or the real kind of an unsupported node
        // (AjaxRefreshNode).
        static string NodeKind(JsonObject n)
        {
            var k = Norm(S(n["kind"]));
            return k.EndsWith("node", StringComparison.Ordinal) && k.Length > 4 ? k[..^4] : k;
        }
        // Export writes `complete` whenever there is a flow, and means "nothing unsupported"; read it that way when it
        // is missing.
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
    }
}
