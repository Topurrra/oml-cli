namespace ServiceStudioBridge;

/// <summary>
/// One tab change at a time. Opening, closing or bringing forward a module's tab makes Service
/// Studio swap the web views its windows show (closing a window's last tab puts its start page
/// back), and one such swap still under way when another starts has crashed Service Studio
/// natively: a web view attached to a window after its native view had gone. So oml studio's own
/// tab changes (openModule starting an open or bringing a held tab forward, closeModule,
/// createModule, cloneModule, convertModule) take this gate, each once the windows have settled
/// from the last one; the dialog watch brings a tab forward only when it gets the gate at once.
/// closeModule also waits while a tab is still being opened.
/// </summary>
internal static partial class Studio
{
    private static readonly SemaphoreSlim TabGate = new(1, 1);

    /// <summary>When oml studio last changed a tab (UTC ticks).</summary>
    private static long lastTabChange;

    /// <summary>How long the windows get to settle after a tab change before the next one.</summary>
    private static readonly TimeSpan TabSettle = TimeSpan.FromSeconds(2);

    /// <summary>How long a tool waits for another tab change to finish.</summary>
    private static readonly TimeSpan TabGateWait = TimeSpan.FromSeconds(20);

    /// <summary>How long a module openModule asked for counts as being opened while its tab hasn't loaded.</summary>
    private static readonly TimeSpan OpenStart = TimeSpan.FromMinutes(2);

    /// <summary>How long after its tab loads a module counts as still being opened (its views attaching).</summary>
    private static readonly TimeSpan OpenSettle = TimeSpan.FromSeconds(4);

    private sealed class TabChangeLease : IDisposable
    {
        private int released;

        /// <summary>Whether a tab changed under the lease: only then does the next change wait for the windows to
        /// settle.</summary>
        public bool Changed { get; set; } = true;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                if (Changed)
                {
                    Interlocked.Exchange(ref lastTabChange, DateTime.UtcNow.Ticks);
                }

                TabGate.Release();
            }
        }
    }

    /// <summary>
    /// Takes the gate for a tab change, waiting for one under way, then for the windows to settle
    /// from the last; dispose the lease once Service Studio has made the change.
    /// </summary>
    private static TabChangeLease TabChange(string what, TimeSpan? wait = null)
    {
        if (!TabGate.Wait(wait ?? TabGateWait))
        {
            throw new BridgeException(
                $"{what}: oml studio is still opening, closing or bringing forward another module's tab, which it does one at a time "
                + "so Service Studio isn't swapping two tabs' views at once. Try again in a few seconds.");
        }

        try
        {
            var since = DateTime.UtcNow - new DateTime(Interlocked.Read(ref lastTabChange), DateTimeKind.Utc);
            if (since < TabSettle)
            {
                Thread.Sleep(TabSettle - since);
            }

            // What Service Studio queued on its UI thread before, such as the last change's views, runs first.
            OnUiThread(() => 0, 10000);
            return new TabChangeLease();
        }
        catch
        {
            TabGate.Release();
            throw;
        }
    }

    /// <summary>For the dialog watch: the gate when it's free now and the windows have settled, else null.</summary>
    private static TabChangeLease? TryTabChange()
    {
        if (!TabGate.Wait(0))
        {
            return null;
        }

        if (DateTime.UtcNow - new DateTime(Interlocked.Read(ref lastTabChange), DateTimeKind.Utc) < TabSettle)
        {
            TabGate.Release();
            return null;
        }

        return new TabChangeLease { Changed = false };
    }

    /// <summary>
    /// The modules still being opened (call off the UI thread): tabs Service Studio has made whose
    /// module hasn't loaded, modules openModule asked for in the last two minutes whose tab hasn't
    /// loaded, and modules whose tab loaded a moment ago.
    /// </summary>
    private static List<string> OpensInProgress()
    {
        var now = DateTime.UtcNow;
        var (loadingTabs, loaded) = OnUiThread(() => (
            Aggregators().Count(a => Reflect.TryGet(a, "OwnerESpace") == null),
            LoadedPendingModules().Select(m => m.Module).ToHashSet(StringComparer.OrdinalIgnoreCase)));
        return Opening
            .Where(p => !p.Value.PromptOnly && now - p.Value.Since < OpenStart && !loaded.Contains(p.Key))
            .Select(p => p.Key)
            .Concat(Progress.Where(p => now - p.Value.Loaded < OpenSettle).Select(p => p.Key))
            .Concat(Enumerable.Repeat("a tab still loading", loadingTabs))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
