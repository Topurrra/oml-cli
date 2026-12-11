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
    private static string FormatAge(TimeSpan t) =>
        t.TotalSeconds < 1 ? $"{t.TotalMilliseconds:0} ms"
        : t.TotalMinutes < 1 ? $"{t.TotalSeconds:0.#} s"
        : t.TotalHours < 1 ? $"{t.TotalMinutes:0.#} min"
        : t.TotalDays < 1 ? $"{t.TotalHours:0.#} h"
        : $"{t.TotalDays:0.#} d";

    public async Task<ExecutionOutcome> ApproveAsync(
        string idOrPrefix,
        ApproveOptions options,
        ExecuteOptions? execOptions = null,
        CancellationToken ct = default)
    {
        if (!options.HasTerminal)
        {
            throw CodemodeException.TerminalRequired();
        }

        var path = ResolveLogPath(idOrPrefix);
        var entries = ExecutionLog.Load(path, out var problems);
        if (problems.Count > 0)
        {
            throw CodemodeException.ReplayDivergence(problems[0]);
        }

        var state = ReconstructOutcome(Path.GetFileNameWithoutExtension(path), entries);
        if (state.Status != ExecutionStatus.Paused || state.Pending is null || state.Pending.Length == 0)
        {
            throw CodemodeException.StateError($"Execution '{state.ExecutionId}' is '{state.Status}', not paused.");
        }

        if (options.MaxStanding is { } maxStanding)
        {
            if (options.AllRemaining && maxStanding != StandingMode.All)
            {
                throw CodemodeException.StateError(
                    $"Approving every later call in advance is not allowed (standing mode is '{maxStanding}'); "
                    + (maxStanding == StandingMode.SameTool
                        ? "only later calls to the same tools can be approved in advance (same-tool)."
                        : "approve only the pending calls; each later call pauses for its own approval."));
            }

            if ((options.SameTool || options.AllRemaining) && maxStanding == StandingMode.Off)
            {
                throw CodemodeException.StateError(
                    "Approving later calls in advance is not allowed (standing mode is 'Off'); approve only the pending calls.");
            }
        }
        else if ((options.SameTool || options.AllRemaining) && !options.AllowStandingApprovals)
        {
            throw CodemodeException.StateError("Standing approvals are disabled by configuration.");
        }

        if (options.MaxPausedAge is { } maxAge && !options.AllowStale)
        {
            var since =
                entries.LastOrDefault(static e => e.Kind == "pause")
                ?? entries.FirstOrDefault(static e => e.Kind == "start");
            if (since is not null
                && DateTimeOffset.TryParse(
                    since.TimestampUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
            {
                var age = DateTimeOffset.UtcNow - at;
                if (age > maxAge)
                {
                    throw CodemodeException.StateError(
                        $"Execution '{state.ExecutionId}' has been paused for {FormatAge(age)}; approvals expire after {FormatAge(maxAge)}; "
                        + "run the program again so the request is current, or set AllowStale (--stale) to approve it anyway.");
                }
            }
        }

        var startEntry = entries.FirstOrDefault(static e => e.Kind == "start")
                         ?? throw CodemodeException.StateError("Missing start entry in log.");
        CheckHelpers(entries);

        using var log = ExecutionLog.OpenExisting(path);
        var approvedSeqs =
            entries.Where(static e => e.Kind == "approve" && e.Seq.HasValue).Select(static e => e.Seq!.Value)
                .ToHashSet();
        var standings = ParseStandingApprovals(entries);

        var replayBySeq = BuildReplayMap(entries);
        var passNumber = 2 + CountApprovalPasses(entries);

        foreach (var p in state.Pending)
        {
            approvedSeqs.Add(p.Seq);
            log.Append(new LogEntry
            {
                Kind = "approve",
                Seq = p.Seq,
                Tool = p.Tool,
                Actor = options.By,
                Rule = p.Rule,
            });
        }

        if (options.AllRemaining || options.SameTool)
        {
            var tools = options.AllRemaining
                ? ["*"]
                : state.Pending.Select(static p => p.Tool).Distinct(StringComparer.Ordinal).ToArray();
            var exp = options.StandingTtl is { } ttl
                ? DateTimeOffset.UtcNow.Add(ttl).ToString("O", CultureInfo.InvariantCulture)
                : null;

            log.Append(new LogEntry
            {
                Kind = "standing_approve",
                Tools = tools,
                Actor = options.By,
                ExpiresUtc = exp,
            });

            standings.Add(
                new StandingApproval(
                    tools, options.By, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), exp, 0));
        }

        log.Append(new LogEntry
        {
            Kind = "pass",
            Actor = options.By,
        });

        return await RunPassAsync(
            log,
            startEntry.Code ?? "",
            execOptions ?? new ExecuteOptions(),
            replayBySeq,
            reuseBySeq: null,
            approvedSeqs,
            standings,
            liveAllowed: true,
            passNumber: passNumber,
            ct,
            startEntry.ArgsJson,
            RunContext.FromLog(entries));
    }

    /// <summary>
    /// The program arguments as compact JSON, or null when there are none (null, empty, or <c>{}</c>, so a run without
    /// arguments writes the same log as before). Must be one JSON object no larger than <paramref name="maxBytes"/>.
    /// </summary>
    internal static string? CanonicalArgs(string? argsJson, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(argsJson))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(argsJson, GuestJson.ParseOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw CodemodeException.UsageError(
                    "The program arguments must be one JSON object.", "For example {\"app\": \"web\"}.");
            if (!doc.RootElement.EnumerateObject().Any())
                return null;
            if (doc.RootElement.TryGetProperty(RunContext.Key, out _))
                throw CodemodeException.UsageError(
                    $"'{RunContext.Key}' is reserved and cannot be a program argument name.", "Rename the argument.");
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, GuestJson.WriterOptions))
            {
                doc.RootElement.WriteTo(w);
            }

            if (ms.Length > maxBytes)
                throw CodemodeException.UsageError(
                    $"The program arguments are {ms.Length} bytes; the limit is {maxBytes}.",
                    "Pass less data, or a file path the program reads.");
            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        catch (JsonException ex)
        {
            throw CodemodeException.UsageError(
                $"The program arguments are not valid JSON: {ex.Message}",
                "Pass one JSON object, for example {\"app\": \"web\"}.");
        }
    }

    public ExecutionOutcome Reject(string idOrPrefix, string reason = "", string by = "operator")
    {
        var path = ResolveLogPath(idOrPrefix);
        var entries = ExecutionLog.Load(path, out var problems);
        if (problems.Count > 0)
        {
            throw CodemodeException.ReplayDivergence(problems[0]);
        }

        var state = ReconstructOutcome(Path.GetFileNameWithoutExtension(path), entries);
        if (state.Status != ExecutionStatus.Paused)
        {
            throw CodemodeException.StateError($"Execution '{state.ExecutionId}' is '{state.Status}', cannot reject.");
        }

        using var log = ExecutionLog.OpenExisting(path);
        var msg = string.IsNullOrWhiteSpace(reason) ? "Execution rejected by operator." : reason;
        log.Append(new LogEntry
        {
            Kind = "reject",
            Actor = by,
            ErrorType = "Rejected",
            ErrorMessage = msg,
        });

        return new ExecutionOutcome(
            ExecutionStatus.Rejected,
            state.ExecutionId,
            Error: new ExecutionError("Rejected", msg, "Start a new execution if another approach is needed."),
            ExitCode: ExitCodes.Failed);
    }

    public ExecutionOutcome Cancel(string idOrPrefix)
    {
        var path = ResolveLogPath(idOrPrefix);
        var entries = ExecutionLog.Load(path, out var problems);
        if (problems.Count > 0)
        {
            throw CodemodeException.ReplayDivergence(problems[0]);
        }

        var state = ReconstructOutcome(Path.GetFileNameWithoutExtension(path), entries);
        if (state.Status is ExecutionStatus.Completed or ExecutionStatus.Rejected or ExecutionStatus.Error)
        {
            throw CodemodeException.StateError(
                $"Execution '{state.ExecutionId}' already ended with status '{state.Status}'.");
        }

        return Reject(idOrPrefix, "Execution cancelled.", "user");
    }

    public async Task<ExecutionOutcome> VerifyAsync(
        string idOrPrefix, ExecuteOptions? options = null, CancellationToken ct = default)
    {
        var id = ExecutionLog.ResolveId(_dataDir, idOrPrefix)
                 ?? throw CodemodeException.NotFound($"Execution '{idOrPrefix}' not found.");
        var path = Path.Combine(ExecutionLog.ExecutionsDir(_dataDir), id + ".jsonl");

        var entries = ExecutionLog.Load(path, out var problems);
        if (problems.Count > 0)
        {
            return new ExecutionOutcome(
                ExecutionStatus.Error,
                id,
                Verification: VerificationStatus.ReplayFailed,
                Error: new ExecutionError("ReplayDivergence", problems[0], "Execution log failed integrity check."),
                ExitCode: ExitCodes.VerifyMismatch);
        }

        var recorded = ReconstructOutcome(id, entries);
        if (recorded.Status != ExecutionStatus.Completed)
        {
            throw CodemodeException.StateError(
                $"Execution '{id}' has status '{recorded.Status}'; only completed executions can be verified.");
        }

        var start = entries.First(static e => e.Kind == "start");
        try
        {
            CheckHelpers(entries);
        }
        catch (CodemodeException ex)
        {
            return recorded with
            {
                Verification = VerificationStatus.ReplayFailed,
                Error = new ExecutionError(ex.Type, ex.Message, ex.Hint),
                ExitCode = ExitCodes.VerifyMismatch,
            };
        }

        var replayBySeq = BuildReplayMap(entries);
        var opts = options ?? new ExecuteOptions();

        var gateway = new HostGatewaySession(
            this,
            log: null,
            opts,
            replayBySeq,
            reuseBySeq: null,
            approvedSeqs: null,
            standingApprovals: [],
            liveAllowed: false,
            executionId: id,
            passNumber: 1,
            argsJson: start.ArgsJson,
            contextJson: RunContext.FromLog(entries));

        try
        {
            var run = await _sandbox.ExecuteAsync(start.Code ?? "", gateway, ct);
            gateway.AcceptReport(run.ReportJson);
            if (!run.Completed || run.Error is not null)
            {
                return recorded with
                {
                    Verification = VerificationStatus.ReplayFailed,
                    Error = run.Error,
                    ExitCode = ExitCodes.VerifyMismatch,
                };
            }

            var normRecorded = NormalizeJson(recorded.ResultJson ?? "null");
            var normReplayed = NormalizeJson(run.ResultJson ?? "null");
            var ok = string.Equals(normRecorded, normReplayed, StringComparison.Ordinal);
            // What the guest reported besides the result (repr, notes, variables, session) must replay the same.
            var recordedOut = RunContext.OutFromLog(entries);
            if (ok && (recordedOut is null != gateway.RunOutJson is null
                       || recordedOut is not null
                           && !string.Equals(
                               NormalizeJson(recordedOut),
                               NormalizeJson(gateway.RunOutJson!),
                               StringComparison.Ordinal)))
            {
                ok = false;
            }

            return recorded with
            {
                Verification = ok ? VerificationStatus.ReplayOk : VerificationStatus.ReplayFailed,
                Stats =
                    new ExecutionStats(
                        gateway.ToolCalls,
                        gateway.Replayed,
                        0,
                        gateway.ToolResultBytes,
                        recorded.Stats?.DurationMs ?? 0),
                ExitCode = ok ? ExitCodes.Ok : ExitCodes.VerifyMismatch,
            };
        }
        catch (CodemodeException ex)
        {
            return recorded with
            {
                Verification = VerificationStatus.ReplayFailed,
                Error = new ExecutionError(ex.Type, ex.Message, ex.Hint),
                ExitCode = ExitCodes.VerifyMismatch,
            };
        }
    }
}
