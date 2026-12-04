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
    string PolicyHint = "ask");

/// <summary>
/// Safe command-line tool connector using ProcessStartInfo.ArgumentList exclusively (never shell strings).
/// Enforces per-command timeouts and entire-process-tree cleanup.
/// </summary>
public sealed partial class CommandConnector : IConnector
{
    private readonly Dictionary<string, CommandToolSpec> _specs = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex PlaceholderRegex();

    public string Namespace { get; }

    public CommandConnector(string ns, IEnumerable<CommandToolSpec> specs)
    {
        Namespace = ns;
        foreach (var s in specs)
        {
            _specs[s.Name] = s;
        }
    }

    public IReadOnlyList<ToolDescriptor> ListTools() =>
        _specs.Values
            .Select(s => new ToolDescriptor(
                Namespace,
                s.Name,
                s.Description,
                $"{Namespace}.{s.Name}(...)",
                s.PolicyHint))
            .ToArray();

    public async Task<string> CallAsync(string toolName, string argsJson, CancellationToken ct = default)
    {
        if (!_specs.TryGetValue(toolName, out var spec))
        {
            throw new ToolFailureException("UnknownTool", $"No command tool '{Namespace}.{toolName}'.");
        }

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

            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("exitCode", proc.ExitCode);
                w.WriteString("stdout", stdout);
                w.WriteString("stderr", stderr);
                w.WriteEndObject();
            }

            return Encoding.UTF8.GetString(ms.ToArray());
        }
    }
}
