using System.Text.Json;
using System.Text.RegularExpressions;

namespace OmlCli.Shared.Checks;

// The `oml check` rule catalog and its input checks (arguments, outputs, rules file, baseline). No model types:
// the launcher compiles this file too.
// Severities are oml's own defaults: the OutSystems docs publish no severity per pattern.
// aiMentorName is the AI Mentor / Architecture Dashboard pattern name only where the meaning is the same; never a
// guess.
static class CheckCatalog
{
    internal sealed record Rule(string Id, string Category, Severity Severity, string Title, string Detail, string Fix,
        string AiMentorName, bool Enabled = true, Dictionary<string, int>? Options = null, bool SeveralModules = false)
    {
        // Enabled is the rule's own choice (false: noisy by design). A rule outside Classic is off by default
        // whatever Enabled says, so a new rule needs no extra step to be off: --all-rules or "allRules": true in the
        // rules file turns on every rule with Enabled.
        internal bool Default => Enabled && Classic.Contains(Id);
    }

    // The 36 rules of oml 2.2.2. Their defaults never change; every other rule is off by default.
    internal static readonly HashSet<string> Classic = new(StringComparer.Ordinal)
    {
        "aggregate-unlimited",
            "sql-unlimited",
            "sql-column-order",
            "query-in-loop",
            "server-call-in-client-loop",
            "multiple-server-calls",
        "server-call-in-client-event",
            "large-session-variable",
            "render-assign",
            "self-refreshing-aggregate",
            "site-property-update",
        "timer-long-timeout",
            "anonymous-screen-server",
            "registered-screen",
            "escape-content-off",
            "sql-expand-inline",
            "sql-expand-inline-input",
        "getuserid-client",
            "getuserid-block-argument",
            "site-property-secret",
            "client-variable-secret",
            "rest-no-auth",
            "public-entity-writable",
        "long-flow",
            "deep-nesting",
            "duplicated-flow",
            "missing-description",
            "unused-action",
            "unused-query",
            "upward-reference",
        "side-reference-enduser", "cycle", "core-ui", "foundation-business", "large-module", "unused-public",
    };

    const string Perf = "Performance", Sec = "Security", Maint = "Maintainability", Arch = "Architecture";

    internal static readonly Rule[] All =
    [
        new("aggregate-unlimited", Perf, "high", "Screen aggregate without Max. Records",
            "An aggregate that runs for a screen or block has no Max. Records. It can fetch every row of the tables and slow the page as the data grows.",
            "Set Max. Records to the number of rows the screen shows (or one page), and use paging for more.",
                "Unlimited records in Aggregate"),
        new("sql-unlimited", Perf, "medium", "Screen SQL query without a row limit",
            "A SQL query that runs for a screen or block has no Max. Records and no row limit (TOP, LIMIT, FETCH FIRST or ROWNUM) in its statement. It can return every row as the data grows.",
            "Set Max. Records to the rows the screen shows. Better, also limit the rows in the statement itself (for example SELECT TOP (50)), so the database does not prepare rows that the screen never uses.", "Unlimited records in SQL query"),
        new("sql-column-order", Maint, "high", "SQL columns do not match the output attributes",
            "A SQL query's SELECT columns fill its output attributes by position; aliases do not matter, and Service Studio does not compare them. Here the number of columns differs from the number of attributes, or a column has the name of another attribute. A wrong count fails at run time with 'Error executing query'; two swapped columns of one type return wrong data.",
            "Select the columns in the order of the output's attributes, or use {Entity}.* for an entity output.", ""),
        new("query-in-loop", Perf, "high", "Aggregate or SQL query inside a loop",
            "A query runs once for every iteration of a For Each. The number of database calls grows with the list.",
            "Fetch the data once before the loop, with a join or a filter on all keys, and match the rows in memory.",
                "Aggregate or SQL query inside a cycle"),
        new("server-call-in-client-loop", Perf, "high", "Server request inside a client loop",
            "Service Studio reports a server request inside a For Each of a client flow (its warning IteratedServerInteraction). Each iteration is a separate request to the server.",
            "Send the whole list to one server action, or fetch all data in one aggregate, and loop on the server.",
                ""),
        new("multiple-server-calls", Perf, "medium", "Several server requests in one client action",
            "Service Studio reports that a client flow calls the server more than once on one path (its warning ConsecutiveServerInteractions). Each request adds a network round trip.",
            "Move the calls into one server action that does all the work and returns what the screen needs.",
                "Multiple server requests inside Client Actions"),
        new("server-call-in-client-event", Perf, "high", "Server request in a screen lifecycle event",
            "An OnInitialize, OnReady, OnRender or OnAfterFetch handler calls the server. The screen waits for the request, or repeats it on each render.",
            "Fetch the data with screen aggregates or data actions, which run in parallel, and keep event handlers on the client.", "Server requests in client events"),
        new("large-session-variable", Perf, "medium", "Session variable with a record or list type",
            "A session variable holds a record or a list. The session is stored in the database and read on every request, so large values slow every page.",
            "Keep only identifiers or small basic values in session variables and fetch the rest when needed.",
                "Large Session Variable"),
        new("render-assign", Perf, "medium", "OnRender changes screen data",
            "Service Studio reports that the OnRender handler of a screen or block changes its data (its warning ClientActionWithModelAssignmentOnLifecycleEvent). Each change renders the screen again, which runs the handler again, so it can loop without end. A one-time flag guarded by an If is also reported.",
            "Change the data in OnInitialize, in OnAfterFetch or in the action of a user event. Keep OnRender for work that changes no screen or block data.", ""),
        new("self-refreshing-aggregate", Perf, "medium", "On After Fetch refreshes its own source",
            "Service Studio reports that the On After Fetch handler of an aggregate refreshes that same aggregate (its warning SelfRefreshingAggregate). Each refresh runs the handler again, so it can loop without end.",
            "Remove the refresh from the handler. To load more data after a fetch, refresh a local storage aggregate, or merge the server fetches into one data action.", ""),
        new("site-property-update", Perf, "medium", "Site property changed in logic",
            "An Assign writes a site property. Each change clears the module cache and makes the next requests slower.",
            "Keep values that change at runtime in an entity. Use site properties for settings that rarely change.",
                "Site property update"),
        new("timer-long-timeout", Perf, "medium", "Timer with a long timeout",
            "A timer may run longer than the limit, and its action does not call Wake<Timer> to continue in a new run. Long timers hold one of the few timer slots of a front-end server and are restarted from the start after a failure.",
            "Process the data in batches and stop before the timeout, then wake the timer again to continue.",
                "Avoid long-running Timers",
            Options: new() { ["maxMinutes"] = 30 }),
        new("anonymous-screen-server", Sec, "high", "Anonymous screen calls the server",
            "A screen that anonymous users can open has server aggregates, data actions or server action calls. Each one is a public endpoint that anyone can call with any input.",
            "Remove Anonymous access unless the screen must be public. On public screens, call only server logic that checks its inputs and returns no private data.",
            "Automatically generated publicly exposed REST endpoint"),
        new("registered-screen", Sec, "low", "Screen open to every registered user",
            "A screen allows the Registered role. Any user signed in to any application of the same environment can open it, not only the users of this application.",
            "Use custom roles for screens with private data, and turn off Registered.",
                "Avoid setting Registered Roles to access Screens",
                Enabled: false),
        new("escape-content-off", Sec, "high", "Expression shows unescaped input",
            "Service Studio reports HTML injection on an Expression whose Escape Content is No (its warning HTMLInjection): the value is not fixed text and not inside one of the Encode functions, and it is written into the page as HTML. Traditional Web only.",
            "Set Escape Content to Yes. If the value must be HTML, pass it through SanitizeHtml (Sanitization extension) or EncodeHtml.", "JavaScript or HTML injection"),
        new("sql-expand-inline", Sec, "medium", "SQL parameter with Expand Inline",
            "Service Studio warns that a SQL parameter with Expand Inline set to Yes gets a value that is not a fixed text, so the value becomes part of the SQL text (its SQLInjection warnings). A value that contains user input allows SQL injection.",
            "Use a normal parameter. If you must build SQL text, use only fixed values chosen in logic, EncodeSql, or the BuildSafe_InClause functions.", ""),
        new("sql-expand-inline-input", Sec, "high", "Expand Inline SQL parameter fed by input",
            "The same Service Studio warning, and the value names a screen input or variable, or an input of a public action, service action or exposed REST method, outside EncodeSql and BuildSafe_ functions. A caller can change that value and inject SQL.",
            "Use a normal parameter, or map the input to a fixed list of allowed SQL texts in logic before the query.",
                "Vulnerable SQL injection"),
        new("getuserid-client", Sec, "high", "GetUserId() from the client sent to the server",
            "A client flow passes GetUserId() itself (or a variable assigned GetUserId()) as an argument of a server call. The client can change that value, so the server may act for another user.",
            "Call GetUserId() inside the server action or aggregate filter instead of passing it from the client.",
                "Insecure usage of GetUserId function on client context"),
        new("getuserid-block-argument", Sec, "high", "GetUserId() passed to a block",
            "A block instance gets GetUserId() itself as an input. Block inputs are client values that a user can change.",
            "Read the user inside the server logic that needs it, not from a block input.",
                "Insecure usage of GetUserId in client block parameters"),
        new("site-property-secret", Sec, "high", "Secret-looking site property not marked Secret",
            "A Text site property has a name like password, token, secret, key or connection string, but Is Secret is No. Its value is shown in clear text in Service Center.",
            "Set Is Secret to Yes (needs Platform Server 11.25.0 or later), or keep the value in a secure store.",
                "Exposed secrets in site properties"),
        new("client-variable-secret", Sec, "medium", "Secret-looking client variable",
            "A Text client variable has a name like password, token, secret, key or connection string. Client variables are kept in the browser: the user can read and change them, and apps with the same user provider share them.",
            "Keep secrets on the server, in a secret site property or an entity, and use them only in server logic.",
                ""),
        new("rest-no-auth", Sec, "low", "Exposed REST API without authentication",
            "An exposed REST API has Authentication set to None. This is often correct when an API gateway (for example Kong) does the authentication, so the rule is off by default.",
            "Turn this rule on only when your APIs must authenticate in OutSystems. Then use Basic or Custom authentication.", "Exposed REST services are not secured", Enabled: false),
        new("public-entity-writable", Arch, "medium", "Public entity is not read-only",
            "A public entity has Expose Read Only set to No. Consumer modules can create, change and delete its records, so the owner module cannot protect its rules.",
            "Set Expose Read Only to Yes and offer public server or service actions for changes.",
                "Public Entities aren't read-only"),
        new("long-flow", Maint, "low", "Long flow without comments",
            "A flow has many nodes and no comment. Long flows are hard to read, test and change.",
            "Split the flow into smaller actions with clear names, or add comments that explain each part.",
                "Long undocumented flow",
            Options: new() { ["maxNodes"] = 40, ["maxScreenNodes"] = 20 }),
        new("deep-nesting", Maint, "low", "Deeply nested flow",
            "A flow has branches and loops nested deeper than the limit. Deep nesting is hard to follow and to test.",
            "Move inner branches into separate actions, or check exit conditions early.", "", Options: new()
            {
                ["maxDepth"] = 4
            }),
        new("duplicated-flow", Maint, "low", "Duplicated flow",
            "Two or more flows have the same nodes, connections and expressions. A fix in one copy is easy to miss in the others.",
            "Keep one action and call it from the other places.", "Duplicated Code", Options: new()
            {
                ["minNodes"] = 5
            }),
        new("missing-description", Maint, "low", "Public element without description",
            "The module, a public element or a parameter of a public action has no description. Consumers do not know what it does or what to pass.",
            "Write a short description: what it does, and what each parameter means.",
                "Missing descriptions on public element or parameter",
            Options: new() { ["allNames"] = 0, ["attributes"] = 0 }),
        new("unused-action", Maint, "low", "Unused action",
            "Service Studio reports an action that is never used in this module.",
            "Delete it, or make it public (ask the user: rule 7).", "Unused Actions in Module"),
        new("unused-query", Maint, "low", "Unused aggregate or SQL query",
            "Service Studio reports an aggregate or SQL query whose result is never used. It still runs and reads the database.",
            "Delete the query, or use its result.", "Unused Aggregate or SQL Query"),
        // Service Studio's other warnings (CheckRulesStudio.cs). Studio has no pattern name for them: aiMentorName is
        // empty unless the Code Quality page names the same pattern.
        new("entity-action-in-loop", Perf, "low", "Entity action inside a loop",
            "A Create, Update, Delete or Get entity action of a database entity runs in the body of a For Each. It makes one database call for every iteration, and the number of calls grows with the list.",
            "Collect the records first and write them with one SQL query, or fetch all rows with one aggregate and a filter on all keys.", ""),
        new("js-node-too-large", Perf, "medium", "JavaScript node with a large amount of code",
            "Service Studio reports a JavaScript node whose code is so large that it probably holds a library (its warning JSNodeTooLarge). The code is part of the module and is sent with every page that needs it.",
            "Add the library as a Script element (a resource of the module) and call it from a small JavaScript node.",
                ""),
        new("javascript-injection", Sec, "high", "Value reaches JavaScript unescaped",
            "Service Studio reports JavaScript injection (its warning JavascriptInjection): a value that a user can change becomes part of JavaScript code that runs in the page.",
            "Pass the value as an input of the JavaScript node, or put it through EncodeJavaScript, instead of joining it into the script text.", "JavaScript or HTML injection"),
        new("ldap-filter-injection", Sec, "high", "Value reaches an LDAP filter unescaped",
            "Service Studio reports LDAP filter injection (its warning LdapFilterInjection): a value that a user can change becomes part of an LDAP search filter.",
            "Escape the value for LDAP filters before it joins the filter, or match it against a fixed list.", ""),
        new("empty-exception-handler", Maint, "medium", "Exception handler that does nothing",
            "An exception handler goes straight to an End. The error is swallowed: it is not logged, shown or raised again, and the flow goes on as if nothing went wrong.",
            "Log the error, show a message, or raise it again. If ignoring it is right, add a comment that says why.",
                ""),
        new("deprecated-feature", Maint, "low", "Deprecated Service Studio feature",
            "Service Studio reports a deprecated feature: an old jQuery version, the SQL or JavaScript literal verification, the theme error handler or the session exception message.",
            "Move to the current feature that Service Studio's message names.", ""),
        new("lifecycle-screen-data", Maint, "low", "Lifecycle handler reads data that may not be fetched yet",
            "Service Studio reports that OnInitialize or OnReady reads the result of a screen aggregate or data action, or a variable used by one, when the data may not be available yet (its Coherence Suggestion).",
            "Read the data in the OnAfterFetch of the aggregate or data action, and assign filter variables in OnInitialize.", ""),
        new("orphan-argument", Maint, "medium", "Value for an input or event that does not exist",
            "Service Studio reports a value for an input, an event handler or a placeholder that the element no longer has (its warnings UnusedArgument and UnusedEventHandler). The value is lost.",
            "Fix the name of the input or event, or remove the value.", ""),
        new("unused-variable", Maint, "low", "Unused local variable",
            "Service Studio reports a local variable that is never read or written (its warning UnusedElement).",
            "Delete the variable.", ""),
        new("unused-parameter", Maint, "low", "Unused input or output parameter",
            "Service Studio reports an input or output parameter that nothing in a private action uses (its warning UnusedElement). Parameters of public elements are left out: other modules may use them.",
            "Delete the parameter and the values passed for it. Check the callers first.", ""),
        new("unused-structure", Maint, "low", "Unused structure",
            "Service Studio reports a private structure that nothing in the module uses (its warnings UnusedElement and UnusedCustomStructure).",
            "Delete the structure.", ""),
        new("unused-resource", Maint, "low", "Unused resource",
            "Service Studio reports a private resource that nothing in the module uses (its warning UnusedResource). It still grows the module.",
            "Delete the resource.", ""),
        // The single-module Code Quality patterns that read the model (CheckRulesCodeQuality.cs). Thresholds that the
        // Code Quality page does not publish are oml's own: each Detail says which and why.
        new("anonymous-screen", Sec, "low", "Screen open to Anonymous users",
            "A screen allows the Anonymous role, so anyone can open it without signing in. Unlike anonymous-screen-server, it does not need a server call. Sign-in and landing screens must be public, so the rule is off by default.",
            "Turn Anonymous off unless the screen must be public, and use a role for the rest.",
                "Avoid setting Anonymous Roles to access Screens",
                Enabled: false),
        new("anonymous-screen-system-entity", Sec, "high", "Anonymous screen reads a system entity",
            "A screen that Anonymous users can open has an aggregate on a system entity such as User. The screen's data can show account data to anyone.",
            "Read only the attributes the screen needs through a server action that checks who asks, or remove Anonymous from the screen.", "Screen aggregates exposing system entities on anonymous screens"),
        new("registered-screen-system-entity", Sec, "medium", "Registered screen reads a system entity",
            "A screen open to every registered user has an aggregate on a system entity such as User. Any signed-in user of the environment can then reach account data.",
            "Use a custom role for the screen, and read only the attributes it needs.",
                "Screen aggregates exposing system entities on registered screens"),
        new("visible-disabled-button", Sec, "low", "Visible button that can be disabled",
            "A visible Button has an Enabled value other than True. Disabling a button hides nothing from the page's user: the request behind it can still be sent. Many forms disable buttons on purpose, so the rule is off by default.",
            "Check the permission again in the action that the button runs, and hide the button for users who may not use it.", "Visible disabled button", Enabled: false),
        new("reminder-comment", Maint, "low", "Reminder comment",
            "A comment is marked as a reminder (Is Reminder = Yes): a TODO that stays in the module.",
            "Do the work and delete the comment, or write the task in your tracker and turn the reminder off.",
                "Reminder comments"),
        new("constant-condition", Maint, "medium", "If or Switch with a fixed True or False",
            "An If or a Switch condition is the literal True or False, so one branch never runs and the other always does.",
            "Remove the node and keep the branch that runs, or use the condition that was meant.", "Unreachable logic"),
        new(
            "public-action-transaction",
            Maint,
            "low",
            "Public action that commits or aborts the transaction without saying so",
            "A public server or service action calls CommitTransaction or AbortTransaction, and its description does not contain the word transaction. A caller does not know that the action ends its own transaction.",
            "Write in the description that the action commits or aborts the transaction, or remove the call.",
                "Unidentified public action managing transaction"),
        new("too-much-disabled-code", Maint, "low", "Many disabled elements",
            "The module has more disabled flow nodes than the limit. Code Quality gives no number; 10 is oml's limit: a few disabled nodes while testing are normal, a dozen is code kept instead of deleted.",
            "Delete the disabled elements that are no longer needed (the history keeps them).",
                "Too much disabled code",
                Options: new() { ["maxDisabled"] = 10 }),
        new("count-empty-test", Perf, "medium", "Query .Count compared with 0",
            "An expression compares the .Count of an aggregate with 0 to see whether it returned rows. Count is the number of rows without Max. Records, so it can run a second query on the database.",
            "Test <Aggregate>.List.Empty instead.", "Inefficient empty list test"),
        new("sql-count", Perf, "medium", "Count read on a SQL query",
            "An expression reads .Count of a SQL query. Service Studio runs the whole query again to count its rows.",
            "Count the rows in a second SQL query (SELECT COUNT(*)), or use List.Length when the list is all you need.",
                "Inefficient query count"),
        new("server-timeout-long", Perf, "medium", "Long server request timeout",
            "The module, a data action or a server action call has a server request timeout above the limit (10 seconds is the platform default and Code Quality's limit). The user waits that long before an error.",
            "Keep the default, and move long work to a timer or a process that the screen polls.",
                "Long server requests timeout",
                Options: new() { ["maxSeconds"] = 10 }),
        new("chained-aggregates", Perf, "medium", "Aggregate that filters on another aggregate's result",
            "An aggregate uses the result of another aggregate of the same screen or flow in its filter or join. That is two database requests where one join does the same.",
            "Add the source of the first aggregate as a join to the second one.", "Sequence of connected Aggregates"),
        new("inline-css", Maint, "low", "Inline CSS style",
            "A widget sets the style attribute to fixed CSS text. The style cannot be reused, changed in one place or overridden by the theme. A style built from variables or inputs (a computed width or background) cannot be a class, so it is left out.",
            "Move the rules into a style class of the screen, block or theme, and set the Style property.",
                "Inline CSS style"),
        new("screen-css", Maint, "low", "CSS in a screen or block style sheet",
            "A screen or block has its own style sheet. It loads only with that element, and cannot be shared or checked with the theme.",
            "Move the rules into the theme's style sheet.", "CSS in the screen's style sheet"),
        new("large-image", Perf, "medium", "Large image",
            "An image of the module is larger than the limit in bytes (150 KB in a Mobile module, 500 KB elsewhere), or wider or taller than 1024 pixels. Large images slow every page and the app download.",
            "Resize and compress the image, or use a vector image.", "Large image", Options: new()
            {
                ["maxKbMobile"] = 150,
                ["maxKbWeb"] = 500,
                ["maxPixels"] = 1024
            }),
        new("large-resource", Perf, "medium", "Large resource",
            "A resource file of the module is larger than the limit (150 KB in a Mobile module, 500 KB elsewhere). It grows the module and its download.",
            "Compress the file, host it outside the module, or load it on demand.", "Large resource", Options: new()
            {
                ["maxKbMobile"] = 150,
                ["maxKbWeb"] = 500
            }),
        new("viewstate-query-data", Perf, "medium", "Screen action reads query data from the preparation",
            "A Traditional Web screen action reads the result of a query of the screen's preparation. The page keeps that result in its ViewState, which travels with every request.",
            "Query again in the screen action, with the key that it needs, or keep only the identifiers.",
                "Query data in ViewState"),
        new("viewstate-large-input", Perf, "medium", "Screen action reads a record or list input or local variable",
            "A Traditional Web screen action reads an input or local variable of the screen that holds a record or a list. The page keeps it in its ViewState, which travels with every request.",
            "Keep only an identifier and fetch the data again, or clear the variable when the page no longer needs it.",
                "Large input parameter or local variable in ViewState"),
        new("inline-javascript", Sec, "medium", "Expression that writes script into the page",
            "An Expression with Escape Content = No holds <script or javascript: in its value. The script runs in the page and mixes code with markup.",
            "Use a JavaScript node or a Script element of the module, and call it from a screen event.",
                "Inline JavaScript"),
        new("local-fetch-lifecycle", Perf, "low", "Local storage fetch in a lifecycle event",
            "A Mobile screen or block handler for OnInitialize, OnReady or OnRender reads or writes local storage. The screen waits for the device database before it shows.",
            "Use a screen aggregate on local storage, which runs in parallel and shows the screen first.",
                "Non-optimized local data fetch"),
        new("sync-direct-call", Perf, "medium", "OfflineDataSync called directly",
            "A client action calls OfflineDataSync itself and waits for it. The user waits for the whole synchronization.",
            "Call TriggerOfflineDataSync, which starts it in the background, and update the screen in OnSyncComplete.",
                "No asynchronous offline sync"),
        new("complex-splash-screen", Perf, "medium", "Splash screen with server calls or many blocks",
            "The splash screen of a Mobile module uses the server, or holds more blocks than the limit (3 is oml's limit: Code Quality gives none, and a splash screen should show a logo and a spinner). Everything on it delays the first screen.",
            "Keep the splash screen to a logo and a spinner, and move the work to the home screen.",
                "Complex splash screen",
                Options: new() { ["maxBlocks"] = 3 }),
        // oml's own best practices (CheckRulesPractice.cs, skill/reference/best-practices.md). Neither Studio nor Code
        // Quality names them, so aiMentorName is empty. Thresholds are oml's own: each Detail says which and why.
        new("get-entity-few-attributes", Perf, "low", "Get<Entity> that is used for a few attributes",
            "A Get<Entity> action reads every column of the record, and the flow then uses only a few attributes of the result (2 or fewer is oml's limit: the cost is real when the entity has many columns, so entities with fewer than 6 attributes are left out).",
            "Use an aggregate filtered by the Id, and read only the attributes it returns.", "",
            Options: new() { ["maxAttributes"] = 2, ["minEntityAttributes"] = 6 }),
        new("delete-then-create", Maint, "low", "Record deleted and created again",
            "A flow deletes one record of an entity and, after it and outside any loop, creates a record of the same entity. Two writes and a new Id where an Update keeps the record and its references. Deleting the old rows of a list in a loop and creating new ones is a reload and is left out.",
            "Use Update or CreateOrUpdate, and keep the record.", ""),
        new("output-entity-records", Perf, "low", "Action that returns entity records",
            "A server or service action has an output of an entity's record type or list. The caller gets every column, also when it needs few, and the action's contract follows the entity's columns.",
            "Return a structure with the attributes that the caller needs, or put the aggregate where its result is used.", ""),
        new("reference-attribute-name", Maint, "low", "Reference attribute whose name does not end with Id",
            "An attribute that references another entity (an Identifier type) has a name that does not end with Id. The name then reads like the record, not its key. Names that end with By (CreatedBy, UpdatedBy) are the usual audit attributes and are left out.",
            "Rename the attribute, for example Customer to CustomerId.", ""),
        new("timer-action-name", Maint, "low", "Timer action not named Timer_*",
            "The server action that a timer runs does not start with Timer_, so it is not found as a timer's action in the list of actions.",
            "Rename the action to Timer_<Name>.", ""),
        new("preparation-query-in-if", Perf, "low", "Query in an If branch of a preparation",
            "A Traditional Web preparation fetches data only in a branch of an If or Switch. The page then has data in some requests and not in others, and the ViewState keeps it.",
            "Fetch the data always and filter it, or assign locals in the branch instead of querying.", ""),
        new("screen-input-sensitive-name", Sec, "medium", "Screen input with a sensitive name",
            "A screen has an input whose name says password, token, secret, key or connection string. Screen inputs can show in the URL, in the browser history and in logs.",
            "Keep the value on the server and pass an identifier, or read it again where it is needed.", ""),
        new("image-without-size", Perf, "low", "Image widget without width or height",
            "An Image widget has no width or no height (a width in the style also counts; an image with a style class is left out, because the class usually sets the size). The page jumps when the image has loaded.",
            "Set width and height to the size that the image is shown at.", ""),
        new("positive-tabindex", Maint, "low", "Positive tabindex",
            "A widget sets tabindex to a number above 0. It takes the element out of the page's natural focus order and makes keyboard use hard to follow.",
            "Remove the tabindex, and set the focus order with the order of the widgets (0 or -1 are fine).", ""),
        new("js-dom-change", Maint, "low", "JavaScript changes the page's DOM or classes",
            "A JavaScript node adds, removes or changes elements, classes or styles of the page. The platform renders and updates that markup itself and can overwrite the change.",
            "Change classes with a Style Classes expression and values with widget properties; use a Script element with a public client action for what has no widget.", ""),
        // Reused from `oml architecture`; they need two or more input modules.
        new("upward-reference", Arch, "high", "A module references a higher layer",
            "A lower layer module uses a module of a higher layer. Lower layers then change with the upper ones and stop being reusable.",
            "Move the shared contract and implementation to a lower layer, or remove this dependency.",
                "",
                SeveralModules: true),
        new("side-reference-enduser", Arch, "high", "End-user modules reference each other",
            "An end-user module uses elements other than screens from another end-user module. This couples the user applications.",
            "Move the shared elements into a Core or Foundation module.", "", SeveralModules: true),
        new("cycle", Arch, "high", "Modules form a dependency cycle",
            "Modules depend on each other in a cycle. They cannot change or deploy independently.",
            "Move shared contracts to a lower module and remove one direction of the cycle.", "", SeveralModules: true),
        new("core-ui", Arch, "medium", "A Core module contains screens",
            "Screens in a Core module tie reusable business logic to one user interface.",
            "Move user screens into an end-user module.", "", SeveralModules: true),
        new("foundation-business", Arch, "medium", "A Foundation module owns business entities",
            "Non-static entities in a Foundation module tie technical utilities to business data.",
            "Move business entities into a Core module.", "", SeveralModules: true),
        new("large-module", Arch, "low", "A module has more than 150 actions, screens and entities",
            "A very large module is hard to understand and to change safely.",
            "Split independent responsibilities into smaller modules.", "", SeveralModules: true),
        new("unused-public", Arch, "low", "Public elements have no consumer in the input",
            "No other input module uses these public elements. Modules outside the input may still use them.",
            "Check other applications before you make unused elements private.", "", SeveralModules: true),
        // Code Quality's other Architecture patterns (CheckRulesArchitecture2.cs). Orchestration is a classification
        // (layers file value "Orchestration" or a module name ending in _Orch); an application is the .oap package or
        // oml-applications.json entry of a module.
        new(
            "orchestration-provides-services",
            Arch,
            "medium",
            "An Orchestration module provides services to modules that are not end-user",
            "A module classified as Orchestration has elements used by a module that is not an end-user module. Orchestration calls the layers below it; only end-user modules sit above it.",
            "Move the elements the other modules use into a Core module, and keep the orchestration for the end-user modules.", "Orchestration module providing services", SeveralModules: true),
        new(
            "orchestration-app-provides-services",
            Arch,
            "medium",
            "An Orchestration application provides services to applications that are not end-user",
            "An application whose modules are mostly Orchestration has elements used by another application that is not an end-user application. Needs applications (.oap packages or oml-applications.json) and two or more of them.",
            "Move the elements the other applications use into a Core application.",
                "Orchestration application providing services",
                SeveralModules: true),
        new(
            "enduser-app-provides-services",
            Arch,
            "high",
            "An end-user application provides services to other applications",
            "An application whose modules are mostly end-user has elements other than screens used by another application. Needs applications (.oap packages or oml-applications.json) and two or more of them.",
            "Move the shared elements into a Core or Foundation application.",
                "End-user application providing services",
                SeveralModules: true),
        new("core-app-used-by-foundation", Arch, "high", "A Foundation application uses a Core application",
            "An application whose modules are mostly Foundation uses a Core application. Foundation must not depend on business logic. Needs applications (.oap packages or oml-applications.json) and two or more of them.",
            "Move the shared contract into the Foundation application, or remove this dependency.",
                "Core application consumed by Foundations",
                SeveralModules: true),
        new("app-cycle", Arch, "high", "Applications form a dependency cycle",
            "Applications use each other in a cycle, through the references of their modules. They cannot be deployed or changed independently. Needs applications (.oap packages or oml-applications.json) and two or more of them.",
            "Move shared contracts into a lower application and remove one direction of the cycle.",
                "Cyclic references between applications",
                SeveralModules: true),
        new("core-sublayer-upward", Arch, "medium", "A Core services module uses a higher Core sublayer",
            "A Core module named *_CS (core services, the lowest Core sublayer) uses a Core module named *_BL, *_API, *_Sync or *_CW, which sit above it. Sublayers are read from these name suffixes only. Foundation sublayers are not checked: no order is published for them.",
            "Move what both need into the lower sublayer, or remove this dependency.",
                "Core module providing services to sublayers",
                SeveralModules: true),
        new("foundation-ui", Arch, "medium", "A Foundation module contains screens",
            "Screens in a Foundation module (named *_Lib, *_Th, *_Theme, *_Pat, *_Ext or *_Drv, or set in the layers file) tie technical utilities to one user interface. oml's core-ui covers Core modules.",
            "Move user screens into an end-user module.",
                "Foundation or Core module with screens",
                SeveralModules: true),
        // Mobile modules, from Code Quality's Mobile patterns and a heuristic. Thresholds are oml's own (Code Quality
        // gives none).
        new("mobile-mixed-local-server", Arch, "medium", "A Mobile module mixes local storage and server entities",
            "A Mobile module has both local storage entities and server entities (database). Client and server data and logic belong in separate modules, so each can be published and reused alone.",
            "Move the server entities into a Core service module and keep the local entities and their sync logic in the Mobile module.", "Client and server-side Entities and logic aren't isolated"),
        new("mobile-monolithic-ui", Arch, "low", "Mobile module with many screens and few blocks",
            "A Mobile module has more screens than the limit and its blocks are fewer than the share of screens (default 25 percent): screen content is not split into reusable blocks, so the module is hard to change and slow to publish.",
            "Move repeated screen content into blocks and split the screens by feature into smaller UI modules.",
                "Monolithic mobile UI module",
            Options: new() { ["maxScreens"] = 25, ["minBlockPercent"] = 25 }),
        new("mobile-local-entity-wide", Perf, "low", "Local storage entity with many attributes",
            "A local storage entity has more attributes than the limit (20 is oml's guess: Code Quality gives none). The device stores and syncs more than the offline screens usually need.",
            "Keep only the attributes the offline screens use, and store the rest on the server.",
                "Non-optimized local storage",
                Options: new() { ["maxAttributes"] = 20 }),
        // oml's own: a selection of attributes in a screen aggregate that the screen does not read. Code Quality has no
        // pattern for it, so aiMentorName is empty.
        new("aggregate-unused-attributes", Perf, "medium", "Screen aggregate with a selection of attributes the screen does not use",
            "A screen aggregate of a Reactive or Mobile module has its own selection of attributes (not the default), and the screen reads fewer attributes than the selection holds. The aggregate returns every selected attribute, used or not.",
            "Remove the attributes the screen does not use from the aggregate, or clear the selection (the default).", ""),
    ];
}

sealed class CheckInputError(string message) : Exception(message);

static class CheckInput
{
    internal sealed record RuleSetting(bool Enabled, Severity Severity, Dictionary<string, int> Options);
    internal sealed record Ignore(string Rule, string Pattern, Regex Match, string Reason);
    internal sealed record Settings(Dictionary<string, RuleSetting> Rules, List<Ignore> Ignores);
    internal sealed record Request(
        List<string> Sources,
        List<string> Apps,
        string? TeamLabel,
        string? Layers,
        string? Html,
        string? Json,
        string? RulesPath,
            string? BaselinePath,
            Severity? FailOn,
            string? InitRules,
            Settings Settings,
            Dictionary<string, int>? Baseline,
            bool Flat = true);

    // args[0] is "check".
    public static Request Parse(IReadOnlyList<string> args)
    {
        var sources = new List<string>();
        var apps = new List<string>();
        var singles = new Dictionary<string, string>();
        var init = false;
        var flat = false;
        var byRule = false;
        var allRules = false;
        for (var i = 1; i < args.Count; i++)
        {
            var option = args[i];
            if (option == "--init-rules") { init = true; continue; }
            if (option == "--all-rules") { allRules = true; continue; }
            // Flat (per finding) is the default shape; --by-rule groups the findings by rule. --flat is accepted and
            // changes nothing.
            if (option == "--by-rule") { byRule = true; continue; }
            if (option == "--flat") { flat = true; continue; }
            if (!option.StartsWith("--", StringComparison.Ordinal)
                && Path.GetExtension(option).Equals(".oml", StringComparison.OrdinalIgnoreCase))
            {
                sources.Add(option);
                continue;
            }
            if (option is not ("--in" or "--app" or "--rules" or "--baseline" or "--layers" or "--out" or "--json"
                or "--fail-on" or "--team-label")
                || i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new CheckInputError(
                    "check accepts <module.oml>, repeated --in <folder|file.oml|file.oap> and --app <Name>, --rules <oml-rules.json>, --baseline <old-check.json>, --layers <layers.json>, --out <report.html>, --json <report.json>, --fail-on high|medium|low, --by-rule, --all-rules, or --init-rules [--out <oml-rules.json>].");
            var value = args[++i];
            if (option == "--in") sources.Add(value);
            else if (option == "--app") apps.Add(value);
            else if (!singles.TryAdd(option, value)) throw new CheckInputError($"Duplicate option {option}.");
        }
        string? Full(string key) => singles.TryGetValue(key, out var v) ? Path.GetFullPath(v) : null;
        if (init)
        {
            if (flat || byRule || allRules || sources.Count > 0 || apps.Count > 0
                || singles.Keys.Any(k => k != "--out"))
                throw new CheckInputError("--init-rules accepts only --out <oml-rules.json>.");
            var target = Full("--out") ?? Path.GetFullPath("oml-rules.json");
            NewOutput(target);
            return new(sources, apps, null, null, null, null, null, null, null, target, ReadSettings(null), null);
        }
        if (sources.Count == 0)
            throw new CheckInputError("check requires a module .oml or --in <folder|file.oml|file.oap>.");
        Severity? failOn = null;
        if (singles.GetValueOrDefault("--fail-on") is { } failOnText)
            failOn = Severity.TryParse(failOnText, out var parsed)
                ? parsed
                : throw new CheckInputError("--fail-on must be high, medium or low.");
        var html = Full("--out");
        var json = Full("--json");
        if (html is not null && string.Equals(html, json, StringComparison.OrdinalIgnoreCase))
            throw new CheckInputError("HTML and JSON outputs must have different paths.");
        foreach (var path in new[] { html, json }.OfType<string>()) NewOutput(path);
        var layers = Full("--layers");
        if (layers is not null && !File.Exists(layers)) throw new CheckInputError($"Layers file not found: {layers}");
        var rules = Full("--rules");
        var baseline = Full("--baseline");
        return new(
            sources,
            apps,
            singles.GetValueOrDefault("--team-label"),
            layers,
            html,
            json,
            rules,
            baseline,
            failOn,
            null,
            ReadSettings(rules, allRules),
            ReadBaseline(baseline),
            Flat: flat || !byRule);
    }

    // Outputs are new files in an existing folder; both are checked before anything is read or written.
    internal static void NewOutput(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
            throw new CheckInputError(
                $"Output already exists: {path}. Use a new output path, or delete that file first.");
        var folder = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            throw new CheckInputError($"Output folder does not exist: {folder}");
    }

    // The team rules file: every rule is optional, so a file from an older oml still works; anything unknown is an
    // error. allRules: --all-rules, or "allRules": true in the file, turns on every rule that is on in the catalog (the
    // rules outside Classic included).
    internal static Settings ReadSettings(string? path, bool allRules = false)
    {
        var rules =
            CheckCatalog.All.ToDictionary(
                x => x.Id,
                x =>
                    new RuleSetting(
                        allRules ? x.Enabled : x.Default, x.Severity, new Dictionary<string, int>(x.Options ?? new())));
        var ignores = new List<Ignore>();
        if (path is null) return new(rules, ignores);
        CheckInputError Bad(string message) => new($"Rules file {path}: {message}");
        JsonDocument doc;
        try
        {
            doc =
                JsonDocument.Parse(
                    File.ReadAllText(path),
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            throw Bad(e.Message);
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Bad("expected a JSON object with \"rules\" and \"ignore\".");
            foreach (var p in root.EnumerateObject())
                if (p.Name is not ("schema" or "allRules" or "rules" or "ignore"))
                    throw Bad($"unknown key \"{p.Name}\"; use schema, allRules, rules and ignore.");
            if (root.TryGetProperty("allRules", out var all))
            {
                if (all.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw Bad("allRules must be true or false.");
                if (all.GetBoolean() && !allRules)
                    foreach (var x in CheckCatalog.All) rules[x.Id] = rules[x.Id] with { Enabled = x.Enabled };
            }
            if (root.TryGetProperty("schema", out var schema)
                && !(schema.ValueKind == JsonValueKind.Number && schema.TryGetInt32(out var version) && version == 1))
                throw Bad("schema must be 1.");
            var seen = new HashSet<string>();
            foreach (var entry in Items(root, "rules", Bad))
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("id", out var idValue)
                    || idValue.ValueKind != JsonValueKind.String)
                    throw Bad("each rule needs an \"id\".");
                var id = idValue.GetString()!;
                if (!rules.TryGetValue(id, out var current))
                    throw Bad($"unknown rule \"{id}\". Run oml check --init-rules to see the rule ids.");
                if (!seen.Add(id)) throw Bad($"rule \"{id}\" is listed twice.");
                var enabled = current.Enabled;
                var severity = current.Severity;
                foreach (var p in entry.EnumerateObject())
                    switch (p.Name)
                    {
                        case "id" or "title" or "category" or "aiMentorName": break; // written by --init-rules for people to read
                        case "enabled":
                            if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                                throw Bad($"rule \"{id}\": enabled must be true or false.");
                            enabled = p.Value.GetBoolean(); break;
                        case "severity":
                            if (p.Value.ValueKind != JsonValueKind.String
                                || !Severity.TryParse(p.Value.GetString(), out severity))
                                throw Bad($"rule \"{id}\": severity must be high, medium or low.");
                            break;
                        case "options":
                            if (p.Value.ValueKind != JsonValueKind.Object)
                                throw Bad($"rule \"{id}\": options must be an object.");
                            foreach (var o in p.Value.EnumerateObject())
                            {
                                if (!current.Options.ContainsKey(o.Name))
                                    throw Bad(
                                        $"rule \"{id}\" has no option \"{o.Name}\""
                                            + (current.Options.Count == 0 ? "."
                                            : $"; use {string.Join(", ", current.Options.Keys)}."));
                                var switchOption = o.Name is "allNames" or "attributes"; // 0 = off, 1 = on
                                if (o.Value.ValueKind != JsonValueKind.Number || !o.Value.TryGetInt32(out var number)
                                    || number < (switchOption ? 0 : 1) || switchOption && number > 1)
                                    throw Bad(
                                        switchOption ? $"rule \"{id}\": option {o.Name} must be 0 or 1."
                                            : $"rule \"{id}\": option {o.Name} must be a whole number of at least 1.");
                                current.Options[o.Name] = number;
                            }
                            break;
                        default:
                            throw Bad($"rule \"{id}\": unknown key \"{p.Name}\"; use enabled, severity and options.");
                    }
                rules[id] = current with { Enabled = enabled, Severity = severity };
            }
            foreach (var entry in Items(root, "ignore", Bad))
            {
                string Field(string name)
                {
                    if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty(name, out var v)
                        || v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString()))
                        throw Bad("each ignore entry needs \"rule\", \"element\" and \"reason\" texts.");
                    return v.GetString()!;
                }
                var (rule, element, reason) = (Field("rule"), Field("element"), Field("reason"));
                foreach (var p in entry.EnumerateObject())
                    if (p.Name is not ("rule" or "element" or "reason"))
                        throw Bad($"ignore entry: unknown key \"{p.Name}\"; use rule, element and reason.");
                if (rule != "*" && !rules.ContainsKey(rule)) throw Bad($"ignore entry: unknown rule \"{rule}\".");
                // Glob: * is any text, ? one character; case-insensitive, matched against the element path or
                // Module/path.
                var regex =
                    new Regex(
                        "^" + Regex.Escape(element).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                ignores.Add(new(rule, element, regex, reason));
            }
        }
        return new(rules, ignores);
    }

    static List<JsonElement> Items(JsonElement root, string key, Func<string, CheckInputError> bad)
    {
        if (!root.TryGetProperty(key, out var value)) return [];
        if (value.ValueKind != JsonValueKind.Array) throw bad($"\"{key}\" must be an array.");
        return value.EnumerateArray().ToList();
    }

    internal static string Key(string rule, string module, string element) =>
        rule + "\n" + module.ToUpperInvariant() + "\n" + element;

    // Counts of earlier findings by rule, module and element path.
    static Dictionary<string, int>? ReadBaseline(string? path)
    {
        if (path is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("findings", out var findings)
                || findings.ValueKind != JsonValueKind.Array)
                throw new CheckInputError($"Baseline {path} is not an oml check report: it has no \"findings\" array.");
            var counts = new Dictionary<string, int>();
            foreach (var f in findings.EnumerateArray())
            {
                string Field(string name) =>
                    f.ValueKind == JsonValueKind.Object && f.TryGetProperty(name, out var v)
                    && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                if (Field("rule").Length == 0 || Field("module").Length == 0)
                    throw new CheckInputError($"Baseline {path}: each finding needs \"rule\" and \"module\".");
                var key = Key(Field("rule"), Field("module"), Field("element"));
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
            return counts;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { throw new CheckInputError($"Baseline {path}: {e.Message}"); }
    }
}
