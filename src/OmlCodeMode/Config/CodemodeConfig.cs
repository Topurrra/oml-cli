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
    public const string DefaultFileName = "codemode.json";
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public int Version { get; set; } = 1;
    /// <summary>Other config files whose connectors merge into this one (relative to this file). See <see
    /// cref="ResolveIncludes"/>.</summary>
    public string[]? Include { get; set; }
    public PolicyConfig Policy { get; set; } = new();
    public ConnectorConfig[] Connectors { get; set; } = [];
    public SandboxConfig Sandbox { get; set; } = new();
    public LimitsConfig Limits { get; set; } = new();
    public SkillsConfig Skills { get; set; } = new();
    /// <summary>Approval rules for <c>approve</c>; null keeps today's behaviour. See <see
    /// cref="BuildApproveOptions"/>.</summary>
    public ApprovalConfig? Approval { get; set; }
    /// <summary>Defaults of <c>prune</c>; null keeps today's (the newest 50, no age limit).</summary>
    public RetentionConfig? Retention { get; set; }
    /// <summary>The agent name recorded in the log of a run that does not name one (<c>run --agent</c> wins). Absent:
    /// none.</summary>
    public string? Agent { get; set; }

    /// <summary>
    /// The options for <c>approve</c> under <c>approval</c>: <c>standing</c> is <c>MaxStanding</c>, and <c>ttlMs</c> is
    /// both the expiry of a standing approval and the longest a paused execution may wait (<c>MaxPausedAge</c>,
    /// bypassed by <paramref name="allowStale"/>). <c>requireTerminal</c> is not an option here: approving always needs
    /// <paramref name="hasTerminal"/>. </summary>
    public ApproveOptions BuildApproveOptions(
        bool hasTerminal,
        bool sameTool = false,
        bool allRemaining = false,
        string by = "operator",
        bool allowStale = false)
    {
        var ttl = Approval?.TtlMs is > 0 and var ms ? TimeSpan.FromMilliseconds(ms) : (TimeSpan?)null;
        return new ApproveOptions(
            HasTerminal: hasTerminal,
            SameTool: sameTool,
            AllRemaining: allRemaining,
            By: by,
            StandingTtl: ttl,
            MaxStanding: ParseStanding(Approval?.Standing),
            MaxPausedAge: ttl,
            AllowStale: allowStale);
    }

    /// <summary>What <c>prune</c> keeps by default under <c>retention</c>: the newest N executions (default 50) and an
    /// optional age limit.</summary>
    public (int Keep, TimeSpan? MaxAge) PruneDefaults() =>
        (Retention?.MaxExecutions ?? 50,
         Retention?.MaxAgeDays is { } days ? TimeSpan.FromDays(Math.Min(days, 36_500)) : null);

    private static StandingMode? ParseStanding(string? value) => value?.ToLowerInvariant() switch
    {
        null => null,
        "all" => StandingMode.All,
        "same-tool" => StandingMode.SameTool,
        "off" => StandingMode.Off,
        _ => throw CodemodeException.ConfigError($"Invalid approval.standing '{value}'.", "Use all, same-tool or off."),
    };

    /// <summary><c>skills.sharedDir</c> as a full path (relative paths resolve against the config folder), or
    /// null.</summary>
    public string? ResolveSharedSkillsDir(string? configBaseDir)
    {
        var d = Skills.SharedDir;
        if (string.IsNullOrWhiteSpace(d)) return null;
        return Path.GetFullPath(
            configBaseDir is not null && !Path.IsPathRooted(d) ? Path.Combine(configBaseDir, d) : d);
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
    /// Merges the connectors of every <c>include</c>d file (relative paths resolve against the including file; nested
    /// includes work; a file reached twice is merged once; a cycle is an error). Commands connectors of one namespace
    /// become one connector: included tools first, then this file's. A tool name defined in two files is an error
    /// naming both, unless the later definition sets <c>"override": true</c>, which replaces the earlier one in place.
    /// Only connectors are taken from an included file; its policy, sandbox and limits are ignored. Relative workingDir
    /// values resolve against the TOP config file. </summary>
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
                if (!string.Equals(c.Type, "commands", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(c.Namespace))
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
                    throw CodemodeException.ConfigError(
                        $"Config include cycle: {string.Join(" -> ", stack)} -> {p}.",
                        "Remove one of the include entries.");
                if (!done.Add(p)) continue;
                if (!File.Exists(p))
                    throw CodemodeException.ConfigError($"Included config file not found: '{p}' (from '{file}').");

                CodemodeConfig sub;
                try
                {
                    sub =
                        JsonSerializer.Deserialize(
                            File.ReadAllText(p, Utf8NoBom), ConfigJsonContext.Default.CodemodeConfig)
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

}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy
    .CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CodemodeConfig))]
[JsonSerializable(typeof(PolicyConfig))]
[JsonSerializable(typeof(PolicyRuleConfig))]
[JsonSerializable(typeof(ConnectorConfig))]
[JsonSerializable(typeof(CommandToolConfig))]
[JsonSerializable(typeof(SandboxConfig))]
[JsonSerializable(typeof(HelperConfig))]
[JsonSerializable(typeof(HelperConfig[]))]
[JsonSerializable(typeof(LimitsConfig))]
[JsonSerializable(typeof(SkillsConfig))]
[JsonSerializable(typeof(ApprovalConfig))]
[JsonSerializable(typeof(RetentionConfig))]
[JsonSerializable(typeof(Dictionary<string, int>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class ConfigJsonContext : JsonSerializerContext;
