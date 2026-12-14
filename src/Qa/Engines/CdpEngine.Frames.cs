using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Qa.Engines;

// Iframes of another origin. The page library (locate.js) reads the page and its same-origin iframes itself; at an
// iframe of another origin it hands off ({ handoff: { at, fi, hidden } }) and oml resolves the rest of the locator in
// that frame's own document: an iframe of the same site runs in the page's process and is reached by its execution
// context; one of another site runs in a process of its own (an out-of-process iframe) and is reached through a flat
// child session (Target.setAutoAttach on the page's own session only, never on other tabs). The point found there is
// mapped back to the page's viewport through every frame on the way (frameAt: the frame's content box, borders and
// padding, scroll, nested frames), with a hit test at each level, so clicks and typing stay real input events of the
// page. What the last locate found lives in the frame it was found in (last): the helpers that read or change it run
// there.
sealed partial class CdpEngine
{
    // Where a script runs: the page (Top), a frame in the page's own process (its Context in the page's session), or a
    // frame of another site (its Session; Context for a frame inside it that shares its process).
    readonly record struct Where(string? Session, int? Context)
    {
        public static readonly Where Top = new(null, null);
        public bool IsTop => Session is null && Context is null;
        public string Key => $"{Session}|{Context}";
    }

    // The main world of every frame by session ("" is the page's own) and frame id: its execution context and origin.
    readonly ConcurrentDictionary<(string Session, string Frame), (int Id, string Origin)> contexts = new();
    // Out-of-process iframes: frame id (= target id) -> the child session oml attached to it.
    readonly ConcurrentDictionary<string, string> frameSessions = new();
    string? mainFrame;

    Where last = Where.Top;
    List<(Where Parent, int Fi)> lastChain = [];
    bool still;
    // The frame steps of the last locate of the new kind ("frame:#pay >> frame:[name=x]"), null when it entered no
    // frame: the cache names a target's frame path with it (QaCache.Describe).
    public string? LastFrames { get; private set; }
    // The last locate found its element inside an iframe of another origin.
    public bool LastInOtherOrigin => !last.IsTop;

    // Iframes only (a worker or other child target is let go at once); each new one waits until oml set it up (the
    // closed-shadow record must exist before its scripts run).
    static object AutoAttach() =>
        new
        {
            autoAttach = true,
            waitForDebuggerOnStart = true,
            flatten = true,
            filter = new object[] { new { type = "iframe", exclude = false } }
        };

    async Task WatchFrames()
    {
        Cdp.SessionEvent += OnSessionEvent;
        try
        {
            mainFrame = (await Cdp.Send("Page.getFrameTree")).GetProperty("frameTree").GetProperty("frame")
            .GetProperty("id").GetString();
        }
        catch (CdpException)
        {
            /* no main frame id yet: frames are matched by session */
        }
        await Cdp.Send("Target.setAutoAttach", AutoAttach());
    }

    void OnSessionEvent(string session, string method, JsonElement p)
    {
        OnFrameEvent(session, method, p);
        if (method == "Runtime.bindingCalled" && p.GetProperty("name").GetString() == RecordBinding)
        {
            OnRecorded(session, p);
            return;
        }
        if (method == "Page.fileChooserOpened")
        {
            if (chooserSession == session && p.TryGetProperty("backendNodeId", out var chosen))
                chooser?.TrySetResult(chosen.GetInt32());
            return;
        }
        // A frame's requests count for "ready", its errors and console for the step, as the page's own do.
        if (method.StartsWith("Network.", StringComparison.Ordinal)
            || method is "Runtime.exceptionThrown" or "Runtime.consoleAPICalled" or "Runtime.bindingCalled")
            OnEvent(method, p);
    }

    // Execution contexts and attached frames, from the page's session (null) and from every child session.
    void OnFrameEvent(string? session, string method, JsonElement p)
    {
        var s = session ?? "";
        if (method is "Runtime.executionContextCreated" or "Runtime.executionContextDestroyed"
            or "Runtime.executionContextsCleared" or "Target.attachedToTarget" or "Target.detachedFromTarget")
            framesChanged = true;
        switch (method)
        {
            case "Runtime.executionContextCreated":
            {
                var c = p.GetProperty("context");
                if (c.TryGetProperty("auxData", out var aux) && aux.TryGetProperty("isDefault", out var d)
                    && d.ValueKind == JsonValueKind.True
                    && aux.TryGetProperty("frameId", out var f) && f.GetString() is { } frame)
                    contexts[(s, frame)] =
                        (c.GetProperty("id").GetInt32(), c.TryGetProperty("origin", out var o) ? o.GetString() ?? ""
                            : "");
                break;
            }
            case "Runtime.executionContextDestroyed":
                if (p.TryGetProperty("executionContextId", out var gone))
                    foreach (var k in contexts.Where(x => x.Key.Session == s && x.Value.Id == gone.GetInt32())
                        .Select(x => x.Key).ToList()) contexts.TryRemove(k, out _);
                break;
            case "Runtime.executionContextsCleared":
                foreach (var k in contexts.Keys.Where(k => k.Session == s).ToList()) contexts.TryRemove(k, out _);
                break;
            case "Target.attachedToTarget":
            {
                var child = p.GetProperty("sessionId").GetString()!;
                var info = p.GetProperty("targetInfo");
                var waiting = p.TryGetProperty("waitingForDebugger", out var w) && w.ValueKind == JsonValueKind.True;
                if (info.GetProperty("type").GetString() == "iframe")
                {
                    frameSessions[info.GetProperty("targetId").GetString()!] = child;
                    _ = SetUpFrame(child, waiting);
                }
                else _ = LetGo(session, child, waiting);
                break;
            }
            case "Target.detachedFromTarget":
            {
                var child = p.GetProperty("sessionId").GetString()!;
                foreach (var k in frameSessions.Where(x => x.Value == child).Select(x => x.Key).ToList())
                    frameSessions.TryRemove(k, out _);
                foreach (var k in contexts.Keys.Where(k => k.Session == child).ToList()) contexts.TryRemove(k, out _);
                break;
            }
        }
    }

    // A new out-of-process iframe: the same set-up as the page (domains, the closed-shadow record, its own iframes),
    // then it runs.
    async Task SetUpFrame(string session, bool waiting)
    {
        try
        {
            foreach (var m in new[] { "Runtime.enable", "Page.enable", "Network.enable" })
                await Cdp.SendTo(session, m, null, 5_000, quiet: true);
            await Cdp.SendTo(session, "Page.addScriptToEvaluateOnNewDocument", new { source = QaE2e.ClosedShadowHook },
                5_000, quiet: true);
            if (recording) await InstallRecorder(session, !waiting);
            await Cdp.SendTo(session, "Target.setAutoAttach", AutoAttach(), 5_000, quiet: true);
        }
        catch (CdpException) { }   // the frame went away meanwhile
        finally
        {
            if (waiting) await Cdp.TrySend("Runtime.runIfWaitingForDebugger", null, 5_000, session, quiet: true);
        }
    }

    async Task LetGo(string? parent, string child, bool waiting)
    {
        try
        {
            if (waiting) await Cdp.SendTo(child, "Runtime.runIfWaitingForDebugger", null, 5_000, quiet: true);
            await Cdp.SendTo(parent, "Target.detachFromTarget", new { sessionId = child }, 5_000, quiet: true);
        }
        catch (CdpException) { /* the frame is already gone: nothing left to let go */ }
    }

    static JsonObject Evaluate(Where w, string expression, bool byValue = true)
    {
        var p = new JsonObject { ["expression"] = expression, ["returnByValue"] = byValue, ["awaitPromise"] = byValue };
        if (w.Context is { } c) p["contextId"] = c;
        return p;
    }

    async Task<JsonElement> EvalIn(Where w, string expression, int timeoutMs = 10_000)
    {
        if (w.IsTop) return await Eval(expression, timeoutMs);
        var r = await Cdp.SendTo(w.Session, "Runtime.evaluate", Evaluate(w, expression), timeoutMs);
        if (r.TryGetProperty("exceptionDetails", out var ex))
            throw new QaFailure("Page script failed in an iframe: "
                + (ex.TryGetProperty("exception", out var e) && e.TryGetProperty("description", out var d)
                    ? First(d.GetString()) : ex.GetProperty("text").GetString()));
        return r.GetProperty("result").TryGetProperty("value", out var v) ? v : default;
    }

    // A call on the page library in a frame, sent into that frame first when it is not there yet.
    async Task<JsonElement> E2eIn(Where w, string call)
    {
        if (w.IsTop) return await E2e(call);
        var expression = $"(window.__omlE2e ? ({call}) : {JsonSerializer.Serialize(QaE2e.Missing)})";
        var r = await EvalIn(w, expression);
        if (r.ValueKind != JsonValueKind.String || r.GetString() != QaE2e.Missing) return r;
        await EvalIn(w, QaE2e.Install);
        return await EvalIn(w, expression);
    }

    // The frame that the element window.__omlqaFrames[fi] of `parent` holds: null when it has no document oml can reach
    // yet (it is loading, changing, or its process is still starting).
    async Task<Where?> FrameWhere(Where parent, int fi) => (await FrameOf(parent, fi))?.Where;

    // The same, with the frame's key in `contexts` (its session, "" for the page's own, and its frame id).
    async Task<(Where Where, (string Session, string Frame) Key)?> FrameOf(Where parent, int fi)
    {
        var r = await Cdp.SendTo(parent.Session, "Runtime.evaluate",
            Evaluate(parent, $"(window.__omlqaFrames || [])[{fi}]", byValue: false));
        if (!r.GetProperty("result").TryGetProperty("objectId", out var oid)) return null;
        var objectId = oid.GetString();
        string? frame;
        try
        {
            var node = await Cdp.SendTo(parent.Session, "DOM.describeNode", new { objectId });
            frame = node.GetProperty("node").TryGetProperty("frameId", out var f) ? f.GetString() : null;
        }
        finally { await Cdp.TrySend("Runtime.releaseObject", new { objectId }, 2_000, parent.Session, quiet: true); }
        if (frame is null) return null;
        if (frameSessions.TryGetValue(frame, out var session)) return (new Where(session, null), (session, frame));
        return contexts.TryGetValue((parent.Session ?? "", frame), out var c)
            ? (new Where(parent.Session, c.Id), (parent.Session ?? "", frame)) : null;
    }

    static string N(double v) => v.ToString("R", CultureInfo.InvariantCulture);
    static string Src(JsonArray steps, int at) => steps[at - 1]?["src"]?.GetValue<string>() ?? "frame";

    static JsonElement Element(JsonNode node) => JsonElement.Parse(node.ToJsonString());

    static JsonElement Failed(string counts, string error) =>
        Element(new JsonObject { ["found"] = 0, ["how"] = "e2e", ["counts"] = counts, ["error"] = error });

    static string Counts(JsonElement r) => r.TryGetProperty("counts", out var c) && c.ValueKind == JsonValueKind.String
        ? c.GetString()! : "";
    static string Join(string a, string b) => a.Length == 0 ? b : b.Length == 0 ? a : a + ", then " + b;

    // A locate of the new kind: in the page, then (on a hand-off) frame by frame. The answer is the page's own form,
    // its point in the page's viewport.
    async Task<JsonElement> LocateNew(JsonArray steps, bool field, string attr)
    {
        var frames = steps.OfType<JsonObject>().Where(s => s["k"]?.GetValue<string>() == "frame")
            .Select(s => "frame:" + s["v"]!.GetValue<string>()).ToList();
        LastFrames = frames.Count > 0 ? string.Join(" >> ", frames) : null;
        var call = QaE2e.Call(steps, field, attr);
        var at = await Eval(call);
        if (at.ValueKind == JsonValueKind.String && at.GetString() == QaE2e.Missing)
        {
            await Eval(QaE2e.Install);
            at = await Eval(call);
        }
        if (at.ValueKind != JsonValueKind.Object || !at.TryGetProperty("handoff", out var h))
        {
            (last, lastChain) = (Where.Top, []);
            return at;
        }
        var chain = new List<(Where Parent, int Fi)>();
        var where = Where.Top;
        var counts = Counts(at);
        var json = steps.ToJsonString();
        while (true)
        {
            var (fi, from, hidden) =
                (h.GetProperty("fi").GetInt32(), h.GetProperty("at").GetInt32(), h.GetProperty("hidden").GetBoolean());
            var src = Src(steps, from);
            Where? inner;
            JsonElement r;
            try
            {
                inner = await FrameWhere(where, fi);
                if (inner is not { } frame)
                    return Failed(counts,
                        $"{src} is an iframe of another origin, and oml cannot reach its page (it is loading or changing, or it failed to load)");
                chain.Add((where, fi));
                where = frame;
                r = await E2eIn(frame,
                    $"(window.__omlqaStill = {(still ? "true" : "false")}, window.__omlE2e.locate({json}, {(field ? "true" : "false")}, {JsonSerializer.Serialize(attr)}, {{ \"from\": {from}, \"hidden\": {(hidden ? "true" : "false")} }}))");
            }
            catch (CdpException e) when (e is not CdpTimeout)
            {
                return Failed(counts, $"{src}: the iframe changed while oml read it (it navigated or left the page)");
            }
            counts = Join(counts, Counts(r));
            if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("handoff", out h)) continue;
            (last, lastChain) = (where, chain);
            var o = JsonNode.Parse(r.GetRawText())!.AsObject();
            o["counts"] = counts;
            if (o["x"] is null || o["y"] is null) return Element(o);
            double lx = o["x"]!.GetValue<double>(), ly = o["y"]!.GetValue<double>();
            // Up through every frame to the page. A scroll that the locate started in a frame reaches parents in other
            // processes a moment later: unless the page is held still, or every frame shares the page's process (where
            // a scroll reaches the parents at once), the point is mapped again after a frame until two readings agree.
            var apart = chain.Any(c => c.Parent.Session is not null) || where.Session is not null;
            (double X, double Y, JsonNode? Covered)? point;
            try
            {
                point = await MapToPage(chain, o, lx, ly);
                for (var i = 0; i < 4 && !still && apart && point is { } before; i++)
                {
                    await Eval("new Promise(r => requestAnimationFrame(() => setTimeout(() => r(true), 0)))");
                    point = await MapToPage(chain, o, lx, ly);
                    if (point is { } now && now.X == before.X && now.Y == before.Y) break;
                }
            }
            catch (CdpException e) when (e is not CdpTimeout)
            {
                return Failed(counts, $"{src}: the iframe changed while oml read it (it navigated or left the page)");
            }
            if (point is not { } p) return Failed(counts, "the iframe left the page while oml read it");
            o["x"] = p.X;
            o["y"] = p.Y;
            if (p.Covered is not null) o["covered"] = p.Covered;
            else o.Remove("covered");
            // Where it was found and its point there: a drag inside one frame fires its drag events in that frame.
            o["_in"] = where.Key;
            o["_lx"] = lx;
            o["_ly"] = ly;
            return Element(o);
        }
    }

    async Task<(double X, double Y, JsonNode? Covered)?> MapToPage(List<(Where Parent, int Fi)> chain, JsonObject o,
        double lx, double ly)
    {
        var (x, y) = (lx, ly);
        var covered = o["covered"]?.DeepClone();
        for (var k = chain.Count - 1; k >= 0; k--)
        {
            var m = await E2eIn(chain[k].Parent, $"window.__omlE2e.frameAt({chain[k].Fi}, {N(x)}, {N(y)})");
            if (m.TryGetProperty("gone", out _)) return null;
            (x, y) = (m.GetProperty("x").GetDouble(), m.GetProperty("y").GetDouble());
            if (covered is null && m.TryGetProperty("covered", out var c)) covered = JsonNode.Parse(c.GetRawText());
        }
        return (x, y, covered);
    }

    // The helpers that read or change the element the last locate found run in the frame it was found in.
    static readonly HashSet<string> OfLast =
        ["lookLast", "focusLast", "focusHeld", "secureOfLast", "stateOfLast", "fileInputOfLast", "valueOfLast",
            "textOfLast", "selectLast", "tableOfLast", "pathOf"];

    // Whether every frame between the page and the last element holds the focus of its parent (focusHeld checks the
    // frame's own document and the same-origin frames above it; a parent of another origin is asked here).
    async Task<bool> ChainFocused()
    {
        foreach (var (parent, fi) in lastChain)
            if ((await E2eIn(parent, $"window.__omlE2e.frameFocused({fi})")).ValueKind != JsonValueKind.True)
                return false;
        return true;
    }

    // expect screenshot's regions (locate.js regions), with the boxes of a target or mask inside an iframe of another
    // origin read in that frame and moved to the page's viewport. A target inside an out-of-process iframe is painted
    // only inside the window (Chrome draws no such frame beyond it): one that lies outside is brought into view first,
    // by scrolling its outermost frame into view, and read again.
    public async Task<JsonElement> Regions(JsonObject? target, IReadOnlyList<JsonObject> masks, bool scrolled = false)
    {
        var g = await E2e(
            $"window.__omlE2e.regions({target?.ToJsonString() ?? "null"}, {new JsonArray([.. masks.Select(m => (JsonNode)m.DeepClone())]).ToJsonString()})");
        if (!g.GetRawText().Contains("\"handoff\"", StringComparison.Ordinal)) return g;
        var o = JsonNode.Parse(g.GetRawText())!.AsObject();
        if (target is not null && o["target"] is JsonObject t && t["handoff"] is not null)
        {
            var outer = t["handoff"]!["fi"]!.GetValue<int>();
            var (read, apart) = await BoxesAcross(target, t);
            o["target"] = read;
            double width = o["width"]!.GetValue<double>(), height = o["height"]!.GetValue<double>();
            if (apart && !scrolled && read["boxes"] is JsonArray { Count: > 0 } bs && bs[0] is JsonObject b
                && (b["x"]!.GetValue<double>() < 0 || b["y"]!.GetValue<double>() < 0 || b["x"]!.GetValue<double>()
                    + b["w"]!.GetValue<double>() > width || b["y"]!.GetValue<double>()
                    + b["h"]!.GetValue<double>() > height))
            {
                await Eval(
                    $"(() => {{ const f = (window.__omlqaFrames || [])[{outer}]; if (f) f.scrollIntoView({{ block: 'nearest', inline: 'nearest' }}); return true; }})()");
                await Eval("new Promise(r => requestAnimationFrame(() => requestAnimationFrame(() => r(true))))");
                return await Regions(target, masks, scrolled: true);
            }
        }
        if (o["masks"] is JsonArray all)
            for (var i = 0; i < all.Count && i < masks.Count; i++)
                if (all[i] is JsonObject m && m["handoff"] is not null) all[i] = (await BoxesAcross(masks[i], m)).Node;
        return Element(o);
    }

    // The boxes of a locator that hands off into iframes of another origin, in the page's viewport; Apart: one of those
    // frames is out of process.
    async Task<(JsonNode Node, bool Apart)> BoxesAcross(JsonObject spec, JsonObject r)
    {
        var chain = new List<(Where Parent, int Fi)>();
        var where = Where.Top;
        var apart = false;
        var none = (new JsonObject { ["found"] = 0, ["boxes"] = new JsonArray() }, false);
        try
        {
            while (r["handoff"] is JsonObject h)
            {
                var fi = h["fi"]!.GetValue<int>();
                if (await FrameWhere(where, fi) is not { } inner) return none;
                chain.Add((where, fi));
                where = inner;
                apart |= inner.Context is null;
                var read = await E2eIn(inner,
                    $"(window.__omlqaFrames = [], window.__omlE2e.boxes({spec.ToJsonString()}, {{ \"from\": {h["at"]!.GetValue<int>()}, \"hidden\": {(h["hidden"]!.GetValue<bool>() ? "true" : "false")} }}))");
                r = JsonNode.Parse(read.GetRawText())!.AsObject();
            }
            if (r["boxes"] is not JsonArray boxes) return (r, apart);
            for (var k = chain.Count - 1; k >= 0; k--)
            {
                var m = await E2eIn(chain[k].Parent, $"window.__omlE2e.frameAt({chain[k].Fi}, null, null)");
                if (m.TryGetProperty("gone", out _)) return none;
                var (dx, dy) = (m.GetProperty("dx").GetDouble(), m.GetProperty("dy").GetDouble());
                foreach (var b in boxes.OfType<JsonObject>())
                {
                    b["x"] = b["x"]!.GetValue<double>() + dx;
                    b["y"] = b["y"]!.GetValue<double>() + dy;
                }
            }
            return (r, apart);
        }
        catch (CdpException e) when (e is not CdpTimeout) { return none; }
    }

    // The cache's end anchors (locate.js anchors) of the page and of every iframe in it, those of another origin read
    // in their own document (at most four frames deep and 400 anchors, as there).
    public async Task<JsonElement> Anchors(string attr)
    {
        var a = await E2e($"window.__omlE2e.anchors({JsonSerializer.Serialize(attr)})");
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty("cross", out _)) return a;
        var o = JsonNode.Parse(a.GetRawText())!.AsObject();
        var list = (JsonArray)o["anchors"]!;
        var queue = new Queue<(Where Parent, JsonArray Cross)>();
        queue.Enqueue((Where.Top, (JsonArray)o["cross"]!));
        o.Remove("cross");
        while (queue.TryDequeue(out var next))
            foreach (var c in next.Cross.OfType<JsonObject>())
            {
                if (list.Count >= 400) return Element(o);
                try
                {
                    if (await FrameWhere(next.Parent, c["fi"]!.GetValue<int>()) is not { } inner) continue;
                    var r = await E2eIn(inner,
                        $"window.__omlE2e.anchors({JsonSerializer.Serialize(attr)}, {JsonSerializer.Serialize(c["path"]!.GetValue<string>())})");
                    foreach (var x in r.GetProperty("anchors").EnumerateArray()) if (list.Count < 400)
                        list.Add(JsonNode.Parse(x.GetRawText()));
                    if (r.TryGetProperty("cross", out var more))
                        queue.Enqueue((inner, (JsonArray)JsonNode.Parse(more.GetRawText())!));
                }
                catch (CdpException e) when (e is not CdpTimeout) { } // the frame changed: its anchors are read on the
                // next snapshot
            }
        return Element(o);
    }

    // `oml browser page`: what each iframe shows (the page helper's summary in the frame's own document), with the
    // frame locator that reaches it, or why it was not read. Empty when the page has no iframe.
    public async Task<JsonArray> FrameSummaries()
    {
        var output = new JsonArray();
        // A page with no frame (every frame has a main world) costs nothing: the page library is not sent for this.
        if (mainFrame is not null && contexts.Keys.All(k => k.Session.Length == 0 && k.Frame == mainFrame))
            return output;
        var queue = new Queue<(Where Parent, JsonElement List)>();
        queue.Enqueue((Where.Top, await E2e("window.__omlE2e.frames()")));
        while (queue.TryDequeue(out var next))
            foreach (var f in next.List.EnumerateArray())
            {
                var row = new JsonObject
                {
                    ["frame"] = f.GetProperty("frame").GetString(),
                    ["otherOrigin"] = f.GetProperty("cross").GetBoolean() ? true : null
                };
                output.Add(row);
                try
                {
                    if (await FrameWhere(next.Parent, f.GetProperty("fi").GetInt32()) is not { } inner)
                    {
                        row["error"] = "not read: the frame has no page yet (it is loading, or it was blocked)";
                        continue;
                    }
                    row["url"] = (await EvalIn(inner, "location.href")).GetString();
                    foreach (var (k,
                        v) in JsonNode.Parse((await EvalIn(inner, QaScript.Call("summary"))).GetRawText())!.AsObject()
                        .ToList()) row[k] = v?.DeepClone();
                    if (f.GetProperty("cross").GetBoolean())
                        queue.Enqueue(
                            (inner, await E2eIn(inner,
                                $"window.__omlE2e.frames({JsonSerializer.Serialize(f.GetProperty("frame").GetString())})")));
                }
                catch (Exception e) when (e is CdpException or QaFailure) { row["error"] = "not read: " + e.Message; }
            }
        return output;
    }

    // The frames of another origin than the page's (their main worlds): the caret and animations of a screenshot are
    // handled there too (the page's own script reaches only same-origin frames).
    List<Where> OtherOrigins()
    {
        var top = mainFrame is not null && contexts.TryGetValue(("", mainFrame), out var t) ? t.Origin : null;
        var list = new List<Where>();
        foreach (var (key, value) in contexts)
        {
            if (key.Session == "" && key.Frame == mainFrame) continue;
            if (value.Origin == top) continue;
            list.Add(new Where(key.Session.Length == 0 ? null : key.Session, value.Id));
        }
        return list;
    }

    // The visible share of the last element through the frames of another origin above it (locate.js facts maps it only
    // through same-origin ones): its box and clip move by each frame's offset and are clipped to the frame's shown
    // part.
    async Task<JsonElement> MapFacts(JsonElement f)
    {
        if (lastChain.Count == 0 || f.ValueKind != JsonValueKind.Object || !f.TryGetProperty("rect", out var rect))
            return f;
        double l = rect.GetProperty("l").GetDouble(), t = rect.GetProperty("t").GetDouble(),
            r = rect.GetProperty("r").GetDouble(), b = rect.GetProperty("b").GetDouble();
        var clip = f.GetProperty("clip");
        double cl = clip.GetProperty("l").GetDouble(), ct = clip.GetProperty("t").GetDouble(),
            cr = clip.GetProperty("r").GetDouble(), cb = clip.GetProperty("b").GetDouble();
        for (var k = lastChain.Count - 1; k >= 0; k--)
        {
            var m = await E2eIn(lastChain[k].Parent, $"window.__omlE2e.frameAt({lastChain[k].Fi}, null, null)");
            if (m.TryGetProperty("gone", out _)) return f;
            var (dx, dy) = (m.GetProperty("dx").GetDouble(), m.GetProperty("dy").GetDouble());
            var fc = m.GetProperty("clip");
            (l, r, t, b) = (l + dx, r + dx, t + dy, b + dy);
            cl = Math.Max(cl + dx, fc.GetProperty("l").GetDouble());
            cr = Math.Min(cr + dx, fc.GetProperty("r").GetDouble());
            ct = Math.Max(ct + dy, fc.GetProperty("t").GetDouble());
            cb = Math.Min(cb + dy, fc.GetProperty("b").GetDouble());
        }
        var area = Math.Max(0, r - l) * Math.Max(0, b - t);
        var seen = Math.Max(0, Math.Min(r, cr) - Math.Max(l, cl)) * Math.Max(0, Math.Min(b, cb) - Math.Max(t, ct));
        var o = JsonNode.Parse(f.GetRawText())!.AsObject();
        o["viewport"] = area > 0 ? new JsonObject { ["share"] = seen / area, ["any"] = seen > 0 }
            : new JsonObject { ["share"] = 0, ["any"] = false };
        return Element(o);
    }

    static Where Parse(string key)
    {
        var bar = key.IndexOf('|');
        var s = key[..bar];
        var c = key[(bar + 1)..];
        return new Where(s.Length == 0 ? null : s, c.Length == 0 ? null : int.Parse(c, CultureInfo.InvariantCulture));
    }
}
