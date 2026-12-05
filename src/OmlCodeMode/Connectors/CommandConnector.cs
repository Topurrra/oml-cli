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
    bool NormalizeNewlines = false);

/// <summary>
/// Safe command-line tool connector using ProcessStartInfo.ArgumentList exclusively (never shell strings).
/// Enforces per-command timeouts and entire-process-tree cleanup.
/// Optional output shaping per tool: tailLines (never silent: totals and omitted counts are reported),
/// countPatterns (distinct matching lines over the full output) and normalizeNewlines.
/// Guests may override per call with the reserved arguments <c>_tail</c> (int) and <c>_counts</c> (bool)
/// unless an argTemplate of that tool uses the same placeholder name (then the template wins).
/// </summary>
public sealed partial class CommandConnector : IConnector
{
    private static readonly TimeSpan CountRegexTimeout = TimeSpan.FromSeconds(2);

    private sealed record Compiled(CommandToolSpec Spec, (string Name, Regex Regex)[] Counts, bool TailReserved, bool CountsReserved);

    private readonly Dictionary<string, Compiled> _specs = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex PlaceholderRegex();

    public string Namespace { get; }

    public CommandConnector(string ns, IEnumerable<CommandToolSpec> specs)
    {
        Namespace = ns;
        foreach (var s in specs)
        {
            if (s.TailLines < 0)
                throw CodemodeException.ConfigError($"Command tool '{ns}.{s.Name}': 'tailLines' must be >= 0 (got {s.TailLines}).");

            var counts = new List<(string, Regex)>();
            if (s.CountPatterns is not null)
            {
                foreach (var (name, pattern) in s.CountPatterns)
                    counts.Add((name, CompileCountPattern($"{ns}.{s.Name}", name, pattern)));
            }

            var tailReserved = false;
            var countsReserved = false;
            foreach (var t in s.ArgTemplates)
            {
                foreach (Match m in PlaceholderRegex().Matches(t))
                {
                    var key = m.Groups[1].Value;
                    if (key == "_tail") tailReserved = true;
                    else if (key == "_counts") countsReserved = true;
                }
            }

            _specs[s.Name] = new Compiled(s, [.. counts], tailReserved, countsReserved);
        }
    }

    /// <summary>Compiles a countPatterns regex (culture-invariant, with a match timeout); a bad pattern is a config error naming the tool and pattern.</summary>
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
                    throw new ToolFailureException("CountPatternTimeout", $"A countPatterns regex timed out on an output line ({rx}).");
                }
            }
        }
        return seen.Count;
    }

    public IReadOnlyList<ToolDescriptor> ListTools() =>
        _specs.Values.Select(Describe).ToArray();

    private ToolDescriptor Describe(Compiled c)
    {
        var s = c.Spec;
        var opt = new List<string>();
        var note = new List<string>();
        if (!c.TailReserved)
        {
            opt.Add("_tail?: int");
            note.Add(s.TailLines > 0
                ? $"_tail=N keeps last N lines (default {s.TailLines}, 0=all); tailed result adds stdoutLines/stdoutOmitted"
                : "_tail=N keeps last N lines (default all); tailed result adds stdoutLines/stdoutOmitted");
        }
        if (!c.CountsReserved && c.Counts.Length > 0)
        {
            opt.Add("_counts?: bool");
            note.Add($"result has counts{{{string.Join(",", c.Counts.Select(x => x.Name))}}} (_counts=false omits)");
        }
        var sig = opt.Count == 0 ? $"{Namespace}.{s.Name}(...)" : $"{Namespace}.{s.Name}({string.Join(", ", opt)})";
        var desc = note.Count == 0 ? s.Description : $"{s.Description} [{string.Join("; ", note)}]";
        return new ToolDescriptor(Namespace, s.Name, desc, sig, s.PolicyHint);
    }

    public async Task<string> CallAsync(string toolName, string argsJson, CancellationToken ct = default)
    {
        if (!_specs.TryGetValue(toolName, out var compiled))
        {
            throw new ToolFailureException("UnknownTool", $"No command tool '{Namespace}.{toolName}'.");
        }
        var spec = compiled.Spec;

        using var doc = string.IsNullOrWhiteSpace(argsJson) ? JsonDocument.Parse("{}") : JsonDocument.Parse(argsJson);
        var root = doc.RootElement;

        var psi = new ProcessStartInfo(spec.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (!string.IsNullOrWhiteSpace(spec.WorkingDir))
        {
            psi.WorkingDirectory = spec.WorkingDir;
        }

        foreach (var tmpl in spec.ArgTemplates)
        {
            var resolved = PlaceholderRegex().Replace(tmpl, m =>
            {
                var key = m.Groups[1].Value;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var val))
                {
                    return val.ValueKind == JsonValueKind.Null ? "" : val.ToString();
                }

                throw new ToolFailureException("BadArguments", $"Missing required argument '{key}' for '{Namespace}.{toolName}'.");
            });
            psi.ArgumentList.Add(resolved);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(Math.Max(100, spec.TimeoutMs));

        Process proc;
        try
        {
            proc = Process.Start(psi)
                   ?? throw new ToolFailureException("CommandFailedToStart", $"Failed to start '{spec.Executable}'.");
        }
        catch (Win32Exception ex)
        {
            throw new ToolFailureException("CommandNotFound", $"Executable '{spec.Executable}' could not start: {ex.Message}");
        }

        using (proc)
        {
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
                throw new ToolFailureException("ToolTimeout", $"Command '{Namespace}.{toolName}' exceeded {spec.TimeoutMs} ms limit.");
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            if (spec.NormalizeNewlines)
            {
                stdout = stdout.Replace("\r\n", "\n");
                stderr = stderr.Replace("\r\n", "\n");
            }

            // Per-call overrides (reserved names; an argTemplate placeholder of the same name wins).
            var tail = spec.TailLines;
            var wantCounts = true;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (!compiled.TailReserved && root.TryGetProperty("_tail", out var tv) && tv.ValueKind != JsonValueKind.Null)
                {
                    if (tv.ValueKind != JsonValueKind.Number || !tv.TryGetInt32(out tail) || tail < 0)
                        throw new ToolFailureException("BadArguments", $"'_tail' for '{Namespace}.{toolName}' must be an integer >= 0 (0 = all lines).");
                }
                if (!compiled.CountsReserved && root.TryGetProperty("_counts", out var cv) && cv.ValueKind != JsonValueKind.Null)
                {
                    if (cv.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new ToolFailureException("BadArguments", $"'_counts' for '{Namespace}.{toolName}' must be true or false.");
                    wantCounts = cv.GetBoolean();
                }
            }

            // Counts always run over the FULL output, before tailing.
            var countValues = new List<(string Name, int Count)>();
            if (wantCounts)
            {
                foreach (var (name, rx) in compiled.Counts)
                    countValues.Add((name, CountDistinctMatchingLines(rx, stdout, stderr)));
            }

            var tailed = tail > 0;
            var (outText, outTotal, outOmitted) = tailed ? Tail(stdout, tail) : (stdout, 0, 0);
            var (errText, errTotal, errOmitted) = tailed ? Tail(stderr, tail) : (stderr, 0, 0);

            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("exitCode", proc.ExitCode);
                w.WriteString("stdout", outText);
                w.WriteString("stderr", errText);
                if (tailed)
                {
                    w.WriteNumber("stdoutLines", outTotal);
                    w.WriteNumber("stdoutOmitted", outOmitted);
                    w.WriteNumber("stderrLines", errTotal);
                    w.WriteNumber("stderrOmitted", errOmitted);
                }
                if (compiled.Counts.Length > 0 && wantCounts)
                {
                    w.WriteStartObject("counts");
                    foreach (var (name, count) in countValues)
                        w.WriteNumber(name, count);
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }

            return Encoding.UTF8.GetString(ms.ToArray());
        }
    }
}
