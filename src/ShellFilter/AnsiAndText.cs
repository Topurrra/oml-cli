using System.Text;
using System.Text.RegularExpressions;

namespace OmlCli.ShellFilter;

internal static class AnsiAndText
{
    static readonly Regex AnsiEscape = new(
        @"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    static readonly Regex SecretEnv = new(
        @"^([A-Za-z_][A-Za-z0-9_]*(?:KEY|TOKEN|SECRET|PASSWORD|PWD|PASS|AUTH|CREDENTIAL|CONNECTIONSTRING|CONN_STR)[A-Za-z0-9_]*)=(.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static readonly HashSet<string> NoiseDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", "bin", "obj", "dist", "build", "target", "__pycache__",
        ".next", ".nuxt", ".venv", "venv", ".pytest_cache", ".mypy_cache", ".ruff_cache",
        "coverage", ".cache", ".turbo", ".gradle", "packages"
    };

    public static long EstimateTokens(long bytes) => bytes <= 0 ? 0 : (bytes + 3) / 4;

    public static string StripAnsiAndProgress(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var clean = text.Contains('\x1B', StringComparison.Ordinal) ? AnsiEscape.Replace(text, "") : text;
        clean = clean.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!clean.Contains('\r', StringComparison.Ordinal)) return clean;

        // Progress bars/spinners overwrite the same line using bare '\r'; keep only the final frame.
        var sb = new StringBuilder(clean.Length);
        foreach (var rawLine in clean.Split('\n'))
        {
            var cr = rawLine.LastIndexOf('\r');
            if (cr >= 0)
            {
                var tail = rawLine[(cr + 1)..];
                if (tail.Length == 0 && cr > 0)
                {
                    var prev = rawLine.LastIndexOf('\r', cr - 1);
                    tail = prev >= 0 ? rawLine[(prev + 1)..cr] : rawLine[..cr];
                }
                sb.Append(tail);
            }
            else
            {
                sb.Append(rawLine);
            }
            sb.Append('\n');
        }
        return sb.Length > 0 && !clean.EndsWith('\n') ? sb.ToString(0, sb.Length - 1) : sb.ToString();
    }

    public static string[] SplitLines(string text) =>
        string.IsNullOrEmpty(text) ? [] : text.TrimEnd('\n').Split('\n');

    public static string TruncateLine(string line, int max = 160) =>
        line.Length <= max ? line : string.Concat(line.AsSpan(0, Math.Max(0, max - 1)), "…");

    public static string DeduplicateLines(string text, int maxRepeat = 1)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var lines = SplitLines(text);
        var result = new List<string>(lines.Length);
        string? prev = null;
        var count = 0;
        var blankRun = 0;

        void Flush()
        {
            if (prev is null) return;
            for (var k = 0; k < Math.Min(count, maxRepeat); k++)
                result.Add(prev);
            if (count > maxRepeat)
                result.Add($"  … (repeated {count - maxRepeat} more times)");
            prev = null;
            count = 0;
        }

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                Flush();
                blankRun++;
                if (blankRun <= 1) result.Add("");
                continue;
            }
            blankRun = 0;
            if (string.Equals(line, prev, StringComparison.Ordinal))
            {
                count++;
                continue;
            }
            Flush();
            prev = line;
            count = 1;
        }
        Flush();
        return string.Join('\n', result).TrimEnd('\n');
    }

    public static string CapLines(IReadOnlyList<string> lines, int head, int tail, string label = "lines")
    {
        if (lines.Count <= head + tail + 2)
            return string.Join('\n', lines);
        var omitted = lines.Count - head - tail;
        var output = new List<string>(head + tail + 1);
        for (var i = 0; i < head; i++) output.Add(lines[i]);
        output.Add($"… ({omitted} {label} omitted)");
        for (var i = lines.Count - tail; i < lines.Count; i++) output.Add(lines[i]);
        return string.Join('\n', output);
    }

    public static string RedactEnvLine(string line)
    {
        var m = SecretEnv.Match(line);
        if (!m.Success) return line;
        var val = m.Groups[2].Value;
        return val.Length <= 4 ? $"{m.Groups[1].Value}=***" : $"{m.Groups[1].Value}=***({val.Length} chars)";
    }

    public static bool IsErrorOrWarningLine(string line)
    {
        return line.Contains("error", StringComparison.OrdinalIgnoreCase)
            || line.Contains("failed", StringComparison.OrdinalIgnoreCase)
            || line.Contains("failure", StringComparison.OrdinalIgnoreCase)
            || line.Contains("exception", StringComparison.OrdinalIgnoreCase)
            || line.Contains("warning", StringComparison.OrdinalIgnoreCase)
            || line.Contains("fatal:", StringComparison.OrdinalIgnoreCase)
            || line.Contains("ERR!", StringComparison.Ordinal)
            || line.Contains("CONFLICT", StringComparison.Ordinal);
    }

    public static string BaseToolName(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "";
        var unquoted = command.Trim().Trim('"', '\'');
        var slash = unquoted.LastIndexOfAny(['/', '\\']);
        var name = slash >= 0 ? unquoted[(slash + 1)..] : unquoted;
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        return name.ToLowerInvariant();
    }
}
