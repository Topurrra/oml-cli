using System.Text;
using System.Text.RegularExpressions;

namespace OmlMemory.Security;

/// <summary>
/// Domain-neutral secret &amp; PII disclosure firewall (API tokens, JWTs, private keys,
/// DB URLs with passwords, high-entropy strings, Luhn credit card numbers, and SSA-valid SSNs).
/// Fails closed if any pattern exceeds its timeout.
/// </summary>
public sealed class DefaultSecretRedactor : IRedactionProvider
{
    public static readonly DefaultSecretRedactor Instance = new();

    private static readonly (string Kind, string Pattern)[] Patterns =
    [
        ("aws access key", @"\b(AKIA|ASIA)[A-Z0-9]{16}\b"),
        ("github token", @"\bgh[opusr]_[A-Za-z0-9]{36,}"),
        ("github fine-grained token", @"\bgithub_pat_[A-Za-z0-9_]{30,}"),
        ("slack token", @"\bxox[abprs]-[A-Za-z0-9-]{10,}"),
        ("slack webhook", @"https://hooks\.slack\.com/services/T[A-Za-z0-9]+/B[A-Za-z0-9]+/[A-Za-z0-9]+"),
        ("stripe key", @"\b(sk|rk)_(live|test)_[A-Za-z0-9]{24,}"),
        ("JWT", @"\beyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b"),
        ("private key", @"-----BEGIN ([A-Z]+ )*PRIVATE KEY( BLOCK)?-----"),
        ("database url with password", @"\b(postgres|postgresql|mysql|mongodb|mongodb\+srv|redis|amqp|sqlserver)://[^\s:/]+:[^\s@]+@[^\s/]+"),
        ("ethereum private key", @"\b0x[a-fA-F0-9]{64}\b"),
        ("anthropic key", @"\bsk-ant-[A-Za-z0-9_\-]{20,}"),
        ("openai key", @"\bsk-(?:proj-)?[A-Za-z0-9_\-]{20,}"),
        ("npm token", @"\bnpm_[A-Za-z0-9]{36,}"),
        ("bearer token", @"\bBearer\s+[A-Za-z0-9._~+/=-]{16,}"),
        ("password value", @"(?<![A-Za-z0-9])(?:password|passwd|pwd)[""']?\s*[:=]\s*[""']?[^\s""';]{6,}"),
        ("password phrase", @"(?<![A-Za-z0-9])(?:password|passwd|pwd)\s+is\s+[""']?[^\s""';]{6,}"),
        ("secret value", @"(?<![A-Za-z0-9])(?:secret|token|api[_-]?key|account[_-]?key|access[_-]?key|client[_-]?secret|connection[_ -]?string|aws_secret_access_key)[""']?\s*[:=]\s*[""']?[^\s""';]{6,}"),
    ];

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    private static readonly (string Kind, Regex Rx)[] Compiled = Patterns
        .Select(static p => (p.Kind, new Regex(p.Pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, RegexTimeout)))
        .ToArray();

    private static readonly Regex LongToken = new(@"(?<![A-Za-z0-9+/=_])[A-Za-z0-9+/=_]{32,}(?![A-Za-z0-9+/=_])", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex Card = new(@"\b(?:\d[ -]?){11,18}\d\b", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex Ssn = new(@"\b(\d{3})-(\d{2})-(\d{4})\b", RegexOptions.CultureInvariant, RegexTimeout);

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
                if (digits > 0 && m.Value.Any(char.IsAsciiLetter) && digits * 10 >= m.Value.Length)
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
