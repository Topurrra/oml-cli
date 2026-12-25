using System.Text;
using System.Text.RegularExpressions;

namespace OmlCli.ShellFilter;

internal static class GitFilters
{
    static readonly Regex GitNoiseProgress = new(
        @"^(?:Enumerating objects:|Counting objects:|Compressing objects:|Writing objects:|Receiving objects:|Resolving deltas:|Updating files:|remote:\s*(?:Enumerating|Counting|Compressing|Total))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static (string Text, bool Truncated) Filter(string tool, IReadOnlyList<string> args, string raw)
    {
        if (tool is "gh" or "glab") return FilterGh(raw);
        var sub = FindSubcommand(args);
        return sub switch
        {
            "status" => FilterStatus(raw),
            "diff" or "show" => SystemFilters.FilterDiff(raw),
            "log" => FilterLog(raw),
            "add" or "commit" or "push" or "pull" or "fetch" or "checkout" or "switch" or "branch" or "stash" or "worktree"
                => FilterMutating(sub, raw),
            _ => SystemFilters.FilterGeneric(raw, maxLines: 120),
        };
    }

    static string FindSubcommand(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "-C" or "-c" or "--git-dir" or "--work-tree") { i++; continue; }
            if (a.StartsWith('-')) continue;
            return a.ToLowerInvariant();
        }
        return "";
    }

    static (string, bool) FilterStatus(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        if (lines.Length == 0) return ("clean", false);

        var kept = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed.StartsWith("(use \"git ", StringComparison.Ordinal)
                || trimmed.StartsWith("no changes added to commit", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("nothing added to commit but untracked", StringComparison.OrdinalIgnoreCase))
                continue;
            kept.Add(line.TrimEnd());
        }
        var truncated = kept.Count > 120;
        if (truncated)
        {
            var rest = kept.Count - 120;
            kept = kept.Take(120).ToList();
            kept.Add($"… (+{rest} more lines)");
        }
        return (string.Join('\n', kept), truncated);
    }

    static (string, bool) FilterLog(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        if (lines.Length == 0) return ("", false);

        // If full multi-line git log format, compact each commit to one line.
        if (lines.Any(l => l.StartsWith("commit ", StringComparison.Ordinal)))
        {
            var commits = new List<string>();
            string? hash = null, author = null, date = null, subject = null;
            void Flush()
            {
                if (hash is null) return;
                commits.Add($"{hash} {date ?? ""} {author ?? ""} {subject ?? ""}".Trim());
                hash = author = date = subject = null;
            }
            foreach (var line in lines)
            {
                if (line.StartsWith("commit ", StringComparison.Ordinal))
                {
                    Flush();
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    hash = parts.Length > 1 ? parts[1][..Math.Min(8, parts[1].Length)] : "";
                }
                else if (line.StartsWith("Author:", StringComparison.Ordinal))
                {
                    author = line[7..].Trim();
                    var lt = author.IndexOf('<');
                    if (lt > 0) author = author[..lt].Trim();
                }
                else if (line.StartsWith("Date:", StringComparison.Ordinal))
                {
                    date = line[5..].Trim();
                }
                else if (subject is null && line.StartsWith("    ", StringComparison.Ordinal) && line.Trim().Length > 0)
                {
                    subject = AnsiAndText.TruncateLine(line.Trim(), 100);
                }
            }
            Flush();
            var trunc = commits.Count > 40;
            var shown = trunc ? commits.Take(40).ToList() : commits;
            if (trunc) shown.Add($"… (+{commits.Count - 40} more commits)");
            return (string.Join('\n', shown), trunc);
        }

        // Already --oneline
        var nonEmpty = lines.Where(l => l.Trim().Length > 0).ToArray();
        var isTrunc = nonEmpty.Length > 40;
        var sb = new StringBuilder();
        foreach (var l in nonEmpty.Take(40))
            sb.Append(AnsiAndText.TruncateLine(l, 140)).Append('\n');
        if (isTrunc) sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"… (+{nonEmpty.Length - 40} more commits)");
        return (sb.ToString().TrimEnd('\n'), isTrunc);
    }

    static (string, bool) FilterMutating(string sub, string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        var kept = new List<string>();
        foreach (var line in lines)
        {
            var t = line.Trim();
            if (t.Length == 0) continue;
            if (GitNoiseProgress.IsMatch(t)) continue;
            kept.Add(AnsiAndText.TruncateLine(line.TrimEnd(), 180));
        }
        if (kept.Count == 0) return ($"ok ({sub})", false);
        var trunc = kept.Count > 60;
        if (trunc)
        {
            var more = kept.Count - 60;
            kept = kept.Take(60).ToList();
            kept.Add($"… (+{more} more lines)");
        }
        return (string.Join('\n', kept), trunc);
    }

    static (string, bool) FilterGh(string raw)
    {
        var dedup = AnsiAndText.DeduplicateLines(raw, maxRepeat: 1);
        return SystemFilters.FilterGeneric(dedup, maxLines: 90);
    }
}
