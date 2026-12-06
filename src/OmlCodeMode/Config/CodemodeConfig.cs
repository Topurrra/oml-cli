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

public sealed class PolicyRuleConfig
{
    public string Match { get; set; } = "";
    public string Action { get; set; } = "ask";
    public string? Name { get; set; }
    public Dictionary<string, string>? Args { get; set; }
}

public sealed class PolicyConfig
{
    public string DefaultAction { get; set; } = "ask";
    public PolicyRuleConfig[] Rules { get; set; } = [];
}

public sealed class CommandToolConfig
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Executable { get; set; } = "";
    public string[] ArgTemplates { get; set; } = [];
    public string? WorkingDir { get; set; }
    public int TimeoutMs { get; set; } = 30_000;
    public string PolicyHint { get; set; } = "ask";
    /// <summary>Keep only the last N lines of stdout and stderr (0 = all). Adds stdoutLines/stdoutOmitted/stderrLines/stderrOmitted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int TailLines { get; set; }
    /// <summary>name -> regex; adds "counts" (distinct matching lines over the full output, before tailing).</summary>
    public Dictionary<string, string>? CountPatterns { get; set; }
    /// <summary>name -> regex with one capture group; adds to "counts" the SUM of the number in group 1 over every matching line (not distinct). For summary lines such as "Failed!  - Failed: 3, Passed: 9".</summary>
    public Dictionary<string, string>? SumPatterns { get; set; }
    /// <summary>Keep only the stdout lines this regex matches (after counting, before tailing). Adds stdoutLinesDropped.</summary>
    public string? KeepLines { get; set; }
    /// <summary>Turn \r\n into \n in stdout/stderr.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NormalizeNewlines { get; set; }
    /// <summary>Parse stdout as JSON: the result becomes {"exitCode":0,"result":&lt;value&gt;}; non-zero exit or invalid JSON raises ToolError with the stderr tail.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ParseJson { get; set; }
    /// <summary>Remove output lines that repeat an earlier line (first kept), before countPatterns and tailLines. Adds stdoutDuplicatesRemoved/stderrDuplicatesRemoved. For MSBuild, which prints each diagnostic once per target framework.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DedupeLines { get; set; }
    /// <summary>Regex removed from a line before dedupeLines compares it (the printed line is kept as is). Needs dedupeLines.</summary>
    public string? DedupeStrip { get; set; }
    /// <summary>Environment variables for the process, merged over the inherited environment. Values take the same {arg} / {?arg} / {repoRoot} placeholders as argTemplates ({?arg} missing: the variable is not set).</summary>
    public Dictionary<string, string>? Env { get; set; }
    /// <summary>A file (placeholders allowed; relative to workingDir) whose content is fed to the process's stdin.</summary>
    public string? StdinFile { get; set; }
    /// <summary>Only in an included file's override: this tool replaces a tool of the same name from an included file (see "include").</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Override { get; set; }
    /// <summary>Optional JSON Schema of the call arguments; makes <c>stubs</c> print a typed signature for this tool.</summary>
    public JsonElement? InputSchema { get; set; }
}

public sealed class ConnectorConfig
{
    public string Namespace { get; set; } = "";
    public string Type { get; set; } = "demo";
    public CommandToolConfig[]? Tools { get; set; }
    public string? SpecPath { get; set; }
    public string? BaseUrl { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
}

/// <summary>
/// Hook a host passes to <see cref="CodemodeConfig.BuildRuntime"/> to supply the optional fast guest tier for
/// <c>sandbox.type = "pocketpy"</c>. It receives the configured isolated executor (warm pool or subprocess) and the
/// sandbox timeout, and returns the executor to use. The core library never references the fast tier itself.
/// </summary>
public delegate ISandboxExecutor FastTierFactory(ISandboxExecutor fallback, int timeoutMs);

public sealed class SandboxConfig
{
    public string Type { get; set; } = "dsl";
    public string? Executable { get; set; }
    public string[]? Arguments { get; set; }
    public string? WorkingDir { get; set; }
    public int PoolSize { get; set; } = 2;
    /// <summary>For type "pocketpy": the isolated executor that takes every program the fast tier cannot: subprocess (default, spawned only when a program falls back) | warm_pool (starts its guests at once; for a long-running serve).</summary>
    public string? Fallback { get; set; }
    public int TimeoutMs { get; set; } = 60_000;
    /// <summary>Guest confinement for subprocess / warm_pool: auto (default) | appcontainer | job | off. See GuestIsolationLevel.</summary>
    public string Isolation { get; set; } = GuestIsolationLevel.Auto;
    /// <summary>Folder with python.exe (an unzipped Python embeddable package) the guest may read. Enables appcontainer. Relative to the config file.</summary>
    public string? PythonHome { get; set; }
    /// <summary>
    /// Opt-in: folders the appcontainer guest may READ (read+execute, inherited by their children; never write). Relative to the config
    /// file. Nothing outside this list and pythonHome is ever granted. Drive roots and the user-profile folder are refused.
    /// Undo with: omlcodemode sandbox revoke.
    /// </summary>
    public string[]? ReadPaths { get; set; }
    /// <summary>Guest process memory cap in MB under job/appcontainer (0 = no cap).</summary>
    public int MemoryLimitMb { get; set; } = 512;
    /// <summary>Guest CPU hard cap in percent of the machine under job/appcontainer (0 = no cap).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int CpuRatePercent { get; set; }
}

public sealed class SkillsConfig
{
    /// <summary>A skills folder searched after the home skills dir (read-only; the home dir wins on a name clash). Relative to the config file.</summary>
    public string? SharedDir { get; set; }
}

public sealed class LimitsConfig
{
    public int MaxCalls { get; set; } = 100;
    public int MaxParallelCalls { get; set; } = 16;
    public int MaxResultChars { get; set; } = 0;
    public int MaxLogChars { get; set; } = 0;
    public int MaxValueBytes { get; set; } = 2 * 1024 * 1024;
    public int TimeoutMs { get; set; } = 60_000;
    public bool EnableSecretFirewall { get; set; } = false;
    public int CallTimeoutMs { get; set; } = 0;
    public Dictionary<string, int>? ToolTimeoutsMs { get; set; }
}

public sealed class CodemodeConfig
{
    public const string DefaultFileName = "codemode.json";
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public int Version { get; set; } = 1;
    /// <summary>Other config files whose connectors merge into this one (relative to this file). See <see cref="ResolveIncludes"/>.</summary>
    public string[]? Include { get; set; }
    public PolicyConfig Policy { get; set; } = new();
    public ConnectorConfig[] Connectors { get; set; } = [];
    public SandboxConfig Sandbox { get; set; } = new();
    public LimitsConfig Limits { get; set; } = new();
    public SkillsConfig Skills { get; set; } = new();

    /// <summary><c>skills.sharedDir</c> as a full path (relative paths resolve against the config folder), or null.</summary>
    public string? ResolveSharedSkillsDir(string? configBaseDir)
    {
        var d = Skills.SharedDir;
        if (string.IsNullOrWhiteSpace(d)) return null;
        return Path.GetFullPath(configBaseDir is not null && !Path.IsPathRooted(d) ? Path.Combine(configBaseDir, d) : d);
    }

    public static CodemodeConfig CreateDefault() => new()
    {
        Version = 1,
        Policy = new PolicyConfig
        {
            DefaultAction = "ask",
            Rules =
            [
                new PolicyRuleConfig { Match = "demo.drop_database", Action = "deny", Name = "deny-drop" },
                new PolicyRuleConfig { Match = "demo.delete_item", Action = "ask", Name = "ask-delete" },
                new PolicyRuleConfig { Match = "demo.*", Action = "allow", Name = "allow-demo" },
            ],
        },
        Connectors =
        [
            new ConnectorConfig { Namespace = "demo", Type = "demo" },
        ],
        Sandbox = new SandboxConfig { Type = "dsl", TimeoutMs = 60_000 },
        Limits = new LimitsConfig(),
    };

    public static string? FindConfigFile(string startDir)
    {
        var dir = Path.GetFullPath(startDir);
        while (!string.IsNullOrEmpty(dir))
        {
            var candidate = Path.Combine(dir, DefaultFileName);
            if (File.Exists(candidate))
                return candidate;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    public static CodemodeConfig Load(string path)
    {
        if (!File.Exists(path))
            throw CodemodeException.ConfigError($"Config file not found: '{path}'.");

        try
        {
            var json = File.ReadAllText(path, Utf8NoBom);
            var cfg = JsonSerializer.Deserialize(json, ConfigJsonContext.Default.CodemodeConfig)
                      ?? throw CodemodeException.ConfigError($"Config file '{path}' deserialized to null.");
            cfg.ResolveIncludes(Path.GetFullPath(path));
            cfg.Validate(Path.GetDirectoryName(Path.GetFullPath(path)));
            return cfg;
        }
        catch (JsonException ex)
        {
            throw CodemodeException.ConfigError($"Invalid JSON in config '{path}': {ex.Message}");
        }
    }

    /// <summary>
    /// Merges the connectors of every <c>include</c>d file (relative paths resolve against the including file; nested includes work;
    /// a file reached twice is merged once; a cycle is an error). Commands connectors of one namespace become one connector: included
    /// tools first, then this file's. A tool name defined in two files is an error naming both, unless the later definition sets
    /// <c>"override": true</c>, which replaces the earlier one in place. Only connectors are taken from an included file; its policy,
    /// sandbox and limits are ignored. Relative workingDir values resolve against the TOP config file.
    /// </summary>
    private void ResolveIncludes(string fullPath)
    {
        if (Include is not { Length: > 0 } includes) return;

        var merged = new List<ConnectorConfig>();
        var byNamespace = new Dictionary<string, ConnectorConfig>(StringComparer.OrdinalIgnoreCase);
        var origin = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fullPath };
        var stack = new List<string> { fullPath };

        void Merge(ConnectorConfig[] connectors, string file)
        {
            foreach (var c in connectors)
            {
                if (!string.Equals(c.Type, "commands", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(c.Namespace))
                {
                    merged.Add(c);
                    continue;
                }

                if (!byNamespace.TryGetValue(c.Namespace, out var target))
                {
                    target = new ConnectorConfig { Namespace = c.Namespace, Type = c.Type, Tools = [] };
                    byNamespace[c.Namespace] = target;
                    merged.Add(target);
                }

                var tools = new List<CommandToolConfig>(target.Tools!);
                foreach (var t in c.Tools ?? [])
                {
                    var key = $"{c.Namespace}.{t.Name}";
                    var at = -1;
                    for (var i = 0; i < tools.Count; i++)
                        if (string.Equals(tools[i].Name, t.Name, StringComparison.OrdinalIgnoreCase)) { at = i; break; }
                    if (at < 0)
                    {
                        tools.Add(t);
                        origin[key] = file;
                    }
                    else if (t.Override)
                    {
                        tools[at] = t;
                        origin[key] = file;
                    }
                    else
                    {
                        throw CodemodeException.ConfigError(
                            $"Tool '{key}' is defined in both '{origin[key]}' and '{file}'.",
                            $"Rename one, or set \"override\": true on the tool in '{file}' to replace the other.");
                    }
                }

                target.Tools = [.. tools];
            }
        }

        void Visit(string file, string[] incs, ConnectorConfig[] own)
        {
            var dir = Path.GetDirectoryName(file)!;
            foreach (var inc in incs)
            {
                if (string.IsNullOrWhiteSpace(inc))
                    throw CodemodeException.ConfigError($"'include' in '{file}' has an empty path.");
                var p = Path.GetFullPath(Path.IsPathRooted(inc) ? inc : Path.Combine(dir, inc));
                if (stack.Exists(s => string.Equals(s, p, StringComparison.OrdinalIgnoreCase)))
                    throw CodemodeException.ConfigError($"Config include cycle: {string.Join(" -> ", stack)} -> {p}.", "Remove one of the include entries.");
                if (!done.Add(p)) continue;
                if (!File.Exists(p))
                    throw CodemodeException.ConfigError($"Included config file not found: '{p}' (from '{file}').");

                CodemodeConfig sub;
                try
                {
                    sub = JsonSerializer.Deserialize(File.ReadAllText(p, Utf8NoBom), ConfigJsonContext.Default.CodemodeConfig)
                          ?? throw CodemodeException.ConfigError($"Included config '{p}' deserialized to null.");
                }
                catch (JsonException ex)
                {
                    throw CodemodeException.ConfigError($"Invalid JSON in included config '{p}': {ex.Message}");
                }

                stack.Add(p);
                Visit(p, sub.Include ?? [], sub.Connectors);
                stack.RemoveAt(stack.Count - 1);
            }

            Merge(own, file);
        }

        Visit(fullPath, includes, Connectors);
        Connectors = [.. merged];
        Include = null;
    }

    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(this, ConfigJsonContext.Default.CodemodeConfig);
        File.WriteAllText(path, json + "\n", Utf8NoBom);
    }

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
                                throw CodemodeException.ConfigError($"Command tool in '{c.Namespace}' requires 'name' and 'executable'.");
                            if (t.TailLines < 0)
                                throw CodemodeException.ConfigError($"Command tool '{c.Namespace}.{t.Name}': 'tailLines' must be >= 0 (got {t.TailLines}).");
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
                                        throw CodemodeException.ConfigError($"Command tool '{c.Namespace}.{t.Name}': '{pname}' is in both countPatterns and sumPatterns.", "Use a different name for one of them.");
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
                default:
                    throw CodemodeException.ConfigError(
                        $"Unknown connector type '{c.Type}' for namespace '{c.Namespace}'.",
                        "Supported connector types: demo, commands, openapi.");
            }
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
                sbKind == "pocketpy" ? "pocketpy runs programs it cannot take on this isolated Python; set sandbox.executable (for example \"py\" with arguments [\"-3\", \"<path>/sandbox_runner.py\"])." : null);
        }

        if (Sandbox.Fallback is not null && (sbKind != "pocketpy" || Sandbox.Fallback.ToLowerInvariant() is not ("warm_pool" or "subprocess")))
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

    /// <summary><c>sandbox.readPaths</c> as full paths (relative ones resolve against the config folder), or null.</summary>
    public string[]? ResolveReadPaths(string? baseDir) =>
        Sandbox.ReadPaths is { Length: > 0 } rp
            ? rp.Select(p => string.IsNullOrWhiteSpace(p)
                ? p
                : Path.GetFullPath(baseDir is not null && !Path.IsPathRooted(p) ? Path.Combine(baseDir, p) : p)).ToArray()
            : null;

    /// <summary>Every folder the config may have granted to the container SID: readPaths and the possible Python homes (for status and revoke).</summary>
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

    /// <summary>Isolation options for the guest, as configured (pythonHome and readPaths resolved against the config folder).</summary>
    public GuestIsolationOptions BuildIsolationOptions(string? configBaseDir = null, string? noticeDir = null) =>
        new(Sandbox.Isolation, ResolvePythonHome(configBaseDir), Sandbox.MemoryLimitMb, Sandbox.CpuRatePercent, ResolveReadPaths(configBaseDir), noticeDir);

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
            AgentName: agentName,
            MaxCalls: Math.Max(1, Limits.MaxCalls),
            MaxResultChars: Limits.MaxResultChars <= 0 ? 0 : Math.Max(200, Limits.MaxResultChars),
            MaxLogChars: Limits.MaxLogChars <= 0 ? 0 : Math.Max(200, Limits.MaxLogChars),
            MaxValueBytes: Math.Max(1024, Limits.MaxValueBytes),
            MaxParallelCalls: Math.Max(1, Limits.MaxParallelCalls),
            TimeoutMs: Math.Max(100, Limits.TimeoutMs),
            ReuseExecutionId: reuseExecutionId,
            EnableSecretFirewall: Limits.EnableSecretFirewall,
            CallTimeoutMs: Math.Max(0, Limits.CallTimeoutMs),
            ToolTimeoutsMs: Limits.ToolTimeoutsMs);

    public CodeModeRuntime BuildRuntime(
        string dataDir,
        Func<string, string?>? envLookup = null,
        string? configBaseDir = null,
        FastTierFactory? fastTier = null,
        string? repoRoot = null)
    {
        Validate(configBaseDir);
        // The folder tool paths hang off: the worktree root when the config was found in the main checkout, else the config's folder.
        var toolRoot = repoRoot ?? configBaseDir;
        var policy = BuildPolicy();

        ISandboxExecutor sandbox = Sandbox.Type.ToLowerInvariant() switch
        {
            "pocketpy" => fastTier is null
                ? throw CodemodeException.ConfigError(
                    "sandbox.type \"pocketpy\" is not available in this host.",
                    "Use the omlcodemode CLI, or set sandbox.type to warm_pool or subprocess.")
                : fastTier(
                    string.Equals(Sandbox.Fallback, "warm_pool", StringComparison.OrdinalIgnoreCase)
                        ? new WarmSandboxPool(
                            Sandbox.Executable!, Sandbox.Arguments, Sandbox.WorkingDir, Sandbox.PoolSize, Sandbox.TimeoutMs, BuildIsolationOptions(configBaseDir, dataDir))
                        : new SubprocessSandboxExecutor(
                            Sandbox.Executable!, Sandbox.Arguments, Sandbox.WorkingDir, Sandbox.TimeoutMs, BuildIsolationOptions(configBaseDir, dataDir)),
                    Sandbox.TimeoutMs),
            "subprocess" => new SubprocessSandboxExecutor(
                Sandbox.Executable!,
                Sandbox.Arguments,
                Sandbox.WorkingDir,
                Sandbox.TimeoutMs,
                BuildIsolationOptions(configBaseDir, dataDir)),
            "warm_pool" => new WarmSandboxPool(
                Sandbox.Executable!,
                Sandbox.Arguments,
                Sandbox.WorkingDir,
                Sandbox.PoolSize,
                Sandbox.TimeoutMs,
                BuildIsolationOptions(configBaseDir, dataDir)),
            _ => new DeterministicDslExecutor(),
        };

        var builtConnectors = new List<IConnector>();
        var knownSecrets = new List<string>();
        foreach (var c in Connectors)
        {
            switch (c.Type.ToLowerInvariant())
            {
                case "demo":
                    builtConnectors.Add(new DemoConnector());
                    break;
                case "commands":
                    var cmdSpecs = (c.Tools ?? []).Select(t => new CommandToolSpec(
                        t.Name,
                        t.Description,
                        ApplyRepoRoot(t.Executable, toolRoot)!,
                        ApplyRepoRoot(t.ArgTemplates, toolRoot),
                        ResolveWorkingDir(toolRoot, ApplyRepoRoot(t.WorkingDir, toolRoot)),
                        t.TimeoutMs,
                        t.PolicyHint,
                        t.TailLines,
                        t.CountPatterns,
                        t.NormalizeNewlines,
                        t.ParseJson,
                        t.InputSchema?.GetRawText(),
                        t.DedupeLines,
                        t.DedupeStrip,
                        ApplyRepoRoot(t.Env, toolRoot),
                        ApplyRepoRoot(t.StdinFile, toolRoot),
                        t.SumPatterns,
                        t.KeepLines));
                    builtConnectors.Add(new CommandConnector(c.Namespace, cmdSpecs));
                    break;
                case "openapi":
                    var specPath = configBaseDir is not null && !Path.IsPathRooted(c.SpecPath!)
                        ? Path.Combine(configBaseDir, c.SpecPath!)
                        : c.SpecPath!;
                    var specJson = File.ReadAllText(specPath, Utf8NoBom);
                    Dictionary<string, string>? headers = null;
                    if (c.Headers is { Count: > 0 })
                    {
                        headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var (hk, hv) in c.Headers)
                        {
                            headers[hk] = CredentialResolver.Resolve(hv, envLookup, out var resolved);
                            knownSecrets.AddRange(resolved);
                        }
                    }
                    builtConnectors.Add(OpenApiConnector.FromOpenApiJson(c.Namespace, specJson, c.BaseUrl, headers));
                    break;
            }
        }

        if (builtConnectors.Count == 0)
            builtConnectors.Add(new DemoConnector());

        var skills = new OmlCodeMode.Skills.SkillStore(OmlCodeMode.Skills.SkillStore.DefaultDir(dataDir), ResolveSharedSkillsDir(configBaseDir));
        return new CodeModeRuntime(dataDir, policy, sandbox, envLookup, builtConnectors, knownSecrets: knownSecrets, skills: skills);
    }

    /// <summary>Replaces the <c>{repoRoot}</c> placeholder with the tool root; with no root it stays as written.</summary>
    internal static string? ApplyRepoRoot(string? s, string? root) =>
        root is null || s is null || !s.Contains("{repoRoot}", StringComparison.Ordinal) ? s : s.Replace("{repoRoot}", root, StringComparison.Ordinal);

    internal static Dictionary<string, string>? ApplyRepoRoot(Dictionary<string, string>? env, string? root)
    {
        if (root is null || env is null) return env;
        var copy = new Dictionary<string, string>(env.Count);
        foreach (var (k, v) in env) copy[k] = ApplyRepoRoot(v, root)!;
        return copy;
    }

    internal static string[] ApplyRepoRoot(string[] items, string? root)
    {
        if (root is null) return items;
        string[]? copy = null;
        for (var i = 0; i < items.Length; i++)
        {
            var r = ApplyRepoRoot(items[i], root);
            if (!ReferenceEquals(r, items[i])) (copy ??= (string[])items.Clone())[i] = r!;
        }

        return copy ?? items;
    }

    /// <summary>A relative tool workingDir resolves against the config file's folder (so one config works unchanged in a copied folder or git worktree); with no config folder it stays as given.</summary>
    internal static string? ResolveWorkingDir(string? configBaseDir, string? workingDir) =>
        configBaseDir is not null && !string.IsNullOrWhiteSpace(workingDir) && !Path.IsPathRooted(workingDir)
            ? Path.GetFullPath(Path.Combine(configBaseDir, workingDir))
            : workingDir;

    private static PolicyAction ParseAction(string value, string field) => value.ToLowerInvariant() switch
    {
        "allow" => PolicyAction.Allow,
        "ask" => PolicyAction.Ask,
        "deny" => PolicyAction.Deny,
        _ => throw CodemodeException.ConfigError($"Invalid policy action '{value}' in '{field}'.", "Use allow, ask, or deny."),
    };
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CodemodeConfig))]
[JsonSerializable(typeof(PolicyConfig))]
[JsonSerializable(typeof(PolicyRuleConfig))]
[JsonSerializable(typeof(ConnectorConfig))]
[JsonSerializable(typeof(CommandToolConfig))]
[JsonSerializable(typeof(SandboxConfig))]
[JsonSerializable(typeof(LimitsConfig))]
[JsonSerializable(typeof(SkillsConfig))]
[JsonSerializable(typeof(Dictionary<string, int>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class ConfigJsonContext : JsonSerializerContext;
