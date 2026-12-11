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
        private readonly CodeModeRuntime _rt;
        private readonly ExecutionLog? _log;
        private readonly ExecuteOptions _opts;
        private readonly Dictionary<int, LogEntry>? _replayBySeq;
        private readonly Dictionary<int, LogEntry>? _reuseBySeq;
        private readonly HashSet<int>? _approvedSeqs;
        private readonly List<StandingApproval> _standingApprovals;
        private readonly bool _liveAllowed;
        private readonly Lock _secretsLock = new();
        private readonly List<string> _resolvedSecrets = [];
        private readonly List<string> _warnings = [];

        private int _nextSeq;
        private bool _reuseDiverged;
        public string ExecutionId { get; }
        public int PassNumber { get; }
        public IReadOnlyList<GuestHelper> Helpers => _rt._helpers;
        public string ArgsJson { get; }
        public string? RunContextJson { get; }
        public int ToolCalls { get; private set; }
        public int Replayed { get; private set; }
        public int Reused { get; private set; }
        public long ToolResultBytes { get; private set; }

        public HostGatewaySession(
            CodeModeRuntime rt,
            ExecutionLog? log,
            ExecuteOptions opts,
            Dictionary<int, LogEntry>? replayBySeq,
            Dictionary<int, LogEntry>? reuseBySeq,
            HashSet<int>? approvedSeqs,
            List<StandingApproval> standingApprovals,
            bool liveAllowed,
            string? executionId = null,
            int passNumber = 1,
            string? argsJson = null,
            string? contextJson = null)
        {
            _rt = rt;
            ArgsJson = argsJson ?? "{}";
            RunContextJson = contextJson;
            _log = log;
            _opts = opts;
            _replayBySeq = replayBySeq;
            _reuseBySeq = reuseBySeq;
            _approvedSeqs = approvedSeqs;
            _standingApprovals = standingApprovals;
            _liveAllowed = liveAllowed;
            ExecutionId = log?.ExecutionId ?? executionId ?? "";
            PassNumber = passNumber;

            if (rt._knownSecrets.Length > 0)
            {
                _resolvedSecrets.AddRange(rt._knownSecrets);
            }
        }

        public string[] SnapshotSecrets()
        {
            lock (_secretsLock)
            {
                return _resolvedSecrets.ToArray();
            }
        }

        public void AddWarning(string warning)
        {
            lock (_secretsLock)
            {
                if (!_warnings.Contains(warning, StringComparer.Ordinal))
                {
                    _warnings.Add(warning);
                }
            }
        }

        public string[] SnapshotWarnings()
        {
            lock (_secretsLock)
            {
                return _warnings.ToArray();
            }
        }

        private readonly HashSet<string> _stepNames = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _stepFrom = new(StringComparer.Ordinal);
        private Dictionary<string, RecordedStep>? _recordedSteps;

        private sealed record RecordedStep(int From, int PutSeq, string ValueJson, string StateJson);

        private Dictionary<string, RecordedStep> RecordedSteps()
        {
            if (_recordedSteps is not null)
                return _recordedSteps;
            var map = new Dictionary<string, RecordedStep>(StringComparer.Ordinal);
            if (_replayBySeq is not null)
            {
                foreach (var e in _replayBySeq.Values)
                {
                    if (e.Kind != "call" || e.Tool != StepTools.PutPath || e.Seq is not { } putSeq
                        || e.ArgsJson is null)
                        continue;
                    using var doc = JsonDocument.Parse(e.ArgsJson, GuestJson.ParseOptions);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String
                        || !root.TryGetProperty("from", out var f) || !f.TryGetInt32(out var from))
                        continue;
                    var state = root.TryGetProperty("state", out var s) ? s.GetRawText() : "{}";
                    map.TryAdd(n.GetString()!, new RecordedStep(from, putSeq, e.ResultJson ?? "null", state));
                }
            }

            return _recordedSteps = map;
        }

        private static (string Name, JsonDocument Doc) ReadStepArgs(string canonArgs)
        {
            var doc = JsonDocument.Parse(canonArgs, GuestJson.ParseOptions);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    && !string.IsNullOrEmpty(n.GetString()))
            {
                return (n.GetString()!, doc);
            }

            doc.Dispose();
            throw new ToolFailureException("BadStepName", "A step needs a non-empty string name.");
        }

        /// <summary>step(name, fn), first half: no Seq, no log entry. See <see cref="StepTools"/>.</summary>
        private string HandleStepGet(string canonArgs)
        {
            var (name, doc) = ReadStepArgs(canonArgs);
            doc.Dispose();
            if (!_stepNames.Add(name))
            {
                throw new ToolFailureException(
                    "DuplicateStep", $"Step '{name}' ran twice in one program; step names must be unique.");
            }

            if (RecordedSteps().TryGetValue(name, out var rec))
            {
                if (rec.From != _nextSeq)
                {
                    throw CodemodeException.ReplayDivergence(
                        $"Program diverged at step '{name}': the run recorded it starting at seq {rec.From}, but the program is at seq {_nextSeq}.");
                }

                _nextSeq = rec.PutSeq + 1;
                return $"{{\"done\":true,\"value\":{rec.ValueJson},\"state\":{rec.StateJson}}}";
            }

            _stepFrom[name] = _nextSeq;
            return "{\"done\":false}";
        }

        /// <summary>step(name, fn), second half: records the finished step's value and the state under the next
        /// Seq.</summary>
        private string HandleStepPut(string canonArgs)
        {
            var (name, doc) = ReadStepArgs(canonArgs);
            string valueRaw;
            string stateRaw;
            using (doc)
            {
                valueRaw = doc.RootElement.TryGetProperty("value", out var v) ? v.GetRawText() : "null";
                stateRaw =
                    doc.RootElement.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.Object
                    ? s.GetRawText() : "{}";
            }

            if (!_stepFrom.TryGetValue(name, out var from))
            {
                throw new ToolFailureException("StepNotStarted", $"Step '{name}' was not started with $step.get.");
            }

            var seq = _nextSeq++;
            if (_replayBySeq is not null && _replayBySeq.TryGetValue(seq, out var recorded))
            {
                if (recorded.Tool == StepTools.PutPath && recorded.Kind == "call_failed")
                {
                    var kind = recorded.ErrorType ?? "ToolError";
                    throw new ToolFailureException(
                        kind,
                        ToolFailureException.StripKindPrefix(
                            kind, recorded.ErrorMessage ?? "Failed during original run."));
                }

                throw CodemodeException.ReplayDivergence(
                    $"Program diverged at seq {seq}: recorded {recorded.Tool}, got step '{name}'.");
            }

            if (!_liveAllowed)
            {
                throw CodemodeException.ReplayDivergence(
                    $"Verification expected step '{name}' (seq {seq}) to be in the log, but it was not recorded.");
            }

            // valueRaw and stateRaw are raw JSON slices of the canonical arguments the guest sent: no further
            // normalizing (NormalizeJson would unquote a string value).
            var value = _rt.ScrubOutput(valueRaw, this, "step " + name, _opts.EnableSecretFirewall);
            var state = _rt.ScrubOutput(stateRaw, this, "state", _opts.EnableSecretFirewall);
            var (failureKind, failure) = StepSizeFailure(name, value, state);
            var logged = StepPutLogJson(from, name, state, failure is not null);
            if (failure is not null)
            {
                _log?.Append(new LogEntry
                {
                    Kind = "call_failed",
                    Seq = seq,
                    Tool = StepTools.PutPath,
                    ArgsJson = logged,
                    ErrorType = failureKind,
                    ErrorMessage = failure,
                    Rule = "steps",
                });
                throw new ToolFailureException(failureKind!, failure);
            }

            _log?.Append(new LogEntry
            {
                Kind = "call",
                Seq = seq,
                Tool = StepTools.PutPath,
                ArgsJson = logged,
                ResultJson = value,
                Rule = "steps",
            });
            return "null";
        }
        private (string? Kind, string? Message) StepSizeFailure(string name, string value, string state)
        {
            if (value.Length > _opts.MaxValueBytes)
            {
                return ("ValueTooLarge", $"Step '{name}' result is {value.Length} bytes; the limit is {_opts.MaxValueBytes}.");
            }

            if (state.Length > _opts.MaxValueBytes)
            {
                return ("StateTooLarge",
                    $"state is {state.Length} bytes; the limit is {_opts.MaxValueBytes}. Keep state small; step results can hold the data.");
            }

            return (null, null);
        }

        private static string StepPutLogJson(int from, string name, string state, bool failed)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, GuestJson.WriterOptions))
            {
                w.WriteStartObject();
                w.WriteNumber("from", from);
                w.WriteString("name", name);
                if (!failed && state != "{}")
                {
                    w.WritePropertyName("state");
                    w.WriteRawValue(state);
                }

                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }

        /// <summary>What the guest reported at the end of the run (the <c>report</c> of its <c>done</c> frame, see <see
        /// cref="AcceptReport"/>); null when it reported nothing.</summary>
        public string? RunOutJson { get; private set; }

        private ToolDescriptor? FindTool(string path)
        {
            try
            {
                return _rt.DescribeTool(path);
            }
            catch (CodemodeException)
            {
                return null;
            }
        }

        /// <summary>
        /// Takes what the guest reported besides the result (its <c>done</c> frame's <c>report</c>): scrubs it, checks
        /// the size limits, keeps it as <see cref="RunOutJson"/> and records it in one <c>run_out</c> log entry (not a
        /// policy-gated tool and no Seq, like <c>finish</c>). Returns the error the run must fail with when the report
        /// breaks a limit (the report is then dropped), else null. </summary>
        public ExecutionError? AcceptReport(string? reportJson)
        {
            if (reportJson is null)
                return null;
            var text = _rt.ScrubOutput(reportJson, this, "run output", _opts.EnableSecretFirewall);
            if (text.Length > _opts.MaxValueBytes)
                return new ExecutionError(
                    "ValueTooLarge", $"The run's report is {text.Length} bytes; the limit is {_opts.MaxValueBytes}.");

            if (text.Contains("\"session\"", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(text, GuestJson.ParseOptions);
                if (doc.RootElement.TryGetProperty("session", out var session)
                    && session.GetRawText().Length > _opts.MaxSessionBytes)
                {
                    return new ExecutionError("SessionTooLarge",
                        $"The session is {session.GetRawText().Length} bytes; the limit is {_opts.MaxSessionBytes}.",
                        "Keep less in the session: drop what a later run will not read, or keep big data where a tool can fetch it.");
                }
            }

            RunOutJson = text;
            _log?.Append(new LogEntry { Kind = RunContext.OutEntryKind, Text = text });
            return null;
        }
    }
}
