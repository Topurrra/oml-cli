using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Qa.Engines;

// A Chrome DevTools Protocol client for one page target: one WebSocket, commands matched to replies by id, events
// handed to the listeners on the reader thread. No library: the protocol is JSON over a WebSocket.
sealed class Cdp : IDisposable
{
    readonly ClientWebSocket socket = new();
    readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pending = new();
    readonly CancellationTokenSource stop = new();
    readonly SemaphoreSlim sendLock = new(1, 1);
    int nextId;
    Task? reader;

    // Called on the reader thread with the event's method and params. Listeners must be quick and thread-safe.
    public event Action<string, JsonElement>? Event;

    // Set when the socket closed or failed: every later Send fails with it.
    public string? Closed { get; private set; }

    public static async Task<Cdp> Connect(Uri url, int timeoutMs)
    {
        var cdp = new Cdp();
        cdp.socket.Options.KeepAliveInterval = TimeSpan.Zero;
        using var limit = new CancellationTokenSource(timeoutMs);
        await cdp.socket.ConnectAsync(url, limit.Token);
        cdp.reader = Task.Run(cdp.ReadLoop);
        return cdp;
    }

    // Called on the reader thread for an event of an attached child target (an iframe of another site, see CdpEngine's
    // frames): the child's session id, the method and the params. Event gets only the page's own events, as before.
    public event Action<string, string, JsonElement>? SessionEvent;

    public Task<JsonElement> Send(string method, object? parameters = null, int timeoutMs = 15_000) =>
        SendTo(null, method, parameters, timeoutMs);

    // For cleanup after a step: false when the browser is already gone or does not answer, so the caller carries on.
    public async Task<bool> TrySend(string method, object? parameters = null, int timeoutMs = 15_000,
        string? session = null,
        bool quiet = false)
    {
        try
        {
            await SendTo(session, method, parameters, timeoutMs, quiet);
            return true;
        }
        catch (CdpException) { return false; }
    }

    // A command to the page (session null) or to an attached child target by its session id (flat sessions on this one
    // socket). quiet: work of oml's own in the background (setting up a frame that attached): neither Limit nor
    // TimedOut apply, so it never cuts or stops the step that runs meanwhile.
    public async Task<JsonElement> SendTo(string? session, string method, object? parameters = null,
        int timeoutMs = 15_000, bool quiet = false)
    {
        if (Closed is { } why) throw new CdpException($"{method}: the browser connection is closed ({why}).");
        var id = Interlocked.Increment(ref nextId);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = reply;
        var message = new JsonObject { ["id"] = id, ["method"] = method };
        if (session is not null) message["sessionId"] = session;
        if (parameters is not null) message["params"] = parameters as JsonNode
            ?? JsonSerializer.SerializeToNode(parameters);
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        await sendLock.WaitAsync();
        try { await socket.SendAsync(bytes, WebSocketMessageType.Text, true, stop.Token); }
        finally { sendLock.Release(); }
        var wait = Limit > 0 && !quiet ? Math.Min(timeoutMs, Limit) : timeoutMs;
        using var delay = new CancellationTokenSource();
        var done = await Task.WhenAny(reply.Task, Task.Delay(wait, delay.Token));
        delay.Cancel();
        pending.TryRemove(id, out _);
        if (done != reply.Task)
        {
            if (!quiet) TimedOut = true;
            throw new CdpTimeout($"{method}: no answer from the browser in {wait} ms.", wait);
        }
        return await reply.Task;
    }

    // How long one Send may wait at most, in ms (0: its own limit): the runner keeps it to what is left of a step's
    // timeout.
    public volatile int Limit;
    // Set when a Send got no answer in time; the engine sends no more input until the next step (BeginStep).
    public volatile bool TimedOut;

    async Task ReadLoop()
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var part = await socket.ReceiveAsync(buffer, stop.Token);
                if (part.MessageType == WebSocketMessageType.Close) { Fail("the browser closed it"); return; }
                message.Write(buffer, 0, part.Count);
                if (!part.EndOfMessage) continue;
                Dispatch(message.GetBuffer().AsSpan(0, (int)message.Length));
                message.SetLength(0);
            }
        }
        catch (OperationCanceledException) { Fail("stopped"); }
        catch (Exception e) when (e is WebSocketException or IOException) { Fail(e.Message); }
    }

    void Dispatch(ReadOnlySpan<byte> json)
    {
        using var doc = JsonDocument.Parse(json.ToArray());
        var root = doc.RootElement;
        if (root.TryGetProperty("id", out var id))
        {
            if (!pending.TryGetValue(id.GetInt32(), out var reply)) return;
            if (root.TryGetProperty("error", out var error))
                reply.TrySetException(
                    new CdpException(error.TryGetProperty("message", out var m) ? m.GetString() ?? "error"
                        : error.ToString()));
            else
                reply.TrySetResult(root.TryGetProperty("result", out var result) ? result.Clone() : default);
            return;
        }
        if (root.TryGetProperty("method", out var method))
        {
            var p = root.TryGetProperty("params", out var ps) ? ps.Clone() : default;
            if (root.TryGetProperty("sessionId", out var s) && s.GetString() is { Length: > 0 } session)
                SessionEvent?.Invoke(session, method.GetString()!, p);
            else Event?.Invoke(method.GetString()!, p);
        }
    }

    void Fail(string why)
    {
        Closed ??= why;
        foreach (var reply in pending.Values)
            reply.TrySetException(new CdpException("The browser connection closed: " + why));
    }

    public void Dispose()
    {
        stop.Cancel();
        try { reader?.Wait(1_000); }
        catch (AggregateException) { /* the reader failed with the socket: Fail() already told every waiter */ }
        socket.Dispose();
        stop.Dispose();
    }
}

class CdpException(string message) : Exception(message);

// The browser did not answer a call in time: the page hangs (a script that never ends, a dialog that waits for a
// click).
sealed class CdpTimeout(string message, int waitedMs) : CdpException(message)
{
    public int WaitedMs { get; } = waitedMs;
}
