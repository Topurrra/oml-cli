namespace OmlCodeMode.Errors;

/// <summary>
/// Stable exit codes and typed errors matching docs/INTERFACE.md.
/// </summary>
public static class ExitCodes
{
    public const int Ok = 0;
    public const int Failed = 1;
    public const int Usage = 2;
    public const int Paused = 3;
    public const int VerifyMismatch = 4;
    public const int NotFound = 5;
    public const int Running = 6;
    /// <summary><c>wait</c> on a detached job that was stopped with <c>cancel</c>.</summary>
    public const int Cancelled = 7;
    public const int Interrupted = 130;
}

public class CodemodeException(string type, string message, int exitCode = ExitCodes.Failed, string? hint = null)
    : Exception(message)
{
    public string Type { get; } = type;
    public int ExitCode { get; } = exitCode;
    public string? Hint { get; } = hint;

    public static CodemodeException ConfigError(string message, string? hint = null) =>
        new("ConfigError", message, ExitCodes.Usage, hint);

    public static CodemodeException UsageError(string message, string? hint = null) =>
        new("UsageError", message, ExitCodes.Usage, hint);

    public static CodemodeException StateError(string message, string? hint = null) =>
        new("StateError", message, ExitCodes.Usage, hint);

    public static CodemodeException TerminalRequired(
        string message = "Approving requires an interactive terminal on stdin.", string? hint = null) =>
        new("TerminalRequired", message, ExitCodes.Usage, hint ?? "Run 'approve' from an interactive terminal.");

    public static CodemodeException NotFound(string message, string? hint = null) =>
        new("NotFound", message, ExitCodes.NotFound, hint);

    public static CodemodeException Busy(string message, string? hint = null) =>
        new("Busy", message, ExitCodes.Failed, hint);

    public static CodemodeException PolicyDenied(string message, string? hint = null) =>
        new("PolicyDenied", message, ExitCodes.Failed, hint);

    public static CodemodeException CallLimitExceeded(string message, string? hint = null) =>
        new("CallLimitExceeded", message, ExitCodes.Failed, hint);

    public static CodemodeException ReplayDivergence(string message, string? hint = null) =>
        new("ReplayDivergence", message, ExitCodes.VerifyMismatch, hint);
}

/// <summary>
/// A tool or policy failure exposed inside the guest program as ToolError (catchable in script; if uncaught, ends
/// execution). </summary>
public sealed class ToolFailureException(string kind, string message, string? hint = null)
    : Exception($"{kind}: {message}")
{
    public string Kind { get; } = kind;
    public string? Hint { get; } = hint;

    /// <summary>The bare message without the "Kind: " prefix. Record this in logs; Message adds the prefix.</summary>
    public string Detail { get; } = message;

    /// <summary>Removes one leading "kind: " written by older logs that recorded the prefixed Message.</summary>
    public static string StripKindPrefix(string? kind, string message)
    {
        if (!string.IsNullOrEmpty(kind))
        {
            var prefix = kind + ": ";
            if (message.StartsWith(prefix, StringComparison.Ordinal))
                return message[prefix.Length..];
        }
        return message;
    }
}

public sealed class PauseExecutionException : Exception
{
    public OmlCodeMode.Models.PendingCall[] PendingCalls { get; }
    public string Tool => PendingCalls[0].Tool;
    public int Seq => PendingCalls[0].Seq;
    public string ArgsJson => PendingCalls[0].ArgsJson;
    public string Rule => PendingCalls[0].Rule;

    public PauseExecutionException(string tool, int seq, string argsJson, string rule)
        : base($"Paused waiting approval for {tool} (seq={seq}).")
    {
        PendingCalls = [new OmlCodeMode.Models.PendingCall(seq, tool, argsJson, rule, ArgsTruncated: false)];
    }

    public PauseExecutionException(OmlCodeMode.Models.PendingCall[] pendingCalls)
        : base($"Paused waiting approval for {pendingCalls.Length} call(s).")
    {
        PendingCalls = pendingCalls.Length > 0
            ? pendingCalls
            : throw new ArgumentException("At least one pending call is required.", nameof(pendingCalls));
    }
}
