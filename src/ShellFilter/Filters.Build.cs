using System.Text;
using System.Text.RegularExpressions;

namespace OmlCli.ShellFilter;

internal static class BuildFilters
{
    static readonly Regex DotnetDiag = new(
        @"(error|warning)\s+([A-Z]{2,}\d{3,})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static (string Text, bool Truncated) Filter(string tool, IReadOnlyList<string> args, string raw) =>
        tool switch
        {
            "dotnet" => FilterDotnet(args, raw),
            "cargo" => FilterCargo(raw),
            "go" => FilterGo(raw),
            "pytest" => FilterPytest(raw),
            "ruff" or "mypy" or "flake8" or "pylint" => FilterGroupedDiagnostics(raw),
            "pip" or "pip3" or "uv" or "poetry" => FilterInstall(raw),
            "make" or "cmake" or "ctest" or "gradle" or "gradlew" or "mvn" or "swift" or "xcodebuild" => FilterGenericBuild(raw),
            _ => SystemFilters.FilterGeneric(raw, maxLines: 120),
        };

    static (string, bool) FilterDotnet(IReadOnlyList<string> args, string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        var errors = new List<string>();
        var warnings = new Dictionary<string, (int Count, string Sample)>(StringComparer.OrdinalIgnoreCase);
        var testFails = new List<string>();
        var summaries = new List<string>();
        var inFailureBlock = false;
        var failureLines = 0;

        foreach (var line in lines)
        {
            var t = line.Trim();
            if (t.Length == 0) { if (inFailureBlock) { inFailureBlock = false; failureLines = 0; } continue; }

            if (t.StartsWith("Determining projects to restore", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("All projects are up-to-date for restore", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("Restored ", StringComparison.OrdinalIgnoreCase)
                || t.Contains(" -> ", StringComparison.Ordinal) && t.Contains("/bin/", StringComparison.Ordinal))
                continue;

            if (t.StartsWith("Failed ", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("failed ", StringComparison.OrdinalIgnoreCase))
            {
                testFails.Add(AnsiAndText.TruncateLine(t, 200));
                inFailureBlock = true;
                failureLines = 0;
                continue;
            }
            if (inFailureBlock && failureLines < 8)
            {
                testFails.Add("  " + AnsiAndText.TruncateLine(t, 200));
                failureLines++;
                continue;
            }

            if (t.StartsWith("Build succeeded", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("Build FAILED", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("Passed!", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("Failed!", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("Test run summary:", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("Time Elapsed ", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(t, @"^\d+\s+(Warning|Error)\(s\)", RegexOptions.CultureInvariant)
                || Regex.IsMatch(t, @"^(total|failed|succeeded|skipped|duration):", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                summaries.Add(t);
                continue;
            }

            var diag = DotnetDiag.Match(t);
            if (diag.Success)
            {
                var kind = diag.Groups[1].Value;
                var code = diag.Groups[2].Value.ToUpperInvariant();
                if (kind.Equals("error", StringComparison.OrdinalIgnoreCase))
                {
                    if (errors.Count < 40) errors.Add(AnsiAndText.TruncateLine(t, 220));
                }
                else
                {
                    if (warnings.TryGetValue(code, out var prev))
                        warnings[code] = (prev.Count + 1, prev.Sample);
                    else
                        warnings[code] = (1, AnsiAndText.TruncateLine(t, 180));
                }
                continue;
            }

            if (AnsiAndText.IsErrorOrWarningLine(t) && errors.Count < 40)
                errors.Add(AnsiAndText.TruncateLine(t, 220));
        }

        var sb = new StringBuilder();
        foreach (var f in testFails.Take(80)) sb.Append(f).Append('\n');
        foreach (var e in errors) sb.Append(e).Append('\n');
        foreach (var (code, (count, sample)) in warnings.OrderByDescending(kv => kv.Value.Count).Take(15))
            sb.Append(count > 1 ? $"[{code} ×{count}] {sample}\n" : $"{sample}\n");
        foreach (var s in summaries) sb.Append(s).Append('\n');

        var result = sb.ToString().TrimEnd('\n');
        return result.Length == 0 ? SystemFilters.FilterGeneric(raw, maxLines: 80) : (result, testFails.Count > 80 || warnings.Count > 15);
    }

    static (string, bool) FilterCargo(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        var kept = new List<string>();
        foreach (var line in lines)
        {
            var t = line.Trim();
            if (t.StartsWith("Compiling ", StringComparison.Ordinal)
                || t.StartsWith("Downloading ", StringComparison.Ordinal)
                || t.StartsWith("Downloaded ", StringComparison.Ordinal)
                || t.StartsWith("Fresh ", StringComparison.Ordinal)
                || (t.StartsWith("test ", StringComparison.Ordinal) && t.EndsWith(" ... ok", StringComparison.Ordinal)))
                continue;
            kept.Add(AnsiAndText.TruncateLine(line.TrimEnd(), 200));
        }
        return SystemFilters.FilterGeneric(string.Join('\n', kept), maxLines: 120);
    }

    static (string, bool) FilterGo(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        var kept = lines.Where(l =>
            !l.TrimStart().StartsWith("=== RUN", StringComparison.Ordinal)
            && !l.TrimStart().StartsWith("--- PASS:", StringComparison.Ordinal)).ToArray();
        return SystemFilters.FilterGeneric(string.Join('\n', kept), maxLines: 120);
    }

    static (string, bool) FilterPytest(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        var kept = new List<string>();
        foreach (var line in lines)
        {
            var t = line.Trim();
            if (t.Contains(" PASSED", StringComparison.Ordinal) && !t.Contains("FAILED", StringComparison.Ordinal))
                continue;
            if (t.StartsWith("collected ", StringComparison.Ordinal)
                || t.StartsWith("platform ", StringComparison.Ordinal)
                || t.StartsWith("cachedir:", StringComparison.Ordinal)
                || t.StartsWith("rootdir:", StringComparison.Ordinal)
                || t.StartsWith("plugins:", StringComparison.Ordinal))
                continue;
            kept.Add(AnsiAndText.TruncateLine(line.TrimEnd(), 200));
        }
        return SystemFilters.FilterGeneric(string.Join('\n', kept), maxLines: 120);
    }

    static (string, bool) FilterGroupedDiagnostics(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw).Where(l => l.Trim().Length > 0).ToArray();
        if (lines.Length <= 25) return (string.Join('\n', lines), false);
        var groups = new Dictionary<string, (int Count, string Sample)>(StringComparer.OrdinalIgnoreCase);
        var summary = new List<string>();
        foreach (var line in lines)
        {
            var t = line.Trim();
            if (t.StartsWith("Found ", StringComparison.Ordinal) || t.StartsWith("Success:", StringComparison.Ordinal))
            {
                summary.Add(t);
                continue;
            }
            var m = Regex.Match(t, @"\b([A-Z]{1,4}\d{3,4}|\[[a-z0-9-]+\])\b", RegexOptions.CultureInvariant);
            var key = m.Success ? m.Groups[1].Value : "other";
            if (groups.TryGetValue(key, out var prev)) groups[key] = (prev.Count + 1, prev.Sample);
            else groups[key] = (1, AnsiAndText.TruncateLine(t, 180));
        }
        var sb = new StringBuilder();
        foreach (var (k, (c, s)) in groups.OrderByDescending(kv => kv.Value.Count).Take(25))
            sb.Append(c > 1 ? $"[{k} ×{c}] {s}\n" : $"{s}\n");
        foreach (var s in summary) sb.Append(s).Append('\n');
        return (sb.ToString().TrimEnd('\n'), groups.Count > 25);
    }

    static (string, bool) FilterInstall(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        var kept = lines.Where(l =>
        {
            var t = l.Trim();
            return !t.StartsWith("Requirement already satisfied:", StringComparison.OrdinalIgnoreCase)
                && !t.StartsWith("Using cached ", StringComparison.OrdinalIgnoreCase)
                && !t.StartsWith("Downloading ", StringComparison.OrdinalIgnoreCase)
                && !t.StartsWith("Collecting ", StringComparison.OrdinalIgnoreCase);
        }).ToArray();
        return SystemFilters.FilterGeneric(string.Join('\n', kept), maxLines: 60);
    }

    static (string, bool) FilterGenericBuild(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        var kept = lines.Where(l =>
        {
            var t = l.Trim();
            return !t.StartsWith("make[", StringComparison.Ordinal) || AnsiAndText.IsErrorOrWarningLine(t);
        }).ToArray();
        return SystemFilters.FilterGeneric(string.Join('\n', kept), maxLines: 120);
    }
}
