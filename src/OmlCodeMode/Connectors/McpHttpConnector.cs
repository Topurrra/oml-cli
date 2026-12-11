using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;

namespace OmlCodeMode.Connectors;

/// <summary>
/// MCP Streamable HTTP + SSE JSON-RPC 2.0 client connector.
/// </summary>
public sealed class McpHttpConnector : IConnector, IDisposable
{
    private readonly Uri _endpoint;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly Dictionary<string, string> _headers;
    private string? _sessionId;
    private int _nextId = 1;
    private ToolDescriptor[] _tools = [];

    public string Namespace { get; }

    private McpHttpConnector(
        string ns,
        Uri endpoint,
        Dictionary<string, string>? headers,
        HttpClient? httpClient)
    {
        Namespace = ns;
        _endpoint = endpoint;
        _headers = headers ?? new(StringComparer.OrdinalIgnoreCase);
        _ownsClient = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    public static async Task<McpHttpConnector> ConnectAsync(
        string ns,
        string url,
        Dictionary<string, string>? headers = null,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        var conn = new McpHttpConnector(ns, new Uri(url), headers, httpClient);
        await conn.InitializeAndFetchToolsAsync(ct);
        return conn;
    }

    public IReadOnlyList<ToolDescriptor> ListTools() => _tools;

    public async Task<string> CallAsync(string toolName, string argsJson, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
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
            using var argDoc =
                string.IsNullOrWhiteSpace(argsJson) ? JsonDocument.Parse("{}") : JsonDocument.Parse(argsJson);
            argDoc.RootElement.WriteTo(w);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        var json = await PostRpcAsync(Encoding.UTF8.GetString(ms.ToArray()), ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("error", out var err))
        {
            var msg = err.TryGetProperty("message", out var m) ? m.GetString() ?? "MCP HTTP error" : "MCP HTTP error";
            throw new ToolFailureException("ToolError", msg);
        }

        if (doc.RootElement.TryGetProperty("result", out var res))
        {
            if (res.TryGetProperty("isError", out var ie) && ie.ValueKind == JsonValueKind.True)
            {
                throw new ToolFailureException("ToolError", res.GetRawText());
            }

            return res.GetRawText();
        }

        return "{}";
    }

    private async Task InitializeAndFetchToolsAsync(CancellationToken ct)
    {
        var initId = Interlocked.Increment(ref _nextId);
        var initBody =
            $"{{\"jsonrpc\":\"2.0\",\"id\":{initId},\"method\":\"initialize\",\"params\":{{\"protocolVersion\":\"2024-11-05\",\"capabilities\":{{}},\"clientInfo\":{{\"name\":\"OmlCodeMode\",\"version\":\"0.2.0\"}}}}}}";
        _ = await PostRpcAsync(initBody, ct);

        var listId = Interlocked.Increment(ref _nextId);
        var listResp = await PostRpcAsync($"{{\"jsonrpc\":\"2.0\",\"id\":{listId},\"method\":\"tools/list\"}}", ct);
        using var doc = JsonDocument.Parse(listResp);
        if (doc.RootElement.TryGetProperty("result", out var res) &&
            res.TryGetProperty("tools", out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            var list = new List<ToolDescriptor>();
            foreach (var t in arr.EnumerateArray())
            {
                var name = t.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                if (name.Length == 0) continue;
                var desc = t.TryGetProperty("description", out var dp) ? dp.GetString() ?? "" : "";
                list.Add(new ToolDescriptor(Namespace, name, desc, $"{Namespace}.{name}(...)", "ask", null,
                    t.TryGetProperty("inputSchema", out var ins) && ins.ValueKind == JsonValueKind.Object
                        ? ins.GetRawText() : null));
            }

            _tools = list.ToArray();
        }
    }

    private async Task<string> PostRpcAsync(string jsonBody, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        req.Content = new StringContent(jsonBody, new UTF8Encoding(false), "application/json");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        if (_sessionId is not null)
        {
            req.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
        }

        foreach (var (k, v) in _headers)
        {
            req.Headers.TryAddWithoutValidation(k, v);
        }

        using var resp = await _http.SendAsync(req, ct);
        if (resp.Headers.TryGetValues("Mcp-Session-Id", out var sidVals))
        {
            _sessionId = sidVals.FirstOrDefault();
        }

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new ToolFailureException("ConnectorUnavailable", $"MCP HTTP {(int)resp.StatusCode}: {body}");
        }

        var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
        if (mediaType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var line in body.Split('\n'))
            {
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    var data = line[5..].Trim();
                    if (data.StartsWith('{')) return data;
                }
            }
        }

        return body;
    }

    public void Dispose()
    {
        if (_ownsClient) _http.Dispose();
    }
}
