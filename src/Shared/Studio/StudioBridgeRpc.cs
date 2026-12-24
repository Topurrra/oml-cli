using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Shared.Studio;

// Lightweight MCP client for oml studio's in-process ServiceStudioBridge (127.0.0.1:48720/mcp).
// Lives in OmlCli.Shared so both StudioLaunch (Shared) and StudioUi (Core) can call it with zero duplication.
static class StudioBridgeRpc
{
    public static bool TryCall(
        string tool,
        JsonObject? arguments,
        out JsonNode? result,
        out string? error,
        int timeoutSeconds = 15)
    {
        result = null;
        error = null;

        var home = Locations.StudioHome;
        var tokenFile = Path.Combine(home, "token");
        string token;
        try { token = File.Exists(tokenFile) ? File.ReadAllText(tokenFile).Trim() : ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        if (token.Length == 0 || token.Any(c => char.IsControl(c) || c > 126)) return false;

        var port = 48720;
        try
        {
            var config = Path.Combine(home, "config.json");
            if (File.Exists(config) && JsonNode.Parse(File.ReadAllText(config)) is JsonObject cfg
                && cfg["port"] is JsonValue pv && pv.TryGetValue<int>(out var p) && p is > 0 and < 65536)
                port = p;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }

        var url = $"http://127.0.0.1:{port}/mcp";
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(timeoutSeconds)
        };

        try
        {
            var initBody = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "oml", ["version"] = "1" }
                }
            };
            using var initRes = Send(http, url, token, null, initBody);
            if (!initRes.IsSuccessStatusCode) return false;
            var session = initRes.Headers.TryGetValues("Mcp-Session-Id", out var ids) ? ids.FirstOrDefault() : null;
            _ = initRes.Content.ReadAsStringAsync().GetAwaiter().GetResult();

            var callBody = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = tool,
                    ["arguments"] = arguments ?? new JsonObject()
                }
            };
            using var callRes = Send(http, url, token, session, callBody);
            if (!callRes.IsSuccessStatusCode) return false;
            var text = callRes.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var message = ParseMessage(text, callRes.Content.Headers.ContentType?.MediaType, 2);
            if (message?["error"] is JsonObject rpcErr)
            {
                error = rpcErr["message"]?.GetValue<string>() ?? "RPC error";
                return false;
            }
            var rpcResult = message?["result"];
            var contentText = string.Join(
                "\n",
                (rpcResult?["content"] as JsonArray ?? [])
                    .Where(c => c?["type"]?.GetValue<string>() == "text")
                    .Select(c => c?["text"]?.GetValue<string>() ?? ""));
            if (rpcResult?["isError"] is JsonValue isErr && isErr.TryGetValue<bool>(out var errFlag) && errFlag)
            {
                error = contentText.Length > 0 ? contentText : $"oml studio's {tool} failed without a message.";
                return false;
            }
            if (contentText.Length == 0)
            {
                result = rpcResult?["structuredContent"];
                return true;
            }
            try { result = JsonNode.Parse(contentText); }
            catch (JsonException) { result = JsonValue.Create(contentText); }
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException or JsonException)
        {
            return false;
        }
    }

    private static HttpResponseMessage Send(
        HttpClient http, string url, string token, string? session, JsonObject body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.ParseAdd("application/json");
        req.Headers.Accept.ParseAdd("text/event-stream");
        if (session is not null) req.Headers.Add("Mcp-Session-Id", session);
        return http.Send(req);
    }

    private static JsonNode? ParseMessage(string text, string? mediaType, int requestId)
    {
        if (mediaType == "text/event-stream" || text.TrimStart().StartsWith("event:", StringComparison.Ordinal)
            || text.TrimStart().StartsWith("data:", StringComparison.Ordinal))
        {
            JsonNode? last = null;
            var data = new StringBuilder();
            foreach (var raw in (text + "\n\n").Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    data.Append(line[5..].TrimStart());
                    continue;
                }
                if (line.Length == 0 && data.Length > 0)
                {
                    var node = JsonNode.Parse(data.ToString());
                    data.Clear();
                    if (node?["id"] is JsonValue idVal && idVal.TryGetValue<int>(out var n) && n == requestId)
                        return node;
                    if (node?["result"] is not null || node?["error"] is not null) last = node;
                }
            }
            return last;
        }
        return JsonNode.Parse(text);
    }
}
