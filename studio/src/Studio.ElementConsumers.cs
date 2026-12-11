using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace ServiceStudioBridge;

/// <summary>
/// The modules that reference one public element: the list Service Studio's Find Usages in all
/// Modules asks the server for before it searches each module. By default oml studio stops at the
/// list. The server takes the element itself, not its key: Service Studio passes the element of the
/// producer it has open, and oml studio does the same, or loads the producer's published version in
/// memory when it isn't open. An extension has no such element (it has no OML), so it isn't covered.
///
/// On request, or for a part of an element (a static record, an attribute, an entity or role
/// action), oml studio goes on as Find Usages in all Modules does: it loads each consumer (as open,
/// or its published version, in memory), finds its reference to the element, or to the part, and
/// counts what in the module refers to it. The server knows consumers per top-level element only,
/// so a part's are searched among its element's.
/// </summary>
internal static partial class Studio
{
    private sealed record ElementConsumersApi(
        MethodInfo Load, Type Referenceable, Type Container, PropertyInfo Children, MethodInfo GetConsumers);

    /// <summary>
    /// The public Service Studio members the usage count reads: what refers to an object, Find
    /// Usages' own test of whether a referer uses it, the properties and expression mentions it
    /// reports as usages, the parts it searches along with an element, and the global key that
    /// finds a producer's element among a consumer's references.
    /// </summary>
    private sealed record UsageApi(
        PropertyInfo Referers,
        PropertyInfo UserVisible,
        MethodInfo IsBeingUsed,
        MethodInfo GetParent,
        PropertyInfo DirectChildren,
        PropertyInfo Properties,
        MethodInfo PropertyVisible,
        MethodInfo PropertyValue,
        Type TypeRecordDefinition,
        PropertyInfo TypePropertyDescriptor,
        Type PropertyObject,
        PropertyInfo AssociatedProperty,
        PropertyInfo AsPropertyDescriptor,
        MethodInfo Locations,
        Type ListType,
        Type AnonymousAttribute,
        PropertyInfo AnonymousParent,
        Type? ObjectExpression,
        Type Argument,
        object ArgumentParameter,
        object LinkTarget,
        Type EventFilter,
        object EventFilterAttribute,
        Type[] Calls,
        Type NamedRecord,
        MethodInfo Attributes,
        Type Entity,
        PropertyInfo IdentifierType,
        PropertyInfo IsStaticEntity,
        MethodInfo StaticRecords,
        Type ElementAction,
        Type Role,
        PropertyInfo RoleException,
        MethodInfo KeyCreate,
        MethodInfo KeyFind);

    /// <summary>A part of an element, as Find Usages in all Modules finds its copy in a consumer's reference.</summary>
    private sealed record PartTarget(
        string Kind, string Name, string Collection, string? OriginalKey, object? ActionKind)
    {
        public string Describe => $"{Name} ({Kind.ToLowerInvariant()})";
    }

    /// <summary>One module to search: its name and key, and its tab when it's open in Service Studio.</summary>
    private sealed record ConsumerToSearch(string Name, object Key, object? Open);

    /// <summary>What a consumer's search found: its usages, where it was read, or why it couldn't be.</summary>
    private sealed record UsageResult(int Usages, string ReadFrom, string? Problem);

    /// <summary>The part kinds Find Usages in all Modules takes below a top-level element, as partKind names
    /// them.</summary>
    private static readonly string[] PartKinds = ["Record", "Attribute", "Action"];

    // Service Studio downloads four consumers at a time for Find Usages in all Modules, and loads two.
    private const int SearchDownloads = 4;
    private const int SearchLoads = 2;
    private const int SearchTimeoutSeconds = 1200;

    // An MCP client gives up on a call after about a minute: a search still running by then is collected with job.
    private const int CallBudgetSeconds = 45;
    private const int JobRetentionMinutes = 10;

    /// <summary>A usage search, under way or done: a call returns its result once done, else its progress and
    /// id.</summary>
    private sealed class UsageJob(string request, Connection connection, string element, string? part, int total)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
        public string Request { get; } = request;
        public Connection Connection { get; } = connection;
        public string Element { get; } = element;
        public string? Part { get; } = part;
        public int Total { get; } = total;
        public DateTime Started { get; } = DateTime.UtcNow;
        public int Done;
        public volatile bool Waiting = true;
        public DateTime? Finished;
        public Task<Func<int?, object>>? Work;
    }

    private static readonly ConcurrentDictionary<string, UsageJob> usageJobs = new();
    private static readonly SemaphoreSlim searchSlot = new(1, 1);
    private static readonly SemaphoreSlim loadSlot = new(SearchLoads, SearchLoads);

    public static object GetElementConsumers(
        string? host,
        string? element,
        string? producer,
        string? kind,
        string? part,
        string? partKind,
        bool? countUsages,
        string? job, int? limit, bool refresh)
    {
        var started = DateTime.UtcNow;
        foreach (var old in usageJobs.Values.Where(j => j.Finished < started.AddMinutes(-JobRetentionMinutes)))
        {
            usageJobs.TryRemove(old.Id, out _);
        }

        if (!string.IsNullOrWhiteSpace(job))
        {
            // A bulk run's job collects here too: one job argument for both kinds of search.
            if (CollectConsumersJob(job, limit) is { } bulk)
            {
                return bulk;
            }

            var running = usageJobs.GetValueOrDefault(job.Trim())
                ?? throw new BridgeException(
                    $"No search job {job}: it finished over {JobRetentionMinutes} minutes ago, or Service Studio restarted since. "
                    + "Call getElementConsumers with element (and part) to search again.");
            return Collect(running, CallBudgetSeconds, limit);
        }

        if (string.IsNullOrWhiteSpace(element))
        {
            throw new BridgeException("element is required (or job, to collect a search's result).");
        }

        // Arguments first: these checks need no Service Studio.
        string? wantedPartKind = null;
        if (partKind != null)
        {
            wantedPartKind =
                PartKinds.FirstOrDefault(k => string.Equals(k, partKind, StringComparison.OrdinalIgnoreCase))
                ?? throw new BridgeException($"partKind is Record, Attribute or Action, not {partKind}.");
            if (string.IsNullOrWhiteSpace(part))
            {
                throw new BridgeException("partKind needs a part: the name of the record, attribute or action.");
            }
        }

        part = string.IsNullOrWhiteSpace(part) ? null : part.Trim();
        if (part != null && countUsages == false)
        {
            throw new BridgeException(
                "The server lists consumers of top-level elements only, so a part's consumers come from searching each consumer of its "
                + "element: part always counts usages. Leave countUsages out.");
        }

        var counting = part != null || countUsages == true;
        // The same search asked again while it runs (a client that gave up on the first call) joins it.
        var request = string.Join("|", host, element, producer, kind, part, wantedPartKind).ToLowerInvariant();
        if (counting && usageJobs.Values.FirstOrDefault(j => j.Request == request && j.Finished == null) is { } same)
        {
            return Collect(same, CallBudgetSeconds, limit);
        }

        var connection = Pick(host);
        var matches = PublicElementsNamed(connection, element, producer, kind, refresh);
        if (matches.Count == 0)
        {
            throw NoPublicElement(element, producer, kind, part);
        }

        if (matches.Count > 1)
        {
            throw new BridgeException(
                $"{matches.Count} public elements match: {string.Join("; ", matches.Select(DescribeElement))}. "
                + "Pass the producer (and kind, if one producer has several) of the one you mean.");
        }

        var match = matches[0];
        if (Reflect.TryGet(match, "IsExtension") is true)
        {
            throw new BridgeException(
                $"{DescribeElement(match)} comes from an extension, which oml studio can't cover. Service Studio's Find Usages in all "
                + "Modules, which this tool follows, asks the server about an element of a module it has loaded, and an extension has no OML to load; "
                + "the server's module-level consumer list (getConsumers) has none for extensions either.");
        }

        var api = ElementConsumersMembers();
        var usage = counting ? UsageMembers() : null;
        var service = ApplicationService(connection);
        var producerKey =
            Reflect.Get(match, "ApplicationKey")
            ?? throw new BridgeException("The public element has no producer key.");
        var elementId = KeyId(Reflect.Get(match, "Key")) ?? throw new BridgeException("The public element has no key.");
        var producerId = KeyId(producerKey);
        // The service's own name for the producer (ServiceCenter, not (System)), as Service Studio's tab shows it.
        var producerModule = Reflect.TryGet(match, "ApplicationName") as string ?? string.Empty;
        var elementName = Reflect.TryGet(match, "Name") as string ?? element;

        // Everything the search needs from the producer's element is read while it's loaded: the
        // server's consumer list, the element's global key, and the part.
        (List<object> Consumers, object? Key, PartTarget? Part) Read(object found) => (
            Reflect.Enumerate(api.GetConsumers.Invoke(service, [found])),
            usage?.KeyCreate.Invoke(null, [found]),
            part == null ? null : FindPart(found, elementName, DescribeElement(match), part, wantedPartKind));

        // As Service Studio does: the producer as open, when it is (any version holds the element's
        // key), else its published version downloaded and loaded in memory. That load is most of what
        // this call costs, so the consumer list read from it is kept for the next call. Only the list:
        // a usage count needs the element itself, so it loads the producer again.
        (List<object> Consumers, object? Key, PartTarget? Part, string ReadFrom) ReadProducer()
        {
            var from = $"{producerModule} as open in Service Studio";
            var tab = OpenTab(connection, producerModule);
            if (Reflect.TryGet(tab, "OwnerESpace") is { } open && KeyId(Reflect.TryGet(open, "Key")) == producerId)
            {
                var readOpen = Run(() =>
                {
                    // A read of the live module may meet an edit under way: then the published version is read instead.
                    object? found = null;
                    try
                    {
                        found = FindReferenceable(api, open, elementId);
                    }
                    catch (Exception ex)
                    {
                        Log.Info(
                            $"getElementConsumers: reading {producerModule} as open failed ({Reflect.Unwrap(ex).Message}); loading its published version");
                    }

                    return found == null ? ((List<object> Consumers, object? Key, PartTarget? Part)?)null : Read(found);
                }, what: "GetConsumers(element)");
                if (readOpen is { } opened)
                {
                    return (opened.Consumers, opened.Key, opened.Part, from);
                }
            }

            from = $"{producerModule}'s published version, loaded in memory";
            var (_, bytes) =
                Run(() => Download(connection, 0, producerKey), timeoutSeconds: 300, what: "DownloadESpace");
            (List<object> Consumers, object? Key, PartTarget? Part) read = Run(() =>
            {
                var eSpace = api.Load.Invoke(null, [bytes, null, null, null, null, null, null])
                    ?? throw new BridgeException($"Service Studio loaded nothing from {producerModule}'s OML.");
                try
                {
                    var found = FindReferenceable(api, eSpace, elementId)
                        ?? throw new BridgeException(
                            $"{producerModule}'s published version has no {DescribeElement(match)}: it may be in a version not "
                            + "published yet. Ask the user to open the module in Service Studio, or publish it, then try again.");
                    return Read(found);
                }
                finally
                {
                    (eSpace as IDisposable)?.Dispose();
                }
            }, what: "Load producer + GetConsumers(element)");
            return (read.Consumers, read.Key, read.Part, from);
        }

        var (modules, modulesAge) = ModulesCached(connection, refresh);
        if (!counting)
        {
            var (kept, age) = Cached(connection, ElementConsumersKind(producerId, elementId), refresh, _ =>
            {
                var read = ReadProducer();
                return new ElementConsumers(read.Consumers, read.ReadFrom);
            });
            return Scoped(connection, new
            {
                Element = DescribeElement(match),
                ReadFrom = kept.ReadFrom,
                CacheAgeSeconds = Oldest(modulesAge, age),
                Note = "The server's list, from the consumers' published versions: a module with unpublished changes to its references can be missing, "
                    + "or listed when it no longer uses the element. countUsages: true searches each one and counts its usages.",
                Consumers = Page(ConsumerRows(kept.Consumers, modules), limit, null),
            });
        }

        var (consumers, elementKey, partTarget, readFrom) = ReadProducer();
        var search =
            StartUsageSearch(
                connection, usage!, match, readFrom, consumers, elementKey!, partTarget, producerId, modules, request);
        return Collect(search, Math.Max(5, CallBudgetSeconds - (int)(DateTime.UtcNow - started).TotalSeconds), limit);
    }
}
