using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Shared.Studio;

// Core's short way to oml studio, oml's part inside Service Studio (studio/, the launcher's StudioBridge has the full
// client): only its read tools getTrueChange and checkJavaScript, for Studio's own verdict next to oml's (apply,
// validate, review). Best effort and quick: when Service Studio is not running, oml studio is not in it, or the
// project turned commands.studio off, Unavailable says why and the caller keeps its own check, saying so. The launcher
// puts "studio" in InternalEnv.CommandsOff from the project profile on every run (ProfileSteps.Off), so the switch
// holds here. No model types.
static class StudioAddin
{
    static string Home => Locations.StudioHome;

    // Whether something accepts a connection on oml studio's port (a quarter of a second at most).
    static bool Answers()
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            return client.ConnectAsync(System.Net.IPAddress.Loopback, Port()).Wait(250) && client.Connected;
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or AggregateException
            or ObjectDisposedException)
        { return false; }
    }

    // Why oml studio cannot be asked now; null when it can (it may still not answer: Call says so).
    internal static string? Unavailable()
    {
        if (ProfileSteps.Off("studio")) return "commands.studio is off for this project";
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return "Service Studio requires Windows or macOS";
        // No ServiceStudio process: still asked when something answers on oml studio's port (a stand-in in a test).
        try
        {
            var running = Process.GetProcessesByName("ServiceStudio");
            foreach (var p in running) p.Dispose();
            if (running.Length == 0 && !Answers()) return "Service Studio is not running";
        }
        catch (InvalidOperationException) { return "the running processes could not be listed"; }
        if (Token() is null)
            return $"oml studio is not in Service Studio (no token in {Path.Combine(Home, "token")}; start Service Studio with oml studio start)";
        return null;
    }

    static string? Token()
    {
        try
        {
            var file = Path.Combine(Home, "token");
            var token = File.Exists(file) ? File.ReadAllText(file).Trim() : "";
            return token.Length > 0 && !token.Any(c => char.IsControl(c) || c > 126) ? token : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static int Port()
    {
        try
        {
            var config = Path.Combine(Home, "config.json");
            if (File.Exists(config) && JsonNode.Parse(File.ReadAllText(config)) is JsonObject c
                && c["port"] is JsonValue v && v.TryGetValue<int>(out var p) && p is > 0 and < 65536) return p;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException)
        { }   // an unreadable config keeps the default port
        return 48720;
    }

    // One tool call: the tool's text answer parsed as JSON, or null with the reason in error (not running, refused, an
    // older oml studio without the tool, the tool's own error message).
    internal static JsonNode? Call(string tool, JsonObject arguments, TimeSpan timeout, out string? error)
    {
        error = Unavailable();
        if (error is not null) return null;
        var url = $"http://127.0.0.1:{Port()}/mcp";
        using var http =
            new HttpClient(
                new SocketsHttpHandler
                {
                    UseProxy = false,
                    AllowAutoRedirect = false,
                    ConnectTimeout = TimeSpan.FromSeconds(3)
                })
            { Timeout = timeout };
        string? session = null;
        var token = Token()!;
        JsonNode? Rpc(string method, JsonObject parameters, int id)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content =
                    new StringContent(
                        new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = id,
                            ["method"] = method,
                            ["params"] = parameters
                        }.ToJsonString(),
                        Encoding.UTF8,
                        "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            if (session is not null) request.Headers.Add("Mcp-Session-Id", session);
            using var response = http.Send(request);
            if (response.Headers.TryGetValues("Mcp-Session-Id", out var ids)) session ??= ids.FirstOrDefault();
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"oml studio answered HTTP {(int)response.StatusCode}");
            var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            // A JSON body, or server-sent events: the last "data:" line.
            if (text.TrimStart().StartsWith("event:", StringComparison.Ordinal)
                || text.TrimStart().StartsWith("data:", StringComparison.Ordinal))
                text =
                    text.Split('\n').Select(l => l.TrimEnd('\r'))
                        .LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?[5..].Trim() ?? "";
            var message = JsonNode.Parse(text);
            if (message?["error"] is JsonObject e)
                throw new InvalidOperationException(e["message"]?.ToString() ?? "refused");
            return message?["result"];
        }
        try
        {
            Rpc("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject
                {
                    ["name"] = "oml",
                    ["version"] = typeof(StudioAddin).Assembly.GetName().Version?.ToString(3) ?? "0"
                },
            }, 1);
            var result = Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }, 2);
            var text =
                string.Join(
                    "\n",
                    (result?["content"] as JsonArray)?.Where(c => c?["type"]?.ToString() == "text")
                        .Select(c => c?["text"]?.ToString()) ?? []);
            if (result?["isError"] is JsonValue v && v.TryGetValue<bool>(out var isError) && isError)
            {
                error = text.Length > 0 ? text : $"oml studio's {tool} failed without a message";
                if (text.StartsWith("Unknown tool", StringComparison.Ordinal))
                    error =
                        $"oml studio in Service Studio has no {tool}: it is older than this oml (close Service Studio and start it again with oml studio start)";
                return null;
            }
            try { return JsonNode.Parse(text); }
            catch (JsonException)
            {
                error = $"oml studio's {tool} answered something that is not JSON: {text}";
                return null;
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException
            or InvalidOperationException or JsonException)
        {
            error =
                e is TaskCanceledException ? $"oml studio did not answer {tool} within {timeout.TotalSeconds:0} s"
                : $"oml studio did not answer {tool}: {e.Message}";
            return null;
        }
    }
}
