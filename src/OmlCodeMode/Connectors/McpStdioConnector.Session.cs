using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Policy;
namespace OmlCodeMode.Connectors;

public sealed partial class McpStdioConnector : IStartableConnector, IDisposable
{
    private async Task InitializeAndFetchToolsAsync(CancellationToken ct)
    {
        var initId = Interlocked.Increment(ref _nextId);
        var initReq =
            $"{{\"jsonrpc\":\"2.0\",\"id\":{initId},\"method\":\"initialize\",\"params\":{{\"protocolVersion\":\"{OfferedProtocolVersion}\",\"capabilities\":{{}},\"clientInfo\":{{\"name\":\"OmlCodeMode\",\"version\":\"0.2.0\"}}}}}}";
        var initResp = await SendRequestAsync(initId, initReq, ct);
        NegotiatedProtocolVersion = ReadNegotiatedVersion(initResp);

        await SendNotificationAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", ct);

        var list = new List<ToolDescriptor>();
        var infos = new List<McpToolInfo>();
        string? cursor = null;

        for (var page = 0; page < MaxListPages; page++)
        {
            var listId = Interlocked.Increment(ref _nextId);
            var listReq = cursor is null
                ? $"{{\"jsonrpc\":\"2.0\",\"id\":{listId},\"method\":\"tools/list\"}}"
                : BuildPagedListPayload(listId, cursor);
            var listResp = await SendRequestAsync(listId, listReq, ct);

            using var doc = JsonDocument.Parse(listResp, MessageParseOptions);
            if (!doc.RootElement.TryGetProperty("result", out var res))
                break;

            if (res.TryGetProperty("tools", out var toolsArr) && toolsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in toolsArr.EnumerateArray())
                {
                    var name = t.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                    if (name.Length == 0) continue;
                    var desc = t.TryGetProperty("description", out var dp) ? dp.GetString() ?? "" : "";
                    var inSchema =
                        t.TryGetProperty("inputSchema", out var ins) && ins.ValueKind == JsonValueKind.Object
                        ? ins.GetRawText() : null;
                    list.Add(
                        new ToolDescriptor(Namespace, name, desc, $"{Namespace}.{name}(...)", "ask", null, inSchema));
                    infos.Add(new McpToolInfo(
                        name,
                        desc,
                        inSchema,
                        t.TryGetProperty("outputSchema", out var outs) && outs.ValueKind == JsonValueKind.Object
                            ? outs.GetRawText() : null));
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
        _toolInfos = infos.ToArray();
    }

    private string ReadNegotiatedVersion(string initResponse)
    {
        using var doc = JsonDocument.Parse(initResponse, MessageParseOptions);
        string? version = null;
        if (doc.RootElement.TryGetProperty("error", out var err))
        {
            var msg = err.TryGetProperty("message", out var m) ? m.GetString() : null;
            throw new ToolFailureException("ConnectorUnavailable",
                $"MCP server '{Namespace}' rejected initialize: {msg ?? "unknown error"}");
        }

        if (doc.RootElement.TryGetProperty("result", out var res) &&
            res.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String)
        {
            version = pv.GetString();
        }

        if (version is null || Array.IndexOf(SupportedProtocolVersions, version) < 0)
        {
            throw new ToolFailureException("ConnectorUnavailable",
                $"MCP server '{Namespace}' chose protocol version '{version ?? "(none)"}', which this client does not support " +
                $"(supported: {string.Join(", ", SupportedProtocolVersions)}).");
        }

        return version;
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
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { MaxDepth = 2 * MaxMessageDepth }))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteNumber("id", id);
            w.WriteString("method", "tools/call");
            w.WriteStartObject("params");
            w.WriteString("name", toolName);
            w.WritePropertyName("arguments");
            using var argDoc =
                string.IsNullOrWhiteSpace(argsJson) ? JsonDocument.Parse("{}")
                : JsonDocument.Parse(argsJson, MessageParseOptions);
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
        FailAllPending(new ObjectDisposedException(nameof(McpStdioConnector)));
        StopProcess();
        _disposeCts.Cancel();
        _writeLock.Dispose();
        _startLock.Dispose();
        _gate?.Dispose();
        _disposeCts.Dispose();
    }

    /// <summary>Closes stdin, gives the server the grace period to exit, then kills the process tree.</summary>
    private void StopProcess()
    {
        var proc = _proc;
        var stdin = _stdin;
        _proc = null;
        _stdin = null;
        if (proc is null) return;

        try { stdin?.Close(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } // the server may be gone
        try
        {
            if (!proc.WaitForExit(_shutdownGrace))
                proc.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { } // shutdown is best effort
        try { proc.Dispose(); } catch (Exception) { } // Dispose must not throw
    }
}
