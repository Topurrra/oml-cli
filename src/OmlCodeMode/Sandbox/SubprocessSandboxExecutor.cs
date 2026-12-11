using System.Text;
using System.Text.Json;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;

namespace OmlCodeMode.Sandbox;

/// <summary>
/// Out-of-process framed NDJSON sandbox executor speaking the OmlCodeMode NDJSON v1 protocol
/// (implemented by sandbox/sandbox_runner.py: op = run | call | call_batch | search | describe | log | done).
/// Note: Distinct from codemode-runtime 0.5.0's bootstrap init/ready/step/state protocol.
/// Kills child process tree immediately on timeout, cancellation, or policy pause.
/// Guests start through <see cref="GuestLauncher"/>: confined by a Job Object and an AppContainer or low-integrity
/// token on Windows when isolation options are given (codemode.json: sandbox.isolation, default auto).
/// </summary>
public sealed class SubprocessSandboxExecutor : ISandboxExecutor
{
    private readonly GuestLauncher _launcher;
    private readonly int _timeoutMs;

    /// <param name="isolation">Guest confinement; <c>null</c> keeps the pre-C1 plain child process (codemode.json
    /// defaults to auto).</param>
    public SubprocessSandboxExecutor(
        string executable,
        string[]? arguments = null,
        string? workingDir = null,
        int timeoutMs = 30_000,
        GuestIsolationOptions? isolation = null,
        bool cleanEnv = false,
        string[]? cleanEnvAllow = null)
    {
        _launcher = new GuestLauncher(executable, arguments, workingDir, isolation, cleanEnv, cleanEnvAllow);
        _timeoutMs = Math.Max(200, timeoutMs);
    }

    /// <summary>The isolation level guests run at (off, job, appcontainer).</summary>
    public string IsolationLevel => _launcher.Level;

    public async Task<SandboxRunResult> ExecuteAsync(string code, IHostGateway gateway, CancellationToken ct = default)
    {
        IGuestProcess guest;
        try
        {
            guest = _launcher.Start();
        }
        catch (Exception ex)
        {
            return new SandboxRunResult(false, null, "", StartError(ex));
        }

        using (guest)
        {
            return await GuestSession.RunAsync(guest, code, gateway, _timeoutMs, ct);
        }
    }

    internal static ExecutionError StartError(Exception ex) => ex switch
    {
        CodemodeException ce when ce.Type == "ConfigError" => new ExecutionError(
            "SandboxIsolationUnavailable", ce.Message, ce.Hint),
        CodemodeException ce => new ExecutionError("ExecutorStartFailed", ce.Message, ce.Hint),
        _ => new ExecutionError(
            "ExecutorStartFailed", ex.Message, "Check sandbox.executable and sandbox.arguments in codemode.json."),
    };

    public static async Task<SandboxRunResult> RunProtocolLoopAsync(
        TextReader childOut,
        TextWriter childIn,
        IHostGateway gateway,
        CancellationToken ct = default)
    {
        var logs = new StringBuilder();

        while (true)
        {
            var line = await childOut.ReadLineAsync(ct);
            if (line is null)
            {
                return new SandboxRunResult(
                    false,
                    null,
                    logs.ToString(),
                    new ExecutionError("SandboxCrashed", "Sandbox closed stdout before sending 'done'."));
            }

            if (string.IsNullOrWhiteSpace(line)) continue;

            using var doc = JsonDocument.Parse(line, GuestJson.ParseOptions);
            var root = doc.RootElement;
            var op = root.TryGetProperty("op", out var opProp) ? opProp.GetString() ?? "" : "";
            var id =
                root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number
                ? idProp.GetInt32() : 0;

            switch (op)
            {
                case "log":
                    {
                        var text = root.TryGetProperty("text", out var tp) ? tp.GetString() ?? "" : "";
                        logs.Append(text);
                        gateway.Log(text);
                        break;
                    }

                case "call":
                    {
                        var tool = root.TryGetProperty("tool", out var tProp) ? tProp.GetString() ?? "" : "";
                        var argsJson = root.TryGetProperty("args", out var aProp) ? aProp.GetRawText() : "{}";
                        try
                        {
                            var resultJson = await gateway.CallToolAsync(tool, argsJson, ct);
                            await childIn.WriteLineAsync(BuildReplyOkJson(id, resultJson).AsMemory(), ct);
                        }
                        catch (ToolFailureException tf)
                        {
                            await childIn.WriteLineAsync(
                                BuildReplyError(id, tf.Kind, tf.Detail, tf.Hint).AsMemory(), ct);
                        }

                        await childIn.FlushAsync(ct);
                        break;
                    }

                case "call_batch":
                    {
                        var calls = new List<(string ToolPath, string ArgsJson)>();
                        if (root.TryGetProperty("calls", out var cProp) && cProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in cProp.EnumerateArray())
                            {
                                var tool = item.TryGetProperty("tool", out var tp) ? tp.GetString() ?? "" : "";
                                var argsJson = item.TryGetProperty("args", out var ap) ? ap.GetRawText() : "{}";
                                calls.Add((tool, argsJson));
                            }
                        }

                        var results = await gateway.CallBatchAsync(calls, ct);
                        await childIn.WriteLineAsync(BuildBatchReplyOkJson(id, results).AsMemory(), ct);
                        await childIn.FlushAsync(ct);
                        break;
                    }

                case "search":
                    {
                        var query = root.TryGetProperty("query", out var qp) ? qp.GetString() ?? "" : "";
                        var ns =
                            root.TryGetProperty("namespace", out var np) && np.ValueKind == JsonValueKind.String
                            ? np.GetString() : null;
                        var limit =
                            root.TryGetProperty("limit", out var lp) && lp.ValueKind == JsonValueKind.Number
                            ? lp.GetInt32() : 20;
                        var hits = gateway.SearchTools(query, ns, limit);
                        await childIn.WriteLineAsync(BuildSearchReply(id, hits).AsMemory(), ct);
                        await childIn.FlushAsync(ct);
                        break;
                    }

                case "describe":
                    {
                        var target = root.TryGetProperty("target", out var tp) ? tp.GetString() ?? "" : "";
                        var desc = gateway.DescribeTool(target);
                        if (desc is null)
                        {
                            await childIn.WriteLineAsync(
                                BuildReplyError(id, "UnknownTool", $"Tool '{target}' not found.", null).AsMemory(), ct);
                        }
                        else
                        {
                            await childIn.WriteLineAsync(BuildDescribeReply(id, desc).AsMemory(), ct);
                        }

                        await childIn.FlushAsync(ct);
                        break;
                    }

                case "done":
                    {
                        var ok = !root.TryGetProperty("ok", out var okProp) || okProp.ValueKind != JsonValueKind.False;
                        var report =
                            root.TryGetProperty("report", out var repProp) && repProp.ValueKind == JsonValueKind.Object
                            ? repProp.GetRawText() : null;
                        if (ok)
                        {
                            var resJson = root.TryGetProperty("result", out var rp) ? rp.GetRawText() : "null";
                            return new SandboxRunResult(true, resJson, logs.ToString(), ReportJson: report);
                        }

                        ExecutionError err;
                        if (root.TryGetProperty("error", out var ep) && ep.ValueKind == JsonValueKind.Object)
                        {
                            err = new ExecutionError(
                                ep.TryGetProperty("type", out var et) ? et.GetString() ?? "Error" : "Error",
                                ep.TryGetProperty("message", out var em) ? em.GetString() ?? "Failed" : "Failed",
                                ep.TryGetProperty("hint", out var eh) ? eh.GetString() : null,
                                ep.TryGetProperty("traceback", out var eb) ? eb.GetString() : null);
                        }
                        else
                        {
                            err = new ExecutionError("Error", "Sandbox reported failure.");
                        }

                        return new SandboxRunResult(false, null, logs.ToString(), err, ReportJson: report);
                    }

                default:
                    return new SandboxRunResult(
                        false,
                        null,
                        logs.ToString(),
                        new ExecutionError("ProtocolError", $"Unknown sandbox op '{op}'."));
            }
        }
    }

    internal static string BuildRunFrame(
        string code, IReadOnlyList<GuestHelper>? helpers = null, string? argsJson = null, string? contextJson = null)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, GuestJson.WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("op", "run");
            w.WriteString("code", code);
            if (!string.IsNullOrEmpty(argsJson) && argsJson != "{}")
            {
                w.WritePropertyName("args");
                using var argsDoc = JsonDocument.Parse(argsJson, GuestJson.ParseOptions);
                argsDoc.RootElement.WriteTo(w);
            }

            if (!string.IsNullOrEmpty(contextJson))
            {
                w.WritePropertyName("ctx");
                using var ctxDoc = JsonDocument.Parse(contextJson, GuestJson.ParseOptions);
                ctxDoc.RootElement.WriteTo(w);
            }

            if (helpers is { Count: > 0 })
                WriteHelpers(w, helpers);

            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>
    /// The frame that hands a warm guest its helper modules before any run (see sandbox_runner.py, op "preload"). The
    /// guest compiles and runs them then and keeps them; a later run frame names each helper with the same name and
    /// sha256 and the guest reuses the module. </summary>
    internal static string BuildPreloadFrame(IReadOnlyList<GuestHelper> helpers)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, GuestJson.WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("op", "preload");
            WriteHelpers(w, helpers);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteHelpers(Utf8JsonWriter w, IReadOnlyList<GuestHelper> helpers)
    {
        w.WriteStartArray("helpers");
        foreach (var h in helpers)
        {
            w.WriteStartObject();
            w.WriteString("name", h.Name);
            w.WriteString("sha256", h.Sha256);
            w.WriteString("source", h.Source);
            w.WriteEndObject();
        }

        w.WriteEndArray();
    }

    private static string BuildBatchReplyOkJson(int id, BatchCallOutcome[] outcomes)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, GuestJson.WriterOptions))
        {
            w.WriteStartObject();
            w.WriteNumber("id", id);
            w.WriteBoolean("ok", true);
            w.WriteStartArray("results");
            foreach (var item in outcomes)
            {
                w.WriteStartObject();
                w.WriteBoolean("ok", item.Ok);
                if (item.Ok)
                {
                    w.WritePropertyName("value");
                    var raw = item.ResultJson;
                    using var doc =
                        string.IsNullOrWhiteSpace(raw) ? JsonDocument.Parse("null")
                        : JsonDocument.Parse(raw, GuestJson.ParseOptions);
                    doc.RootElement.WriteTo(w);
                }
                else
                {
                    w.WriteStartObject("error");
                    w.WriteString("type", item.Error?.Type ?? "ToolError");
                    w.WriteString("message", item.Error?.Message ?? "Failed");
                    if (!string.IsNullOrEmpty(item.Error?.Hint))
                        w.WriteString("hint", item.Error.Hint);
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildReplyOkJson(int id, string rawJson)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, GuestJson.WriterOptions))
        {
            w.WriteStartObject();
            w.WriteNumber("id", id);
            w.WriteBoolean("ok", true);
            w.WritePropertyName("result");
            using var doc =
                string.IsNullOrWhiteSpace(rawJson) ? JsonDocument.Parse("null")
                : JsonDocument.Parse(rawJson, GuestJson.ParseOptions);
            doc.RootElement.WriteTo(w);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildReplyError(int id, string type, string message, string? hint)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, GuestJson.WriterOptions))
        {
            w.WriteStartObject();
            w.WriteNumber("id", id);
            w.WriteBoolean("ok", false);
            w.WriteStartObject("error");
            w.WriteString("type", type);
            w.WriteString("message", message);
            if (!string.IsNullOrEmpty(hint)) w.WriteString("hint", hint);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildSearchReply(int id, IReadOnlyList<ToolDescriptor> tools)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, GuestJson.WriterOptions))
        {
            w.WriteStartObject();
            w.WriteNumber("id", id);
            w.WriteBoolean("ok", true);
            w.WriteStartArray("result");
            foreach (var t in tools)
            {
                w.WriteStartObject();
                w.WriteString("path", t.Path);
                w.WriteString("signature", t.Signature);
                w.WriteString("description", t.Description);
                w.WriteString("policy", t.PolicyHint);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildDescribeReply(int id, ToolDescriptor t)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, GuestJson.WriterOptions))
        {
            w.WriteStartObject();
            w.WriteNumber("id", id);
            w.WriteBoolean("ok", true);
            w.WriteStartObject("result");
            w.WriteString("path", t.Path);
            w.WriteString("signature", t.Signature);
            w.WriteString("description", t.Description);
            w.WriteString("policy", t.PolicyHint);
            OmlCodeMode.Runtime.ToolCatalog.WriteDescribeExtras(w, t);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
