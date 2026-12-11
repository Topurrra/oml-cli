using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OmlCodeMode.Connectors;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Policy;
using OmlCodeMode.Runtime;
using OmlCodeMode.Sandbox;
namespace OmlCodeMode.Config;

public sealed partial class CodemodeConfig
{
    public void Validate(string? baseDir = null)
    {
        ParseAction(Policy.DefaultAction, "policy.defaultAction");
        foreach (var r in Policy.Rules)
        {
            if (string.IsNullOrWhiteSpace(r.Match))
                throw CodemodeException.ConfigError("Policy rule 'match' cannot be empty.");
            ParseAction(r.Action, $"policy.rules[{r.Match}].action");
        }

        foreach (var c in Connectors)
        {
            if (string.IsNullOrWhiteSpace(c.Namespace))
                throw CodemodeException.ConfigError("Connector 'namespace' cannot be empty.");

            var kind = c.Type.ToLowerInvariant();
            switch (kind)
            {
                case "demo":
                    break;
                case "commands":
                    if (c.Tools is not null)
                    {
                        foreach (var t in c.Tools)
                        {
                            if (string.IsNullOrWhiteSpace(t.Name) || string.IsNullOrWhiteSpace(t.Executable))
                                throw CodemodeException.ConfigError(
                                    $"Command tool in '{c.Namespace}' requires 'name' and 'executable'.");
                            if (t.TailLines < 0)
                                throw CodemodeException.ConfigError(
                                    $"Command tool '{c.Namespace}.{t.Name}': 'tailLines' must be >= 0 (got {t.TailLines}).");
                            CommandConnector.CheckTemplates($"{c.Namespace}.{t.Name}", t.ArgTemplates);
                            CommandConnector.CheckEnv($"{c.Namespace}.{t.Name}", t.Env, t.StdinFile);
                            if (t.InputSchema is { } schema)
                                CommandConnector.CheckInputSchema($"{c.Namespace}.{t.Name}", schema.GetRawText());
                            CommandConnector.CheckDedupe($"{c.Namespace}.{t.Name}", t.DedupeLines, t.DedupeStrip);
                            if (t.CountPatterns is not null)
                            {
                                foreach (var (pname, pattern) in t.CountPatterns)
                                    CommandConnector.CompileCountPattern($"{c.Namespace}.{t.Name}", pname, pattern);
                            }
                            if (t.SumPatterns is not null)
                            {
                                foreach (var (pname, pattern) in t.SumPatterns)
                                {
                                    if (t.CountPatterns is not null && t.CountPatterns.ContainsKey(pname))
                                        throw CodemodeException.ConfigError(
                                            $"Command tool '{c.Namespace}.{t.Name}': '{pname}' is in both countPatterns and sumPatterns.",
                                            "Use a different name for one of them.");
                                    CommandConnector.CompileSumPattern($"{c.Namespace}.{t.Name}", pname, pattern);
                                }
                            }
                            CommandConnector.CompileKeepLines($"{c.Namespace}.{t.Name}", t.KeepLines);
                        }
                    }
                    break;
                case "openapi":
                    if (string.IsNullOrWhiteSpace(c.SpecPath))
                        throw CodemodeException.ConfigError($"OpenAPI connector '{c.Namespace}' requires 'specPath'.");
                    var resolved = baseDir is not null && !Path.IsPathRooted(c.SpecPath)
                        ? Path.Combine(baseDir, c.SpecPath)
                        : c.SpecPath;
                    if (!File.Exists(resolved))
                        throw CodemodeException.ConfigError($"OpenAPI spec file not found: '{resolved}'.");
                    break;
                case McpStdioConfig.TypeName:
                    McpStdioConfig.Check(c);
                    break;
                default:
                    throw CodemodeException.ConfigError(
                        $"Unknown connector type '{c.Type}' for namespace '{c.Namespace}'.",
                        "Supported connector types: demo, commands, openapi, mcp_stdio.");
            }
        }

        if (Approval is { } approval)
        {
            if (!approval.RequireTerminal)
            {
                throw CodemodeException.ConfigError(
                    "approval.requireTerminal false is refused: approving must always come from a person at a terminal.",
                    "Remove it (true is the only behaviour). A script or an agent cannot approve its own paused call.");
            }

            if (approval.TtlMs is < 0)
                throw CodemodeException.ConfigError(
                    $"approval.ttlMs must be 0 (no expiry) or more (got {approval.TtlMs}).");
            _ = ParseStanding(approval.Standing);
        }

        if (Retention is { } retention)
        {
            if (retention.MaxExecutions is < 0)
                throw CodemodeException.ConfigError(
                    $"retention.maxExecutions must be 0 or more (got {retention.MaxExecutions}).");
            if (retention.MaxAgeDays is < 0 || retention.MaxAgeDays is { } d
                && (double.IsNaN(d) || double.IsInfinity(d)))
                throw CodemodeException.ConfigError(
                    $"retention.maxAgeDays must be a number of days, 0 or more (got {retention.MaxAgeDays}).");
        }

        if (Agent is not null && string.IsNullOrWhiteSpace(Agent))
            throw CodemodeException.ConfigError(
                "'agent' must not be empty.", "Remove it, or name the agent recorded in the run log.");

        if (Sandbox.EnvPassthrough is { Length: > 0 })
        {
            throw CodemodeException.ConfigError(
                "sandbox.envPassthrough is not supported: the guest runs untrusted program code and starts with a clean environment on purpose.",
                "Read the value on the host instead: a connector tool (commands env, or an mcp_stdio server with env ${NAME}) keeps the credential out of the program.");
        }

        if (Sandbox.CleanEnvAllow is { } allowNames
            && allowNames.Any(n => string.IsNullOrWhiteSpace(n) || n.Contains('=')))
        {
            throw CodemodeException.ConfigError(
                "sandbox.cleanEnvAllow must list environment variable names (non-empty, without '=').",
                "For example [\"PATH\", \"SYSTEMROOT\", \"TEMP\"].");
        }

        var sbKind = Sandbox.Type.ToLowerInvariant();
        if (sbKind is not ("dsl" or "subprocess" or "warm_pool" or "pocketpy"))
        {
            throw CodemodeException.ConfigError(
                $"Unknown sandbox type '{Sandbox.Type}'.",
                "Supported sandbox types: dsl, subprocess, warm_pool, pocketpy.");
        }

        if (sbKind is "subprocess" or "warm_pool" or "pocketpy" && string.IsNullOrWhiteSpace(Sandbox.Executable))
        {
            throw CodemodeException.ConfigError(
                $"Sandbox type '{Sandbox.Type}' requires 'executable'.",
                sbKind == "pocketpy"
                    ? "pocketpy runs programs it cannot take on this isolated Python; set sandbox.executable (for example \"py\" with arguments [\"-3\", \"<path>/sandbox_runner.py\"])." : null);
        }

        if (Sandbox.Helpers is { Length: > 0 } helperList)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var h in helperList)
            {
                if (!GuestHelper.IsValidName(h.Name))
                    throw CodemodeException.ConfigError(
                        $"sandbox.helpers: '{h.Name}' is not a valid helper name.",
                        "Use letters, digits and underscores, not starting with a digit: the program reads helpers.<name>.");
                if (!names.Add(h.Name))
                    throw CodemodeException.ConfigError($"sandbox.helpers: '{h.Name}' is listed twice.");
                if (string.IsNullOrWhiteSpace(h.Path))
                    throw CodemodeException.ConfigError($"sandbox.helpers: helper '{h.Name}' needs a 'path'.");
                var helperPath = ResolveHelperPath(h.Path, baseDir);
                if (!File.Exists(helperPath))
                    throw CodemodeException.ConfigError(
                        $"sandbox.helpers: helper '{h.Name}' file not found: '{helperPath}'.",
                        "Paths are relative to the config file.");
            }
        }

        if (Sandbox.Fallback is not null
            && (sbKind != "pocketpy" || Sandbox.Fallback.ToLowerInvariant() is not ("warm_pool" or "subprocess")))
        {
            throw CodemodeException.ConfigError(
                $"Invalid sandbox.fallback '{Sandbox.Fallback}'.",
                "sandbox.fallback applies only to type \"pocketpy\" and is subprocess (default) or warm_pool.");
        }

        if (!GuestIsolationLevel.IsValid(Sandbox.Isolation))
        {
            throw CodemodeException.ConfigError(
                $"Unknown sandbox.isolation '{Sandbox.Isolation}'.",
                "Use one of: auto, appcontainer, job, off.");
        }

        if (Sandbox.MemoryLimitMb is < 0 or (> 0 and < 32))
        {
            throw CodemodeException.ConfigError(
                $"sandbox.memoryLimitMb must be 0 (no cap) or at least 32 (got {Sandbox.MemoryLimitMb}).",
                "Python needs about 20 MB to start; 512 is the default.");
        }

        if (Sandbox.CpuRatePercent is < 0 or > 100)
        {
            throw CodemodeException.ConfigError(
                $"sandbox.cpuRatePercent must be between 0 (no cap) and 100 (got {Sandbox.CpuRatePercent}).");
        }

        if (sbKind is "subprocess" or "warm_pool" or "pocketpy")
        {
            foreach (var rp in ResolveReadPaths(baseDir) ?? [])
                GuestAccess.CheckReadPath(rp);
        }

        if (OperatingSystem.IsWindows() && sbKind is "subprocess" or "warm_pool" or "pocketpy" &&
            Sandbox.Isolation.Equals(GuestIsolationLevel.AppContainer, StringComparison.OrdinalIgnoreCase))
        {
            var configured = ResolvePythonHome(baseDir);
            if (PythonSetup.FindHome(configured) is null)
            {
                throw CodemodeException.ConfigError(
                    configured is null
                        ? "sandbox.isolation is \"appcontainer\" but no Python home was found (sandbox.pythonHome is not set)."
                        : $"sandbox.pythonHome '{configured}' has no python.exe.",
                    "Run `omlcodemode setup-python` once (it downloads the python.org embeddable package), or unzip the 'Windows embeddable package (64-bit)' " +
                    "of Python 3.13 to a folder codemode owns and set sandbox.pythonHome to that folder.");
            }
        }
    }

    private string? ResolvePythonHome(string? baseDir)
    {
        if (string.IsNullOrWhiteSpace(Sandbox.PythonHome)) return null;
        return Path.GetFullPath(baseDir is not null && !Path.IsPathRooted(Sandbox.PythonHome)
            ? Path.Combine(baseDir, Sandbox.PythonHome)
            : Sandbox.PythonHome);
    }

    private static string ResolveHelperPath(string path, string? baseDir) =>
        Path.GetFullPath(baseDir is not null && !Path.IsPathRooted(path) ? Path.Combine(baseDir, path) : path);

    /// <summary>Reads <c>sandbox.helpers</c> (paths relative to the config folder) into helper modules; empty when none
    /// are configured.</summary>
    public GuestHelper[] LoadHelpers(string? baseDir) =>
        (Sandbox.Helpers ?? []).Select(
            h => new GuestHelper(h.Name, File.ReadAllText(ResolveHelperPath(h.Path, baseDir), Utf8NoBom))).ToArray();

    /// <summary><c>sandbox.readPaths</c> as full paths (relative ones resolve against the config folder), or
    /// null.</summary>
    public string[]? ResolveReadPaths(string? baseDir) =>
        Sandbox.ReadPaths is { Length: > 0 } rp
            ? rp.Select(p => string.IsNullOrWhiteSpace(p)
                ? p
                : Path.GetFullPath(baseDir is not null && !Path.IsPathRooted(p) ? Path.Combine(baseDir, p) : p))
                    .ToArray()
            : null;

    /// <summary>Every folder the config may have granted to the container SID: readPaths and the possible Python homes
    /// (for status and revoke).</summary>
    public (string Path, string Kind)[] GrantCandidates(string? baseDir)
    {
        var list = new List<(string, string)>();
        foreach (var p in ResolveReadPaths(baseDir) ?? []) list.Add((p, "readPath"));
        var configured = ResolvePythonHome(baseDir);
        if (configured is not null) list.Add((configured, "pythonHome"));
        list.Add((Path.Combine(AppContext.BaseDirectory, "python"), "pythonHome"));
        list.Add((PythonSetup.DefaultDir(), "pythonHome"));
        return list.DistinctBy(static x => x.Item1, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Isolation options for the guest, as configured (pythonHome and readPaths resolved against the config
    /// folder).</summary>
    public GuestIsolationOptions BuildIsolationOptions(string? configBaseDir = null, string? noticeDir = null) =>
        new(
            Sandbox.Isolation,
            ResolvePythonHome(configBaseDir),
            Sandbox.MemoryLimitMb,
            Sandbox.CpuRatePercent,
            ResolveReadPaths(configBaseDir),
            noticeDir);

    public PolicyEngine BuildPolicy()
    {
        var defaultAction = ParseAction(Policy.DefaultAction, "policy.defaultAction");
        var rules = Policy.Rules.Select((r, idx) => new PolicyRule(
            r.Match,
            ParseAction(r.Action, $"policy.rules[{r.Match}].action"),
            string.IsNullOrWhiteSpace(r.Name) ? $"rule-{idx}" : r.Name!,
            r.Args));

        return new PolicyEngine(rules, defaultAction);
    }

    public ExecuteOptions BuildExecuteOptions(string? agentName = null, string? reuseExecutionId = null) =>
        new(
            AgentName: agentName ?? Agent,
            MaxCalls: Math.Max(1, Limits.MaxCalls),
            MaxResultChars: Limits.MaxResultChars <= 0 ? 0 : Math.Max(200, Limits.MaxResultChars),
            MaxLogChars: Limits.MaxLogChars <= 0 ? 0 : Math.Max(200, Limits.MaxLogChars),
            MaxValueBytes: Math.Max(1024, Limits.MaxValueBytes),
            MaxParallelCalls: Math.Max(1, Limits.MaxParallelCalls),
            TimeoutMs: Math.Max(100, Limits.TimeoutMs),
            ReuseExecutionId: reuseExecutionId,
            EnableSecretFirewall: Limits.EnableSecretFirewall,
            CallTimeoutMs: Math.Max(0, Limits.CallTimeoutMs),
            ToolTimeoutsMs: ToolTimeouts());

    /// <summary><c>limits.toolTimeoutsMs</c> plus <c>namespace.*</c> for each mcp_stdio connector with a
    /// <c>callTimeoutMs</c> (an explicit entry for the same pattern wins).</summary>
    private Dictionary<string, int>? ToolTimeouts()
    {
        var map = Limits.ToolTimeoutsMs;
        Dictionary<string, int>? copy = null;
        foreach (var c in Connectors)
        {
            if (c.CallTimeoutMs is not > 0
                || !string.Equals(c.Type, McpStdioConfig.TypeName, StringComparison.OrdinalIgnoreCase)) continue;
            copy ??= map is null ? new Dictionary<string, int>() : new Dictionary<string, int>(map);
            copy.TryAdd($"{c.Namespace}.*", c.CallTimeoutMs.Value);
            map = copy;
        }

        return map;
    }
}
