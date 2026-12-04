using System.Text.RegularExpressions;
using OmlMemory.Security;

namespace OmlMemory.Adapters.OutSystems;

/// <summary>
/// OutSystems-specific secret firewall extending <see cref="DefaultSecretRedactor"/>
/// with LifeTime API bearer tokens and server password checks.
/// </summary>
public sealed class OutSystemsRedactionProvider : IRedactionProvider
{
    public static readonly OutSystemsRedactionProvider Instance = new();

    private static readonly Regex LifeTimeEnvRegex = new(
        @"\bOML_LIFETIME_TOKEN\s*[=:]\s*[""']?[^\s""']{4,}",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromSeconds(2));

    private OutSystemsRedactionProvider() { }

    public IReadOnlyList<RedactionFinding> Scan(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var findings = new List<RedactionFinding>();

        try
        {
            foreach (Match m in LifeTimeEnvRegex.Matches(text))
            {
                findings.Add(new RedactionFinding("LifeTime token", m.Index, m.Index + m.Length));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            findings.Add(new RedactionFinding("unscannable text", 0, text.Length));
        }

        var envToken = Environment.GetEnvironmentVariable("OML_LIFETIME_TOKEN");
        if (envToken is { Length: >= 8 })
        {
            AddExactMatches(text, envToken, "LifeTime token", findings);
        }

        var envPass = Environment.GetEnvironmentVariable("OML_SERVER_PASSWORD");
        if (envPass is { Length: >= 6 })
        {
            AddExactMatches(text, envPass, "server password", findings);
        }

        findings.AddRange(DefaultSecretRedactor.Instance.Scan(text));
        return findings;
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

    private static void AddExactMatches(string text, string secret, string kind, List<RedactionFinding> findings)
    {
        for (var at = text.IndexOf(secret, StringComparison.Ordinal);
             at >= 0;
             at = text.IndexOf(secret, at + secret.Length, StringComparison.Ordinal))
        {
            findings.Add(new RedactionFinding(kind, at, at + secret.Length));
        }
    }
}
