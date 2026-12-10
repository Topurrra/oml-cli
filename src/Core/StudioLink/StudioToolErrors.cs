using System.Text.RegularExpressions;
using OmlCli.Shared.Studio;

namespace OmlCli.Core.StudioLink;

// Service Studio 11.55.95+ names why one of its OML tools failed with an OML_TOOL_* code in the tool result. Each code
// becomes one oml message that says the exact thing to do. Without a code, the caller keeps Service Studio's own text.
static partial class StudioToolErrors
{
    [GeneratedRegex(@"OML_TOOL_[A-Z_]+")]
    private static partial Regex Code();

    public static string? Explain(string tool, string message, StudioSettings settings)
    {
        var code = Code().Match(message).Value;
        if (code.Length == 0) return null;
        const string again = "then run the same command again.";
        var said = $" (Service Studio said: {message.Trim()})";
        return code switch
        {
            // No quote of Service Studio's text here: it holds nothing but the code.
            "OML_TOOL_TIMEOUT" =>
                $"Service Studio stopped {tool} after {settings.TimeoutOf(tool)} s (its {(StudioSettings.IsWrite(tool) ? "Write" : "Read")} timeout). " +
                $"Raise it in Service Studio's AI agent configuration dialog (MCP Configuration), {again}",
            "OML_TOOL_CODE_REJECTED" =>
                $"Service Studio rejected the code that {tool} sent, and changed nothing. Run oml doctor --selftest to check oml against this Service Studio build, {again}" + said,
            "OML_TOOL_HOST_FAILURE" =>
                $"Service Studio's tool host failed while it ran {tool}. Restart Service Studio and reopen the module, {again}" + said,
            "OML_TOOL_INTEGRITY_CHECK_FAILED" =>
                $"Service Studio's integrity check failed for {tool}: its OML tool files are damaged or changed. Repair or reinstall Service Studio, {again}" + said,
            "OML_TOOL_PROTOCOL_ERROR" =>
                $"Service Studio and oml do not agree on the message format of {tool}. Update Service Studio and oml (oml doctor shows both versions), {again}" + said,
            "OML_TOOL_UNAVAILABLE" =>
                $"Service Studio's OML tools are not available for {tool} right now. Open the module in Service Studio and wait until it has loaded, {again}" + said,
            // Keeps the "<tool>: " prefix: oml query --live reads a refused query from it.
            "OML_TOOL_VERB_FAILURE" =>
                $"{tool}: {message.Trim()} Service Studio ran the tool and the tool itself failed: fix what the message names in the module, {again}",
            _ => null,
        };
    }
}
