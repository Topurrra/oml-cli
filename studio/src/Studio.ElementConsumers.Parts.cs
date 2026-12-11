using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    /// <summary>
    /// No public element by that name. A static record, attribute or entity action is no public element of its own, so
    /// the step names its entity, in the words of each caller: oml studio uses and consumers take a top-level element
    /// only, getElementConsumers takes the entity as element and the record, attribute or action as part.
    /// </summary>
    private static BridgeException NoPublicElement(string element, string? producer, string? kind, string? part) =>
        new($"No module exposes a public element named {element}"
            + (kind != null ? $" of kind {kind}" : string.Empty) + (producer != null ? $" in {producer}" : string.Empty)
            + ". searchPublicElements (oml studio search) finds names that are close."
            + (part == null
                ? " A static record, an attribute or an entity action is not a public element of its own: ask about its entity (oml studio uses and "
                    + "consumers take the entity's name; getElementConsumers takes the entity as element and the record, attribute or action as part)."
                : string.Empty));

    /// <summary>
    /// The part of the element named part, among those Find Usages in all Modules goes down to: an
    /// entity's static records, attributes and entity actions (only Get, when the entity is exposed
    /// read-only), a structure's attributes, a role's actions. An entity action is also found by its
    /// verb (Create for CreateCustomer).
    /// </summary>
    private static PartTarget FindPart(
        object found, string elementName, string described, string part, string? wantedKind)
    {
        var candidates = new List<(string Kind, object Part, string Collection)>();
        candidates.AddRange(
            Reflect.Enumerate(Reflect.TryCall(found, "GetStaticRecords")).Select(r => ("Record", r, "StaticRecords")));
        candidates.AddRange(
            Reflect.Enumerate(Reflect.TryGet(found, "EntityAttributes") ?? Reflect.TryGet(found, "StructureAttributes"))
                .Select(a => ("Attribute", a, "Attributes")));
        var readOnly = Reflect.TryGet(found, "ExposeReadOnly") is true;
        candidates.AddRange(Reflect.Enumerate(Reflect.TryGet(found, "EntityActions"))
            .Where(a => !readOnly || a.GetType().Name == "GetEntity")
            .Select(a => ("Action", a, "EntityActions")));
        candidates.AddRange(
            Reflect.Enumerate(Reflect.TryGet(found, "RoleActions")).Select(a => ("Action", a, "RoleActions")));
        if (candidates.Count == 0)
        {
            throw new BridgeException(
                $"{described} has no parts Find Usages in all Modules searches for: it goes below the top level only for an entity's static "
                + "records, attributes and entity actions, a structure's attributes and a role's actions. Leave part out to search for the element itself.");
        }

        string NameOf(object o) => Reflect.TryGet(o, "Name") as string ?? string.Empty;
        var named = candidates
            .Where(c => wantedKind == null || c.Kind == wantedKind)
            .Where(c => string.Equals(NameOf(c.Part), part, StringComparison.OrdinalIgnoreCase)
                || (c.Kind == "Action"
                    && string.Equals(NameOf(c.Part), part + elementName, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (named.Count == 0)
        {
            var available = candidates
                .Where(c => wantedKind == null || c.Kind == wantedKind)
                .GroupBy(c => c.Kind)
                .Select(g =>
                {
                    var names =
                        g.Select(c => NameOf(c.Part)).Where(n => n.Length > 0).Order(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                    return $"{g.Key.ToLowerInvariant()}s: {string.Join(", ", names)}";
                });
            throw new BridgeException(
                $"{described} has no {(wantedKind ?? "part").ToLowerInvariant()} named {part}. It has {string.Join("; ", available)}."
                + (readOnly ? " It's exposed read-only, so consumers can use only its Get action." : string.Empty));
        }

        if (named.Count > 1)
        {
            throw new BridgeException($"{described} has {named.Count} parts named {part}: "
                + string.Join(
                    ", ",
                    named.Select(c => $"a {c.Kind.ToLowerInvariant()}"))
                        + ". Pass partKind (Record, Attribute or Action).");
        }

        var (partKind, target, collection) = named[0];
        // Service Studio finds a record or an attribute in a consumer by the producer's key, which its
        // copy keeps as OriginalKey, and an action by its kind (each entity or role has one of each).
        return new PartTarget(partKind, NameOf(target), collection,
            partKind == "Action" ? null : KeyId(Reflect.TryGet(target, "Key")),
            partKind == "Action" ? Reflect.TryGet(target, "AbstractObjectKind") : null);
    }

    /// <summary>
    /// Find Usages in all Modules without its results pane, started in the background: each consumer
    /// on the server's list, plus the modules open in Service Studio that reference the element
    /// although their published version doesn't, searched for the element (or its part), with how
    /// many places in each use it. Those that use it come first; those that don't stay listed, with 0.
    /// One search runs at a time, apart from oml studio's other calls.
    /// </summary>
    private static UsageJob StartUsageSearch(
        Connection connection,
        UsageApi usage,
        object match,
        string readFrom,
        List<object> consumers,
        object elementKey,
        PartTarget? part, string? producerId, List<object> modules, string request)
    {
        var toSearch = new List<ConsumerToSearch>();
        var listed = new HashSet<string>();
        foreach (var consumer in consumers)
        {
            var id = KeyId(Reflect.TryGet(consumer, "Key"));
            if (id != null && Reflect.TryGet(consumer, "Key") is { } key && listed.Add(id))
            {
                toSearch.Add(new ConsumerToSearch(Reflect.TryGet(consumer, "Name") as string ?? id, key, null));
            }
        }

        // As Service Studio does: an open module is searched as open, unsaved changes included, and one
        // the server doesn't list (its reference isn't published yet) is added when it has the reference.
        var addedFromTabs = new List<string>();
        foreach (var tab in OpenTabs(connection))
        {
            if (Reflect.TryGet(tab, "OwnerESpace") is not { } eSpace
                || KeyId(Reflect.TryGet(eSpace, "Key")) is not { } id || id == producerId)
            {
                continue;
            }

            var index = toSearch.FindIndex(c => KeyId(c.Key) == id);
            if (index >= 0)
            {
                toSearch[index] = toSearch[index] with { Open = eSpace };
                continue;
            }

            try
            {
                if (usage.KeyFind.Invoke(elementKey, [eSpace]) != null && Reflect.TryGet(eSpace, "Key") is { } key)
                {
                    var name = Reflect.TryGet(eSpace, "Name") as string ?? id;
                    toSearch.Add(new ConsumerToSearch(name, key, eSpace));
                    addedFromTabs.Add(name);
                }
            }
            catch (Exception ex)
            {
                Log.Info(
                    $"getElementConsumers: checking open {Reflect.TryGet(eSpace, "Name")} failed ({Reflect.Unwrap(ex).Message})");
            }
        }

        var job = new UsageJob(request, connection, DescribeElement(match), part?.Describe, toSearch.Count);
        job.Work = Task.Run(() =>
        {
            searchSlot.Wait();
            try
            {
                job.Waiting = false;
                var found = new ConcurrentDictionary<string, UsageResult>();
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(SearchTimeoutSeconds));
                try
                {
                    Parallel.ForEach(
                        toSearch,
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = SearchDownloads,
                            CancellationToken = cancel.Token
                        },
                        c =>
                    {
                        found[KeyId(c.Key)!] = SearchConsumer(connection, usage, c, elementKey, part);
                        Interlocked.Increment(ref job.Done);
                    });
                }
                catch (OperationCanceledException) { } // Reported in the result: the consumers without one weren't searched in time.

                return UsageOutcome(
                    match,
                    readFrom,
                    toSearch,
                    addedFromTabs,
                    new Dictionary<string, UsageResult>(found),
                    part,
                    modules);
            }
            finally
            {
                job.Finished = DateTime.UtcNow;
                searchSlot.Release();
            }
        });
        usageJobs[job.Id] = job;
        return job;
    }

    /// <summary>The search's result, once done, else its progress and the job id that collects it.</summary>
    private static object Collect(UsageJob job, int seconds, int? limit)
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
            Element = job.Element,
            Part = job.Part,
            Status = job.Waiting ? "Waiting" : "Searching",
            Searched = job.Done,
            Of = job.Total,
            Seconds = elapsed,
            Job = job.Id,
            Note = (job.Waiting ? "Waiting for another search to finish first. "
                : $"Searched {job.Done} of {job.Total} consumers in {elapsed} s. ")
                + $"It goes on in the background: call getElementConsumers with job \"{job.Id}\" (nothing else) for the result; each call waits up to "
                + $"{CallBudgetSeconds} s for it. Other oml studio calls can run meanwhile.",
        });
    }

    /// <summary>The result of a finished search, paged as each call asks.</summary>
    private static Func<int?, object> UsageOutcome(
        object match,
        string readFrom,
        List<ConsumerToSearch> toSearch,
        List<string> addedFromTabs,
        Dictionary<string, UsageResult> results, PartTarget? part, List<object> modules)
    {
        var applicationByKey = new Dictionary<string, string?>();
        foreach (var m in modules)
        {
            if (KeyId(Reflect.TryGet(m, "Key")) is { } id)
            {
                applicationByKey.TryAdd(id, Reflect.TryGet(m, "ApplicationName") as string);
            }
        }

        var rows = new List<Dictionary<string, object?>>();
        var notSearched = new List<object>();
        foreach (var c in toSearch.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            var id = KeyId(c.Key)!;
            if (!results.TryGetValue(id, out var result))
            {
                notSearched.Add(new { Name = c.Name, Reason = $"not searched within {SearchTimeoutSeconds} s" });
                continue;
            }

            if (result.Problem != null)
            {
                notSearched.Add(new { Name = c.Name, Reason = result.Problem });
                continue;
            }

            rows.Add(new Dictionary<string, object?>
            {
                ["Name"] = c.Name,
                ["Key"] = id,
                ["Application"] = applicationByKey.GetValueOrDefault(id),
                ["Usages"] = result.Usages,
                ["ReadFrom"] = result.ReadFrom,
            });
        }

        // Those that use it first, so a limited page shows them; then those that don't (0), each by name.
        rows = rows.OrderBy(r => (int)r["Usages"]! == 0).ToList();
        var using_ = rows.Count(r => (int)r["Usages"]! > 0);
        var target = part == null ? DescribeElement(match) : $"{part.Describe} of {DescribeElement(match)}";
        return limit => new
        {
            Element = DescribeElement(match),
            Part = part?.Describe,
            ReadFrom = readFrom,
            Searched = toSearch.Count,
            Using = using_,
            Note = (part == null
                    ? "Each consumer searched, as Find Usages in all Modules does; those that use the element come first. Usages 0: the module "
                        + "references the element but nothing in it uses it (an unused dependency), or its reference is out of date. "
                    : $"The server lists consumers of {DescribeElement(match)} only; each was searched for {part.Describe}, as Find Usages in all Modules "
                        + "does; those that use it come first. Usages 0: the module uses the element but not this part, or its reference is out of date. ")
                + "A module is read as open in Service Studio, unsaved changes included, or as its published version, loaded in memory (nothing is "
                + "written). Usages counts what Find Usages lists: each mention in an expression, each other property that points at it, a call and "
                + "what reads its result. A reference entity's own settings (Identifier, Label, Order By, indexes) aren't counted for an attribute, though "
                + "Find Usages lists them.",
            AddedFromOpenTabs = addedFromTabs.Count > 0 ? addedFromTabs : null,
            Consumers = Page(rows, limit, null),
            Unchecked = notSearched.Count > 0 ? notSearched : null,
            UncheckedNote = notSearched.Count > 0
                ? $"These couldn't be searched, so whether they use {target} is unknown." : null,
        };
    }
}
