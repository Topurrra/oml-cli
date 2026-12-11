using System.Text.Json;
using System.Text.RegularExpressions;
using OmlCodeMode.Connectors;
using OmlCodeMode.Errors;
using OmlCodeMode.Policy;

namespace OmlCodeMode.Config;

/// <summary>The <c>mcp_stdio</c> connector type of codemode.json: validation, and the mapping onto <see
/// cref="McpStdioConnector"/>.</summary>
internal static partial class McpStdioConfig
{
    public const string TypeName = "mcp_stdio";

    /// <summary>Most copies of a server a pool could run (the key is validated against it, but only 1 is
    /// implemented).</summary>
    private const int MaxProcesses = 8;

    /// <summary>
    /// What a server inherits from the host when <c>inheritEnv</c> is not <c>true</c>: where programs and folders live,
    /// the locale and the machine. No credential is among them; anything else comes from <c>env</c> or an
    /// <c>inheritEnv</c> glob. </summary>
    internal static readonly string[] BaseEnv =
    [
        "PATH", "HOME", "USER", "LOGNAME", "SHELL", "LANG", "LC_ALL", "LC_CTYPE", "TZ", "TERM", "TMPDIR",
        "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME", "XDG_RUNTIME_DIR",
        "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "PROGRAMDATA", "ALLUSERSPROFILE", "PUBLIC",
        "PROGRAMFILES",
            "PROGRAMFILES(X86)",
            "PROGRAMW6432",
            "COMMONPROGRAMFILES",
            "COMMONPROGRAMFILES(X86)",
            "COMMONPROGRAMW6432",
        "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR", "COMSPEC", "PATHEXT", "TEMP", "TMP", "USERNAME",
        "OS", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS",
    ];

    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex EnvRef();

    public static void Check(ConnectorConfig c)
    {
        var at = $"connectors[{c.Namespace}]";
        if (string.IsNullOrWhiteSpace(c.Command))
            throw CodemodeException.ConfigError(
                $"{at}: mcp_stdio needs 'command' (the server's executable).",
                "Example: \"command\": \"npx\", \"args\": [\"-y\", \"some-mcp-server\"].");
        if (c.Args is not null && c.Args.Any(static a => a is null))
            throw CodemodeException.ConfigError($"{at}.args must be a list of strings.");
        if (c.Env is not null)
        {
            foreach (var (k, v) in c.Env)
            {
                if (string.IsNullOrWhiteSpace(k) || k.Contains('=', StringComparison.Ordinal))
                    throw CodemodeException.ConfigError($"{at}.env has the invalid variable name '{k}'.");
                if (v is null)
                    throw CodemodeException.ConfigError(
                        $"{at}.env.{k} must be a string.",
                        "Use \"${NAME}\" to read a value from the host environment.");
            }
        }

        if (c.Secrets is not null && c.Secrets.Any(static s => string.IsNullOrWhiteSpace(s)))
            throw CodemodeException.ConfigError(
                $"{at}.secrets must be a list of env names.",
                "Name the entries of env whose values must never appear in a result, error or log.");

        if (c.InheritEnv is { } inherit)
        {
            var ok = inherit.ValueKind is JsonValueKind.True or JsonValueKind.False
                     || (inherit.ValueKind == JsonValueKind.Array
                         && inherit.EnumerateArray()
                             .All(
                                 static e =>
                                     e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString())));
            if (!ok)
                throw CodemodeException.ConfigError(
                    $"{at}.inheritEnv must be true or a list of variable names or globs.",
                    "Example: [\"OML_*\", \"!*_TOKEN\"]. true passes the whole host environment (credentials included); the default passes only a short base list.");
        }

        Positive(at, "startupTimeoutMs", c.StartupTimeoutMs);
        Positive(at, "callTimeoutMs", c.CallTimeoutMs);
        Positive(at, "maxConcurrency", c.MaxConcurrency);

        if (c.Serial is { } serial && serial.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw CodemodeException.ConfigError(
                serial.ValueKind == JsonValueKind.Array
                    ? $"{at}.serial as a list of tool names is not supported here."
                    : $"{at}.serial must be true or false.",
                "Use \"serial\": true to run this server's calls one at a time (the same as maxConcurrency 1).");
        }

        if (c.Processes is { } processes)
        {
            if (processes is < 1 or > MaxProcesses)
                throw CodemodeException.ConfigError(
                    $"{at}.processes must be a whole number from 1 to {MaxProcesses} (got {processes}).");
            if (processes > 1)
            {
                throw CodemodeException.ConfigError(
                    $"{at}.processes {processes}: a pool of server copies is not supported yet; only 1 is.",
                    "Remove 'processes', or use maxConcurrency for servers that handle calls side by side.");
            }
        }

        if (c.OnAbandon is { } abandon)
        {
            if (abandon is not ("notify" or "restart"))
                throw CodemodeException.ConfigError(
                    $"{at}.onAbandon must be \"notify\" or \"restart\" (got '{abandon}').");
            if (abandon == "restart")
            {
                throw CodemodeException.ConfigError(
                    $"{at}.onAbandon \"restart\" is not supported yet; only \"notify\" is (the server is told with notifications/cancelled).",
                    "Remove 'onAbandon' (notify is the default).");
            }
        }
    }

    private static void Positive(string at, string key, int? value)
    {
        if (value is <= 0)
            throw CodemodeException.ConfigError($"{at}.{key} must be a positive whole number (got {value}).");
    }

    /// <summary>
    /// Builds the connector, which starts its server lazily. Environment references (<c>${NAME}</c>) are read here, on
    /// the host, and a name that is not set is an error naming it. Resolved credentials are added to <paramref
    /// name="secrets"/> and are masked in results, errors and the stderr tail.
    /// </summary>
    public static McpStdioConnector Build(
        ConnectorConfig c, string? toolRoot, Func<string, string?>? envLookup, List<string> secrets)
    {
        var lookup = envLookup ?? Environment.GetEnvironmentVariable;
        var env = CodemodeConfig.ApplyRepoRoot(c.Env, toolRoot);
        var listed = c.Secrets ?? [];
        if (env is not null)
        {
            foreach (var (key, template) in env)
            {
                var refs = EnvRef().Matches(template).Select(static m => m.Groups[1].Value).ToList();
                foreach (var name in refs)
                {
                    if (string.IsNullOrEmpty(lookup(name)))
                    {
                        throw CodemodeException.ConfigError(
                            $"connectors[{c.Namespace}].env.{key} refers to ${{{name}}}, which is not set.",
                            $"Set {name} in the environment of the process that runs codemode, or remove the entry.");
                    }
                }

                var isSecret = listed.Contains(key, StringComparer.OrdinalIgnoreCase)
                               || (refs.Count > 0
                                   && (McpStdioConnector.LooksSecret(key) || refs.Any(McpStdioConnector.LooksSecret)));
                if (isSecret)
                {
                    CredentialResolver.Resolve(template, lookup, out var resolved);
                    secrets.AddRange(resolved);
                }
            }
        }

        string[]? patterns = null;
        IEnumerable<string>? names = BaseEnv;
        if (c.InheritEnv is { } inherit)
        {
            if (inherit.ValueKind == JsonValueKind.True)
                names = null;
            else if (inherit.ValueKind == JsonValueKind.Array)
                patterns = [.. inherit.EnumerateArray().Select(static e => e.GetString()!)];
        }

        var serial = c.Serial is { ValueKind: JsonValueKind.True };
        var options = new McpStdioOptions
        {
            InheritEnvPatterns = patterns,
            MaskSecrets = true,
            SecretEnvNames = listed,
            // parseJsonText present: oml's data shape (structured content, one JSON text parsed or kept as text, {exit,
            // output} envelopes as data). Absent: the raw MCP reply, as for any other use of the connector.
            StructuredReplies = c.ParseJsonText.HasValue,
            ParseJsonText = c.ParseJsonText ?? true,
            StartupTimeoutMs = c.StartupTimeoutMs,
            MaxConcurrency = serial ? 1 : c.MaxConcurrency,
        };

        return McpStdioConnector.Create(
            c.Namespace,
            Which(CodemodeConfig.ApplyRepoRoot(c.Command, toolRoot)!),
            CodemodeConfig.ApplyRepoRoot(c.Args ?? [], toolRoot),
            CodemodeConfig.ResolveWorkingDir(toolRoot, CodemodeConfig.ApplyRepoRoot(c.WorkingDir, toolRoot)),
            env,
            lookup,
            throwOnIsError: true,
            inheritEnv: names,
            options: options);
    }

    /// <summary>A bare command name found on the host PATH (with PATHEXT on Windows), so a .cmd shim such as npx
    /// starts; anything else as given.</summary>
    internal static string Which(string exe)
    {
        if (Path.IsPathRooted(exe) || exe.Contains('/', StringComparison.Ordinal)
            || exe.Contains('\\', StringComparison.Ordinal)) return exe;
        var exts = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (OperatingSystem.IsWindows() && Path.HasExtension(exe) && File.Exists(Path.Combine(dir, exe)))
                    return Path.Combine(dir, exe);
                foreach (var ext in exts)
                {
                    var candidate = Path.Combine(dir, exe + ext);
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch (ArgumentException) { } // a malformed PATH entry
        }

        return exe;
    }
}
