using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;

namespace OmlCodeMode.Connectors;

/// <summary>
/// HTTP API connector auto-generated from an OpenAPI 3.x JSON document using pooled HttpClient
/// with 16 MB response cap and zero third-party dependencies.
/// </summary>
public sealed class OpenApiConnector : IConnector, IDisposable
{
    private const int MaxHttpBytes = 16 * 1024 * 1024;

    private sealed record Operation(
        string Name,
        string Method,
        string PathTemplate,
        string Description,
        string PolicyHint);

    private readonly Dictionary<string, Operation> _ops = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _defaultHeaders;
    private readonly string _baseUrl;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public string Namespace { get; }

    private OpenApiConnector(
        string ns,
        string baseUrl,
        IEnumerable<Operation> ops,
        Dictionary<string, string>? defaultHeaders,
        HttpClient? httpClient)
    {
        Namespace = ns;
        _baseUrl = baseUrl.TrimEnd('/');
        _defaultHeaders = defaultHeaders ?? new(StringComparer.OrdinalIgnoreCase);
        _ownsClient = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        foreach (var op in ops)
        {
            _ops[op.Name] = op;
        }
    }

    public static OpenApiConnector FromOpenApiJson(
        string ns,
        string openApiJson,
        string? baseUrlOverride = null,
        Dictionary<string, string>? defaultHeaders = null,
        HttpClient? httpClient = null)
    {
        using var doc = JsonDocument.Parse(openApiJson);
        var root = doc.RootElement;

        var baseUrl = baseUrlOverride ?? "";
        if (string.IsNullOrEmpty(baseUrl) &&
            root.TryGetProperty("servers", out var servers) &&
            servers.ValueKind == JsonValueKind.Array &&
            servers.GetArrayLength() > 0 &&
            servers[0].TryGetProperty("url", out var urlProp))
        {
            baseUrl = urlProp.GetString() ?? "";
        }

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw CodemodeException.ConfigError($"OpenAPI spec for '{ns}' has no base server URL.");
        }

        var ops = new List<Operation>();
        if (root.TryGetProperty("paths", out var paths) && paths.ValueKind == JsonValueKind.Object)
        {
            foreach (var pathProp in paths.EnumerateObject())
            {
                if (pathProp.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var methodProp in pathProp.Value.EnumerateObject())
                {
                    var mLower = methodProp.Name.ToLowerInvariant();
                    if (mLower is not ("get" or "post" or "put" or "delete" or "patch")) continue;

                    var opObj = methodProp.Value;
                    var opId =
                        opObj.TryGetProperty("operationId", out var idProp) && idProp.ValueKind == JsonValueKind.String
                        ? idProp.GetString()!
                        : SanitizeOpName(mLower, pathProp.Name);
                    var summary =
                        opObj.TryGetProperty("summary", out var sumProp) && sumProp.ValueKind == JsonValueKind.String
                        ? sumProp.GetString()!
                        : $"{mLower.ToUpperInvariant()} {pathProp.Name}";
                    var hint = mLower == "get" ? "allow" : "ask";

                    ops.Add(new Operation(opId, mLower.ToUpperInvariant(), pathProp.Name, summary, hint));
                }
            }
        }

        return new OpenApiConnector(ns, baseUrl, ops, defaultHeaders, httpClient);
    }

    public IReadOnlyList<ToolDescriptor> ListTools() =>
        _ops.Values
            .Select(o => new ToolDescriptor(
                Namespace,
                o.Name,
                o.Description,
                $"{Namespace}.{o.Name}(...)",
                o.PolicyHint))
            .ToArray();

    public async Task<string> CallAsync(string toolName, string argsJson, CancellationToken ct = default)
    {
        if (!_ops.TryGetValue(toolName, out var op))
        {
            throw new ToolFailureException("UnknownTool", $"No OpenAPI operation '{Namespace}.{toolName}'.");
        }

        using var doc = string.IsNullOrWhiteSpace(argsJson) ? JsonDocument.Parse("{}") : JsonDocument.Parse(argsJson);
        var root = doc.RootElement;

        var path = op.PathTemplate;
        var remaining = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in root.EnumerateObject())
            {
                var token = "{" + prop.Name + "}";
                if (path.Contains(token, StringComparison.Ordinal))
                {
                    path = path.Replace(token, Uri.EscapeDataString(prop.Value.ToString()), StringComparison.Ordinal);
                }
                else
                {
                    remaining[prop.Name] = prop.Value;
                }
            }
        }

        if (path.Contains('{', StringComparison.Ordinal))
        {
            throw new ToolFailureException("BadArguments", $"Missing required path parameter in '{op.PathTemplate}'.");
        }

        var url = _baseUrl + path;
        if (op.Method is "GET" or "DELETE" && remaining.Count > 0)
        {
            var qs =
                string.Join(
                    '&',
                    remaining.Select(
                        static kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value.ToString())}"));
            url += (url.Contains('?') ? "&" : "?") + qs;
        }

        using var req = new HttpRequestMessage(new HttpMethod(op.Method), url);
        foreach (var (k, v) in _defaultHeaders)
        {
            req.Headers.TryAddWithoutValidation(k, v);
        }

        if (op.Method is "POST" or "PUT" or "PATCH" && remaining.Count > 0)
        {
            using var bodyMs = new MemoryStream();
            using (var w = new Utf8JsonWriter(bodyMs))
            {
                w.WriteStartObject();
                foreach (var (k, v) in remaining)
                {
                    w.WritePropertyName(k);
                    v.WriteTo(w);
                }
                w.WriteEndObject();
            }

            req.Content = new ByteArrayContent(bodyMs.ToArray());
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ToolFailureException("ConnectorUnavailable", $"HTTP request to {url} failed: {ex.Message}");
        }

        using (resp)
        {
            if (resp.Content.Headers.ContentLength > MaxHttpBytes)
            {
                throw new ToolFailureException("ValueTooLarge", $"HTTP response exceeds {MaxHttpBytes} bytes.");
            }

            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buf = new byte[16384];
            var total = 0;
            while (true)
            {
                var n = await stream.ReadAsync(buf, ct);
                if (n <= 0) break;
                total += n;
                if (total > MaxHttpBytes)
                {
                    throw new ToolFailureException("ValueTooLarge", $"HTTP response exceeds {MaxHttpBytes} bytes.");
                }

                ms.Write(buf, 0, n);
            }

            var body = Encoding.UTF8.GetString(ms.ToArray());
            if (!resp.IsSuccessStatusCode)
            {
                throw new ToolFailureException(
                    "ToolError", $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase} from {op.Method} {path}: {body}");
            }

            if (string.IsNullOrWhiteSpace(body)) return "{}";
            try
            {
                using var check = JsonDocument.Parse(body);
                return body;
            }
            catch
            {
                using var jms = new MemoryStream();
                using (var w = new Utf8JsonWriter(jms))
                {
                    w.WriteStartObject();
                    w.WriteString("text", body);
                    w.WriteEndObject();
                }

                return Encoding.UTF8.GetString(jms.ToArray());
            }
        }
    }

    public void Dispose()
    {
        if (_ownsClient) _http.Dispose();
    }

    private static string SanitizeOpName(string method, string path) =>
        method + "_" + path.Trim('/').Replace('/', '_').Replace("{", "").Replace("}", "");
}
