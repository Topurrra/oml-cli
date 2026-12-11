using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;

namespace OmlCodeMode.Connectors;

public sealed record CommandToolSpec(
    string Name,
    string Description,
    string Executable,
    string[] ArgTemplates,
    string? WorkingDir = null,
    int TimeoutMs = 30_000,
    string PolicyHint = "ask",
    int TailLines = 0,
    IReadOnlyDictionary<string, string>? CountPatterns = null,
    bool NormalizeNewlines = false,
    bool ParseJson = false,
    string? InputSchemaJson = null,
    bool DedupeLines = false,
    string? DedupeStrip = null,
    IReadOnlyDictionary<string, string>? Env = null,
    string? StdinFile = null,
    IReadOnlyDictionary<string, string>? SumPatterns = null,
    string? KeepLines = null);

/// <summary>
/// Safe command-line tool connector using ProcessStartInfo.ArgumentList exclusively (never shell strings).
/// Enforces per-command timeouts and entire-process-tree cleanup.
/// Placeholders in argTemplates: <c>{name}</c> (required; a missing argument is BadArguments), <c>{?name}</c>
/// (optional: when the argument is missing or null the WHOLE template entry is dropped, so <c>"--out={?out}"</c>
/// vanishes cleanly) and <c>{@json}</c> (the whole call-args object as one compact JSON string).
/// Per tool <c>parseJson</c>: the result is <c>{"exitCode":0,"result":&lt;stdout parsed as JSON&gt;}</c>; a non-zero
/// exit or output that is not JSON raises a ToolError carrying the stderr tail. <c>inputSchema</c> is carried into the
/// descriptor for typed stubs.</summary> Optional output shaping per tool: tailLines (never silent: totals and omitted
/// counts are reported), countPatterns (distinct matching lines over the full output) and normalizeNewlines.
/// Guests may override per call with the reserved arguments <c>_tail</c> (int) and <c>_counts</c> (bool)
/// unless an argTemplate of that tool uses the same placeholder name (then the template wins).
/// </summary>
public sealed partial class CommandConnector : IConnector
{
    private static readonly TimeSpan CountRegexTimeout = TimeSpan.FromSeconds(2);

    // Counts holds the countPatterns (Sum false: distinct matching lines) then the sumPatterns (Sum true: sum of
    // capture group 1).
    private sealed record Compiled(
        CommandToolSpec Spec,
        (string Name, Regex Regex, bool Sum)[] Counts,
        bool TailReserved,
        bool CountsReserved,
        Regex? Strip,
        Regex? Keep);

    private readonly Dictionary<string, Compiled> _specs = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\{([?@]?)([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex PlaceholderRegex();

    /// <summary>Config check for argTemplates: only <c>{@json}</c> exists with the @ prefix.</summary>
    public static void CheckTemplates(string tool, IEnumerable<string> templates)
    {
        foreach (var t in templates)
        {
            foreach (Match m in PlaceholderRegex().Matches(t))
            {
                if (m.Groups[1].Value == "@" && m.Groups[2].Value != "json")
                {
                    throw CodemodeException.ConfigError(
                        $"Command tool '{tool}': unknown placeholder '{m.Value}' in argTemplates.",
                        "Use {name}, {?name} (optional) or {@json} (all arguments as JSON).");
                }
            }
        }
    }

    /// <summary>Config check for inputSchema: it must be a JSON object (a JSON Schema).</summary>
    public static void CheckInputSchema(string tool, string? schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson)) return;
        if (IsJsonObject(schemaJson)) return;

        throw CodemodeException.ConfigError(
            $"Command tool '{tool}': 'inputSchema' must be a JSON Schema object.",
            "Example: \"inputSchema\": {\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}");
    }

    private static bool IsJsonObject(string json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            return d.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public string Namespace { get; }

    public CommandConnector(string ns, IEnumerable<CommandToolSpec> specs)
    {
        Namespace = ns;
        foreach (var s in specs)
        {
            if (s.TailLines < 0)
                throw CodemodeException.ConfigError(
                    $"Command tool '{ns}.{s.Name}': 'tailLines' must be >= 0 (got {s.TailLines}).");

            CheckTemplates($"{ns}.{s.Name}", s.ArgTemplates);
            CheckInputSchema($"{ns}.{s.Name}", s.InputSchemaJson);
            CheckEnv($"{ns}.{s.Name}", s.Env, s.StdinFile);

            var counts = new List<(string, Regex, bool)>();
            if (s.CountPatterns is not null)
            {
                foreach (var (name, pattern) in s.CountPatterns)
                    counts.Add((name, CompileCountPattern($"{ns}.{s.Name}", name, pattern), false));
            }

            if (s.SumPatterns is not null)
            {
                foreach (var (name, pattern) in s.SumPatterns)
                {
                    if (s.CountPatterns is not null && s.CountPatterns.ContainsKey(name))
                        throw CodemodeException.ConfigError(
                            $"Command tool '{ns}.{s.Name}': '{name}' is in both countPatterns and sumPatterns.",
                            "Use a different name for one of them.");
                    counts.Add((name, CompileSumPattern($"{ns}.{s.Name}", name, pattern), true));
                }
            }

            var tailReserved = false;
            var countsReserved = false;
            foreach (var t in s.ArgTemplates)
            {
                foreach (Match m in PlaceholderRegex().Matches(t))
                {
                    if (m.Groups[1].Value == "@") continue;
                    var key = m.Groups[2].Value;
                    if (key == "_tail") tailReserved = true;
                    else if (key == "_counts") countsReserved = true;
                }
            }

            _specs[s.Name] =
                new Compiled(
                    s,
                    [.. counts],
                    tailReserved,
                    countsReserved,
                    CheckDedupe($"{ns}.{s.Name}", s.DedupeLines, s.DedupeStrip),
                CompileKeepLines($"{ns}.{s.Name}", s.KeepLines));
        }
    }

    /// <summary>Compiles a sumPatterns regex: like a countPatterns regex, and it must have a capture group (group 1 is
    /// the number summed).</summary>
    public static Regex CompileSumPattern(string tool, string name, string pattern)
    {
        Regex rx;
        try
        {
            rx = new Regex(pattern, RegexOptions.CultureInvariant, CountRegexTimeout);
        }
        catch (ArgumentException ex)
        {
            throw CodemodeException.ConfigError(
                $"Command tool '{tool}': sumPatterns['{name}'] is not a valid regex '{pattern}': {ex.Message}",
                "Fix or remove this pattern in codemode.json.");
        }

        if (rx.GetGroupNumbers().Length < 2)
        {
            throw CodemodeException.ConfigError(
                $"Command tool '{tool}': sumPatterns['{name}'] has no capture group: '{pattern}'.",
                "Put the number in a group, e.g. \"Failed:\\\\s*(\\\\d+)\".");
        }

        return rx;
    }

    /// <summary>Compiles a keepLines regex (null or empty = keep everything: returns null); a bad pattern is a config
    /// error.</summary>
    public static Regex? CompileKeepLines(string tool, string? pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return null;
        try
        {
            return new Regex(pattern, RegexOptions.CultureInvariant, CountRegexTimeout);
        }
        catch (ArgumentException ex)
        {
            throw CodemodeException.ConfigError(
                $"Command tool '{tool}': keepLines is not a valid regex '{pattern}': {ex.Message}",
                "Fix or remove keepLines in codemode.json.");
        }
    }

    /// <summary>Keeps only the lines the regex matches (as printed, line endings included). Returns the new text and
    /// how many lines were dropped.</summary>
    internal static (string Text, int Dropped) KeepText(string text, Regex keep)
    {
        if (text.Length == 0) return (text, 0);
        var sb = new StringBuilder();
        var dropped = 0;
        var pos = 0;
        while (pos < text.Length)
        {
            var nl = text.IndexOf('\n', pos);
            var end = nl < 0 ? text.Length : nl + 1;
            var content = text.AsSpan(pos, end - pos).TrimEnd(['\r', '\n']).ToString();
            try
            {
                if (keep.IsMatch(content)) sb.Append(text, pos, end - pos);
                else dropped++;
            }
            catch (RegexMatchTimeoutException)
            {
                throw new ToolFailureException(
                    "KeepLinesTimeout", $"The keepLines regex timed out on an output line ({keep}).");
            }

            pos = end;
        }

        return (sb.ToString(), dropped);
    }

    /// <summary>Sum of capture group 1 over EVERY matching line of stdout then stderr (not distinct: per-framework
    /// summary lines repeat on purpose).</summary>
    private static long SumCaptured(Regex rx, string stdout, string stderr)
    {
        long sum = 0;
        for (var pass = 0; pass < 2; pass++)
        {
            var text = pass == 0 ? stdout : stderr;
            var pos = 0;
            while (pos < text.Length)
            {
                var nl = text.IndexOf('\n', pos);
                var end = nl < 0 ? text.Length : nl;
                var line = text.Substring(pos, end - pos).TrimEnd('\r');
                pos = end + 1;
                if (line.Length == 0) continue;
                try
                {
                    var m = rx.Match(line);
                    if (m.Success
                        && long.TryParse(
                            m.Groups[1].Value,
                            System.Globalization.NumberStyles.None,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out var n))
                        sum += n;
                }
                catch (RegexMatchTimeoutException)
                {
                    throw new ToolFailureException(
                        "CountPatternTimeout", $"A sumPatterns regex timed out on an output line ({rx}).");
                }
            }
        }

        return sum;
    }

    /// <summary>Config check for dedupeLines/dedupeStrip. Returns the compiled strip regex, or null when none is
    /// set.</summary>
    public static Regex? CheckDedupe(string tool, bool dedupeLines, string? dedupeStrip)
    {
        if (string.IsNullOrEmpty(dedupeStrip)) return null;
        if (!dedupeLines)
        {
            throw CodemodeException.ConfigError(
                $"Command tool '{tool}': 'dedupeStrip' has no effect without \"dedupeLines\": true.",
                "Set dedupeLines to true, or remove dedupeStrip.");
        }

        try
        {
            return new Regex(dedupeStrip, RegexOptions.CultureInvariant, CountRegexTimeout);
        }
        catch (ArgumentException ex)
        {
            throw CodemodeException.ConfigError(
                $"Command tool '{tool}': dedupeStrip is not a valid regex '{dedupeStrip}': {ex.Message}",
                "Fix or remove dedupeStrip in codemode.json.");
        }
    }

    /// <summary>
    /// Drops a line that repeats an earlier one (compared after <paramref name="strip"/> is removed from it; the FIRST
    /// occurrence is kept, as printed). Empty lines are never dropped. Returns the new text and how many lines were
    /// removed. </summary>
    internal static (string Text, int Removed) DedupeText(string text, Regex? strip)
    {
        if (text.Length == 0) return (text, 0);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sb = new StringBuilder(text.Length);
        var removed = 0;
        var pos = 0;
        while (pos < text.Length)
        {
            var nl = text.IndexOf('\n', pos);
            var end = nl < 0 ? text.Length : nl + 1;
            var line = text.AsSpan(pos, end - pos);
            var content = line.TrimEnd(['\r', '\n']).ToString();
            var key = content;
            if (strip is not null)
            {
                try
                {
                    // the first match is removed (Regex.Replace would link the whole replacement machinery for no gain)
                    var m = strip.Match(content);
                    if (m.Success) key = content.Remove(m.Index, m.Length);
                }
                catch (RegexMatchTimeoutException)
                {
                    throw new ToolFailureException(
                        "DedupeStripTimeout", $"The dedupeStrip regex timed out on an output line ({strip}).");
                }
            }

            if (content.Length > 0 && !seen.Add(key)) removed++;
            else sb.Append(line);
            pos = end;
        }

        return (removed == 0 ? text : sb.ToString(), removed);
    }

    /// <summary>Compiles a countPatterns regex (culture-invariant, with a match timeout); a bad pattern is a config
    /// error naming the tool and pattern.</summary>
    public static Regex CompileCountPattern(string tool, string name, string pattern)
    {
        try
        {
            return new Regex(pattern, RegexOptions.CultureInvariant, CountRegexTimeout);
        }
        catch (ArgumentException ex)
        {
            throw CodemodeException.ConfigError(
                $"Command tool '{tool}': countPatterns['{name}'] is not a valid regex '{pattern}': {ex.Message}",
                "Fix or remove this pattern in codemode.json.");
        }
    }

    private static (string Text, int Total, int Omitted) Tail(string text, int n)
    {
        var total = 0;
        foreach (var ch in text) if (ch == '\n') total++;
        if (text.Length > 0 && text[^1] != '\n') total++;
        if (n <= 0 || total <= n) return (text, total, 0);

        // Keep the last n lines: skip (total - n) line starts.
        var skip = total - n;
        var pos = 0;
        while (skip > 0)
        {
            pos = text.IndexOf('\n', pos) + 1;
            skip--;
        }
        return (text[pos..], total, total - n);
    }

    private static int CountDistinctMatchingLines(Regex rx, string stdout, string stderr)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in new[] { stdout, stderr })
        {
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0 || seen.Contains(line)) continue;
                try
                {
                    if (rx.IsMatch(line)) seen.Add(line);
                }
                catch (RegexMatchTimeoutException)
                {
                    throw new ToolFailureException(
                        "CountPatternTimeout", $"A countPatterns regex timed out on an output line ({rx}).");
                }
            }
        }
        return seen.Count;
    }
}
