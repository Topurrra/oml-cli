namespace ServiceStudioBridge;

internal static partial class Studio
{
    private static int activeTools, scheduled;
    private static long lastActivity, prefetched;
    private static readonly Dictionary<string, long> nextPrefetch = new(StringComparer.Ordinal);

    private sealed class Activity : IDisposable
    {
        public void Dispose()
        {
            Interlocked.Exchange(ref lastActivity, Environment.TickCount64);
            Interlocked.Decrement(ref activeTools);
        }
    }

    internal static IDisposable ToolActivity()
    {
        Interlocked.Increment(ref activeTools);
        return new Activity();
    }

    // Idle means the bridge has had no foreground requests for three seconds.
    private static bool Quiet() => Volatile.Read(ref activeTools) == 0
        && Environment.TickCount64 - Interlocked.Read(ref lastActivity) >= 3000;

    private static void SchedulePrefetch(string prefix)
    {
        if (CacheTtl <= TimeSpan.Zero || Interlocked.CompareExchange(ref scheduled, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var prefixes = prefix.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (prefixes.Length == 0) return;
                // Status can schedule work without counting as foreground activity.
                await Task.Delay(3000).ConfigureAwait(false);
                for (var i = 3; i < 30 && !Quiet(); i++) await Task.Delay(1000).ConfigureAwait(false);
                if (!Quiet()) return;
                var connection = Pick(null);
                if (!connection.Ready) return;
                var scope = CacheKey(connection, prefix);
                var now = Environment.TickCount64;
                if (nextPrefetch.GetValueOrDefault(scope) > now) return;
                foreach (var key in nextPrefetch.Where(p => p.Value <= now).Select(p => p.Key).ToArray())
                    nextPrefetch.Remove(key);
                nextPrefetch[scope] = now + (long)CacheTtl.TotalMilliseconds;
                Prefetch(connection, prefixes);
            }
            catch (Exception)
            {
                // Optional, including when the user signed out or is connected to several environments.
                Timing.Record("prefetch:failed", 0);
            }
            finally { Volatile.Write(ref scheduled, 0); }
        });
    }

    private static void Prefetch(Connection connection, string[] prefixes)
    {
        var (modules, age) = ModulesCached(connection, false);
        if (age == null) Interlocked.Increment(ref prefetched);
        if (!Quiet()) return;
        if (ApplicationsCached(connection, false).Age == null) Interlocked.Increment(ref prefetched);

        // Prefer previously requested versions. Use a small, sequential budget and yield to new work.
        var candidates = modules.Where(m => Reflect.TryGet(m, "ApplicationName") is string app
                && prefixes.Any(prefix => app.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .Where(m => Reflect.TryGet(m, "Key") != null)
            .OrderByDescending(m => cache.GetValueOrDefault(
                CacheKey(connection, "versions:" + KeyId(Reflect.Get(m, "Key"))))?.Hits ?? -1)
            .Take(3);
        foreach (var module in candidates)
        {
            if (!Quiet()) break;
            if (VersionsCached(connection, module, refresh: false, gated: true).Age == null)
                Interlocked.Increment(ref prefetched);
        }
    }
}
