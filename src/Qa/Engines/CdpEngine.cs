using System.Diagnostics;
using System.Text.Json;
using OmlCli.Qa.Report;

namespace OmlCli.Qa.Engines;

// One Edge or Chrome with its own throwaway profile, driven over CDP; or, with --attach, one new tab in the user's own
// Chrome that runs with remote debugging (see Attach). Clicks and typing are real
// input events at the element's position (hit-tested first), so they go through the same path as a person's click,
// without moving the user's mouse. "Ready" means: the document loaded, no request in flight for a quiet moment.
sealed partial class CdpEngine : IQaEngine
{
    const int QuietMs = 350;      // no network activity for this long after the last request ended
    const int StuckMs = 8_000;    // a request open longer than this (long polling, analytics) no longer holds "ready"

    readonly Process? process;     // null when attached to the user's own browser (--attach)
    readonly string? profile;
    IntPtr desktop;                // the browser's own desktop (tests only, see Start)
    public Cdp Cdp { get; }
    // "127.0.0.1:<port>" when attached to the user's own Chrome: oml drives one new tab there and closes only that tab.
    public string? Attached { get; }
    readonly string? ownTarget;
    // A person can see the window: --headed, or an attached Chrome that is not headless (a handoff needs one).
    public bool Visible { get; }
    public QaNetwork Network { get; } = new();
    readonly List<string> exceptions = [];
    readonly List<string> console = [];
    readonly object gate = new();

    CdpEngine(Process? process, string? profile, Cdp cdp, bool visible, string? attached = null,
        string? ownTarget = null)
    {
        (this.process, this.profile, Cdp, Visible, Attached, this.ownTarget) =
            (process, profile, cdp, visible, attached, ownTarget);
    }

    public static async Task<CdpEngine> Start(bool headed, int width, int height, bool hiddenDesktop = false)
    {
        var exe = Locations.BrowserPath()
            ?? throw new QaUsage(
                $"No Edge or Chrome found. Looked in {Locations.BrowserLooked}. Install Microsoft Edge or Chrome in its standard folder.");
        var profile = Path.Combine(Path.GetTempPath(), "oml-qa-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = !headed,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        string[] args =
            ["--remote-debugging-port=0", "--remote-debugging-address=127.0.0.1", "--user-data-dir=" + profile,
                "--no-first-run",
            "--no-default-browser-check", "--disable-background-networking", "--disable-sync", "--disable-extensions",
            "--disable-features=Translate,OptimizationHints,MediaRouter", $"--window-size={width},{height}"];
        foreach (var a in args) info.ArgumentList.Add(a);
        if (!headed) info.ArgumentList.Add("--headless=new");
        info.ArgumentList.Add("about:blank");
        // Tests only (never documented): the hidden option --hidden-desktop opens a headed window on a desktop of its
        // own, where nobody sees it. It can only hide a window: where Windows gives no such desktop the start stops.
        var hidden = IntPtr.Zero;
        Process process;
        if (headed && hiddenDesktop)
        {
            hidden = Win32.CreateHiddenDesktop(out var desktopName);
            if (hidden == IntPtr.Zero)
                throw new QaUsage(
                    "--hidden-desktop was given and Windows gave no desktop of its own: the window was not opened.");
            var pid = Win32.StartOnDesktop(exe, info.ArgumentList, desktopName);
            if (pid == 0)
            {
                Win32.DestroyDesktop(hidden);
                throw new QaUsage("Could not start " + exe + " on the hidden desktop.");
            }
            process = Process.GetProcessById(pid);
        }
        else
        {
            process = Process.Start(info) ?? throw new QaUsage("Could not start " + exe);
            process.ErrorDataReceived += (_, _) => { };
            process.OutputDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
        }
        try
        {
            var port = await DevToolsPort(profile, process);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var targets = JsonElement.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list"));
            var page = targets.EnumerateArray().FirstOrDefault(t => t.GetProperty("type").GetString() == "page");
            if (page.ValueKind != JsonValueKind.Object)
                throw new QaUsage("The browser started but has no page to drive.");
            var cdp = await Cdp.Connect(new Uri(page.GetProperty("webSocketDebuggerUrl").GetString()!), 10_000);
            return await Ready(new CdpEngine(process, profile, cdp, headed) { desktop = hidden }, width, height);
        }
        catch
        {
            Kill(process, profile);
            Win32.DestroyDesktop(hidden);
            throw;
        }
    }

    static async Task<CdpEngine> Ready(CdpEngine browser, int width, int height)
    {
        browser.Cdp.Event += browser.OnEvent;
        foreach (var domain in new[] { "Page.enable", "Network.enable", "Runtime.enable", "Log.enable" })
            await browser.Cdp.Send(domain);
        // Closed shadow roots must be recorded before the page's scripts run (every frame, every new document).
        await browser.Cdp.Send("Page.addScriptToEvaluateOnNewDocument", new { source = QaE2e.ClosedShadowHook });
        await browser.WatchFrames();
        await browser.Cdp.Send("Emulation.setDeviceMetricsOverride",
            new { width, height, deviceScaleFactor = 1, mobile = width < 768 });
        return browser;
    }

    // --attach: the user's own Chrome, started with --remote-debugging-port, where they logged in (SSO, MFA). Only a
    // browser on this computer: the port, a ws:// or an http:// address on 127.0.0.1 or localhost. oml opens a new tab,
    // drives only that tab and closes only that tab; the user's tabs and the browser stay as they are.
    public static async Task<CdpEngine> Attach(string? endpoint, int width, int height)
    {
        var port = AttachPort(endpoint);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        string product;
        try
        {
            var version = JsonElement.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/version"));
            product = version.TryGetProperty("Browser", out var b) ? b.GetString() ?? "" : "";
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            throw new QaUsage(
                $"No browser with remote debugging on 127.0.0.1:{port}. Start Chrome with: chrome.exe --remote-debugging-port={port} --user-data-dir=<a separate profile folder>, log in there once, then attach again.");
        }
        // Chrome 111 and later want PUT for a new tab.
        using var created =
            await http.SendAsync(
                new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{port}/json/new?about:blank"));
        if (!created.IsSuccessStatusCode)
            throw new QaUsage(
                $"The browser on 127.0.0.1:{port} did not open a new tab (HTTP {(int)created.StatusCode}).");
        var target = JsonElement.Parse(await created.Content.ReadAsStringAsync());
        var id = target.GetProperty("id").GetString()!;
        try
        {
            var socket = new Uri(target.GetProperty("webSocketDebuggerUrl").GetString()!);
            if (!Loopback(socket.Host))
                throw new QaUsage(
                    $"The browser gave a DevTools address on {socket.Host}, not on this computer; oml does not connect to it.");
            var cdp = await Cdp.Connect(socket, 10_000);
            var visible = !product.Contains("Headless", StringComparison.OrdinalIgnoreCase);
            return await Ready(new CdpEngine(null, null, cdp, visible, $"127.0.0.1:{port}", id), width, height);
        }
        catch
        {
            try { using var _ = await http.GetAsync($"http://127.0.0.1:{port}/json/close/{id}"); }
            catch (Exception x) when (x is HttpRequestException or TaskCanceledException)
            {
                /* the tab closes with the browser: the original error is rethrown */
            }
            throw;
        }
    }

    // The DevTools port of --attach: none given is 9222. A host that is not this computer is refused before any
    // connection.
    public static int AttachPort(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return 9222;
        if (int.TryParse(endpoint, System.Globalization.CultureInfo.InvariantCulture, out var n))
            return n is > 0 and < 65536 ? n : throw new QaUsage($"--attach: {endpoint} is not a port.");
        if (!Uri.TryCreate(endpoint.Contains("://") ? endpoint : "http://" + endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("ws" or "http"))
            throw new QaUsage("--attach takes a port (9222), or a ws:// or http:// address on 127.0.0.1.");
        if (!Loopback(uri.Host))
            throw new QaUsage(
                $"--attach: {uri.Host} is not this computer. oml attaches only to a browser on 127.0.0.1 (localhost).");
        if (uri.IsDefaultPort) throw new QaUsage("--attach: give the port, such as ws://127.0.0.1:9222.");
        return uri.Port;
    }

    static bool Loopback(string host) => host is "127.0.0.1" or "localhost" or "[::1]" or "::1";

    // browser raw and the raw step: methods that act on the whole browser are refused. Attached, the browser is the
    // user's own: also no Target call on a tab that is not oml's, and no clearing of storage, cookies or cache.
    public static string? RawRefusal(string method, JsonElement parameters, bool attached, string? ownTarget)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(method, @"^[A-Z][A-Za-z]*\.[a-z][A-Za-z]*$"))
            return $"{method} is not a DevTools method name such as Page.reload or Runtime.evaluate.";
        if (method is "Browser.close" or "Browser.crash" or "Browser.crashGpuProcess")
            return $"{method} would close the whole browser. Use oml browser stop.";
        if (!attached) return null;
        if (method.StartsWith("Target.", StringComparison.Ordinal) && parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("targetId", out var t) && t.ToString() != ownTarget)
            return $"{method}: that tab is not oml's. Attached to your browser, oml acts only on its own tab.";
        if (method.StartsWith("Storage.clear", StringComparison.Ordinal)
            || method is "Network.clearBrowserCookies" or "Network.clearBrowserCache")
            return $"{method} would clear data of your own browser. Refused while attached.";
        return null;
    }

    // Any DevTools method on oml's page, after RawRefusal.
    public async Task<JsonElement> Raw(string method, JsonElement parameters)
    {
        if (RawRefusal(method, parameters, Attached is not null, ownTarget) is { } why) throw new QaUsage(why);
        return await Cdp.Send(method, parameters.ValueKind == JsonValueKind.Object ? parameters : null, 30_000);
    }

    // Chrome writes the port it picked to DevToolsActivePort in the profile; --remote-debugging-port=0 avoids clashes.
    static async Task<int> DevToolsPort(string profile, Process process)
    {
        var file = Path.Combine(profile, "DevToolsActivePort");
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 20_000)
        {
            if (process.HasExited) throw new QaUsage($"The browser exited at start (code {process.ExitCode}).");
            try
            {
                if (File.Exists(file) && File.ReadAllLines(file) is [var first, ..]
                    && int.TryParse(first, System.Globalization.CultureInfo.InvariantCulture, out var port))
                    return port;
            }
            catch (IOException) { } // still being written
            await Task.Delay(50);
        }
        throw new QaUsage("The browser did not open its DevTools port in 20 seconds.");
    }

    void OnEvent(string method, JsonElement p)
    {
        Network.OnEvent(method, p);
        OnFrameEvent(null, method, p);
        if (method == "Page.fileChooserOpened" && chooserSession is null
            && p.TryGetProperty("backendNodeId", out var chosen)) chooser?.TrySetResult(chosen.GetInt32());
        if (method == "Runtime.bindingCalled" && p.GetProperty("name").GetString() == RecordBinding)
            OnRecorded(null, p);
        lock (gate)
        {
            if (method == "Runtime.exceptionThrown")
            {
                var d = p.GetProperty("exceptionDetails");
                var text = d.TryGetProperty("exception", out var ex) && ex.TryGetProperty("description", out var de)
                    ? de.GetString() : d.GetProperty("text").GetString();
                exceptions.Add(First(text));
                AppLog.Add("exception", text);
            }
            else if (method == "Runtime.consoleAPICalled")
            {
                var type = p.GetProperty("type").GetString() ?? "log";
                var text = string.Join(" ",
                    p.GetProperty("args").EnumerateArray()
                    .Select(a => a.TryGetProperty("value", out var v) ? v.ToString()
                        : a.TryGetProperty("description", out var d) ? d.GetString() : ""));
                if (type == "error") console.Add(First(text));
                AppLog.Add(type, text);
            }
            else if (method == "Log.entryAdded")
            {
                var entry = p.GetProperty("entry");
                var level = entry.GetProperty("level").GetString();
                if (level == "error") console.Add(First(entry.GetProperty("text").GetString()));
                AppLog.Add(level ?? "info", entry.GetProperty("text").GetString());
            }
        }
    }

    // Everything the page wrote to its console, with its exceptions, for trace.md (QaTrace). The runner's own checks
    // use the lists above.
    public QaLog AppLog { get; } = new();

    // What expect checks read of the element the last locate found (see locate.js facts); null when it is gone.
    // In the frame it was found in; its share of the window is mapped through frames of another origin above it.
    public async Task<JsonElement> Facts(string? attribute) =>
        await MapFacts(
            await E2eIn(last, $"window.__omlE2e.facts('data-testid', {JsonSerializer.Serialize(attribute)})"));

    // A call on the page library about the element the last locate found (descriptor of window.__omlqaLast), in its
    // frame.
    public Task<JsonElement> E2eLast(string call) => E2eIn(last, call);

    static string First(string? text)
    {
        var line = (text ?? "").Split('\n')[0].Trim();
        return line;
    }

    // Exceptions and console errors since the given counts (the runner keeps the counts per step).
    public (List<string> Exceptions, List<string> Console) ErrorsSince(int exceptionCount, int consoleCount)
    {
        lock (gate) return (exceptions.Skip(exceptionCount).ToList(), console.Skip(consoleCount).ToList());
    }
    public (int Exceptions, int Console) ErrorCounts() { lock (gate) return (exceptions.Count, console.Count); }

    public async Task<JsonElement> Eval(string expression, int timeoutMs = 10_000)
    {
        var r = await Cdp.Send("Runtime.evaluate", new { expression, returnByValue = true, awaitPromise = true },
            timeoutMs);
        if (r.TryGetProperty("exceptionDetails", out var ex))
            throw new QaFailure("Page script failed: "
                + (ex.TryGetProperty("exception", out var e) && e.TryGetProperty("description", out var d)
                    ? First(d.GetString()) : ex.GetProperty("text").GetString()));
        return r.GetProperty("result").TryGetProperty("value", out var v) ? v : default;
    }

    public async Task<JsonElement> Helper(string method, params object?[] args)
    {
        // A locator of the new kind (QaLocator) is resolved by e2e's reader, sent into the page on first use.
        if (method is "locate" or "table" && args[0] is string target && QaLocator.IsNew(target))
        {
            var field = method == "locate" && (bool)args[2]!;
            var (steps, attr) = QaLocator.Compile(target, (int?)args[1]);
            var at = await LocateNew(steps, field, attr);
            if (method == "locate") return at;
            if (at.TryGetProperty("found", out var f) && f.GetInt32() == 1 && !at.TryGetProperty("error", out _))
                return await EvalIn(last, QaScript.Call("tableOfLast"));
            return at;
        }
        if (OfLast.Contains(method) && !last.IsTop) return await EvalIn(last, QaScript.Call(method, args));
        if (method is "locate" or "table") (last, lastChain, LastFrames) = (Where.Top, [], null);
        else if (method == "still") still = args is [bool on] && on;
        return await Eval(QaScript.Call(method, args));
    }

    // A call on e2e's page library (window.__omlE2e, see QaE2e), sent into the page first when it is not there yet.
    public async Task<JsonElement> E2e(string call)
    {
        var expression = $"(window.__omlE2e ? {call} : {JsonSerializer.Serialize(QaE2e.Missing)})";
        var r = await Eval(expression);
        if (r.ValueKind != JsonValueKind.String || r.GetString() != QaE2e.Missing) return r;
        await Eval(QaE2e.Install);
        return await Eval(expression);
    }

    const string Settled = """
        (() => {
          if (document.readyState !== 'complete') return false;
          const tc = document.getElementById('transitionContainer');
          if (!tc) return true;
          const s = [...tc.children].filter(c => c.classList.contains('screen-container'));
          return s.length === 0 || s.length === 1 && s[0].classList.contains('active-screen') && ![...s[0].classList].some(c => /-(enter|leave|exit)(-active)?$/.test(c));
        })()
        """;

    public async Task Navigate(string url)
    {
        var r = await Cdp.Send("Page.navigate", new { url }, 30_000);
        if (r.TryGetProperty("errorText", out var error))
            throw new QaFailure($"Could not open {url}: {error.GetString()}");
    }

    // Ready: the document is complete and the network has been quiet for QuietMs (requests open longer than StuckMs
    // do not count). Returns how long it took; throws when the timeout passes first.
    public async Task<long> WaitReady(int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        await Task.Delay(60); // let a click's navigation or fetch start
        while (true)
        {
            var (inFlight, quietFor) = Network.State(StuckMs);
            if (inFlight == 0 && quietFor >= QuietMs)
            {
                // Complete, and no OutSystems screen transition running (see UiaPage.ScreenSettled).
                var state = await Eval(Settled);
                if (state.ValueKind == JsonValueKind.True) return clock.ElapsedMilliseconds;
            }
            if (clock.ElapsedMilliseconds > timeoutMs)
                throw new QaFailure($"The page was not ready in {timeoutMs} ms: {Network.Pending(StuckMs)}.");
            await Task.Delay(40);
        }
    }

    public string Mode => "cdp";
    public bool Alive => Cdp.Closed is null && process?.HasExited != true;

    public async Task<string> Url() => (await Eval("location.href")).GetString() ?? "";

    public void Dispose()
    {
        if (process is null)
        {
            // Attached: close oml's own tab only; the user's browser and tabs stay open.
            try { Cdp.Send("Page.close", null, 2_000).Wait(2_500); }
            catch (AggregateException) { /* the tab or the connection is already closed */ }
            Cdp.Dispose();
            return;
        }
        try { Cdp.Send("Browser.close", null, 2_000).Wait(2_500); }
        catch (AggregateException) { /* closing the browser ends the connection: Kill below makes sure */ }
        Cdp.Dispose();
        Kill(process, profile!);
        Win32.DestroyDesktop(desktop);
    }

    static void Kill(Process process, string profile)
    {
        try { if (!process.WaitForExit(3_000)) process.Kill(true); }
        catch (InvalidOperationException) { /* already exited */ }
        process.Dispose();
        // The profile is locked for a moment after the browser exits.
        for (var i = 0; i < 10 && Directory.Exists(profile); i++)
        {
            try { Directory.Delete(profile, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }
}

sealed class QaUsage(string message) : Exception(message);
sealed class QaFailure(string message) : Exception(message);
