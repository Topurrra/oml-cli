using OmlCodeMode.Models;

namespace OmlCodeMode.Connectors;

public interface IConnector
{
    string Namespace { get; }
    IReadOnlyList<ToolDescriptor> ListTools();
    Task<string> CallAsync(string toolName, string argsJson, CancellationToken ct = default);
}
