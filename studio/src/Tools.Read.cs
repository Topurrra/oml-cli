namespace ServiceStudioBridge;

internal static partial class Tools
{
    private static Tool[] ReadTools() =>
    [
        new("status",
            "The versions of oml studio (OmlStudio, oml's own) and Service Studio, each Service Studio window (its module, the environment it's signed in to, host and name, and the user), " +
            "Capabilities: whether openModule, closeModule, closeDialog, addDependency, layoutFlows, the application and module tools, setReferenceTenantIdentifier and the dialog watch work with this Service Studio build " +
            "(each member checked where the tool calls it; one whose body only throws NotImplementedException counts as missing), " +
            "AnsweredPrompts: the reference checks oml studio cancelled and the check's messages it closed after openModule, and the dialogs closeDialog closed, each with what it said, " +
            "Tabs: each module tab, whether it's busy (its queue doesn't run anything within a second, which is what Service Studio's own server means by " +
            "\"Service Studio is busy\") and the dialogs listed for it; busy with none listed means Service Studio is holding a prompt for the tab until it's in front, " +
            "and Windows: Service Studio's open windows (title, kind, whether oml studio counts it as a dialog, the module whose tab it belongs to, a message's id and type). " +
            "Call it first, and whenever Service Studio's own server answers that it's busy.",
            [new("prefetchPrefix", "string", "Warm metadata for these project prefixes when idle."),
                new("resetTimings", "boolean", "Reset the in-memory timing history and cache counters.")],
            a => Studio.Status(Text(a, "prefetchPrefix"), Flag(a, "resetTimings"))),
        new("listApplications",
            "Lists the environment's applications and their modules. StudioFlags names the ownership predicates Service Studio itself applies to each: " +
            "IsSystemApplication (the system applications its Open from environment hides), IsReadonlyApplication (the OutSystems-owned ones it greys out), " +
            "IsHiddenCloudApplication, IsOutSystemsComponentsDistributedViaForge. An empty array is an application of the user's own; null means Studio's " +
            "predicates couldn't be read (status, Capabilities.Ownership), which is not the same as none applying. " +
            "The modules are those of Service Studio's own module list (GetModules, passed on unfiltered), which the server gives without Service Center's ServiceCenter module " +
            "(the platform's (System) producer): getApplicationApi of Service Center shows it.",
            [Host, new("filter", "string", "Case-insensitive part of the application name."), Limit, Refresh,
                new("includeModules", "boolean", "Include module names (default true). Set false for application metadata only.")],
            a => Studio.ListApplications(Text(a, "host"), Text(a, "filter"), Number(a, "limit"), Flag(a, "refresh"),
                OptionalFlag(a, "includeModules") ?? true)),
        new("listModules",
            "Lists the environment's modules, as Open from environment does: name, kind, application, latest version number and last upload. " +
            "StudioFlags names the ownership predicates Service Studio itself applies to each module: IsSystemESpace, IsSystemComponent, IsProtectedESpace, " +
            "IsProtectedModule, IsProtectedExtension, IsReadonlyESpace, IsContentESpace, IsHiddenCloudModule, IsOutSystemsNowComponents, IsCloudComponent. " +
            "An empty array is a module of the user's own; null means Studio's predicates couldn't be read (status, Capabilities.Ownership). " +
            "Service Studio's own list (GetModules, passed on unfiltered) comes from the server without Service Center's ServiceCenter module (the platform's (System) producer), " +
            "so it isn't listed here: getApplicationApi of Service Center shows it.",
            [
                Host,
                new("filter", "string", "Case-insensitive part of the module name."),
                new("application", "string", "Only this application's modules (exact name)."),
                Details,
                Limit,
                Refresh],
            a =>
                Studio.ListModules(
                    Text(a, "host"),
                    Text(a, "filter"),
                    Text(a, "application"),
                    Flag(a, "details"),
                    Number(a, "limit"),
                    Flag(a, "refresh"))),
        new("getModuleVersions",
            "A module's full version history, newest first: version number, uploader (user name and display name), upload time, " +
            "comment, and which version is published (none if the module was never published). Use it to pick a version for downloadModule, " +
            "such as someone's last upload after the published one.",
            [Host, Module, Limit, Refresh],
            a =>
                Studio.GetModuleVersions(
                    Text(a, "host"), Required(a, "module"), Number(a, "limit"), Flag(a, "refresh"))),
        new("getConsumers",
            "The modules that reference (consume) a module, sorted by name, each with its application. modules (comma-separated names or keys) answers for several " +
            "in one call, each module with its own consumer list; a run still going after about 45 s returns Status Searching with a job id to collect with job.",
            [Host,
                new("module", "string", "The module's name."),
                new(
                    "modules",
                    "string",
                    "Several modules, comma-separated, each by name or key: one call answers for all of them."),
                new(
                    "job",
                    "string",
                    "The job id a run of several modules still going returned: collects its result, or its progress. Pass nothing else."),
                Limit, Refresh],
            a =>
            {
                Exclusive(a, "module", "modules");
                return Text(a, "modules") != null || Text(a, "job") != null
                    ? Studio.GetConsumersBulk(
                        Text(a, "host"),
                        Text(a, "modules") ?? string.Empty,
                        Flag(a, "refresh"),
                        Text(a, "job"),
                        Number(a, "limit"))
                    : Studio.GetConsumers(
                        Text(a, "host"), Required(a, "module"), Number(a, "limit"), Flag(a, "refresh"));
            }),
        new("getElementConsumers",
            "The modules that reference one public element (an action, entity, structure, block…), sorted by name, each with its application: the list " +
            "Service Studio's Find Usages in all Modules starts from, as the server has it from the consumers' published versions. By default it lists " +
            "modules, not where in them the element is used, and is quick. countUsages: true goes on as Find Usages in all Modules does: it loads each " +
            "consumer (as open in Service Studio, or its published version in memory; nothing is written) and adds how many places in it use the element; " +
            "it takes a few seconds per consumer, and a search still running after about 45 s returns Status Searching with a job id instead: call again " +
            "with just job to collect the result. part does the same for a part of the element: an entity's static record, attribute or entity action, a " +
            "structure's attribute, or a role's action. The server knows consumers of top-level elements only, so the element's consumers are searched " +
            "for the part. With counts, the consumers that use it come first, then those with Usages 0 (Using says how many do). The element is found by its exact name across the environment; when several producers expose " +
            "that name, it lists them instead: pass the producer (and kind). elements (comma-separated exact names) lists several elements' consumers in one call, " +
            "loading each producer once for all of them; it lists only, without counts. An extension's elements aren't covered.",
            [Host,
                new(
                    "element",
                    "string",
                    "The public element's exact name: for a static record, an attribute or an entity action, its entity. Required unless elements or job is given."),
                new(
                    "elements",
                    "string",
                    "Several public elements, comma-separated (exact names): one call lists each one's consumers, loading a producer once for all the elements asked of it. " +
                    "An entry may name its own producer, \"Producer:Element\", for elements of several producers in one call; producer applies to the entries without one. Lists only: no countUsages or part."),
                new("producer", "string", "The module that exposes it (exact name), when several do."),
                new(
                    "kind",
                    "string",
                    "The element's kind, as searchPublicElements reports it (Action, Entity, Structure, WebBlock…), when one name has several kinds."),
                new(
                    "part",
                    "string",
                    "A part of the element to find usages of instead: a static record's identifier, an attribute's name, or an entity or role action " +
                    "(CreateOrUpdate or CreateOrUpdateCustomer, CheckManagerRole). Counts usages in each of the element's consumers."),
                new(
                    "partKind",
                    "string",
                    "Record, Attribute or Action, when the part's name is ambiguous (a record and an attribute with one name)."),
                new(
                    "countUsages",
                    "boolean",
                    "Search each consumer and count its usages of the element (slower: it loads every consumer). Implied by part."),
                new(
                    "job",
                    "string",
                    "The job id a search still running returned (Status Searching): collects its result, or its progress. Pass nothing else."),
                Limit, Refresh],
            a =>
            {
                Exclusive(a, "element", "elements");
                return Text(a, "elements") != null
                    ? Studio.GetElementConsumersBulk(
                        Text(a, "host"),
                        Required(a, "elements"),
                        Text(a, "producer"),
                        Text(a, "kind"),
                        Text(a, "part"),
                        OptionalFlag(a, "countUsages"), Flag(a, "refresh"), Text(a, "job"), Number(a, "limit"))
                    : Studio.GetElementConsumers(
                        Text(a, "host"),
                        Text(a, "element"),
                        Text(a, "producer"),
                        Text(a, "kind"),
                        Text(a, "part"),
                        Text(a, "partKind"),
                        OptionalFlag(a, "countUsages"), Text(a, "job"), Number(a, "limit"), Flag(a, "refresh"));
            }),
        new("searchPublicElements",
            "Searches the public elements that modules in the environment expose, as Manage Dependencies lists them: name, kind and producer module. " +
            "The platform's own elements (ListAppend, Site_Property, User…) come under (System), as in Manage Dependencies.",
            [Host,
                new("text", "string", "Case-insensitive part of the element name."),
                new(
                    "kind",
                    "string",
                    "Only this kind, such as Action, ServiceAPIMethod, Entity, StaticEntity, Structure, WebBlock or Theme (a \"Reference\" prefix is optional)."),
                new(
                    "producer",
                    "string",
                    "Only elements of this producer module (exact name; (System) for the platform's own elements)."),
                Limit, Refresh],
            a =>
                Studio.SearchPublicElements(
                    Text(a, "host"),
                    Text(a, "text"),
                    Text(a, "kind"),
                    Text(a, "producer"),
                    Number(a, "limit"),
                    Flag(a, "refresh"))),
        new("getApplicationDependencies",
            "An application's dependencies on other applications.",
            [Host, new("application", "string", "The application's name.", Required: true), Refresh],
            a => Studio.GetApplicationDependencies(Text(a, "host"), Required(a, "application"), Flag(a, "refresh"))),
        new("getApplicationApi",
            "What an application exposes, who uses it and what it uses, with its address, as the server describes them (the calls Service Studio's own application pages make): " +
            "Url (the application's address, as Service Studio's Open in Browser builds it: its own address prefix when it has one, else /<front-office module>/; UrlSource says which; " +
            "UrlNote says why there is none), Details (kind, description, forge base version, revision, its modules with version and last upload), " +
            "Exposes (the public elements of each of its modules, whole: Module, Key, Kind, and per element its kind, producer, description and signature hash; the API and content hashes), " +
            "ConsumedBy (each application that uses its elements: Consumer, that application's APIHash, and this application's modules with the elements it uses; " +
            "InApplication marks its own modules using each other; Listed: false marks a consumer the environment's application list lacks) and Consumes (each other application whose elements it uses: Producer, and that application's modules " +
            "with the elements this one uses; worked out from the GetApplicationConsumedAPI of each application it may use: its dependencies and the system applications, then those whose ownership Studio could not tell, " +
            "asked until a deadline, and each one not asked is named under Problems). The server's GetApplicationConsumedAPI gives the element detail but leaves out some applications that reference one, " +
            "so both lists are completed from the dependency graph (getApplicationDependencies, as deps reads it; it leaves out system applications): an application found only there has FromDependencies: true, " +
            "Modules null and an ElementDetail saying why (ConsumedBySource and ConsumesSource say how each list was made). For a system application (IsSystemApplication), which no dependency lists, " +
            "ConsumedBy is completed from Studio's module consumers (GetConsumers of each of its modules) instead: such a row has FromModuleConsumers: true. Consumes and ConsumedBy share one deadline. A module row merges the server's repeats of one module (one per consuming module, never named): " +
            "ConsumingModules counts them. Modules are named by their own name in every direction: the platform's own is ServiceCenter, with ShownAs (System). " +
            "Notes says once how many elements have no description, how many used elements' kinds are not known, and which applications or modules came from the graph, are not listed by the environment, or were merged. " +
            "A part the server did not answer is left out and named under Problems with its reason; a part that may be incomplete (a graph call that failed, " +
            "this application's own dependencies included) is returned and named there too. Read only.",
            [Host, new("application", "string", "The application's name.", Required: true), Refresh],
            a => Studio.GetApplicationApi(Text(a, "host"), Required(a, "application"), Flag(a, "refresh"))),
        new("listChanges",
            "What was published in the environment since a date, newest first: module, application, version, who uploaded it, when and the commit message, as the " +
            "server lists commits (ListCommits; each commit's ApplicationName comes from the module list, since the server leaves it empty). Where the server does not " +
            "answer that, each module's latest upload from the module list stands in, and Source says so. UnknownApplication names the modules whose application " +
            "the module list doesn't know; ApplicationsNote says why rows have none when the module list could not be read (the changes are still whole). DeveloperOperations lists the developer, module and application of the operations Service Studio reports since that date. " +
            "Team data: it stays on this machine. Read only.",
            [
                Host,
                new(
                    "since",
                    "string",
                    "Only changes from this date on, such as 2026-12-01 or 2026-12-01T08:00 (the environment's time).",
                    Required: true),
                Limit,
                Refresh],
            a => Studio.ListChanges(Text(a, "host"), Required(a, "since"), Number(a, "limit"), Flag(a, "refresh"))),
        new("forgetKept",
            "Drops what oml studio keeps of the environments (the lists the read tools answer from, see refresh) that was fetched before a time, " +
            "as after a publish or deploy made outside oml studio (Service Studio's own server), which it cannot see: the next read " +
            "fetches those lists again, and what was fetched after that time stays kept. Changes nothing on the server or in Service Studio.",
            [
                new(
                    "before",
                    "string",
                    "A time, ISO 8601 (UTC unless it says otherwise), such as 2026-12-04T10:00:00Z: what was fetched before it is dropped.",
                    Required: true)],
            a => Studio.ForgetKept(Required(a, "before"))),
        new("listReferenceable",
            "The producers a module can reference (Manage Dependencies' list): name, kind, runtime kind and signature hash.",
            [
                Host,
                Module,
                new("filter", "string", "Case-insensitive part of the producer name."),
                Details,
                Limit,
                Refresh],
            a =>
                Studio.ListReferenceable(
                    Text(a, "host"),
                    Required(a, "module"),
                    Text(a, "filter"),
                    Flag(a, "details"),
                    Number(a, "limit"),
                    Flag(a, "refresh"))),
    ];
}
