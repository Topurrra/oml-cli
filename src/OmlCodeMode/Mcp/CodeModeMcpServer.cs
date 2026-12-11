using System.Text;
using System.Text.Json;
using OmlCodeMode.Models;
using OmlCodeMode.Runtime;

namespace OmlCodeMode.Mcp;

/// <summary>
/// Two-tool MCP stdio server: 'execute(code)' and the read-only 'search_tools(query, namespace, limit, detail)'.
/// Approving paused executions is strictly prohibited over MCP and requires a human at a terminal.
/// </summary>
public static class CodeModeMcpServer
{
    public static async Task RunStdioAsync(
        CodeModeRuntime runtime,
        TextReader input,
        TextWriter output,
        CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(ct);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var hasId = root.TryGetProperty("id", out var idElem);
            var method = root.TryGetProperty("method", out var mp) ? mp.GetString() ?? "" : "";

            if (!hasId || method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                continue;
            }

            string responseJson;
            try
            {
                responseJson = method switch
                {
                    "initialize" => BuildInitialize(idElem),
                    "ping" => BuildSimpleOk(idElem, "{}"),
                    "tools/list" => BuildToolsList(idElem),
                    "tools/call" => await HandleToolCallAsync(idElem, root, runtime, ct),
                    _ => BuildRpcError(idElem, -32601, $"Method not found: {method}"),
                };
            }
            catch (Exception ex)
            {
                responseJson = BuildRpcError(idElem, -32603, ex.Message);
            }

            await output.WriteLineAsync(responseJson.AsMemory(), ct);
            await output.FlushAsync(ct);
        }
    }

    private static string BuildInitialize(JsonElement idElem)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            idElem.WriteTo(w);
            w.WriteStartObject("result");
            w.WriteString("protocolVersion", "2024-11-05");
            w.WriteStartObject("capabilities");
            w.WriteStartObject("tools");
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteStartObject("serverInfo");
            w.WriteString("name", "OmlCodeMode");
            w.WriteString("version", "0.2.0");
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildToolsList(JsonElement idElem)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            idElem.WriteTo(w);
            w.WriteStartObject("result");
            w.WriteStartArray("tools");

            w.WriteStartObject();
            w.WriteString("name", "execute");
            w.WriteString("description", "Execute a policy-gated code-mode program on the host gateway.");
            w.WriteStartObject("inputSchema");
            w.WriteString("type", "object");
            w.WriteStartObject("properties");
            w.WriteStartObject("code");
            w.WriteString("type", "string");
            w.WriteString("description", "Program code to execute through the policy gateway.");
            w.WriteEndObject();
            w.WriteStartObject("maxCalls");
            w.WriteString("type", "integer");
            w.WriteString("description", "Optional tool-call cap.");
            w.WriteEndObject();
            w.WriteStartObject("args");
            w.WriteString("type", "object");
            w.WriteString(
                "description",
                "Optional typed program arguments: the program sees them as the dict `args` (empty when omitted). Recorded in the run's log; approve and verify reuse them.");
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteStartArray("required");
            w.WriteStringValue("code");
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();

            w.WriteStartObject();
            w.WriteString("name", "search_tools");
            w.WriteString(
                "description",
                "Find tools without loading every schema: detail 'names' lists paths, 'summary' adds typed signature and one line, 'full' adds the JSON Schema and Python stub.");
            w.WriteStartObject("inputSchema");
            w.WriteString("type", "object");
            w.WriteStartObject("properties");
            w.WriteStartObject("query");
            w.WriteString("type", "string");
            w.WriteString(
                "description", "Words that must all appear in the tool path or description. Empty lists all.");
            w.WriteEndObject();
            w.WriteStartObject("namespace");
            w.WriteString("type", "string");
            w.WriteString("description", "Limit to one namespace.");
            w.WriteEndObject();
            w.WriteStartObject("limit");
            w.WriteString("type", "integer");
            w.WriteString("description", "Maximum results (1-200, default 20).");
            w.WriteEndObject();
            w.WriteStartObject("detail");
            w.WriteString("type", "string");
            w.WriteStartArray("enum");
            w.WriteStringValue("names");
            w.WriteStringValue("summary");
            w.WriteStringValue("full");
            w.WriteEndArray();
            w.WriteString("description", "How much of each tool to return (default summary).");
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();

            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildTextResult(JsonElement idElem, string text, bool isError)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            idElem.WriteTo(w);
            w.WriteStartObject("result");
            w.WriteBoolean("isError", isError);
            w.WriteStartArray("content");
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", text);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string HandleSearchTools(JsonElement idElem, JsonElement prms, CodeModeRuntime runtime)
    {
        var args = prms.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
        string? Str(string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v)
                && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var query = Str("query");
        var ns = Str("namespace");
        var limit =
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty("limit", out var lp)
            && lp.ValueKind == JsonValueKind.Number && lp.TryGetInt32(out var l) ? l : 20;
        var detailText = Str("detail");
        var detail = ToolDetail.Summary;
        if (detailText is not null && !ToolCatalog.TryParseDetail(detailText, out detail))
        {
            return BuildTextResult(idElem, $"detail must be 'names', 'summary' or 'full', not '{detailText}'.", true);
        }

        try
        {
            var tools = runtime.SearchTools(query, ns, limit);
            return BuildTextResult(idElem, ToolCatalog.RenderJson(tools, detail), false);
        }
        catch (Errors.CodemodeException ex)
        {
            return BuildTextResult(idElem, ex.Message, true);
        }
    }

    private static async Task<string> HandleToolCallAsync(
        JsonElement idElem,
        JsonElement root,
        CodeModeRuntime runtime,
        CancellationToken ct)
    {
        if (!root.TryGetProperty("params", out var prms) ||
            !prms.TryGetProperty("name", out var nameProp))
        {
            return BuildRpcError(idElem, -32602, "Missing params.name.");
        }

        var toolName = nameProp.GetString() ?? "";
        if (string.Equals(toolName, "search_tools", StringComparison.Ordinal))
        {
            return HandleSearchTools(idElem, prms, runtime);
        }

        if (!string.Equals(toolName, "execute", StringComparison.Ordinal))
        {
            return BuildRpcError(
                idElem, -32602, $"Unknown MCP tool '{toolName}'. Only 'execute' and 'search_tools' are exposed.");
        }

        if (!prms.TryGetProperty("arguments", out var args) ||
            !args.TryGetProperty("code", out var codeProp) ||
            codeProp.ValueKind != JsonValueKind.String)
        {
            return BuildRpcError(idElem, -32602, "execute requires arguments.code (string).");
        }

        var code = codeProp.GetString() ?? "";
        var maxCalls = args.TryGetProperty("maxCalls", out var mcProp) && mcProp.ValueKind == JsonValueKind.Number
            ? mcProp.GetInt32()
            : 100;

        string? programArgs = null;
        if (args.TryGetProperty("args", out var argsProp) && argsProp.ValueKind != JsonValueKind.Null
            && argsProp.ValueKind != JsonValueKind.Undefined)
        {
            if (argsProp.ValueKind != JsonValueKind.Object)
            {
                return BuildTextResult(idElem, "execute arguments.args must be a JSON object.", true);
            }

            programArgs = argsProp.GetRawText();
        }

        ExecutionOutcome outcome;
        try
        {
            outcome =
                await runtime.ExecuteAsync(
                    code, new ExecuteOptions(AgentName: "mcp", MaxCalls: maxCalls, ArgsJson: programArgs), ct);
        }
        catch (Errors.CodemodeException ex) when (ex.Type == "UsageError")
        {
            return BuildTextResult(idElem, ex.Message + (string.IsNullOrEmpty(ex.Hint) ? "" : " " + ex.Hint), true);
        }

        var outcomeJson = SerializeOutcomeJson(outcome);
        var isErr = outcome.Status is ExecutionStatus.Error or ExecutionStatus.Rejected;

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            idElem.WriteTo(w);
            w.WriteStartObject("result");
            w.WriteBoolean("isError", isErr);
            w.WriteStartArray("content");
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", outcomeJson);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SerializeOutcomeJson(ExecutionOutcome o)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("status", o.Status);
            w.WriteString("executionId", o.ExecutionId);
            if (o.ResultJson is not null)
            {
                w.WritePropertyName("result");
                try
                {
                    using var doc = JsonDocument.Parse(o.ResultJson);
                    doc.RootElement.WriteTo(w);
                }
                catch
                {
                    w.WriteStringValue(o.ResultJson);
                }
            }

            if (o.ResultRepr is not null) w.WriteString("resultRepr", o.ResultRepr);
            if (o.ResultIsRepr) w.WriteBoolean("resultIsRepr", true);
            if (o.SessionJson is not null)
            {
                w.WritePropertyName("session");
                w.WriteRawValue(o.SessionJson);
            }

            if (o.VariablesJson is not null)
            {
                w.WritePropertyName("variables");
                w.WriteRawValue(o.VariablesJson);
            }

            if (o.VariableReprsJson is not null)
            {
                w.WritePropertyName("variableReprs");
                w.WriteRawValue(o.VariableReprsJson);
            }

            if (o.VariablesOmitted is { Length: > 0 })
            {
                w.WriteStartArray("variablesOmitted");
                foreach (var v in o.VariablesOmitted)
                {
                    w.WriteStartObject();
                    w.WriteString("name", v.Name);
                    w.WriteNumber("chars", v.Chars);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
            }

            if (o.Notes is { Length: > 0 })
            {
                w.WriteStartArray("notes");
                foreach (var note in o.Notes) w.WriteStringValue(note);
                w.WriteEndArray();
            }

            if (o.Pending is { Length: > 0 })
            {
                w.WriteStartArray("pending");
                foreach (var p in o.Pending)
                {
                    w.WriteStartObject();
                    w.WriteNumber("seq", p.Seq);
                    w.WriteString("tool", p.Tool);
                    w.WriteString("rule", p.Rule);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }

            if (o.Error is not null)
            {
                w.WriteStartObject("error");
                w.WriteString("type", o.Error.Type);
                w.WriteString("message", o.Error.Message);
                if (o.Error.Hint is not null) w.WriteString("hint", o.Error.Hint);
                w.WriteEndObject();
            }

            if (!string.IsNullOrEmpty(o.Hint)) w.WriteString("hint", o.Hint);
            if (o.Stats?.Isolation is { } isolation)
            {
                w.WriteStartObject("stats");
                w.WriteString("isolation", isolation);
                w.WriteEndObject();
            }

            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildSimpleOk(JsonElement idElem, string rawResult) =>
        $"{{\"jsonrpc\":\"2.0\",\"id\":{idElem.GetRawText()},\"result\":{rawResult}}}";

    private static string BuildRpcError(JsonElement idElem, int code, string msg)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            idElem.WriteTo(w);
            w.WriteStartObject("error");
            w.WriteNumber("code", code);
            w.WriteString("message", msg);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
