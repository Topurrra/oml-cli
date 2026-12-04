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
    /// <summary>Turn \r\n into \n in stdout/stderr.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NormalizeNewlines { get; set; }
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

public sealed class SandboxConfig
{
    public string Type { get; set; } = "dsl";
    public string? Executable { get; set; }
    public string[]? Arguments { get; set; }
    public string? WorkingDir { get; set; }
    public int PoolSize { get; set; } = 2;
    public int TimeoutMs { get; set; } = 60_000;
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
    public PolicyConfig Policy { get; set; } = new();
    public ConnectorConfig[] Connectors { get; set; } = [];
    public SandboxConfig Sandbox { get; set; } = new();
    public LimitsConfig Limits { get; set; } = new();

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
            cfg.Validate(Path.GetDirectoryName(Path.GetFullPath(path)));
            return cfg;
        }
        catch (JsonException ex)
        {
            throw CodemodeException.ConfigError($"Invalid JSON in config '{path}': {ex.Message}");
        }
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
                            if (t.CountPatterns is not null)
                            {
                                foreach (var (pname, pattern) in t.CountPatterns)
                                    CommandConnector.CompileCountPattern($"{c.Namespace}.{t.Name}", pname, pattern);
                            }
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
        if (sbKind is not ("dsl" or "subprocess" or "warm_pool"))
        {
            throw CodemodeException.ConfigError(
                $"Unknown sandbox type '{Sandbox.Type}'.",
                "Supported sandbox types: dsl, subprocess, warm_pool.");
        }

        if (sbKind is "subprocess" or "warm_pool" && string.IsNullOrWhiteSpace(Sandbox.Executable))
        {
            throw CodemodeException.ConfigError($"Sandbox type '{Sandbox.Type}' requires 'executable'.");
        }
    }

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
        string? configBaseDir = null)
    {
        Validate(configBaseDir);
        var policy = BuildPolicy();

        ISandboxExecutor sandbox = Sandbox.Type.ToLowerInvariant() switch
        {
            "subprocess" => new SubprocessSandboxExecutor(
                Sandbox.Executable!,
                Sandbox.Arguments,
                Sandbox.WorkingDir,
                Sandbox.TimeoutMs),
            "warm_pool" => new WarmSandboxPool(
                Sandbox.Executable!,
                Sandbox.Arguments,
                Sandbox.WorkingDir,
                Sandbox.PoolSize,
                Sandbox.TimeoutMs),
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
                        t.Executable,
                        t.ArgTemplates,
                        t.WorkingDir,
                        t.TimeoutMs,
                        t.PolicyHint,
                        t.TailLines,
                        t.CountPatterns,
                        t.NormalizeNewlines));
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

        return new CodeModeRuntime(dataDir, policy, sandbox, envLookup, builtConnectors, knownSecrets: knownSecrets);
    }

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
[JsonSerializable(typeof(Dictionary<string, int>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class ConfigJsonContext : JsonSerializerContext;
