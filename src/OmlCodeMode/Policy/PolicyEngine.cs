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
    private readonly Regex _glob = CompileGlob(Pattern);

    public bool Matches(string toolPath) => _glob.IsMatch(toolPath);

    internal static bool GlobMatch(string input, string pattern) =>
        CompileGlob(pattern).IsMatch(input);

    private static Regex CompileGlob(string pattern)
    {
        var escaped = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return new Regex(escaped, RegexOptions.CultureInvariant | RegexOptions.Compiled);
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
                if (sa.ExpiresUtc is not null &&
                    DateTimeOffset.TryParse(sa.ExpiresUtc, out var exp) &&
                    exp <= now)
                {
                    continue;
                }

                foreach (var pat in sa.Tools)
                {
                    if (pat == "*" || string.Equals(pat, toolPath, StringComparison.Ordinal))
                    {
                        decision = new PolicyDecision(PolicyAction.Allow, "standing-approval", CoveredByStandingApproval: true);
                        return true;
                    }
                }
            }
        }

        decision = default!;
        return false;
    }

    private sealed class RuleIndex
    {
        private readonly Dictionary<string, string> _exact = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<(string Prefix, string Name)>> _nsPrefixes = new(StringComparer.Ordinal);
        private readonly List<(string Prefix, string Name)> _globalPrefixes = [];
        private readonly List<PolicyRule> _globs = [];
        private readonly List<(PolicyRule Rule, Dictionary<string, Regex> ArgRegexes)> _argRules = [];

        public void Add(PolicyRule rule)
        {
            var name = string.IsNullOrEmpty(rule.Name) ? rule.Pattern : rule.Name;
            if (rule.ArgPatterns is { Count: > 0 })
            {
                var map = new Dictionary<string, Regex>(rule.ArgPatterns.Count, StringComparer.Ordinal);
                foreach (var (k, v) in rule.ArgPatterns)
                {
                    var escaped = "^" + Regex.Escape(v).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
                    map[k] = new Regex(escaped, RegexOptions.CultureInvariant | RegexOptions.Compiled);
                }
                _argRules.Add((rule, map));
                return;
            }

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

        public bool TryMatch(string toolPath, string? argsJson, out string ruleName)
        {
            if (_argRules.Count > 0)
            {
                foreach (var (rule, argRegexes) in _argRules)
                {
                    if (rule.Matches(toolPath) && ArgsMatch(argRegexes, argsJson))
                    {
                        ruleName = string.IsNullOrEmpty(rule.Name) ? rule.Pattern : rule.Name;
                        return true;
                    }
                }
            }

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
                    if (toolPath.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        ruleName = name;
                        return true;
                    }
                }
            }

            foreach (var (prefix, name) in _globalPrefixes)
            {
                if (toolPath.StartsWith(prefix, StringComparison.Ordinal))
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

        private static bool ArgsMatch(Dictionary<string, Regex> argRegexes, string? argsJson)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
                var root = doc.RootElement;
                if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
                    return false;

                foreach (var (key, rx) in argRegexes)
                {
                    if (!root.TryGetProperty(key, out var val))
                        return false;
                    var str = val.ValueKind == System.Text.Json.JsonValueKind.String
                        ? val.GetString() ?? ""
                        : val.GetRawText();
                    if (!rx.IsMatch(str))
                        return false;
                }

                return true;
            }
            catch
            {
                return false;
            }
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
