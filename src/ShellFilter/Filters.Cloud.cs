using System.Text.RegularExpressions;

namespace OmlCli.ShellFilter;

internal static class CloudFilters
{
    static readonly Regex SqlSeparator = new(@"^[\s+|=-]{6,}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static (string Text, bool Truncated) Filter(string tool, IReadOnlyList<string> args, string raw) =>
        tool switch
        {
            "docker" or "podman" => FilterDocker(raw),
            "kubectl" or "oc" or "helm" => FilterK8s(raw),
            "psql" or "sqlcmd" => FilterSql(raw),
            "terraform" or "tofu" => FilterTerraform(raw),
            "aws" or "gcloud" or "az" => SystemFilters.FilterGeneric(raw, maxLines: 100),
            _ => SystemFilters.FilterGeneric(raw, maxLines: 120),
        };

    static (string, bool) FilterDocker(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        var kept = lines.Where(l =>
        {
            var t = l.Trim();
            return !t.StartsWith('#') || !t.Contains("CACHED", StringComparison.Ordinal);
        }).ToArray();
        return SystemFilters.FilterGeneric(AnsiAndText.DeduplicateLines(string.Join('\n', kept)), maxLines: 100);
    }

    static (string, bool) FilterK8s(string raw)
    {
        var dedup = AnsiAndText.DeduplicateLines(raw, maxRepeat: 1);
        return SystemFilters.FilterGeneric(dedup, maxLines: 100);
    }

    static (string, bool) FilterSql(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw)
            .Where(l => !SqlSeparator.IsMatch(l))
            .Select(l => AnsiAndText.TruncateLine(l.TrimEnd(), 180))
            .ToArray();
        if (lines.Length <= 80) return (string.Join('\n', lines), false);
        var capped = AnsiAndText.CapLines(lines, head: 55, tail: 15, label: "rows");
        return (capped, true);
    }

    static (string, bool) FilterTerraform(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        var kept = lines.Where(l =>
        {
            var t = l.Trim();
            return !t.EndsWith(": Reading...", StringComparison.Ordinal)
                && !t.EndsWith(": Refreshing state...", StringComparison.Ordinal)
                && !t.EndsWith(": Still reading...", StringComparison.Ordinal);
        }).ToArray();
        return SystemFilters.FilterGeneric(string.Join('\n', kept), maxLines: 120);
    }
}
