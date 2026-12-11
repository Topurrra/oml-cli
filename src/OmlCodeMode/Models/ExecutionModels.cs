namespace OmlCodeMode.Models;

public static class ExecutionStatus
{
    public const string Completed = "completed";
    public const string Paused = "paused";
    public const string Error = "error";
    public const string Rejected = "rejected";
    public const string Running = "running";
}

public static class VerificationStatus
{
    public const string None = "none";
    public const string ReplayOk = "replay-ok";
    public const string ReplayFailed = "replay-failed";
}

public sealed record ToolDescriptor(
    string Namespace,
    string Name,
    string Description,
    string Signature,
    string PolicyHint,
    Dictionary<string, string>? Parameters = null,
    string? InputSchemaJson = null)
{
    public string Path => $"{Namespace}.{Name}";
}

public sealed record PendingCall(
    int Seq,
    string Tool,
    string ArgsJson,
    string Rule,
    bool ArgsTruncated = false);

public sealed record StandingApproval(
    string[] Tools,
    string By,
    string GivenUtc,
    string? ExpiresUtc,
    int Calls);

public sealed record ExecutionStats(
    int ToolCalls,
    int Replayed,
    int Reused,
    long ToolResultBytes,
    double DurationMs,
    string? Isolation = null);

public sealed record ExecutionError(
    string Type,
    string Message,
    string? Hint = null,
    string? Traceback = null);

public sealed record ExecutionOutcome(
    string Status,
    string ExecutionId,
    string? ResultJson = null,
    bool ResultTruncated = false,
    int? ResultChars = null,
    string? ResultShape = null,
    string Verification = VerificationStatus.None,
    PendingCall[]? Pending = null,
    StandingApproval[]? StandingApprovals = null,
    ExecutionError? Error = null,
    string? Logs = null,
    int? LogsDroppedChars = null,
    ExecutionStats? Stats = null,
    string? Hint = null,
    string[]? Warnings = null,
    int ExitCode = 0,
    string? ResultRepr = null,
    bool ResultIsRepr = false,
    string[]? Notes = null,
    string? VariablesJson = null,
    string? VariableReprsJson = null,
    OmittedVariable[]? VariablesOmitted = null,
    string? SessionJson = null);

/// <summary>A top-level variable of a failed program that was left out of the kept variables (over the budget): its
/// name and size in characters.</summary>
public sealed record OmittedVariable(string Name, int Chars);

public sealed record BatchCallOutcome(
    bool Ok,
    string? ResultJson = null,
    ExecutionError? Error = null);

public sealed record ExecuteOptions(
    string? AgentName = null,
    int MaxCalls = 100,
    int MaxResultChars = 0,
    int MaxLogChars = 0,
    int MaxValueBytes = 2 * 1024 * 1024,
    int MaxParallelCalls = 16,
    int TimeoutMs = 60_000,
    string? ReuseExecutionId = null,
    bool EnableSecretFirewall = false,
    int CallTimeoutMs = 0,
    IReadOnlyDictionary<string, int>? ToolTimeoutsMs = null,
    string? ArgsJson = null,
    string? ArgsTextJson = null,
    int ResultReprChars = 0,
    bool Notes = false,
    int VarsBudget = 0,
    string? SessionJson = null,
    int MaxSessionBytes = 256 * 1024,
    string? NamespaceJson = null,
    string? InjectHelper = null,
    string? SessionName = null,
    string[]? ExecRules = null);

public sealed record ApproveOptions(
    bool HasTerminal = false,
    bool SameTool = false,
    bool AllRemaining = false,
    bool AllowStandingApprovals = true,
    string By = "operator",
    TimeSpan? StandingTtl = null,
    StandingMode? MaxStanding = null,
    TimeSpan? MaxPausedAge = null,
    bool AllowStale = false);

/// <summary>How much of a standing approval a host allows: none, the pending tools only, or every later call.</summary>
public enum StandingMode
{
    Off,
    SameTool,
    All,
}

public sealed record CheckResult(
    string[] Tools,
    string[] Unknown);

public sealed record PruneResult(
    int Deleted,
    int Kept,
    long FreedBytes);

public sealed record DoctorReport(
    bool Ok,
    string DataDir,
    string? ConfigPath,
    int ConnectorCount,
    int ToolCount,
    int ExecutionLogCount,
    string[] Warnings);
