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
        public async Task<string> CallToolAsync(string toolPath, string argsJson, CancellationToken ct = default)
        {
            var canonArgs = NormalizeJson(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);

            // step(name, fn) is two host interactions: a lookup that takes no Seq, and a put that takes one (see
            // StepTools).
            if (toolPath == StepTools.GetPath)
            {
                return HandleStepGet(canonArgs);
            }

            if (toolPath == StepTools.PutPath)
            {
                return HandleStepPut(canonArgs);
            }

            // describe([..]), catalog() and snippet(tool): reads of the tool list in one round trip, like search and
            // describe.
            if (CatalogTools.IsCatalogPath(toolPath))
            {
                return CatalogTools.Handle(toolPath, canonArgs, ns => _rt.ListAllTools(ns), FindTool);
            }

            var seq = _nextSeq++;

            // Skill list/load are read-only host interactions with their own Seq and log entry (not policy-gated
            // tools).
            if (toolPath is SkillTools.ListPath or SkillTools.LoadPath)
            {
                return HandleSkillTool(seq, toolPath, canonArgs);
            }

            // Replay recorded call deterministically if already present in this execution
            if (_replayBySeq is not null && _replayBySeq.TryGetValue(seq, out var recorded))
            {
                return ReplayCall(seq, toolPath, canonArgs, recorded);
            }

            if (!_liveAllowed)
            {
                throw CodemodeException.ReplayDivergence(
                    $"Verification expected call seq {seq} ({toolPath}) to be in log, but it was not recorded.");
            }

            if (ToolCalls + Replayed + Reused >= _opts.MaxCalls)
            {
                throw CodemodeException.CallLimitExceeded($"Execution exceeded max_calls ({_opts.MaxCalls}).");
            }

            var decision = EvaluateCallPolicy(seq, toolPath, canonArgs);

            // Prefix reuse from prior execution (only when policy allows, never reusing another execution's ask
            // approvals)
            if (!_reuseDiverged && _reuseBySeq is not null)
            {
                if (TryReuseCall(seq, toolPath, canonArgs, decision) is { } reusedResult)
                {
                    return reusedResult;
                }
            }

            var dot = toolPath.IndexOf('.');
            if (dot <= 0 || dot >= toolPath.Length - 1
                || !_rt._connectors.TryGetValue(toolPath[..dot], out var connector))
            {
                var tf = new ToolFailureException("UnknownTool", $"No connector registered for '{toolPath}'.");
                _reuseDiverged = true;
                ToolCalls++;
                _log?.Append(new LogEntry
                {
                    Kind = "call_failed",
                    Seq = seq,
                    Tool = toolPath,
                    ArgsJson = canonArgs,
                    ErrorType = tf.Kind,
                    ErrorMessage = tf.Detail,
                    Rule = decision.RuleName,
                });
                throw tf;
            }

            return await LiveCallAsync(toolPath, canonArgs, seq, decision, connector, dot, ct);
        }

        private string ReplayCall(int seq, string toolPath, string canonArgs, LogEntry recorded)
        {
            if (!string.Equals(recorded.Tool, toolPath, StringComparison.Ordinal) ||
                !string.Equals(recorded.ArgsJson ?? "{}", canonArgs, StringComparison.Ordinal))
            {
                throw CodemodeException.ReplayDivergence(
                    $"Program diverged at seq {seq}: recorded {recorded.Tool}({recorded.ArgsJson}), got {toolPath}({canonArgs}).");
            }

            Replayed++;
            if (recorded.Kind is "call_denied" or "call_failed")
            {
                var defaultKind = recorded.Kind == "call_denied" ? "PolicyDenied" : "ToolError";
                var defaultMsg =
                    recorded.Kind == "call_denied" ? "Denied during original run." : "Failed during original run.";
                var replayKind = recorded.ErrorType ?? defaultKind;
                throw new ToolFailureException(
                    replayKind,
                    ToolFailureException.StripKindPrefix(replayKind, recorded.ErrorMessage ?? defaultMsg));
            }

            var repRes = recorded.ResultJson ?? "null";
            ToolResultBytes += repRes.Length;
            return repRes;
        }

        private PolicyDecision EvaluateCallPolicy(int seq, string toolPath, string canonArgs)
        {
            var decision = _rt._policy.Evaluate(toolPath, _standingApprovals, _approvedSeqs, seq, argsJson: canonArgs);
            if (decision.Action == PolicyAction.Deny)
            {
                _reuseDiverged = true;
                _log?.Append(new LogEntry
                {
                    Kind = "call_denied",
                    Seq = seq,
                    Tool = toolPath,
                    ArgsJson = canonArgs,
                    ErrorType = "PolicyDenied",
                    ErrorMessage = $"Blocked by deny rule '{decision.RuleName}'.",
                    Rule = decision.RuleName,
                });
                throw new ToolFailureException(
                    "PolicyDenied", $"Tool '{toolPath}' is denied by policy rule '{decision.RuleName}'.");
            }

            if (decision.Action == PolicyAction.Ask)
            {
                _reuseDiverged = true;
                _log?.Append(new LogEntry
                {
                    Kind = "pause",
                    Seq = seq,
                    Tool = toolPath,
                    ArgsJson = canonArgs,
                    Rule = decision.RuleName,
                });
                throw new PauseExecutionException(toolPath, seq, canonArgs, decision.RuleName);
            }

            return decision;
        }

        private string? TryReuseCall(int seq, string toolPath, string canonArgs, PolicyDecision decision)
        {
            if (_reuseBySeq!.TryGetValue(seq, out var reusedEntry) &&
                reusedEntry.Kind == "call" &&
                string.Equals(reusedEntry.Tool, toolPath, StringComparison.Ordinal) &&
                string.Equals(reusedEntry.ArgsJson ?? "{}", canonArgs, StringComparison.Ordinal))
            {
                var reusedResult =
                    _rt.ScrubOutput(reusedEntry.ResultJson ?? "null", this, toolPath, _opts.EnableSecretFirewall);
                if (reusedResult.Length > _opts.MaxValueBytes)
                {
                    var tf =
                        new ToolFailureException(
                            "ValueTooLarge",
                            $"Result size ({reusedResult.Length} bytes) exceeds limit ({_opts.MaxValueBytes}).");
                    _reuseDiverged = true;
                    _log?.Append(new LogEntry
                    {
                        Kind = "call_failed",
                        Seq = seq,
                        Tool = toolPath,
                        ArgsJson = canonArgs,
                        ErrorType = tf.Kind,
                        ErrorMessage = tf.Detail,
                        Rule = decision.RuleName,
                    });
                    throw tf;
                }

                Reused++;
                ToolResultBytes += reusedResult.Length;
                _log?.Append(new LogEntry
                {
                    Kind = "call",
                    Seq = seq,
                    Tool = toolPath,
                    ArgsJson = canonArgs,
                    ResultJson = reusedResult,
                    Rule = $"{decision.RuleName}:reused",
                });
                return reusedResult;
            }

            _reuseDiverged = true;
            return null;
        }

        private async Task<string> LiveCallAsync(
            string toolPath, string canonArgs, int seq, PolicyDecision decision, IConnector connector, int dot,
            CancellationToken ct)
        {
            // Guest arguments are passed verbatim — host ${ENV} substitution NEVER applies to guest arguments.
            string safeResult;
            try
            {
                var rawResult = await CallWithTimeoutAsync(connector, toolPath, toolPath[(dot + 1)..], canonArgs, ct);
                safeResult = _rt.ScrubOutput(rawResult, this, toolPath, _opts.EnableSecretFirewall);

                if (safeResult.Length > _opts.MaxValueBytes)
                {
                    throw new ToolFailureException(
                        "ValueTooLarge",
                        $"Result size ({safeResult.Length} bytes) exceeds limit ({_opts.MaxValueBytes}).");
                }
            }
            catch (ToolFailureException tf)
            {
                _reuseDiverged = true;
                ToolCalls++;
                _log?.Append(new LogEntry
                {
                    Kind = "call_failed",
                    Seq = seq,
                    Tool = toolPath,
                    ArgsJson = canonArgs,
                    ErrorType = tf.Kind,
                    ErrorMessage = tf.Detail,
                    Rule = decision.RuleName,
                });
                throw;
            }

            ToolCalls++;
            ToolResultBytes += safeResult.Length;

            _log?.Append(new LogEntry
            {
                Kind = "call",
                Seq = seq,
                Tool = toolPath,
                ArgsJson = canonArgs,
                ResultJson = safeResult,
                Rule = decision.RuleName,
            });

            return safeResult;
        }

        private string HandleSkillTool(int seq, string toolPath, string canonArgs)
        {
            var isLoad = toolPath == SkillTools.LoadPath;
            string name = "";
            if (isLoad)
            {
                try
                {
                    using var doc = JsonDocument.Parse(canonArgs, GuestJson.ParseOptions);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                    {
                        name = n.GetString() ?? "";
                    }
                }
                catch (JsonException) { } // name stays empty and is rejected below
            }

            if (_replayBySeq is not null && _replayBySeq.TryGetValue(seq, out var recorded))
            {
                if (!string.Equals(recorded.Tool, toolPath, StringComparison.Ordinal) ||
                    !string.Equals(recorded.ArgsJson ?? "{}", canonArgs, StringComparison.Ordinal))
                {
                    throw CodemodeException.ReplayDivergence(
                        $"Program diverged at seq {seq}: recorded {recorded.Tool}({recorded.ArgsJson}), got {toolPath}({canonArgs}).");
                }

                Replayed++;
                if (recorded.Kind is "call_denied" or "call_failed")
                {
                    var kind = recorded.ErrorType ?? "ToolError";
                    throw new ToolFailureException(
                        kind,
                        ToolFailureException.StripKindPrefix(
                            kind, recorded.ErrorMessage ?? "Failed during original run."));
                }

                var recordedResult = recorded.ResultJson ?? "null";
                if (!isLoad)
                {
                    ToolResultBytes += recordedResult.Length;
                    return recordedResult;
                }

                // The log keeps only the hash; read the skill now and fail if it is not the one the run used.
                var want = JsonSerializer.Deserialize(recordedResult, CoreJsonContext.Default.SkillRef);
                SkillLoad now;
                try
                {
                    now = _rt._skills.Load(name);
                }
                catch (CodemodeException ex)
                {
                    throw CodemodeException.ReplayDivergence(
                        $"Skill '{name}' used by the run can no longer be loaded: {ex.Message}",
                        "Restore the skill (omlcodemode skills add) or re-run the program.");
                }

                if (want is null || !string.Equals(want.Sha256, now.Sha256, StringComparison.Ordinal))
                {
                    throw CodemodeException.ReplayDivergence(
                        $"Skill '{name}' changed since the run (recorded sha256 {want?.Sha256 ?? "?"}, now {now.Sha256}).",
                        "Restore the original skill file, or re-run the program to record a new execution.");
                }

                var replayed = JsonSerializer.Serialize(now, CoreJsonContext.Default.SkillLoad);
                ToolResultBytes += replayed.Length;
                return replayed;
            }

            if (!_liveAllowed)
            {
                throw CodemodeException.ReplayDivergence(
                    $"Verification expected call seq {seq} ({toolPath}) to be in log, but it was not recorded.");
            }

            ToolCalls++;
            string logged;
            string returned;
            try
            {
                if (isLoad)
                {
                    var load = _rt._skills.Load(name);
                    logged =
                        JsonSerializer.Serialize(
                            new SkillRef(load.Name, load.Sha256), CoreJsonContext.Default.SkillRef);
                    returned = JsonSerializer.Serialize(load, CoreJsonContext.Default.SkillLoad);
                }
                else
                {
                    logged = returned =
                        JsonSerializer.Serialize(_rt._skills.List(), CoreJsonContext.Default.SkillInfoArray);
                }
            }
            catch (CodemodeException ex)
            {
                var type = ex.Type == "NotFound" ? "SkillNotFound" : "BadSkillName";
                var message = string.IsNullOrEmpty(ex.Hint) ? ex.Message : $"{ex.Message} {ex.Hint}";
                _log?.Append(new LogEntry
                {
                    Kind = "call_failed",
                    Seq = seq,
                    Tool = toolPath,
                    ArgsJson = canonArgs,
                    ErrorType = type,
                    ErrorMessage = message,
                    Rule = "skills",
                });
                throw new ToolFailureException(type, message);
            }

            ToolResultBytes += returned.Length;
            _log?.Append(new LogEntry
            {
                Kind = "call",
                Seq = seq,
                Tool = toolPath,
                ArgsJson = canonArgs,
                ResultJson = logged,
                Rule = "skills",
            });
            return returned;
        }
    }
}
