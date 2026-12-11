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
    private sealed partial class HostGatewaySession : IHostGateway
    {
        public async Task<BatchCallOutcome[]> CallBatchAsync(
            IReadOnlyList<(string ToolPath, string ArgsJson)> calls, CancellationToken ct = default)
        {
            if (calls.Count == 0)
                return [];

            var n = calls.Count;
            var slots = new BatchSlot[n];
            var pendingAsks = new List<PendingCall>();

            // Phase 1: Deterministic seq assignment, replay check, budget check, policy evaluation & reuse check
            for (var i = 0; i < n; i++)
            {
                var seq = _nextSeq++;
                var toolPath = calls[i].ToolPath;
                var canonArgs = NormalizeJson(string.IsNullOrWhiteSpace(calls[i].ArgsJson) ? "{}" : calls[i].ArgsJson);

                if (_replayBySeq is not null && _replayBySeq.TryGetValue(seq, out var recorded))
                {
                    if (!string.Equals(recorded.Tool, toolPath, StringComparison.Ordinal) ||
                        !string.Equals(recorded.ArgsJson ?? "{}", canonArgs, StringComparison.Ordinal))
                    {
                        throw CodemodeException.ReplayDivergence(
                            $"Program diverged at seq {seq}: recorded {recorded.Tool}({recorded.ArgsJson}), got {toolPath}({canonArgs}).");
                    }

                    slots[i] = ReplayBatchSlot(seq, toolPath, canonArgs, recorded);
                    continue;
                }

                if (!_liveAllowed)
                {
                    throw CodemodeException.ReplayDivergence(
                        $"Verification expected call seq {seq} ({toolPath}) to be in log, but it was not recorded.");
                }

                if (ToolCalls + Replayed + Reused + i >= _opts.MaxCalls)
                {
                    throw CodemodeException.CallLimitExceeded($"Execution exceeded max_calls ({_opts.MaxCalls}).");
                }

                var decision =
                    _rt._policy.Evaluate(toolPath, _standingApprovals, _approvedSeqs, seq, argsJson: canonArgs);
                if (decision.Action == PolicyAction.Deny)
                {
                    _reuseDiverged = true;
                    slots[i] = new BatchSlot(
                        seq, toolPath, canonArgs, decision.RuleName, BatchKind.Denied,
                        Failure: new ToolFailureException(
                            "PolicyDenied", $"Tool '{toolPath}' is denied by policy rule '{decision.RuleName}'."),
                        LogEntryToWrite: new LogEntry
                        {
                            Kind = "call_denied",
                            Seq = seq,
                            Tool = toolPath,
                            ArgsJson = canonArgs,
                            ErrorType = "PolicyDenied",
                            ErrorMessage = $"Blocked by deny rule '{decision.RuleName}'.",
                            Rule = decision.RuleName,
                        });
                    continue;
                }

                if (decision.Action == PolicyAction.Ask)
                {
                    _reuseDiverged = true;
                    pendingAsks.Add(new PendingCall(seq, toolPath, canonArgs, decision.RuleName, ArgsTruncated: false));
                    continue;
                }

                if (!_reuseDiverged && _reuseBySeq is not null &&
                    _reuseBySeq.TryGetValue(seq, out var reusedEntry) &&
                    reusedEntry.Kind == "call" &&
                    string.Equals(reusedEntry.Tool, toolPath, StringComparison.Ordinal) &&
                    string.Equals(reusedEntry.ArgsJson ?? "{}", canonArgs, StringComparison.Ordinal))
                {
                    slots[i] = ReuseBatchSlot(seq, toolPath, canonArgs, decision, reusedEntry);
                    continue;
                }

                _reuseDiverged = true;
                var dot = toolPath.IndexOf('.');
                if (dot <= 0 || dot >= toolPath.Length - 1
                    || !_rt._connectors.TryGetValue(toolPath[..dot], out var connector))
                {
                    var tf = new ToolFailureException("UnknownTool", $"No connector registered for '{toolPath}'.");
                    slots[i] = new BatchSlot(
                        seq, toolPath, canonArgs, decision.RuleName, BatchKind.Live,
                        Failure: tf,
                        LogEntryToWrite: new LogEntry
                        {
                            Kind = "call_failed",
                            Seq = seq,
                            Tool = toolPath,
                            ArgsJson = canonArgs,
                            ErrorType = tf.Kind,
                            ErrorMessage = tf.Detail,
                            Rule = decision.RuleName,
                        });
                }
                else
                {
                    slots[i] =
                        new BatchSlot(
                            seq,
                            toolPath,
                            canonArgs,
                            decision.RuleName,
                            BatchKind.Live,
                            Connector: connector,
                            ToolName: toolPath[(dot + 1)..]);
                }
            }

            if (pendingAsks.Count > 0)
            {
                foreach (var p in pendingAsks)
                {
                    _log?.Append(new LogEntry
                    {
                        Kind = "pause",
                        Seq = p.Seq,
                        Tool = p.Tool,
                        ArgsJson = p.ArgsJson,
                        Rule = p.Rule,
                    });
                }

                throw new PauseExecutionException(pendingAsks.ToArray());
            }

            await DispatchLiveBatchAsync(slots, ct);
            return CommitBatch(slots);
        }

        private static BatchSlot ReplayBatchSlot(int seq, string toolPath, string canonArgs, LogEntry recorded)
        {
            var isFailure = recorded.Kind is "call_denied" or "call_failed";
            var defaultKind = recorded.Kind == "call_denied" ? "PolicyDenied" : "ToolError";
            var defaultMsg =
                recorded.Kind == "call_denied" ? "Denied during original run." : "Failed during original run.";
            return new BatchSlot(
                seq, toolPath, canonArgs, "replay", BatchKind.Replay,
                Result: isFailure ? null : (recorded.ResultJson ?? "null"),
                Failure: isFailure
                    ? new ToolFailureException(
                        recorded.ErrorType ?? defaultKind,
                        ToolFailureException.StripKindPrefix(
                            recorded.ErrorType ?? defaultKind, recorded.ErrorMessage ?? defaultMsg))
                    : null);
        }

        private BatchSlot ReuseBatchSlot(int seq, string toolPath, string canonArgs, PolicyDecision decision, LogEntry reusedEntry)
        {
            var reusedResult =
                _rt.ScrubOutput(reusedEntry.ResultJson ?? "null", this, toolPath, _opts.EnableSecretFirewall);
            if (reusedResult.Length > _opts.MaxValueBytes)
            {
                var tf =
                    new ToolFailureException(
                        "ValueTooLarge",
                        $"Result size ({reusedResult.Length} bytes) exceeds limit ({_opts.MaxValueBytes}).");
                return new BatchSlot(
                    seq, toolPath, canonArgs, decision.RuleName, BatchKind.Reused,
                    Failure: tf,
                    LogEntryToWrite: new LogEntry
                    {
                        Kind = "call_failed",
                        Seq = seq,
                        Tool = toolPath,
                        ArgsJson = canonArgs,
                        ErrorType = tf.Kind,
                        ErrorMessage = tf.Detail,
                        Rule = decision.RuleName,
                    });
            }
            else
            {
                return new BatchSlot(
                    seq, toolPath, canonArgs, $"{decision.RuleName}:reused", BatchKind.Reused,
                    Result: reusedResult,
                    LogEntryToWrite: new LogEntry
                    {
                        Kind = "call",
                        Seq = seq,
                        Tool = toolPath,
                        ArgsJson = canonArgs,
                        ResultJson = reusedResult,
                        Rule = $"{decision.RuleName}:reused",
                    });
            }
        }

        private async Task DispatchLiveBatchAsync(BatchSlot[] slots, CancellationToken ct)
        {
            // Phase 2: Bounded parallel dispatch for live calls
            var concurrency = Math.Max(1, _opts.MaxParallelCalls);
            using var gate = new SemaphoreSlim(concurrency, concurrency);
            var liveTasks = new List<Task>(slots.Length);

            for (var i = 0; i < slots.Length; i++)
            {
                if (slots[i].Kind != BatchKind.Live || slots[i].Failure is not null || slots[i].Connector is null)
                    continue;

                var idx = i;
                liveTasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync(ct);
                    try
                    {
                        var slot = slots[idx];
                        var rawResult =
                            await CallWithTimeoutAsync(
                                slot.Connector!, slot.ToolPath, slot.ToolName!, slot.ArgsJson, ct);
                        var safeResult = _rt.ScrubOutput(rawResult, this, slot.ToolPath, _opts.EnableSecretFirewall);

                        if (safeResult.Length > _opts.MaxValueBytes)
                        {
                            var tf =
                                new ToolFailureException(
                                    "ValueTooLarge",
                                    $"Result size ({safeResult.Length} bytes) exceeds limit ({_opts.MaxValueBytes}).");
                            slots[idx] = slot with
                            {
                                Failure = tf,
                                LogEntryToWrite = new LogEntry
                                {
                                    Kind = "call_failed",
                                    Seq = slot.Seq,
                                    Tool = slot.ToolPath,
                                    ArgsJson = slot.ArgsJson,
                                    ErrorType = tf.Kind,
                                    ErrorMessage = tf.Detail,
                                    Rule = slot.Rule,
                                },
                            };
                            return;
                        }

                        slots[idx] = slot with
                        {
                            Result = safeResult,
                            LogEntryToWrite = new LogEntry
                            {
                                Kind = "call",
                                Seq = slot.Seq,
                                Tool = slot.ToolPath,
                                ArgsJson = slot.ArgsJson,
                                ResultJson = safeResult,
                                Rule = slot.Rule,
                            },
                        };
                    }
                    catch (ToolFailureException tf)
                    {
                        var slot = slots[idx];
                        slots[idx] = slot with
                        {
                            Failure = tf,
                            LogEntryToWrite = new LogEntry
                            {
                                Kind = "call_failed",
                                Seq = slot.Seq,
                                Tool = slot.ToolPath,
                                ArgsJson = slot.ArgsJson,
                                ErrorType = tf.Kind,
                                ErrorMessage = tf.Detail,
                                Rule = slot.Rule,
                            },
                        };
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, ct));
            }

            if (liveTasks.Count > 0)
            {
                await Task.WhenAll(liveTasks);
            }
        }

        private BatchCallOutcome[] CommitBatch(BatchSlot[] slots)
        {
            var outcomes = new BatchCallOutcome[slots.Length];

            for (var i = 0; i < slots.Length; i++)
            {
                var slot = slots[i];
                switch (slot.Kind)
                {
                    case BatchKind.Replay:
                        Replayed++;
                        if (slot.Result is not null) ToolResultBytes += slot.Result.Length;
                        break;
                    case BatchKind.Reused:
                        if (slot.LogEntryToWrite is not null)
                        {
                            if (slot.Failure is null)
                            {
                                Reused++;
                                if (slot.Result is not null) ToolResultBytes += slot.Result.Length;
                            }
                            _log?.Append(slot.LogEntryToWrite);
                        }
                        break;
                    case BatchKind.Denied:
                        if (slot.LogEntryToWrite is not null) _log?.Append(slot.LogEntryToWrite);
                        break;
                    case BatchKind.Live:
                        if (slot.LogEntryToWrite is not null)
                        {
                            ToolCalls++;
                            if (slot.Result is not null) ToolResultBytes += slot.Result.Length;
                            _log?.Append(slot.LogEntryToWrite);
                        }
                        break;
                }

                if (slot.Failure is not null)
                {
                    outcomes[i] = new BatchCallOutcome(
                        false,
                        Error: new ExecutionError(slot.Failure.Kind, slot.Failure.Detail, slot.Failure.Hint));
                }
                else
                {
                    outcomes[i] = new BatchCallOutcome(true, ResultJson: slot.Result ?? "null");
                }
            }

            return outcomes;
        }

        private async Task<string> CallWithTimeoutAsync(
            IConnector connector,
            string toolPath,
            string toolName,
            string argsJson,
            CancellationToken ct)
        {
            var timeoutMs = ResolveTimeoutMs(_opts.ToolTimeoutsMs, toolPath, _opts.CallTimeoutMs);

            if (timeoutMs <= 0)
            {
                return await connector.CallAsync(toolName, argsJson, ct);
            }

            using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            callCts.CancelAfter(timeoutMs);
            try
            {
                return await connector.CallAsync(toolName, argsJson, callCts.Token);
            }
            catch (OperationCanceledException) when (callCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new ToolFailureException(
                    "ToolTimeout", $"Tool '{toolPath}' exceeded {timeoutMs} ms per-call timeout.");
            }
        }

        private static int ResolveTimeoutMs(IReadOnlyDictionary<string, int>? map, string toolPath, int defaultMs)
        {
            if (map is null || map.Count == 0)
                return defaultMs;

            if (map.TryGetValue(toolPath, out var exact))
                return exact;

            string? bestPattern = null;
            var bestMs = defaultMs;
            foreach (var (pattern, ms) in map)
            {
                if (PolicyRule.GlobMatch(toolPath, pattern) &&
                    (bestPattern is null ||
                     pattern.Length > bestPattern.Length ||
                     (pattern.Length == bestPattern.Length && string.CompareOrdinal(pattern, bestPattern) < 0)))
                {
                    bestPattern = pattern;
                    bestMs = ms;
                }
            }

            return bestMs;
        }

        private enum BatchKind { Live, Replay, Reused, Denied }

        private sealed record BatchSlot(
            int Seq,
            string ToolPath,
            string ArgsJson,
            string Rule,
            BatchKind Kind,
            IConnector? Connector = null,
            string? ToolName = null,
            string? Result = null,
            ToolFailureException? Failure = null,
            LogEntry? LogEntryToWrite = null);

        public IReadOnlyList<ToolDescriptor> SearchTools(string query, string? ns = null, int limit = 20) =>
            _rt.SearchTools(query, ns, limit);

        public ToolDescriptor? DescribeTool(string target)
        {
            try { return _rt.DescribeTool(target); }
            catch { return null; }
        }

        public void Log(string message)
        {
            // Logs are buffered by sandbox and scrubbed + persisted cleanly on pass end
        }
    }
}
