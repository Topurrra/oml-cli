using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Core.Commands;
using OmlCli.Core.Packaging;
using OmlCli.Shared;
using OmlCli.Shared.Studio;
using OmlCli.Shared.Terminal;

namespace OmlCli.Core.StudioLink;

// The HTTP side of the client: the session token, the tool list and one JSON-RPC call.
static partial class Studio
{
    internal static string? token;
    static string? serverLine;          // the first line of the server's instructions: "Service Studio <v>, MCP contract <N>." (none on contract 1)
    static HashSet<string>? toolNames;  // from tools/list, once per run
    static bool supportsProducers;
    static string? sessionUrl;          // the address token, serverLine and toolNames belong to

    // A long-lived process (mcp, dashboard, warm worker) can switch project profile, and with it the Studio address: what
    // was learned from the old server must not be used on the new one.
    internal static void ForgetOtherServer()
    {
        if (sessionUrl == Url) return;
        sessionUrl = Url;
        token = null;
        serverLine = null;
        toolContract = null;
        toolNames = null;
        supportsProducers = false;
    }

    // The highest contract covered by the client tests. A newer one adds a warning.
    internal const int MaxTestedContract = 5;

    static int? toolContract;           // "This server speaks MCP contract N" from the createSessionToken description

    // The tool rows as they came; remembers the contract number the createSessionToken description states.
    static JsonArray ReadToolList(JsonArray tools)
    {
        supportsProducers = tools.Any(t => t?["name"]?.GetValue<string>() == "refreshReferences"
            && t["inputSchema"]?["properties"]?["input"]?["properties"]?["producers"] is JsonObject);
        foreach (var t in tools)
            if (t?["name"]?.GetValue<string>() == "createSessionToken"
                && ContractNumber(t["description"]?.GetValue<string>()) is { } n)
                toolContract = n;
        return tools;
    }

    // N from "... MCP contract N ..."; null when the text has none.
    internal static int? ContractNumber(string? text) =>
        text is not null
        && System.Text.RegularExpressions.Regex.Match(text, @"MCP contract (\d+)") is { Success: true } m
        && int.TryParse(m.Groups[1].ValueSpan, out var n) ? n : null;

    // The contract Service Studio reported (server instructions first, else the tool description) and, when it is above
    // what oml is tested on, a warning. Uses only what Connect and Has already read.
    internal static (int? Contract, string? Warning) ContractInfo()
    {
        return ContractInfo(ContractNumber(serverLine) ?? toolContract);
    }

    internal static (int? Contract, string? Warning) ContractInfo(int? n)
    {
        return (n, n > MaxTestedContract
            ? $"Service Studio speaks MCP contract {n}; oml was tested up to contract {MaxTestedContract}. Run: oml doctor --selftest, and report any problem."
            : null);
    }

    static bool Has(string tool)
    {
        ForgetOtherServer();
        if (toolNames is null)
            try
            {
                toolNames =
                    ((Rpc("tools/list", new JsonObject())["tools"] is JsonArray tools ? ReadToolList(tools) : new()))
                        .Select(t => t?["name"]?.GetValue<string>()).OfType<string>().ToHashSet();
            }
            catch (CliError) { toolNames = []; }   // no tool list: behave as the early builds (listApps)
        return toolNames.Contains(tool);
    }

    // The open modules as {"apps": [...]}. Service Studio 11.55.98.65437 and later replaced listApps with
    // listOpenModules (rows under "modules", one per open tab); the rows have the same fields, so the rest of oml reads
    // them the same way. Contract 1 builds can also list loaded references (isReference: true, isOpen: false): every
    // reader here takes open rows only, and StudioGuards.FindApp skips reference rows. Modules are still addressed by
    // name: SameNameRefusal refuses a name open in two tabs.
    static JsonObject ListApps()
    {
        var rows =
            Has("listOpenModules") ? Call("listOpenModules", input: null)["modules"]
            : Call("listApps", input: null)["apps"];
        return new JsonObject { ["apps"] = rows?.DeepClone() ?? new JsonArray() };
    }

    static void Connect()
    {
        ForgetOtherServer();
        if (token is not null) return;
        try
        {
            var init = Rpc("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "oml-cli", ["version"] = "1" },
            });
            serverLine =
                init["instructions"]?.GetValue<string>()?.Split('\n')[0].Trim() is { Length: > 0 } line
                && line.Contains("MCP contract") ? line : null;
        }
        catch (HttpRequestException e)
        {
            throw new CliError(
                $"Service Studio's MCP server is not reachable at {Url} ({e.Message}). Open a module in Service Studio, " +
                               "then Edit > MCP Server > Start MCP server. For another port run: oml config set outsystems.mcpServer http://127.0.0.1:<port>/mcp", 2);
        }
        Notify("notifications/initialized");
        token = File.Exists(TokenFile) ? File.ReadAllText(TokenFile).Trim() : null;
        if (string.IsNullOrEmpty(token)) NewToken();
    }

    // Service Studio shows the user an approval dialog naming this client; the call returns once they answer.
    static void NewToken()
    {
        Console.Error.WriteLine(ApprovalNeededLine(ApprovalWait));
        var result = Rpc("tools/call", new JsonObject
        {
            ["name"] = "createSessionToken",
            ["arguments"] = new JsonObject { ["clientName"] = "oml-cli" },
        });
        if (result["isError"]?.GetValue<bool>() == true)
            throw new CliError(ApprovalFailure(Text(result)), 2);
        token = Text(result).Trim();
        Directory.CreateDirectory(Path.GetDirectoryName(TokenFile)!);
        File.WriteAllText(TokenFile, token);
    }

    // Every tool but listApps and listOpenModules wraps its arguments in "input"; every tool takes the token.
    static JsonNode Call(string tool, JsonObject? input, bool retried = false)
    {
        var args = new JsonObject { ["sessionToken"] = token };
        if (input is not null) args["input"] = input;
        JsonNode result;
        try { result = Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = args }); }
        catch (CliError e) when (!retried && e.Kind == CliErrorKind.StudioStaleToken)
        {
            NewToken(); // stale after a Service Studio restart or a revoke; ask once, never loop
            return Call(tool, input, retried: true);
        }
        if (result["isError"]?.GetValue<bool>() == true)
        {
            var message = Text(result);
            var kind = StudioGuards.Classify(message);
            if (StudioToolErrors.Explain(tool, message, StudioSettings.Current) is { } explained)
                throw Explained(tool, explained, kind);
            throw new StudioToolError(tool, message + (
                message.Contains("MODULE_AMBIGUOUS")
                    ? " Close the other tabs of that module in Service Studio, then run again." :
                message.Contains("ENVIRONMENT_REQUIRED")
                    ? " Pass --environment <host>, one of the environments the message names." : ""), kind);
        }
        if (result["structuredContent"] is { } structured) return structured;
        var text = Text(result);
        try { return JsonNode.Parse(text) ?? new JsonObject(); }
        catch (JsonException) { throw new CliError($"{tool} returned text instead of JSON: {text}", 2); }
    }

    // StudioToolErrors keeps the "<tool>: " prefix on a tool's own failure (OML_TOOL_VERB_FAILURE), so a caller that
    // reads a refused query still gets a StudioToolError; its other explanations are plain errors.
    static CliError Explained(string tool, string explained, CliErrorKind kind) =>
        explained.StartsWith(tool + ": ", StringComparison.Ordinal)
            ? new StudioToolError(tool, explained[(tool.Length + 2)..], kind)
            : new CliError(explained, 2, kind);

    // A read outside an edit session (runQuery, getValidationMessages). The first read after openModule or
    // endOmlEditSession writes a new snapshot of the module (<runId>-in.oml) and deletes the previous one, so reads
    // fired at that moment (parallel oml query --live) can fail with "OML not found: ...-in.oml" or "Could not find
    // file '...-in.oml'". Such a read passes when run again: try it once more after a short, random wait.
    static JsonNode LiveRead(string tool, JsonObject input)
    {
        try { return Call(tool, (JsonObject)input.DeepClone()); }
        catch (CliError e) when (e.Kind == CliErrorKind.StudioSnapshotRace)
        {
            Thread.Sleep(500 + Random.Shared.Next(1000));
            return Call(tool, (JsonObject)input.DeepClone());
        }
    }

    static string Text(JsonNode result) =>
        string.Concat((result["content"] as JsonArray ?? new()).Select(c => c?["text"]?.GetValue<string>()));

    static JsonNode Rpc(string method, JsonObject parameters)
    {
        var tool = method == "tools/call" ? parameters["name"]?.GetValue<string>() : null;
        var response =
            Post(
                new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++nextId, ["method"] = method, ["params"] = parameters },
                tool ?? method,
                WaitFor(tool));
        if (response?["error"] is { } error)
        {
            var message = error["message"]?.ToString() ?? error.ToJsonString();
            var kind = StudioGuards.Classify(message);
            if (tool is not null && StudioToolErrors.Explain(tool, message, StudioSettings.Current) is { } explained)
                throw Explained(tool, explained, kind);
            // -32601/-32602: unknown method or tool; it may have been renamed or removed in this release.
            var unknown = error["code"]?.ToString() is "-32601" or "-32602" && kind != CliErrorKind.StudioStaleToken;
            if (tool is not null && unknown)
                throw new CliError(
                    $"Service Studio does not accept the tool '{tool}' ({message}); it may have been renamed or removed in this release.",
                    2,
                    kind);
            throw tool is not null
                ? new StudioToolError(tool, message, kind)
                : new CliError($"{method}: {message}", 2, kind);
        }
        return response?["result"] ?? throw new CliError($"{method}: empty response", 2);
    }

    static void Notify(string method) =>
        Post(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method }, method, WaitFor(null));

    // How long oml waits for one call: Service Studio's own timeout for the tool (Settings.xml, else 120 s read / 300 s
    // write) plus a grace, so Service Studio's OML_TOOL_TIMEOUT answer arrives before oml gives up.
    static TimeSpan WaitFor(string? tool) =>
        tool == "createSessionToken" ? ApprovalWait : StudioSettings.Current.WaitFor(tool ?? "");

    // The endpoint wants both content types and answers JSON or SSE ("data: {...}" lines).
    static JsonNode? Post(JsonObject body, string what, TimeSpan wait)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var limit = callTimeout ?? wait;
        using var cts = new CancellationTokenSource(limit);
        HttpResponseMessage? response = null;
        string text;
        try
        {
            response = Http.Send(request, cts.Token);
            text = response.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            response?.Dispose();
            var own = callTimeout is null && what != "createSessionToken"
                ? $" (its own timeout of {StudioSettings.Current.TimeoutOf(what)} s plus {StudioSettings.GraceSeconds} s)" : "";
            throw new CliError($"Service Studio did not answer {what} within {(int)limit.TotalSeconds} s{own}. " +
                               "It may be stuck or waiting for you in a dialog. Answer any dialog in Service Studio, then run the same command again.", 2);
        }
        using var _ = response;
        var json = text.TrimStart().StartsWith('{') ? text
            : string.Join(
                "",
                text.Split('\n').Where(l => l.StartsWith("data:", StringComparison.Ordinal))
                    .Select(l => l[5..].Trim()));
        if (!response.IsSuccessStatusCode && !json.TrimStart().StartsWith('{'))
            throw new CliError(
                $"HTTP {(int)response.StatusCode} {response.ReasonPhrase} from {Url}: {text}", 2, StudioGuards.Classify(text));
        return json.Length == 0 ? null : JsonNode.Parse(json);
    }
}
