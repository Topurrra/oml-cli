using System.Diagnostics;
using System.Text.Json;

namespace OmlCli.Qa.Engines;

sealed partial class CdpEngine : IQaEngine
{
    // A real mouse click at the element's centre, after locate scrolled it into view and hit-tested it.
    public async Task Activate(JsonElement at)
    {
        // x and y are in the page's viewport: a locate inside an iframe has already added the frame's offset.
        var (x, y) = (at.GetProperty("x").GetDouble(), at.GetProperty("y").GetDouble());
        Input();
        await Cdp.Send("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y });
        Input();
        try
        {
            await Cdp.Send("Input.dispatchMouseEvent",
                new { type = "mousePressed", x, y, button = "left", clickCount = 1 });
        }
        catch (CdpException)
        {
            // A press is always released, even after a timeout fired: a button held down would stay down for the next
            // step.
            await Cdp.TrySend("Input.dispatchMouseEvent",
                new { type = "mouseReleased", x, y, button = "left", clickCount = 1 }, 1_000);
            throw;
        }
        await Cdp.Send("Input.dispatchMouseEvent",
            new { type = "mouseReleased", x, y, button = "left", clickCount = 1 });
    }

    // The file input the last locate found takes the files (an empty list clears it). The chosen files are the paths
    // given; the browser reads them when the page's form is sent, oml reads none of them.
    public async Task SetFiles(IReadOnlyList<string> files)
    {
        var input = await Helper("fileInputOfLast");
        if (input.ValueKind != JsonValueKind.Object)
            throw new QaFailure("The element is not a file input (<input type=file>).");
        if (input.GetProperty("disabled").GetBoolean()) throw new QaFailure("The file input is disabled.");
        if (files.Count > 1 && !input.GetProperty("multiple").GetBoolean())
            throw new QaFailure($"The file input takes one file ({files.Count} given): it has no \"multiple\".");
        Input();
        if (files.Count == 0)
        {
            // The browser fires no change event for a list emptied through DevTools; a person clearing the input does
            // fire one.
            await EvalIn(last,
                "(() => { const e = window.__omlqaLast; e.value = ''; e.dispatchEvent(new Event('input', { bubbles: true })); e.dispatchEvent(new Event('change', { bubbles: true })); return true; })()");
            return;
        }
        var node = await Cdp.SendTo(last.Session, "Runtime.evaluate",
            Evaluate(last, "window.__omlqaLast", byValue: false));
        var objectId = node.GetProperty("result").GetProperty("objectId").GetString();
        try { await Cdp.SendTo(last.Session, "DOM.setFileInputFiles", new { files, objectId }); }
        finally { await Cdp.TrySend("Runtime.releaseObject", new { objectId }, 2_000, last.Session); }
    }

    // A control that opens a file chooser: the click is intercepted (Page.fileChooserOpened names the input the chooser
    // would fill) and the files go to that input, so no native dialog ever opens.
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
                throw new QaFailure(
                    $"The control opened no file chooser within {waitMs} ms of the click. Target the file input itself (css:input[type=file], label:, testid:) or the control that opens the chooser.");
            Input();
            await Cdp.SendTo(session, "DOM.setFileInputFiles", new { files, backendNodeId = opened.Task.Result });
        }
        finally
        {
            chooser = null;
            chooserSession = null;
            await Cdp.TrySend("Page.setInterceptFileChooserDialog", new { enabled = false }, 3_000, session);
        }
    }

    // A drag: the pointer moves to the element, an element that can be dragged (draggable) gets the drag events a
    // person's drag fires, and any other drag is the pointer's: press, move through two points between, release. The
    // target is measured again after the press (an app may rearrange on it: a list lifting the item) and the button is
    // released whatever happens. An app that cancels dragstart follows the pointer itself, so the pointer drags then
    // too.
    public async Task Drag(JsonElement from, Func<Task<JsonElement>> target)
    {
        var (x0, y0) = (from.GetProperty("x").GetDouble(), from.GetProperty("y").GetDouble());
        Input();
        await Cdp.Send("Input.dispatchMouseEvent", new { type = "mouseMoved", x = x0, y = y0 });
        var first = await target();
        var (fx, fy) = (first.GetProperty("x").GetDouble(), first.GetProperty("y").GetDouble());
        Input();
        // Both ends in one iframe of another origin: its drag events are fired in that frame, at its own coordinates.
        var html = from.TryGetProperty("_in", out var fin) && first.TryGetProperty("_in", out var tin)
            && fin.GetString() == tin.GetString()
            ? (await EvalIn(Parse(fin.GetString()!),
                HtmlDrag(from.GetProperty("_lx").GetDouble(), from.GetProperty("_ly").GetDouble(),
                    first.GetProperty("_lx").GetDouble(), first.GetProperty("_ly").GetDouble()))).GetString()
            : (await Eval(HtmlDrag(x0, y0, fx, fy))).GetString();
        if (html is "dropped" or "refused")
        {
            // Refused: the app took no drop (dragover was not cancelled). The drag was done; what the screen shows says
            // the rest.
            await Cdp.Send("Input.dispatchMouseEvent", new { type = "mouseMoved", x = fx, y = fy });
            return;
        }
        Input();
        await Cdp.Send("Input.dispatchMouseEvent",
            new { type = "mousePressed", x = x0, y = y0, button = "left", buttons = 1, clickCount = 1 });
        var (x, y) = (x0, y0);
        try
        {
            JsonElement to;
            try { to = await target(); }
            catch (QaFailure e)
            {
                throw new QaFailure(
                    $"The drop target is gone or ambiguous, and the source was already pressed (released again, nothing dropped): {e.Message}");
            }
            var (tx, ty) = (to.GetProperty("x").GetDouble(), to.GetProperty("y").GetDouble());
            const int steps = 3;
            for (var i = 1; i <= steps; i++)
            {
                Input();
                (x, y) = (x0 + (tx - x0) * i / steps, y0 + (ty - y0) * i / steps);
                await Cdp.Send("Input.dispatchMouseEvent",
                    new { type = "mouseMoved", x, y, button = "left", buttons = 1 });
            }
        }
        finally
        {
            await Cdp.Send("Input.dispatchMouseEvent",
                new { type = "mouseReleased", x, y, button = "left", buttons = 0, clickCount = 1 });
        }
    }

    // After e2e's page library (htmlDrag): none (nothing draggable at the start), cancelled (the app cancelled
    // dragstart), dropped, refused (the element under the target took no drop).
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

    // After a call timed out in this step nothing more reaches the page: the step has failed, and what it would still
    // send (the rest of a click, the text of a fill) must not act on an app the step no longer waits for. The same when
    // the step's deadline passed between two inputs, though no single call timed out (a page that answers each one
    // slowly).
    void Input()
    {
        if (Cdp.TimedOut)
            throw new QaFailure("Nothing was sent to the page: an earlier call of this step got no answer in time.");
        if (inputs++ == 0) inputClock.Restart();
        else if (deadline > 0 && inputClock.ElapsedMilliseconds > deadline)
            throw new QaFailure(
                $"Nothing more was sent to the page: the step's {deadline} ms ran out between two of its inputs (the page answers slowly).");
    }

    // Focus and select the field's text, then type over it (an empty text deletes it), as a person would. Text goes
    // only to the field that still holds the keyboard (an app's focus handler can send it on), by insertion, so any
    // character works: é, ქართული, an emoji.
    public async Task Type(string text)
    {
        Input();
        await Helper("focusLast");
        if (!(await Helper("focusHeld")).GetBoolean() || !await ChainFocused())
            throw new QaFailure(
                "The field does not hold the keyboard after it was focused (a script moved the focus on); nothing was typed.");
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
            // One printable character that is no named key (é, ქ, 😊, a): typed as itself, as a key press of no
            // physical key. Chromium takes the character in a key event's text, and the page sees keydown, the text,
            // input and keyup.
            if (key.EnumerateRunes().Count() != 1 || char.IsControl(key, 0))
                throw new QaUsage(
                    $"press: unknown key {key}. Known: {string.Join(", ", Keys.Keys)}, or one character such as é.");
            Input();
            await Cdp.Send("Input.dispatchKeyEvent", new { type = "keyDown", key, text = key, unmodifiedText = key });
            await Cdp.Send("Input.dispatchKeyEvent", new { type = "keyUp", key });
            return;
        }
        Input();
        var name = key.Equals("Space", StringComparison.OrdinalIgnoreCase) ? " " : k.Code;
        var text = k.Vk == 13 ? "\r" : k.Vk == 32 ? " " : null;
        await Cdp.Send("Input.dispatchKeyEvent",
            new
            {
                type = text is null ? "rawKeyDown" : "keyDown",
                key = name,
                code = k.Code,
                windowsVirtualKeyCode = k.Vk,
                text
            });
        await Cdp.Send("Input.dispatchKeyEvent",
            new { type = "keyUp", key = name, code = k.Code, windowsVirtualKeyCode = k.Vk });
    }

    public Task<QaShot.Shot> Screenshot(string file, QaShot.Limit limit) => Capture(file, limit, null);

    // The window, or an area of the page in CSS pixels (look's element), shrunk to the limit after capture. (A clip
    // scale would skip the shrink, but its result depends on the device pixel ratio and on the zoom a phone emulation
    // applies.)
    public async Task<QaShot.Shot> Capture(string file, QaShot.Limit limit,
        (double X, double Y, double Width, double Height)? area) =>
        await QaShot.Write(file, await CapturePng(area), limit);

    // The browser's own PNG bytes, the caret hidden: the viewport, or the area of the page (CSS pixels from the page's
    // corner). freeze: also stop animations for the capture (expect screenshot compares two captures; a failure shot or
    // a look leaves the app alone).
    public async Task<byte[]> CapturePng((double X, double Y, double Width, double Height)? area, bool freeze = false)
    {
        object request = area is { } a
            ? new
            {
                format = "png",
                captureBeyondViewport = true,
                clip = new { x = a.X, y = a.Y, width = a.Width, height = a.Height, scale = 1 }
            }
            : new { format = "png" };
        // The caret blinks: a screenshot would catch it on or off. Hidden by a stylesheet for the capture only (no
        // attribute of any element changes, so a framework that is hydrating reads nothing odd), then taken away again.
        var hidden = false;
        var hide = freeze ? HideCaret.Replace("/*FREEZE*/", "freeze(doc);") : HideCaret;
        // Hiding the caret and restoring it are best effort: without them the shot is taken as the page shows it.
        try { hidden = (await Eval(hide, 3_000)).ValueKind == JsonValueKind.True; }
        catch (Exception e) when (e is CdpException or QaFailure) { /* shot is taken with the caret as it is */ }
        // Iframes of another origin than the page's: the same, in each of them.
        var others = OtherOrigins();
        foreach (var w in others) try { await EvalIn(w, hide, 3_000); }
            catch (Exception e) when (e is CdpException or QaFailure) { /* this frame keeps its caret */ }
        try
        {
            var r = await Cdp.Send("Page.captureScreenshot", request, 20_000);
            return Convert.FromBase64String(r.GetProperty("data").GetString()!);
        }
        finally
        {
            if (hidden) try { await Eval(ShowCaret, 3_000); }
                catch (Exception e) when (e is CdpException or QaFailure)
                {
                    /* the page navigated: its new document has a caret again */
                }
            foreach (var w in others) try { await EvalIn(w, ShowCaret, 3_000); }
                catch (Exception e) when (e is CdpException or QaFailure) { /* same */ }
        }
    }

    // An adopted stylesheet in the document, every same-origin iframe and every shadow root (open or closed, through
    // the record QaE2e.ClosedShadowHook keeps); the second script takes it out again. Animations are stopped the way
    // e2e does it: a finite one (a transition, a keyframe run) jumps to its end, an endless one to its start and plays
    // again after the capture.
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
}
