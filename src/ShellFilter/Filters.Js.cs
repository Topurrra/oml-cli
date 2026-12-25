using System.Text;
using System.Text.RegularExpressions;

namespace OmlCli.ShellFilter;

internal static class JsFilters
{
    static readonly Regex TscDiag = new(
        @"error\s+(TS\d+):",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static (string Text, bool Truncated) Filter(string tool, IReadOnlyList<string> args, string raw) =>
        tool switch
        {
            "npm" or "pnpm" or "yarn" or "bun" or "npx" => FilterPackageManager(raw),
            "playwright" or "jest" or "vitest" or "mocha" => FilterJsTests(raw),
            "tsc" => FilterTsc(raw),
            "eslint" or "biome" or "oxlint" or "prettier" => FilterLint(raw),
            "next" or "ng" or "prisma" => SystemFilters.FilterGeneric(raw, maxLines: 100),
            _ => SystemFilters.FilterGeneric(raw, maxLines: 120),
        };

    static (string, bool) FilterPackageManager(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        var kept = new List<string>();
        foreach (var line in lines)
        {
            var t = line.Trim();
            if (t.Length == 0) continue;
            if (t.StartsWith("npm warn deprecated", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("Progress: resolved", StringComparison.OrdinalIgnoreCase)
                || t.Contains("looking for funding", StringComparison.OrdinalIgnoreCase)
                || t.Contains("run `npm fund`", StringComparison.OrdinalIgnoreCase))
                continue;
            kept.Add(AnsiAndText.TruncateLine(line.TrimEnd(), 200));
        }
        return SystemFilters.FilterGeneric(string.Join('\n', kept), maxLines: 100);
    }

    static (string, bool) FilterJsTests(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        var kept = new List<string>();
        var passedCollapsed = 0;

        foreach (var line in lines)
        {
            var t = line.Trim();
            if (t.Length == 0) continue;
            if ((t.StartsWith("PASS ", StringComparison.Ordinal) || t.StartsWith("✓ ", StringComparison.Ordinal)
                || t.StartsWith("✔ ", StringComparison.Ordinal)) && !t.Contains("FAIL", StringComparison.OrdinalIgnoreCase))
            {
                passedCollapsed++;
                continue;
            }
            kept.Add(AnsiAndText.TruncateLine(line.TrimEnd(), 200));
        }

        if (passedCollapsed > 0)
            kept.Insert(0, $"[passed: {passedCollapsed} lines collapsed]");
        return SystemFilters.FilterGeneric(string.Join('\n', kept), maxLines: 140);
    }

    static (string, bool) FilterTsc(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw).Where(l => l.Trim().Length > 0).ToArray();
        if (lines.Length <= 25) return (string.Join('\n', lines), false);
        var groups = new Dictionary<string, (int Count, string Sample)>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var m = TscDiag.Match(line);
            var key = m.Success ? m.Groups[1].Value : "other";
            if (groups.TryGetValue(key, out var prev)) groups[key] = (prev.Count + 1, prev.Sample);
            else groups[key] = (1, AnsiAndText.TruncateLine(line.Trim(), 180));
        }
        var sb = new StringBuilder();
        foreach (var (code, (count, sample)) in groups.OrderByDescending(kv => kv.Value.Count).Take(25))
            sb.Append(count > 1 ? $"[{code} ×{count}] {sample}\n" : $"{sample}\n");
        sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"[{lines.Length} diagnostics across {groups.Count} codes]");
        return (sb.ToString(), groups.Count > 25);
    }

    static (string, bool) FilterLint(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw).Where(l => l.Trim().Length > 0).ToArray();
        if (lines.Length <= 25) return (string.Join('\n', lines), false);
        var ruleCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var kept = new List<string>();
        foreach (var line in lines)
        {
            var t = line.Trim();
            if (t.StartsWith("✖ ", StringComparison.Ordinal) || t.Contains("problem", StringComparison.OrdinalIgnoreCase)
                || t.Contains("All matched files use Prettier", StringComparison.OrdinalIgnoreCase))
            {
                kept.Add(t);
                continue;
            }
            var parts = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3 && (parts.Contains("error") || parts.Contains("warning")))
            {
                var rule = parts[^1];
                ruleCounts[rule] = ruleCounts.GetValueOrDefault(rule) + 1;
                if (kept.Count < 35) kept.Add(AnsiAndText.TruncateLine(t, 160));
            }
            else if (kept.Count < 35)
            {
                kept.Add(AnsiAndText.TruncateLine(t, 160));
            }
        }
        if (ruleCounts.Count > 0)
        {
            var top = ruleCounts.OrderByDescending(kv => kv.Value).Take(12).Select(kv => $"{kv.Key}×{kv.Value}");
            kept.Add("[rules: " + string.Join(", ", top) + "]");
        }
        return (string.Join('\n', kept), lines.Length > 35);
    }
}
