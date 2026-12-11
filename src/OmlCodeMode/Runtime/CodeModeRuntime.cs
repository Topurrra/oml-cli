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

/// <summary>
/// Core host runtime coordinating PolicyEngine, hash-chained ExecutionLog, connectors, and pluggable sandboxes.
/// </summary>
public sealed class CodeModeRuntime : IDisposable
{
    private readonly string _dataDir;
    private readonly PolicyEngine _policy;
    private readonly ISandboxExecutor _sandbox;
    private readonly IGatewayRedactor _redactor;
    private readonly string[] _knownSecrets;
    private readonly SkillStore _skills;
    private readonly Dictionary<string, IConnector> _connectors = new(StringComparer.Ordinal);
    private readonly GuestHelper[] _helpers;

    private static GuestHelper[] ValidateHelpers(IEnumerable<GuestHelper>? helpers)
    {
        var list = helpers?.ToArray() ?? [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in list)
        {
            if (!GuestHelper.IsValidName(h.Name))
                throw CodemodeException.ConfigError(
                    $"Helper name '{h.Name}' is not a valid identifier.",
                    "Use letters, digits and underscores, not starting with a digit (the program reads it as helpers.<name>).");
            if (!seen.Add(h.Name))
                throw CodemodeException.ConfigError($"Helper '{h.Name}' is listed twice.");
        }

        return list;
    }

    /// <summary>The helper modules the guest loads as <c>helpers.&lt;name&gt;</c> (none unless the host configured
    /// some).</summary>
    public IReadOnlyList<GuestHelper> Helpers => _helpers;

    /// <summary>The log entry that records which helpers (name and source hash) a run used; null when there are
    /// none.</summary>
    private LogEntry? HelpersEntry()
    {
        if (_helpers.Length == 0)
            return null;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var h in _helpers)
            {
                w.WriteStartObject();
                w.WriteString("name", h.Name);
                w.WriteString("sha256", h.Sha256);
                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        return new LogEntry { Kind = "helpers", Text = Encoding.UTF8.GetString(ms.ToArray()) };
    }

    /// <summary>Fails with ReplayDivergence when the helpers the run recorded differ from the ones this runtime has
    /// now.</summary>
    private void CheckHelpers(List<LogEntry> entries)
    {
        var recorded = entries.FirstOrDefault(static e => e.Kind == "helpers");
        var now = HelpersEntry();
        if (recorded is null || now is null || string.Equals(recorded.Text, now.Text, StringComparison.Ordinal))
            return;
        throw CodemodeException.ReplayDivergence(
            $"The helper modules changed since the run (recorded {recorded.Text}, now {now.Text}).",
            "Restore the original helper files, or re-run the program to record a new execution.");
    }

    public CodeModeRuntime(
        string dataDir,
        PolicyEngine? policy = null,
        ISandboxExecutor? sandbox = null,
        Func<string, string?>? envLookup = null,
        IEnumerable<IConnector>? connectors = null,
        IGatewayRedactor? redactor = null,
        IEnumerable<string>? knownSecrets = null,
        SkillStore? skills = null,
        IEnumerable<GuestHelper>? helpers = null)
    {
        _ = envLookup;
        _helpers = ValidateHelpers(helpers);
        _dataDir = Path.GetFullPath(dataDir);
        _skills = skills ?? new SkillStore(SkillStore.DefaultDir(_dataDir));
        _policy = policy ?? PolicyEngine.CreateDemoDefault();
        _sandbox = sandbox ?? new DeterministicDslExecutor();
        _redactor = redactor ?? GatewaySecretFirewall.Default;
        _knownSecrets =
            knownSecrets?.Where(static s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.Ordinal).ToArray() ?? [];

        var list = connectors?.ToList() ?? [new DemoConnector()];
        foreach (var c in list)
        {
            _connectors[c.Namespace] = c;
        }
    }

    public static CodeModeRuntime CreateDemo(string dataDir) => new(dataDir);

    /// <summary>Stops the server processes of the connectors this runtime holds (stdio MCP servers); nothing else needs
    /// it.</summary>
    public void Dispose()
    {
        foreach (var c in _connectors.Values)
        {
            try { (c as IDisposable)?.Dispose(); }
            catch (Exception) { } // closing a server must not fail the host
        }
    }

    public async Task<ExecutionOutcome> ExecuteAsync(
        string code,
        ExecuteOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new ExecuteOptions();

        Dictionary<int, LogEntry>? reuseBySeq = null;
        if (!string.IsNullOrWhiteSpace(options.ReuseExecutionId))
        {
            var sourcePath = ResolveLogPath(options.ReuseExecutionId);
            var sourceEntries = ExecutionLog.Load(sourcePath, out var sourceProblems);
            if (sourceProblems.Count > 0)
            {
                throw CodemodeException.ReplayDivergence(sourceProblems[0]);
            }

            reuseBySeq = BuildReplayMap(sourceEntries);
        }

        var argsJson = CanonicalArgs(options.ArgsJson, options.MaxValueBytes);
        if (!string.IsNullOrWhiteSpace(options.InjectHelper) && !_helpers.Any(h => h.Name == options.InjectHelper))
        {
            throw CodemodeException.UsageError(
                $"InjectHelper '{options.InjectHelper}' is not a configured helper.",
                _helpers.Length == 0 ? "No helpers are configured (sandbox.helpers)."
                    : "Configured helpers: " + string.Join(", ", _helpers.Select(static h => h.Name)) + ".");
        }

        var contextJson = RunContext.Build(options);
        var id = ExecutionLog.GenerateId();
        using var log = ExecutionLog.Create(_dataDir, id, code, options.AgentName, argsJson: argsJson);
        if (HelpersEntry() is { } helpersEntry)
        {
            log.Append(helpersEntry);
        }

        if (contextJson is not null)
        {
            log.Append(new LogEntry { Kind = RunContext.EntryKind, Text = contextJson });
        }

        return await RunPassAsync(
            log,
            code,
            options,
            replayBySeq: null,
            reuseBySeq: reuseBySeq,
            approvedSeqs: null,
            standingApprovals: [],
            liveAllowed: true,
            passNumber: 1,
            ct,
            argsJson,
            contextJson);
    }

    public ExecutionOutcome Get(string idOrPrefix)
    {
        var path = ResolveLogPath(idOrPrefix);
        var entries = ExecutionLog.Load(path, out var problems);
        if (problems.Count > 0)
        {
            return new ExecutionOutcome(
                ExecutionStatus.Error,
                Path.GetFileNameWithoutExtension(path),
                Error: new ExecutionError(
                    "ReplayDivergence", problems[0], "Execution log failed integrity verification."),
                ExitCode: ExitCodes.VerifyMismatch);
        }

        return ReconstructOutcome(Path.GetFileNameWithoutExtension(path), entries);
    }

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

    /// <summary>
    /// Starts the connectors that load their tool list on first use (<see cref="IStartableConnector"/>: stdio MCP
    /// servers), all at once, so a following <see cref="SearchTools"/>, <see cref="DescribeTool"/> or <see
    /// cref="GenerateStubs"/> lists their tools. A server that fails to start is skipped and reported as "namespace:
    /// reason" in the result (empty when all started). Hosts call it before discovery; running a program never needs
    /// it. </summary>
    public async Task<string[]> StartConnectorsAsync(string? ns = null, CancellationToken ct = default)
    {
        var targets = _connectors.Values.OfType<IStartableConnector>()
            .Where(c => !c.IsStarted && (string.IsNullOrWhiteSpace(ns) || c.Namespace == ns)).ToArray();
        if (targets.Length == 0) return [];

        var failures = new List<string>();
        await Task.WhenAll(targets.Select(async c =>
        {
            try { await c.EnsureStartedAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (failures) failures.Add($"{c.Namespace}: {ex.Message}");
            }
        }));
        return [.. failures.Order(StringComparer.Ordinal)];
    }

    public IReadOnlyList<ToolDescriptor> SearchTools(string? query = null, string? ns = null, int limit = 20)
    {
        IEnumerable<ToolDescriptor> all = _connectors.Values.SelectMany(static c => c.ListTools());
        if (!string.IsNullOrWhiteSpace(ns))
        {
            if (!_connectors.ContainsKey(ns))
            {
                throw CodemodeException.NotFound($"Unknown namespace '{ns}'.");
            }

            all = _connectors[ns].ListTools();
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            all = all.Where(t => terms.All(term =>
                t.Path.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                t.Description.Contains(term, StringComparison.OrdinalIgnoreCase)));
        }

        return all.Take(Math.Clamp(limit, 1, 200)).ToList();
    }

    /// <summary>Every tool, optionally of one namespace, with no result cap (SearchTools caps at 200).</summary>
    public IReadOnlyList<ToolDescriptor> ListAllTools(string? ns = null)
    {
        if (string.IsNullOrWhiteSpace(ns))
        {
            return _connectors.Values.SelectMany(static c => c.ListTools()).ToList();
        }

        if (!_connectors.TryGetValue(ns, out var conn))
        {
            throw CodemodeException.NotFound($"Unknown namespace '{ns}'.");
        }

        return conn.ListTools().ToList();
    }

    /// <summary>Typed Python stubs for every tool (or one namespace): paste into an agent prompt.</summary>
    public string GenerateStubs(string? ns = null) => StubGenerator.GenerateText(ListAllTools(ns));

    public ToolDescriptor DescribeTool(string target)
    {
        var dot = target.IndexOf('.');
        if (dot <= 0 || dot >= target.Length - 1)
        {
            throw CodemodeException.NotFound($"Tool target '{target}' not found. Expected 'namespace.tool'.");
        }

        var ns = target[..dot];
        var name = target[(dot + 1)..];
        if (_connectors.TryGetValue(ns, out var conn))
        {
            var found =
                conn.ListTools().FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            if (found is not null) return found;
        }

        throw CodemodeException.NotFound($"Tool '{target}' not found.");
    }

    public string[] ListExecutions(int limit = 20) => ExecutionLog.ListExecutionIds(_dataDir, limit);

    public string Select(string idOrPrefix, string path)
    {
        var logPath = ResolveLogPath(idOrPrefix);
        var entries = ExecutionLog.Load(logPath, out var problems);
        if (problems.Count > 0)
        {
            throw CodemodeException.ReplayDivergence(problems[0]);
        }

        var outcome = ReconstructOutcome(Path.GetFileNameWithoutExtension(logPath), entries);
        return JsonPathSelector.SelectPath(outcome, entries, path);
    }

    public CheckResult Check(string code)
    {
        var known = new List<string>();
        var unknown = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void InspectTarget(string ns, string tool)
        {
            var target = $"{ns}.{tool}";
            if (!seen.Add(target))
                return;

            if (_connectors.TryGetValue(ns, out var conn) &&
                conn.ListTools().Any(t => string.Equals(t.Name, tool, StringComparison.OrdinalIgnoreCase)))
            {
                known.Add(target);
            }
            else
            {
                unknown.Add(target);
            }
        }

        foreach (Match m in DslCallTargetRegex.Matches(code))
        {
            InspectTarget(m.Groups[1].Value, m.Groups[2].Value);
        }

        foreach (Match m in FuncCallTargetRegex.Matches(code))
        {
            var ns = m.Groups[1].Value;
            var tool = m.Groups[2].Value;
            // For function-call style ns.tool(...), always inspect known namespaces or explicit unknown calls
            if (_connectors.ContainsKey(ns) || !IgnoredCallNamespaces.Contains(ns))
                InspectTarget(ns, tool);
        }

        return new CheckResult(known.ToArray(), unknown.ToArray());
    }

    public PruneResult Prune(int keepLatest = 50, TimeSpan? maxAge = null)
    {
        var dir = ExecutionLog.ExecutionsDir(_dataDir);
        if (!Directory.Exists(dir))
            return new PruneResult(0, 0, 0);

        var keep = Math.Max(0, keepLatest);
        var files = Directory.GetFiles(dir, "ex_*.jsonl")
            .OrderDescending(StringComparer.Ordinal)
            .ToArray();

        var nowUtc = DateTime.UtcNow;
        var deleted = 0;
        var kept = 0;
        long freedBytes = 0;

        for (var i = 0; i < files.Length; i++)
        {
            var path = files[i];
            var overCount = i >= keep;
            var tooOld = maxAge is { } age && (nowUtc - File.GetLastWriteTimeUtc(path)) > age;

            if (overCount || tooOld)
            {
                try
                {
                    var len = new FileInfo(path).Length;
                    File.Delete(path);
                    deleted++;
                    freedBytes += len;
                }
                catch
                {
                    kept++;
                }
            }
            else
            {
                kept++;
            }
        }

        return new PruneResult(deleted, kept, freedBytes);
    }

    public DoctorReport Doctor(string? configPath = null)
    {
        var warnings = new List<string>();
        var ok = true;

        try
        {
            Directory.CreateDirectory(_dataDir);
            var probe = Path.Combine(_dataDir, ".doctor_probe_" + Guid.NewGuid().ToString("N")[..6]);
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            ok = false;
            warnings.Add($"DataDir '{_dataDir}' is not writable: {ex.Message}");
        }

        if (configPath is not null && !File.Exists(configPath))
        {
            ok = false;
            warnings.Add($"Config file '{configPath}' does not exist.");
        }

        if (_connectors.Count == 0)
        {
            warnings.Add("No tool connectors configured.");
        }

        var toolCount = _connectors.Values.Sum(static c => c.ListTools().Count);
        var execDir = ExecutionLog.ExecutionsDir(_dataDir);
        var logCount = Directory.Exists(execDir) ? Directory.GetFiles(execDir, "ex_*.jsonl").Length : 0;

        return new DoctorReport(
            ok,
            _dataDir,
            configPath,
            _connectors.Count,
            toolCount,
            logCount,
            warnings.ToArray());
    }

    private static readonly Regex DslCallTargetRegex = new(
        @"\bcall\s+([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex FuncCallTargetRegex = new(
        @"\b([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly HashSet<string> IgnoredCallNamespaces = new(StringComparer.OrdinalIgnoreCase)
    {
        "json", "math", "re", "os", "sys", "time", "datetime", "itertools", "collections", "functools",
        "self", "this", "console", "string", "list", "dict", "set",
    };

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

    private sealed class HostGatewaySession : IHostGateway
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
            string? failure = null;
            string? failureKind = null;
            if (value.Length > _opts.MaxValueBytes)
            {
                failureKind = "ValueTooLarge";
                failure = $"Step '{name}' result is {value.Length} bytes; the limit is {_opts.MaxValueBytes}.";
            }
            else if (state.Length > _opts.MaxValueBytes)
            {
                failureKind = "StateTooLarge";
                failure =
                    $"state is {state.Length} bytes; the limit is {_opts.MaxValueBytes}. Keep state small; step results can hold the data.";
            }

            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, GuestJson.WriterOptions))
            {
                w.WriteStartObject();
                w.WriteNumber("from", from);
                w.WriteString("name", name);
                if (failure is null && state != "{}")
                {
                    w.WritePropertyName("state");
                    w.WriteRawValue(state);
                }

                w.WriteEndObject();
            }

            var logged = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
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

            if (!_liveAllowed)
            {
                throw CodemodeException.ReplayDivergence(
                    $"Verification expected call seq {seq} ({toolPath}) to be in log, but it was not recorded.");
            }

            if (ToolCalls + Replayed + Reused >= _opts.MaxCalls)
            {
                throw CodemodeException.CallLimitExceeded($"Execution exceeded max_calls ({_opts.MaxCalls}).");
            }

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

            // Prefix reuse from prior execution (only when policy allows, never reusing another execution's ask
            // approvals)
            if (!_reuseDiverged && _reuseBySeq is not null)
            {
                if (_reuseBySeq.TryGetValue(seq, out var reusedEntry) &&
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

                    var isFailure = recorded.Kind is "call_denied" or "call_failed";
                    var defaultKind = recorded.Kind == "call_denied" ? "PolicyDenied" : "ToolError";
                    var defaultMsg =
                        recorded.Kind == "call_denied" ? "Denied during original run." : "Failed during original run.";
                    slots[i] = new BatchSlot(
                        seq, toolPath, canonArgs, "replay", BatchKind.Replay,
                        Result: isFailure ? null : (recorded.ResultJson ?? "null"),
                        Failure: isFailure
                            ? new ToolFailureException(
                                recorded.ErrorType ?? defaultKind,
                                ToolFailureException.StripKindPrefix(
                                    recorded.ErrorType ?? defaultKind, recorded.ErrorMessage ?? defaultMsg))
                            : null);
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
                    var reusedResult =
                        _rt.ScrubOutput(reusedEntry.ResultJson ?? "null", this, toolPath, _opts.EnableSecretFirewall);
                    if (reusedResult.Length > _opts.MaxValueBytes)
                    {
                        var tf =
                            new ToolFailureException(
                                "ValueTooLarge",
                                $"Result size ({reusedResult.Length} bytes) exceeds limit ({_opts.MaxValueBytes}).");
                        slots[i] = new BatchSlot(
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
                        slots[i] = new BatchSlot(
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

            // Phase 2: Bounded parallel dispatch for live calls
            var concurrency = Math.Max(1, _opts.MaxParallelCalls);
            using var gate = new SemaphoreSlim(concurrency, concurrency);
            var liveTasks = new List<Task>(n);

            for (var i = 0; i < n; i++)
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

            // Phase 3: Ordered commit to ExecutionLog and counters in deterministic seq order, returning per-call
            // outcomes
            var outcomes = new BatchCallOutcome[n];

            for (var i = 0; i < n; i++)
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
