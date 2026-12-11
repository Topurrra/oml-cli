using System.Globalization;
using System.Reflection;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    /// <summary>
    /// What an application exposes (its public elements per module), who uses it (ConsumedBy: each application that
    /// uses its elements, with which ones), what it uses (Consumes: each application whose elements it uses, with which
    /// ones), its details and its address: the calls Service Studio makes for its application pages. Which applications
    /// use it, and which it uses, is completed from the dependency graph (getApplicationDependencies): one the server's
    /// API answers leave out is listed with FromDependencies and an ElementDetail instead of modules. Read only.
    /// </summary>
    public static object GetApplicationApi(string? host, string application, bool refresh) =>
        ApplicationApi(Pick(host), application, refresh);

    /// <summary>GetApplicationApi on one connection (the self-test hands it a stand-in).</summary>
    private static object ApplicationApi(Connection connection, string application, bool refresh)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var applications = Applications(connection, refresh);
        var app =
            applications.FirstOrDefault(
                a =>
                    string.Equals(Reflect.TryGet(a, "Name") as string, application, StringComparison.OrdinalIgnoreCase))
            ?? throw new BridgeException($"No application named {application}.");
        var key = Reflect.Get(app, "Key") ?? throw new BridgeException("The application has no key.");
        var appName = Reflect.TryGet(app, "Name") as string ?? application;
        var service = ApplicationService(connection);
        var problems = new List<Dictionary<string, object?>>();
        var notes = new List<string>();
        void Problem(string part, string reason) =>
            problems.Add(new Dictionary<string, object?> { ["Part"] = part, ["Reason"] = reason });

        object? rawDetails = null;
        var details = Part(problems, "Details", () =>
        {
            var d =
                Run(() => Reflect.Call(service, "GetApplicationDetails", key), what: "GetApplicationDetails")
                ?? throw new BridgeException("GetApplicationDetails answered nothing.");
            rawDetails = d;
            var row =
                Reflect.Pick(
                    d,
                    "Name",
                    "Description",
                    "ApplicationKind",
                    "ForgeBaseVersion",
                    "IsIsolated",
                    "HasLocalChanges",
                    "Revision",
                    "ApplicationUrl",
                    "FrontOfficeESpaceName",
                    "BackOfficeESpaceName");
            if (row.TryGetValue("ApplicationKind", out var kind) && kind != null)
            {
                row["ApplicationKind"] = kind.ToString();
            }

            row["Modules"] = Reflect.Enumerate(Reflect.TryGet(d, "Modules")).Select(ModuleRow).ToList();
            return row;
        });

        // Module names: the environment's module list (every application's modules, by key), and the details' own.
        // listedModules: the keys the environment's module list has (null when it couldn't be read).
        var moduleNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? listedModules = null;
        List<object>? environmentModuleRows = null;
        try
        {
            environmentModuleRows = Modules(connection, refresh);
            var environmentModules = ModuleNamesByKey(environmentModuleRows);
            listedModules = environmentModules.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, name) in environmentModules)
            {
                moduleNames.TryAdd(id, name);
            }
        }
        catch (Exception ex)
        {
            Problem(
                "ModuleNames",
                $"The module list couldn't be read to name the modules of Exposes, ConsumedBy and Consumes ({Reflect.Unwrap(ex).Message}): a module "
                + "keeps its Key, and its name only where its elements name their producer.");
        }

        foreach (var (id, name) in ModuleNamesByKey(Reflect.Enumerate(Reflect.TryGet(rawDetails, "Modules"))))
        {
            moduleNames.TryAdd(id, name);
        }

        // GetApplicationUrl answers an empty text for an application with no address of its own: Service Studio then
        // builds the address from the front-office module. Only a call that fails is a problem.
        var answeredUrl =
            Part(
                problems,
                "Url",
                () =>
                    Run(
                        () => Reflect.Call(service, "GetApplicationUrl", key, CancellationToken.None),
                        what: "GetApplicationUrl") as string ?? string.Empty);
        // The front-office module by name, else by its key (FrontOfficeESpaceKey) in the module list.
        var frontOffice =
            (details?.GetValueOrDefault("FrontOfficeESpaceName") as string) is { Length: > 0 } frontOfficeName
            ? frontOfficeName
            : IdOf(Reflect.TryGet(rawDetails, "FrontOfficeESpaceKey")) is { } frontOfficeKey
                ? moduleNames.GetValueOrDefault(frontOfficeKey) : null;
        var (url, urlSource) =
            ApplicationAddress(
                answeredUrl,
                details?.GetValueOrDefault("ApplicationUrl") as string,
                frontOffice,
                BaseAddress(connection));
        string? urlNote = null;
        if (url == null && answeredUrl != null && details == null)
        {
            Problem(
                "Url",
                "GetApplicationUrl answered no address of the application's own, and without the details (see the Details problem) the front-office module's address can't be built.");
        }
        else if (url == null && answeredUrl != null && details != null)
        {
            if (string.IsNullOrWhiteSpace(frontOffice))
            {
                urlNote =
                    "No address: GetApplicationUrl answered none of the application's own, and Service Studio's details name no front-office module for it "
                    + "(the module Service Studio's Open in Browser builds the address from).";
            }
            else
            {
                Problem(
                    "Url",
                    $"GetApplicationUrl answered no address of the application's own, and Service Studio's connection gives no environment address to build the front-office module's (/{frontOffice}/) on.");
            }
        }

        // The environment's public elements name each element's kind, producer and description (one call, then kept):
        // the API answers give no description at all.
        List<object> publicElements;
        var publicElementsRead = true;
        try
        {
            publicElements = PublicElements(connection, refresh);
        }
        catch (Exception ex)
        {
            publicElements = [];
            publicElementsRead = false;
            Problem(
                "ElementNames",
                $"The environment's public elements couldn't be read to give the elements of Exposes, ConsumedBy and Consumes their description, and those "
                + $"Exposes doesn't name their kind ({Reflect.Unwrap(ex).Message}): such an element has no description and no Kind.");
        }

        var appId = IdOf(key);
        var others =
            applications.Where(a => !ReferenceEquals(a, app) && IdOf(Reflect.TryGet(a, "Key")) != appId).ToList();
        // A system application (Studio's IsSystemApplication: Users, Service Center, System Components): the dependency
        // graph leaves those out in both directions, so no other application's dependencies list it. Only that flag:
        // the read-only and Forge ones (OutSystems UI) are in the graph (live on 11.55.99, OutSystems UI used by 7
        // applications by it).
        var systemFlag =
            applicationFlags(key) is { } ownFlags && ownFlags.Contains(SystemApplicationFlag, StringComparer.Ordinal);
        // The dependency graph (getApplicationDependencies, what oml studio deps reads): this application's
        // dependencies are what it uses, and each other application's tell whether it uses this one. It leaves out the
        // system applications.
        List<object>? dependencyRows = null;
        string? dependenciesError = null;
        try
        {
            dependencyRows = ApplicationDependencies(connection, key, refresh);
        }
        catch (Exception ex)
        {
            dependenciesError = Reflect.Unwrap(ex).Message;
        }

        var dependencies =
            dependencyRows?.Select(d => IdOf(Reflect.TryGet(d, "Key"))).OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var (exposedApi, consumedByApi) = ExposesAndConsumedBy(connection.Provider, key, problems);
        var names = ElementNames(moduleNames, exposedApi, publicElements);
        var exposes = exposedApi == null ? null : ApplicationApiRow(exposedApi, names, consumed: false);
        var consumedBy = consumedByApi == null ? null : ConsumedByRows(appId, appName, consumedByApi, names);
        string? consumedBySource = null;
        if (consumedBy != null)
        {
            // A consumer the server names that the environment's application list lacks: kept (the server's answer is
            // true data), marked, and said once.
            var unlisted = UnlistedConsumers(consumedBy, applications);
            if (unlisted.Count > 0)
            {
                notes.Add(
                    $"{unlisted.Count} consumer{(unlisted.Count == 1 ? " is" : "s are")} not in the environment's application list (ListApplications): {string.Join(", ", unlisted)}. "
                    + $"The server's GetApplicationConsumedAPI answer names {(unlisted.Count == 1 ? "it" : "them")}, so {(unlisted.Count == 1 ? "it is" : "they are")} kept, marked Listed: false; "
                    + "the read-only calls don't tell whether such an application is hidden from the list (a platform or cloud one) or was deleted since, and oml studio api can't be asked about it.");
            }
        }

        // One deadline for every application ConsumedBy and Consumes ask, counted from the start of this call: two of
        // their own (120 s each, and a call under way still finishes within its 120 s) could pass the CLI's 600 s, and
        // the whole answer was lost. Consumes goes first: it asks only the applications this one may use, ConsumedBy
        // may ask every other.
        TimeSpan Remaining() => apiDeadline - clock.Elapsed;

        string? consumesSource = null;
        var consumes = Part(problems, "Consumes", () =>
        {
            // The applications that can be used by this one: its dependencies, and the system applications
            // getApplicationDependencies leaves out.
            var (candidates, ownershipUnknown) = ConsumesCandidates(others, dependencies, applicationFlags);
            var (answers, notAsked) = ConsumedApis(connection, candidates, refresh, Remaining());
            var asked = candidates.Count - notAsked.Count;
            var (rows, failed) = ConsumesRows(appId, appName, answers, names);
            if (dependencyRows == null)
            {
                // Without this application's dependencies, a producer whose answer has no entry for it can't be added:
                // said, never only in consumesSource.
                Problem(
                    "Consumes",
                    $"getApplicationDependencies of {appName} failed ({dependenciesError}), so Consumes can't list an application {appName} depends on whose "
                    + $"GetApplicationConsumedAPI answer has no entry for {appName} (the server's answers leave some out): every other application was asked instead, and Consumes "
                    + $"has only those whose answer names {appName}. Ask again (refresh) to retry it.");
            }

            if (failed.Count > 0)
            {
                Problem(
                    "Consumes",
                    $"GetApplicationConsumedAPI failed for {failed.Count} of the {asked} application{(asked == 1 ? "" : "s")} asked, so Consumes may lack what {appName} uses from them: "
                    + string.Join("; ", failed) + ". Ask again (refresh) to retry them.");
            }

            if (notAsked.Count > 0)
            {
                // Those whose ownership couldn't be read are asked last, so a deadline cuts them first: said, never
                // dropped in silence.
                var unknownCut = notAsked.Count(ownershipUnknown.Contains);
                Problem(
                    "Consumes",
                    $"Consumes stopped asking at the deadline ({DeadlineText}): {notAsked.Count} of the {candidates.Count} applications {appName} may use "
                    + $"were not asked, so Consumes may lack what it uses from them: {string.Join(", ", notAsked)}."
                    + (unknownCut > 0
                        ? $" {unknownCut} of them {(unknownCut == 1 ? "is" : "are")} asked only because Service Studio's ownership predicates couldn't be read (status, Capabilities.Ownership), "
                        + "so they couldn't be told apart as system applications (which getApplicationDependencies leaves out)." : "")
                    + " Ask again without refresh: the answers read so far are kept, so the next call gets further.");
            }

            // Each dependency is used, whatever its answer says: one whose answer has no entry for this application (or
            // that failed, or wasn't asked) is listed from the graph, without element detail (see ConsumedBy below).
            List<(string Label, string Why)> missing =
                dependencyRows == null ? [] : DependencyGaps(appId, appName, dependencyRows, rows, answers, others);
            var unanswered = missing.Where(m => m.Why == GapAnswered).Select(m => m.Label).ToList();
            if (unanswered.Count > 0)
            {
                notes.Add(
                    $"consumes lists {unanswered.Count} dependenc{(unanswered.Count == 1 ? "y" : "ies")} (getApplicationDependencies of {appName}) whose GetApplicationConsumedAPI answer has no entry for {appName}: "
                    + $"{string.Join(", ", unanswered)}. Each has FromDependencies: true and an ElementDetail saying the modules and elements {appName} uses from it are not available "
                    + "(no modules listed): that answer is the only source of element detail, and Service Studio itself uses it only in its Forge update check, not as a list of references.");
            }

            // A failed answer and one past the deadline are Consumes problems (above); one not in the application list
            // wasn't asked at all, and no problem says so: each is said where it is.
            var unread = missing.Where(m => m.Why is GapFailed or GapNotAsked).Select(m => m.Label).ToList();
            if (unread.Count > 0)
            {
                notes.Add(
                    $"consumes lists {unread.Count} dependenc{(unread.Count == 1 ? "y" : "ies")} without element detail because {(unread.Count == 1 ? "its" : "their")} GetApplicationConsumedAPI "
                    + $"failed or wasn't asked before the deadline: {string.Join(", ", unread)} (each ElementDetail says which; the Consumes problems name them).");
            }

            var notListed = missing.Where(m => m.Why == GapUnlisted).Select(m => m.Label).ToList();
            if (notListed.Count > 0)
            {
                var one = notListed.Count == 1;
                notes.Add(
                    $"consumes lists {notListed.Count} dependenc{(one ? "y" : "ies")} (getApplicationDependencies of {appName}) not in the environment's application list (ListApplications), "
                    + $"so {(one ? "its" : "their")} GetApplicationConsumedAPI wasn't asked and {(one ? "it has" : "they have")} no element detail: {string.Join(", ", notListed)}. "
                    + "The read-only calls don't tell whether such an application is hidden from the list or was deleted since.");
            }

            var unknownPart = ownershipUnknown.Count == 0 ? ""
                : $", then the {ownershipUnknown.Count} whose ownership Service Studio's predicates couldn't tell (status, Capabilities.Ownership), since they may be system applications";
            consumesSource = dependencies != null
                ? $"GetApplicationConsumedAPI of each application {appName} may use ({asked} of the {others.Count} others asked: its dependencies, from getApplicationDependencies, and "
                    + $"the system applications, such as Users and System Components, which that leaves out{unknownPart}), kept where the user is this application: the server has no call that lists what an application uses. "
                    + "Each dependency is listed even where that answer has no entry for this application (FromDependencies, without element detail). "
                    + $"A system application is never a dependency there, so one whose answer has no entry for {appName} can't be added: for those the server's answer is the only source."
                : $"GetApplicationConsumedAPI of each other application ({asked} of the {others.Count} asked): getApplicationDependencies failed ({dependenciesError}), so every application was asked, "
                    + "kept where the user is this application: the server has no call that lists what an application uses. No dependency could be added from the graph (see the Consumes problem).";
            return rows;
        });

        if (consumedBy != null)
        {
            // GetApplicationConsumedAPI is the only source of element detail, but not of who uses the application: it
            // leaves out applications that reference it (live on 11.55.99: OutSystems UI used by 7 applications by the
            // dependency graph and Studio's consumers, the answer named 2; OUI used by OUIAI, the answer named nobody).
            // Why it leaves them out can't be read on this side: Service Studio's client (OutSystems.Communication
            // ServiceCenterAPI.GetApplicationConsumedAPI) passes the server's App_GetConsumedPublicElements answer
            // (SolutionPack_ApplicationDependency[]) on unfiltered, and the server's implementation is not in any
            // Service Studio assembly. Service Studio calls it in one place only: CheckDependencyStatus, when an
            // installed Forge component is outdated, to feed PackageManager.CheckConsumerStatus (whether the consumers
            // stay compatible with the new version), and its shape is the solution pack's: it is not used as a list of
            // references anywhere. So which applications use this one comes from the dependency graph too: each other
            // application the answer doesn't name is asked for its dependencies (the call oml studio deps makes, kept
            // as deps keeps it), and one that lists this application is a consumer, listed without element detail. That
            // needs only the other applications' dependencies: this application's own call failing changes nothing
            // here.
            var serverKeys =
                consumedBy.Select(r => IdOf(r.GetValueOrDefault("Key"))).OfType<string>()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var serverNames =
                consumedBy.Select(r => r.GetValueOrDefault("Consumer") as string).OfType<string>()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool Named(object a) =>
                (IdOf(Reflect.TryGet(a, "Key")) is { } id && serverKeys.Contains(id))
                || (Reflect.TryGet(a, "Name") is string n && serverNames.Contains(n));
            if (systemFlag)
            {
                // No other application's dependencies list a system application, so asking them (one call each, about
                // 30 on a large environment) can find nothing. Studio's module consumers (GetConsumers of each of its
                // modules, what oml studio consumers reads) name the modules that reference it, and the module list
                // names their application.
                var found =
                    ConsumersByModules(connection, appName, rawDetails, environmentModuleRows, Remaining(), refresh);
                var fromModules = new List<string>();
                foreach (var (consumerApp, label, consumerModules, usedModules) in found.Consumers)
                {
                    if (consumerApp != null
                        && (ReferenceEquals(consumerApp, app) || IdOf(Reflect.TryGet(consumerApp, "Key")) == appId
                        || Named(consumerApp))
                        || consumerApp == null
                            && (serverNames.Contains(label)
                            || string.Equals(label, appName, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    fromModules.Add(label);
                    var row = ConsumerOnlyRow(ModuleConsumersMark, label, consumerApp,
                        $"Not available: Studio's module consumers (GetConsumers) list {string.Join(", ", consumerModules)} of {label} as referencing {string.Join(", ", usedModules)} of {appName}, "
                        + $"but the server's GetApplicationConsumedAPI answer for {appName} has no entry for {label}, so which elements it uses is not known here "
                        + "(oml studio consumers <Module> --element <Name> checks one element).");
                    if (consumerApp == null)
                    {
                        row["Listed"] = false;
                    }

                    consumedBy.Add(row);
                }

                if (fromModules.Count > 0)
                {
                    notes.Add(
                        $"consumedBy lists {fromModules.Count} application{(fromModules.Count == 1 ? "" : "s")} from Studio's module consumers that the server's GetApplicationConsumedAPI answer for {appName} "
                        + $"leaves out: {string.Join(", ", fromModules)}. Each has FromModuleConsumers: true and an ElementDetail naming its modules and the modules of {appName} they reference; "
                        + "the elements it uses are not available (no modules listed).");
                }

                if (found.NoApplication.Count > 0)
                {
                    notes.Add(
                        $"{found.NoApplication.Count} module{(found.NoApplication.Count == 1 ? "" : "s")} that reference {appName} (GetConsumers) {(found.NoApplication.Count == 1 ? "is" : "are")} not in the environment's "
                        + $"module list, so {(found.NoApplication.Count == 1 ? "its" : "their")} application is not known and consumedBy can't name it: {string.Join(", ", found.NoApplication)}.");
                }

                var moduleAsked = found.Modules - found.NotAsked.Count;
                var extensionCount = found.Extensions.Count;
                if (extensionCount > 0)
                {
                    notes.Add(
                        $"The extension{(extensionCount == 1 ? "" : "s")} of {appName} ({string.Join(", ", found.Extensions)}) {(extensionCount == 1 ? "has" : "have")} no consumer list on the server "
                        + "(oml studio consumers says notCovered for an extension), so an application that uses only "
                        + $"{(extensionCount == 1 ? "it" : "them")} and that the server's GetApplicationConsumedAPI answer leaves out is not in consumedBy.");
                }

                if (found.Modules == 0 && extensionCount == 0)
                {
                    Problem(
                        "ConsumedBy",
                        $"{appName} is a system application, which getApplicationDependencies leaves out (no other application's dependencies list it), and none of its modules "
                        + "could be read (its details and the module list name none; see the Details and ModuleNames problems), so Studio's module consumers couldn't be asked either: ConsumedBy is the "
                        + $"server's GetApplicationConsumedAPI answer alone and may lack applications it leaves out. oml studio consumers <Module> lists the modules that reference one of {appName}'s.");
                }
                else if (found.Modules == 0)
                {
                    // Every module of it is an extension: none could be asked, so nothing completed the server's answer
                    // (it read as complete, exit 0).
                    Problem(
                        "ConsumedBy",
                        $"{appName} is a system application, which getApplicationDependencies leaves out (no other application's dependencies list it), and all its modules are extensions "
                        + $"({string.Join(", ", found.Extensions)}), which have no consumer list on the server, so Studio's module consumers couldn't be asked either: ConsumedBy is the "
                        + "server's GetApplicationConsumedAPI answer alone and may lack applications it leaves out. In Service Studio, Find Usages on an extension's element lists who uses it.");
                }

                if (found.Failed.Count > 0)
                {
                    Problem(
                        "ConsumedBy",
                        $"GetConsumers failed for {found.Failed.Count} of the {moduleAsked} module{(moduleAsked == 1 ? "" : "s")} of {appName} asked who references them, so ConsumedBy may lack "
                        + $"applications that use {(found.Failed.Count == 1 ? "it" : "them")} where the server's answer leaves them out: {string.Join("; ", found.Failed)}. Ask again (refresh) to retry them.");
                }

                if (found.NotAsked.Count > 0)
                {
                    Problem(
                        "ConsumedBy",
                        $"ConsumedBy stopped asking at the deadline ({DeadlineText}): {found.NotAsked.Count} of the {found.Modules} modules of {appName} were not asked who references "
                        + $"them, so ConsumedBy may lack applications that use them: {string.Join(", ", found.NotAsked)}. Ask again without refresh: the answers read so far are kept, so the next call gets further.");
                }

                consumedBySource = found.Modules == 0
                    ? $"The server's GetApplicationConsumedAPI answer for {appName} (element detail) alone: {appName} is a system application, which getApplicationDependencies leaves out, and "
                        + (extensionCount > 0
                            ? $"its only modules are extensions ({string.Join(", ", found.Extensions)}), which the server keeps no consumer list for" : "none of its modules could be read")
                        + ", so nothing completed it (see the ConsumedBy problem)."
                    : $"The server's GetApplicationConsumedAPI answer for {appName} (element detail), completed from Studio's module consumers: {appName} is a system application, which "
                    + "getApplicationDependencies leaves out (no other application's dependencies list it), so the dependency graph can't complete it and wasn't asked. GetConsumers of each of its modules "
                    + $"({moduleAsked} of the {found.Modules} asked) names the modules that reference it, and each application of theirs that answer doesn't name is a consumer (FromModuleConsumers)."
                    + (extensionCount > 0
                        ? $" Its {extensionCount} extension{(extensionCount == 1 ? " is" : "s are")} not asked and not covered: the server keeps no consumer list for extensions ({string.Join(", ", found.Extensions)}; see notes)." : "");
            }
            else if (appId == null)
            {
                Problem(
                    "ConsumedBy",
                    $"{appName}'s key has no id to look for in the other applications' dependencies, so ConsumedBy is the server's GetApplicationConsumedAPI answer alone "
                    + "and may lack applications it leaves out. oml studio consumers <Module> lists the modules that reference one.");
                consumedBySource =
                    $"The server's GetApplicationConsumedAPI answer for {appName} alone: its key has no id, so the dependency graph couldn't complete it (see the ConsumedBy problem).";
            }
            else
            {
                var graphCandidates = others.Where(a => !Named(a)).ToList();
                var (graphConsumers, graphNotAsked, graphFailed) =
                    ConsumersByDependencies(connection, graphCandidates, appId, refresh, Remaining());
                var fromGraph = new List<string>();
                foreach (var consumer in graphConsumers)
                {
                    var label = ApplicationLabel(consumer);
                    fromGraph.Add(label);
                    consumedBy.Add(ConsumerOnlyRow(DependenciesMark, label, consumer,
                        $"Not available: getApplicationDependencies of {label} lists {appName}, but the server's GetApplicationConsumedAPI answer for {appName} has no entry for {label}, "
                        + $"so which of {appName}'s modules and elements it uses is not known here (oml studio consumers <Module> lists the modules that reference one)."));
                }

                if (fromGraph.Count > 0)
                {
                    notes.Add(
                        $"consumedBy lists {fromGraph.Count} application{(fromGraph.Count == 1 ? "" : "s")} from the dependency graph that the server's GetApplicationConsumedAPI answer for {appName} "
                        + $"leaves out: {string.Join(", ", fromGraph)}. Each has FromDependencies: true and an ElementDetail saying the modules and elements it uses are not available "
                        + "(no modules listed): that answer is the only source of element detail, and Service Studio itself uses it only in its Forge update check, not as a list of references. "
                        + "oml studio consumers <Module> lists the modules that reference one.");
                }

                var graphAsked = graphCandidates.Count - graphNotAsked.Count;
                if (graphFailed.Count > 0)
                {
                    Problem(
                        "ConsumedBy",
                        $"getApplicationDependencies failed for {graphFailed.Count} of the {graphAsked} application{(graphAsked == 1 ? "" : "s")} asked whether they use {appName}, "
                        + $"so ConsumedBy may lack {(graphFailed.Count == 1 ? "it" : "them")} where the server's answer leaves {(graphFailed.Count == 1 ? "it" : "them")} out: "
                        + string.Join("; ", graphFailed) + ". Ask again (refresh) to retry them.");
                }

                if (graphNotAsked.Count > 0)
                {
                    Problem(
                        "ConsumedBy",
                        $"ConsumedBy stopped asking at the deadline ({DeadlineText}): {graphNotAsked.Count} of the {graphCandidates.Count} applications "
                        + $"the server's answer doesn't name were not asked for their dependencies, so ConsumedBy may lack those that use {appName}: {string.Join(", ", graphNotAsked)}. "
                        + "Ask again without refresh: the answers read so far are kept, so the next call gets further.");
                }

                consumedBySource =
                    $"The server's GetApplicationConsumedAPI answer for {appName} (element detail), completed from the dependency graph: getApplicationDependencies of each "
                    + $"other application that answer doesn't name ({graphAsked} of the {graphCandidates.Count} asked), and each that lists {appName} is a consumer (FromDependencies). "
                    + "getApplicationDependencies leaves out the system applications, so a system application that uses it is here only where the server's answer names it.";
            }
        }

        if (UnnamedModules([exposes, .. consumedBy ?? [], .. consumes ?? []]) is { } unnamed)
        {
            Problem(
                "ModuleNames",
                $"Some modules couldn't be named (their UID matches no module in the environment's module list, and they name no producer): {unnamed}. "
                + "Each keeps its Key (the UID); oml studio modules --details lists every module's Key.");
        }

        if (listedModules != null
            && UnlistedModules(
                listedModules,
                rawDetails,
                [exposes, .. consumedBy ?? [], .. consumes ?? []]) is { Count: > 0 } notListed)
        {
            var one = notListed.Count == 1;
            notes.Add(
                $"{notListed.Count} module{(one ? " here is" : "s here are")} not in the environment's module list: {string.Join(", ", notListed)}. Service Studio's GetModules passes the server's "
                + "list on unfiltered (ListModules, or ListEspaces and ListExtensions), and the server leaves some modules out (Service Center's own ServiceCenter module, the platform's producer, "
                + $"(System) in Manage Dependencies, is one), so oml studio modules, apps, consumers and versions don't know {(one ? "it" : "them")}; this answer names {(one ? "it" : "them")} from the application's details "
                + "or the elements' producer. A module added after the kept module list was read is missing from it too, until refresh reads it again.");
        }

        notes.AddRange(ElementNotes(exposes, consumedBy, consumes, publicElementsRead));
        if (MergedModules([.. consumedBy ?? [], .. consumes ?? []]) is > 0 and var mergedRows)
        {
            notes.Add(
                $"{mergedRows} module row{(mergedRows == 1 ? "" : "s")} of consumedBy and consumes merge the server's repeats: its answer lists a module once per module of the consumer that "
                + "references it, and names that consuming module nowhere. ConsumingModules says how many were merged, the elements are their union; oml studio consumers <Module> names the consuming modules.");
        }

        return Scoped(connection, new
        {
            Application = Reflect.TryGet(app, "Name"),
            Key = KeyId(key),
            Url = url,
            UrlSource = urlSource,
            UrlNote = urlNote,
            Details = details,
            Exposes = exposes,
            ConsumedBy = consumedBy,
            ConsumedBySource = consumedBy == null ? null : consumedBySource,
            Consumes = consumes,
            ConsumesSource = consumes == null ? null : consumesSource,
            Notes = notes,
            Problems = problems,
        });
    }

    /// <summary>
    /// How long, from the start of getApplicationApi, Consumes and ConsumedBy may go on starting calls (one deadline
    /// for both): a call under way still finishes within its own 120 s, so the answer comes back well within the CLI's
    /// 600 s. </summary>
    private static TimeSpan apiDeadline = TimeSpan.FromSeconds(240);

    /// <summary>The deadline as the problems name it.</summary>
    private static string DeadlineText =>
        $"{apiDeadline.TotalSeconds:0} s from the start of the call, one for Consumes and ConsumedBy together";
}
