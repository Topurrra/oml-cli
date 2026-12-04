using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;

namespace OmlCodeMode.Connectors;

/// <summary>
/// Persistent JSON-RPC 2.0 MCP stdio client connector managing a child MCP server process lifecycle.
/// </summary>
public sealed class McpStdioConnector : IConnector, IDisposable
{
    private readonly Process _proc;
    private readonly StreamWriter _stdin;
    private readonly StreamReader _stdout;
    private readonly SemaphoreSlim _rpcLock = new(1, 1);
    private int _nextId = 1;
    private ToolDescriptor[] _tools = [];
    private bool _disposed;

    public string Namespace { get; }

    private McpStdioConnector(string ns, Process proc, StreamWriter stdin, StreamReader stdout)
    {
        Namespace = ns;
        _proc = proc;
        _stdin = stdin;
        _stdout = stdout;
    }

    public static async Task<McpStdioConnector> StartAsync(
        string ns,
        string executable,
        string[]? arguments = null,
        string? workingDir = null,
        CancellationToken ct = default)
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
        };

        if (arguments is not null)
        {
            foreach (var a in arguments) psi.ArgumentList.Add(a);
        }

        if (!string.IsNullOrWhiteSpace(workingDir))
        {
            psi.WorkingDirectory = workingDir;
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

        var conn = new McpStdioConnector(ns, proc, proc.StandardInput, proc.StandardOutput);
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

    public IReadOnlyList<ToolDescriptor> ListTools() => _tools;

    public async Task<string> CallAsync(string toolName, string argsJson, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _rpcLock.WaitAsync(ct);
        try
        {
            var id = _nextId++;
            var payload = BuildCallPayload(id, toolName, argsJson);
            await _stdin.WriteLineAsync(payload.AsMemory(), ct);
            await _stdin.FlushAsync(ct);

            var respLine = await ReadResponseForIdAsync(id, ct);
            using var doc = JsonDocument.Parse(respLine);
            var root = doc.RootElement;

            if (root.TryGetProperty("error", out var err))
            {
                var msg = err.TryGetProperty("message", out var m) ? m.GetString() ?? "MCP error" : "MCP error";
                throw new ToolFailureException("ToolError", msg);
            }

            if (root.TryGetProperty("result", out var res))
            {
                if (res.TryGetProperty("isError", out var isErr) && isErr.ValueKind == JsonValueKind.True)
                {
                    throw new ToolFailureException("ToolError", ExtractMcpText(res));
                }

                return res.GetRawText();
            }

            return "{}";
        }
        finally
        {
            _rpcLock.Release();
        }
    }

    private async Task InitializeAndFetchToolsAsync(CancellationToken ct)
    {
        var initId = _nextId++;
        var initReq = $"{{\"jsonrpc\":\"2.0\",\"id\":{initId},\"method\":\"initialize\",\"params\":{{\"protocolVersion\":\"2024-11-05\",\"capabilities\":{{}},\"clientInfo\":{{\"name\":\"OmlCodeMode\",\"version\":\"0.2.0\"}}}}}}";
        await _stdin.WriteLineAsync(initReq.AsMemory(), ct);
        await _stdin.FlushAsync(ct);
        _ = await ReadResponseForIdAsync(initId, ct);

        await _stdin.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}".AsMemory(), ct);
        await _stdin.FlushAsync(ct);

        var listId = _nextId++;
        await _stdin.WriteLineAsync($"{{\"jsonrpc\":\"2.0\",\"id\":{listId},\"method\":\"tools/list\"}}".AsMemory(), ct);
        await _stdin.FlushAsync(ct);
        var listResp = await ReadResponseForIdAsync(listId, ct);

        using var doc = JsonDocument.Parse(listResp);
        if (doc.RootElement.TryGetProperty("result", out var res) &&
            res.TryGetProperty("tools", out var toolsArr) &&
            toolsArr.ValueKind == JsonValueKind.Array)
        {
            var list = new List<ToolDescriptor>();
            foreach (var t in toolsArr.EnumerateArray())
            {
                var name = t.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                if (name.Length == 0) continue;
                var desc = t.TryGetProperty("description", out var dp) ? dp.GetString() ?? "" : "";
                list.Add(new ToolDescriptor(Namespace, name, desc, $"{Namespace}.{name}(...)", "ask"));
            }

            _tools = list.ToArray();
        }
    }

    private async Task<string> ReadResponseForIdAsync(int expectedId, CancellationToken ct)
    {
        while (true)
        {
            var line = await _stdout.ReadLineAsync(ct)
                       ?? throw new ToolFailureException("ConnectorUnavailable", $"MCP stdio server '{Namespace}' closed stdout unexpectedly.");
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number && idProp.GetInt32() == expectedId)
            {
                return line;
            }
        }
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
        try { _stdin.Close(); } catch { /* ignore */ }
        try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
        _proc.Dispose();
        _rpcLock.Dispose();
    }
}
