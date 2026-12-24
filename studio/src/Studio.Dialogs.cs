using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Runtime.CompilerServices;

namespace ServiceStudioBridge;

/// <summary>
/// Service Studio's dialogs, seen through Avalonia, the UI framework it runs on. A modal dialog
/// stops a module tab's queue, where oml studio's commands wait, but Avalonia's UI dispatcher keeps
/// running posted work while one is open: so oml studio can tell which dialog is in the way, and
/// handle the reference check that follows openModule itself.
/// </summary>
internal static partial class Studio
{
    /// <summary>How long after openModule oml studio watches for the reference check and its prompt.</summary>
    private static readonly TimeSpan PromptWatch = TimeSpan.FromMinutes(3);

    /// <summary>How long the watch stays on a module whose tab is still busy with no dialog showing (something held for
    /// it).</summary>
    private static readonly TimeSpan PromptHold = TimeSpan.FromHours(1);

    /// <summary>How long a tab's queue may take to run an empty action before oml studio counts it busy, as Service
    /// Studio's own server does.</summary>
    private static readonly TimeSpan BusyProbe = TimeSpan.FromSeconds(1);

    /// <summary>How many times the watch brings a module's tab to the front, its first time included.</summary>
    private const int MaxActivations = 8;

    /// <summary>
    /// A module openModule is opening: when it was asked, the environment's host, the module's key,
    /// and whether only the missing-dependencies prompt is to be closed (a tab already open, which
    /// openModule brought to the front because something was held for it).
    /// </summary>
    private sealed record PendingOpen(DateTime Since, string? Host, string? Key, bool PromptOnly = false);

    /// <summary>The modules openModule is opening, by name.</summary>
    private static readonly ConcurrentDictionary<string, PendingOpen> Opening = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How a module being opened is getting on since its tab loaded (the watch loop alone changes
    /// it).</summary>
    private sealed class OpenProgress
    {
        /// <summary>When its tab was first seen loaded.</summary>
        public DateTime Loaded { get; init; }

        /// <summary>How many times its tab was brought to the front, and when last.</summary>
        public int Activations { get; set; }

        public DateTime LastActivated { get; set; }

        /// <summary>An empty action queued on its tab, which runs once the tab is idle, and when it was
        /// queued.</summary>
        public Task? Probe { get; set; }

        public DateTime ProbeStarted { get; set; }

        /// <summary>Its tab's queue didn't run the latest probe within BusyProbe.</summary>
        public bool Busy { get; set; }

        /// <summary>Its tab listed no modal dialog when last looked at: busy then means something is held until the tab
        /// is in front.</summary>
        public bool NothingShowing { get; set; }

        public bool Held => Busy && NothingShowing;
    }

    /// <summary>The modules being opened whose tab has loaded, by name.</summary>
    private static readonly ConcurrentDictionary<string, OpenProgress> Progress = new(StringComparer.OrdinalIgnoreCase);

    private const string MessagesModuleType = "ServiceStudio.WebViewImplementation.MessagesViewModule";

    /// <summary>The ids of the messages the reference check can show, once resolved.</summary>
    private static HashSet<string>? referenceCheckMessages;

    /// <summary>One of Service Studio's messages: its id, its type (Error, Warning, Question…) and its text.</summary>
    private sealed record Message(string? Id, string Type, string Text);

    /// <summary>The modules being opened whose reference check was cancelled.</summary>
    private static readonly ConcurrentDictionary<string, bool> CheckCancelled = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The prompts oml studio answered, newest last, for status.</summary>
    private static readonly ConcurrentQueue<object> Answered = new();

    private static int watching;

    private sealed record Dialog(string Title, bool IsMessage);

    /// <summary>Runs body on Avalonia's UI thread and returns what it returns; throws when the thread doesn't get to it
    /// in time.</summary>
    private static T OnUiThread<T>(Func<T> body, int timeoutMilliseconds = 3000)
    {
        var dispatcherType = Reflect.FindType("Avalonia.Threading.Dispatcher", "Avalonia.Base");
        var dispatcher =
            Reflect.Static(dispatcherType, "UIThread")
            ?? throw new BridgeException("Avalonia's UI dispatcher isn't there.");
        if (Reflect.Call(dispatcher, "CheckAccess") is true)
        {
            return body();
        }

        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action action = () =>
        {
            try
            {
                done.TrySetResult(body());
            }
            catch (Exception ex)
            {
                done.TrySetException(Reflect.Unwrap(ex));
            }
        };
        (dispatcherType.GetMethod("InvokeAsync", [typeof(Action)])
            ?? throw new BridgeException("Dispatcher.InvokeAsync(Action) is missing"))
            .Invoke(dispatcher, [action]);
        try
        {
            return done.Task.Wait(timeoutMilliseconds) ? done.Task.Result
                : throw new BridgeException("Service Studio's UI thread didn't answer in time.");
        }
        catch (AggregateException ex)
        {
            throw Reflect.Unwrap(ex);
        }
    }

    /// <summary>Service Studio's windows (call on the UI thread).</summary>
    private static List<object> Windows()
    {
        var app =
            Reflect.Static(Reflect.FindType("Avalonia.Application", "Avalonia.Controls"), "Current")
            ?? throw new BridgeException("Avalonia hasn't started.");
        var lifetime =
            Reflect.Get(app, "ApplicationLifetime")
            ?? throw new BridgeException("Avalonia has no application lifetime.");
        return Reflect.Enumerate(Reflect.Get(lifetime, "Windows"));
    }

    private static bool IsMessageDialog(object window) => window.GetType().FullName == "ServiceStudio.MessageDialog";

    /// <summary>
    /// Service Studio's dialog windows: its native message dialog, the web-view dialog windows its
    /// questions and progress windows use (ServiceStudio.WebViewImplementation.DialogWindow, which
    /// have no owner), and any other window with an owner.
    /// </summary>
    private static bool IsDialog(object window) =>
        IsMessageDialog(window)
        || window.GetType().Name.EndsWith("DialogWindow", StringComparison.Ordinal)
        || Reflect.TryGet(window, "Owner") != null;

    private static string? MessageTitle(object window) =>
        Reflect.TryGet(Reflect.TryGet(window, "DataContext"), "Title") as string;

    private static string WindowTitle(object window) =>
        (IsMessageDialog(window) ? MessageTitle(window) : null) is { Length: > 0 } title ? title
            : Reflect.TryGet(window, "Title") as string ?? "(untitled)";

    /// <summary>The dialogs open in Service Studio.</summary>
    private static List<Dialog> OpenDialogs() => OnUiThread(() => Windows()
        .Where(w => Reflect.TryGet(w, "IsVisible") is true && IsDialog(w))
        .Select(w => new Dialog(WindowTitle(w), IsMessageDialog(w)))
        .ToList());

    /// <summary>
    /// Every Service Studio window, for status: what the dialog checks look at, so a miss can be told
    /// apart. A dialog says which module's tab it belongs to, and a message its id and type.
    /// </summary>
    private static object? WindowList()
    {
        try
        {
            return OnUiThread(() =>
            {
                var owners = TryDialogOwners();
                return Windows()
                    .Select(w => (object)new
                    {
                        Title = WindowTitle(w),
                        Kind = w.GetType().FullName,
                        Visible = Reflect.TryGet(w, "IsVisible") is true,
                        Owned = Reflect.TryGet(w, "Owner") != null,
                        Dialog = IsDialog(w),
                        Tab = owners.GetValueOrDefault(w),
                        Message = IsDialog(w) && !IsMessageDialog(w) && MessageOf(w) is { } message
                            ? new { message.Id, message.Type } : null,
                        Progress = IsDialog(w) && !IsMessageDialog(w)
                            ? ProgressModules(w).Select(m => ProgressState(m))
                                .Select(s => (object)new { s.Message, s.CancelEnabled }).ToList()
                            : null,
                    })
                    .ToList();
            });
        }
        catch (Exception ex)
        {
            return Reflect.Unwrap(ex).Message;
        }
    }

    /// <summary>The open dialogs, or null when oml studio can't tell.</summary>
    private static List<Dialog>? TryOpenDialogs()
    {
        try
        {
            return OpenDialogs();
        }
        catch (Exception ex)
        {
            Log.Info($"Couldn't list Service Studio's dialogs: {Reflect.Unwrap(ex).Message}");
            return null;
        }
    }

    /// <summary>
    /// The prompt Service Studio shows when a module it opens has incompatible or missing
    /// dependencies, as worded in its UI language: an entry of the Presenter's message catalogue,
    /// whose resource reads "Id|Type|Title|Text|…" (call on the UI thread, which has that culture).
    /// </summary>
    private static (string Title, string Text) MissingDependenciesPrompt()
    {
        const string name = "Reference_IncompatibleOrMissingDetected";
        var idType = Reflect.FindType("ServiceStudio.Presenter.PresenterMessageId", "ServiceStudio.Presenter");
        var id = idType.GetField(name, BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
            ?? throw new BridgeException($"PresenterMessageId.{name} is missing");
        var baseName =
            Reflect.TryGet(id, "ResourcesBaseName") as string
            ?? "ServiceStudio.Presenter.Generated.PresenterMessageIdResources.Generated";
        var key = Reflect.TryGet(id, "IdInResourceBaseName") as string ?? name;
        var entry = new ResourceManager(baseName, idType.Assembly).GetString(key, CultureInfo.CurrentUICulture)
            ?? throw new BridgeException($"Service Studio's message catalogue has no {key}");
        var parts = entry.Split('|');
        return parts.Length >= 4 && parts[2].Length > 0 && parts[3].Length > 0
            ? (parts[2], parts[3])
            : throw new BridgeException($"Service Studio's {key} message isn't in the form oml studio reads");
    }

    /// <summary>The members the dialog watch reads, for status to check without a dialog.</summary>
    private static void DialogMembers()
    {
        _ =
            Reflect.FindType("Avalonia.Application", "Avalonia.Controls")
                .GetProperty("Current", BindingFlags.Public | BindingFlags.Static)
            ?? throw new BridgeException("Avalonia's Application.Current is missing");
        _ =
            Reflect.FindType(
                "Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime",
                "Avalonia.Controls").GetProperty("Windows")
            ?? throw new BridgeException("Avalonia's window list is missing");
        var dispatcher = Reflect.FindType("Avalonia.Threading.Dispatcher", "Avalonia.Base");
        _ =
            (
                dispatcher.GetProperty("UIThread", BindingFlags.Public | BindingFlags.Static),
                dispatcher.GetMethod("InvokeAsync", [typeof(Action)])) is ({ }, { })
            ? 0 : throw new BridgeException("Avalonia's UI dispatcher is missing");
        _ = Reflect.FindType("ServiceStudio.MessageDialog", "ServiceStudio");
        _ = MissingDependenciesPrompt();
        // Service Studio's messages: the dialogs each tab has open, and what a message view shows.
        _ = (DialogsOfView(modal: true), DialogsOfView(modal: false));
        _ = Reflect.FindType("ServiceStudio.Presenter.AbstractPresenter", "ServiceStudio.Presenter").GetProperty("View")
            ?? throw new BridgeException("AbstractPresenter.View is missing");
        _ = ReferenceCheckMessageIds();
        var messages = Reflect.FindType(MessagesModuleType, "ServiceStudio.WebViewImplementation");
        _ = (messages.GetProperty("TelemetryData"), PrivateFieldInfo(messages, "GetInitialMessagesInfo")) is ({ }, { })
            ? 0
                : throw new BridgeException(
                    "a member oml studio reads to recognise Service Studio's messages is missing");
        // ProgressView's public MainModule (its base's, typed IViewModule) returns its ProgressViewModule.
        _ =
            Reflect.FindType("ServiceStudio.Presenter.ITopLevelPresenter", "ServiceStudio.Presenter")
                .GetMethod("Activate", Type.EmptyTypes)
            ?? throw new BridgeException("ITopLevelPresenter.Activate is missing");
        var progress =
            Reflect.FindType("ServiceStudio.WebViewImplementation.ProgressView", "ServiceStudio.WebViewImplementation");
        _ =
            progress.GetProperty("MainModule", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new BridgeException("ProgressView.MainModule is missing");
        var module =
            Reflect.FindType(
                "ServiceStudio.WebViewImplementation.ProgressViewModule", "ServiceStudio.WebViewImplementation");
        _ =
            (module.GetField("Cancel", BindingFlags.NonPublic | BindingFlags.Instance), module.GetField(
                "GetProgressInfo", BindingFlags.NonPublic | BindingFlags.Instance),
            module.GetProperty("IsCancelEnabled"), Reflect.FindType(
                "Avalonia.LogicalTree.LogicalExtensions", "Avalonia.Base").GetMethod("GetLogicalDescendants"))
            is ({ }, { }, { }, { }) ? 0
                : throw new BridgeException("a member oml studio reads to cancel the reference check is missing");
        // ITopLevelPresenter.ExecuteInContext(Action, executeWhenTopLevelIsIdle): how a tab is told busy.
        _ =
            Reflect.FindType("ServiceStudio.Presenter.ITopLevelPresenter", "ServiceStudio.Presenter")
                .GetMethod("ExecuteInContext", [typeof(Action), typeof(bool)]) is { ReturnType: var returns }
            && typeof(Task).IsAssignableFrom(returns)
            ? 0
                : throw new BridgeException(
                    "ITopLevelPresenter.ExecuteInContext(Action, bool), which tells a tab busy, is missing");
    }

    /// <summary>
    /// Queues an empty action on a tab to run once it's idle, as Service Studio's own server does to
    /// tell a tab busy: it hasn't run within BusyProbe while a dialog or an operation holds the tab.
    /// Null when oml studio can't queue one.
    /// </summary>
    private static Task? ProbeTab(object tab)
    {
        try
        {
            return Reflect.Call(tab, "ExecuteInContext", (Action)(() => { }), true) as Task;
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref probeFailed, 1) == 0)
            {
                Log.Info($"Couldn't tell whether a tab is busy: {Reflect.Unwrap(ex).Message}");
            }

            return null;
        }
    }

    private static int probeFailed;

    /// <summary>Whether these probes haven't run within BusyProbe, waiting for all of them at once; null where there's
    /// no probe.</summary>
    private static List<bool?> StillBusy(List<Task?> probes)
    {
        var deadline = DateTime.UtcNow + BusyProbe;
        foreach (var probe in probes)
        {
            try
            {
                var left = deadline - DateTime.UtcNow;
                probe?.Wait(left > TimeSpan.Zero ? left : TimeSpan.Zero);
            }
            catch (Exception ex) when (ex is AggregateException or OperationCanceledException
                or ObjectDisposedException)
            { } // A probe that failed has run: the tab isn't busy.
        }

        return probes.Select(p => p == null ? (bool?)null : !p.IsCompleted).ToList();
    }

    /// <summary>
    /// Whether a tab is held: busy for over a second with no modal dialog listed for it, which is how
    /// a prompt or progress window Service Studio holds until the tab is in front looks.
    /// </summary>
    private static bool IsHeld(object tab) =>
        StillBusy([ProbeTab(tab)])[0] is true && OnUiThread(() => TabDialogs(tab, modal: true).Count == 0);

    /// <summary>
    /// Every module tab, for status: whether it's busy (its queue didn't run an empty action within a
    /// second, as Service Studio's own server tells it) and the modal dialogs listed for it. A tab
    /// busy with none listed is one Service Studio holds something for until it's in front.
    /// </summary>
    private static object? TabList()
    {
        try
        {
            var tabs = OnUiThread(() => Aggregators()
                .Select(a =>
                {
                    var eSpace = Reflect.TryGet(a, "OwnerESpace");
                    var module = Reflect.TryGet(eSpace, "Name") as string ?? "(loading)";
                    var unsaved = Reflect.TryGet(eSpace, "WasModifiedSinceLastSave") is true;
                    var application = TryApplicationName(eSpace);
                    var label = (unsaved ? "* " : "") + module
                        + (application is { Length: > 0 } ? $" ({application})" : "");
                    return (Tab: a,
                        Module: module,
                        Application: application,
                        Unsaved: unsaved,
                        Label: label,
                        Dialogs: TabDialogs(a, modal: true).Select(WindowTitle).ToList());
                })
                .ToList());
            var busy = StillBusy(tabs.Select(t => ProbeTab(t.Tab)).ToList());
            return tabs.Select((t, i) => (object)new
            {
                t.Module,
                t.Application,
                t.Unsaved,
                t.Label,
                TabId = TabId(t.Tab),
                Busy = busy[i],
                t.Dialogs,
                Note = busy[i] is true && t.Dialogs.Count == 0
                        ? "Busy with no dialog showing: Service Studio is most likely holding a prompt for this tab until it's in front. "
                            + "openModule on this module brings the tab forward (and closes the missing-dependencies prompt if that's what shows); "
                            + "or ask the user to select the tab."
                        : null,
            })
                .ToList();
        }
        catch (Exception ex)
        {
            return Reflect.Unwrap(ex).Message;
        }
    }

    private static string? TryApplicationName(object? eSpace)
    {
        if (eSpace == null) return null;
        return Reflect.TryGet(Reflect.TryGet(eSpace, "Application"), "Name") as string
            ?? Reflect.TryGet(eSpace, "ApplicationName") as string;
    }

    /// <summary>Service Studio's module tabs, loading ones included (call on the UI thread).</summary>
    private static List<object> Aggregators() =>
        Reflect.Enumerate(
            Reflect.TryGet(
                Reflect.Static(
                    Reflect.FindType("ServiceStudio.Presenter.RuntimeImplementation", "ServiceStudio.Presenter"),
                    "Instance"),
                "Aggregators"));
}
