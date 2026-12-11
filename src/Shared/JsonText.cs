using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Shared;

/// Reading text that may or may not be JSON: a command that printed prose, a file that is half written.
internal static class JsonText
{
    /// The parsed JSON, or null when the text is empty or not JSON.
    public static JsonNode? TryParse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }
}
