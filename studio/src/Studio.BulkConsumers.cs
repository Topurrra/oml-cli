using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace ServiceStudioBridge;

/// <summary>
/// Consumers of many modules, or of many public elements, in one call. The module list is fetched
/// once for all of them, and an element's producer is loaded once for every element asked of it —
/// loading a producer is most of what one getElementConsumers call costs. Each element's list is
/// kept as a single call's would be, so asking again is answered from what is kept.
///
/// A run that outlasts the call budget goes on in the background and returns a job id, as
/// getElementConsumers' usage search does.
/// </summary>
internal static partial class Studio
{
    private const int ProducerLoads = 2;   // Service Studio loads two modules at a time for Find Usages in all Modules

    private sealed class ConsumersJob(string what, Connection connection, int total)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
        public string What { get; } = what;
        public Connection Connection { get; } = connection;
        public int Total { get; } = total;
        public DateTime Started { get; } = DateTime.UtcNow;
        public int Done;
        public volatile bool Waiting = true;
        public DateTime? Finished;
        public Task<Func<int?, object>>? Work;
        public ConcurrentQueue<Dictionary<string, object?>> Rows { get; } = new();
    }

    private static readonly ConcurrentDictionary<string, ConsumersJob> consumersJobs = new();
    private static readonly SemaphoreSlim consumersSlot = new(1, 1);

    /// <summary>Collects a bulk consumers run, or reports an unknown job. Null when the id is no bulk job.</summary>
    private static object? CollectConsumersJob(string job, int? limit)
    {
        var started = DateTime.UtcNow;
        foreach (var old in consumersJobs.Values.Where(j => j.Finished < started.AddMinutes(-JobRetentionMinutes)))
        {
            consumersJobs.TryRemove(old.Id, out _);
        }

        return consumersJobs.TryGetValue(job.Trim(), out var running)
            ? CollectConsumers(running, CallBudgetSeconds, limit) : null;
    }

    /// <summary>
    /// Consumers of several modules in one call: the server's list for each, sorted by name, each
    /// consumer with its application, as getConsumers gives them for one.
    /// </summary>
    public static object GetConsumersBulk(string? host, string modules, bool refresh, string? job, int? limit)
    {
        if (!string.IsNullOrWhiteSpace(job))
        {
            return CollectConsumersJob(job, limit)
                ?? throw new BridgeException(
                    $"No consumers job {job}: it finished over {JobRetentionMinutes} minutes ago, or Service Studio restarted since.");
        }

        var names = Split(modules);
        if (names.Length == 0)
        {
            throw new ArgumentException("modules is required: the modules' names or keys, comma-separated.");
        }

        var connection = Pick(host);
        var (list, listAge) = ModulesCached(connection, refresh);
        var wanted = new List<object>();
        foreach (var name in names)
        {
            wanted.Add(FindModuleOrKey(name, list));
        }

        var work = new ConsumersJob("modules", connection, wanted.Count);
        work.Work = Task.Run(() =>
        {
            consumersSlot.Wait();
            try
            {
                work.Waiting = false;
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(SearchTimeoutSeconds));
                try
                {
                    // One server call per module, a few at a time as the usage search downloads consumers.
                    Parallel.ForEach(
                        wanted,
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = DownloadWorkers,
                            CancellationToken = cancel.Token
                        },
                        module =>
                    {
                        var row = new Dictionary<string, object?>
                        {
                            ["Name"] = Reflect.TryGet(module, "Name"),
                            ["Key"] = KeyId(Reflect.TryGet(module, "Key")),
                            ["Application"] = Reflect.TryGet(module, "ApplicationName"),
                        };
                        try
                        {
                            var key = Reflect.Get(module, "Key");
                            var id = KeyId(key);
                            var kept = refresh ? null : TryKeptModuleConsumers(connection, id);
                            var consumers =
                                kept
                                ?? Timing.Measure(
                                    "GetConsumers",
                                    () =>
                                        Reflect.Enumerate(
                                            Reflect.Call(ApplicationService(connection), "GetConsumers", key)));
                            if (kept == null)
                            {
                                KeepModuleConsumers(connection, id, consumers);
                            }

                            row["Consumers"] =
                                Page(
                                    ConsumerRows(consumers, list),
                                    limit,
                                    null,
                                    cacheAge: Oldest(
                                        listAge, kept == null ? null : CacheAge(connection, "moduleConsumers:" + id)));
                        }
                        catch (Exception ex)
                        {
                            var error = Reflect.Unwrap(ex);
                            Log.Info(
                                $"getConsumers: {Reflect.TryGet(module, "Name")} failed ({error.GetType().Name}: {error.Message})");
                            row["Status"] = "failed";
                            row["Reason"] = error.Message;
                        }

                        work.Rows.Enqueue(row);
                        Interlocked.Increment(ref work.Done);
                    });
                }
                catch (OperationCanceledException) { } // Reported in the result: the modules without a row weren't reached in time.

                return ConsumersOutcome(work, "Modules", ModuleBulkNote);
            }
            finally
            {
                work.Finished = DateTime.UtcNow;
                consumersSlot.Release();
            }
        });
        consumersJobs[work.Id] = work;
        return CollectConsumers(work, CallBudgetSeconds, limit);
    }

    /// <summary>
    /// Consumers of several public elements in one call: the server's list for each, as
    /// getElementConsumers gives it for one (no usage counts). Elements of one producer are read
    /// together, so the producer is loaded once for all of them.
    /// </summary>
    public static object GetElementConsumersBulk(
        string? host,
        string elements,
        string? producer,
        string? kind,
        string? part,
        bool? countUsages,
        bool refresh, string? job, int? limit)
    {
        if (!string.IsNullOrWhiteSpace(job))
        {
            return CollectConsumersJob(job, limit)
                ?? throw new BridgeException(
                    $"No consumers job {job}: it finished over {JobRetentionMinutes} minutes ago, or Service Studio restarted since.");
        }

        if (part != null || countUsages == true)
        {
            throw new ArgumentException(
                "elements lists consumers only: a usage count (countUsages or part) searches one element's consumers, so ask for one element.");
        }

        var names = Split(elements);
        if (names.Length == 0)
        {
            throw new ArgumentException("elements is required: the public elements' exact names, comma-separated.");
        }

        var connection = Pick(host);
        var (publicElements, _) = PublicElementsCached(connection, refresh);
        var (list, listAge) = ModulesCached(connection, refresh);
        var api = ElementConsumersMembers();
        var wantedKind = kind == null ? null : ElementKind(kind);

        // Each name resolved to one element, or a row saying why it couldn't be.
        var rows = new List<Dictionary<string, object?>>();
        var byProducer =
            new Dictionary<string, List<(string ElementId, object Match)>>(StringComparer.OrdinalIgnoreCase);
        var producerKeys =
            new Dictionary<string, (object Key, string? Id, string Module)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in names)
        {
            // An entry may name its own producer ("Producer:Element"), so elements of several
            // producers can be asked for in one call; producer applies to the entries without one.
            var colon = entry.IndexOf(':');
            var name = colon < 0 ? entry : entry[(colon + 1)..].Trim();
            var wantedProducer = colon < 0 ? producer : entry[..colon].Trim();
            var matches = publicElements
                .Where(
                    e => string.Equals(Reflect.TryGet(e, "Name") as string, name, StringComparison.OrdinalIgnoreCase))
                .Where(
                    e =>
                        wantedKind == null
                        || string.Equals(
                            ElementKind(Reflect.TryGet(e, "Type")?.ToString()),
                            wantedKind,
                            StringComparison.OrdinalIgnoreCase))
                .Where(e => FromProducer(e, wantedProducer))
                .ToList();
            if (matches.Count == 0)
            {
                rows.Add(
                    new Dictionary<string, object?>
                    {
                        ["Element"] = name,
                        ["Status"] = "failed",
                        ["Reason"] =
                            $"No module exposes a public element named {name}"
                            + (wantedProducer != null ? $" in {wantedProducer}" : string.Empty)
                            + ". searchPublicElements finds names that are close."
                    });
                continue;
            }

            if (matches.Count > 1)
            {
                rows.Add(
                    new Dictionary<string, object?>
                    {
                        ["Element"] = name,
                        ["Status"] = "ambiguous",
                        ["Reason"] =
                            $"{matches.Count} public elements match: {string.Join("; ", matches.Select(DescribeElement))}. Pass producer (and kind) to pick one."
                    });
                continue;
            }

            var match = matches[0];
            if (Reflect.TryGet(match, "IsExtension") is true)
            {
                rows.Add(
                    new Dictionary<string, object?>
                    {
                        ["Element"] = name,
                        ["Status"] = "failed",
                        ["Reason"] =
                            $"{DescribeElement(match)} comes from an extension, which has no OML to read the element from."
                    });
                continue;
            }

            var elementId = KeyId(Reflect.TryGet(match, "Key"));
            var producerKey = Reflect.TryGet(match, "ApplicationKey");
            var producerId = KeyId(producerKey);
            if (elementId == null || producerKey == null || producerId == null)
            {
                rows.Add(
                    new Dictionary<string, object?>
                    {
                        ["Element"] = name,
                        ["Status"] = "failed",
                        ["Reason"] = "The element or its producer has no key."
                    });
                continue;
            }

            // Already kept from an earlier call: answered without loading the producer again.
            if (!refresh && TryKeptElementConsumers(connection, producerId, elementId) is { } kept)
            {
                rows.Add(
                    ElementRow(
                        match,
                        kept.Consumers,
                        kept.ReadFrom,
                        list,
                        limit,
                        Oldest(listAge, CacheAge(connection, ElementConsumersKind(producerId, elementId)))));
                continue;
            }

            if (!byProducer.TryGetValue(producerId, out var group))
            {
                byProducer[producerId] = group = [];
                producerKeys[producerId] =
                    (producerKey, producerId, Reflect.TryGet(match, "ApplicationName") as string ?? string.Empty);
            }

            group.Add((elementId, match));
        }

        var total = byProducer.Values.Sum(g => g.Count);
        if (total == 0)
        {
            // Every name was answered from what is kept, or refused: nothing to load.
            return Scoped(connection, ConsumersResult(names.Length, rows, 0, "Elements", ElementBulkNote, limit));
        }

        var work = new ConsumersJob("elements", connection, names.Length);
        work.Work = Task.Run(() =>
        {
            consumersSlot.Wait();
            try
            {
                work.Waiting = false;
                // The names resolved without a producer load (kept from an earlier call, or refused) come first.
                foreach (var row in rows)
                {
                    work.Rows.Enqueue(row);
                    Interlocked.Increment(ref work.Done);
                }

                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(SearchTimeoutSeconds));
                try
                {
                    // Two producers loaded at a time, as Service Studio loads modules for Find Usages.
                    Parallel.ForEach(
                        byProducer,
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = ProducerLoads,
                            CancellationToken = cancel.Token
                        },
                        group =>
                        SearchProducerGroup(
                            connection, api, list, listAge, limit, producerKeys[group.Key], group.Value, work));
                }
                catch (OperationCanceledException) { } // Reported in the result: the elements without a row weren't reached in time.

                return ConsumersOutcome(work, "Elements", ElementBulkNote);
            }
            finally
            {
                work.Finished = DateTime.UtcNow;
                consumersSlot.Release();
            }
        });
        consumersJobs[work.Id] = work;
        return CollectConsumers(work, CallBudgetSeconds, limit);
    }

    private static void SearchProducerGroup(
        Connection connection,
        ElementConsumersApi api,
        List<object> list,
        int? listAge,
        int? limit,
        (object Key, string? Id, string Module) producer,
        List<(string ElementId, object Match)> elements,
        ConsumersJob work)
    {
        var (key, id, module) = producer;
        Dictionary<string, List<object>> found;
        string readFrom;
        try
        {
            (found, readFrom) =
                ProducerConsumers(connection, api, module, id, key, elements.Select(e => e.ElementId).ToList());
        }
        catch (Exception ex)
        {
            var error = Reflect.Unwrap(ex);
            Log.Info($"getElementConsumers: reading {module} failed ({error.GetType().Name}: {error.Message})");
            foreach (var (_, match) in elements)
            {
                work.Rows.Enqueue(
                    new Dictionary<string, object?>
                    {
                        ["Element"] = DescribeElement(match),
                        ["Status"] = "failed",
                        ["Reason"] = error.Message
                    });
                Interlocked.Increment(ref work.Done);
            }

            return;
        }

        foreach (var (elementId, match) in elements)
        {
            if (found.TryGetValue(elementId, out var consumers))
            {
                KeepElementConsumers(connection, id, elementId, consumers, readFrom);
                work.Rows.Enqueue(ElementRow(match, consumers, readFrom, list, limit, listAge));
            }
            else
            {
                work.Rows.Enqueue(new Dictionary<string, object?>
                {
                    ["Element"] = DescribeElement(match),
                    ["Status"] = "failed",
                    ["Reason"] =
                        $"{module}'s published version has no {DescribeElement(match)}: it may be in a version not published yet. "
                        + "Open the module in Service Studio, or publish it, then ask again.",
                });
            }

            Interlocked.Increment(ref work.Done);
        }
    }

    /// <summary>One element's row; cacheAge: the oldest of its kept consumer list and the module list that names the
    /// consumers, null when both were fetched now.</summary>
    private static Dictionary<string, object?> ElementRow(
        object match, List<object> consumers, string readFrom, List<object> list, int? limit, int? cacheAge) => new()
        {
            ["Element"] = DescribeElement(match),
            ["Producer"] = ProducerName(match),
            ["Kind"] = ElementKind(Reflect.TryGet(match, "Type")?.ToString()),
            ["ReadFrom"] = readFrom,
            ["Consumers"] = Page(ConsumerRows(consumers, list), limit, null, cacheAge: cacheAge),
        };

    /// <summary>
    /// Several elements' consumer lists from one producer, read once: as open in Service Studio when
    /// it is, else its published version downloaded and loaded in memory. An element the open module
    /// doesn't have (not published yet) is looked for in the published version too.
    /// </summary>
    private static (Dictionary<string, List<object>> Found, string ReadFrom) ProducerConsumers(
        Connection connection,
        ElementConsumersApi api,
        string producerModule, string? producerId, object producerKey, List<string> elementIds)
    {
        var found = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);
        var service = ApplicationService(connection);
        var from = $"{producerModule} as open in Service Studio";
        var tab = OpenTab(connection, producerModule);
        if (Reflect.TryGet(tab, "OwnerESpace") is { } open && KeyId(Reflect.TryGet(open, "Key")) == producerId)
        {
            Run(() =>
            {
                foreach (var id in elementIds)
                {
                    // A read of the live module may meet an edit under way: the published version is read instead.
                    try
                    {
                        if (FindReferenceable(api, open, id) is { } element)
                        {
                            found[id] = Reflect.Enumerate(api.GetConsumers.Invoke(service, [element]));
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Info(
                            $"getElementConsumers: reading {producerModule} as open failed ({Reflect.Unwrap(ex).Message}); loading its published version");
                    }
                }

                return true;
            }, what: "GetConsumers(element)");
        }

        var missing = elementIds.Where(id => !found.ContainsKey(id)).ToList();
        if (missing.Count == 0)
        {
            return (found, from);
        }

        from = $"{producerModule}'s published version, loaded in memory";
        // Outside the one-at-a-time gate, as the usage search's downloads and loads are: two
        // producers load at once, and the server calls run with them.
        var (_, bytes) = Timing.Measure("DownloadESpace", () => Download(connection, 0, producerKey));
        loadSlot.Wait();
        try
        {
            var eSpace = api.Load.Invoke(null, [bytes, null, null, null, null, null, null])
                ?? throw new BridgeException($"Service Studio loaded nothing from {producerModule}'s OML.");
            try
            {
                foreach (var id in missing)
                {
                    if (FindReferenceable(api, eSpace, id) is { } element)
                    {
                        found[id] =
                            Timing.Measure(
                                "GetConsumers(element)",
                                () => Reflect.Enumerate(api.GetConsumers.Invoke(service, [element])));
                    }
                }
            }
            finally
            {
                (eSpace as IDisposable)?.Dispose();
            }
        }
        finally
        {
            loadSlot.Release();
        }

        return (found, from);
    }

    private static object CollectConsumers(ConsumersJob job, int seconds, int? limit)
    {
        bool done;
        try
        {
            done = job.Work!.Wait(TimeSpan.FromSeconds(seconds));
        }
        catch (AggregateException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }

        if (done)
        {
            return Scoped(job.Connection, job.Work.Result(limit));
        }

        var elapsed = (int)(DateTime.UtcNow - job.Started).TotalSeconds;
        return Scoped(job.Connection, new
        {
            Status = job.Waiting ? "Waiting" : "Searching",
            Done = job.Done,
            Of = job.Total,
            Seconds = elapsed,
            Job = job.Id,
            Note = (job.Waiting ? "Waiting for another consumers run to finish first. "
                : $"Read {job.Done} of {job.Total} in {elapsed} s. ")
                + $"It goes on in the background: call with job \"{job.Id}\" (nothing else) for the result; each call waits up to {CallBudgetSeconds} s for it. "
                + "Other oml studio calls can run meanwhile.",
        });
    }

    private static Func<int?, object> ConsumersOutcome(ConsumersJob job, string itemsName, string note)
    {
        var rows = job.Rows.ToList();
        var seconds = (int)((job.Finished ?? DateTime.UtcNow) - job.Started).TotalSeconds;
        return limit => ConsumersResult(job.Total, rows, seconds, itemsName, note, limit);
    }

    private const string ModuleBulkNote =
        "Each module's consumers are the server's list, as getConsumers gives them for one module.";

    private const string ElementBulkNote =
        "Each element's consumers are the server's list, as getElementConsumers gives them for one element "
        + "(no usage counts: countUsages and part take one element).";

    private static Dictionary<string, object?> ConsumersResult(
        int total, List<Dictionary<string, object?>> rows, int seconds, string itemsName, string note, int? limit)
    {
        var failed = rows.Count(r => r.ContainsKey("Status"));
        return new Dictionary<string, object?>
        {
            ["Selected"] = total,
            ["Reached"] = rows.Count,
            ["Failed"] = failed,
            ["Seconds"] = seconds,
            ["Note"] =
                note
                + (failed > 0
                ? " A row with a Status says why it has no consumers: failed, or ambiguous (several producers expose that name)." : string.Empty),
            ["Unreached"] = rows.Count < total ? total - rows.Count : null,
            [itemsName] = Page(rows, limit, null),
        };
    }
}
