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
    string? InputSchemaJson = null);

/// <summary>
/// Safe command-line tool connector using ProcessStartInfo.ArgumentList exclusively (never shell strings).
/// Enforces per-command timeouts and entire-process-tree cleanup.
/// Placeholders in argTemplates: <c>{name}</c> (required; a missing argument is BadArguments), <c>{?name}</c> (optional: when the
/// argument is missing or null the WHOLE template entry is dropped, so <c>"--out={?out}"</c> vanishes cleanly) and
/// <c>{@json}</c> (the whole call-args object as one compact JSON string).
/// Per tool <c>parseJson</c>: the result is <c>{"exitCode":0,"result":&lt;stdout parsed as JSON&gt;}</c>; a non-zero exit or output that
/// is not JSON raises a ToolError carrying the stderr tail. <c>inputSchema</c> is carried into the descriptor for typed stubs.</summary>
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
        try
        {
            using var d = JsonDocument.Parse(schemaJson);
            if (d.RootElement.ValueKind == JsonValueKind.Object) return;
        }
        catch (JsonException)
        {
        }

        throw CodemodeException.ConfigError(
            $"Command tool '{tool}': 'inputSchema' must be a JSON Schema object.",
            "Example: \"inputSchema\": {\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}");
    }

    public string Namespace { get; }

    public CommandConnector(string ns, IEnumerable<CommandToolSpec> specs)
    {
        Namespace = ns;
        foreach (var s in specs)
        {
            if (s.TailLines < 0)
                throw CodemodeException.ConfigError($"Command tool '{ns}.{s.Name}': 'tailLines' must be >= 0 (got {s.TailLines}).");

            CheckTemplates($"{ns}.{s.Name}", s.ArgTemplates);
            CheckInputSchema($"{ns}.{s.Name}", s.InputSchemaJson);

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
                    if (m.Groups[1].Value == "@") continue;
                    var key = m.Groups[2].Value;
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

    private string ParsedJsonResult(string toolName, int exitCode, string stdout, string stderr)
    {
        static string ErrTail(string text)
        {
            var (t, _, _) = Tail(text.Replace("\r\n", "\n").Trim(), 10);
            return t.Length > 1000 ? "..." + t[^1000..] : t;
        }

        if (exitCode != 0)
        {
            throw new ToolFailureException(
                "CommandFailed",
                $"'{Namespace}.{toolName}' exited with code {exitCode}. stderr: {ErrTail(stderr)}");
        }

        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(stdout.Trim());
        }
        catch (JsonException ex)
        {
            throw new ToolFailureException(
                "InvalidJson",
                $"'{Namespace}.{toolName}' printed output that is not JSON ({ex.Message}). stderr: {ErrTail(stderr)}",
                "Make the command print one JSON value on stdout, or remove parseJson from this tool.");
        }

        using (parsed)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("exitCode", exitCode);
                w.WritePropertyName("result");
                parsed.RootElement.WriteTo(w);
                w.WriteEndObject();
            }

            return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    public IReadOnlyList<ToolDescriptor> ListTools() =>
        _specs.Values.Select(Describe).ToArray();

    private ToolDescriptor Describe(Compiled c)
    {
        var s = c.Spec;
        var opt = new List<string>();
        var note = new List<string>();
        if (s.ParseJson)
        {
            note.Add("result.result is the stdout parsed as JSON, result.exitCode the exit code; a non-zero exit or non-JSON output raises ToolError");
        }
        else if (!c.TailReserved)
        {
            opt.Add("_tail?: int");
            note.Add(s.TailLines > 0
                ? $"_tail=N keeps last N lines (default {s.TailLines}, 0=all); tailed result adds stdoutLines/stdoutOmitted"
                : "_tail=N keeps last N lines (default all); tailed result adds stdoutLines/stdoutOmitted");
        }
        if (!s.ParseJson && !c.CountsReserved && c.Counts.Length > 0)
        {
            opt.Add("_counts?: bool");
            note.Add($"result has counts{{{string.Join(",", c.Counts.Select(x => x.Name))}}} (_counts=false omits)");
        }
        var sig = opt.Count == 0 ? $"{Namespace}.{s.Name}(...)" : $"{Namespace}.{s.Name}({string.Join(", ", opt)})";
        var desc = note.Count == 0 ? s.Description : $"{s.Description} [{string.Join("; ", note)}]";
        return new ToolDescriptor(Namespace, s.Name, desc, sig, s.PolicyHint, InputSchemaJson: s.InputSchemaJson);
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

        string? argsCompact = null;
        foreach (var tmpl in spec.ArgTemplates)
        {
            var drop = false;
            var resolved = PlaceholderRegex().Replace(tmpl, m =>
            {
                var mark = m.Groups[1].Value;
                var key = m.Groups[2].Value;
                if (mark == "@")
                {
                    if (argsCompact is null)
                    {
                        using var cms = new MemoryStream();
                        using (var cw = new Utf8JsonWriter(cms)) root.WriteTo(cw);
                        argsCompact = Encoding.UTF8.GetString(cms.ToArray());
                    }
                    return argsCompact;
                }

                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var val))
                {
                    if (mark == "?" && val.ValueKind == JsonValueKind.Null)
                    {
                        drop = true;
                        return "";
                    }
                    return val.ValueKind == JsonValueKind.Null ? "" : val.ToString();
                }

                if (mark == "?")
                {
                    drop = true;
                    return "";
                }

                throw new ToolFailureException("BadArguments", $"Missing required argument '{key}' for '{Namespace}.{toolName}'.");
            });
            if (!drop) psi.ArgumentList.Add(resolved);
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

            if (spec.ParseJson)
                return ParsedJsonResult(toolName, proc.ExitCode, stdout, stderr);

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
