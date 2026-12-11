using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
namespace OmlCodeMode.Connectors;

public sealed partial class CommandConnector : IConnector
{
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
