using OmlCodeMode.Models;

namespace OmlCodeMode.Connectors;

public interface IConnector
{
    string Namespace { get; }
    IReadOnlyList<ToolDescriptor> ListTools();
    Task<string> CallAsync(string toolName, string argsJson, CancellationToken ct = default);
}

/// <summary>
/// A connector whose tool list is only known once it has started (a stdio MCP server starts on its first use). A host calls
/// <see cref="CodeModeRuntime.StartConnectorsAsync"/> before search, describe and stubs so those show the server's tools.
/// </summary>
public interface IStartableConnector : IConnector
{
    bool IsStarted { get; }
    Task EnsureStartedAsync(CancellationToken ct = default);
}
