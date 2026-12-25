using System.Text;
using System.Text.RegularExpressions;

namespace OmlCli.ShellFilter;

internal static class SystemFilters
{
    static readonly Regex LsLongLine = new(
        @"^([dlcbps-][rwxstST-]{9}[@+.]?)\s+\d+\s+\S+\s+\S+\s+(\d+[KMGTP]?)\s+[A-Za-z]{3}\s+\d+\s+[\d:]+\s+(.+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static (string Text, bool Truncated) Filter(string tool, IReadOnlyList<string> args, string raw) =>
        tool switch
        {
            "ls" or "dir" or "get-childitem" => FilterLs(raw),
            "tree" => FilterTree(raw),
            "find" or "fd" => FilterFind(raw),
            "grep" or "rg" or "ripgrep" or "ag" => FilterGrep(raw),
            "cat" or "head" or "tail" or "type" or "get-content" => FilterRead(raw),
            "diff" => FilterDiff(raw),
            "wc" => FilterGeneric(raw, maxLines: 40),
            "du" => FilterDu(raw),
            "df" => FilterDf(raw),
            "ps" => FilterPs(raw),
            "env" or "printenv" => FilterEnv(raw),
            "curl" or "wget" => FilterHttp(raw),
            _ => FilterGeneric(raw, maxLines: 140),
        };

    static (string, bool) FilterLs(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        if (lines.Length == 0) return ("", false);
        var entries = new List<string>(lines.Length);
        var dirs = 0;
        var files = 0;
        var hiddenNoise = new List<string>();

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("total ", StringComparison.OrdinalIgnoreCase)) continue;
            var m = LsLongLine.Match(trimmed);
            if (m.Success)
            {
                var mode = m.Groups[1].Value;
                var size = m.Groups[2].Value;
                var name = m.Groups[3].Value;
                var isDir = mode[0] == 'd';
                if (isDir) dirs++; else files++;
                if (isDir && AnsiAndText.NoiseDirs.Contains(name.TrimEnd('/')))
                {
                    hiddenNoise.Add(name.TrimEnd('/') + "/");
                    continue;
                }
                entries.Add(isDir ? $"{name.TrimEnd('/')}/" : $"{name} ({size})");
            }
            else
            {
                entries.Add(trimmed);
            }
        }

        if (entries.Count == 0) return (raw, false);
        var truncated = entries.Count > 100;
        var shown = truncated ? entries.Take(100).ToList() : entries;
        if (truncated) shown.Add($"… (+{entries.Count - 100} more entries)");
        if (hiddenNoise.Count > 0)
            shown.Add($"[noise dirs: {string.Join(", ", hiddenNoise.Distinct(StringComparer.OrdinalIgnoreCase))}]");
        if (dirs > 0 || files > 0)
            shown.Add($"[{dirs} dirs, {files} files]");
        return (string.Join('\n', shown), truncated);
    }

    static (string, bool) FilterTree(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        var kept = new List<string>(Math.Min(lines.Length, 140));
        var skippedDepth = -1;
        var skippedCount = 0;
        var truncated = false;

        foreach (var line in lines)
        {
            var depth = CountTreeDepth(line);
            if (skippedDepth >= 0)
            {
                if (depth > skippedDepth) { skippedCount++; continue; }
                skippedDepth = -1;
            }
            var name = ExtractTreeName(line);
            if (AnsiAndText.NoiseDirs.Contains(name))
            {
                kept.Add($"{line} [pruned]");
                skippedDepth = depth;
                continue;
            }
            if (kept.Count >= 120)
            {
                truncated = true;
                continue;
            }
            kept.Add(line);
        }

        if (truncated)
            kept.Add($"… ({lines.Length - 120 - skippedCount} more lines omitted)");
        if (skippedCount > 0)
            kept.Add($"[{skippedCount} lines inside noise dirs pruned]");
        return (string.Join('\n', kept), truncated);
    }

    static int CountTreeDepth(string line)
    {
        var idx = 0;
        while (idx < line.Length && (line[idx] is '│' or '├' or '└' or '─' or ' ' or '|' or '`' or '-'))
            idx++;
        return idx;
    }

    static string ExtractTreeName(string line)
    {
        var depth = CountTreeDepth(line);
        var tail = depth < line.Length ? line[depth..].Trim() : "";
        var slash = tail.IndexOf('/');
        return slash >= 0 ? tail[..slash] : tail;
    }

    static (string, bool) FilterFind(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToArray();
        if (lines.Length <= 25) return (string.Join('\n', lines), false);

        var groups = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var path in lines)
        {
            var norm = path.Replace('\\', '/');
            var slash = norm.LastIndexOf('/');
            var dir = slash >= 0 ? norm[..slash] : ".";
            var file = slash >= 0 ? norm[(slash + 1)..] : norm;
            if (!groups.TryGetValue(dir, out var list)) groups[dir] = list = [];
            list.Add(file);
        }

        var sb = new StringBuilder();
        var emitted = 0;
        var truncated = false;
        foreach (var (dir, files) in groups)
        {
            if (emitted >= 80) { truncated = true; break; }
            var take = Math.Min(files.Count, Math.Max(1, 80 - emitted));
            var preview = string.Join(", ", files.Take(take));
            var more = files.Count > take ? $" (+{files.Count - take})" : "";
            sb.Append(dir).Append("/ (").Append(files.Count).Append("): ").Append(preview).Append(more).Append('\n');
            emitted += take;
            if (files.Count > take) truncated = true;
        }
        sb.Append('[').Append(lines.Length).Append(" total in ").Append(groups.Count).Append(" dirs]");
        return (sb.ToString(), truncated);
    }

    static (string, bool) FilterGrep(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw).Where(l => l.Length > 0).ToArray();
        if (lines.Length <= 20)
            return (string.Join('\n', lines.Select(l => AnsiAndText.TruncateLine(l, 160))), false);

        var grouped = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var order = new List<string>();
        var ungrouped = new List<string>();
        var hasFiles = false;

        foreach (var line in lines)
        {
            var colon = FindFileColon(line);
            if (colon > 0)
            {
                hasFiles = true;
                var file = line[..colon];
                var rest = AnsiAndText.TruncateLine(line[(colon + 1)..].Trim(), 160);
                if (!grouped.TryGetValue(file, out var list))
                {
                    grouped[file] = list = [];
                    order.Add(file);
                }
                list.Add(rest);
            }
            else
            {
                ungrouped.Add(AnsiAndText.TruncateLine(line, 160));
            }
        }

        if (!hasFiles)
            return FilterGeneric(string.Join('\n', ungrouped), maxLines: 80);

        var sb = new StringBuilder();
        var totalShown = 0;
        var truncated = false;
        foreach (var file in order)
        {
            if (totalShown >= 80) { truncated = true; break; }
            var matches = grouped[file];
            sb.Append(file).Append(" (").Append(matches.Count).Append("):\n");
            var cap = Math.Min(matches.Count, Math.Min(15, 80 - totalShown));
            for (var i = 0; i < cap; i++)
                sb.Append("  ").Append(matches[i]).Append('\n');
            if (matches.Count > cap)
            {
                sb.Append("  … (+").Append(matches.Count - cap).Append(" more)\n");
                truncated = true;
            }
            totalShown += cap;
        }
        sb.Append('[').Append(lines.Length).Append(" matches in ").Append(order.Count).Append(" files]");
        return (sb.ToString(), truncated);
    }

    static int FindFileColon(string line)
    {
        // Skip Windows drive prefix like C:\
        var start = line.Length > 2 && char.IsAsciiLetter(line[0]) && line[1] == ':' && (line[2] is '\\' or '/') ? 3 : 0;
        var colon = line.IndexOf(':', start);
        if (colon <= start || colon > 260) return -1;
        var file = line.AsSpan(0, colon);
        if (file.IndexOfAny(' ', '\t') >= 0) return -1;
        return colon;
    }

    static (string, bool) FilterRead(string raw)
    {
        var dedup = AnsiAndText.DeduplicateLines(raw, maxRepeat: 2);
        var lines = AnsiAndText.SplitLines(dedup);
        if (lines.Length <= 250)
            return (string.Join('\n', lines.Select(l => AnsiAndText.TruncateLine(l, 240))), false);
        var capped = AnsiAndText.CapLines(
            lines.Select(l => AnsiAndText.TruncateLine(l, 240)).ToArray(),
            head: 160,
            tail: 60,
            label: "lines");
        return (capped, true);
    }

    public static (string, bool) FilterDiff(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        if (lines.Length <= 60) return (string.Join('\n', lines), false);

        var sb = new StringBuilder();
        var skipping = false;
        var skippedFiles = new List<string>();
        var keptLines = 0;
        var truncated = false;
        var fileAdds = 0;
        var fileDels = 0;
        string? currentFile = null;

        void FlushSkippedStats()
        {
            if (skipping && currentFile is not null)
                skippedFiles.Add($"{currentFile} (+{fileAdds}/-{fileDels})");
            fileAdds = 0;
            fileDels = 0;
        }

        foreach (var line in lines)
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal)
                || line.StartsWith("--- a/", StringComparison.Ordinal))
            {
                if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                {
                    FlushSkippedStats();
                    currentFile = line.Split(' ').LastOrDefault() ?? line;
                    if (currentFile.StartsWith("b/", StringComparison.Ordinal)) currentFile = currentFile[2..];
                    skipping = IsLockOrMinified(currentFile);
                    if (!skipping && keptLines < 260)
                    {
                        sb.Append(line).Append('\n');
                        keptLines++;
                    }
                    continue;
                }
            }

            if (skipping)
            {
                if (line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal)) fileAdds++;
                else if (line.StartsWith('-') && !line.StartsWith("---", StringComparison.Ordinal)) fileDels++;
                continue;
            }

            if (keptLines < 260)
            {
                sb.Append(AnsiAndText.TruncateLine(line, 200)).Append('\n');
                keptLines++;
            }
            else
            {
                truncated = true;
            }
        }
        FlushSkippedStats();

        if (skippedFiles.Count > 0)
            sb.Append("[skipped lock/min files: ").Append(string.Join(", ", skippedFiles)).Append("]\n");
        if (truncated)
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"… ({lines.Length - keptLines} diff lines omitted)");
        return (sb.ToString().TrimEnd('\n'), truncated);
    }

    static bool IsLockOrMinified(string path) =>
        path.EndsWith("package-lock.json", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("yarn.lock", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("pnpm-lock.yaml", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("packages.lock.json", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".map", StringComparison.OrdinalIgnoreCase);

    static (string, bool) FilterDu(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw).Where(l => l.Trim().Length > 0).ToArray();
        if (lines.Length <= 25) return (string.Join('\n', lines), false);
        var kept = lines.Take(25).ToList();
        kept.Add($"… (+{lines.Length - 25} more entries)");
        return (string.Join('\n', kept), true);
    }

    static (string, bool) FilterDf(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        var kept = lines.Where(l =>
            !l.StartsWith("tmpfs", StringComparison.Ordinal)
            && !l.StartsWith("devtmpfs", StringComparison.Ordinal)
            && !l.Contains("/System/Volumes/Preboot", StringComparison.Ordinal)
            && !l.Contains("/System/Volumes/VM", StringComparison.Ordinal)
            && !l.Contains("/System/Volumes/Update", StringComparison.Ordinal)).ToArray();
        return (string.Join('\n', kept.Length > 0 ? kept : lines), false);
    }

    static (string, bool) FilterPs(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw);
        if (lines.Length <= 35) return (string.Join('\n', lines.Select(l => AnsiAndText.TruncateLine(l, 150))), false);
        var kept = lines.Take(35).Select(l => AnsiAndText.TruncateLine(l, 150)).ToList();
        kept.Add($"… (+{lines.Length - 35} more processes)");
        return (string.Join('\n', kept), true);
    }

    static (string, bool) FilterEnv(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw)
            .Where(l => l.Length > 0)
            .Select(l => AnsiAndText.TruncateLine(AnsiAndText.RedactEnvLine(l), 140))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (lines.Length <= 100) return (string.Join('\n', lines), false);
        var kept = lines.Take(100).ToList();
        kept.Add($"… (+{lines.Length - 100} more vars)");
        return (string.Join('\n', kept), true);
    }

    static (string, bool) FilterHttp(string raw)
    {
        var lines = AnsiAndText.SplitLines(raw)
            .Where(l =>
                !Regex.IsMatch(l, @"^\s*\d+\s+\d+\s+\d+\s+\d+\s+\d+", RegexOptions.CultureInvariant)
                && !l.Contains("Dload  Upload", StringComparison.Ordinal)
                && !l.TrimStart().StartsWith("####", StringComparison.Ordinal))
            .ToArray();
        return FilterGeneric(string.Join('\n', lines), maxLines: 120);
    }

    public static (string, bool) FilterGeneric(string raw, int maxLines = 140)
    {
        var dedup = AnsiAndText.DeduplicateLines(raw, maxRepeat: 1);
        var lines = AnsiAndText.SplitLines(dedup);
        if (lines.Length <= maxLines)
            return (string.Join('\n', lines.Select(l => AnsiAndText.TruncateLine(l, 200))), false);

        // Always keep error/warning lines when capping.
        var errors = lines.Where(AnsiAndText.IsErrorOrWarningLine).Take(30).ToList();
        var head = Math.Min(60, maxLines / 2);
        var tail = Math.Min(30, maxLines / 4);
        var output = new List<string>(head + errors.Count + tail + 2);
        for (var i = 0; i < head; i++) output.Add(AnsiAndText.TruncateLine(lines[i], 200));
        if (errors.Count > 0)
        {
            output.Add($"… ({lines.Length - head - tail} lines omitted; key diagnostics below)");
            foreach (var e in errors) output.Add("  " + AnsiAndText.TruncateLine(e, 200));
        }
        else
        {
            output.Add($"… ({lines.Length - head - tail} lines omitted)");
        }
        for (var i = Math.Max(head, lines.Length - tail); i < lines.Length; i++)
            output.Add(AnsiAndText.TruncateLine(lines[i], 200));
        return (string.Join('\n', output), true);
    }
}
