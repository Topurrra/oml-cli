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
    public CodeModeRuntime BuildRuntime(
        string dataDir,
        Func<string, string?>? envLookup = null,
        string? configBaseDir = null,
        FastTierFactory? fastTier = null,
        string? repoRoot = null)
    {
        Validate(configBaseDir);
        // The folder tool paths hang off: the worktree root when the config was found in the main checkout, else the
        // config's folder.
        var toolRoot = repoRoot ?? configBaseDir;
        var policy = BuildPolicy();
        var helpers = LoadHelpers(configBaseDir);
        var preload = Sandbox.PreloadHelpers ?? true ? helpers : null;

        ISandboxExecutor sandbox = Sandbox.Type.ToLowerInvariant() switch
        {
            "pocketpy" => fastTier is null
                ? throw CodemodeException.ConfigError(
                    "sandbox.type \"pocketpy\" is not available in this host.",
                    "Use the omlcodemode CLI, or set sandbox.type to warm_pool or subprocess.")
                : fastTier(
                    string.Equals(Sandbox.Fallback, "warm_pool", StringComparison.OrdinalIgnoreCase)
                        ? new WarmSandboxPool(
                            Sandbox.Executable!, Sandbox.Arguments, Sandbox.WorkingDir, Sandbox.PoolSize, Sandbox
                                .TimeoutMs, BuildIsolationOptions(configBaseDir, dataDir),
                            Sandbox.CleanEnv, Sandbox.Replenish ?? true, preload, Sandbox.CleanEnvAllow)
                        : new SubprocessSandboxExecutor(
                            Sandbox.Executable!, Sandbox.Arguments, Sandbox.WorkingDir, Sandbox
                                .TimeoutMs, BuildIsolationOptions(configBaseDir, dataDir),
                            Sandbox.CleanEnv, Sandbox.CleanEnvAllow),
                    Sandbox.TimeoutMs),
            "subprocess" => new SubprocessSandboxExecutor(
                Sandbox.Executable!,
                Sandbox.Arguments,
                Sandbox.WorkingDir,
                Sandbox.TimeoutMs,
                BuildIsolationOptions(configBaseDir, dataDir),
                Sandbox.CleanEnv,
                Sandbox.CleanEnvAllow),
            "warm_pool" => new WarmSandboxPool(
                Sandbox.Executable!,
                Sandbox.Arguments,
                Sandbox.WorkingDir,
                Sandbox.PoolSize,
                Sandbox.TimeoutMs,
                BuildIsolationOptions(configBaseDir, dataDir),
                Sandbox.CleanEnv,
                Sandbox.Replenish ?? true,
                preload,
                Sandbox.CleanEnvAllow),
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
                case McpStdioConfig.TypeName:
                    builtConnectors.Add(McpStdioConfig.Build(c, toolRoot, envLookup, knownSecrets));
                    break;
            }
        }

        if (builtConnectors.Count == 0)
            builtConnectors.Add(new DemoConnector());

        var skills =
            new OmlCodeMode.Skills.SkillStore(
                OmlCodeMode.Skills.SkillStore.DefaultDir(dataDir), ResolveSharedSkillsDir(configBaseDir));
        return new CodeModeRuntime(
            dataDir,
            policy,
            sandbox,
            envLookup,
            builtConnectors,
            knownSecrets: knownSecrets,
            skills: skills,
            helpers: helpers);
    }

    /// <summary>Replaces the <c>{repoRoot}</c> placeholder with the tool root; with no root it stays as
    /// written.</summary>
    internal static string? ApplyRepoRoot(string? s, string? root) =>
        root is null || s is null || !s.Contains("{repoRoot}", StringComparison.Ordinal) ? s
            : s.Replace("{repoRoot}", root, StringComparison.Ordinal);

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

    /// <summary>A relative tool workingDir resolves against the config file's folder (so one config works unchanged in
    /// a copied folder or git worktree); with no config folder it stays as given.</summary>
    internal static string? ResolveWorkingDir(string? configBaseDir, string? workingDir) =>
        configBaseDir is not null && !string.IsNullOrWhiteSpace(workingDir) && !Path.IsPathRooted(workingDir)
            ? Path.GetFullPath(Path.Combine(configBaseDir, workingDir))
            : workingDir;

    private static PolicyAction ParseAction(string value, string field) => value.ToLowerInvariant() switch
    {
        "allow" => PolicyAction.Allow,
        "ask" => PolicyAction.Ask,
        "deny" => PolicyAction.Deny,
        _ => throw CodemodeException.ConfigError(
            $"Invalid policy action '{value}' in '{field}'.", "Use allow, ask, or deny."),
    };
}
