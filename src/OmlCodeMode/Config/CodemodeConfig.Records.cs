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
    public int MaxResultChars { get; set; }
    public int MaxLogChars { get; set; }
    public int MaxValueBytes { get; set; } = 2 * 1024 * 1024;
    public int TimeoutMs { get; set; } = 60_000;
    public bool EnableSecretFirewall { get; set; }
    public int CallTimeoutMs { get; set; }
    public Dictionary<string, int>? ToolTimeoutsMs { get; set; }
}
