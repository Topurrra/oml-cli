using System.Text.RegularExpressions;

namespace OmlCodeMode.Security;

public sealed record RedactionMatch(string Kind, int Count);

/// <summary>
/// Redacts secrets and sensitive PII from tool outputs and logs before they reach program code or callers.
/// </summary>
public interface IGatewayRedactor
{
    string Redact(string text, out int redactionCount);

    string RedactWithReport(string text, out IReadOnlyList<RedactionMatch> matches)
    {
        var result = Redact(text, out int count);
        matches = count > 0 ? [new RedactionMatch("SECRET", count)] : [];
        return result;
    }
}

/// <summary>
/// Compiled regex + Luhn gateway firewall for scrubbing credentials, tokens, private keys, DB passwords, cards, and
/// SSNs. </summary>
public sealed partial class GatewaySecretFirewall : IGatewayRedactor
{
    private const int RegexTimeoutMs = 1000;

    public static GatewaySecretFirewall Default { get; } = new();

    public string Redact(string text, out int redactionCount)
    {
        var result = RedactWithReport(text, out var matches);
        var total = 0;
        foreach (var m in matches) total += m.Count;
        redactionCount = total;
        return result;
    }

    public string RedactWithReport(string text, out IReadOnlyList<RedactionMatch> matches)
    {
        if (string.IsNullOrEmpty(text))
        {
            matches = [];
            return text;
        }

        var current = text;
        var list = new List<RedactionMatch>();

        current = ReplaceWithKind(current, PemPrivateKeyRegex(), "[REDACTED:PRIVATE_KEY]", "PRIVATE_KEY", list);
        current = ReplaceWithKind(current, AwsAccessKeyRegex(), "[REDACTED:AWS_KEY]", "AWS_KEY", list);
        current = ReplaceWithKind(current, GitHubTokenRegex(), "[REDACTED:GITHUB_TOKEN]", "GITHUB_TOKEN", list);
        current = ReplaceWithKind(current, StripeKeyRegex(), "[REDACTED:STRIPE_KEY]", "STRIPE_KEY", list);
        current = ReplaceWithKind(current, JwtRegex(), "[REDACTED:JWT]", "JWT", list);

        var dbCount = 0;
        current = DbUrlPasswordRegex().Replace(current, m =>
        {
            if (IsPlaceholderValue(m.Groups[2].Value)) return m.Value;
            dbCount++;
            return $"{m.Groups[1].Value}[REDACTED]@";
        });
        if (dbCount > 0) list.Add(new RedactionMatch("DB_URL_PASSWORD", dbCount));

        var ssnCount = 0;
        current = SsnRegex().Replace(current, _ =>
        {
            ssnCount++;
            return "[REDACTED:SSN]";
        });
        if (ssnCount > 0) list.Add(new RedactionMatch("SSN", ssnCount));

        if (ContainsDigit(current))
        {
            var cardCount = 0;
            current = CreditCardCandidateRegex().Replace(current, m =>
            {
                if (!TryMaskLuhnCard(m.Value, out var masked))
                    return m.Value;
                cardCount++;
                return masked;
            });
            if (cardCount > 0) list.Add(new RedactionMatch("CREDIT_CARD", cardCount));
        }

        matches = list;
        return current;
    }

    // Values that stand where a secret would go but are not one ("test", "none", "changeme", a local model's
    // "ollama"). Masking them hides whether a real value is set. Whole value only, case-insensitive, never a
    // prefix: "lm-studio-prod-99" is still a secret.
    private static readonly string[] PlaceholderValues =
        ["none", "null", "nil", "empty", "na", "n/a", "false", "true", "dummy", "fake", "test", "example",
         "changeme", "placeholder", "your-api-key", "your_api_key", "not-needed", "not_needed",
         "ollama", "lm-studio", "lmstudio", "local", "xxx", "xxxx"];

    public static bool IsPlaceholderValue(string value)
    {
        var t = value.AsSpan().Trim(" \t\r\n\"'".AsSpan());
        if (t.IsEmpty) return true;
        foreach (var p in PlaceholderValues)
            if (t.Equals(p.AsSpan(), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string ReplaceWithKind(
        string input, Regex regex, string replacement, string kind, List<RedactionMatch> list)
    {
        if (!regex.IsMatch(input))
            return input;

        var localCount = 0;
        var result = regex.Replace(input, _ =>
        {
            localCount++;
            return replacement;
        });
        if (localCount > 0) list.Add(new RedactionMatch(kind, localCount));
        return result;
    }

    private static bool ContainsDigit(string s)
    {
        foreach (var ch in s)
        {
            if (char.IsAsciiDigit(ch))
                return true;
        }
        return false;
    }

    private static bool TryMaskLuhnCard(string candidate, out string masked)
    {
        masked = string.Empty;
        Span<char> digits = stackalloc char[20];
        var len = 0;
        var hasSpace = false;
        var hasDash = false;

        foreach (var ch in candidate)
        {
            if (char.IsAsciiDigit(ch))
            {
                if (len >= 19)
                    return false;
                digits[len++] = ch;
            }
            else if (ch == ' ')
            {
                hasSpace = true;
            }
            else if (ch == '-')
            {
                hasDash = true;
            }
            else
            {
                return false;
            }
        }

        // Reject mixed separators (e.g., "2026-12-04 183325") and out-of-range lengths
        if (len < 13 || len > 19 || (hasSpace && hasDash))
            return false;

        if (!PassesLuhn(digits[..len]))
            return false;

        var last4 = new string(digits.Slice(len - 4, 4));
        masked = $"**** **** **** {last4}";
        return true;
    }

    private static bool PassesLuhn(ReadOnlySpan<char> digits)
    {
        var sum = 0;
        var alt = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (alt)
            {
                d *= 2;
                if (d > 9) d -= 9;
            }
            sum += d;
            alt = !alt;
        }
        return sum % 10 == 0;
    }

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions
        .CultureInvariant, RegexTimeoutMs)]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(@"\b(?:AKIA|ASIA|AROA|AIDA)[0-9A-Z]{16}\b", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,})\b", RegexOptions
        .CultureInvariant, RegexTimeoutMs)]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"\b(?:sk|rk|pk)_(?:live|test)_[0-9A-Za-z]{16,}\b", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex StripeKeyRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b", RegexOptions
        .CultureInvariant, RegexTimeoutMs)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"((?:postgres|postgresql|mysql|mongodb(?:\+srv)?|redis|rediss|amqp|amqps|mssql|sqlserver)://[^:/@\s]+:)([^@\s]+)@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex DbUrlPasswordRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9-])(?!000|666|9\d\d)\d{3}-(?!00)\d{2}-(?!0000)\d{4}(?![A-Za-z0-9-])", RegexOptions
        .CultureInvariant, RegexTimeoutMs)]
    private static partial Regex SsnRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9.-])(?:\d[ -]?){12,18}\d(?![A-Za-z0-9.-])", RegexOptions
        .CultureInvariant, RegexTimeoutMs)]
    private static partial Regex CreditCardCandidateRegex();
}
