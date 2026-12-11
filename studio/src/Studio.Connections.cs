using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    private static IEnumerable<Connection> Connections()
    {
        var runtimeType = Reflect.FindType("ServiceStudio.Presenter.RuntimeImplementation", "ServiceStudio.Presenter");
        var runtime =
            Reflect.Static(runtimeType, "Instance")
            ?? throw new BridgeException("Service Studio hasn't finished starting.");

        // One server connection per Service Studio window; windows may share one.
        var presenters = Reflect.Enumerate(Reflect.TryGet(runtime, "Aggregators"))
            .Concat(Reflect.Enumerate(Reflect.TryCall(runtime, "GetAllTopLevelPresenters")));
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var presenter in presenters)
        {
            if (ConnectionOf(presenter) is { } connection && seen.Add(connection.Provider))
            {
                yield return connection;
            }
        }
    }

    /// <summary>A presenter's own server connection (a tab's is its window's), or null when it has none.</summary>
    private static Connection? ConnectionOf(object presenter)
    {
        var provider = Reflect.TryGet(presenter, "ServerCommunicationsProvider");
        if (provider == null)
        {
            return null;
        }

        // Only the host and user name are read from the login: never its secret.
        var login = Reflect.TryGet(provider, "LoginInfo");
        var hostInfo = Reflect.TryGet(login, "HostInfo");
        return new Connection(
            provider,
            Reflect.TryGet(hostInfo, "HostName") as string,
            Reflect.TryGet(hostInfo, "DisplayName") as string,
            Reflect.TryGet(login, "UserName") as string,
            Reflect.TryGet(Reflect.TryGet(presenter, "OwnerESpace"), "Name") as string,
            presenter,
            Reflect.TryGet(provider, "IsLoggedIn") is true
                && Reflect.TryGet(provider, "ApplicationManagementService") != null);
    }

    /// <summary>The tab (aggregator) that has the module open, in a window signed in to the connection's
    /// environment.</summary>
    private static object? OpenTab(Connection connection, string module)
    {
        var runtimeType = Reflect.FindType("ServiceStudio.Presenter.RuntimeImplementation", "ServiceStudio.Presenter");
        var runtime =
            Reflect.Static(runtimeType, "Instance")
            ?? throw new BridgeException("Service Studio hasn't finished starting.");
        return Reflect.Enumerate(Reflect.TryGet(runtime, "Aggregators")).FirstOrDefault(a =>
            string.Equals(
                Reflect.TryGet(Reflect.TryGet(a, "OwnerESpace"), "Name") as string,
                module,
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                Reflect.TryGet(
                    Reflect.TryGet(
                        Reflect.TryGet(Reflect.TryGet(a, "ServerCommunicationsProvider"), "LoginInfo"), "HostInfo"),
                    "HostName") as string,
                connection.Host,
                StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The host a tab's window is signed in to.</summary>
    private static string? TabHost(object tab) =>
        Reflect.TryGet(
            Reflect.TryGet(
                Reflect.TryGet(Reflect.TryGet(tab, "ServerCommunicationsProvider"), "LoginInfo"), "HostInfo"),
            "HostName") as string;

    /// <summary>A module key (ObjectKey) as a Guid (AsGuid), the form Service Studio's own server compares keys
    /// in.</summary>
    private static Guid? KeyGuid(object? key) =>
        Reflect.TryGet(key, "AsGuid") as Guid? ?? (Guid.TryParse(key?.ToString(), out var parsed) ? parsed : null);

    private static Guid? ModuleGuid(object? eSpace) => KeyGuid(Reflect.TryGet(eSpace, "Key"));

    /// <summary>A tab's id as Service Studio's own server's listOpenModules gives it: the tab (aggregator) id, then the
    /// module's key, 32 hex digits.</summary>
    private static string? TabId(object tab) =>
        Reflect.TryGet(tab, "Id") is { } id && ModuleGuid(Reflect.TryGet(tab, "OwnerESpace")) is { } key
            ? $"{id}/{key:N}" : null;

    /// <summary>
    /// The tabs a module argument names, as Service Studio's own server resolves eSpaceName: the tab
    /// with that tabId; else the tabs holding the module with that key (with or without dashes);
    /// else those holding a module of that name (here in any case, as oml studio always took names).
    /// </summary>
    private static List<object> MatchTabs(IEnumerable<object> tabs, string module)
    {
        var value = module.Trim();
        var all = tabs.Where(t => Reflect.TryGet(t, "OwnerESpace") != null).ToList();
        var byTab = all.Where(t => string.Equals(TabId(t), value, StringComparison.OrdinalIgnoreCase)).Take(1).ToList();
        if (byTab.Count > 0)
        {
            return byTab;
        }

        var byKey =
            Guid.TryParse(value, out var key)
            ? all.Where(t => ModuleGuid(Reflect.TryGet(t, "OwnerESpace")) == key).ToList() : [];
        return byKey.Count > 0
            ? byKey
            : all.Where(
                t =>
                    string.Equals(
                        Reflect.TryGet(Reflect.TryGet(t, "OwnerESpace"), "Name") as string,
                        value,
                        StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>The refusal for a module argument several open tabs match, naming each with its tabId.</summary>
    private static BridgeException Ambiguous(string module, IEnumerable<object> tabs) =>
        new($"Several open modules match '{module}': pass the tabId of the one to work on as module. Candidates: "
            + string.Join(
                ", ",
                tabs.Select(
                    t =>
                        $"{Reflect.TryGet(Reflect.TryGet(t, "OwnerESpace"), "Name")} (tabId '{TabId(t)}', on {TabHost(t)})")) + ".");

    /// <summary>
    /// The refusal for a module argument no open tab matches: "No module named X on host" when the environment has no
    /// module by that name or key (there is nothing to open), else "X isn't open ... Open it first".
    /// </summary>
    private static BridgeException NotOpen(string module, Connection connection) =>
        NotOpenOrMissing(module, connection.Host, refresh => ModulesCached(connection, refresh));

    /// <summary>
    /// NotOpen on the environment's module list (modules(refresh): the list and its age, null when just fetched): a
    /// name or key it lacks is "No module named", the list read again first when it was a kept one (it may predate a
    /// module just created). A tabId, a module the list has, or a list that can't be read says "isn't open".
    /// </summary>
    private static BridgeException NotOpenOrMissing(
        string module, string? host, Func<bool, (List<object> Data, int? Age)> modules)
    {
        // The names close to a word, as oml's own ClosestNames finds them (a name that contains it or is contained
        // in it first, then the nearest spellings), every one of them.
        static List<string> ClosestNames(string word, IEnumerable<string> names)
        {
            var w = word.ToLowerInvariant();
            return names.Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(
                    n => (n, d: n.ToLowerInvariant() is var l && (l.Contains(w) || w.Contains(l)) ? 0 : Distance(w, l)))
                .Where(x => x.d <= Math.Max(2, w.Length / 3)).OrderBy(x => x.d)
                    .ThenBy(x => x.n, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.n).ToList();
        }

        static int Distance(string a, string b)
        {
            var row = Enumerable.Range(0, b.Length + 1).ToArray();
            for (var i = 1; i <= a.Length; i++)
            {
                var previous = row[0];
                row[0] = i;
                for (var j = 1; j <= b.Length; j++)
                {
                    var current = row[j];
                    row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), previous + (a[i - 1] == b[j - 1] ? 0 : 1));
                    previous = current;
                }
            }

            return row[b.Length];
        }

        var value = module.Trim();
        if (!value.Contains('/') && value.Length > 0)
        {
            try
            {
                var (kept, age) = modules(false);
                if (!HasModule(kept, value))
                {
                    var fresh = age == null ? kept : modules(true).Data;
                    if (!HasModule(fresh, value))
                    {
                        // A key resembles no name: no close matches for one.
                        var close =
                            Guid.TryParse(value, out _) ? new List<string>()
                            : ClosestNames(
                                value, fresh.Select(m => Reflect.TryGet(m, "Name") as string).OfType<string>());
                        return new BridgeException($"No module named {value} on {host}: there is nothing to open."
                            + (close.Count > 0 ? $" Close matches: {string.Join(", ", close)}."
                                : " listModules lists the modules there."));
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Info(
                    $"The module list couldn't be read to tell a module that doesn't exist from one not open: {Reflect.Unwrap(ex).Message}");
            }
        }

        return new($"{module} isn't open in Service Studio (signed in to {host}). Open it first."
            + (module.Contains('/')
                ? " A tabId stops matching once its tab closes or holds another module: Service Studio's listOpenModules gives the current ones." : string.Empty));
    }

    /// <summary>Whether the module list has a module of that key (with or without dashes) or name (in any
    /// case).</summary>
    private static bool HasModule(List<object> modules, string value) =>
        (Guid.TryParse(value, out var key) && modules.Any(m => KeyGuid(Reflect.TryGet(m, "Key")) == key))
        || modules.Any(
            m => string.Equals(Reflect.TryGet(m, "Name") as string, value, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The open module a tool acts on, from its tabId, key or name (see MatchTabs), with the
    /// environment it's open on: host's, or else the tab's own window's, so a tabId or key also picks
    /// the environment. Name is the module's name once found (the argument otherwise), for messages.
    /// Tab is null when nothing open matches; several matches are refused, listing their tabIds.
    /// </summary>
    private static (Connection Connection, object? Tab, string Name) ResolveOpenModule(string? host, string module)
    {
        var runtimeType = Reflect.FindType("ServiceStudio.Presenter.RuntimeImplementation", "ServiceStudio.Presenter");
        var runtime =
            Reflect.Static(runtimeType, "Instance")
            ?? throw new BridgeException("Service Studio hasn't finished starting.");
        var tabs = Reflect.Enumerate(Reflect.TryGet(runtime, "Aggregators"))
            .Where(
                t =>
                    TabHost(t) is { } tabHost
                    && (host == null || string.Equals(tabHost, host, StringComparison.OrdinalIgnoreCase)));
        var matches = MatchTabs(tabs, module);
        if (matches.Count > 1)
        {
            throw Ambiguous(module, matches);
        }

        if (matches.Count == 0)
        {
            return (Pick(host), null, module);
        }

        // The tab's own window's connection, when it's ready: another window's on the same host may
        // have dropped its login.
        var tab = matches[0];
        var connection = ConnectionOf(tab) is { Ready: true, User.Length: > 0 } own ? own : Pick(host ?? TabHost(tab));
        return (connection, tab, Reflect.TryGet(Reflect.TryGet(tab, "OwnerESpace"), "Name") as string ?? module);
    }

    /// <summary>
    /// Runs body on the presenter's own thread, once Service Studio is idle, as its commands run.
    /// With wait, blocks until body finishes and rethrows what it threw. A modal dialog stops the
    /// queue: when one has been open for a few seconds and body hasn't started, it fails at once,
    /// naming the dialog. The timeout stays under an MCP client's own (about a minute), so the
    /// caller gets the reason rather than a bare timeout.
    /// </summary>
    private static void InContext(object presenter, string what, Action body, bool wait, int timeoutSeconds = 50)
    {
        const int Queued = 0, Started = 1, Abandoned = 2;
        var state = Queued;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action action = () =>
        {
            try
            {
                // Reported as failed already: doing it now would surprise whoever asked.
                if (Interlocked.CompareExchange(ref state, Started, Queued) != Queued)
                {
                    Log.Info($"{what}: skipped, the caller had given up waiting");
                    return;
                }

                body();
                done.TrySetResult();
            }
            catch (Exception ex)
            {
                var error = Reflect.Unwrap(ex);
                Log.Error($"{what} failed", error);
                done.TrySetException(error);
            }
        };
        Reflect.Call(presenter, "ExecuteInContext", action, false, true);
        if (!wait)
        {
            return;
        }

        var started = DateTime.UtcNow;
        try
        {
            while (!done.Task.Wait(TimeSpan.FromSeconds(1)))
            {
                var waited = DateTime.UtcNow - started;
                var dialogs =
                    waited >= TimeSpan.FromSeconds(6) && Volatile.Read(ref state) == Queued ? TryOpenDialogs() : null;
                if (dialogs is { Count: > 0 } && Interlocked.CompareExchange(ref state, Abandoned, Queued) == Queued)
                {
                    throw new BridgeException(
                        $"Service Studio has a dialog open ({string.Join("; ", dialogs.Select(d => $"\"{d.Title}\""))}), "
                        + "and it runs nothing else until someone answers it. Answer it in Service Studio (or ask the user to), then try again.");
                }

                if (waited >= TimeSpan.FromSeconds(timeoutSeconds))
                {
                    if (Interlocked.CompareExchange(ref state, Abandoned, Queued) == Queued)
                    {
                        throw new BridgeException(
                            $"Service Studio didn't get to it within {timeoutSeconds} s, with no dialog oml studio could see: it may be busy. Try again shortly.");
                    }

                    var asking =
                        TryOpenDialogs() is { Count: > 0 } open
                        ? $", showing {string.Join("; ", open.Select(d => $"\"{d.Title}\""))}" : string.Empty;
                    throw new BridgeException(
                        $"Service Studio is still at it after {timeoutSeconds} s{asking}; it carries on (once anything it asks is answered), and the result will show in Service Studio.");
                }
            }
        }
        catch (AggregateException ex)
        {
            throw Reflect.Unwrap(ex);
        }
    }
}
