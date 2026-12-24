using System.Text.Json.Nodes;

namespace ServiceStudioBridge;

internal static partial class Tools
{
    private static Tool[] ActionTools() =>
    [
        new("downloadModule",
            "Downloads a module's OML file and returns its path: the published version, the latest upload, or any version number from getModuleVersions. " +
            "For several modules or whole applications at once, keeping what hasn't changed, use downloadModules.",
            [Host, Module,
                new(
                    "version",
                    "string",
                    "\"published\" (default), \"latest\", or a version number from getModuleVersions."),
                new(
                    "outputDir",
                    "string",
                    "Absolute folder to save the file in. Defaults to oml studio's downloads folder."),
                Refresh],
            a =>
                Studio.DownloadModule(
                    Text(a, "host"),
                    Required(a, "module"),
                    Text(a, "version"),
                    Text(a, "outputDir"),
                    Flag(a, "refresh")),
            ReadOnly: false),
        new("downloadModules",
            "Downloads many modules' OML files in one call: one application's, several applications', or the whole environment's, into a folder with a subfolder " +
            "per application, each file named <Module>.oml. A manifest in that folder (oml-studio.json, the one oml studio pull keeps) records each module's key, version, file and hash, " +
            "so the next call fetches only what changed (changedOnly, true by default; false downloads every module again). Several modules download at once, " +
            "as Service Studio's own Find Usages in all Modules does. version is published (the default) or latest; a module with no published version is " +
            "skipped, as is an extension, which has no OML. Which version is published is asked of the server for every module, so a publish since the last " +
            "run is never missed. A run still going after about 45 s returns Status Downloading with a job id: call again with just job to collect it. " +
            "Each module's row says downloaded, unchanged, moved (its application changed since the last run, so its file moved), skipped or failed, with the reason.",
            [Host,
                new(
                    "applications",
                    "string",
                    "Applications to download, comma-separated (exact names, as listApplications gives them)."),
                new(
                    "modules",
                    "string",
                    "Modules to download, comma-separated, each by name or key. Added to the applications' modules."),
                new("all", "boolean", "Download every module in the environment."),
                new(
                    "version",
                    "string",
                    "\"published\" (default) or \"latest\": the newest upload, published or not. downloadModule takes a version number for one module."),
                new(
                    "outputDir",
                    "string",
                    "Absolute folder to save in, with a subfolder per application. Defaults to oml studio's downloads folder."),
                new(
                    "changedOnly",
                    "boolean",
                    "Skip a module the manifest already has at the version asked for, with its file there (true by default). false downloads every module again."),
                new("moduleSnapshot", "string", "Reuse the fresh listModules snapshot for this pull only."),
                new("workers", "integer", "How many modules to download at once (default 4, up to 8)."),
                new(
                    "job",
                    "string",
                    "The job id a run still going returned (Status Downloading): collects its result, or its progress. Pass nothing else."),
                Refresh, Limit],
            a =>
                Studio.DownloadModules(
                    Text(a, "host"),
                    Text(a, "applications"),
                    Text(a, "modules"),
                    Flag(a, "all"),
                    Text(a, "version"),
                    Text(a, "outputDir"),
                OptionalFlag(a, "changedOnly")
                    ?? true, Flag(a, "refresh"), Number(a, "workers"), Text(a, "job"), Number(a, "limit"), Text(a, "moduleSnapshot")),
            ReadOnly: false),
        new("downloadApplication",
            "Downloads an application's package (.oap: a zip of its modules and extensions) into outputDir as <App>.oap and returns " +
            "its path, size and SHA-256. oml studio pull takes the extensions (.xif) out of it; modules come through downloadModules.",
            [Host,
                new(
                    "application",
                    "string",
                    "The application's exact name, as listApplications gives it.",
                    Required: true),
                new(
                    "outputDir",
                    "string",
                    "Absolute folder to save the .oap in. Defaults to oml studio's downloads folder.")],
            a => Studio.DownloadApplication(Text(a, "host"), Required(a, "application"), Text(a, "outputDir")),
            ReadOnly: false),
        new("openModule",
            "Opens a module in Service Studio as Open from environment does: Service Studio downloads it into a new tab itself, so no file is written. " +
            "By default that is the published version (the latest upload when none is published); version opens the latest upload or any other. " +
            "Use it only when Service Studio's own server has no openModule, and only for a module the user's request names. " +
            "A module already open comes back as alreadyOpen with the version its tab holds; asking for another version of it fails until its tab is closed. " +
            "When that tab is busy with no dialog showing (a prompt held until the tab is in front), oml studio brings it forward and closes the missing-dependencies prompt if that's what shows. " +
            "Once it has loaded, oml studio cancels Service Studio's reference check (\"Getting references from …\") as its Cancel button does, and closes " +
            "any message that check shows in the module's tab (the missing-dependencies prompt, so Manage Dependencies doesn't open; the communication error a " +
            "cancelled check can leave; \"not logged in\") as its close button does; status lists each under AnsweredPrompts, and the references stay unchecked. " +
            "It returns once Service Studio starts opening the module: wait until Service Studio's own server lists it before working on it.",
            [Host, Module,
                new(
                    "version",
                    "string",
                    "\"published\" (the default), \"latest\" for the newest upload even if unpublished, or a version number from getModuleVersions.")],
            a => Studio.OpenModule(Text(a, "host"), Required(a, "module"), Text(a, "version")),
            ReadOnly: false),
        new("closeModule",
            "Closes a module's tab in Service Studio, as the tab's Close does. Use it only when Service Studio's own server has no closeModule, and only for " +
            "a module you opened (openModule, createModule, cloneModule) or one the user asks to close. It asks nobody: where Service Studio's Close would ask, " +
            "it refuses instead, saying why: an edit session or unmerged changes of Service Studio's own server on the module, a dialog or held prompt in its " +
            "tab, a server operation (a publish) running on it, or unsaved changes (merged ones included; a module never published is all unsaved). " +
            "discardChanges closes it anyway and drops those changes for good: pass it only when the user says to. A window's last module tab closes " +
            "like any other; the window stays, on its start page. It waits while another tab is being opened and changes one tab at a time, " +
            "since a close and an open at once have crashed Service Studio; after about 30 s it refuses: call it again later. " +
            "Returns the tab closed and whether changes were discarded.",
            [Host,
                new("module", "string", "The module open in Service Studio: " + OpenModuleForms, Required: true),
                new(
                    "discardChanges",
                    "boolean",
                    "Close even with unsaved changes, which are lost (a module never published is lost whole). Only when the user says to drop them.")],
            a => Studio.CloseModule(Text(a, "host"), Required(a, "module"), Flag(a, "discardChanges")),
            ReadOnly: false),
        new("focusWindow",
            "Restores (if minimized) and activates Service Studio's main window in-process.",
            [],
            _ => Studio.FocusWindow(),
            ReadOnly: false),
        new("openFile",
            "Opens a local .oml file directly inside the running Service Studio process.",
            [new("path", "string", "Absolute path to an existing .oml file.", Required: true)],
            a => Studio.OpenFile(Required(a, "path")),
            ReadOnly: false),
        new("closeDialog",
            "Closes a dialog that blocks a module's tab (Service Studio's own server answers \"busy\" while one is open), as its close button does: the " +
            "dialogs of module's tab, or the dialogs titled title, as status lists them (Tabs, Windows). It closes only Service Studio messages whose close " +
            "answer commits nothing, read from Service Studio's catalogue: information (an error, warning or notice with OK or Close only), or a question " +
            "whose close answer is its Cancel or Close. It leaves, saying why, a question whose close answer is Yes, No or another choice, a progress window " +
            "(an operation running), and any window that isn't a message (Manage Dependencies, for one): ask the user about those. Close only a dialog that " +
            "stops your own work, such as an error your call raised; one the user is answering is theirs. Each one closed goes under status's AnsweredPrompts; " +
            "another message can follow it.",
            [Host,
                new(
                    "module",
                    "string",
                    "The module whose tab has the dialog: " + OpenModuleForms + " Name it, the title, or both."),
                new(
                    "title",
                    "string",
                    "The dialog's title, as status lists it under Tabs or Windows: only dialogs with this title close.")],
            a => Studio.CloseDialog(Text(a, "host"), Text(a, "module"), Text(a, "title")),
            ReadOnly: false),
        new("addDependency",
            "Adds a dependency on another module's public element (an action, entity, structure, block…) to a module open in Service Studio, " +
            "as Search in other modules › Add dependency does. It finds the element by its exact name across the environment; when several " +
            "producers expose that name, it lists them instead: ask the user which one, then pass its producer. The open module gets an unsaved " +
            "change; nothing is saved or published. Add dependencies before startOmlEditSession: it refuses while Service Studio's own server " +
            "has an edit session or unmerged changes on the module, because that session's next omlMerge would remove the dependency. " +
            "It checks the module before and after: an element already referenced comes back as AlreadyReferenced (a hidden stub, an entity that " +
            "came in only as a parameter's or attribute's type, isn't a reference: it gets ticked), and one the module can't use " +
            "(a client action in a Service module, for one) fails instead of reporting success.",
            [Host,
                new(
                    "module",
                    "string",
                    "The module open in Service Studio that gets the dependency: " + OpenModuleForms,
                    Required: true),
                new("element", "string", "The public element's exact name.", Required: true),
                new(
                    "producer",
                    "string",
                    "The producer module that exposes it (exact name; (System) for the platform's own elements), when several do."),
                new(
                    "kind",
                    "string",
                    "The element's kind, as searchPublicElements reports it (Action, Entity, Structure, WebBlock…), when one name has several kinds.")],
            a =>
                Studio.AddDependency(
                    Text(a, "host"),
                    Required(a, "module"),
                    Required(a, "element"),
                    Text(a, "producer"),
                    Text(a, "kind")),
            ReadOnly: false, Guard: a => Studio.RefuseOutSystems(Text(a, "host"), [Text(a, "module")], [])),
        new("uploadModules",
            "Uploads open modules to the environment without publishing them, as Service Studio's Upload command does: each gets a new version on the server " +
            "(getModuleVersions lists it), nothing is compiled or deployed, and the published version stays as it is. By default every module open in Service Studio " +
            "on the environment, one at a time; each result says uploaded (with the new version number), unchanged (no new version), or failed (with the reason). " +
            "It uploads the module as open in Service Studio: changes an edit session of Service Studio's own server hasn't merged aren't in it (the result warns). " +
            "When the server already has a module's version, Service Studio says Upload Skipped: oml studio closes that message and reports the module unchanged. " +
            "Service Studio may ask something else while uploading (a newer version on the server to merge, say): the result names that dialog for the user to answer.",
            [
                Host,
                new(
                    "modules",
                    "string",
                    "Modules to upload, comma-separated, each by " + OpenModuleForms
                        + " Empty: every module open in Service Studio on the environment.")],
            a => Studio.UploadModules(Text(a, "host"), Text(a, "modules")),
            ReadOnly: false, ChangesServer: true,
            Guard: a =>
                Studio.RefuseOutSystems(
                    Text(a, "host"),
                    Text(a, "modules") is { } m ? m.Split(',') : Studio.OpenModuleNames(Text(a, "host")),
                    [])),
        new("createApplication",
            "Creates an empty application on the server, as Service Studio's application page does: name, kind, and optionally description, primary colour " +
            "and icon. It has no modules: createModule adds them. A server change: call it only when the user asks for the application. A Service application " +
            "gets Service Studio's default Service template; the others none, so modules created in them are built plain.",
            [Host,
                new("name", "string", "The application's name; no other application may have it.", Required: true),
                new(
                    "kind",
                    "string",
                    "Reactive, Mobile (Phone), Traditional, Service or ReactiveLibrary. A module's kind has to fit its application's (createModule).",
                    Required: true),
                new("description", "string", "The application's description."),
                new("primaryColor", "string", "The primary colour, #RRGGBB."),
                new("icon", "string", "Absolute path to a PNG or JPEG file, up to 1 MB.")],
            a =>
                Studio.CreateApplication(
                    Text(a, "host"),
                    Required(a, "name"),
                    Required(a, "kind"),
                    Text(a, "description"),
                    Text(a, "primaryColor"),
                    Text(a, "icon")),
            ReadOnly: false, ChangesServer: true),
        new("updateApplication",
            "Changes an application on the server, as Service Studio's Edit Application does: its name, description, primary colour or icon, and its kind. " +
            "Service Studio converts an application only to Service, and only once every module the server has in it is a Service module or an extension: " +
            "convert each module (convertModule) and publish it first. A server change: call it only when the user asks. Returns the application before and after.",
            [Host,
                new("application", "string", "The application's current name (exact).", Required: true),
                new("name", "string", "A new name."),
                new("description", "string", "A new description."),
                new("primaryColor", "string", "A new primary colour, #RRGGBB."),
                new("icon", "string", "Absolute path to a PNG or JPEG file, up to 1 MB."),
                new(
                    "kind",
                    "string",
                    "Service: converts the application to a Service application. No other kind is supported.")],
            a =>
                Studio.UpdateApplication(
                    Text(a, "host"),
                    Required(a, "application"),
                    Text(a, "name"),
                    Text(a, "description"),
                    Text(a, "primaryColor"),
                    Text(a, "icon"),
                    Text(a, "kind")),
            ReadOnly: false, ChangesServer: true, Guard: a =>
                Studio.RefuseOutSystems(Text(a, "host"), [], [Text(a, "application")])),
        new("createModule",
            "Creates a module in an application, as Service Studio's Create Module dialog does, and opens it in a new Service Studio tab, unsaved: it reaches the " +
            "server once published (omlPublish, when the user asks). The application's page comes to the front while it does. A module's kind has to fit its " +
            "application's: the application's own kind (blank, or from its template with template), a blank Service module in any application, a ReactiveLibrary " +
            "in a Reactive, Phone or Library application. Module names are unique in the environment.",
            [Host,
                new("application", "string", "The application to create it in (exact name).", Required: true),
                new("name", "string", "The module's name.", Required: true),
                new(
                    "kind",
                    "string",
                    "Reactive, Mobile (Phone), Traditional, Service or ReactiveLibrary. Default: the application's kind."),
                new(
                    "template",
                    "boolean",
                    "Build it from the application's template (screens, theme) instead of blank; only for the application's own kind.")],
            a =>
                Studio.CreateModule(
                    Text(a, "host"),
                    Required(a, "application"),
                    Required(a, "name"),
                    Text(a, "kind"),
                    Flag(a, "template")),
            ReadOnly: false, Guard: a => Studio.RefuseOutSystems(Text(a, "host"), [], [Text(a, "application")])),
        new("cloneModule",
            "Clones a module as Service Studio's Module › Clone does: a copy with a new module key, under the name given, opened in a new Service Studio tab, " +
            "unsaved. Nothing reaches the server: it's created there once published (omlPublish, when the user asks), with its own tables for its entities. " +
            "The source is the module open in Service Studio, as its tab has it, or else its published version. The clone publishes into the application " +
            "given, or the source's; a module's kind has to fit its application's (createModule). Module names are unique in the environment.",
            [Host,
                new(
                    "module",
                    "string",
                    "The module to clone: open in Service Studio (" + OpenModuleForms.TrimEnd(
                        '.') + "), or else published (its name or key).",
                    Required: true),
                new("name", "string", "The clone's name.", Required: true),
                new(
                    "application",
                    "string",
                    "The application the clone publishes into (exact name). Default: the source's.")],
            a =>
                Studio.CloneModule(Text(a, "host"), Required(a, "module"), Required(a, "name"), Text(a, "application")),
            // A copy of an OutSystems module into an application of the user's is what oml's refusal suggests: only the
            // application the clone goes into is checked (the source's own, when none is given).
            ReadOnly: false, Guard: a =>
                Studio.RefuseOutSystems(
                    Text(a, "host"),
                    Text(a, "application") == null ? [Text(a, "module")] : [],
                    [Text(a, "application")])),
        new("moveModule",
            "Moves a module into another application, as the module's Move on Service Studio's application page does: a server change, at once (the module " +
            "itself doesn't change, and nothing is published). Call it only when the user asks for that move. Service Studio's limits apply: not into Independent " +
            "Modules or a system application, nor out of a system application; an extension or Service module goes in any application, a Library in a Reactive, " +
            "Phone or Library one, any other module in one of its own kind; and not an application's last module, whose move would delete the application. A module " +
            "open but never published isn't on the server: for it, only the application its first publish creates it in changes. Returns the application before and after.",
            [Host,
                new(
                    "module",
                    "string",
                    "The module to move: open in Service Studio (" + OpenModuleForms.TrimEnd(
                        '.') + "), or else on the server (its name or key).",
                    Required: true),
                new("application", "string", "The application to move it into (exact name).", Required: true)],
            a => Studio.MoveModule(Text(a, "host"), Required(a, "module"), Required(a, "application")),
            ReadOnly: false, ChangesServer: true, Guard: a =>
                Studio.RefuseOutSystems(Text(a, "host"), [Text(a, "module")], [Text(a, "application")])),
        new("convertModule",
            "Converts a module open in Service Studio to another kind, as Module › Convert does: Traditional, Reactive or Phone to Service, or to ReactiveLibrary " +
            "(which conversions apply comes from Service Studio). Service Studio closes the module's tab and reopens it converted, unsaved; oml studio confirms the " +
            "conversion and answers Service Studio's \"publish now?\" with No. It refuses a module with errors, elements the target kind can't hold (listed), or an " +
            "edit session of Service Studio's own server. Not to Reactive: Phone→Reactive also changes the application on the server and publishes.",
            [Host,
                new("module", "string", "The module open in Service Studio: " + OpenModuleForms, Required: true),
                new("to", "string", "Service or ReactiveLibrary.", Required: true)],
            a => Studio.ConvertModule(Text(a, "host"), Required(a, "module"), Required(a, "to")),
            ReadOnly: false, Guard: a => Studio.RefuseOutSystems(Text(a, "host"), [Text(a, "module")], [])),
        new("setReferenceTenantIdentifier",
            "Sets Show Tenant Identifier on a module's reference to another module's multi-tenant entity, as the entity's properties in Service Studio do " +
            "(the Model API only reads it on a reference). The setting is the consuming module's own: the producer is untouched. The open module gets one " +
            "unsaved, undoable change; nothing is saved or published. It refuses while Service Studio's own server has an edit session or unmerged changes " +
            "on the module, whose next omlMerge would put the old value back: set it before startOmlEditSession. Returns the value before and after.",
            [Host,
                new(
                    "module",
                    "string",
                    "The module open in Service Studio that holds the reference: " + OpenModuleForms,
                    Required: true),
                new(
                    "producer",
                    "string",
                    "The referenced module, as the module's dependencies name it.",
                    Required: true),
                new("entity", "string", "The referenced entity's name.", Required: true),
                new("value", "boolean", "true to show the tenant identifier, false to hide it.", Required: true)],
            a =>
                Studio.SetReferenceTenantIdentifier(
                    Text(a, "host"),
                    Required(a, "module"),
                    Required(a, "producer"),
                    Required(a, "entity"),
                    RequiredFlag(a, "value")),
            ReadOnly: false, Guard: a => Studio.RefuseOutSystems(Text(a, "host"), [Text(a, "module")], [])),
        new("layoutFlows",
            "Lays out the logic flows of a module open in Service Studio: every node on Service Studio's grid, and comment notes wrapped and placed. " +
            "The changed positions go into the module as one unsaved, undoable step (Layout Flows); nothing is saved or published. " +
            "It rearranges flows a developer drew too, unless flows names some. It refuses while Service Studio's own server has an edit session " +
            "or unmerged changes on the module, whose next omlMerge would put the old positions back: run it after the session's last merge and " +
            "endOmlEditSession. dryRun says what would move and changes nothing.",
            [Host, new("module", "string", "The module open in Service Studio: " + OpenModuleForms, Required: true),
                new(
                    "flows",
                    "string",
                    "Flows to lay out, by path or name, comma-separated (\"/Customer_CreateOrUpdate\" or \"Customer_CreateOrUpdate\"). Empty: every logic flow."),
                new("dryRun", "boolean", "Say what would move and change nothing.")],
            a => Studio.LayoutFlows(Text(a, "host"), Required(a, "module"), Text(a, "flows"), Flag(a, "dryRun")),
            ReadOnly: false, Guard: a =>
                Studio.RefuseOutSystems(Text(a, "host"), Flag(a, "dryRun") ? [] : [Text(a, "module")], [])),
        new("getFlowLayout",
            "Where every node and comment note of a module's logic flows sits in Service Studio, as the open module holds it (read only, nothing is changed). " +
            "Logic flows are actions (server, client, service), screen and block actions, data actions, a UI flow's exception handler (/Common/OnException), " +
            "system events, process callbacks, and in Traditional Web screen and block preparations and actions " +
            "(paths such as /MainFlow/Screen/Preparation and /MainFlow/Screen/Save). Process flows (their activities) are not read: NotRead names them. " +
            "Per flow, each node with its Index, Kind, Name (its name, else its label as Service Studio shows it: Assign, If, Switch, For Each; none for Start and End), X and Y (the top-left corner of its icon, in the model's units) and Targets (the Index of each node " +
            "it leads to, in branch order, null for a branch that leads nowhere), and each comment with its X and Y (its top-left corner), Text and LinksTo. " +
            "The model holds no width or height, so Width and Height are null; a note's EstimatedWidth and EstimatedHeight come from its text, the way layoutFlows " +
            "places notes. It is what layoutFlows with dryRun compares against, whole: every flow and every node is returned.",
            [Host, new("module", "string", "The module open in Service Studio: " + OpenModuleForms, Required: true),
                new(
                    "flows",
                    "string",
                    "Flows to read, by path or name, comma-separated (\"/Customer_CreateOrUpdate\" or \"Customer_CreateOrUpdate\"). Empty: every logic flow. A name that matches no flow is refused, with the module's flows listed.")],
            a => Studio.GetFlowLayout(Text(a, "host"), Required(a, "module"), Text(a, "flows"))),
        new("getTrueChange",
            "Service Studio's own TrueChange (Verify) messages of a module open in Service Studio, every one, as its TrueChange tab lists them: " +
            "Id (the message id), Type (Error, Warning…), IsError, Hidden (a warning someone hid), Message, Detail, ExtraInfo, HelpRef (Studio's help " +
            "topic number), HelpUrl, and the element it points to: ElementKey (its GlobalKey, as oml reports keys), Element (name), ElementKind, Path " +
            "(names from the module down), Properties (the properties it is about), Parameters, and Start and Length in an expression. By default Service " +
            "Studio brings its verify caches up to date first (ESpace.Verify, what the TrueChange tab does; the module is not changed); cachedOnly reads " +
            "them as they are. keys keeps the messages on those elements or inside them, and says which keys the open module lacks (then the open copy " +
            "is not the version the keys come from). Read only.",
            [Host, new("module", "string", "The module open in Service Studio: " + OpenModuleForms, Required: true),
                new(
                    "keys",
                    "string",
                    "Element keys (GlobalKey texts, as oml apply and describe report them), comma-separated: only messages on these elements or inside them."),
                new("cachedOnly", "boolean", "Read the verify caches as they are, without bringing them up to date.")],
            a => Studio.GetTrueChange(Text(a, "host"), Required(a, "module"), Text(a, "keys"), Flag(a, "cachedOnly"))),
        new("checkJavaScript",
            "Checks JavaScript (and JSON) texts with Service Studio's own checker, the one its JavaScript and JSON editors use (JavaScriptValidator, " +
            "JsonValidator: Studio's node process). EsVersion and EsEdition: the ECMAScript edition it parses JavaScript as (8, ES2017), so newer syntax it refuses " +
            "may still be valid for node and the platform. Each result: Index, Kind, Valid, and for an invalid text the Line, Column and Error the checker reports " +
            "(null where it gives none). " +
            "Nothing runs: the texts are only parsed. Read only.",
            [
                new(
                    "items",
                    "array",
                    "The texts, in order: each a JavaScript text, or {\"code\": \"...\", \"json\": true} for JSON.",
                    Required: true)],
            a =>
                Studio.CheckJavaScript(
                    a["items"] as JsonArray ?? throw new ArgumentException("items must be an array of texts."))),
    ];
}
