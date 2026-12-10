using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;

namespace OmlCli.Qa;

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

    CdpEngine(Process? process, string? profile, Cdp cdp, bool visible, string? attached = null, string? ownTarget = null)
    {
        (this.process, this.profile, Cdp, Visible, Attached, this.ownTarget) = (process, profile, cdp, visible, attached, ownTarget);
    }

    public static async Task<CdpEngine> Start(bool headed, int width, int height, bool hiddenDesktop = false)
    {
        var exe = Locations.BrowserPath() ?? throw new QaUsage($"No Edge or Chrome found. Looked in {Locations.BrowserLooked}. Install Microsoft Edge or Chrome in its standard folder.");
        var profile = Path.Combine(Path.GetTempPath(), "oml-qa-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = !headed, RedirectStandardError = true, RedirectStandardOutput = true };
        string[] args = ["--remote-debugging-port=0", "--remote-debugging-address=127.0.0.1", "--user-data-dir=" + profile, "--no-first-run",
            "--no-default-browser-check", "--disable-background-networking", "--disable-sync", "--disable-extensions",
            "--disable-features=Translate,OptimizationHints,MediaRouter", $"--window-size={width},{height}"];
        foreach (var a in args) info.ArgumentList.Add(a);
        if (!headed) info.ArgumentList.Add("--headless=new");
        info.ArgumentList.Add("about:blank");
        // Tests only (never documented): the hidden option --hidden-desktop opens a headed window on a desktop of its own, where nobody sees it.
        // It can only hide a window: where Windows gives no such desktop the start stops.
        var hidden = IntPtr.Zero;
        Process process;
        if (headed && hiddenDesktop)
        {
            hidden = Win32.CreateHiddenDesktop(out var desktopName);
            if (hidden == IntPtr.Zero) throw new QaUsage("--hidden-desktop was given and Windows gave no desktop of its own: the window was not opened.");
            var pid = Win32.StartOnDesktop(exe, info.ArgumentList, desktopName);
            if (pid == 0) { Win32.DestroyDesktop(hidden); throw new QaUsage("Could not start " + exe + " on the hidden desktop."); }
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
            if (page.ValueKind != JsonValueKind.Object) throw new QaUsage("The browser started but has no page to drive.");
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
        foreach (var domain in new[] { "Page.enable", "Network.enable", "Runtime.enable", "Log.enable" }) await browser.Cdp.Send(domain);
        // Closed shadow roots must be recorded before the page's scripts run (every frame, every new document).
        await browser.Cdp.Send("Page.addScriptToEvaluateOnNewDocument", new { source = QaE2e.ClosedShadowHook });
        await browser.WatchFrames();
        await browser.Cdp.Send("Emulation.setDeviceMetricsOverride", new { width, height, deviceScaleFactor = 1, mobile = width < 768 });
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
            throw new QaUsage($"No browser with remote debugging on 127.0.0.1:{port}. Start Chrome with: chrome.exe --remote-debugging-port={port} --user-data-dir=<a separate profile folder>, log in there once, then attach again.");
        }
        // Chrome 111 and later want PUT for a new tab.
        using var created = await http.SendAsync(new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{port}/json/new?about:blank"));
        if (!created.IsSuccessStatusCode) throw new QaUsage($"The browser on 127.0.0.1:{port} did not open a new tab (HTTP {(int)created.StatusCode}).");
        var target = JsonElement.Parse(await created.Content.ReadAsStringAsync());
        var id = target.GetProperty("id").GetString()!;
        try
        {
            var socket = new Uri(target.GetProperty("webSocketDebuggerUrl").GetString()!);
            if (!Loopback(socket.Host)) throw new QaUsage($"The browser gave a DevTools address on {socket.Host}, not on this computer; oml does not connect to it.");
            var cdp = await Cdp.Connect(socket, 10_000);
            var visible = !product.Contains("Headless", StringComparison.OrdinalIgnoreCase);
            return await Ready(new CdpEngine(null, null, cdp, visible, $"127.0.0.1:{port}", id), width, height);
        }
        catch
        {
            try { using var _ = await http.GetAsync($"http://127.0.0.1:{port}/json/close/{id}"); }
            catch (Exception x) when (x is HttpRequestException or TaskCanceledException) { /* the tab closes with the browser: the original error is rethrown */ }
            throw;
        }
    }

    // The DevTools port of --attach: none given is 9222. A host that is not this computer is refused before any connection.
    public static int AttachPort(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return 9222;
        if (int.TryParse(endpoint, System.Globalization.CultureInfo.InvariantCulture, out var n)) return n is > 0 and < 65536 ? n : throw new QaUsage($"--attach: {endpoint} is not a port.");
        if (!Uri.TryCreate(endpoint.Contains("://") ? endpoint : "http://" + endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("ws" or "http"))
            throw new QaUsage("--attach takes a port (9222), or a ws:// or http:// address on 127.0.0.1.");
        if (!Loopback(uri.Host)) throw new QaUsage($"--attach: {uri.Host} is not this computer. oml attaches only to a browser on 127.0.0.1 (localhost).");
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
        if (method.StartsWith("Storage.clear", StringComparison.Ordinal) || method is "Network.clearBrowserCookies" or "Network.clearBrowserCache")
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
                if (File.Exists(file) && File.ReadAllLines(file) is [var first, ..] && int.TryParse(first, System.Globalization.CultureInfo.InvariantCulture, out var port)) return port;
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
        if (method == "Page.fileChooserOpened" && chooserSession is null && p.TryGetProperty("backendNodeId", out var chosen)) chooser?.TrySetResult(chosen.GetInt32());
        if (method == "Runtime.bindingCalled" && p.GetProperty("name").GetString() == RecordBinding) OnRecorded(null, p);
        lock (gate)
        {
            if (method == "Runtime.exceptionThrown")
            {
                var d = p.GetProperty("exceptionDetails");
                var text = d.TryGetProperty("exception", out var ex) && ex.TryGetProperty("description", out var de) ? de.GetString() : d.GetProperty("text").GetString();
                exceptions.Add(First(text));
                AppLog.Add("exception", text);
            }
            else if (method == "Runtime.consoleAPICalled")
            {
                var type = p.GetProperty("type").GetString() ?? "log";
                var text = string.Join(" ", p.GetProperty("args").EnumerateArray().Select(a => a.TryGetProperty("value", out var v) ? v.ToString() : a.TryGetProperty("description", out var d) ? d.GetString() : ""));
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

    // Everything the page wrote to its console, with its exceptions, for trace.md (QaTrace). The runner's own checks use the lists above.
    public QaLog AppLog { get; } = new();

    // What expect checks read of the element the last locate found (see locate.js facts); null when it is gone.
    // In the frame it was found in; its share of the window is mapped through frames of another origin above it.
    public async Task<JsonElement> Facts(string? attribute) => await MapFacts(await E2eIn(last, $"window.__omlE2e.facts('data-testid', {JsonSerializer.Serialize(attribute)})"));

    // A call on the page library about the element the last locate found (descriptor of window.__omlqaLast), in its frame.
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
        var r = await Cdp.Send("Runtime.evaluate", new { expression, returnByValue = true, awaitPromise = true }, timeoutMs);
        if (r.TryGetProperty("exceptionDetails", out var ex))
            throw new QaFailure("Page script failed: " + (ex.TryGetProperty("exception", out var e) && e.TryGetProperty("description", out var d) ? First(d.GetString()) : ex.GetProperty("text").GetString()));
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
            if (at.TryGetProperty("found", out var f) && f.GetInt32() == 1 && !at.TryGetProperty("error", out _)) return await EvalIn(last, QaScript.Call("tableOfLast"));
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
        if (r.TryGetProperty("errorText", out var error)) throw new QaFailure($"Could not open {url}: {error.GetString()}");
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

    // A real mouse click at the element's centre, after locate scrolled it into view and hit-tested it.
    public async Task Activate(JsonElement at)
    {
        // x and y are in the page's viewport: a locate inside an iframe has already added the frame's offset.
        var (x, y) = (at.GetProperty("x").GetDouble(), at.GetProperty("y").GetDouble());
        Input();
        await Cdp.Send("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y });
        Input();
        try { await Cdp.Send("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", clickCount = 1 }); }
        catch (CdpException)
        {
            // A press is always released, even after a timeout fired: a button held down would stay down for the next step.
            try { await Cdp.Send("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", clickCount = 1 }, 1_000); } catch (CdpException) { /* the original failure is rethrown below */ }
            throw;
        }
        await Cdp.Send("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", clickCount = 1 });
    }

    // The file input the last locate found takes the files (an empty list clears it). The chosen files are the paths given; the
    // browser reads them when the page's form is sent, oml reads none of them.
    public async Task SetFiles(IReadOnlyList<string> files)
    {
        var input = await Helper("fileInputOfLast");
        if (input.ValueKind != JsonValueKind.Object) throw new QaFailure("The element is not a file input (<input type=file>).");
        if (input.GetProperty("disabled").GetBoolean()) throw new QaFailure("The file input is disabled.");
        if (files.Count > 1 && !input.GetProperty("multiple").GetBoolean()) throw new QaFailure($"The file input takes one file ({files.Count} given): it has no \"multiple\".");
        Input();
        if (files.Count == 0)
        {
            // The browser fires no change event for a list emptied through DevTools; a person clearing the input does fire one.
            await EvalIn(last, "(() => { const e = window.__omlqaLast; e.value = ''; e.dispatchEvent(new Event('input', { bubbles: true })); e.dispatchEvent(new Event('change', { bubbles: true })); return true; })()");
            return;
        }
        var node = await Cdp.SendTo(last.Session, "Runtime.evaluate", Evaluate(last, "window.__omlqaLast", byValue: false));
        var objectId = node.GetProperty("result").GetProperty("objectId").GetString();
        try { await Cdp.SendTo(last.Session, "DOM.setFileInputFiles", new { files, objectId }); }
        finally { try { await Cdp.SendTo(last.Session, "Runtime.releaseObject", new { objectId }, 2_000); } catch (CdpException) { /* cleanup: the page went away */ } }
    }

    // A control that opens a file chooser: the click is intercepted (Page.fileChooserOpened names the input the chooser would
    // fill) and the files go to that input, so no native dialog ever opens.
    TaskCompletionSource<int>? chooser;
    // The session the chooser opens in: the page's (null), or that of the out-of-process iframe the control is in.
    string? chooserSession;
    public async Task ChooseFiles(JsonElement at, IReadOnlyList<string> files, int waitMs)
    {
        var session = chooserSession = last.Session;
        var opened = chooser = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Cdp.SendTo(session, "Page.setInterceptFileChooserDialog", new { enabled = true });
        try
        {
            await Activate(at);
            using var delay = new CancellationTokenSource();
            var first = await Task.WhenAny(opened.Task, Task.Delay(Math.Max(1, waitMs), delay.Token));
            delay.Cancel();
            if (first != opened.Task)
                throw new QaFailure($"The control opened no file chooser within {waitMs} ms of the click. Target the file input itself (css:input[type=file], label:, testid:) or the control that opens the chooser.");
            Input();
            await Cdp.SendTo(session, "DOM.setFileInputFiles", new { files, backendNodeId = opened.Task.Result });
        }
        finally
        {
            chooser = null;
            chooserSession = null;
            try { await Cdp.SendTo(session, "Page.setInterceptFileChooserDialog", new { enabled = false }, 3_000); } catch (CdpException) { /* cleanup: the page went away */ }
        }
    }

    // A drag: the pointer moves to the element, an element that can be dragged (draggable) gets the drag events a person's drag
    // fires, and any other drag is the pointer's: press, move through two points between, release. The target is measured again
    // after the press (an app may rearrange on it: a list lifting the item) and the button is released whatever happens.
    // An app that cancels dragstart follows the pointer itself, so the pointer drags then too.
    public async Task Drag(JsonElement from, Func<Task<JsonElement>> target)
    {
        var (x0, y0) = (from.GetProperty("x").GetDouble(), from.GetProperty("y").GetDouble());
        Input();
        await Cdp.Send("Input.dispatchMouseEvent", new { type = "mouseMoved", x = x0, y = y0 });
        var first = await target();
        var (fx, fy) = (first.GetProperty("x").GetDouble(), first.GetProperty("y").GetDouble());
        Input();
        // Both ends in one iframe of another origin: its drag events are fired in that frame, at its own coordinates.
        var html = from.TryGetProperty("_in", out var fin) && first.TryGetProperty("_in", out var tin) && fin.GetString() == tin.GetString()
            ? (await EvalIn(Parse(fin.GetString()!), HtmlDrag(from.GetProperty("_lx").GetDouble(), from.GetProperty("_ly").GetDouble(), first.GetProperty("_lx").GetDouble(), first.GetProperty("_ly").GetDouble()))).GetString()
            : (await Eval(HtmlDrag(x0, y0, fx, fy))).GetString();
        if (html is "dropped" or "refused")
        {
            // Refused: the app took no drop (dragover was not cancelled). The drag was done; what the screen shows says the rest.
            await Cdp.Send("Input.dispatchMouseEvent", new { type = "mouseMoved", x = fx, y = fy });
            return;
        }
        Input();
        await Cdp.Send("Input.dispatchMouseEvent", new { type = "mousePressed", x = x0, y = y0, button = "left", buttons = 1, clickCount = 1 });
        var (x, y) = (x0, y0);
        try
        {
            JsonElement to;
            try { to = await target(); }
            catch (QaFailure e) { throw new QaFailure($"The drop target is gone or ambiguous, and the source was already pressed (released again, nothing dropped): {e.Message}"); }
            var (tx, ty) = (to.GetProperty("x").GetDouble(), to.GetProperty("y").GetDouble());
            const int steps = 3;
            for (var i = 1; i <= steps; i++)
            {
                Input();
                (x, y) = (x0 + (tx - x0) * i / steps, y0 + (ty - y0) * i / steps);
                await Cdp.Send("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y, button = "left", buttons = 1 });
            }
        }
        finally
        {
            await Cdp.Send("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", buttons = 0, clickCount = 1 });
        }
    }

    // After e2e's page library (htmlDrag): none (nothing draggable at the start), cancelled (the app cancelled dragstart),
    // dropped, refused (the element under the target took no drop).
    static string HtmlDrag(double fromX, double fromY, double toX, double toY)
    {
        static string N(double v) => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        var (fx, fy, tx, ty) = (N(fromX), N(fromY), N(toX), N(toY));
        return $$"""
        (() => {
          const CLOSED = Symbol.for('e2e.closedShadowRoots');
          const deepAt = (x, y) => {
            let at = document.elementFromPoint(x, y);
            for (let k = 0; at && k < 32; k++) {
              const s = at.shadowRoot || (window[CLOSED] && window[CLOSED].get(at)), inner = s && s.elementFromPoint(x, y);
              if (!inner || inner === at) break;
              at = inner;
            }
            return at;
          };
          let source = deepAt({{fx}}, {{fy}});
          if (!source || source.localName === 'iframe') return 'none';
          while (source && source.draggable !== true) { const root = source.getRootNode(); source = source.parentElement || (root instanceof ShadowRoot ? root.host : null); }
          if (!source) return 'none';
          const data = new DataTransfer();
          const fire = (el, type, x, y) => el.dispatchEvent(new DragEvent(type, { bubbles: true, composed: true, cancelable: type !== 'dragleave' && type !== 'dragend', clientX: x, clientY: y, screenX: x, screenY: y, dataTransfer: data }));
          if (!fire(source, 'dragstart', {{fx}}, {{fy}})) return 'cancelled';
          fire(source, 'drag', {{tx}}, {{ty}});
          const target = deepAt({{tx}}, {{ty}});
          let result = 'refused';
          if (target) {
            fire(target, 'dragenter', {{tx}}, {{ty}});
            if (!fire(target, 'dragover', {{tx}}, {{ty}})) { fire(target, 'drop', {{tx}}, {{ty}}); result = 'dropped'; } else fire(target, 'dragleave', {{tx}}, {{ty}});
          }
          fire(source, 'dragend', {{tx}}, {{ty}});
          return result;
        })()
        """;
    }

    public int OperationLimitMs { set => Cdp.Limit = value; }
    int deadline, inputs;
    readonly Stopwatch inputClock = new();
    public void BeginStep(int deadlineMs = 0)
    {
        Cdp.TimedOut = false;
        (deadline, inputs) = (deadlineMs, 0);
    }

    // After a call timed out in this step nothing more reaches the page: the step has failed, and what it would still send
    // (the rest of a click, the text of a fill) must not act on an app the step no longer waits for. The same when the step's
    // deadline passed between two inputs, though no single call timed out (a page that answers each one slowly).
    void Input()
    {
        if (Cdp.TimedOut) throw new QaFailure("Nothing was sent to the page: an earlier call of this step got no answer in time.");
        if (inputs++ == 0) inputClock.Restart();
        else if (deadline > 0 && inputClock.ElapsedMilliseconds > deadline)
            throw new QaFailure($"Nothing more was sent to the page: the step's {deadline} ms ran out between two of its inputs (the page answers slowly).");
    }

    // Focus and select the field's text, then type over it (an empty text deletes it), as a person would. Text goes only to
    // the field that still holds the keyboard (an app's focus handler can send it on), by insertion, so any character works:
    // é, ქართული, an emoji.
    public async Task Type(string text)
    {
        Input();
        await Helper("focusLast");
        if (!(await Helper("focusHeld")).GetBoolean() || !await ChainFocused())
            throw new QaFailure("The field does not hold the keyboard after it was focused (a script moved the focus on); nothing was typed.");
        Input();
        if (text.Length == 0) await Press("Backspace");
        else await Cdp.Send("Input.insertText", new { text });
    }

    public Task<QaNetwork.CallResult> ReadCall(QaNetwork.Request request) => QaNetwork.Read(Cdp, request);

    static readonly Dictionary<string, (string Code, int Vk)> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Enter"] = ("Enter", 13),
        ["Tab"] = ("Tab", 9),
        ["Escape"] = ("Escape", 27),
        ["Backspace"] = ("Backspace", 8),
        ["Delete"] = ("Delete", 46),
        ["ArrowDown"] = ("ArrowDown", 40),
        ["ArrowUp"] = ("ArrowUp", 38),
        ["ArrowLeft"] = ("ArrowLeft", 37),
        ["ArrowRight"] = ("ArrowRight", 39),
        ["Space"] = ("Space", 32),
    };

    public async Task Press(string key)
    {
        if (!Keys.TryGetValue(key, out var k))
        {
            // One printable character that is no named key (é, ქ, 😊, a): typed as itself, as a key press of no physical key. Chromium
            // takes the character in a key event's text, and the page sees keydown, the text, input and keyup.
            if (key.EnumerateRunes().Count() != 1 || char.IsControl(key, 0)) throw new QaUsage($"press: unknown key {key}. Known: {string.Join(", ", Keys.Keys)}, or one character such as é.");
            Input();
            await Cdp.Send("Input.dispatchKeyEvent", new { type = "keyDown", key, text = key, unmodifiedText = key });
            await Cdp.Send("Input.dispatchKeyEvent", new { type = "keyUp", key });
            return;
        }
        Input();
        var name = key.Equals("Space", StringComparison.OrdinalIgnoreCase) ? " " : k.Code;
        var text = k.Vk == 13 ? "\r" : k.Vk == 32 ? " " : null;
        await Cdp.Send("Input.dispatchKeyEvent", new { type = text is null ? "rawKeyDown" : "keyDown", key = name, code = k.Code, windowsVirtualKeyCode = k.Vk, text });
        await Cdp.Send("Input.dispatchKeyEvent", new { type = "keyUp", key = name, code = k.Code, windowsVirtualKeyCode = k.Vk });
    }

    public Task<QaShot.Shot> Screenshot(string file, QaShot.Limit limit) => Capture(file, limit, null);

    // The window, or an area of the page in CSS pixels (look's element), shrunk to the limit after capture. (A clip scale would
    // skip the shrink, but its result depends on the device pixel ratio and on the zoom a phone emulation applies.)
    public async Task<QaShot.Shot> Capture(string file, QaShot.Limit limit, (double X, double Y, double Width, double Height)? area) =>
        await QaShot.Write(file, await CapturePng(area), limit);

    // The browser's own PNG bytes, the caret hidden: the viewport, or the area of the page (CSS pixels from the page's corner).
    // freeze: also stop animations for the capture (expect screenshot compares two captures; a failure shot or a look leaves the app alone).
    public async Task<byte[]> CapturePng((double X, double Y, double Width, double Height)? area, bool freeze = false)
    {
        object request = area is { } a
            ? new { format = "png", captureBeyondViewport = true, clip = new { x = a.X, y = a.Y, width = a.Width, height = a.Height, scale = 1 } }
            : new { format = "png" };
        // The caret blinks: a screenshot would catch it on or off. Hidden by a stylesheet for the capture only (no attribute of
        // any element changes, so a framework that is hydrating reads nothing odd), then taken away again.
        var hidden = false;
        var hide = freeze ? HideCaret.Replace("/*FREEZE*/", "freeze(doc);") : HideCaret;
        // Hiding the caret and restoring it are best effort: without them the shot is taken as the page shows it.
        try { hidden = (await Eval(hide, 3_000)).ValueKind == JsonValueKind.True; }
        catch (Exception e) when (e is CdpException or QaFailure) { /* shot is taken with the caret as it is */ }
        // Iframes of another origin than the page's: the same, in each of them.
        var others = OtherOrigins();
        foreach (var w in others) try { await EvalIn(w, hide, 3_000); } catch (Exception e) when (e is CdpException or QaFailure) { /* this frame keeps its caret */ }
        try
        {
            var r = await Cdp.Send("Page.captureScreenshot", request, 20_000);
            return Convert.FromBase64String(r.GetProperty("data").GetString()!);
        }
        finally
        {
            if (hidden) try { await Eval(ShowCaret, 3_000); } catch (Exception e) when (e is CdpException or QaFailure) { /* the page navigated: its new document has a caret again */ }
            foreach (var w in others) try { await EvalIn(w, ShowCaret, 3_000); } catch (Exception e) when (e is CdpException or QaFailure) { /* same */ }
        }
    }

    // An adopted stylesheet in the document, every same-origin iframe and every shadow root (open or closed, through the record
    // QaE2e.ClosedShadowHook keeps); the second script takes it out again. Animations are stopped the way e2e does it: a finite one
    // (a transition, a keyframe run) jumps to its end, an endless one to its start and plays again after the capture.
    const string HideCaret = """
        (() => {
          const CLOSED = Symbol.for('e2e.closedShadowRoots');
          const given = [], resume = [];
          const freeze = doc => {
            try {
              for (const a of doc.getAnimations()) {
                if (!a.effect || a.playbackRate === 0 || a.playState === 'paused') continue;
                const end = a.effect.getComputedTiming().endTime;
                try { if (Number.isFinite(Number(end))) a.finish(); else { a.cancel(); resume.push(a); } } catch (e) { }
              }
            } catch (e) { }
          };
          const adopt = root => {
            try { const sheet = new ((root.ownerDocument || root).defaultView || window).CSSStyleSheet(); sheet.replaceSync('*, *::before, *::after { caret-color: transparent !important; }'); root.adoptedStyleSheets = [...root.adoptedStyleSheets, sheet]; given.push([root, sheet]); } catch (e) { }
          };
          const walk = (doc, view) => {
            adopt(doc);
            /*FREEZE*/
            const visit = scope => {
              for (const e of scope.querySelectorAll('*')) {
                const s = e.shadowRoot || (view[CLOSED] && view[CLOSED].get(e));
                if (s) { adopt(s); visit(s); }
                if (e.localName === 'iframe') { try { if (e.contentDocument) walk(e.contentDocument, e.contentWindow); } catch (x) { } }
              }
            };
            visit(doc);
          };
          walk(document, window);
          window.__omlqaCaret = given;
          window.__omlqaResume = resume;
          return true;
        })()
        """;
    const string ShowCaret = """
        (() => {
          for (const a of window.__omlqaResume || []) { try { a.play(); } catch (e) { } }
          window.__omlqaResume = undefined;
          for (const [root, sheet] of window.__omlqaCaret || []) { try { root.adoptedStyleSheets = root.adoptedStyleSheets.filter(s => s !== sheet); } catch (e) { } }
          window.__omlqaCaret = undefined;
          return true;
        })()
        """;

    public async Task<string> Url() => (await Eval("location.href")).GetString() ?? "";

    public void Dispose()
    {
        if (process is null)
        {
            // Attached: close oml's own tab only; the user's browser and tabs stay open.
            try { Cdp.Send("Page.close", null, 2_000).Wait(2_500); } catch (AggregateException) { /* the tab or the connection is already closed */ }
            Cdp.Dispose();
            return;
        }
        try { Cdp.Send("Browser.close", null, 2_000).Wait(2_500); } catch (AggregateException) { /* closing the browser ends the connection: Kill below makes sure */ }
        Cdp.Dispose();
        Kill(process, profile!);
        Win32.DestroyDesktop(desktop);
    }

    static void Kill(Process process, string profile)
    {
        try { if (!process.WaitForExit(3_000)) process.Kill(true); } catch (InvalidOperationException) { /* already exited */ }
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
