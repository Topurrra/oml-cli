using System.Collections.Concurrent;
using System.Globalization;

namespace ServiceStudioBridge;

/// <summary>
/// What oml studio keeps between calls: the environment's module list, its applications, its public
/// elements, a module's versions and an element's consumer list. Every read tool needs the module
/// list, and the server takes seconds to send it, so fetching it again for each call is most of what
/// a call costs. Nothing here is written to disk: it lives as long as Service Studio does.
///
/// An entry is kept for Config.CacheSeconds (5 minutes by default, 0 to keep nothing) and dropped
/// when a oml studio tool changes the server (uploadModules, createApplication, updateApplication,
/// moveModule). Any read tool takes refresh: true to fetch again now. A result served from the cache
/// says its age (CacheAgeSeconds), and status lists what is kept. forgetKept drops what was fetched
/// before a time: oml calls it after a publish or deploy it made outside oml studio, which cannot see
/// those, so what was fetched since stays kept (a partial answer's next call still gets further).
/// </summary>
internal static partial class Studio
{
    private sealed class CacheEntry
    {
        public required object Data { get; init; }
        public DateTime Fetched { get; init; } = DateTime.UtcNow;
        public int Hits;
        public string? Snapshot { get; init; }
    }

    private static readonly ConcurrentDictionary<string, CacheEntry> cache = new();

    // Only the lookup and publication take the lock. A failed flight is never retained.
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, Lazy<object>> flights = new(StringComparer.Ordinal);
    private static long joined, reused;

    private static string CacheKey(Connection connection, string kind) => $"{connection.Host}|{connection.User}|{kind}";

    /// <summary>How old a kept entry is, null when there is none.</summary>
    private static int? CacheAge(Connection connection, string kind) =>
        cache.TryGetValue(CacheKey(connection, kind), out var entry)
            ? (int)(DateTime.UtcNow - entry.Fetched).TotalSeconds : null;

    private static TimeSpan CacheTtl => TimeSpan.FromSeconds(Math.Max(0, Config.Current.CacheSeconds));

    /// <summary>
    /// The entry for this connection and kind, fetched when there is none, when it is older than the
    /// TTL or when refresh is asked. Age is null when this call fetched it, else its age in seconds.
    /// </summary>
    private static (T Data, int? Age) Cached<T>(
        Connection connection, string kind, bool refresh, Func<Connection, T> fetch) where T : class
    {
        var key = CacheKey(connection, kind);
        Lazy<object> flight;
        lock (CacheLock)
        {
            if (!refresh && cache.TryGetValue(key, out var entry))
            {
                var age = DateTime.UtcNow - entry.Fetched;
                if (age < CacheTtl)
                {
                    Interlocked.Increment(ref entry.Hits);
                    return ((T)entry.Data, (int)age.TotalSeconds);
                }
            }
            if (flights.TryGetValue(key, out var pending))
            {
                flight = pending;
                Interlocked.Increment(ref joined);
            }
            else
            {
                flight = new Lazy<object>(() => fetch(connection));
                flights.Add(key, flight);
            }
        }

        try
        {
            return ((T)flight.Value, null);
        }
        finally
        {
            lock (CacheLock)
            {
                // Invalidation detaches outstanding reads. An older reply must never replace a newer one.
                if (flights.GetValueOrDefault(key) == flight)
                {
                    flights.Remove(key);
                    if (flight.IsValueCreated)
                        cache[key] = new CacheEntry
                        {
                            Data = flight.Value,
                            Snapshot = kind == "modules" ? Guid.NewGuid().ToString("N") : null
                        };
                }
            }
        }
    }

    // A pull can pass its fresh listing to the download step. Do not reuse it across a new
    // listing, a write, a change of account, or a long pause. Version decisions remain fresh.
    private static string? ModuleSnapshot(Connection connection, List<object> list) =>
        cache.TryGetValue(CacheKey(connection, "modules"), out var entry) && ReferenceEquals(entry.Data, list)
            ? entry.Snapshot : null;

    private static List<object> ModulesForDownload(Connection connection, bool refresh, string? snapshot)
    {
        if (!string.IsNullOrEmpty(snapshot) && cache.TryGetValue(CacheKey(connection, "modules"), out var entry)
            && entry.Snapshot == snapshot && DateTime.UtcNow - entry.Fetched < TimeSpan.FromSeconds(30)
            && DateTime.UtcNow - entry.Fetched < CacheTtl)
        {
            Interlocked.Increment(ref reused);
            return (List<object>)entry.Data;
        }
        return Modules(connection, refresh);
    }

    /// <summary>A oml studio tool changed the server (an upload, an application created, changed or moved): what was
    /// kept is stale.</summary>
    public static void ServerChanged()
    {
        lock (CacheLock)
        {
            flights.Clear();
            cache.Clear();
        }
    }

    /// <summary>
    /// forgetKept: drops every kept entry (any environment) fetched before the time, an ISO 8601 text (UTC unless it
    /// says otherwise). An entry fetched again meanwhile stays.
    /// </summary>
    public static object ForgetKept(string before)
    {
        if (!DateTime.TryParse(
            before,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var time))
        {
            throw new ArgumentException($"before is a time such as 2026-12-04T10:00:00Z, not \"{before}\".");
        }

        lock (CacheLock) flights.Clear();
        var dropped = 0;
        foreach (var entry in cache.ToList())
        {
            if (entry.Value.Fetched < time && cache.TryRemove(entry))
            {
                dropped++;
            }
        }

        return new { Before = time.ToString("o", CultureInfo.InvariantCulture), Dropped = dropped, Kept = cache.Count };
    }

    private static List<object> FetchModules(Connection connection) =>
        Run(() => Reflect.Enumerate(Reflect.Call(ApplicationService(connection), "GetModules")), what: "GetModules");

    private static (List<object> Data, int? Age) ModulesCached(Connection connection, bool refresh) =>
        Cached(connection, "modules", refresh, FetchModules);

    private static List<object> Modules(Connection connection, bool refresh = false) =>
        ModulesCached(connection, refresh).Data;

    private static List<object> FetchApplications(Connection connection) =>
        Run(
            () => Reflect.Enumerate(Reflect.Call(ApplicationService(connection), "ListApplications")),
            what: "ListApplications");

    private static (List<object> Data, int? Age) ApplicationsCached(Connection connection, bool refresh) =>
        Cached(connection, "applications", refresh, FetchApplications);

    private static List<object> Applications(Connection connection, bool refresh = false) =>
        ApplicationsCached(connection, refresh).Data;

    private static List<object> FetchPublicElements(Connection connection) =>
        Run(
            () =>
                Reflect.Enumerate(Reflect.Call(ApplicationService(connection), "GetPublicElements", null, null, null)),
            what: "GetPublicElements");

    private static (List<object> Data, int? Age) PublicElementsCached(Connection connection, bool refresh) =>
        Cached(connection, "publicElements", refresh, FetchPublicElements);

    private static List<object> PublicElements(Connection connection, bool refresh = false) =>
        PublicElementsCached(connection, refresh).Data;

    private static List<object> FetchApplicationDependencies(Connection connection, object key) =>
        Run(
            () =>
                Reflect.Enumerate(
                    Reflect.Call(ApplicationService(connection), "GetApplicationDependenciesDetails", key)),
            what: "GetApplicationDependenciesDetails");

    private static List<object> ApplicationDependencies(Connection connection, object key, bool refresh) =>
        Cached(connection, "applicationDependencies:" + KeyId(key), refresh, c => FetchApplicationDependencies(c, key))
            .Data;

    private static List<VersionEntry> FetchVersions(Connection connection, object module, bool gated)
    {
        var key = Reflect.Get(module, "Key");
        List<object> Raw() =>
            Reflect.Enumerate(
                Reflect.Call(ApplicationService(connection), "GetModuleVersions", key, default(DateTime)));
        // Bulk work runs several of these at once, outside the one-at-a-time gate, as the usage
        // search's downloads do; a single tool call takes the gate.
        var raw = gated ? Run(Raw, what: "GetModuleVersions") : Timing.Measure("GetModuleVersions", Raw);
        return raw
            .Select(
                v => new VersionEntry(v, ToInt(Reflect.TryGet(v, "Version")), ToInt(Reflect.TryGet(v, "VersionId"))))
            .OrderByDescending(v => v.Version)
            .ToList();
    }

    private static (List<VersionEntry> Data, int? Age) VersionsCached(
        Connection connection, object module, bool refresh, bool gated) =>
        Cached(
            connection, "versions:" + KeyId(Reflect.Get(module, "Key")), refresh, c => FetchVersions(c, module, gated));

    private static List<VersionEntry> Versions(
        Connection connection, object module, bool refresh = false, bool gated = true) =>
        VersionsCached(connection, module, refresh, gated).Data;

    /// <summary>An element's server consumer list, kept with where it was read from (the producer as open, or its
    /// published version).</summary>
    private sealed record ElementConsumers(List<object> Consumers, string ReadFrom);

    private static string ElementConsumersKind(string? producerId, string elementId) =>
        $"elementConsumers:{producerId}:{elementId}";

    private static void KeepElementConsumers(
        Connection connection, string? producerId, string elementId, List<object> consumers, string readFrom) =>
        cache[CacheKey(connection, ElementConsumersKind(producerId, elementId))] = new CacheEntry
        {
            Data = new ElementConsumers(consumers, readFrom)
        };

    private static ElementConsumers? TryKeptElementConsumers(
        Connection connection, string? producerId, string elementId) =>
        CacheTtl > TimeSpan.Zero
            && cache.TryGetValue(CacheKey(connection, ElementConsumersKind(producerId, elementId)), out var entry)
            && DateTime.UtcNow - entry.Fetched < CacheTtl
            ? entry.Data as ElementConsumers
            : null;

    /// <summary>A module's server consumer list, kept as an element's is.</summary>
    private static void KeepModuleConsumers(Connection connection, string? moduleId, List<object> consumers)
    {
        if (moduleId != null)
        {
            cache[CacheKey(connection, "moduleConsumers:" + moduleId)] = new CacheEntry { Data = consumers };
        }
    }

    private static List<object>? TryKeptModuleConsumers(Connection connection, string? moduleId) =>
        moduleId != null && CacheTtl > TimeSpan.Zero
            && cache.TryGetValue(CacheKey(connection, "moduleConsumers:" + moduleId), out var entry)
            && DateTime.UtcNow - entry.Fetched < CacheTtl
            ? entry.Data as List<object>
            : null;

    /// <summary>What is kept, for status: each kind, how many entries, and the oldest and newest age.</summary>
    private static object CacheStatus()
    {
        var now = DateTime.UtcNow;
        var groups = cache.ToList()
            .GroupBy(e => e.Key.Split('|').Last().Split(':')[0], StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (object)new
            {
                Kind = g.Key,
                Entries = g.Count(),
                Hits = g.Sum(e => e.Value.Hits),
                OldestSeconds = (int)(now - g.Min(e => e.Value.Fetched)).TotalSeconds,
                NewestSeconds = (int)(now - g.Max(e => e.Value.Fetched)).TotalSeconds,
            })
            .ToList();
        return new { TtlSeconds = (int)CacheTtl.TotalSeconds, Kinds = groups,
            Prefetched = Interlocked.Read(ref prefetched), PrefetchPending = Volatile.Read(ref scheduled) != 0,
            Coalesced = Interlocked.Read(ref joined), SnapshotsReused = Interlocked.Read(ref reused) };
    }
}
