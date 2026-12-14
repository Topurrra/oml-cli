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
    [GeneratedRegex(@"(?<![A-Za-z0-9+/=_])[A-Za-z0-9+/=_]{32,}(?![A-Za-z0-9+/=_])", RegexOptions.CultureInvariant,
        TimeoutMs)]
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
            // EnumerateMatches: the struct enumerator reports the same matches in the same order as Matches without
            // a Match/MatchCollection object per pattern; matched text is materialised only where a check needs it.
            // The runner deadline behind the pattern timeouts applies to the enumeration alike (verified against a
            // catastrophic pattern: both throw RegexMatchTimeoutException), so a timeout still fails closed.
            var found = new List<RedactionFinding>();
            foreach (var (kind, rx) in Compiled)
            {
                foreach (var m in rx.EnumerateMatches(text))
                {
                    if (ValueLooksSecret(kind, text.AsSpan(m.Index, m.Length)))
                    {
                        found.Add(new RedactionFinding(kind, m.Index, m.Index + m.Length));
                    }
                }
            }

            foreach (var m in LongToken.EnumerateMatches(text))
            {
                var span = text.AsSpan(m.Index, m.Length);
                var digits = 0;
                var letters = 0;
                foreach (var c in span)
                {
                    if (char.IsAsciiDigit(c)) digits++;
                    else if (char.IsAsciiLetter(c)) letters++;
                }

                if (digits > 0 && letters > 0 && digits * 10 >= span.Length
                    && !LooksLikeFilePath(text, m.Index, m.Length) && !LooksLikeLabelledHash(text, m.Index, m.Length))
                {
                    found.Add(new RedactionFinding("long token", m.Index, m.Index + m.Length));
                }
            }

            // The card pattern matches at most 18 digits with single separators (37 chars), so one stack buffer
            // outside the loop covers every match.
            Span<char> cardDigits = stackalloc char[40];
            foreach (var m in Card.EnumerateMatches(text))
            {
                var dn = 0;
                foreach (var c in text.AsSpan(m.Index, m.Length))
                {
                    if (char.IsAsciiDigit(c)) cardDigits[dn++] = c;
                }

                if (Luhn(cardDigits[..dn]))
                {
                    found.Add(new RedactionFinding("card number", m.Index, m.Index + m.Length));
                }
            }

            foreach (var m in Ssn.EnumerateMatches(text))
            {
                // The pattern (\d{3})-(\d{2})-(\d{4}) matches exactly 11 characters, so the three groups are
                // fixed slices of the match (what m.Groups[1..3] named before).
                var span = text.AsSpan(m.Index, m.Length);
                if (span.Length == 11 && ValidSsn(span[..3], span.Slice(4, 2), span.Slice(7, 4)))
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
    private static bool LooksLikeFilePath(string text, int index, int length)
    {
        var end = index + length;
        if (end + 2 >= text.Length || text[end] != '.') return false;

        var ext = 0;
        while (end + 1 + ext < text.Length && char.IsAsciiLetterOrDigit(text[end + 1 + ext])) ext++;
        if (ext is < 1 or > 8 || !char.IsAsciiLetter(text[end + 1])) return false;

        var v = text.AsSpan(index, length);
        if (v.IndexOfAny('/', '_') < 0) return false;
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
    private static bool LooksLikeLabelledHash(string text, int index, int length)
    {
        var v = text.AsSpan(index, length);
        if (v.Length > 64) return false;
        foreach (var c in v)
        {
            if (!(char.IsAsciiDigit(c) || (c >= 'a' && c <= 'f'))) return false;
        }

        var from = Math.Max(0, index - 32);
        var before = text.AsSpan(from, index - from);
        foreach (var label in (ReadOnlySpan<string>)["commit", "sha", "hash", "revision", "checksum", "digest"])
        {
            if (before.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }

        return false;
    }

    private static bool ValueLooksSecret(string kind, ReadOnlySpan<char> match)
    {
        if (kind is not ("secret value" or "password phrase"))
        {
            return true;
        }

        var value = kind == "secret value"
            ? match[(match.IndexOfAny(':', '=') + 1)..]
            : match[(match.LastIndexOf(' ') + 1)..];

        if (kind == "secret value")
        {
            foreach (var c in value)
            {
                if (char.IsAsciiDigit(c)) return true;
            }

            return false;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiLetter(c) && c is not ('"' or '\'')) return true;
        }

        return false;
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

    private static bool Luhn(ReadOnlySpan<char> digits)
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

    private static bool ValidSsn(ReadOnlySpan<char> area, ReadOnlySpan<char> group, ReadOnlySpan<char> serial) =>
        !(area.SequenceEqual("000") || area.SequenceEqual("666") || area.StartsWith('9') ||
          group.SequenceEqual("00") || serial.SequenceEqual("0000"));
}
