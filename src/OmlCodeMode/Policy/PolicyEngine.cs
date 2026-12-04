using System.Text.RegularExpressions;
using OmlCodeMode.Models;

namespace OmlCodeMode.Policy;

public enum PolicyAction
{
    Allow = 0,
    Ask = 1,
    Deny = 2,
}

public sealed record PolicyRule(string Pattern, PolicyAction Action, string Name = "")
{
    private readonly Regex _glob = CompileGlob(Pattern);

    public bool Matches(string toolPath) => _glob.IsMatch(toolPath);

    private static Regex CompileGlob(string pattern)
    {
        var escaped = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return new Regex(escaped, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }
}

public sealed record PolicyDecision(PolicyAction Action, string RuleName, bool CoveredByStandingApproval = false);

/// <summary>
/// High-speed indexed host policy engine enforcing strict deny-before-approval and fail-closed default semantics.
/// </summary>
public sealed class PolicyEngine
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
        DateTimeOffset? nowUtc = null)
    {
        // 1. Explicit DENY rules ALWAYS beat any allow or approval!
        if (_denyIndex.TryMatch(toolPath, out var denyRule))
        {
            return new PolicyDecision(PolicyAction.Deny, denyRule);
        }

        // 2. Explicit ALLOW rules
        if (_allowIndex.TryMatch(toolPath, out var allowRule))
        {
            return new PolicyDecision(PolicyAction.Allow, allowRule);
        }

        // 3. Explicit ASK rules (still allow explicit per-execution / standing approvals below)
        _askIndex.TryMatch(toolPath, out var explicitAskRule);

        // 4. Per-execution explicit seq approval or standing approval (ONLY after deny checks!)
        if (approvedSeqs is not null && approvedSeqs.Contains(seq))
        {
            return new PolicyDecision(PolicyAction.Allow, "approved-seq");
        }

        if (standingApprovals is not null && standingApprovals.Count > 0)
        {
            var now = nowUtc ?? DateTimeOffset.UtcNow;
            foreach (var sa in standingApprovals)
            {
                if (sa.ExpiresUtc is not null &&
                    DateTimeOffset.TryParse(sa.ExpiresUtc, out var exp) &&
                    exp <= now)
                {
                    continue;
                }

                foreach (var pat in sa.Tools)
                {
                    if (pat == "*" || string.Equals(pat, toolPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return new PolicyDecision(PolicyAction.Allow, "standing-approval", CoveredByStandingApproval: true);
                    }
                }
            }
        }

        // 5. Explicit ask wins over fallback, otherwise configured default (fail-closed Ask by default)
        if (!string.IsNullOrEmpty(explicitAskRule))
        {
            return new PolicyDecision(PolicyAction.Ask, explicitAskRule);
        }

        return new PolicyDecision(_defaultAction, "default");
    }

    private sealed class RuleIndex
    {
        private readonly Dictionary<string, string> _exact = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<(string Prefix, string Name)>> _nsPrefixes = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(string Prefix, string Name)> _globalPrefixes = [];
        private readonly List<PolicyRule> _globs = [];

        public void Add(PolicyRule rule)
        {
            var name = string.IsNullOrEmpty(rule.Name) ? rule.Pattern : rule.Name;
            var pat = rule.Pattern;

            var star = pat.IndexOf('*');
            var q = pat.IndexOf('?');

            if (star < 0 && q < 0)
            {
                _exact.TryAdd(pat, name);
                return;
            }

            // Fast trailing wildcard prefix (e.g. "demo.drop_*", "ns.*", "*")
            if (q < 0 && star == pat.Length - 1)
            {
                var prefix = pat[..star];
                var dot = prefix.IndexOf('.');
                if (dot > 0)
                {
                    var ns = prefix[..dot];
                    if (!_nsPrefixes.TryGetValue(ns, out var list))
                    {
                        _nsPrefixes[ns] = list = [];
                    }

                    list.Add((prefix, name));
                }
                else
                {
                    _globalPrefixes.Add((prefix, name));
                }

                return;
            }

            _globs.Add(rule);
        }

        public bool TryMatch(string toolPath, out string ruleName)
        {
            if (_exact.TryGetValue(toolPath, out var exactName))
            {
                ruleName = exactName;
                return true;
            }

            var dot = toolPath.IndexOf('.');
            if (dot > 0 && _nsPrefixes.TryGetValue(toolPath[..dot], out var list))
            {
                foreach (var (prefix, name) in list)
                {
                    if (toolPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        ruleName = name;
                        return true;
                    }
                }
            }

            foreach (var (prefix, name) in _globalPrefixes)
            {
                if (toolPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    ruleName = name;
                    return true;
                }
            }

            foreach (var g in _globs)
            {
                if (g.Matches(toolPath))
                {
                    ruleName = string.IsNullOrEmpty(g.Name) ? g.Pattern : g.Name;
                    return true;
                }
            }

            ruleName = "";
            return false;
        }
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
