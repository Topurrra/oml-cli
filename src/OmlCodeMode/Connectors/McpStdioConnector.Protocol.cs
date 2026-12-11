using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Policy;
namespace OmlCodeMode.Connectors;

public sealed partial class McpStdioConnector : IStartableConnector, IDisposable
{
    /// <summary>Starts the server and loads tools if that has not happened yet (idempotent, thread-safe).</summary>
    public async Task EnsureStartedAsync(CancellationToken ct = default)
    {
        if (_started) return;
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _startLock.WaitAsync(ct);
        try
        {
            if (_started) return;
            ObjectDisposedException.ThrowIf(_disposed, this);

            Process proc;
            try
            {
                proc = Process.Start(_psi)
                       ?? throw new ToolFailureException(
                           "ConnectorUnavailable", $"Failed to start MCP server '{_executable}'.");
            }
            catch (Exception ex) when (ex is not ToolFailureException)
            {
                throw new ToolFailureException(
                    "ConnectorUnavailable", $"Cannot start MCP server '{_executable}': {ex.Message}");
            }

            _proc = proc;
            _stdin = proc.StandardInput;
            var stdout = proc.StandardOutput;
            var stderr = proc.StandardError;
            _ = Task.Run(() => ReadStdoutLoopAsync(proc, stdout));
            _ = Task.Run(() => DrainStderrLoopAsync(stderr));

            try
            {
                if (_options.StartupTimeoutMs is > 0 and var startupMs)
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limit.CancelAfter(startupMs);
                    try
                    {
                        await InitializeAndFetchToolsAsync(limit.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        var tail = GetRecentStderr();
                        throw new ToolFailureException("ConnectorUnavailable",
                            $"MCP server '{Namespace}' did not answer initialize and tools/list within {startupMs} ms" +
                            (tail.Length == 0 ? "." : "; its stderr: " + string.Join(" | ", tail)));
                    }
                }
                else
                {
                    await InitializeAndFetchToolsAsync(ct);
                }
            }
            catch
            {
                StopProcess();
                throw;
            }

            _started = true;
        }
        finally
        {
            _startLock.Release();
        }
    }

    public string[] GetRecentStderr()
    {
        lock (_stderrLock)
        {
            return _masker.Any ? _stderrTail.Select(_masker.Apply).ToArray() : _stderrTail.ToArray();
        }
    }

    /// <summary>Tools loaded so far; empty until the server has been started.</summary>
    public IReadOnlyList<ToolDescriptor> ListTools() => _tools;

    /// <summary>Starts the server if needed and returns every tool with its input and output schema.</summary>
    public async Task<IReadOnlyList<McpToolInfo>> ListToolInfosAsync(CancellationToken ct = default)
    {
        await EnsureStartedAsync(ct);
        return _toolInfos;
    }

    /// <summary>Tool infos (with schemas) loaded so far; empty until the server has been started.</summary>
    public IReadOnlyList<McpToolInfo> ListToolInfos() => _toolInfos;

    public async Task<string> CallAsync(string toolName, string argsJson, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureStartedAsync(ct);

        var gate = _gate;
        if (gate is null) return await CallCoreAsync(toolName, argsJson, ct);

        await gate.WaitAsync(ct);
        try
        {
            return await CallCoreAsync(toolName, argsJson, ct);
        }
        finally
        {
            try { gate.Release(); } catch (ObjectDisposedException) { } // disposed while a call was queued
        }
    }

    private async Task<string> CallCoreAsync(string toolName, string argsJson, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var payload = BuildCallPayload(id, toolName, argsJson);
        var sent = new System.Runtime.CompilerServices.StrongBox<bool>(false);
        string respLine;
        try
        {
            respLine = await SendRequestAsync(id, payload, ct, sent);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (sent.Value) await TrySendCancelledAsync(id);
            throw;
        }

        using var doc = JsonDocument.Parse(respLine, MessageParseOptions);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out var err))
        {
            var msg = err.TryGetProperty("message", out var m) ? m.GetString() ?? "MCP error" : "MCP error";
            throw new ToolFailureException("ToolError", _masker.Apply(msg));
        }

        if (root.TryGetProperty("result", out var res))
        {
            var failed = res.TryGetProperty("isError", out var isErr) && isErr.ValueKind == JsonValueKind.True;
            if (failed && _options.StructuredReplies && McpReply.IsEnvelopeError(res, out var envelope))
            {
                // A tool's own {exit, output} report is data even when marked isError.
                return McpReply.TextAsJson(envelope, _masker);
            }

            if (failed && _throwOnIsError)
            {
                throw new ToolFailureException("ToolError", _masker.Apply(ExtractMcpText(res)));
            }

            if (_options.StructuredReplies && !failed)
            {
                return McpReply.Structured(res, _masker, _options.ParseJsonText);
            }

            if (_options.UnwrapSingleText && McpReply.TrySingleText(res, out var single))
            {
                return McpReply.TextAsJson(single, _masker);
            }

            return _masker.Any ? _masker.MaskJson(res) : res.GetRawText();
        }

        return "{}";
    }

    private async Task TrySendCancelledAsync(int requestId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await SendNotificationAsync(
                $"{{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{{\"requestId\":{requestId},\"reason\":\"Client cancelled the request or it timed out.\"}}}}",
                cts.Token);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException
            or OperationCanceledException)
        { } // best effort: the server may be gone
    }

    private async Task<string> SendRequestAsync(int id, string payload, CancellationToken ct,
        System.Runtime.CompilerServices.StrongBox<bool>? sent = null)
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
            var stdin = _stdin ?? throw new ObjectDisposedException(nameof(McpStdioConnector));
            await _writeLock.WaitAsync(ct);
            try
            {
                await stdin.WriteLineAsync(payload.AsMemory(), ct);
                await stdin.FlushAsync(ct);
                if (sent is not null) sent.Value = true;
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
        var stdin = _stdin ?? throw new ObjectDisposedException(nameof(McpStdioConnector));
        await _writeLock.WaitAsync(ct);
        try
        {
            await stdin.WriteLineAsync(payload.AsMemory(), ct);
            await stdin.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadStdoutLoopAsync(Process owner, StreamReader stdout)
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                var line = await stdout.ReadLineAsync(_disposeCts.Token);
                if (line is null)
                    break;

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(line, MessageParseOptions);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("method", out var methodProp)
                        && methodProp.ValueKind == JsonValueKind.String)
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
                catch (JsonException ex)
                {
                    // A reply we cannot parse must fail its request at once instead of hanging until the
                    // timeout. Lines without a readable top-level id are stray diagnostics: ignore them.
                    if (TryReadTopLevelId(line, out var badId) && _pending.TryRemove(badId, out var badTcs))
                    {
                        badTcs.TrySetException(new ToolFailureException("BadResponse",
                            $"MCP server '{Namespace}' sent a reply to request {badId} that could not be parsed: {ex.Message}"));
                    }
                }
            }
        }
        catch (OperationCanceledException) { } // normal shutdown
        catch (Exception ex)
        {
            if (ReferenceEquals(_proc, owner))
                FailAllPending(
                    new ToolFailureException(
                        "ConnectorUnavailable", $"MCP stdio reader failed for '{Namespace}': {ex.Message}"));
            return;
        }

        if (ReferenceEquals(_proc, owner))
            FailAllPending(
                new ToolFailureException(
                    "ConnectorUnavailable", $"MCP stdio server '{Namespace}' closed stdout unexpectedly."));
    }

    private async Task SendServerReplyAsync(string payload)
    {
        try
        {
            await SendNotificationAsync(payload, _disposeCts.Token);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException
            or OperationCanceledException)
        { } // shutdown or pipe write errors on server replies
    }

    private async Task DrainStderrLoopAsync(StreamReader stderr)
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                var line = await stderr.ReadLineAsync(_disposeCts.Token);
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
        catch (Exception ex) when (ex is IOException or ObjectDisposedException
            or OperationCanceledException)
        { } // shutdown read errors
    }

    /// <summary>
    /// Finds the numeric "id" of the root object by scanning tokens, so a reply that is too deep or broken
    /// further on can still be matched to its request. Returns false for anything that is not such an object.
    /// </summary>
    internal static bool TryReadTopLevelId(string line, out int id)
    {
        id = 0;
        var trimmed = line.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] != '{')
            return false;

        var bytes = System.Text.Encoding.UTF8.GetBytes(line);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = int.MaxValue / 2 });
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 &&
                    reader.ValueTextEquals("id"u8))
                {
                    return reader.Read() && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out id);
                }
            }
        }
        catch (JsonException)
        {
            // The id did not appear before the point where the text breaks.
        }

        return false;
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
}
