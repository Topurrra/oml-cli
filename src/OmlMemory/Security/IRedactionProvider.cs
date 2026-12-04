namespace OmlMemory.Security;

public sealed record RedactionFinding(string Kind, int Start, int End);

/// <summary>
/// Pluggable secret and PII disclosure firewall evaluated prior to persisting and during recall.
/// </summary>
public interface IRedactionProvider
{
    string? FindFirst(string text);
    string Mask(string text);
    IReadOnlyList<RedactionFinding> Scan(string text);
}
