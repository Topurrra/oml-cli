using OmlMemory.Security;

namespace OmlMemory.Adapters.OutSystems;

/// <summary>
/// OutSystems secret firewall: <see cref="DefaultSecretRedactor"/>, with no extra rules.
/// </summary>
public sealed class OutSystemsRedactionProvider : IRedactionProvider
{
    public static readonly OutSystemsRedactionProvider Instance = new();

    private OutSystemsRedactionProvider() { }

    public IReadOnlyList<RedactionFinding> Scan(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        return DefaultSecretRedactor.Instance.Scan(text).ToList();
    }

    public string? FindFirst(string text)
    {
        var scan = Scan(text);
        return scan.Count == 0 ? null : scan[0].Kind;
    }

    public string Mask(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        return DefaultSecretRedactor.ApplyMask(text, Scan(text));
    }
}
