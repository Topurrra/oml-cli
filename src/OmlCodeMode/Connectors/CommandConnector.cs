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

    /// <summary>Copies the file to the child's stdin and closes it. A child that exits without reading everything is
    /// not an error.</summary>
    private static async Task FeedStdinAsync(Process proc, string path, CancellationToken ct)
    {
        try
        {
            await using var fs =
                new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
            await fs.CopyToAsync(proc.StandardInput.BaseStream, ct);
            proc.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException
            or OperationCanceledException or UnauthorizedAccessException)
        {
            try { proc.StandardInput.Close(); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { } // the child is gone
        }
    }

    /// <summary>Config check for env and stdinFile: a variable name must be non-empty and contain no '=' or NUL;
    /// templates must use known placeholders.</summary>
    public static void CheckEnv(string tool, IReadOnlyDictionary<string, string>? env, string? stdinFile)
    {
        if (env is not null)
        {
            foreach (var (name, value) in env)
            {
                if (string.IsNullOrEmpty(name) || name.Contains('=') || name.Contains('\0'))
                    throw CodemodeException.ConfigError(
                        $"Command tool '{tool}': invalid environment variable name '{name.Replace("\0", "\\0")}' in 'env'.",
                        "A name must not be empty and must not contain '=' or a NUL character.");
                if (value is null)
                    throw CodemodeException.ConfigError(
                        $"Command tool '{tool}': environment variable '{name}' has a null value.",
                        "Use a string, or \"\" to set it empty.");
                CheckTemplates(tool, [value]);
            }
        }

        if (stdinFile is not null)
        {
            if (string.IsNullOrWhiteSpace(stdinFile))
                throw CodemodeException.ConfigError(
                    $"Command tool '{tool}': 'stdinFile' is empty.", "Give a file path, or remove stdinFile.");
            CheckTemplates(tool, [stdinFile]);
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
            note.Add(
                "result.result is the stdout parsed as JSON, result.exitCode the exit code; a non-zero exit or non-JSON output raises ToolError");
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
        if (!s.ParseJson && s.DedupeLines)
            note.Add(
                "repeated output lines are removed (first kept); result has stdoutDuplicatesRemoved/stderrDuplicatesRemoved");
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

        OmlCodeMode.Sandbox.Utf8Environment.Apply(psi);

        string? argsCompact = null;
        string Resolve(string tmpl, out bool dropped)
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

                throw new ToolFailureException(
                    "BadArguments", $"Missing required argument '{key}' for '{Namespace}.{toolName}'.");
            });
            dropped = drop;
            return resolved;
        }

        foreach (var tmpl in spec.ArgTemplates)
        {
            var resolved = Resolve(tmpl, out var drop);
            if (!drop) psi.ArgumentList.Add(resolved);
        }

        if (spec.Env is { Count: > 0 })
        {
            foreach (var (name, tmpl) in spec.Env)
            {
                var value = Resolve(tmpl, out var drop);
                if (drop) continue;
                if (value.Contains('\0'))
                    throw new ToolFailureException(
                        "BadArguments",
                        $"The value of environment variable '{name}' for '{Namespace}.{toolName}' contains a NUL character.");
                psi.Environment[name] = value;
            }
        }

        string? stdinPath = null;
        if (!string.IsNullOrWhiteSpace(spec.StdinFile))
        {
            var p = Resolve(spec.StdinFile, out var drop);
            if (!drop)
            {
                stdinPath =
                    Path.GetFullPath(
                        p,
                        string.IsNullOrWhiteSpace(spec.WorkingDir) ? Directory.GetCurrentDirectory() : spec.WorkingDir);
                if (!File.Exists(stdinPath))
                    throw new ToolFailureException(
                        "BadArguments", $"stdinFile '{stdinPath}' for '{Namespace}.{toolName}' does not exist.");
                psi.RedirectStandardInput = true;
            }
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
            throw new ToolFailureException(
                "CommandNotFound", $"Executable '{spec.Executable}' could not start: {ex.Message}");
        }

        using (proc)
        {
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            // Fed concurrently with the readers, so a big input and a big output cannot block each other.
            Task? stdinTask = stdinPath is null ? null : FeedStdinAsync(proc, stdinPath, timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { } // already gone
                throw new ToolFailureException(
                    "ToolTimeout",
                    $"Command '{Namespace}.{toolName}' exceeded {spec.TimeoutMs} ms limit.",
                    $"Raise timeoutMs for tool '{toolName}' in codemode.json (now {spec.TimeoutMs}); the run's --timeout MS (0 = none) and limits.toolTimeoutsMs also apply. For multi-hour work use `run --detach` and `wait`.");
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (stdinTask is not null) await stdinTask;

            if (spec.NormalizeNewlines)
            {
                stdout = stdout.Replace("\r\n", "\n");
                stderr = stderr.Replace("\r\n", "\n");
            }

            if (spec.ParseJson)
                return ParsedJsonResult(toolName, proc.ExitCode, stdout, stderr);

            // Dedupe runs before counting and tailing; the removed counts are reported, never silent.
            var outRemoved = 0;
            var errRemoved = 0;
            if (spec.DedupeLines)
            {
                (stdout, outRemoved) = DedupeText(stdout, compiled.Strip);
                (stderr, errRemoved) = DedupeText(stderr, compiled.Strip);
            }

            // Per-call overrides (reserved names; an argTemplate placeholder of the same name wins).
            var tail = spec.TailLines;
            var wantCounts = true;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (!compiled.TailReserved && root.TryGetProperty("_tail", out var tv)
                    && tv.ValueKind != JsonValueKind.Null)
                {
                    if (tv.ValueKind != JsonValueKind.Number || !tv.TryGetInt32(out tail) || tail < 0)
                        throw new ToolFailureException(
                            "BadArguments",
                            $"'_tail' for '{Namespace}.{toolName}' must be an integer >= 0 (0 = all lines).");
                }
                if (!compiled.CountsReserved && root.TryGetProperty("_counts", out var cv)
                    && cv.ValueKind != JsonValueKind.Null)
                {
                    if (cv.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new ToolFailureException(
                            "BadArguments", $"'_counts' for '{Namespace}.{toolName}' must be true or false.");
                    wantCounts = cv.GetBoolean();
                }
            }

            // Counts always run over the FULL output, before tailing.
            var countValues = new List<(string Name, long Count)>();
            if (wantCounts)
            {
                foreach (var (name, rx, sum) in compiled.Counts)
                    countValues.Add(
                        (name, sum ? SumCaptured(rx, stdout, stderr) : CountDistinctMatchingLines(rx, stdout, stderr)));
            }

            // keepLines (stdout only) runs after counting, before tailing; the dropped count is reported, never silent.
            var outDropped = 0;
            if (compiled.Keep is not null)
                (stdout, outDropped) = KeepText(stdout, compiled.Keep);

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
                if (compiled.Keep is not null)
                    w.WriteNumber("stdoutLinesDropped", outDropped);
                if (spec.DedupeLines)
                {
                    w.WriteNumber("stdoutDuplicatesRemoved", outRemoved);
                    w.WriteNumber("stderrDuplicatesRemoved", errRemoved);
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
