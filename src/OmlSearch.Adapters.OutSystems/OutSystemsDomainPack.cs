using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Text;

namespace OmlSearch.Adapters.OutSystems;

/// <summary>
/// OutSystems domain pack containing all OutSystems-specific synonym groups,
/// one-way glossary concept mappings, and document kind priority ranks.
/// </summary>
public sealed class OutSystemsDomainPack : ISearchDomainPack
{
    public static readonly OutSystemsDomainPack Instance = new();

    private OutSystemsDomainPack() { }

    private OutSystemsDomainPack(IReadOnlyList<ConceptRule> concepts) => Concepts = concepts;

    /// <summary>
    /// A copy of this pack whose concept rules the host has mapped: return the rule to keep it, a changed rule
    /// (for example <c>rule with { TargetId = "..." }</c>) to point it at the host's own docs, or null to drop it.
    /// Synonyms and kind ranks stay the same. <see cref="Instance"/> is unchanged.
    /// </summary>
    public OutSystemsDomainPack WithConcepts(Func<ConceptRule, ConceptRule?> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        var kept = new List<ConceptRule>(Concepts.Count);
        foreach (var rule in Concepts)
        {
            if (map(rule) is { } mapped)
            {
                kept.Add(mapped);
            }
        }

        return new OutSystemsDomainPack(kept.ToArray());
    }

    /// <summary>A copy of this pack without the named concept rules (names compared case-insensitively).</summary>
    public OutSystemsDomainPack WithoutConcepts(params string[] concepts)
    {
        var drop = new HashSet<string>(concepts, StringComparer.OrdinalIgnoreCase);
        return WithConcepts(rule => drop.Contains(rule.Concept) ? null : rule);
    }

    public string Name => "outsystems";

    public IReadOnlyList<string[]> SynonymGroups { get; } =
    [
        ["popup", "modal", "dialog", "popover", "overlay"],
        ["button", "btn"],
        ["table", "list", "grid", "tablerecords"],
        ["fetch", "aggregate", "query", "load", "retrieve"],
        ["role", "permission", "access", "authorization", "authorize", "admin", "manager"],
        ["input", "parameter", "argument", "param", "arg"],
        ["event", "trigger", "handler", "triggerevent"],
        ["entity", "table", "record"],
        ["public", "expose", "exposed"],
        ["style", "css", "stylesheet", "theme", "class"],
        ["error", "exception", "fail", "failure", "crash", "raise"],
        ["validate", "validation", "check", "valid", "invalid"],
        ["timer", "schedule", "batch", "cron", "background", "async", "job", "nightly", "daily"],
        ["rest", "api", "endpoint", "http"],
        ["email", "mail"],
        ["block", "component", "webblock", "widget"],
        ["screen", "page"],
        ["delete", "remove"],
        ["confirm", "confirmation"],
        ["paging", "pagination"],
        ["search", "filter"],
        ["dropdown", "combo", "select"],
        ["static", "enum", "lookup"],
        ["javascript", "js", "script"],
        ["sql", "query"],
        ["flicker", "flash", "blink", "rerender"],
        ["slow", "performance", "fast", "speed"],
        ["login", "logged", "signed", "anonymous", "registered", "authenticate", "authentication"],
        ["secret", "password", "token", "credential"],
        ["upload", "binary", "file"],
        ["variable", "local"],
        ["action", "logic", "flow"],
        ["module", "espace"],
        ["reference", "dependency", "dependencies"],
        ["transaction", "commit", "rollback"],
        ["excel", "xlsx", "spreadsheet"],
        ["export", "download"],
        ["rename", "name"],
        ["save", "create", "update", "createorupdate", "persist", "crud"],
        ["test", "bdd"],
        ["mobile", "phone", "offline", "device"],
        ["deploy", "deployment", "lifetime", "publish"],
        ["index", "unique"],
        ["site", "siteproperty", "setting", "config", "configuration"],
        ["exception", "handler", "onexception"],
        ["layout", "responsive"],
        ["dark", "theme"],
        ["accessibility", "a11y", "aria"],
        ["image", "picture", "icon"],
        ["font", "woff2"],
        ["detail", "edit", "form"],
        ["link", "navigate", "navigation", "destination", "redirect"],
        ["loading", "spinner", "isdatafetched"],
        ["empty", "blankslate", "null"],
        ["chart", "graph"],
        ["date", "time"],
        ["user", "userid", "getuserid"],
    ];

    public IReadOnlyList<ConceptRule> Concepts { get; } =
    [
        // Data
        new("Entity", "data-rules#entities-and-attributes", "entity entities",
            "database table; db table; sql table; data model; db model; record type; schema; orm"),
        new("Attribute", "data-rules#entities-and-attributes", "attribute attributes",
            "column; db column; database field; table field; db field"),
        new("Static entity", "data-rules#static-entities", "static entity records",
            "enum; enumeration; lookup table; constant list; fixed values; list of values"),
        new("Structure", "spec#data-model", "structure structures",
            "dto; struct; custom type; type definition; view model"),
        new("Relationship", "data-rules#relationships-delete-rules-indexes",
            "Identifier relationship reference attribute",
            "foreign key; fk; primary key; relation between tables; one to many; many to many"),
        new("Delete rule", "data-rules#relationships-delete-rules-indexes", "delete rule Protect Ignore",
            "cascade; cascading delete; on delete"),
        new("Index", "data-rules#relationships-delete-rules-indexes", "index indexes unique",
            "db index; database index; unique constraint; composite key"),
        new("Data types", "data-rules#types-and-null", "type Text Integer Decimal Boolean Date null",
            "string; varchar; int; float; double; bool; datetime; timestamp; nullable; undefined"),
        new("Aggregate", "data-rules#aggregates", "aggregate fetch",
            "select query; select statement; query builder; linq; orm query; fetch data; read data; get data; load data"),
        new("SQL node", "data-rules#sql", "SQL",
            "raw query; raw sql; by hand; handwritten query; stored procedure; native query"),
        new("Transaction", "data-rules#transactions", "transaction CommitTransaction AbortTransaction",
            "rollback; atomic; unit of work"),
        new("Paging", "ui-reactive#tables-lists-sorting-paging", "Pagination StartIndex MaxRecords paging",
            "pager; next page; page size; infinite scroll; limit offset; many rows; lots of rows; long table; long list; large list"),
        new("Sorting", "ui-reactive#tables-lists-sorting-paging", "sort sorting dynamic",
            "order by; sortable column; sort column"),
        new("Search and filter", "recipe:list-search-paging", "search filter",
            "where clause; search box; filter list"),
        new("Group by", "spec#queries/groupby", "groupBy Count Sum", "group by; totals; sum up; count per"),
        // Logic
        new("Server action", "logic-rules#action-types", "server action",
            "backend function; backend method; service method; api handler; controller; business logic"),
        new("Client action", "logic-rules#action-types", "client action",
            "frontend function; frontend logic; ui logic; browser code; click handler"),
        new("Data action", "logic-rules#action-types", "data action", "custom fetch; load from server"),
        new("Service action", "architecture-rules#dependencies", "service action",
            "microservice; remote call; internal api; rpc"),
        new("Function", "logic-rules#action-types", "function",
            "helper function; utility function; pure function; computed value"),
        new("If and Switch", "spec#actions-and-flow-nodes/if", "If Switch condition",
            "if else; conditional; case statement"),
        new("For Each", "spec#actions-and-flow-nodes/foreach", "For Each Current",
            "loop; iterate; for loop; foreach; each item"),
        new("Assign", "spec#actions-and-flow-nodes/assign", "Assign", "set variable; assignment"),
        new("Default value", "spec#data-model/variable", "default Variable literal",
            "default value; initial value; preset value"),
        new("Exception handler", "logic-rules#exceptions", "exception handler onException AllExceptions",
            "try catch; catch error; error handling; crash; error page; friendly message; global error; fails; failure"),
        new("Raise exception", "spec#actions-and-flow-nodes/raiseexception", "Raise Exception user exception",
            "throw; throw error; custom error"),
        new("Expressions", "logic-rules#expressions", "expression",
            "formula; inline code; string concatenation; concatenate"),
        new("Date functions", "logic-rules#built-in-functions/date", "CurrDate AddDays DiffDays",
            "now; today; current date; date difference; add days"),
        new("Format functions", "logic-rules#built-in-functions/format", "FormatCurrency FormatDecimal",
            "currency; number format; format number; money"),
        new("JavaScript node", "spec#actions-and-flow-nodes/javascript", "JavaScript",
            "custom js; run javascript; js code"),
        new("Script element", "best-practices#javascript-and-css", "Script requiredScripts",
            "javascript library; js library; npm package; third party script; cdn"),
        new("Message node", "spec#additional-flow-nodes/message", "Message",
            "toast; snackbar; feedback message; flash message"),
        new("Download", "spec#additional-flow-nodes/download", "Download", "file download; export file"),
        new("Excel", "spec#additional-flow-nodes/recordlisttoexcel", "Excel", "csv; spreadsheet; xlsx"),
        new("Logging", "troubleshooting#symptoms-in-the-running-app/youneedatrace", "LogMessage",
            "logging; console log; debug print; trace"),
        // UI
        new("Screen", "ui-reactive#screens-and-blocks", "screen", "page; view; route; web page"),
        new("Block", "ui-reactive#screens-and-blocks", "block",
            "component; partial view; web component; user control"),
        new("Screen inputs", "spec#reactive-ui-and-mobile-ui/screenblock", "input parameters",
            "query string; url parameter; route parameter; props"),
        new("Block events", "ui-reactive#block-communication", "event triggerEvent",
            "emit; notify parent; child to parent; output event"),
        new("Lifecycle events", "ui-reactive#lifecycle", "OnInitialize OnReady OnRender OnAfterFetch OnDestroy",
            "page load; mount; useeffect; componentdidmount; unmount; screen opens; page opens; when the screen loads"),
        new("Popup", "ui-reactive#popups", "Popup",
            "modal; dialog; small window; overlay window; lightbox"),
        new("Form validation", "ui-reactive#forms-and-validation", "Form Valid ValidationMessage mandatory",
            "required fields; required field; form errors; input validation; field validation"),
        new("Input widget", "spec#reactive-ui-and-mobile-ui/widget", "Input widget",
            "text box; textbox; input field; text field"),
        new("Dropdown", "recipe:dropdown-from-static", "Dropdown", "select box; combo box; picklist; select list"),
        new("Table and List widgets", "ui-reactive#tables-lists-sorting-paging", "Table List TableRecords",
            "grid; data grid; datatable; html table; repeater"),
        new("Button and Link", "spec#reactive-ui-and-mobile-ui/widget", "Button Link onClick",
            "hyperlink; anchor tag; submit button"),
        new("Destination", "spec#actions-and-flow-nodes/destination", "Destination screen input",
            "navigate; redirect; go to page; go to screen; open screen; routing"),
        new("Layout", "ui-reactive#layouts-themes-and-css", "layout LayoutTopMenu",
            "master page; page template; header footer; page shell"),
        new("Theme and CSS", "ui-reactive#layouts-themes-and-css", "theme CSS Style Classes",
            "stylesheet; css class; styling; look and feel; css variables; theme colors; design tokens"),
        new("Responsive", "ui-reactive#responsive", "responsive phone tablet",
            "mobile view; media query; breakpoint; small screen"),
        new("Accessibility", "ui-reactive#accessibility-musts", "accessibility aria",
            "screen reader; a11y; wcag; keyboard navigation; alt text"),
        new("Wizard", "osui-patterns#patterns/wizardwizarditem", "Wizard",
            "stepper; multi step; several steps; step by step"),
        new("Tabs", "osui-patterns#patterns/tabstabsheaderitemtabscontentitem", "Tabs", "tab bar; tab control"),
        new("Empty state", "osui-patterns#patterns/blankslate", "BlankSlate empty",
            "no results; nothing found; empty list; zero state"),
        new("Loading state", "recipe:loading-empty-error-states", "IsDataFetched loading",
            "spinner; loader; skeleton; loading indicator"),
        new("Charts", "osui-patterns#patterns/columnchartbarchartlinechartareachartpie", "chart",
            "graph; plot; bar chart; pie chart; diagram"),
        new("Date picker", "osui-patterns#patterns/datepicker", "DatePicker", "calendar; date input; date field"),
        new("Upload", "spec#reactive-ui-and-mobile-ui", "Upload Binary", "file upload; file input; attach file"),
        new("Images", "spec#copy-translations-resources-and-folders/images", "image images", "picture; photo; logo"),
        new("Notification pattern", "osui-patterns#patterns/notification", "Notification", "toast; snackbar; banner"),
        new("Translations", "spec#copy-translations-resources-and-folders/translations",
            "translations locales translate",
            "language; i18n; localization; localisation; multilingual; another language"),
        new("Client variables", "spec#module-variables-and-system-events", "clientVariables client variable",
            "local storage; localstorage; remember; across screens; global state; app state"),
        new("Session variables", "spec#module-variables-and-system-events", "sessionVariables session variable",
            "session; session state"),
        new("Site property", "spec#platform-elements/siteproperties", "site property",
            "config setting; configuration; env variable; environment variable; app setting; feature flag; each environment; per environment; different environments"),
        // Security
        new("Roles", "security#screens-and-roles", "role CheckRole",
            "permission; user group; authorization; access control; rbac; admin only; only managers; only admins; who can open; who can see"),
        new("Screen access", "spec#platform-elements/screenaccess", "Anonymous Registered access",
            "public page; login required; without login; guest"),
        new("User identity", "security#user-identity", "GetUserId user",
            "logged in user; current user; signed in user; who is logged in; user id"),
        new("Secrets", "security#secrets", "secret site properties",
            "api key; password; credentials; connection string"),
        new("SQL injection", "security#sql-and-output", "SQL injection EncodeSql expandInline",
            "sanitize input; escape sql; injection"),
        new("Escaping", "security#sql-and-output", "EncodeHtml SanitizeHtml escape",
            "xss; cross site scripting; html injection; sanitize html"),
        // Integrations
        new("Consumed REST", "rest#consumed-apis", "consumed REST restClients",
            "call external api; external api; web service; http client; axios; third party api; consume api"),
        new("Exposed REST", "rest#exposed-apis", "exposed REST restServices",
            "endpoint; our api; expose api; webhook; public api"),
        new("JSON", "rest#json-types", "JSON", "serialize; deserialize; parse json"),
        new("Email", "processes-timers-email#email-reactive-and-mobile", "email sendEmail", "send mail; smtp; mail"),
        new("References", "key:references", "references producer", "import module; dependency; shared module"),
        // Processes
        new("Timer", "processes-timers-email#timers", "timer schedule Wake",
            "cron; scheduled job; background job; batch job; nightly; recurring task; background; async; later"),
        new("Process", "processes-timers-email#processes-bpt", "process BPT activity",
            "workflow; bpm; approval flow; state machine; long running; approve request; approved by; several approvals"),
        new("Human activity", "spec#platform-elements/humanactivity", "human activity Taskbox",
            "task inbox; approval task; manual step; user task"),
        // Architecture
        new("Layers", "architecture-rules#layers", "layer Core Foundation",
            "split into modules; module structure; architecture; tiers; monolith"),
        new("Core widgets", "architecture-rules#naming-suffixes", "_CW Core Widgets",
            "reusable ui; shared blocks; shared components; ui library; design system"),
        new("Library module", "architecture-rules#module-kinds/library", "Library",
            "shared library; utility module; common module"),
        new("Reference rules", "architecture-rules#reference-rules", "cycle upward reference",
            "circular dependency; circular reference; dependency cycle"),
        // Tools
        new("Publish", "troubleshooting#publish-and-service-studio", "publish", "deploy; compile; release"),
        new("LifeTime", "troubleshooting#lifetime", "LifeTime deployment",
            "ci cd; pipeline; promote; production deploy; environments"),
        new("Testing", "testing", "BDDFramework test", "unit test; automated test; test case; tdd; integration test"),
        new("UI check", "ui-checklist#the-loop", "browser page screenshot", "see the ui; visual check; screenshot"),
        new("Mobile and offline", "best-practices#mobile", "Mobile offline sync",
            "offline mode; native app; pwa; sync data; no internet; without internet; no connection"),
        new("Traditional to Reactive", "traditional-to-reactive", "Traditional Web Reactive",
            "migrate; legacy; convert screen"),
        new("Caching", "troubleshooting#symptoms-in-the-running-app/ascreenisslow", "cache caching Cache In Minutes",
            "cache result; in memory; keep result; memoize; cached data"),
        new("Performance", "troubleshooting#symptoms-in-the-running-app/ascreenisslow", "slow server calls",
            "slow page; slow screen; lag"),
    ];

    public int GetKindRank(string kind) => kind switch
    {
        "key" => 5,
        "warning" => 4,
        "spec" => 3,
        "recipe" => 2,
        _ => 1,
    };

    public IReadOnlyList<SearchDocument> BuildGlossaryDocuments(IReadOnlyDictionary<string, SearchDocument> targets)
    {
        var list = new List<SearchDocument>();
        foreach (var rule in Concepts)
        {
            if (!targets.TryGetValue(rule.TargetId, out var target))
            {
                continue;
            }

            var words = string.Join(
                ", ",
                rule.EverydayPhrases.Split(
                    ';',
                    StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            list.Add(new SearchDocument
            {
                Id = "glossary:" + TextAnalyzer.Norm(rule.Concept),
                Kind = target.Kind,
                Title = rule.Concept,
                Open = target.Open,
                Parent = target.Id,
                TitleIsName = false,
                Keys = words,
                Body = $"OutSystems calls {words}: {rule.Concept} ({rule.Adds}).",
            });
        }

        return list;
    }
}
