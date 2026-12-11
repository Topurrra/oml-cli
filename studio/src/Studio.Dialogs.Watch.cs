using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Runtime.CompilerServices;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    /// <summary>
    /// For a few minutes after openModule, handles the reference check Service Studio runs once the
    /// module has loaded: cancels its progress window ("Getting references from …"), and closes the
    /// missing-dependencies prompt when it comes anyway, bringing the module's tab to the front so
    /// a prompt held for it shows. Either answer leaves the references as the module saved them,
    /// unchecked against the server. The check's other messages in the module's tab (the
    /// communication error a cancelled check can leave, "not logged in") are closed too, as their
    /// close button does. Every other dialog is left for the user. While the module's tab stays busy
    /// with no dialog showing (a prompt held until the tab is in front, which a later open can take
    /// from it), the tab is brought forward again, less often each time, and the watch goes on for up
    /// to an hour. With promptOnly (a tab already open, brought forward
    /// by openModule because something was held for it), only the missing-dependencies prompt is
    /// closed, nothing is cancelled, and the watch ends after a few minutes.
    /// </summary>
    private static void WatchForMissingDependencies(string module, string? host, string? key, bool promptOnly = false)
    {
        var now = DateTime.UtcNow;
        Opening[module] = new PendingOpen(now, host, key, promptOnly);
        Progress.TryRemove(module, out _);
        if (promptOnly)
        {
            Progress[module] = new OpenProgress { Loaded = now, Activations = 1, LastActivated = now };
        }

        CheckCancelled.TryRemove(module, out _);
        StartWatch();
    }

    private static void EndOpenWatch(string module)
    {
        Opening.TryRemove(module, out _);
        Progress.TryRemove(module, out _);
        CheckCancelled.TryRemove(module, out _);
    }

    /// <summary>A module convertModule is converting: since when, its environment, and the ids of the messages to close
    /// in its tab.</summary>
    private sealed record PendingConversion(DateTime Since, string? Host, HashSet<string> Ids);

    /// <summary>The modules convertModule is converting, by name.</summary>
    private static readonly ConcurrentDictionary<string, PendingConversion> Converting =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// For a few minutes after convertModule, closes the messages Service Studio shows in the
    /// converted module's tab with these ids (its "publish now?" question), as their close button does.
    /// </summary>
    private static void WatchConversion(string module, string? host, HashSet<string> ids)
    {
        Converting[module] = new PendingConversion(DateTime.UtcNow, host, ids);
        StartWatch();
    }

    private static void StartWatch()
    {
        if (Interlocked.Exchange(ref watching, 1) == 0)
        {
            _ = Task.Run(WatchLoop);
        }
    }

    private static async Task WatchLoop()
    {
        try
        {
            while (true)
            {
                foreach (var (module, pending) in Opening)
                {
                    var age = DateTime.UtcNow - pending.Since;
                    var held = !pending.PromptOnly && Progress.TryGetValue(module, out var progress) && progress.Held;
                    if (age > PromptHold || (age > PromptWatch && !held))
                    {
                        if (held)
                        {
                            Log.Info(
                                $"Stopped watching {module}: its tab is still busy with no dialog showing an hour after openModule; "
                                + "Service Studio may be holding a prompt for it until the tab is selected");
                        }

                        EndOpenWatch(module);
                    }
                }

                foreach (var (module, pending) in Converting)
                {
                    if (DateTime.UtcNow - pending.Since > PromptWatch)
                    {
                        Converting.TryRemove(module, out _);
                    }
                }

                if (Opening.IsEmpty && Converting.IsEmpty)
                {
                    break;
                }

                try
                {
                    if (!Opening.IsEmpty)
                    {
                        CancelReferenceCheck();
                        // The reference check's messages, by id, in the tabs being opened; matching the
                        // missing-dependencies prompt by its title still catches it in any other window.
                        AnswerReferenceCheckMessages();
                        AnswerMissingDependencies();
                        ProbeLoadedTabs();
                        BringLoadedTabsForward();
                    }

                    if (!Converting.IsEmpty)
                    {
                        AnswerConversionMessages();
                    }
                }
                catch (Exception ex)
                {
                    Log.Info($"Watching Service Studio's dialogs: {Reflect.Unwrap(ex).Message}");
                }

                await Task.Delay(500);
            }
        }
        finally
        {
            Interlocked.Exchange(ref watching, 0);
            if ((!Opening.IsEmpty || !Converting.IsEmpty) && Interlocked.Exchange(ref watching, 1) == 0)
            {
                _ = Task.Run(WatchLoop);   // a module came in as the loop was ending
            }
        }
    }

    /// <summary>
    /// Cancels the progress window of the reference check that follows an open, as its Cancel button
    /// does: Service Studio's progress view (ProgressView, a public web-view control) raises its
    /// module's Cancel handler. Service Studio's text is encrypted in its assemblies, so the check is
    /// told apart by what holds in any language: the module's tab has loaded (the download and load
    /// progress windows come before that), and the progress names the environment's host.
    /// </summary>
    private static void CancelReferenceCheck()
    {
        var cancelled = OnUiThread(() =>
        {
            // A tab already open, watched for a held prompt only, has no check of openModule's to cancel.
            var loaded =
                LoadedPendingModules().Where(l => Opening.TryGetValue(l.Module, out var p) && !p.PromptOnly).ToList();
            var done = new List<(string Message, string Module)>();
            foreach (var window in Windows()
                .Where(w => IsDialog(w) && !IsMessageDialog(w) && Reflect.TryGet(w, "IsVisible") is true))
            {
                var modules = ProgressModules(window);
                foreach (var module in modules)
                {
                    var (message, cancelEnabled) = ProgressState(module);
                    // Service Studio checks one module's references at a time, after it loads: the check
                    // is the newest loaded module's whose check hasn't been cancelled yet.
                    var match = loaded
                        .Where(
                            l =>
                                !string.IsNullOrEmpty(l.Host)
                                && message.Contains(l.Host, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(l => CheckCancelled.ContainsKey(l.Module))
                        .ThenByDescending(
                            l => Progress.TryGetValue(l.Module, out var seen) ? seen.Loaded : DateTime.MaxValue)
                        .FirstOrDefault();
                    var cancel = PrivateField(module, "Cancel") as Delegate;
                    if (match.Module != null && cancelEnabled && cancel != null)
                    {
                        cancel.DynamicInvoke();
                        CheckCancelled[match.Module] = true;
                        done.Add((message, match.Module));
                        continue;
                    }

                    Describe(
                        module,
                        $"Progress \"{message}\" left running: cancel {(cancelEnabled ? "enabled" : "disabled")}, handler {(cancel != null ? "found" : "missing")}, "
                        + $"loaded modules being opened: {(loaded.Count == 0 ? "none" : string.Join(", ", loaded.Select(l => l.Module)))}");
                }

                // A message is described where messages are handled, with its tab and id.
                if (modules.Count == 0 && !Described.TryGetValue(window, out _) && MessageOf(window) == null)
                {
                    Describe(
                        window,
                        $"Dialog \"{WindowTitle(window)}\" ({window.GetType().Name}) has no progress module; its web views host "
                        + string.Join(", ", HostedModules(window).Select(m => m.GetType().Name).Distinct()));
                }
            }

            return done;
        });
        foreach (var (message, module) in cancelled)
        {
            Log.Info($"Cancelled Service Studio's \"{message}\" while opening {module}");
            Remember(
                message,
                [module],
                "Cancelled as its Cancel button does: the module's references weren't checked against the server.");
        }
    }

    private static void Describe(object subject, string text)
    {
        if (Described.TryGetValue(subject, out _))
        {
            return;
        }

        Described.Add(subject, text);
        Log.Info($"While opening {string.Join(", ", Opening.Keys)}: {text}");
    }

    /// <summary>The pending modules whose tab has loaded (call on the UI thread), matched by key or name.</summary>
    private static List<(string Module, string? Host)> LoadedPendingModules() =>
        LoadedPendingTabs().Select(t => (t.Module, t.Host)).ToList();

    /// <summary>The pending modules whose tab has loaded, with the tab (call on the UI thread).</summary>
    private static List<(string Module, string? Host, object Tab)> LoadedPendingTabs()
    {
        var tabs = Aggregators()
            .Select(a => (Tab: a, ESpace: Reflect.TryGet(a, "OwnerESpace")))
            .Where(t => t.ESpace != null)
            .Select(
                t =>
                    (
                        t.Tab,
                        Name: Reflect.TryGet(t.ESpace, "Name") as string,
                        Key: Reflect.TryGet(t.ESpace, "Key")?.ToString()))
            .ToList();
        return Opening
            .Select(
                p =>
                    (p.Key, p.Value.Host, Tab: tabs.FirstOrDefault(
                        t => string.Equals(t.Name, p.Key, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(p.Value.Key)
                    && string.Equals(t.Key, p.Value.Key, StringComparison.OrdinalIgnoreCase))).Tab))
            .Where(p => p.Tab != null)
            .Select(p => (p.Key, p.Host, p.Tab!))
            .ToList();
    }

    /// <summary>
    /// Service Studio holds a module's missing-dependencies prompt until its tab is selected, and
    /// the opens queued after it wait meanwhile. So a couple of seconds after a module being opened
    /// has loaded (time for its reference check to be cancelled), its tab is brought to the front,
    /// as a click on it does (ITopLevelPresenter.Activate): a prompt it was holding then shows, and
    /// the watch closes it. The check can end on its own, too fast to be seen, and its prompt come
    /// after another open has taken the front: so while the tab is held (busy, no dialog showing),
    /// it's brought forward again, 5 s after the last time and twice as long each time after that,
    /// up to MaxActivations times, one tab at a time.
    /// </summary>
    private static void BringLoadedTabsForward()
    {
        // Not while oml studio opens or closes another tab, nor before the windows have settled from it.
        using var lease = TryTabChange();
        if (lease == null)
        {
            return;
        }

        var activated = OnUiThread(() =>
        {
            var now = DateTime.UtcNow;
            var recently = Progress.Values.Any(p => now - p.LastActivated < TimeSpan.FromSeconds(3));
            var done = new List<(string Module, int Times)>();
            foreach (var (module, _, tab) in LoadedPendingTabs())
            {
                var progress = Progress.GetOrAdd(module, _ => new OpenProgress { Loaded = now });
                progress.NothingShowing = TabDialogs(tab, modal: true).Count == 0;
                var due = progress.Activations == 0
                    ? now - progress.Loaded >= TimeSpan.FromSeconds(2)
                    : Opening.TryGetValue(module, out var pending) && !pending.PromptOnly && progress.Held && !recently
                        && progress.Activations < MaxActivations
                            && now - progress.LastActivated >= Backoff(progress.Activations);
                if (!due)
                {
                    continue;
                }

                progress.Activations++;
                progress.LastActivated = now;
                recently = true;
                Reflect.Call(tab, "Activate");
                done.Add((module, progress.Activations));
            }

            return done;
        });
        lease.Changed = activated.Count > 0;
        foreach (var (module, times) in activated)
        {
            Log.Info(times == 1
                ? $"Brought {module}'s tab to the front, so a prompt Service Studio holds for it can show"
                : $"Brought {module}'s tab to the front again ({times} times): it's busy with no dialog showing, so Service Studio is likely holding a prompt for it");
        }
    }

    /// <summary>How long after its last time a held tab is brought forward again: 5 s, then twice as long each time, at
    /// most 5 minutes.</summary>
    private static TimeSpan Backoff(int activations) =>
        TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Max(0, activations - 1))));

    /// <summary>
    /// Tells, for each module being opened whose tab has loaded, whether the tab is busy, by queuing
    /// an empty action on it (one at a time, at most one a second) as Service Studio's own server
    /// does: the reference check and every prompt it shows run in the open's own command on that
    /// queue, so a prompt held for the tab keeps it busy.
    /// </summary>
    private static void ProbeLoadedTabs()
    {
        var loaded = OnUiThread(() => LoadedPendingTabs().Select(t => (t.Module, t.Tab)).ToList());
        var now = DateTime.UtcNow;
        foreach (var (module, progress) in Progress)
        {
            if (!loaded.Any(t => string.Equals(t.Module, module, StringComparison.OrdinalIgnoreCase)))
            {
                progress.Busy = false;   // its tab closed, or holds another module
            }
        }

        foreach (var (module, tab) in loaded)
        {
            if (!Progress.TryGetValue(module, out var progress))
            {
                continue;   // BringLoadedTabsForward starts following it
            }

            if (progress.Probe is { IsCompleted: false })
            {
                progress.Busy |= now - progress.ProbeStarted > BusyProbe;
                continue;
            }

            if (progress.Probe != null)
            {
                progress.Busy = false;
            }

            if (progress.Probe == null || now - progress.ProbeStarted >= BusyProbe)
            {
                progress.Probe = ProbeTab(tab);
                progress.ProbeStarted = now;
            }
        }
    }
}
