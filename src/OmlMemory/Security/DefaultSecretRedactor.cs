using System.Text;
using System.Text.RegularExpressions;

namespace OmlMemory.Security;

/// <summary>
/// Domain-neutral secret &amp; PII disclosure firewall (API tokens, JWTs, private keys,
/// DB URLs with passwords, high-entropy strings, Luhn credit card numbers, and SSA-valid SSNs).
/// Fails closed if any pattern exceeds its timeout.
/// </summary>
public sealed partial class DefaultSecretRedactor : IRedactionProvider
{
    public static readonly DefaultSecretRedactor Instance = new();

    // Source-generated (2 s timeout) so a cold process does not parse and
    // build 20 interpreted regexes on its first Add or Recall; ReadyToRun/NativeAOT precompile the generated code.
    private const RegexOptions Ci = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private const int TimeoutMs = 2000;

    [GeneratedRegex(@"\b(AKIA|ASIA)[A-Z0-9]{16}\b", Ci, TimeoutMs)] private static partial Regex AwsKeyRx();
    [GeneratedRegex(@"\bgh[opusr]_[A-Za-z0-9]{36,}", Ci, TimeoutMs)] private static partial Regex GithubTokenRx();
    [GeneratedRegex(@"\bgithub_pat_[A-Za-z0-9_]{30,}", Ci, TimeoutMs)] private static partial Regex GithubPatRx();
    [GeneratedRegex(@"\bxox[abprs]-[A-Za-z0-9-]{10,}", Ci, TimeoutMs)] private static partial Regex SlackTokenRx();
    [GeneratedRegex(@"https://hooks\.slack\.com/services/T[A-Za-z0-9]+/B[A-Za-z0-9]+/[A-Za-z0-9]+", Ci, TimeoutMs)]
    private static partial Regex SlackWebhookRx();
    [GeneratedRegex(@"\b(sk|rk)_(live|test)_[A-Za-z0-9]{24,}", Ci, TimeoutMs)]
    private static partial Regex StripeKeyRx();
    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b", Ci, TimeoutMs)]
    private static partial Regex JwtRx();
    [GeneratedRegex(@"-----BEGIN ([A-Z]+ )*PRIVATE KEY( BLOCK)?-----", Ci, TimeoutMs)]
    private static partial Regex PrivateKeyRx();
    [GeneratedRegex(@"\b(postgres|postgresql|mysql|mongodb|mongodb\+srv|redis|amqp|sqlserver)://[^\s:/]+:[^\s@]+@[^\s/]+", Ci, TimeoutMs)]
    private static partial Regex DbUrlRx();
    [GeneratedRegex(@"\b0x[a-fA-F0-9]{64}\b", Ci, TimeoutMs)] private static partial Regex EthKeyRx();
    [GeneratedRegex(@"\bsk-ant-[A-Za-z0-9_\-]{20,}", Ci, TimeoutMs)] private static partial Regex AnthropicKeyRx();
    [GeneratedRegex(@"\bsk-(?:proj-)?[A-Za-z0-9_\-]{20,}", Ci, TimeoutMs)] private static partial Regex OpenAiKeyRx();
    [GeneratedRegex(@"\bnpm_[A-Za-z0-9]{36,}", Ci, TimeoutMs)] private static partial Regex NpmTokenRx();
    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9._~+/=-]{16,}", Ci, TimeoutMs)] private static partial Regex BearerRx();
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:password|passwd|pwd)[""']?\s*[:=]\s*[""']?[^\s""';]{6,}", Ci, TimeoutMs)]
    private static partial Regex PasswordValueRx();
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:password|passwd|pwd)\s+is\s+[""']?[^\s""';]{6,}", Ci, TimeoutMs)]
    private static partial Regex PasswordPhraseRx();
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:secret|token|api[_-]?key|account[_-]?key|access[_-]?key|client[_-]?secret|connection[_ -]?string|aws_secret_access_key)[""']?\s*[:=]\s*[""']?[^\s""';]{6,}", Ci, TimeoutMs)]
    private static partial Regex SecretValueRx();
    [GeneratedRegex(@"(?<![A-Za-z0-9+/=_])[A-Za-z0-9+/=_]{32,}(?![A-Za-z0-9+/=_])", RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex LongTokenRx();
    [GeneratedRegex(@"\b(?:\d[ -]?){11,18}\d\b", RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex CardRx();
    [GeneratedRegex(@"\b(\d{3})-(\d{2})-(\d{4})\b", RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex SsnRx();

    private static readonly (string Kind, Regex Rx)[] Compiled =
    [
        ("aws access key", AwsKeyRx()),
        ("github token", GithubTokenRx()),
        ("github fine-grained token", GithubPatRx()),
        ("slack token", SlackTokenRx()),
        ("slack webhook", SlackWebhookRx()),
        ("stripe key", StripeKeyRx()),
        ("JWT", JwtRx()),
        ("private key", PrivateKeyRx()),
        ("database url with password", DbUrlRx()),
        ("ethereum private key", EthKeyRx()),
        ("anthropic key", AnthropicKeyRx()),
        ("openai key", OpenAiKeyRx()),
        ("npm token", NpmTokenRx()),
        ("bearer token", BearerRx()),
        ("password value", PasswordValueRx()),
        ("password phrase", PasswordPhraseRx()),
        ("secret value", SecretValueRx()),
    ];

    private static readonly Regex LongToken = LongTokenRx();
    private static readonly Regex Card = CardRx();
    private static readonly Regex Ssn = SsnRx();

    private DefaultSecretRedactor() { }

    public IReadOnlyList<RedactionFinding> Scan(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        try
        {
            var found = new List<RedactionFinding>();
            foreach (var (kind, rx) in Compiled)
            {
                foreach (Match m in rx.Matches(text))
                {
                    if (ValueLooksSecret(kind, m.Value))
                    {
                        found.Add(new RedactionFinding(kind, m.Index, m.Index + m.Length));
                    }
                }
            }

            foreach (Match m in LongToken.Matches(text))
            {
                var digits = m.Value.Count(char.IsAsciiDigit);
                if (digits > 0 && m.Value.Any(char.IsAsciiLetter) && digits * 10 >= m.Value.Length
                    && !LooksLikeFilePath(text, m) && !LooksLikeLabelledHash(text, m))
                {
                    found.Add(new RedactionFinding("long token", m.Index, m.Index + m.Length));
                }
            }

            foreach (Match m in Card.Matches(text))
            {
                var digits = new string(m.Value.Where(char.IsAsciiDigit).ToArray());
                if (Luhn(digits))
                {
                    found.Add(new RedactionFinding("card number", m.Index, m.Index + m.Length));
                }
            }

            foreach (Match m in Ssn.Matches(text))
            {
                if (ValidSsn(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value))
                {
                    found.Add(new RedactionFinding("social security number", m.Index, m.Index + m.Length));
                }
            }

            return found;
        }
        catch (RegexMatchTimeoutException)
        {
            return [new RedactionFinding("unscannable text", 0, text.Length)];
        }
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

        var found = Scan(text);
        return ApplyMask(text, found);
    }

    public static string ApplyMask(string text, IReadOnlyList<RedactionFinding> findings)
    {
        if (findings.Count == 0)
        {
            return text;
        }

        var ordered = findings.OrderBy(static f => f.Start).ThenByDescending(static f => f.End).ToList();
        var sb = new StringBuilder(text);
        var lastStart = text.Length;

        for (var i = ordered.Count - 1; i >= 0; i--)
        {
            var f = ordered[i];
            if (f.End > lastStart || f.Start >= f.End || f.Start < 0 || f.End > text.Length)
            {
                continue;
            }

            var replacement = MaskOf(f.Kind, text[f.Start..f.End]);
            sb.Remove(f.Start, f.End - f.Start).Insert(f.Start, replacement);
            lastStart = f.Start;
        }

        return sb.ToString();
    }

    /// <summary>
    /// A path or file name such as <c>bench/results/coldbench_before_a448f79.json</c>: the token is joined by '/' or
    /// '_' in short segments and is followed by a dot and a short alphabetic extension. Random secrets have no such
    /// shape.
    /// </summary>
    private static bool LooksLikeFilePath(string text, Match m)
    {
        var end = m.Index + m.Length;
        if (end + 2 >= text.Length || text[end] != '.') return false;

        var ext = 0;
        while (end + 1 + ext < text.Length && char.IsAsciiLetterOrDigit(text[end + 1 + ext])) ext++;
        if (ext is < 1 or > 8 || !char.IsAsciiLetter(text[end + 1])) return false;

        var v = m.Value;
        if (v.IndexOfAny(['/', '_']) < 0) return false;
        var segLen = 0;
        foreach (var c in v)
        {
            if (c is '/' or '_')
            {
                segLen = 0;
            }
            else if (++segLen > 20)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// A lowercase hex digest (git commit, SHA, MD5) that the surrounding words label as one. A bare hex string with no
    /// such label stays refused, because it looks exactly like a hex API key.
    /// </summary>
    private static bool LooksLikeLabelledHash(string text, Match m)
    {
        var v = m.Value;
        if (v.Length > 64) return false;
        foreach (var c in v)
        {
            if (!(char.IsAsciiDigit(c) || (c >= 'a' && c <= 'f'))) return false;
        }

        var from = Math.Max(0, m.Index - 32);
        var before = text.AsSpan(from, m.Index - from);
        foreach (var label in (ReadOnlySpan<string>)["commit", "sha", "hash", "revision", "checksum", "digest"])
        {
            if (before.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }

        return false;
    }

    private static bool ValueLooksSecret(string kind, string match)
    {
        if (kind is not ("secret value" or "password phrase"))
        {
            return true;
        }

        var value = kind == "secret value"
            ? match[(match.IndexOfAny([':', '=']) + 1)..]
            : match[(match.LastIndexOf(' ') + 1)..];

        return kind == "secret value"
            ? value.Any(char.IsAsciiDigit)
            : value.Any(static c => !char.IsAsciiLetter(c) && c is not ('"' or '\''));
    }

    private static string MaskOf(string kind, string raw)
    {
        if (kind == "card number")
        {
            var digits = new string(raw.Where(char.IsAsciiDigit).ToArray());
            return digits.Length >= 4 ? "**** **** **** " + digits[^4..] : "[REDACTED]";
        }

        if (kind == "private key") return "[PRIVATE KEY]";
        if (kind is "unscannable text" or "password value" or "password phrase" or "secret value") return "[REDACTED]";
        if (raw.Length <= 8) return "[REDACTED]";
        return raw[..4] + "***" + raw[^4..];
    }

    private static bool Luhn(string digits)
    {
        if (digits.Length is < 12 or > 19) return false;
        var sum = 0;
        var doubled = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (doubled)
            {
                d *= 2;
                if (d > 9) d -= 9;
            }

            sum += d;
            doubled = !doubled;
        }

        return sum % 10 == 0;
    }

    private static bool ValidSsn(string area, string group, string serial) =>
        !(area == "000" || area == "666" || area.StartsWith('9') || group == "00" || serial == "0000");
}
