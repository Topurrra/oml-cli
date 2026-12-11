using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OmlCodeMode.Models;
namespace OmlCodeMode.Policy;

public sealed partial class PolicyEngine
{
    private sealed partial class RuleIndex
    {
        private readonly Dictionary<string, string> _exact = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<(string Prefix, string Name)>> _nsPrefixes =
            new(StringComparer.Ordinal);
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
                    map[k] = PolicyRule.CompileFnmatch(v);
                }
                _argRules.Add((rule, map));
                return;
            }

            var pat = rule.Pattern;
            var star = pat.IndexOf('*');
            var q = pat.IndexOf('?');
            var bracket = pat.IndexOf('[');

            if (star < 0 && q < 0 && bracket < 0)
            {
                _exact.TryAdd(pat, name);
                return;
            }

            // Fast trailing wildcard prefix (e.g. "demo.drop_*", "ns.*", "*")
            if (q < 0 && bracket < 0 && star == pat.Length - 1)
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
                using var doc =
                    JsonDocument.Parse(
                        string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson,
                        OmlCodeMode.Sandbox.GuestJson.ParseOptions);
                var root = doc.RootElement;

                foreach (var (path, rx) in argRegexes)
                {
                    if (!TryLookupDotted(root, path, out var val))
                        return false;
                    var str = FormatArgText(val);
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

        private static bool TryLookupDotted(JsonElement root, string dotted, out JsonElement value)
        {
            var node = root;
            foreach (var part in dotted.Split('.'))
            {
                if (node.ValueKind == JsonValueKind.Object)
                {
                    if (!node.TryGetProperty(part, out node))
                    {
                        value = default;
                        return false;
                    }
                }
                else if (node.ValueKind == JsonValueKind.Array)
                {
                    if (!int.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var idx))
                    {
                        value = default;
                        return false;
                    }

                    var len = node.GetArrayLength();
                    if (idx < 0) idx += len;
                    if (idx < 0 || idx >= len)
                    {
                        value = default;
                        return false;
                    }

                    node = node[idx];
                }
                else
                {
                    value = default;
                    return false;
                }
            }

            value = node;
            return true;
        }

        private static string FormatArgText(JsonElement val)
        {
            if (val.ValueKind == JsonValueKind.String)
                return val.GetString() ?? "";

            var sb = new StringBuilder();
            WriteCanonicalElement(sb, val);
            return sb.ToString();
        }

        private static void WriteCanonicalElement(StringBuilder sb, JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Object:
                    sb.Append('{');
                    var props = el.EnumerateObject()
                        .OrderBy(static p => p.Name, StringComparer.Ordinal)
                        .ToList();
                    for (var i = 0; i < props.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        WriteAsciiEscapedString(sb, props[i].Name);
                        sb.Append(':');
                        WriteCanonicalElement(sb, props[i].Value);
                    }
                    sb.Append('}');
                    break;
                case JsonValueKind.Array:
                    sb.Append('[');
                    var first = true;
                    foreach (var item in el.EnumerateArray())
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        WriteCanonicalElement(sb, item);
                    }
                    sb.Append(']');
                    break;
                case JsonValueKind.String:
                    WriteAsciiEscapedString(sb, el.GetString() ?? "");
                    break;
                case JsonValueKind.True:
                    sb.Append("true");
                    break;
                case JsonValueKind.False:
                    sb.Append("false");
                    break;
                case JsonValueKind.Null:
                    sb.Append("null");
                    break;
                default:
                    sb.Append(el.GetRawText());
                    break;
            }
        }

        private static void WriteAsciiEscapedString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (var ch in s)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append(@"\\"); break;
                    case '\b': sb.Append(@"\b"); break;
                    case '\f': sb.Append(@"\f"); break;
                    case '\n': sb.Append(@"\n"); break;
                    case '\r': sb.Append(@"\r"); break;
                    case '\t': sb.Append(@"\t"); break;
                    default:
                        if (ch < 0x20 || ch >= 0x80)
                        {
                            sb.Append(@"\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(ch);
                        }
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
