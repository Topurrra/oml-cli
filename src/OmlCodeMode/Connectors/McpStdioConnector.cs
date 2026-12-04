using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Policy;

namespace OmlCodeMode.Connectors;

/// <summary>
/// Persistent JSON-RPC 2.0 MCP stdio client connector supporting concurrent in-flight multiplexing,
/// continuous stderr draining (preventing pipe buffer stalls), env passthrough, and tools/list paging.
/// </summary>
public sealed class McpStdioConnector : IConnector, IDisposable
{
    private const int MaxListPages = 50;
    private const int MaxStderrTailLines = 64;

    private readonly Process _proc;
    private readonly StreamWriter _stdin;
    private readonly StreamReader _stdout;
    private readonly StreamReader _stderr;
    private readonly bool _throwOnIsError;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<string>> _pending = new();
    private readonly Queue<string> _stderrTail = new(MaxStderrTailLines);
    private readonly Lock _stderrLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _readerTask;
    private readonly Task _stderrTask;

    private int _nextId;
    private ToolDescriptor[] _tools = [];
    private bool _disposed;

    public string Namespace { get; }

    private McpStdioConnector(
        string ns,
        Process proc,
        StreamWriter stdin,
        StreamReader stdout,
        StreamReader stderr,
        bool throwOnIsError)
    {
        Namespace = ns;
        _proc = proc;
        _stdin = stdin;
        _stdout = stdout;
        _stderr = stderr;
        _throwOnIsError = throwOnIsError;

        _readerTask = Task.Run(ReadStdoutLoopAsync);
        _stderrTask = Task.Run(DrainStderrLoopAsync);
    }

    public static readonly string[] DefaultSafeInheritEnv =
    [
        "PATH", "SYSTEMROOT", "COMSPEC", "TEMP", "TMP", "HOME", "USERPROFILE", "LANG", "LC_ALL"
    ];

    public static async Task<McpStdioConnector> StartAsync(
        string ns,
        string executable,
        string[]? arguments = null,
        string? workingDir = null,
        IReadOnlyDictionary<string, string>? env = null,
        Func<string, string?>? envLookup = null,
        bool throwOnIsError = false,
        CancellationToken ct = default,
        IEnumerable<string>? inheritEnv = null)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        if (arguments is not null)
        {
            foreach (var a in arguments) psi.ArgumentList.Add(a);
        }

        if (!string.IsNullOrWhiteSpace(workingDir))
        {
            psi.WorkingDirectory = workingDir;
        }

        if (inheritEnv is not null)
        {
            var allowNames = new HashSet<string>(inheritEnv, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var preserved = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in psi.Environment)
            {
                if (entry.Value is string val && allowNames.Contains(entry.Key))
                {
                    preserved[entry.Key] = val;
                }
            }

            psi.Environment.Clear();
            foreach (var (k, v) in preserved)
            {
                psi.Environment[k] = v;
            }
        }

        if (env is not null)
        {
            foreach (var (k, v) in env)
            {
                psi.Environment[k] = CredentialResolver.Resolve(v, envLookup, out _);
            }
        }

        Process proc;
        try
        {
            proc = Process.Start(psi)
                   ?? throw new ToolFailureException("ConnectorUnavailable", $"Failed to start MCP server '{executable}'.");
        }
        catch (Exception ex) when (ex is not ToolFailureException)
        {
            throw new ToolFailureException("ConnectorUnavailable", $"Cannot start MCP server '{executable}': {ex.Message}");
        }

        var conn = new McpStdioConnector(ns, proc, proc.StandardInput, proc.StandardOutput, proc.StandardError, throwOnIsError);
        try
        {
            await conn.InitializeAndFetchToolsAsync(ct);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    public string[] GetRecentStderr()
    {
        lock (_stderrLock)
        {
            return _stderrTail.ToArray();
        }
    }

    public IReadOnlyList<ToolDescriptor> ListTools() => _tools;

    public async Task<string> CallAsync(string toolName, string argsJson, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var id = Interlocked.Increment(ref _nextId);
        var payload = BuildCallPayload(id, toolName, argsJson);
        var respLine = await SendRequestAsync(id, payload, ct);

        using var doc = JsonDocument.Parse(respLine);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out var err))
        {
            var msg = err.TryGetProperty("message", out var m) ? m.GetString() ?? "MCP error" : "MCP error";
            throw new ToolFailureException("ToolError", msg);
        }

        if (root.TryGetProperty("result", out var res))
        {
            if (_throwOnIsError && res.TryGetProperty("isError", out var isErr) && isErr.ValueKind == JsonValueKind.True)
            {
                throw new ToolFailureException("ToolError", ExtractMcpText(res));
            }

            return res.GetRawText();
        }

        return "{}";
    }

    private async Task<string> SendRequestAsync(int id, string payload, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var reg = ct.Register(static s =>
        {
            var (self, reqId) = ((McpStdioConnector, int))s!;
            if (self._pending.TryRemove(reqId, out var removed))
            {
                removed.TrySetCanceled();
            }
        }, (this, id));

        try
        {
            await _writeLock.WaitAsync(ct);
            try
            {
                await _stdin.WriteLineAsync(payload.AsMemory(), ct);
                await _stdin.FlushAsync(ct);
            }
            finally
            {
                _writeLock.Release();
            }

            return await tcs.Task;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task SendNotificationAsync(string payload, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await _stdin.WriteLineAsync(payload.AsMemory(), ct);
            await _stdin.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadStdoutLoopAsync()
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                var line = await _stdout.ReadLineAsync(_disposeCts.Token);
                if (line is null)
                    break;

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("method", out var methodProp) && methodProp.ValueKind == JsonValueKind.String)
                    {
                        var method = methodProp.GetString();
                        if (root.TryGetProperty("id", out var reqIdProp) &&
                            reqIdProp.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                        {
                            var rawId = reqIdProp.GetRawText();
                            var replyPayload = method == "ping"
                                ? $"{{\"jsonrpc\":\"2.0\",\"id\":{rawId},\"result\":{{}}}}"
                                : $"{{\"jsonrpc\":\"2.0\",\"id\":{rawId},\"error\":{{\"code\":-32601,\"message\":\"Method not supported\"}}}}";
                            _ = SendServerReplyAsync(replyPayload);
                        }

                        continue;
                    }

                    if (root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number)
                    {
                        var id = idProp.GetInt32();
                        if (_pending.TryRemove(id, out var tcs))
                        {
                            tcs.TrySetResult(line);
                        }
                    }
                }
                catch (JsonException)
                {
                    // Ignore stray non-JSON diagnostic lines on stdout
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            FailAllPending(new ToolFailureException("ConnectorUnavailable", $"MCP stdio reader failed for '{Namespace}': {ex.Message}"));
            return;
        }

        FailAllPending(new ToolFailureException("ConnectorUnavailable", $"MCP stdio server '{Namespace}' closed stdout unexpectedly."));
    }

    private async Task SendServerReplyAsync(string payload)
    {
        try
        {
            await SendNotificationAsync(payload, _disposeCts.Token);
        }
        catch
        {
            // Ignore shutdown / pipe write errors on unsolicited server request replies
        }
    }

    private async Task DrainStderrLoopAsync()
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                var line = await _stderr.ReadLineAsync(_disposeCts.Token);
                if (line is null)
                    break;

                lock (_stderrLock)
                {
                    if (_stderrTail.Count >= MaxStderrTailLines)
                        _stderrTail.Dequeue();
                    _stderrTail.Enqueue(line);
                }
            }
        }
        catch
        {
            // Ignore shutdown read exceptions
        }
    }

    private void FailAllPending(Exception ex)
    {
        foreach (var (id, _) in _pending)
        {
            if (_pending.TryRemove(id, out var tcs))
            {
                tcs.TrySetException(ex);
            }
        }
    }

    private async Task InitializeAndFetchToolsAsync(CancellationToken ct)
    {
        var initId = Interlocked.Increment(ref _nextId);
        var initReq = $"{{\"jsonrpc\":\"2.0\",\"id\":{initId},\"method\":\"initialize\",\"params\":{{\"protocolVersion\":\"2024-11-05\",\"capabilities\":{{}},\"clientInfo\":{{\"name\":\"OmlCodeMode\",\"version\":\"0.2.0\"}}}}}}";
        _ = await SendRequestAsync(initId, initReq, ct);

        await SendNotificationAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", ct);

        var list = new List<ToolDescriptor>();
        string? cursor = null;

        for (var page = 0; page < MaxListPages; page++)
        {
            var listId = Interlocked.Increment(ref _nextId);
            var listReq = cursor is null
                ? $"{{\"jsonrpc\":\"2.0\",\"id\":{listId},\"method\":\"tools/list\"}}"
                : BuildPagedListPayload(listId, cursor);
            var listResp = await SendRequestAsync(listId, listReq, ct);

            using var doc = JsonDocument.Parse(listResp);
            if (!doc.RootElement.TryGetProperty("result", out var res))
                break;

            if (res.TryGetProperty("tools", out var toolsArr) && toolsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in toolsArr.EnumerateArray())
                {
                    var name = t.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                    if (name.Length == 0) continue;
                    var desc = t.TryGetProperty("description", out var dp) ? dp.GetString() ?? "" : "";
                    list.Add(new ToolDescriptor(Namespace, name, desc, $"{Namespace}.{name}(...)", "ask"));
                }
            }

            if (res.TryGetProperty("nextCursor", out var nextProp) &&
                nextProp.ValueKind == JsonValueKind.String &&
                !string.IsNullOrEmpty(nextProp.GetString()))
            {
                cursor = nextProp.GetString();
            }
            else
            {
                break;
            }
        }

        _tools = list.ToArray();
    }

    private static string BuildPagedListPayload(int id, string cursor)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteNumber("id", id);
            w.WriteString("method", "tools/list");
            w.WriteStartObject("params");
            w.WriteString("cursor", cursor);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildCallPayload(int id, string toolName, string argsJson)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteNumber("id", id);
            w.WriteString("method", "tools/call");
            w.WriteStartObject("params");
            w.WriteString("name", toolName);
            w.WritePropertyName("arguments");
            using var argDoc = string.IsNullOrWhiteSpace(argsJson) ? JsonDocument.Parse("{}") : JsonDocument.Parse(argsJson);
            argDoc.RootElement.WriteTo(w);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string ExtractMcpText(JsonElement res)
    {
        if (res.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in content.EnumerateArray())
            {
                if (c.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    return t.GetString()!;
                }
            }
        }

        return res.GetRawText();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _disposeCts.Cancel();
        FailAllPending(new ObjectDisposedException(nameof(McpStdioConnector)));
        try { _stdin.Close(); } catch { /* ignore */ }
        try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
        _proc.Dispose();
        _writeLock.Dispose();
        _disposeCts.Dispose();
    }
}
