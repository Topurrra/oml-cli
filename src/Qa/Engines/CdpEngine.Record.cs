using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Qa.Engines;

// `oml browser record`: a pointerdown listener in every document (also after navigations) asks the page helper what was
// clicked, before the click acts, and sends it to oml through a DevTools binding. The listener is also in every iframe:
// in the page's own process (same origin, or another origin of the same site) the page's script-on-new-document and
// binding reach it; an iframe of another site (its own process, a child session, see CdpEngine.Frames.cs) gets its own
// binding and script as it attaches. A click inside an iframe is named by its frame path (the same locators as `oml
// browser do`: "frame:#pay >> role:button[name=\"Pay\"]") computed here, since an iframe of another origin cannot read
// its parent, and the page's fields are read in every frame with the frame path in their key, so text typed there
// becomes fill and select steps like the page's own. A page with no iframe takes none of this.
sealed partial class CdpEngine
{
    const string RecordBinding = "__omlqaRecord";
    readonly System.Collections.Concurrent.BlockingCollection<string> recorded = [];
    bool recording;

    static readonly string RecordListener = $$"""
        (() => {
          const h = window.__omlqa || (window.__omlqa = {{QaScript.Helper}});
          if (window.__omlqaRecording) return;
          window.__omlqaRecording = true;
          const inFrame = window.top !== window;
          document.addEventListener('pointerdown', ev => { const s = inFrame ? h.recordFrame(ev.target) : h.recordAt(ev.target); if (s) window.{{RecordBinding}}(JSON.stringify(s)); }, true);
        })()
        """;

    public async Task<JsonElement?> NextClick(CancellationToken cancel)
    {
        if (!recording)
        {
            await Cdp.Send("Runtime.addBinding", new { name = RecordBinding });
            await Cdp.Send("Page.addScriptToEvaluateOnNewDocument", new { source = RecordListener });
            await Eval(RecordListener);
            recording = true; // The frames that are already there: a binding and script for each process of its own,
            // the listener in every document.
            foreach (var session in frameSessions.Values.ToList())
                try { await InstallRecorder(session, false); }
                catch (CdpException) { /* that frame closed: the recorder reads the others */ }
            foreach (var (key, context) in contexts.ToList())
            {
                if (key.Session.Length == 0 && key.Frame == mainFrame) continue;
                try
                {
                    await EvalIn(new Where(key.Session.Length == 0 ? null : key.Session, context.Id), RecordListener,
                        3_000);
                }
                catch (Exception e) when (e is CdpException or QaFailure)
                {
                    /* that document went away: the next one is set up when it appears */
                }
            }
            try { await FramePaths(); }
            catch (Exception e) when (e is CdpException or QaFailure) { /* paths are read again at the next look */ }
        }
        try
        {
            while (!cancel.IsCancellationRequested && Alive)
                if (recorded.TryTake(out var payload, 150, cancel)) return JsonElement.Parse(payload);
        }
        catch (OperationCanceledException) { } // the caller stopped waiting: no click, as when the token is seen
        // between polls
        return null;
    }

    // The listener for a document of an iframe's own process: its binding, the script for its new documents, and (when
    // its document is already there) the listener in it.
    async Task InstallRecorder(string session, bool now)
    {
        await Cdp.SendTo(session, "Runtime.addBinding", new { name = RecordBinding }, 5_000, quiet: true);
        await Cdp.SendTo(session, "Page.addScriptToEvaluateOnNewDocument", new { source = RecordListener }, 5_000,
            quiet: true);
        if (now) await Cdp.SendTo(session, "Runtime.evaluate", new { expression = RecordListener }, 5_000, quiet: true);
    }

    bool HasFrames => mainFrame is not null && contexts.Keys.Any(k => k.Session.Length != 0 || k.Frame != mainFrame);

    Task pending = Task.CompletedTask;
    readonly object pendingGate = new();

    // A click or press seen by a listener, in the page (session null) or in an iframe's process. A page with no iframe
    // passes it on as it is; with iframes it is completed first (in order, one at a time): the frame path of a click
    // inside one, and the fields of every frame.
    void OnRecorded(string? session, JsonElement p)
    {
        var payload = p.GetProperty("payload").GetString()!;
        if (!HasFrames) { recorded.Add(payload); return; }
        var context = p.TryGetProperty("executionContextId", out var c) ? c.GetInt32() : 0;
        lock (pendingGate)
            pending = pending.ContinueWith(_ => Complete(session ?? "", context, payload), TaskScheduler.Default)
            .Unwrap();
    }

    async Task Complete(string session, int context, string payload)
    {
        JsonObject? s = null;
        try
        {
            s = JsonNode.Parse(payload)!.AsObject();
            var inputs = new JsonArray();
            var key = contexts.Where(x => x.Key.Session == session && x.Value.Id == context)
                .Select(x => ((string, string)?)x.Key).FirstOrDefault();
            if (key is { } k && !(k.Item1.Length == 0 && k.Item2 == mainFrame))
            {
                var paths = await FramePaths();
                if (!paths.TryGetValue((k.Item1, k.Item2), out var path))
                    throw new QaFailure("the frame is not one oml can reach");
                var locator = path + " >> "
                    + (await InFrameLocator(new Where(session.Length == 0 ? null : session, context))
                        ?? throw new QaFailure(
                            "nothing names it in its frame by a role, label, placeholder, test id, text or id"));
                s["locator"] = locator;
                if (s["field"]?.GetValue<bool>() == true) s["target"] = $"{path}|{s["i"]}";
                else s["target"] = locator;
                // The page's own fields, which the click inside the frame did not send.
                foreach (var i in (await Eval(QaScript.Call("summary"))).GetProperty("inputs").EnumerateArray())
                    inputs.Add(JsonNode.Parse(i.GetRawText()));
            }
            else if (s["inputs"] is JsonArray own) foreach (var i in own) inputs.Add(i?.DeepClone());
            foreach (var i in await FrameInputs()) inputs.Add(i?.DeepClone());
            s["inputs"] = inputs;
            recorded.Add(s.ToJsonString());
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A click that cannot be named still reaches the recorder, which says so in its notes.
            if (s is not null)
            {
                s["unnamed"] = e.Message;
                s["target"] = "frame";
                s["inputs"] = new JsonArray();
                s["field"] = false;
                recorded.Add(s.ToJsonString());
            }
        }
    }

    // The fields of every iframe as the recorder reads the page's own: each with a key of the frame path and its place
    // in that frame.
    public async Task<JsonArray> FrameInputs()
    {
        var list = new JsonArray();
        if (!HasFrames) return list;
        foreach (var (key, path) in await FramePaths())
        {
            if (!contexts.TryGetValue(key, out var context)) continue;
            try
            {
                var fields =
                    await EvalIn(new Where(key.Session.Length == 0 ? null : key.Session, context.Id),
                        QaScript.Call("frameInputs"), 3_000);
                foreach (var f in fields.EnumerateArray())
                {
                    var o = JsonNode.Parse(f.GetRawText())!.AsObject();
                    o["target"] = $"{path}|{o["i"]}";
                    o.Remove("i");
                    list.Add(o);
                }
            }
            catch (Exception e) when (e is CdpException or QaFailure) { } // the frame changed meanwhile: its fields are
            // read at the next look
        }
        return list;
    }

    bool framesChanged = true;
    Dictionary<(string Session, string Frame), string> framePaths = [];
    readonly SemaphoreSlim pathsGate = new(1, 1);

    // Every iframe of the page by its key in `contexts`, with its frame locator ("frame:#pay >> frame:[name=x]", what
    // `oml browser page` lists), read again after any change of frames or documents.
    async Task<Dictionary<(string Session, string Frame), string>> FramePaths()
    {
        await pathsGate.WaitAsync();
        try
        {
            if (!framesChanged) return framePaths;
            framesChanged = false;
            var map = new Dictionary<(string Session, string Frame), string>();
            try
            {
                if (HasFrames)
                {
                    var queue = new Queue<(Where Parent, JsonElement List)>();
                    queue.Enqueue((Where.Top, await E2e("window.__omlE2e.frames()")));
                    while (queue.TryDequeue(out var next))
                        foreach (var f in next.List.EnumerateArray())
                        {
                            try
                            {
                                if (await FrameOf(next.Parent, f.GetProperty("fi").GetInt32()) is not { } inner)
                                {
                                    framesChanged = true;
                                    continue;
                                } // not there yet: tried again at the next look
                                var path = f.GetProperty("frame").GetString()!;
                                map[inner.Key] = path;
                                if (f.GetProperty("cross").GetBoolean())
                                    queue.Enqueue(
                                        (inner.Where,
                                            await E2eIn(inner.Where,
                                                $"window.__omlE2e.frames({JsonSerializer.Serialize(path)})")));
                            }
                            catch (Exception e) when (e is CdpException or QaFailure) { framesChanged = true; }
                        }
                }
            }
            catch (Exception e) when (e is CdpException or QaFailure) { framesChanged = true; }
            return framePaths = map;
        }
        finally { pathsGate.Release(); }
    }

    // What names the element last pressed (window.__omlqaClicked, set by the listener) in its own frame: the first of
    // test id, role and name, label, placeholder, shown text, id that finds that element and no other.
    async Task<string?> InFrameLocator(Where frame)
    {
        var d = await E2eIn(frame, "window.__omlE2e.descriptor(window.__omlqaClicked, 'data-testid')");
        if (d.ValueKind != JsonValueKind.Object) return null;
        string? Text(string k) => d.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 } t ? t : null;
        static string Q(string t) => "\"" + t.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        var tries = new List<string>();
        if (Text("testId") is { } testId) tries.Add("testid:" + Q(testId));
        if (Text("role") is { } role && Text("name") is { } name) tries.Add($"role:{role}[name={Q(name)}]");
        if (Text("label") is { } label) tries.Add("label:" + Q(label));
        if (Text("placeholder") is { } placeholder) tries.Add("placeholder:" + Q(placeholder));
        if (Text("text") is { } text) tries.Add("shown:" + Q(text));
        if ((await EvalIn(frame, "window.__omlqaClicked.id || ''")) is { ValueKind: JsonValueKind.String } id
            && id.GetString() is { Length: > 0 } elementId) tries.Add($"css:[id={Q(elementId)}]");
        foreach (var t in tries)
        {
            JsonArray steps;
            try { steps = QaLocator.Compile(t).Steps; } catch (QaUsage) { continue; }
            var found = await E2eIn(frame,
                $"(window.__omlqaStill = true, (() => {{ try {{ const r = window.__omlE2e.locate({steps.ToJsonString()}, false, 'data-testid'); return r.found === 1 && !r.ambiguous && window.__omlqaLast === window.__omlqaClicked; }} finally {{ window.__omlqaStill = false; }} }})())");
            if (found.ValueKind == JsonValueKind.True) return t;
        }
        return null;
    }
}
