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
}
