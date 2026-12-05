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
    Task<BatchCallOutcome[]> CallBatchAsync(IReadOnlyList<(string ToolPath, string ArgsJson)> calls, CancellationToken ct = default);
    IReadOnlyList<ToolDescriptor> SearchTools(string query, string? ns = null, int limit = 20);
    ToolDescriptor? DescribeTool(string target);
    void Log(string message);
}

public sealed record SandboxRunResult(
    bool Completed,
    string? ResultJson,
    string Logs,
    ExecutionError? Error = null,
    string? Isolation = null);

public interface ISandboxExecutor
{
    Task<SandboxRunResult> ExecuteAsync(string code, IHostGateway gateway, CancellationToken ct = default);
}
