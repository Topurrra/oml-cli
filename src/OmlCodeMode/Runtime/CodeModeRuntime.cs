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
public sealed partial class CodeModeRuntime : IDisposable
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

}
