using OmlCodeMode.Models;

namespace OmlCodeMode.Sandbox;

/// <summary>
/// Narrow capability boundary exposed to guest code: call/search/describe tools and emit logs.
/// Guest code CANNOT approve, edit policy, inspect host secrets, or write execution logs directly.
/// </summary>
public interface IHostGateway
{
    string ExecutionId { get; }
    int PassNumber { get; }
    Task<string> CallToolAsync(string toolPath, string argsJson, CancellationToken ct = default);
    Task<BatchCallOutcome[]> CallBatchAsync(
        IReadOnlyList<(string ToolPath, string ArgsJson)> calls, CancellationToken ct = default);
    IReadOnlyList<ToolDescriptor> SearchTools(string query, string? ns = null, int limit = 20);
    ToolDescriptor? DescribeTool(string target);
    void Log(string message);

    /// <summary>Include logs in the subprocess result. A host that collects every Log callback can opt out.</summary>
    bool CaptureLogs => true;

    /// <summary>Host-injected helper modules the guest loads as <c>helpers.&lt;name&gt;</c> (read-only data; none by
    /// default).</summary>
    IReadOnlyList<GuestHelper> Helpers => [];

    /// <summary>The typed program arguments of this run as one JSON object (the program sees them as <c>args</c>);
    /// <c>{}</c> when there are none.</summary>
    string ArgsJson => "{}";

    /// <summary>
    /// The host's run context as one JSON object (typed <c>--arg</c> text, prepared namespace, session, which extra
    /// results to report), or null when the run uses none. A guest that implements it gets it as the run frame's
    /// <c>ctx</c> property; the program never sees it. An executor that cannot honor it must say so.</summary>
    string? RunContextJson => null;
}

/// <param name="ReportJson">What the guest reported besides the result (the <c>report</c> object of its <c>done</c>
/// frame: repr, notes, variables, session); null when it reported nothing.</param>
public sealed record SandboxRunResult(
    bool Completed,
    string? ResultJson,
    string Logs,
    ExecutionError? Error = null,
    string? Isolation = null,
    string? ReportJson = null);

public interface ISandboxExecutor
{
    Task<SandboxRunResult> ExecuteAsync(string code, IHostGateway gateway, CancellationToken ct = default);
}
