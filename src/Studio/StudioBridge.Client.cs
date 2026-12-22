using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
#if !OML_READONLY
using OmlCli.Shared.Studio;
#endif
using OmlCli.Shared.Terminal;

namespace OmlCli.Studio;

static partial class StudioBridge
{
    // A tool's result: {"Environment": {...}, "Result": {"Total", "Returned", "Note", "Items"}} (or Result an array, or
    // the list one level down, as getModuleVersions has it under Versions).
    sealed class Page
    {
        public JsonNode?[] Items = [];
        public int? Total;
        public string? Host;

        public static JsonNode? ResultOf(JsonNode? result) => Prop(result, "Result") ?? result;
        public static string? HostOf(JsonNode? result) =>
            Text(Prop(result, "Environment"), "Host") is { Length: > 0 } h ? h : null;

        public static Page Of(JsonNode? result)
        {
            var page = new Page { Host = HostOf(result) };
            var r = ResultOf(result);
            if (r is JsonArray list) { page.Items = list.ToArray(); page.Total = list.Count; return page; }
            var holder =
                Prop(r, "Items") is JsonArray ? r
                : (r as JsonObject)?.Select(p => p.Value).FirstOrDefault(v => Prop(v, "Items") is JsonArray);
            if (Prop(holder, "Items") is JsonArray items)
            {
                page.Items = items.ToArray();
                page.Total = Int(Prop(holder, "Total")) ?? items.Count;
            }
            // How old the list oml studio answered from is (null there: fetched by this call, so 0). getModuleVersions
            // and getElementConsumers say it beside the page, whose own CacheAgeSeconds is null: the oldest of the two
            // counts, so a kept list never reads as fetched now.
            var ages = new[] { holder, r }.OfType<JsonObject>().Distinct()
                .Where(h => h.Any(p => p.Key.Equals("CacheAgeSeconds", StringComparison.OrdinalIgnoreCase))).ToList();
            if (ages.Count > 0) page.CacheAge = ages.Select(h => Int(Prop(h, "CacheAgeSeconds"))).Max() ?? 0;
            return page;
        }

        public int? CacheAge;

        public JsonObject Header(int returned)
        {
            var o = new JsonObject { ["environment"] = Host, ["total"] = Total ?? returned, ["returned"] = returned };
            if (CacheAge is { } age) o["cacheAgeSeconds"] = age;
            if (CacheNote(CacheAge) is { } note) o["cacheNote"] = note;
            return o;
        }

        // The next command: more to see (raise --limit, or narrow), else what to do with the list.
        // No --limit asks for every row: a list that still came back shorter was cut by an older oml studio, said so.
        public string More(int? limit, string? narrow, string then)
        {
            if (Total is not { } t || t <= Items.Length) return then;
            if (limit is null)
                return $"{t - Items.Length} more: every row was asked for, but oml studio answered {Items.Length} of {t} (an older oml studio inside Service Studio cuts lists: "
                    + "close Service Studio and start it again with oml studio start)"
                        + (narrow is not null ? $"; meanwhile {narrow}" : "") + ". Then: " + then;
            var how = new List<string> { "leave out --limit for every row" };
            if (narrow is not null) how.Add(narrow);
            return $"{t - Items.Length} more: " + string.Join(", or ", how) + ". Then: " + then;
        }
    }

    // An answer from a list oml studio kept: oml's own publishes make it read again (StudioPublishRecord), but a change
    // made in Service Studio or elsewhere since then is not in it.
    static string? CacheNote(int? age) => age is > 0
        ? $"oml studio kept this list from {age} s ago: a publish or change made outside oml since then is not in it; add --refresh to read it now."
        : null;

    sealed record Status(string? Version, string? ServiceStudio, string? Host, string? User);

    sealed class BridgeError(string message) : Exception(message)
    {
        public string? Next { get; init; }
        public string? MissingTool { get; init; }
        public bool NotRunning { get; init; }
    }

    const string StartIt =
        "Start Service Studio with oml studio start (it loads oml's part for that one Service Studio process; close Service Studio first), sign in to the environment, then run oml studio.";

    sealed class Client : IDisposable
    {
        public readonly string Home, Url;
        readonly string token;
        readonly HttpClient http;
        int id;
        string? session;
        bool initialized;
        string[]? tools;
        Dictionary<string, HashSet<string>>? arguments;
        // --refresh: read tools that take refresh get refresh: true (the lists fetched again, not what oml studio
        // keeps).
        public bool Refresh;
        // The newest publish or deploy oml made (StudioPublishRecord), null when none: oml studio cannot see it, so
        // what it kept from before it is stale. ForgetKept drops that once per run; an older oml studio has its stale
        // answers read again.
        public DateTime? PublishedAt { get; init; }
        bool? forgot;

        Client(string home, string url, string token)
        {
            Home = home;
            Url = url;
            this.token = token;
            http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
            {
                Timeout = TimeSpan.FromSeconds(600)
            };
        }

        public void Dispose() => http.Dispose();

        // oml's data folder for oml studio: %LOCALAPPDATA%\oml-cli\studio (token, config.json, studio.log, downloads).
        public static string HomeFolder() => Locations.StudioHome;

        public static Client Find()
        {
            var home = HomeFolder();
            var tokenFile = Path.Combine(home, "token");
            string token;
            try { token = File.Exists(tokenFile) ? File.ReadAllText(tokenFile).Trim() : ""; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { token = ""; }
            if (token.Length == 0)
                throw new BridgeError(
                    $"oml studio is not running in Service Studio: no token in {tokenFile}. {StartIt}")
                {
                    NotRunning = true,
                    Next = "oml studio start"
                };
            if (token.Any(c => char.IsControl(c) || c > 126))
                throw new BridgeError(
                    $"The token in {tokenFile} has characters a token cannot have. Delete the file and start Service Studio with oml studio start again.")
                { NotRunning = true, Next = "oml studio start" };
            var port = 48720;
            try
            {
                var config = Path.Combine(home, "config.json");
                if (File.Exists(config) && JsonNode.Parse(File.ReadAllText(config)) is JsonObject c
                    && Int(Prop(c, "port")) is { } p)
                    port =
                        p is > 0 and < 65536 ? p : throw new BridgeError($"The port in {config} is not a port number.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }   // an unreadable config.json means the default port
            return new Client(home, $"http://127.0.0.1:{port}/mcp", token)
            {
#if !OML_READONLY
                PublishedAt = StudioPublishRecord.Newest(DateTime.UtcNow)
#endif
            };
        }

        // The add-on's whole status answer (versions, connections, Capabilities), signed in or not.
        public JsonNode? RawStatus()
        {
            var args = new JsonObject();
            if (ProjectSettings.Current.PrefetchPrefix is { Length: > 0 } prefix && Takes("status", "prefetchPrefix"))
                args["prefetchPrefix"] = prefix;
            return Call("studio", "status", args);
        }

        public Status Status() => StatusOf(RawStatus());

        public static Status StatusOf(JsonNode? s)
        {
            var ready =
                (Prop(s, "Connections") as JsonArray)?.OfType<JsonObject>()
                    .FirstOrDefault(c => Prop(c, "Ready") is JsonValue v && v.TryGetValue<bool>(out var b) && b);
            if (ready is null)
                throw new BridgeError(
                    "Service Studio runs with oml studio, but it is not signed in to an environment (or still signing in). Sign in in Service Studio, then run oml studio.")
                { Next = "oml studio", NotRunning = true };
            // OmlStudio: its version (oml's); Bridge: the field an older one (0.20.0 and before) named it.
            var version = Text(s, "OmlStudio") is { Length: > 0 } v1 ? v1 : Text(s, "Bridge");
#if !OML_READONLY
            StudioLaunch.RememberEnvironment(Text(ready, "Host"));   // what a permit's start is checked against (StudioPermit.cs)
#endif
            return new Status(version, Text(s, "ServiceStudio"), Text(ready, "Host"), Text(ready, "User"));
        }

        public string[] ToolNames()
        {
            if (tools is not null) return tools;
            var r = Rpc("tools/list", new JsonObject());
            var list = (Prop(r, "tools") as JsonArray)?.OfType<JsonObject>().ToArray() ?? [];
            arguments = new(StringComparer.Ordinal);
            foreach (var t in list)
                if (Text(t, "name") is { Length: > 0 } name)
                    arguments[name] =
                        (Prop(Prop(t, "inputSchema"), "properties") as JsonObject)?.Select(p => p.Key)
                            .ToHashSet(StringComparer.Ordinal) ?? [];
            return tools = list.Select(t => Text(t, "name")).Where(n => n.Length > 0).ToArray();
        }

        // Whether the tool takes this argument (an older oml studio lacks refresh, modules, elements).
        public bool Takes(string tool, string argument)
        {
            ToolNames();
            return arguments!.TryGetValue(tool, out var names) && names.Contains(argument);
        }

        // One tool call: its text content parsed as JSON. An error result (isError) is its message; an unknown tool is
        // named. With --refresh, refresh: true goes to a tool that takes it. After a publish by oml (PublishedAt), oml
        // studio first drops what it kept from before it (ForgetKept); an older one without forgetKept has an answer
        // older than the publish (its oldest CacheAgeSeconds) read again with refresh: true, and the rest stays kept (a
        // partial answer's next call gets further).
        public JsonNode? Call(string verb, string tool, JsonObject arguments, string? next = null)
        {
#if OML_READONLY
            if (tool is not ("status" or "listApplications" or "listModules" or "downloadModule" or "downloadModules" or "downloadApplication" or "getModuleVersions")) throw new BridgeError("Read-only Studio operation refused.");
#endif
            var read =
                tool != "status" && !arguments.ContainsKey("refresh") && !arguments.ContainsKey("job")
                && Takes(tool, "refresh");
            if (read && Refresh) arguments["refresh"] = true;
            var staleCheck = read && !Refresh && PublishedAt is not null && !ForgetKept();
            var result = Invoke(verb, tool, arguments, next);
            if (staleCheck && OldestAge(result) is { } age && age > (DateTime.UtcNow - PublishedAt!.Value).TotalSeconds)
            {
                var again = (JsonObject)arguments.DeepClone();   // the first request holds arguments (a node has one parent)
                again["refresh"] = true;
                result = Invoke(verb, tool, again, next);
            }
            return result;
        }

        // forgetKept before the newest publish, once per run: true when oml studio dropped what it kept from before it.
        bool ForgetKept()
        {
            if (forgot is { } done) return done;
            forgot = false;
            if (PublishedAt is not { } at || !ToolNames().Contains("forgetKept")) return false;
            try
            {
                Invoke(
                    "studio",
                    "forgetKept",
                    new JsonObject
                    {
                        ["before"] = at.ToString("o", System.Globalization.CultureInfo.InvariantCulture)
                    });
                forgot = true;
            }
            catch (BridgeError e) when (!e.NotRunning && e.MissingTool is null) { }   // the kept list stays; the answer is then read as kept
            return forgot.Value;
        }

        // The oldest CacheAgeSeconds anywhere in an answer (a list, a row's own list), null when it gives none.
        internal static int? OldestAge(JsonNode? node) => node switch
        {
            JsonObject o => o.Select(
                p =>
                    p.Key.Equals("CacheAgeSeconds", StringComparison.OrdinalIgnoreCase) ? Int(p.Value)
                    : OldestAge(p.Value)).Max(),
            JsonArray a => a.Select(OldestAge).Max(),
            _ => null,
        };

        JsonNode? Invoke(string verb, string tool, JsonObject arguments, string? next = null)
        {
            JsonNode? result;
            try { result = Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }); }
            catch (RpcError e) when (e.Code is -32602 or -32601 && !ToolNames().Contains(tool))
            {
                throw new BridgeError(
                    $"oml studio in Service Studio has no tool {tool}, which oml studio {verb} needs: it is older than this oml. Close Service Studio and start it again with oml studio start.")
                { MissingTool = tool, Next = "oml studio start" };
            }
            catch (RpcError e)
            {
                throw new BridgeError($"oml studio refused {tool}: {UserWords(e.Message)}") { Next = next };
            }
            var text =
                string.Join(
                    "\n",
                    (Prop(result, "content") as JsonArray)?.Where(c => Text(c, "type") == "text")
                        .Select(c => Text(c, "text")) ?? []);
            if (Prop(result, "isError") is JsonValue v && v.TryGetValue<bool>(out var isError) && isError)
                throw new BridgeError(
                    text.Length > 0 ? UserWords(text) : $"oml studio's {tool} failed without a message.")
                {
                    Next = next
                };
            if (Prop(result, "structuredContent") is JsonObject structured && text.Length == 0) return structured;
            try { return JsonNode.Parse(text); }
            catch (JsonException) { return JsonValue.Create(text); }
        }

        // A tool that may answer "still running" with a job id (downloadModules, getConsumers and getElementConsumers
        // of several): called again with just the job until it has the result.
        public JsonNode? CallUntilDone(string verb, string tool, JsonObject arguments, string what)
        {
            var result = Call(verb, tool, arguments);
            while (Page.ResultOf(result) is JsonObject r && Text(r, "Job") is { Length: > 0 } job
                && Text(r, "Status") is "Downloading" or "Searching" or "Waiting")
            {
                TerminalProgress.Message(
                    $"{what}: {Text(r, "Done")} of {Text(r, "Of")} after {Text(r, "Seconds")} s...");
                result = Call(verb, tool, new JsonObject { ["job"] = job });
            }
            return result;
        }

        JsonNode? Rpc(string method, JsonObject parameters)
        {
            if (!initialized && method != "initialize")
            {
                initialized = true;
                Rpc("initialize", new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject
                    {
                        ["name"] = "oml",
                        ["version"] = typeof(StudioBridge).Assembly.GetName().Version?.ToString(3) ?? "0"
                    },
                });
                try
                {
                    Notify("notifications/initialized");
                }
                catch (Exception e) when (e is HttpRequestException
                    or TaskCanceledException)
                { }   // a notification has no answer; the next call reports a dead server
            }
            var requestId = ++id;
            var body = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = requestId,
                ["method"] = method,
                ["params"] = parameters
            };
            using var response = Send(body);
            if (response.Headers.TryGetValues("Mcp-Session-Id", out var ids)) session ??= ids.FirstOrDefault();
            var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var message = Message(text, response.Content.Headers.ContentType?.MediaType, requestId);
            if (Prop(message, "error") is JsonObject error)
                throw new RpcError(Text(error, "message"), Int(Prop(error, "code")) ?? 0);
            return Prop(message, "result");
        }

        void Notify(string method)
        {
            using var _ = Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method });
        }

        HttpResponseMessage Send(JsonObject body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Url)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            if (session is not null) request.Headers.Add("Mcp-Session-Id", session);
            HttpResponseMessage response;
            try { response = http.Send(request); }
            catch (Exception e) when (e is HttpRequestException or IOException)
            {
                throw new BridgeError(
                    $"oml studio does not answer on {Url}: Service Studio is not running with it. {StartIt}")
                {
                    NotRunning = true,
                    Next = "oml studio start"
                };
            }
            catch (TaskCanceledException)
            {
                throw new BridgeError(
                    $"oml studio on {Url} did not answer within {http.Timeout.TotalMinutes:0} minutes. Check Service Studio (a dialog may be waiting), then try again.");
            }
            var code = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                response.Dispose();
                throw new BridgeError(
                    $"oml studio on {Url} refused the token in {Path.Combine(Home, "token")}: that Service Studio was started with another token (or another data folder). Close Service Studio and start it again with oml studio start.")
                { NotRunning = true, Next = "oml studio start" };
            }
            if (code is not (>= 200 and < 300))
            {
                response.Dispose();
                throw new BridgeError(
                    $"oml studio on {Url} answered HTTP {code}. Check that the port is oml studio's (oml studio) and see studio.log in {Home}.");
            }
            return response;
        }

        // A JSON body, or server-sent events: the "data:" message with our id (else the last one).
        static JsonNode? Message(string text, string? mediaType, int requestId)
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
                        if (Int(Prop(node, "id")) == requestId) return node;
                        if (Prop(node, "result") is not null || Prop(node, "error") is not null) last = node;
                    }
                }
                return last ?? throw new JsonException("no message");
            }
            return JsonNode.Parse(text);
        }
    }

    sealed class RpcError(string message, int code) : Exception(message)
    {
        public int Code { get; } = code;
    }
}
