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
    /// <summary>Keep only the last N lines of stdout and stderr (0 = all). Adds
    /// stdoutLines/stdoutOmitted/stderrLines/stderrOmitted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int TailLines { get; set; }
    /// <summary>name -> regex; adds "counts" (distinct matching lines over the full output, before tailing).</summary>
    public Dictionary<string, string>? CountPatterns { get; set; }
    /// <summary>name -> regex with one capture group; adds to "counts" the SUM of the number in group 1 over every
    /// matching line (not distinct). For summary lines such as "Failed! - Failed: 3, Passed: 9".</summary>
    public Dictionary<string, string>? SumPatterns { get; set; }
    /// <summary>Keep only the stdout lines this regex matches (after counting, before tailing). Adds
    /// stdoutLinesDropped.</summary>
    public string? KeepLines { get; set; }
    /// <summary>Turn \r\n into \n in stdout/stderr.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NormalizeNewlines { get; set; }
    /// <summary>Parse stdout as JSON: the result becomes {"exitCode":0,"result":&lt;value&gt;}; non-zero exit or
    /// invalid JSON raises ToolError with the stderr tail.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ParseJson { get; set; }
    /// <summary>Remove output lines that repeat an earlier line (first kept), before countPatterns and tailLines. Adds
    /// stdoutDuplicatesRemoved/stderrDuplicatesRemoved. For MSBuild, which prints each diagnostic once per target
    /// framework.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DedupeLines { get; set; }
    /// <summary>Regex removed from a line before dedupeLines compares it (the printed line is kept as is). Needs
    /// dedupeLines.</summary>
    public string? DedupeStrip { get; set; }
    /// <summary>Environment variables for the process, merged over the inherited environment. Values take the same
    /// {arg} / {?arg} / {repoRoot} placeholders as argTemplates ({?arg} missing: the variable is not set).</summary>
    public Dictionary<string, string>? Env { get; set; }
    /// <summary>A file (placeholders allowed; relative to workingDir) whose content is fed to the process's
    /// stdin.</summary>
    public string? StdinFile { get; set; }
    /// <summary>Only in an included file's override: this tool replaces a tool of the same name from an included file
    /// (see "include").</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Override { get; set; }
    /// <summary>Optional JSON Schema of the call arguments; makes <c>stubs</c> print a typed signature for this
    /// tool.</summary>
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

    // ---- type "mcp_stdio": a stdio MCP server, started on its first use ----

    /// <summary>mcp_stdio: the server's executable (a bare name is looked up on PATH). <c>{repoRoot}</c> is replaced as
    /// in commands tools.</summary>
    public string? Command { get; set; }
    /// <summary>mcp_stdio: arguments of <see cref="Command"/>.</summary>
    public string[]? Args { get; set; }
    /// <summary>mcp_stdio: the server's working folder; relative to the config file, like a commands tool's.</summary>
    public string? WorkingDir { get; set; }
    /// <summary>mcp_stdio: variables set for the server. <c>${NAME}</c> is read from the host environment when the
    /// connector is built, never written anywhere.</summary>
    public Dictionary<string, string>? Env { get; set; }
    /// <summary>mcp_stdio: names of <see cref="Env"/> entries whose values are secrets whatever their names look like
    /// (names that look like a credential are secret already). Masked in results, errors and logs.</summary>
    public string[]? Secrets { get; set; }
    /// <summary>mcp_stdio: false/absent: the server inherits only a short base list (PATH, temp and profile folders,
    /// locale ...); a list of names or globs (<c>*</c>, <c>?</c>, <c>!</c> excludes) adds host variables; true passes
    /// the whole host environment.</summary>
    public JsonElement? InheritEnv { get; set; }
    /// <summary>mcp_stdio: time for initialize + tools/list; after it the start fails with the server's stderr. Absent:
    /// no limit.</summary>
    public int? StartupTimeoutMs { get; set; }
    /// <summary>mcp_stdio: time limit of one call to this server (a pattern <c>namespace.*</c> in the limits' tool
    /// timeouts; an entry of <c>limits.toolTimeoutsMs</c> for the same pattern wins).</summary>
    public int? CallTimeoutMs { get; set; }
    /// <summary>mcp_stdio: calls in flight at once; more wait. Absent: unlimited.</summary>
    public int? MaxConcurrency { get; set; }
    /// <summary>mcp_stdio: true runs the server's calls one at a time (maxConcurrency 1).</summary>
    public JsonElement? Serial { get; set; }
    /// <summary>mcp_stdio: present: results come as data (structured content, one text parsed as JSON when true or kept
    /// as text when false, several texts as a list, an {exit, output} envelope even when marked isError). Absent: the
    /// raw MCP reply.</summary>
    public bool? ParseJsonText { get; set; }
    /// <summary>mcp_stdio: copies of the server (1 to 8). Only 1 is implemented.</summary>
    public int? Processes { get; set; }
    /// <summary>mcp_stdio: "notify" (default; the server is told when a call is given up on). "restart" is not
    /// implemented.</summary>
    public string? OnAbandon { get; set; }
}

/// <summary>Who may approve, and for how long (<c>approval</c> in codemode.json). Absent: today's behaviour.</summary>
public sealed class ApprovalConfig
{
    /// <summary>Approving needs a person at a terminal. Only true is accepted: a false would let a script or an agent
    /// approve its own paused call.</summary>
    public bool RequireTerminal { get; set; } = true;
    /// <summary>An approval expires: a paused execution older than this can no longer be approved (unless --stale), and
    /// a standing approval ends after it. 0 or absent: never.</summary>
    public long? TtlMs { get; set; }
    /// <summary>The most an approval may cover in advance: "all" (every later call), "same-tool" (later calls of the
    /// pending tools) or "off" (the pending calls only). Absent: today's behaviour (standing approvals
    /// allowed).</summary>
    public string? Standing { get; set; }
}

/// <summary>What <c>prune</c> keeps by default (<c>retention</c> in codemode.json). The command line's --keep
/// wins.</summary>
public sealed class RetentionConfig
{
    /// <summary>Newest executions kept (default 50).</summary>
    public int? MaxExecutions { get; set; }
    /// <summary>Executions last written longer ago than this many days are pruned. Absent: no age limit.</summary>
    public double? MaxAgeDays { get; set; }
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
    /// <summary>For type "pocketpy": the isolated executor that takes every program the fast tier cannot: subprocess
    /// (default, spawned only when a program falls back) | warm_pool (starts its guests at once; for a long-running
    /// serve).</summary>
    public string? Fallback { get; set; }
    public int TimeoutMs { get; set; } = 60_000;
    /// <summary>Guest confinement for subprocess / warm_pool: auto (default) | appcontainer | job | off. See
    /// GuestIsolationLevel.</summary>
    public string Isolation { get; set; } = GuestIsolationLevel.Auto;
    /// <summary>Folder with python.exe (an unzipped Python embeddable package) the guest may read. Enables
    /// appcontainer. Relative to the config file.</summary>
    public string? PythonHome { get; set; }
    /// <summary>
    /// Opt-in: folders the appcontainer guest may READ (read+execute, inherited by their children; never write).
    /// Relative to the config file. Nothing outside this list and pythonHome is ever granted. Drive roots and the
    /// user-profile folder are refused. Undo with: omlcodemode sandbox revoke.
    /// </summary>
    public string[]? ReadPaths { get; set; }
    /// <summary>Guest process memory cap in MB under job/appcontainer (0 = no cap).</summary>
    public int MemoryLimitMb { get; set; } = 512;
    /// <summary>Guest CPU hard cap in percent of the machine under job/appcontainer (0 = no cap).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int CpuRatePercent { get; set; }
    /// <summary>Opt-in: with isolation off the guest gets only a safe base environment (PATH, SYSTEMROOT, TEMP and so
    /// on), not the whole parent environment. Job and appcontainer always run with a clean block.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CleanEnv { get; set; }
    /// <summary>
    /// Opt-in: the exact environment variable names a guest with isolation off inherits. It REPLACES the built-in list
    /// (PATH, SYSTEMROOT, COMSPEC, TEMP, TMP, HOME, USERPROFILE, LANG, LC_ALL, SYSTEMDRIVE, WINDIR, PYTHONHOME,
    /// PYTHONPATH, PYTHONNOUSERSITE, PYTHONDONTWRITEBYTECODE) and implies <c>cleanEnv</c>; SYSTEMROOT is always kept on
    /// Windows because Python cannot start without it. Unset: the built-in list. Job and appcontainer ignore it (they
    /// build their own block). </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? CleanEnvAllow { get; set; }
    /// <summary>warm_pool only: start a replacement guest after each run (default true when unset). Set false for a
    /// one-shot CLI: one guest is warmed and none is started after the run.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Replenish { get; set; }
    /// <summary>warm_pool only: compile and run the configured helpers in each warm guest before any run (default true
    /// when unset); false loads them in the run, as the subprocess executor does.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PreloadHelpers { get; set; }
    /// <summary>
    /// Helper modules the guest loads before the program, each as <c>helpers.&lt;name&gt;</c> (for example <c>oml =
    /// helpers.oml</c>). Paths are relative to the config file. A helper is ordinary guest code: it gets the guest's
    /// restrictions and no host access of its own. </summary>
    public HelperConfig[]? Helpers { get; set; }
    /// <summary>
    /// Host environment variables to hand to the guest. Not implemented, and refused when not empty: the guest is
    /// untrusted program code, a variable in its environment can be read by the program and returned to the agent, and
    /// the guest starts with a clean one on purpose. </summary>
    public string[]? EnvPassthrough { get; set; }
}

public sealed class HelperConfig
{
    /// <summary>The module name: the program reads <c>helpers.&lt;name&gt;</c>. An identifier.</summary>
    public string Name { get; set; } = "";
    /// <summary>The Python source file, relative to the config file.</summary>
    public string Path { get; set; } = "";
}

public sealed class SkillsConfig
{
    /// <summary>A skills folder searched after the home skills dir (read-only; the home dir wins on a name clash).
    /// Relative to the config file.</summary>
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
