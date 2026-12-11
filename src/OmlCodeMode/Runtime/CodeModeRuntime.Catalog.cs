using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OmlCodeMode.Connectors;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Policy;
using OmlCodeMode.Records;
using OmlCodeMode.Sandbox;
using OmlCodeMode.Security;
using OmlCodeMode.Skills;
namespace OmlCodeMode.Runtime;

public sealed partial class CodeModeRuntime : IDisposable
{
    /// <summary>
    /// Starts the connectors that load their tool list on first use (<see cref="IStartableConnector"/>: stdio MCP
    /// servers), all at once, so a following <see cref="SearchTools"/>, <see cref="DescribeTool"/> or <see
    /// cref="GenerateStubs"/> lists their tools. A server that fails to start is skipped and reported as "namespace:
    /// reason" in the result (empty when all started). Hosts call it before discovery; running a program never needs
    /// it. </summary>
    public async Task<string[]> StartConnectorsAsync(string? ns = null, CancellationToken ct = default)
    {
        var targets = _connectors.Values.OfType<IStartableConnector>()
            .Where(c => !c.IsStarted && (string.IsNullOrWhiteSpace(ns) || c.Namespace == ns)).ToArray();
        if (targets.Length == 0) return [];

        var failures = new List<string>();
        await Task.WhenAll(targets.Select(async c =>
        {
            try { await c.EnsureStartedAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (failures) failures.Add($"{c.Namespace}: {ex.Message}");
            }
        }));
        return [.. failures.Order(StringComparer.Ordinal)];
    }

    public IReadOnlyList<ToolDescriptor> SearchTools(string? query = null, string? ns = null, int limit = 20)
    {
        IEnumerable<ToolDescriptor> all = _connectors.Values.SelectMany(static c => c.ListTools());
        if (!string.IsNullOrWhiteSpace(ns))
        {
            if (!_connectors.TryGetValue(ns, out var connector))
            {
                throw CodemodeException.NotFound($"Unknown namespace '{ns}'.");
            }

            all = connector.ListTools();
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            all = all.Where(t => terms.All(term =>
                t.Path.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                t.Description.Contains(term, StringComparison.OrdinalIgnoreCase)));
        }

        return all.Take(Math.Clamp(limit, 1, 200)).ToList();
    }

    /// <summary>Every tool, optionally of one namespace, with no result cap (SearchTools caps at 200).</summary>
    public IReadOnlyList<ToolDescriptor> ListAllTools(string? ns = null)
    {
        if (string.IsNullOrWhiteSpace(ns))
        {
            return _connectors.Values.SelectMany(static c => c.ListTools()).ToList();
        }

        if (!_connectors.TryGetValue(ns, out var conn))
        {
            throw CodemodeException.NotFound($"Unknown namespace '{ns}'.");
        }

        return conn.ListTools().ToList();
    }

    /// <summary>Typed Python stubs for every tool (or one namespace): paste into an agent prompt.</summary>
    public string GenerateStubs(string? ns = null) => StubGenerator.GenerateText(ListAllTools(ns));

    public ToolDescriptor DescribeTool(string target)
    {
        var dot = target.IndexOf('.');
        if (dot <= 0 || dot >= target.Length - 1)
        {
            throw CodemodeException.NotFound($"Tool target '{target}' not found. Expected 'namespace.tool'.");
        }

        var ns = target[..dot];
        var name = target[(dot + 1)..];
        if (_connectors.TryGetValue(ns, out var conn))
        {
            var found =
                conn.ListTools().FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            if (found is not null) return found;
        }

        throw CodemodeException.NotFound($"Tool '{target}' not found.");
    }

    public string[] ListExecutions(int limit = 20) => ExecutionLog.ListExecutionIds(_dataDir, limit);

    public string Select(string idOrPrefix, string path)
    {
        var logPath = ResolveLogPath(idOrPrefix);
        var entries = ExecutionLog.Load(logPath, out var problems);
        if (problems.Count > 0)
        {
            throw CodemodeException.ReplayDivergence(problems[0]);
        }

        var outcome = ReconstructOutcome(Path.GetFileNameWithoutExtension(logPath), entries);
        return JsonPathSelector.SelectPath(outcome, entries, path);
    }

    public CheckResult Check(string code)
    {
        var known = new List<string>();
        var unknown = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void InspectTarget(string ns, string tool)
        {
            var target = $"{ns}.{tool}";
            if (!seen.Add(target))
                return;

            if (_connectors.TryGetValue(ns, out var conn) &&
                conn.ListTools().Any(t => string.Equals(t.Name, tool, StringComparison.OrdinalIgnoreCase)))
            {
                known.Add(target);
            }
            else
            {
                unknown.Add(target);
            }
        }

        foreach (Match m in DslCallTargetRegex.Matches(code))
        {
            InspectTarget(m.Groups[1].Value, m.Groups[2].Value);
        }

        foreach (Match m in FuncCallTargetRegex.Matches(code))
        {
            var ns = m.Groups[1].Value;
            var tool = m.Groups[2].Value;
            // For function-call style ns.tool(...), always inspect known namespaces or explicit unknown calls
            if (_connectors.ContainsKey(ns) || !IgnoredCallNamespaces.Contains(ns))
                InspectTarget(ns, tool);
        }

        return new CheckResult(known.ToArray(), unknown.ToArray());
    }

    public PruneResult Prune(int keepLatest = 50, TimeSpan? maxAge = null)
    {
        var dir = ExecutionLog.ExecutionsDir(_dataDir);
        if (!Directory.Exists(dir))
            return new PruneResult(0, 0, 0);

        var keep = Math.Max(0, keepLatest);
        var files = Directory.GetFiles(dir, "ex_*.jsonl")
            .OrderDescending(StringComparer.Ordinal)
            .ToArray();

        var nowUtc = DateTime.UtcNow;
        var deleted = 0;
        var kept = 0;
        long freedBytes = 0;

        for (var i = 0; i < files.Length; i++)
        {
            var path = files[i];
            var overCount = i >= keep;
            var tooOld = maxAge is { } age && (nowUtc - File.GetLastWriteTimeUtc(path)) > age;

            if (overCount || tooOld)
            {
                try
                {
                    var len = new FileInfo(path).Length;
                    File.Delete(path);
                    deleted++;
                    freedBytes += len;
                }
                catch
                {
                    kept++;
                }
            }
            else
            {
                kept++;
            }
        }

        return new PruneResult(deleted, kept, freedBytes);
    }

    public DoctorReport Doctor(string? configPath = null)
    {
        var warnings = new List<string>();
        var ok = true;

        try
        {
            Directory.CreateDirectory(_dataDir);
            var probe = Path.Combine(_dataDir, ".doctor_probe_" + Guid.NewGuid().ToString("N")[..6]);
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            ok = false;
            warnings.Add($"DataDir '{_dataDir}' is not writable: {ex.Message}");
        }

        if (configPath is not null && !File.Exists(configPath))
        {
            ok = false;
            warnings.Add($"Config file '{configPath}' does not exist.");
        }

        if (_connectors.Count == 0)
        {
            warnings.Add("No tool connectors configured.");
        }

        var toolCount = _connectors.Values.Sum(static c => c.ListTools().Count);
        var execDir = ExecutionLog.ExecutionsDir(_dataDir);
        var logCount = Directory.Exists(execDir) ? Directory.GetFiles(execDir, "ex_*.jsonl").Length : 0;

        return new DoctorReport(
            ok,
            _dataDir,
            configPath,
            _connectors.Count,
            toolCount,
            logCount,
            warnings.ToArray());
    }

    private static readonly Regex DslCallTargetRegex = new(
        @"\bcall\s+([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex FuncCallTargetRegex = new(
        @"\b([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly HashSet<string> IgnoredCallNamespaces = new(StringComparer.OrdinalIgnoreCase)
    {
        "json", "math", "re", "os", "sys", "time", "datetime", "itertools", "collections", "functools",
        "self", "this", "console", "string", "list", "dict", "set",
    };
}
