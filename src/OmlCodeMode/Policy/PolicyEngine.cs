using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OmlCodeMode.Models;

namespace OmlCodeMode.Policy;

public enum PolicyAction
{
    Allow = 0,
    Ask = 1,
    Deny = 2,
}

public sealed record PolicyRule(
    string Pattern,
    PolicyAction Action,
    string Name = "",
    Dictionary<string, string>? ArgPatterns = null)
{
    private readonly Regex _glob = CompileFnmatch(Pattern);

    public bool Matches(string toolPath) => _glob.IsMatch(toolPath);

    internal static bool GlobMatch(string input, string pattern) =>
        CompileFnmatch(pattern).IsMatch(input);

    internal static Regex CompileFnmatch(string pattern)
    {
        var sb = new StringBuilder(pattern.Length * 2 + 4);
        sb.Append(@"\A");
        var i = 0;
        var n = pattern.Length;
        while (i < n)
        {
            var c = pattern[i++];
            if (c == '*')
            {
                sb.Append(".*");
            }
            else if (c == '?')
            {
                sb.Append('.');
            }
            else if (c == '[')
            {
                var j = i;
                if (j < n && pattern[j] == '!') j++;
                if (j < n && pattern[j] == ']') j++;
                while (j < n && pattern[j] != ']') j++;
                if (j >= n)
                {
                    sb.Append(@"\[");
                }
                else
                {
                    var stuff = pattern[i..j];
                    i = j + 1;
                    sb.Append('[');
                    var idx = 0;
                    if (stuff.Length > 0 && stuff[0] == '!')
                    {
                        sb.Append('^');
                        idx = 1;
                    }
                    else if (stuff.Length > 0 && stuff[0] == '^')
                    {
                        sb.Append(@"\^");
                        idx = 1;
                    }

                    if (idx < stuff.Length && stuff[idx] == ']')
                    {
                        sb.Append(@"\]");
                        idx++;
                    }

                    for (; idx < stuff.Length; idx++)
                    {
                        var sc = stuff[idx];
                        if (sc is '\\' or '[' or ']')
                        {
                            sb.Append('\\');
                        }
                        sb.Append(sc);
                    }

                    sb.Append(']');
                }
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append(@"\z");
        return new Regex(
            sb.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }
}

public sealed record PolicyDecision(PolicyAction Action, string RuleName, bool CoveredByStandingApproval = false);

/// <summary>
/// High-speed indexed host policy engine enforcing strict deny-before-approval and fail-closed default semantics.
/// </summary>
public sealed partial class PolicyEngine
{
    private readonly RuleIndex _denyIndex = new();
    private readonly RuleIndex _allowIndex = new();
    private readonly RuleIndex _askIndex = new();
    private readonly PolicyAction _defaultAction;

    public PolicyEngine(IEnumerable<PolicyRule>? rules = null, PolicyAction defaultAction = PolicyAction.Ask)
    {
        _defaultAction = defaultAction;
        if (rules is null) return;
        foreach (var r in rules)
        {
            switch (r.Action)
            {
                case PolicyAction.Deny: _denyIndex.Add(r); break;
                case PolicyAction.Allow: _allowIndex.Add(r); break;
                case PolicyAction.Ask: _askIndex.Add(r); break;
            }
        }
    }

    public static PolicyEngine CreateDemoDefault() => new(
    [
        new PolicyRule("demo.drop_*", PolicyAction.Deny, "deny-destructive-drop"),
        new PolicyRule("demo.echo", PolicyAction.Allow, "allow-read"),
        new PolicyRule("demo.add", PolicyAction.Allow, "allow-read"),
        new PolicyRule("demo.list_*", PolicyAction.Allow, "allow-read"),
        new PolicyRule("demo.get_*", PolicyAction.Allow, "allow-read"),
        new PolicyRule("demo.delete_*", PolicyAction.Ask, "ask-delete"),
    ]);

    public PolicyDecision Evaluate(
        string toolPath,
        IReadOnlyList<StandingApproval>? standingApprovals,
        IReadOnlySet<int>? approvedSeqs,
        int seq,
        DateTimeOffset? nowUtc = null,
        string? argsJson = null)
    {
        // 1. Explicit DENY rules ALWAYS beat everything (deny > ask > allow)
        if (_denyIndex.TryMatch(toolPath, argsJson, out var denyRule))
        {
            return new PolicyDecision(PolicyAction.Deny, denyRule);
        }

        // 2. Explicit ASK rules beat Allow rules! Can still be satisfied by explicit per-execution approval.
        if (_askIndex.TryMatch(toolPath, argsJson, out var explicitAskRule))
        {
            if (TryMatchApproval(toolPath, standingApprovals, approvedSeqs, seq, nowUtc, out var approvedDecision))
            {
                return approvedDecision;
            }
            return new PolicyDecision(PolicyAction.Ask, explicitAskRule);
        }

        // 3. Explicit ALLOW rules
        if (_allowIndex.TryMatch(toolPath, argsJson, out var allowRule))
        {
            return new PolicyDecision(PolicyAction.Allow, allowRule);
        }

        // 4. Per-execution explicit seq approval or standing approval for default/ask rules
        if (TryMatchApproval(toolPath, standingApprovals, approvedSeqs, seq, nowUtc, out var fallbackApproved))
        {
            return fallbackApproved;
        }

        // 5. Configured default (fail-closed Ask by default)
        return new PolicyDecision(_defaultAction, "default");
    }

    private static bool TryMatchApproval(
        string toolPath,
        IReadOnlyList<StandingApproval>? standingApprovals,
        IReadOnlySet<int>? approvedSeqs,
        int seq,
        DateTimeOffset? nowUtc,
        out PolicyDecision decision)
    {
        if (approvedSeqs is not null && approvedSeqs.Contains(seq))
        {
            decision = new PolicyDecision(PolicyAction.Allow, "approved-seq");
            return true;
        }

        if (standingApprovals is not null && standingApprovals.Count > 0)
        {
            var now = nowUtc ?? DateTimeOffset.UtcNow;
            foreach (var sa in standingApprovals)
            {
                // Fail closed: an expiry that cannot be read ends the approval, it never makes it permanent.
                if (sa.ExpiresUtc is not null &&
                    (!DateTimeOffset.TryParse(sa.ExpiresUtc, CultureInfo.InvariantCulture,
                         DateTimeStyles.AssumeUniversal, out var exp) ||
                     exp <= now))
                {
                    continue;
                }

                foreach (var pat in sa.Tools)
                {
                    if (pat == "*" || string.Equals(pat, toolPath, StringComparison.Ordinal))
                    {
                        decision =
                            new PolicyDecision(
                                PolicyAction.Allow, "standing-approval", CoveredByStandingApproval: true);
                        return true;
                    }
                }
            }
        }

        decision = default!;
        return false;
    }
}

/// <summary>
/// Resolves ${ENV_NAME} credential references strictly on the host and scrubs resolved secret values
/// from any guest-visible or persisted output.
/// </summary>
public static partial class CredentialResolver
{
    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex EnvRefRegex();

    public static string Resolve(string input, Func<string, string?>? lookup, out List<string> resolvedSecrets)
    {
        var secrets = new List<string>();
        if (string.IsNullOrEmpty(input))
        {
            resolvedSecrets = secrets;
            return input;
        }

        var replaced = EnvRefRegex().Replace(input, m =>
        {
            var name = m.Groups[1].Value;
            var val = (lookup ?? Environment.GetEnvironmentVariable)(name);
            if (!string.IsNullOrEmpty(val))
            {
                secrets.Add(val);
                return val;
            }

            return m.Value;
        });

        resolvedSecrets = secrets;
        return replaced;
    }

    public static string Scrub(string text, IReadOnlyList<string> secrets)
    {
        if (string.IsNullOrEmpty(text) || secrets.Count == 0) return text;
        var res = text;
        foreach (var s in secrets)
        {
            if (s.Length >= 4)
            {
                res = res.Replace(s, "[REDACTED]", StringComparison.Ordinal);
            }
        }

        return res;
    }
}

