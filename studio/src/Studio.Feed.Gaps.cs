using System.Globalization;
using System.Reflection;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    /// <summary>Studio's ownership predicate of the system applications (Users, Service Center, System Components),
    /// which getApplicationDependencies leaves out.</summary>
    private const string SystemApplicationFlag = "IsSystemApplication";

    /// <summary>The marks of a row found outside the server's GetApplicationConsumedAPI answer: by the dependency
    /// graph, or by Studio's module consumers.</summary>
    private const string DependenciesMark = "FromDependencies";
    private const string ModuleConsumersMark = "FromModuleConsumers";

    /// <summary>Why a dependency has no element detail (DependencyGaps).</summary>
    private const string GapAnswered = "answered", GapFailed = "failed", GapNotAsked = "notAsked", GapUnlisted =
        "unlisted";

    /// <summary>
    /// An application found only in the dependency graph (getApplicationDependencies): role is Consumer (it uses this
    /// one) or Producer (this one uses it). Modules is null (the server's answer gives no element detail for it, and an
    /// empty list would read as "uses nothing"); FromDependencies marks it and ElementDetail says why there is none.
    /// </summary>
    private static Dictionary<string, object?> DependencyOnlyRow(
        string role, string label, object? application, string elementDetail, string mark = DependenciesMark) => new()
        {
            ["Name"] = label,
            [role] = label,
            ["Key"] = application == null ? null : Reflect.TryGet(application, "Key"),
            ["ApplicationKind"] = application == null ? null : Reflect.TryGet(application, "ApplicationKind")?.ToString(),
            ["Modules"] = null,
            [mark] = true,
            ["ElementDetail"] = elementDetail,
        };

    /// <summary>A ConsumedBy row found outside the server's answer (mark: FromDependencies or FromModuleConsumers), as
    /// DependencyOnlyRow.</summary>
    private static Dictionary<string, object?> ConsumerOnlyRow(
        string mark, string label, object? application, string elementDetail) =>
        DependencyOnlyRow("Consumer", label, application, elementDetail, mark);

    /// <summary>
    /// Who references a system application's modules, by Studio's module consumers (GetConsumers, kept as oml studio
    /// consumers keeps it), asked several at once until the deadline. Its modules: those of its details, then those the
    /// module list puts in it (by key, each once). Consumers: each application whose modules reference them, in the
    /// order found, with its modules and the application's own modules they reference (Application null when the module
    /// list names an application the application list lacks); NoApplication: referencing modules the module list lacks,
    /// as "Name (key)"; Failed: each module that failed, with the reason; NotAsked: those not started before the
    /// deadline; Modules: how many there are to ask; Extensions: its extensions, never asked (the server keeps no
    /// consumer list for extensions, as oml studio consumers says). </summary>
    private static (List<(object? Application, string Label, List<string> ConsumerModules, List<string> UsedModules)> Consumers, List<string> NoApplication,
        List<string> Failed, List<string> NotAsked, int Modules, List<string> Extensions) ConsumersByModules(
            Connection connection,
            string appName,
            object? rawDetails,
            List<object>? moduleRows,
        TimeSpan deadline, bool refresh)
    {
        var own = new List<(object Key, string Id, string Name)>();
        var extensions = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in Reflect.Enumerate(Reflect.TryGet(rawDetails, "Modules"))
            .Concat(
                (moduleRows ?? []).Where(
                    m =>
                        string.Equals(
                            Reflect.TryGet(m, "ApplicationName") as string,
                            appName,
                            StringComparison.OrdinalIgnoreCase))))
        {
            if (Reflect.TryGet(module, "Key") is { } moduleKey && KeyId(moduleKey) is { } id && seen.Add(id))
            {
                var name = Reflect.TryGet(module, "Name") as string ?? id;
                if (string.Equals(
                    Reflect.TryGet(module, "Kind")?.ToString(), "Extension", StringComparison.OrdinalIgnoreCase))
                {
                    extensions.Add(name);
                }
                else
                {
                    own.Add((moduleKey, id, name));
                }
            }
        }

        var answers = new List<object>?[own.Count];
        var errors = new string?[own.Count];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Parallel.For(0, own.Count, new ParallelOptions { MaxDegreeOfParallelism = ConsumedApiWorkers }, i =>
        {
            if (clock.Elapsed >= deadline)
            {
                return;
            }

            try
            {
                var kept = refresh ? null : TryKeptModuleConsumers(connection, own[i].Id);
                var consumers =
                    kept
                    ?? Ungated(
                        "GetConsumers",
                        () =>
                            Reflect.Enumerate(
                                Reflect.Call(ApplicationService(connection), "GetConsumers", own[i].Key)));
                if (kept == null)
                {
                    KeepModuleConsumers(connection, own[i].Id, consumers);
                }

                answers[i] = consumers;
            }
            catch (Exception ex)
            {
                errors[i] = Reflect.Unwrap(ex).Message;
                answers[i] = [];
            }
        });

        var applicationOfModule = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in moduleRows ?? [])
        {
            if (KeyId(Reflect.TryGet(row, "Key")) is { } id)
            {
                applicationOfModule.TryAdd(id, Reflect.TryGet(row, "ApplicationName") as string);
            }
        }

        var byApplication =
            new Dictionary<string, (List<string> ConsumerModules, List<string> UsedModules)>(
                StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        var noApplication = new List<string>();
        for (var i = 0; i < own.Count; i++)
        {
            foreach (var consumer in answers[i] ?? [])
            {
                var consumerId = KeyId(Reflect.TryGet(consumer, "Key"));
                var consumerName = Reflect.TryGet(consumer, "Name") as string ?? consumerId ?? "(unnamed)";
                if (consumerId == null || !applicationOfModule.TryGetValue(consumerId, out var applicationName)
                    || string.IsNullOrEmpty(applicationName))
                {
                    var text = $"{consumerName} ({consumerId ?? "no key"})";
                    if (!noApplication.Contains(text))
                    {
                        noApplication.Add(text);
                    }

                    continue;
                }

                if (!byApplication.TryGetValue(applicationName, out var entry))
                {
                    entry = ([], []);
                    byApplication[applicationName] = entry;
                    order.Add(applicationName);
                }

                if (!entry.ConsumerModules.Contains(consumerName))
                {
                    entry.ConsumerModules.Add(consumerName);
                }

                if (!entry.UsedModules.Contains(own[i].Name))
                {
                    entry.UsedModules.Add(own[i].Name);
                }
            }
        }

        var applications = Applications(connection);
        var consumersFound = order.Select(name => (
            Application: applications.FirstOrDefault(
                a => string.Equals(Reflect.TryGet(a, "Name") as string, name, StringComparison.OrdinalIgnoreCase)),
            Label: name, byApplication[name].ConsumerModules, byApplication[name].UsedModules)).ToList();
        var failed =
            own.Select((m, i) => errors[i] == null ? null : $"{m.Name}: {errors[i]}").OfType<string>().ToList();
        var notAsked = own.Where((_, i) => answers[i] == null).Select(m => m.Name).ToList();
        return (consumersFound, noApplication, failed, notAsked, own.Count, extensions);
    }

    /// <summary>
    /// The consumers (ConsumedBy rows) the environment's application list lacks, by key, else name: each is marked
    /// Listed false and named in the order the server gave them.
    /// </summary>
    private static List<string> UnlistedConsumers(
        List<Dictionary<string, object?>> consumedBy, IEnumerable<object> applications)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var application in applications)
        {
            if (IdOf(Reflect.TryGet(application, "Key")) is { } id)
            {
                ids.Add(id);
            }

            if (Reflect.TryGet(application, "Name") is string { Length: > 0 } name)
            {
                names.Add(name);
            }
        }

        var unlisted = new List<string>();
        foreach (var row in consumedBy)
        {
            var id = IdOf(row.GetValueOrDefault("Key"));
            var name = row.GetValueOrDefault("Consumer") as string ?? row.GetValueOrDefault("Name") as string;
            if ((id != null && ids.Contains(id)) || (name != null && names.Contains(name)))
            {
                continue;
            }

            row["Listed"] = false;
            unlisted.Add(name ?? id ?? "(unnamed)");
        }

        return unlisted;
    }

    /// <summary>
    /// Which of the candidates list the application among their dependencies (getApplicationDependencies, kept as oml
    /// studio deps keeps it), asked several at once until the deadline: Consumers in the candidates' order, NotAsked
    /// those not started before it, Failed each that failed with the reason (never left out in silence).
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1859:Use concrete types when possible for improved performance",
        Justification = "Read-only list contract on parameter")]
    private static (List<object> Consumers, List<string> NotAsked, List<string> Failed) ConsumersByDependencies(
        Connection connection, IReadOnlyList<object> candidates, string appId, bool refresh, TimeSpan deadline)
    {
        var uses = new bool?[candidates.Count];
        var errors = new string?[candidates.Count];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Parallel.For(0, candidates.Count, new ParallelOptions { MaxDegreeOfParallelism = ConsumedApiWorkers }, i =>
        {
            if (clock.Elapsed >= deadline)
            {
                return;
            }

            try
            {
                var key = Reflect.Get(candidates[i], "Key") ?? throw new BridgeException("it has no key");
                uses[i] =
                    DependenciesUngated(connection, key, refresh)
                        .Any(
                            d =>
                                string.Equals(
                                    IdOf(Reflect.TryGet(d, "Key")), appId, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                errors[i] = Reflect.Unwrap(ex).Message;
                uses[i] = false;
            }
        });
        var consumers = candidates.Where((_, i) => uses[i] == true).ToList();
        var notAsked = candidates.Where((_, i) => uses[i] == null).Select(ApplicationLabel).ToList();
        var failed =
            candidates.Select((c, i) => errors[i] == null ? null : $"{ApplicationLabel(c)}: {errors[i]}")
                .OfType<string>().ToList();
        return (consumers, notAsked, failed);
    }

    /// <summary>An application's dependencies (GetApplicationDependenciesDetails), kept under the key oml studio deps
    /// keeps them, outside the one-at-a-time gate.</summary>
    private static List<object> DependenciesUngated(Connection connection, object key, bool refresh) =>
        Cached(
            connection,
            "applicationDependencies:" + KeyId(key),
            refresh,
            c => Ungated("GetApplicationDependenciesDetails",
            () => Reflect.Enumerate(Reflect.Call(ApplicationService(c), "GetApplicationDependenciesDetails", key))))
                .Data;

    /// <summary>A server call outside the one-at-a-time gate (several at once, as bulk work does), still with Run's 120
    /// s timeout.</summary>
    private static T Ungated<T>(string what, Func<T> body) => Timing.Measure(what, () =>
    {
        var task = Task.Run(body);
        if (!task.Wait(TimeSpan.FromSeconds(120)))
        {
            throw new BridgeException($"Service Studio didn't answer {what} within 120 s.");
        }

        return task.Result;
    });

    /// <summary>
    /// The dependencies (getApplicationDependencies of this application) that Consumes rows lack, each added to rows as
    /// a Producer from the graph with the reason it has no element detail; rows are sorted by name again. Why: answered
    /// (its GetApplicationConsumedAPI answered, with no entry for this application), failed, notAsked (not before the
    /// deadline) or unlisted (not in the application list, so not asked).
    /// </summary>
    private static List<(string Label, string Why)> DependencyGaps(
        string? appId,
        string appName,
        IEnumerable<object> dependencyRows,
        List<Dictionary<string, object?>> rows,
            IEnumerable<(object Producer, List<object>? Users, string? Error)> answers,
            IReadOnlyList<object> others)
    {
        var have =
            rows.Select(r => IdOf(r.GetValueOrDefault("Key"))).OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var answered = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (producer, _, error) in answers)
        {
            if (IdOf(Reflect.TryGet(producer, "Key")) is { } id)
            {
                answered.TryAdd(id, error);
            }
        }

        var missing = new List<(string Label, string Why)>();
        foreach (var dependency in dependencyRows)
        {
            if (IdOf(Reflect.TryGet(dependency, "Key")) is not { } id
                || string.Equals(id, appId, StringComparison.OrdinalIgnoreCase) || !have.Add(id))
            {
                continue;
            }

            var application =
                others.FirstOrDefault(
                    a => string.Equals(IdOf(Reflect.TryGet(a, "Key")), id, StringComparison.OrdinalIgnoreCase));
            var label = ApplicationLabel(application ?? dependency);
            var isAnswered = answered.TryGetValue(id, out var error) && error == null;
            var why = isAnswered ? $"its GetApplicationConsumedAPI answer has no entry for {appName}"
                : answered.ContainsKey(id) ? $"its GetApplicationConsumedAPI failed ({error}; see the Consumes problem)"
                : application == null
                    ? "it is not in the environment's application list (ListApplications), so it wasn't asked"
                : "it wasn't asked before the deadline (see the Consumes problem)";
            rows.Add(DependencyOnlyRow("Producer", label, application ?? dependency,
                $"Not available: getApplicationDependencies of {appName} lists {label}, but {why}, so which of its modules and elements {appName} uses is not known here "
                + "(oml studio consumers <Module> lists the modules that reference one)."));
            missing.Add(
                (
                    label,
                    isAnswered ? GapAnswered : answered.ContainsKey(id) ? GapFailed : application == null ? GapUnlisted
                        : GapNotAsked));
        }

        rows.Sort(
            (a, b) => string.Compare(a["Name"] as string, b["Name"] as string, StringComparison.OrdinalIgnoreCase));
        return missing;
    }

    /// <summary>
    /// The modules of API rows and of the application's details that the environment's module list lacks, as "Name
    /// (key)", each once: those with a name (the unnamed ones are the ModuleNames problem).
    /// </summary>
    private static List<string> UnlistedModules(
        HashSet<string> listed, object? rawDetails, IEnumerable<Dictionary<string, object?>?> apis)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unlisted = new List<string>();
        void Add(string? id, string? name)
        {
            if (id != null && !string.IsNullOrEmpty(name) && !listed.Contains(id) && seen.Add(id))
            {
                unlisted.Add($"{name} ({id})");
            }
        }

        foreach (var module in Reflect.Enumerate(Reflect.TryGet(rawDetails, "Modules")))
        {
            Add(IdOf(Reflect.TryGet(module, "Key")), Reflect.TryGet(module, "Name") as string);
        }

        foreach (var module in apis.OfType<Dictionary<string, object?>>()
            .SelectMany(a => (a.GetValueOrDefault("Modules") as List<Dictionary<string, object?>>) ?? []))
        {
            Add(module.GetValueOrDefault("Key") as string, module.GetValueOrDefault("Module") as string);
        }

        return unlisted;
    }

    /// <summary>How many module rows of consumed API rows merge more than one of the server's rows (ConsumingModules
    /// above 1).</summary>
    private static int MergedModules(IEnumerable<Dictionary<string, object?>> apis) =>
        apis.SelectMany(a => (a.GetValueOrDefault("Modules") as List<Dictionary<string, object?>>) ?? [])
            .Count(m => m.GetValueOrDefault("ConsumingModules") is int n && n > 1);

    /// <summary>Studio's ownership flags of an application by its key (StudioFlags; the self-test hands in its
    /// own).</summary>
    private static Func<object?, string[]?> applicationFlags = key => StudioFlags(key, application: true);

    /// <summary>
    /// The applications Consumes asks, in the order it asks them: those whose elements this one can use. With
    /// dependencies (the keys getApplicationDependencies answers), each dependency and each application Studio's
    /// ownership predicates flag (system, read-only, OutSystems: what getApplicationDependencies leaves out), then the
    /// others whose flags couldn't be read (they may be system applications, so they are asked too, last, under the
    /// same deadline); OwnershipUnknown names those. Without dependencies (that call failed), every application.
    /// </summary>
    private static (List<object> Candidates, List<string> OwnershipUnknown) ConsumesCandidates(
        IReadOnlyList<object> others, HashSet<string>? dependencies, Func<object?, string[]?> flagsOf)
    {
        if (dependencies == null)
        {
            return (others.ToList(), []);
        }

        var candidates = new List<object>();
        var unknown = new List<object>();
        foreach (var other in others)
        {
            var otherKey = Reflect.TryGet(other, "Key");
            if (IdOf(otherKey) is { } id && dependencies.Contains(id))
            {
                candidates.Add(other);
                continue;
            }

            switch (flagsOf(otherKey))
            {
                case { Length: > 0 }:
                    candidates.Add(other);
                    break;
                case null:
                    unknown.Add(other);
                    break;
            }
        }

        return ([.. candidates, .. unknown], unknown.Select(ApplicationLabel).ToList());
    }

    /// <summary>An application's name for a message: its Name, else its key, else "(unnamed)".</summary>
    private static string ApplicationLabel(object application) =>
        Reflect.TryGet(application, "Name") as string ?? KeyId(Reflect.TryGet(application, "Key")) ?? "(unnamed)";

    /// <summary>
    /// What the answer says once about its elements: how many have no description (the API answers never give one; the
    /// environment's public elements give it where there is one), and how many consumed elements' kinds are not known.
    /// </summary>
    private static List<string> ElementNotes(
        Dictionary<string, object?>? exposes,
        List<Dictionary<string, object?>>? consumedBy,
        List<Dictionary<string, object?>>? consumes,
        bool publicElementsRead = true)
    {
        // Each element once: an exposed element is listed again under each application that uses it, so rows are
        // grouped by module (its Key, else its name) and element name.
        static List<Dictionary<string, object?>> ElementsOf(IEnumerable<Dictionary<string, object?>?> apis) =>
            apis.OfType<Dictionary<string, object?>>()
            .SelectMany(a => (a.GetValueOrDefault("Modules") as List<Dictionary<string, object?>>) ?? [])
            .SelectMany(m => ((m.GetValueOrDefault("PublicElements") as List<Dictionary<string, object?>>) ?? [])
                .Select(
                    e =>
                        (
                            Id: $"{m.GetValueOrDefault("Key") as string ?? m.GetValueOrDefault("Module") as string}|{e.GetValueOrDefault("Name")}",
                            Element: e)))
            .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
            .Select(
                g =>
                    g.Select(x => x.Element)
                        .FirstOrDefault(e => e.GetValueOrDefault("Description") is string { Length: > 0 })
                ?? g.Select(x => x.Element).FirstOrDefault(e => e.GetValueOrDefault("Kind") is string { Length: > 0 })
                    ?? g.First().Element)
            .ToList();
        static string Elements(int n) => $"{n} element{(n == 1 ? "" : "s")}";
        var all = ElementsOf([exposes, .. consumedBy ?? [], .. consumes ?? []]);
        var consumed = ElementsOf([.. consumedBy ?? [], .. consumes ?? []]);
        var notes = new List<string>();
        var undescribed = all.Count(e => e.GetValueOrDefault("Description") is not string { Length: > 0 });
        if (undescribed > 0)
        {
            notes.Add(
                (undescribed == all.Count ? $"No element here has a description ({Elements(all.Count)})"
                    : $"{undescribed} of the {Elements(all.Count)} have no description")
                + ": the environment's public elements (GetPublicElements) are where a description comes from (the API answers never carry one), and "
                + (publicElementsRead ? "they give none for " + (undescribed == 1 ? "it." : "them.")
                    : "they couldn't be read (see the ElementNames problem)."));
        }

        var kindless = consumed.Count(e => e.GetValueOrDefault("Kind") is not string { Length: > 0 });
        if (kindless > 0)
        {
            notes.Add($"{kindless} of the {consumed.Count} used elements (consumedBy, consumes) have no kind: "
                + (publicElementsRead
                    ? "neither Exposes nor the environment's public elements name " + (kindless == 1 ? "it" : "them")
                    + " by key"
                    : "Exposes doesn't name " + (kindless == 1 ? "it" : "them")
                        + " by key and the environment's public elements couldn't be read (see the ElementNames problem)")
                + ", and the server's answer gives the producer module's kind, not the element's.");
        }

        return notes;
    }

    /// <summary>
    /// The provider's GetApplicationConsumedAPI for one application, kept as the module list is. It answers who uses
    /// the application: one entry per application that uses its elements (Name, Key, APIHash and ApplicationKind are
    /// that user's), each with the application's own modules and the elements of them it uses.
    /// </summary>
    private static List<object> ConsumedApi(Connection connection, object appKey, bool refresh, bool gated = true)
    {
        List<object> Fetch(Connection c)
        {
            List<object> Raw() => Reflect.Enumerate(Reflect.Call(c.Provider, "GetApplicationConsumedAPI", appKey));
            if (gated)
            {
                return Run(Raw, what: "GetApplicationConsumedAPI");
            }

            // Several at once, outside the one-at-a-time gate, as bulk work does; still with Run's timeout.
            return Timing.Measure("GetApplicationConsumedAPI", () =>
            {
                var task = Task.Run(Raw);
                if (!task.Wait(TimeSpan.FromSeconds(120)))
                {
                    throw new BridgeException("Service Studio didn't answer GetApplicationConsumedAPI within 120 s.");
                }

                return task.Result;
            });
        }

        return Cached(connection, "consumedApi:" + IdOf(appKey), refresh, Fetch).Data;
    }

    /// <summary>How many applications' GetApplicationConsumedAPI Consumes asks at once.</summary>
    private const int ConsumedApiWorkers = 4;

    /// <summary>
    /// Each application's GetApplicationConsumedAPI answer, or why it failed, in the applications' order; NotAsked
    /// names those not started before the deadline (never left out in silence).
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1859:Use concrete types when possible for improved performance",
        Justification = "Read-only list contract on parameter")]
    private static (List<(object Producer, List<object>? Users, string? Error)> Answers, List<string> NotAsked) ConsumedApis(
        Connection connection, IReadOnlyList<object> applications, bool refresh, TimeSpan deadline)
    {
        var answers = new (object Producer, List<object>? Users, string? Error)?[applications.Count];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Parallel.For(0, applications.Count, new ParallelOptions { MaxDegreeOfParallelism = ConsumedApiWorkers }, i =>
        {
            if (clock.Elapsed >= deadline)
            {
                return;
            }

            var producer = applications[i];
            try
            {
                var key = Reflect.Get(producer, "Key") ?? throw new BridgeException("it has no key");
                answers[i] = (producer, ConsumedApi(connection, key, refresh, gated: false), null);
            }
            catch (Exception ex)
            {
                answers[i] = (producer, null, Reflect.Unwrap(ex).Message);
            }
        });
        var notAsked =
            applications.Where((_, i) => answers[i] == null)
                .Select(a => Reflect.TryGet(a, "Name") as string ?? KeyId(Reflect.TryGet(a, "Key")) ?? "(unnamed)")
                .ToList();
        return (answers.OfType<(object Producer, List<object>? Users, string? Error)>().ToList(), notAsked);
    }
    /// <summary>
    /// ConsumedBy: the application's GetApplicationConsumedAPI answer, one row per application that uses its elements:
    /// Consumer (and Name) is that application, Modules the used application's own modules with the elements it uses.
    /// InApplication marks the application's use of its own elements (one module of it using another). ApplicationApi
    /// then marks consumers the application list lacks (Listed false) and adds those the dependency graph finds
    /// (FromDependencies). </summary>
    private static List<Dictionary<string, object?>> ConsumedByRows(
        string? appId, string appName, IEnumerable<object> answer, ApiNames names) =>
        answer.Select(entry =>
        {
            var row = ApplicationApiRow(entry, names, consumed: true);
            row["Consumer"] = row.GetValueOrDefault("Name");
            var entryId = IdOf(Reflect.TryGet(entry, "Key"));
            if (entryId != null ? entryId == appId
                : string.Equals(row.GetValueOrDefault("Name") as string, appName, StringComparison.OrdinalIgnoreCase))
            {
                row["InApplication"] = true;
            }

            return row;
        }).ToList();

    /// <summary>
    /// Consumes: from each other application's GetApplicationConsumedAPI answer, the entry whose user is this
    /// application: Producer (and Name, Key, ApplicationKind) is the application used, Modules its modules with the
    /// elements this one uses. The entry's own hashes and kind are the user's (this application's), so they are not
    /// carried. Failed: each application whose answer failed, with the reason. Sorted by producer.
    /// </summary>
    private static (List<Dictionary<string, object?>> Rows, List<string> Failed) ConsumesRows(
        string? appId,
            string appName,
            IEnumerable<(object Producer, List<object>? Users, string? Error)> answers,
            ApiNames names)
    {
        var rows = new List<Dictionary<string, object?>>();
        var failed = new List<string>();
        foreach (var (producer, users, error) in answers)
        {
            var producerName = Reflect.TryGet(producer, "Name") as string;
            if (users == null)
            {
                failed.Add($"{producerName ?? "(unnamed)"}: {error ?? "no answer"}");
                continue;
            }

            foreach (var entry in users)
            {
                var entryId = IdOf(Reflect.TryGet(entry, "Key"));
                var isThis =
                    entryId != null ? entryId == appId
                    : string.Equals(
                        Reflect.TryGet(entry, "Name") as string, appName, StringComparison.OrdinalIgnoreCase);
                if (!isThis)
                {
                    continue;
                }

                var used = ApplicationApiRow(entry, names, consumed: true);
                var row = new Dictionary<string, object?>
                {
                    ["Name"] = producerName,
                    ["Producer"] = producerName,
                    ["Key"] = Reflect.TryGet(producer, "Key"),
                    ["ApplicationKind"] = Reflect.TryGet(producer, "ApplicationKind")?.ToString(),
                    ["Modules"] = used["Modules"],
                };
                rows.Add(row);
            }
        }

        rows.Sort(
            (a, b) => string.Compare(a["Name"] as string, b["Name"] as string, StringComparison.OrdinalIgnoreCase));
        return (rows, failed);
    }

    /// <summary>
    /// What an application exposes and who uses it, as the server answers them, asked of the connection's provider
    /// (ServerCommunicationsProvider's GetApplicationAPI and GetApplicationConsumedAPI, what Service Studio's
    /// application pages call): the ServiceCenter ApplicationManagementService declares both, but there they only throw
    /// NotImplementedException. GetApplicationConsumedAPI answers the applications that use this one's elements (not
    /// the ones it uses): it becomes ConsumedBy. A part that fails is named in problems and comes back null.
    /// </summary>
    private static (object? ExposedApi, List<object>? ConsumedBy) ExposesAndConsumedBy(
        object provider, object key, List<Dictionary<string, object?>> problems)
    {
        var exposed = Part(problems, "Exposes", () =>
            Run(() => Reflect.Call(provider, "GetApplicationAPI", key), what: "GetApplicationAPI")
                ?? throw new BridgeException("GetApplicationAPI answered nothing."));
        var consumedBy = Part(problems, "ConsumedBy", () =>
            Run(
                () => Reflect.Enumerate(Reflect.Call(provider, "GetApplicationConsumedAPI", key)),
                what: "GetApplicationConsumedAPI"));
        return (exposed, consumedBy);
    }

    /// <summary>
    /// The commits since start (both sides of ListCommits' pair: modules and extensions) and the developer operations,
    /// asked of the connection's provider (ServerCommunicationsProvider's ListCommits and GetDeveloperOperations): the
    /// ServiceCenter PublishService behind Provider.PublishService declares both, but there they only throw
    /// NotImplementedException. A part that fails is named in problems and comes back null.
    /// </summary>
    private static (List<object>? Commits, List<Dictionary<string, object?>>? Operations) CommitsAndOperations(
        object provider, DateTime start, List<Dictionary<string, object?>> problems)
    {
        var commits = Part(problems, "ListCommits", () =>
        {
            var pair =
                Run(() => Reflect.Call(provider, "ListCommits", 0, 0, start), what: "ListCommits")
                ?? throw new BridgeException("ListCommits answered nothing.");
            var all = new List<object>();
            string[] sides = ["First", "Second"];
            foreach (var side in sides)
            {
                all.AddRange(Reflect.Enumerate(Reflect.TryGet(pair, side)));
            }

            return all;
        });

        var operations = Part(problems, "DeveloperOperations", () =>
            Run(
                () => Reflect.Enumerate(Reflect.Call(provider, "GetDeveloperOperations", start)),
                what: "GetDeveloperOperations")
                .Select(o => Reflect.Pick(o, "DeveloperUsername", "ESpaceName"))
                .ToList());
        return (commits, operations);
    }
}
