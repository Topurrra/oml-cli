using System.Text.RegularExpressions;

namespace OmlCodeMode.Security;

/// <summary>
/// Redacts secrets and sensitive PII from tool outputs and logs before they reach program code or callers.
/// </summary>
public interface IGatewayRedactor
{
    string Redact(string text, out int redactionCount);
}

/// <summary>
/// Compiled regex + Luhn gateway firewall for scrubbing credentials, tokens, private keys, DB passwords, cards, and SSNs.
/// </summary>
public sealed partial class GatewaySecretFirewall : IGatewayRedactor
{
    private const int RegexTimeoutMs = 1000;

    public static GatewaySecretFirewall Default { get; } = new();

    public string Redact(string text, out int redactionCount)
    {
        redactionCount = 0;
        if (string.IsNullOrEmpty(text))
            return text;

        var current = text;
        var count = 0;

        current = ReplaceWithCount(current, PemPrivateKeyRegex(), "[REDACTED:PRIVATE_KEY]", ref count);
        current = ReplaceWithCount(current, AwsAccessKeyRegex(), "[REDACTED:AWS_KEY]", ref count);
        current = ReplaceWithCount(current, GitHubTokenRegex(), "[REDACTED:GITHUB_TOKEN]", ref count);
        current = ReplaceWithCount(current, StripeKeyRegex(), "[REDACTED:STRIPE_KEY]", ref count);
        current = ReplaceWithCount(current, JwtRegex(), "[REDACTED:JWT]", ref count);

        current = DbUrlPasswordRegex().Replace(current, m =>
        {
            count++;
            return $"{m.Groups[1].Value}[REDACTED]@";
        });

        current = SsnRegex().Replace(current, m =>
        {
            count++;
            return "[REDACTED:SSN]";
        });

        if (ContainsDigit(current))
        {
            current = CreditCardCandidateRegex().Replace(current, m =>
            {
                if (!TryMaskLuhnCard(m.Value, out var masked))
                    return m.Value;
                count++;
                return masked;
            });
        }

        redactionCount = count;
        return current;
    }

    private static string ReplaceWithCount(string input, Regex regex, string replacement, ref int count)
    {
        if (!regex.IsMatch(input))
            return input;

        var localCount = 0;
        var result = regex.Replace(input, _ =>
        {
            localCount++;
            return replacement;
        });
        count += localCount;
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

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(@"\b(?:AKIA|ASIA|AROA|AIDA)[0-9A-Z]{16}\b", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,})\b", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"\b(?:sk|rk|pk)_(?:live|test)_[0-9A-Za-z]{16,}\b", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex StripeKeyRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"((?:postgres|postgresql|mysql|mongodb(?:\+srv)?|redis|rediss|amqp|amqps|mssql|sqlserver)://[^:/@\s]+:)([^@\s]+)@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex DbUrlPasswordRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9-])(?!000|666|9\d\d)\d{3}-(?!00)\d{2}-(?!0000)\d{4}(?![A-Za-z0-9-])", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex SsnRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9.-])(?:\d[ -]?){12,18}\d(?![A-Za-z0-9.-])", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex CreditCardCandidateRegex();
}
