using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Policy;

namespace OmlCodeMode.Connectors;

/// <summary>
/// Persistent JSON-RPC 2.0 MCP stdio client connector supporting concurrent in-flight multiplexing,
/// continuous stderr draining (preventing pipe buffer stalls), env passthrough, and tools/list paging.
/// </summary>
public sealed partial class McpStdioConnector : IStartableConnector, IDisposable
{
    private const int MaxListPages = 50;
    private const int MaxStderrTailLines = 64;

    /// <summary>The protocol version offered in initialize (newest supported).</summary>
    public const string OfferedProtocolVersion = "2025-06-18";

    /// <summary>Protocol versions this client accepts as the server's choice.</summary>
    public static readonly string[] SupportedProtocolVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];

    /// <summary>Default time the server gets to exit after stdin is closed, before the process tree is
    /// killed.</summary>
    public static readonly TimeSpan DefaultShutdownGrace = TimeSpan.FromSeconds(2);

    /// <summary>Nesting depth accepted in server messages. The JsonDocument default (64) rejects deep but valid
    /// results.</summary>
    public const int MaxMessageDepth = 1024;

    private static readonly JsonDocumentOptions MessageParseOptions = new() { MaxDepth = MaxMessageDepth };

    private readonly ProcessStartInfo _psi;
    private readonly string _executable;
    private readonly TimeSpan _shutdownGrace;
    private readonly bool _throwOnIsError;
    private readonly McpStdioOptions _options;
    private readonly SecretMasker _masker;
    private readonly SemaphoreSlim? _gate;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<string>> _pending = new();
    private readonly Queue<string> _stderrTail = new(MaxStderrTailLines);
    private readonly Lock _stderrLock = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private Process? _proc;
    private StreamWriter? _stdin;
    private volatile bool _started;
    private int _nextId;
    private McpToolInfo[] _toolInfos = [];
    private ToolDescriptor[] _tools = [];
    private bool _disposed;

    public string Namespace { get; }

    /// <summary>True once the server process has been started and initialized.</summary>
    public bool IsStarted => _started;

    /// <summary>The protocol version the server chose in initialize; null until started.</summary>
    public string? NegotiatedProtocolVersion { get; private set; }

    private McpStdioConnector(
        string ns,
        string executable,
        ProcessStartInfo psi,
        bool throwOnIsError,
        TimeSpan shutdownGrace,
        McpStdioOptions options,
        SecretMasker masker)
    {
        _options = options;
        _masker = masker;
        if (options.MaxConcurrency is > 0 and var max) _gate = new SemaphoreSlim(max, max);
        Namespace = ns;
        _executable = executable;
        _psi = psi;
        _throwOnIsError = throwOnIsError;
        _shutdownGrace = shutdownGrace;
    }

    private static StringComparer EnvNameComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Glob match of an environment variable name: <c>*</c> any run, <c>?</c> one character.</summary>
    public static bool GlobMatch(string name, string pattern)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        int n = 0, p = 0, star = -1, mark = 0;
        while (n < name.Length)
        {
            if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = n; }
            else if (p < pattern.Length &&
                     (pattern[p] == '?' || string.Compare(pattern, p, name, n, 1, cmp) == 0)) { p++; n++; }
            else if (star >= 0) { p = star + 1; n = ++mark; }
            else return false;
        }

        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    public static readonly string[] DefaultSafeInheritEnv =
    [
        "PATH", "SYSTEMROOT", "COMSPEC", "TEMP", "TMP", "HOME", "USERPROFILE", "LANG", "LC_ALL"
    ];

    /// <summary>
    /// Starts the server now and loads its tools (old behaviour). Prefer <see cref="Create"/> when the
    /// program might never call the server.
    /// </summary>
    public static async Task<McpStdioConnector> StartAsync(
        string ns,
        string executable,
        string[]? arguments = null,
        string? workingDir = null,
        IReadOnlyDictionary<string, string>? env = null,
        Func<string, string?>? envLookup = null,
        bool throwOnIsError = false,
        CancellationToken ct = default,
        IEnumerable<string>? inheritEnv = null,
        TimeSpan? shutdownGrace = null,
        McpStdioOptions? options = null)
    {
        var conn =
            Create(
                ns,
                executable,
                arguments,
                workingDir,
                env,
                envLookup,
                throwOnIsError,
                inheritEnv,
                shutdownGrace,
                options);
        try
        {
            await conn.EnsureStartedAsync(ct);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Builds the connector without starting the server: the process starts on the first
    /// <see cref="CallAsync"/>, <see cref="EnsureStartedAsync"/> or <see cref="ListToolInfosAsync"/>.
    /// Until then <see cref="ListTools"/> is empty.
    /// </summary>
    public static McpStdioConnector Create(
        string ns,
        string executable,
        string[]? arguments = null,
        string? workingDir = null,
        IReadOnlyDictionary<string, string>? env = null,
        Func<string, string?>? envLookup = null,
        bool throwOnIsError = false,
        IEnumerable<string>? inheritEnv = null,
        TimeSpan? shutdownGrace = null,
        McpStdioOptions? options = null)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        if (arguments is not null)
        {
            foreach (var a in arguments) psi.ArgumentList.Add(a);
        }

        if (!string.IsNullOrWhiteSpace(workingDir))
        {
            psi.WorkingDirectory = workingDir;
        }

        var maskSecrets = options is { MaskSecrets: true };
        var secrets = new List<string>();
        var patterns = options?.InheritEnvPatterns;
        if (inheritEnv is not null || patterns is not null)
        {
            var allowNames = new HashSet<string>(inheritEnv ?? [], EnvNameComparer);
            var include = new List<string>();
            var exclude = new List<string>();
            if (patterns is not null)
            {
                foreach (var p in patterns)
                {
                    if (string.IsNullOrEmpty(p)) continue;
                    if (p[0] == '!') { if (p.Length > 1) exclude.Add(p[1..]); }
                    else include.Add(p);
                }
            }

            var preserved = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in psi.Environment)
            {
                if (entry.Value is not string val) continue;
                var wanted = allowNames.Contains(entry.Key) || include.Exists(p => GlobMatch(entry.Key, p));
                if (wanted && !exclude.Exists(p => GlobMatch(entry.Key, p)))
                {
                    preserved[entry.Key] = val;
                    if (maskSecrets && include.Exists(p => GlobMatch(entry.Key, p)) && LooksSecret(entry.Key))
                        secrets.Add(val);
                }
            }

            psi.Environment.Clear();
            foreach (var (k, v) in preserved)
            {
                psi.Environment[k] = v;
            }
        }

        if (env is not null)
        {
            foreach (var (k, v) in env)
            {
                var resolved = CredentialResolver.Resolve(v, envLookup, out _);
                psi.Environment[k] = resolved;
                if (maskSecrets && IsSecretEnvEntry(k, v, options!.SecretEnvNames))
                {
                    secrets.Add(resolved);
                    // A value such as "Bearer abc..." leaks as its long word too.
                    secrets.AddRange(
                        resolved.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                            .Where(w => w.Length >= 12));
                }
            }
        }

        var masker =
            maskSecrets ? new SecretMasker(secrets, options!.MaskReplacement, options.MinSecretLength)
            : SecretMasker.None;
        return new McpStdioConnector(ns, executable, psi, throwOnIsError, shutdownGrace ?? DefaultShutdownGrace,
            options ?? new McpStdioOptions(), masker);
    }

    private static readonly string[] SecretNameParts =
        [
            "TOKEN",
            "SECRET",
            "PASSWORD",
            "PASSWD",
            "CREDENTIAL",
            "AUTH",
            "COOKIE",
            "BEARER",
            "APIKEY",
            "PRIVATEKEY",
            "ACCESSKEY"];

    /// <summary>True when a variable name looks like it holds a credential (case, '_' and '-' ignored).</summary>
    internal static bool LooksSecret(string name)
    {
        var flat = name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        foreach (var part in SecretNameParts)
        {
            if (flat.Contains(part, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static bool IsSecretEnvEntry(string key, string template, IReadOnlyCollection<string>? listed)
    {
        if (listed is not null && listed.Contains(key, EnvNameComparer)) return true;
        var any = false;
        for (var i = template.IndexOf("${", StringComparison.Ordinal); i >= 0; i =
            template.IndexOf("${", i + 2, StringComparison.Ordinal))
        {
            var end = template.IndexOf('}', i + 2);
            if (end < 0) break;
            any = true;
            if (LooksSecret(template.AsSpan(i + 2, end - i - 2).ToString())) return true;
        }

        return any && LooksSecret(key);
    }

}

/// <summary>A tool from tools/list with its raw JSON schemas (null when the server gave none).</summary>
public sealed record McpToolInfo(string Name, string Description, string? InputSchemaJson, string? OutputSchemaJson);

