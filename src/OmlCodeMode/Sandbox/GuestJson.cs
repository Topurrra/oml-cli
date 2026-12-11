using System.Text.Json;
using OmlCodeMode.Connectors;

namespace OmlCodeMode.Sandbox;

/// <summary>JSON limits for every frame and value that passes between the host and the guest.</summary>
internal static class GuestJson
{
    /// <summary>Same depth as MCP messages (<see cref="McpStdioConnector.MaxMessageDepth"/>), not the default
    /// 64.</summary>
    public static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = McpStdioConnector.MaxMessageDepth };

    /// <summary>Twice the parse depth, so a value at the limit still fits inside its reply frame.</summary>
    public static readonly JsonWriterOptions WriterOptions = new() { MaxDepth = 2 * McpStdioConnector.MaxMessageDepth };
}
