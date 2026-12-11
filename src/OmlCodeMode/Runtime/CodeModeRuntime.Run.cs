using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OmlCodeMode.Connectors;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Policy;
using OmlCodeMode.Records;
using OmlCodeMode.Sandbox;
using OmlCodeMode.Security;
using OmlCodeMode.Skills;
namespace OmlCodeMode.Runtime;

public sealed partial class CodeModeRuntime : IDisposable
{
    private async Task<ExecutionOutcome> RunPassAsync(
        ExecutionLog log,
        string code,
        ExecuteOptions options,
        Dictionary<int, LogEntry>? replayBySeq,
        Dictionary<int, LogEntry>? reuseBySeq,
        HashSet<int>? approvedSeqs,
        List<StandingApproval> standingApprovals,
        bool liveAllowed,
        int passNumber,
        CancellationToken ct,
        string? argsJson = null,
        string? contextJson = null)
    {
        var sw = Stopwatch.StartNew();
        var gateway = new HostGatewaySession(
            this,
            log,
            options,
            replayBySeq,
            reuseBySeq,
            approvedSeqs,
            standingApprovals,
            liveAllowed,
            log.ExecutionId,
            passNumber,
            argsJson,
            contextJson);

        using var timeoutCts = options.TimeoutMs > 0
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : null;
        if (timeoutCts is not null)
        {
            timeoutCts.CancelAfter(options.TimeoutMs);
        }
        var passCt = timeoutCts?.Token ?? ct;

        try
        {
            var run = await _sandbox.ExecuteAsync(code, gateway, passCt);
            sw.Stop();
            if (gateway.AcceptReport(run.ReportJson) is { } reportError && run.Completed && run.Error is null)
                run = run with { Completed = false, ResultJson = null, Error = reportError };

            var scrubbedLogs = ScrubOutput(run.Logs, gateway, "stdout", options.EnableSecretFirewall);
            string? cutLogs = null;
            int? droppedLogs = null;
            if (!string.IsNullOrEmpty(scrubbedLogs))
            {
                if (options.MaxLogChars > 0 && scrubbedLogs.Length > options.MaxLogChars)
                {
                    var half = Math.Max(64, options.MaxLogChars / 2);
                    var head = SafePrefix(scrubbedLogs, half);
                    var tail = SafeSuffix(scrubbedLogs, half);
                    cutLogs = head + "\n...[cut]...\n" + tail;
                    droppedLogs = scrubbedLogs.Length - (head.Length + tail.Length);
                }
                else
                {
                    cutLogs = scrubbedLogs;
                }
            }

            if (!string.IsNullOrEmpty(cutLogs))
            {
                log.Append(new LogEntry
                {
                    Kind = "log",
                    Text = cutLogs,
                });
            }

            if (!run.Completed || run.Error is not null)
            {
                var errMsg =
                    ScrubOutput(
                        run.Error?.Message ?? "Execution failed.", gateway, "error", options.EnableSecretFirewall);
                var err = new ExecutionError(run.Error?.Type ?? "Error", errMsg, run.Error?.Hint, run.Error?.Traceback);
                log.Append(new LogEntry
                {
                    Kind = "error",
                    ErrorType = err.Type,
                    ErrorMessage = err.Message,
                });

                var errWarnings = gateway.SnapshotWarnings();
                return RunContext.ApplyOut(new ExecutionOutcome(
                    ExecutionStatus.Error,
                    log.ExecutionId,
                    Error: err,
                    Logs: cutLogs,
                    LogsDroppedChars: droppedLogs,
                    StandingApprovals: standingApprovals.Count > 0 ? standingApprovals.ToArray() : null,
                    // C1: run.Isolation = guest isolation level actually used (null for the in-process DSL).
                    Stats: new ExecutionStats(
                        gateway.ToolCalls,
                        gateway.Replayed,
                        gateway.Reused,
                        gateway.ToolResultBytes,
                        Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                        run.Isolation),
                    Warnings: errWarnings.Length > 0 ? errWarnings : null,
                    ExitCode: ExitCodes.Failed), gateway.RunOutJson);
            }

            var scrubbedResult = ScrubOutput(run.ResultJson ?? "null", gateway, "result", options.EnableSecretFirewall);
            log.Append(new LogEntry
            {
                Kind = "finish",
                ResultJson = scrubbedResult,
            });

            var (finalRes, truncated, fullChars, shape) = ShapeAndTruncate(scrubbedResult, options.MaxResultChars);
            var okWarnings = gateway.SnapshotWarnings();
            return RunContext.ApplyOut(new ExecutionOutcome(
                ExecutionStatus.Completed,
                log.ExecutionId,
                ResultJson: finalRes,
                ResultTruncated: truncated,
                ResultChars: fullChars,
                ResultShape: shape,
                Verification: VerificationStatus.None,
                StandingApprovals: standingApprovals.Count > 0 ? standingApprovals.ToArray() : null,
                Logs: cutLogs,
                LogsDroppedChars: droppedLogs,
                // C1: run.Isolation = guest isolation level actually used (null for the in-process DSL).
                Stats: new ExecutionStats(
                    gateway.ToolCalls,
                    gateway.Replayed,
                    gateway.Reused,
                    gateway.ToolResultBytes,
                    Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                    run.Isolation),
                Warnings: okWarnings.Length > 0 ? okWarnings : null,
                ExitCode: ExitCodes.Ok), gateway.RunOutJson);
        }
        catch (OperationCanceledException) when (timeoutCts is not null && timeoutCts.IsCancellationRequested
            && !ct.IsCancellationRequested)
        {
            sw.Stop();
            var err = new ExecutionError("Timeout", $"Execution exceeded {options.TimeoutMs} ms limit.",
                "Raise the run limit with --timeout MS (0 = no run limit), and the tool's own timeoutMs in codemode.json. For multi-hour work use `run --detach` and `wait`.");
            log.Append(new LogEntry
            {
                Kind = "error",
                ErrorType = err.Type,
                ErrorMessage = err.Message,
            });
            return new ExecutionOutcome(
                ExecutionStatus.Error,
                log.ExecutionId,
                Error: err,
                StandingApprovals: standingApprovals.Count > 0 ? standingApprovals.ToArray() : null,
                Stats: new ExecutionStats(
                    gateway.ToolCalls,
                    gateway.Replayed,
                    gateway.Reused,
                    gateway.ToolResultBytes,
                    Math.Round(sw.Elapsed.TotalMilliseconds, 3)),
                ExitCode: ExitCodes.Failed);
        }
        catch (PauseExecutionException pause)
        {
            sw.Stop();
            var pending = pause.PendingCalls
                .Select(static p => new PendingCall(p.Seq, p.Tool, p.ArgsJson, p.Rule, ArgsTruncated: false))
                .ToArray();
            return new ExecutionOutcome(
                ExecutionStatus.Paused,
                log.ExecutionId,
                Pending: pending,
                StandingApprovals: standingApprovals.Count > 0 ? standingApprovals.ToArray() : null,
                Stats: new ExecutionStats(
                    gateway.ToolCalls,
                    gateway.Replayed,
                    gateway.Reused,
                    gateway.ToolResultBytes,
                    Math.Round(sw.Elapsed.TotalMilliseconds, 3)),
                Hint: $"Run 'omlcodemode approve {log.ExecutionId}' to continue, or 'omlcodemode reject {log.ExecutionId}' to refuse.",
                ExitCode: ExitCodes.Paused);
        }
        catch (CodemodeException ex)
        {
            sw.Stop();
            log.Append(new LogEntry
            {
                Kind = "error",
                ErrorType = ex.Type,
                ErrorMessage = ex.Message,
            });
            return new ExecutionOutcome(
                ExecutionStatus.Error,
                log.ExecutionId,
                Error: new ExecutionError(ex.Type, ex.Message, ex.Hint),
                ExitCode: ex.ExitCode);
        }
    }

    private string ScrubOutput(string text, HostGatewaySession gateway, string location, bool enableFirewall)
    {
        var secrets = gateway.SnapshotSecrets();
        var scrubbed = secrets.Length > 0 ? CredentialResolver.Scrub(text, secrets) : text;
        if (!enableFirewall)
            return scrubbed;

        var redacted = _redactor.RedactWithReport(scrubbed, out var matches);
        if (matches.Count > 0)
        {
            foreach (var m in matches)
            {
                gateway.AddWarning($"SecretFirewall redacted {m.Kind} (x{m.Count}) in {location}");
            }
        }
        return redacted;
    }

    private string ResolveLogPath(string idOrPrefix)
    {
        var id = ExecutionLog.ResolveId(_dataDir, idOrPrefix)
                 ?? throw CodemodeException.NotFound($"Execution '{idOrPrefix}' not found.");
        return Path.Combine(ExecutionLog.ExecutionsDir(_dataDir), id + ".jsonl");
    }

    private static Dictionary<int, LogEntry> BuildReplayMap(List<LogEntry> entries)
    {
        var map = new Dictionary<int, LogEntry>();
        foreach (var e in entries)
        {
            if (e.Kind is "call" or "call_denied" or "call_failed" && e.Seq is { } seq)
            {
                map[seq] = e;
            }
        }

        return map;
    }

    private static int CountApprovalPasses(List<LogEntry> entries)
    {
        var passCount = entries.Count(static e => e.Kind == "pass");
        if (passCount > 0)
        {
            return passCount;
        }

        var runs = 0;
        var inApproveRun = false;
        foreach (var e in entries)
        {
            if (e.Kind == "approve")
            {
                if (!inApproveRun)
                {
                    runs++;
                    inApproveRun = true;
                }
            }
            else if (e.Kind is not "standing_approve")
            {
                inApproveRun = false;
            }
        }

        return runs;
    }

    private static List<StandingApproval> ParseStandingApprovals(List<LogEntry> entries)
    {
        var list = new List<StandingApproval>();
        foreach (var e in entries)
        {
            if (e.Kind == "standing_approve" && e.Tools is not null)
            {
                list.Add(new StandingApproval(e.Tools, e.Actor ?? "operator", e.TimestampUtc, e.ExpiresUtc, 0));
            }
        }

        return list;
    }

    private static ExecutionOutcome ReconstructOutcome(string id, List<LogEntry> entries)
    {
        var finish = entries.LastOrDefault(static e => e.Kind == "finish");
        var reject = entries.LastOrDefault(static e => e.Kind == "reject");
        var error = entries.LastOrDefault(static e => e.Kind == "error");
        // Step records are not tool calls: left out so a stored run reports the same counts as the live one.
        var calls = entries.Count(static e => e.Kind == "call" && e.Tool != StepTools.PutPath);
        var bytes =
            entries.Where(static e => e.Kind == "call" && e.Tool != StepTools.PutPath && e.ResultJson is not null)
                .Sum(static e => (long)e.ResultJson!.Length);
        var standings = ParseStandingApprovals(entries);
        var logsJoined =
            string.Concat(entries.Where(static e => e.Kind == "log" && e.Text is not null).Select(static e => e.Text));
        var logsOut = string.IsNullOrEmpty(logsJoined) ? null : logsJoined;

        if (reject is not null && (finish is null || reject.Index > finish.Index))
        {
            return new ExecutionOutcome(
                ExecutionStatus.Rejected,
                id,
                Error: new ExecutionError("Rejected", reject.ErrorMessage ?? "Rejected"),
                StandingApprovals: standings.Count > 0 ? standings.ToArray() : null,
                Logs: logsOut,
                Stats: new ExecutionStats(calls, 0, 0, bytes, 0),
                ExitCode: ExitCodes.Failed);
        }

        if (error is not null && (finish is null || error.Index > finish.Index))
        {
            return RunContext.ApplyOut(new ExecutionOutcome(
                ExecutionStatus.Error,
                id,
                Error: new ExecutionError(error.ErrorType ?? "Error", error.ErrorMessage ?? "Failed"),
                StandingApprovals: standings.Count > 0 ? standings.ToArray() : null,
                Logs: logsOut,
                Stats: new ExecutionStats(calls, 0, 0, bytes, 0),
                ExitCode: ExitCodes.Failed), RunContext.OutFromLog(entries));
        }

        if (finish is not null)
        {
            return RunContext.ApplyOut(new ExecutionOutcome(
                ExecutionStatus.Completed,
                id,
                ResultJson: finish.ResultJson,
                StandingApprovals: standings.Count > 0 ? standings.ToArray() : null,
                Logs: logsOut,
                Stats: new ExecutionStats(calls, 0, 0, bytes, 0),
                ExitCode: ExitCodes.Ok), RunContext.OutFromLog(entries));
        }

        var lastBoundaryIdx = -1;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i].Kind is "start" or "approve" or "pass")
            {
                lastBoundaryIdx = entries[i].Index;
                break;
            }
        }

        var pauseEntries = entries
            .Where(e => e.Kind == "pause" && e.Index > lastBoundaryIdx)
            .OrderBy(static e => e.Seq ?? 0)
            .ToList();
        if (pauseEntries.Count > 0)
        {
            var pending = pauseEntries
                .Select(static p => new PendingCall(
                    p.Seq ?? 0,
                    p.Tool ?? "",
                    p.ArgsJson ?? "{}",
                    p.Rule ?? "default",
                    ArgsTruncated: false))
                .ToArray();
            return new ExecutionOutcome(
                ExecutionStatus.Paused,
                id,
                Pending: pending,
                StandingApprovals: standings.Count > 0 ? standings.ToArray() : null,
                Stats: new ExecutionStats(calls, 0, 0, bytes, 0),
                ExitCode: ExitCodes.Paused);
        }

        return new ExecutionOutcome(ExecutionStatus.Running, id, ExitCode: ExitCodes.Ok);
    }

    private static (string ResultJson, bool Truncated, int? Chars, string? Shape) ShapeAndTruncate(
        string json, int maxChars)
    {
        if (maxChars <= 0 || json.Length <= maxChars)
        {
            return (json, false, null, null);
        }

        var shape = JsonPathSelector.DescribeShape(json);
        var prefix = SafePrefix(json, maxChars) + "...";

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteBoolean("truncated", true);
            w.WriteNumber("chars", json.Length);
            w.WriteString("shape", shape);
            w.WriteString("preview", prefix);
            w.WriteEndObject();
        }

        var previewObj = Encoding.UTF8.GetString(ms.ToArray());
        return (previewObj, true, json.Length, shape);
    }

    private static string SafePrefix(string s, int maxChars)
    {
        if (maxChars <= 0) return string.Empty;
        if (s.Length <= maxChars) return s;
        var cut = maxChars;
        if (cut > 0 && char.IsHighSurrogate(s[cut - 1]))
            cut--;
        return s[..cut];
    }

    private static string SafeSuffix(string s, int maxChars)
    {
        if (maxChars <= 0) return string.Empty;
        if (s.Length <= maxChars) return s;
        var start = s.Length - maxChars;
        if (start < s.Length && char.IsLowSurrogate(s[start]))
            start++;
        return s[start..];
    }

    private static string NormalizeJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, GuestJson.ParseOptions);
            return doc.RootElement.ToString();
        }
        catch
        {
            return json.Trim();
        }
    }
}
