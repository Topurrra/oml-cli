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

/// <summary>
/// Reject a write containing secrets by default. Redact replaces detected spans before validation.
/// </summary>
public enum SecretMode
{
    /// <summary>Refuse the whole write with a <c>MemoryException</c> (exit code 2). The default.</summary>
    Refuse = 0,

    /// <summary>
    /// Store the record with every secret span replaced by an explicit <c>[REDACTED:kind]</c> marker. Secret-bearing
    /// entities and tags are dropped; a secret in the scope, an unscannable text, or any residue the redaction cannot
    /// clear still refuses the write, so the mode never weakens the fail-closed guarantees.
    /// </summary>
    Redact = 1,
}
