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
public sealed class McpStdioConnector : IStartableConnector, IDisposable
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

    /// <summary>Starts the server and loads tools if that has not happened yet (idempotent, thread-safe).</summary>
    public async Task EnsureStartedAsync(CancellationToken ct = default)
    {
        if (_started) return;
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _startLock.WaitAsync(ct);
        try
        {
            if (_started) return;
            ObjectDisposedException.ThrowIf(_disposed, this);

            Process proc;
            try
            {
                proc = Process.Start(_psi)
                       ?? throw new ToolFailureException(
                           "ConnectorUnavailable", $"Failed to start MCP server '{_executable}'.");
            }
            catch (Exception ex) when (ex is not ToolFailureException)
            {
                throw new ToolFailureException(
                    "ConnectorUnavailable", $"Cannot start MCP server '{_executable}': {ex.Message}");
            }

            _proc = proc;
            _stdin = proc.StandardInput;
            var stdout = proc.StandardOutput;
            var stderr = proc.StandardError;
            _ = Task.Run(() => ReadStdoutLoopAsync(proc, stdout));
            _ = Task.Run(() => DrainStderrLoopAsync(stderr));

            try
            {
                if (_options.StartupTimeoutMs is > 0 and var startupMs)
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limit.CancelAfter(startupMs);
                    try
                    {
                        await InitializeAndFetchToolsAsync(limit.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        var tail = GetRecentStderr();
                        throw new ToolFailureException("ConnectorUnavailable",
                            $"MCP server '{Namespace}' did not answer initialize and tools/list within {startupMs} ms" +
                            (tail.Length == 0 ? "." : "; its stderr: " + string.Join(" | ", tail)));
                    }
                }
                else
                {
                    await InitializeAndFetchToolsAsync(ct);
                }
            }
            catch
            {
                StopProcess();
                throw;
            }

            _started = true;
        }
        finally
        {
            _startLock.Release();
        }
    }

    public string[] GetRecentStderr()
    {
        lock (_stderrLock)
        {
            return _masker.Any ? _stderrTail.Select(_masker.Apply).ToArray() : _stderrTail.ToArray();
        }
    }

    /// <summary>Tools loaded so far; empty until the server has been started.</summary>
    public IReadOnlyList<ToolDescriptor> ListTools() => _tools;

    /// <summary>Starts the server if needed and returns every tool with its input and output schema.</summary>
    public async Task<IReadOnlyList<McpToolInfo>> ListToolInfosAsync(CancellationToken ct = default)
    {
        await EnsureStartedAsync(ct);
        return _toolInfos;
    }

    /// <summary>Tool infos (with schemas) loaded so far; empty until the server has been started.</summary>
    public IReadOnlyList<McpToolInfo> ListToolInfos() => _toolInfos;

    public async Task<string> CallAsync(string toolName, string argsJson, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureStartedAsync(ct);

        var gate = _gate;
        if (gate is null) return await CallCoreAsync(toolName, argsJson, ct);

        await gate.WaitAsync(ct);
        try
        {
            return await CallCoreAsync(toolName, argsJson, ct);
        }
        finally
        {
            try { gate.Release(); } catch (ObjectDisposedException) { } // disposed while a call was queued
        }
    }

    private async Task<string> CallCoreAsync(string toolName, string argsJson, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var payload = BuildCallPayload(id, toolName, argsJson);
        var sent = new System.Runtime.CompilerServices.StrongBox<bool>(false);
        string respLine;
        try
        {
            respLine = await SendRequestAsync(id, payload, ct, sent);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (sent.Value) await TrySendCancelledAsync(id);
            throw;
        }

        using var doc = JsonDocument.Parse(respLine, MessageParseOptions);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out var err))
        {
            var msg = err.TryGetProperty("message", out var m) ? m.GetString() ?? "MCP error" : "MCP error";
            throw new ToolFailureException("ToolError", _masker.Apply(msg));
        }

        if (root.TryGetProperty("result", out var res))
        {
            var failed = res.TryGetProperty("isError", out var isErr) && isErr.ValueKind == JsonValueKind.True;
            if (failed && _options.StructuredReplies && McpReply.IsEnvelopeError(res, out var envelope))
            {
                // A tool's own {exit, output} report is data even when marked isError.
                return McpReply.TextAsJson(envelope, _masker);
            }

            if (failed && _throwOnIsError)
            {
                throw new ToolFailureException("ToolError", _masker.Apply(ExtractMcpText(res)));
            }

            if (_options.StructuredReplies && !failed)
            {
                return McpReply.Structured(res, _masker, _options.ParseJsonText);
            }

            if (_options.UnwrapSingleText && McpReply.TrySingleText(res, out var single))
            {
                return McpReply.TextAsJson(single, _masker);
            }

            return _masker.Any ? _masker.MaskJson(res) : res.GetRawText();
        }

        return "{}";
    }

    private async Task TrySendCancelledAsync(int requestId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await SendNotificationAsync(
                $"{{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{{\"requestId\":{requestId},\"reason\":\"Client cancelled the request or it timed out.\"}}}}",
                cts.Token);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException
            or OperationCanceledException)
        { } // best effort: the server may be gone
    }

    private async Task<string> SendRequestAsync(int id, string payload, CancellationToken ct,
        System.Runtime.CompilerServices.StrongBox<bool>? sent = null)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var reg = ct.Register(static s =>
        {
            var (self, reqId) = ((McpStdioConnector, int))s!;
            if (self._pending.TryRemove(reqId, out var removed))
            {
                removed.TrySetCanceled();
            }
        }, (this, id));

        try
        {
            var stdin = _stdin ?? throw new ObjectDisposedException(nameof(McpStdioConnector));
            await _writeLock.WaitAsync(ct);
            try
            {
                await stdin.WriteLineAsync(payload.AsMemory(), ct);
                await stdin.FlushAsync(ct);
                if (sent is not null) sent.Value = true;
            }
            finally
            {
                _writeLock.Release();
            }

            return await tcs.Task;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task SendNotificationAsync(string payload, CancellationToken ct)
    {
        var stdin = _stdin ?? throw new ObjectDisposedException(nameof(McpStdioConnector));
        await _writeLock.WaitAsync(ct);
        try
        {
            await stdin.WriteLineAsync(payload.AsMemory(), ct);
            await stdin.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadStdoutLoopAsync(Process owner, StreamReader stdout)
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                var line = await stdout.ReadLineAsync(_disposeCts.Token);
                if (line is null)
                    break;

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(line, MessageParseOptions);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("method", out var methodProp)
                        && methodProp.ValueKind == JsonValueKind.String)
                    {
                        var method = methodProp.GetString();
                        if (root.TryGetProperty("id", out var reqIdProp) &&
                            reqIdProp.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                        {
                            var rawId = reqIdProp.GetRawText();
                            var replyPayload = method == "ping"
                                ? $"{{\"jsonrpc\":\"2.0\",\"id\":{rawId},\"result\":{{}}}}"
                                : $"{{\"jsonrpc\":\"2.0\",\"id\":{rawId},\"error\":{{\"code\":-32601,\"message\":\"Method not supported\"}}}}";
                            _ = SendServerReplyAsync(replyPayload);
                        }

                        continue;
                    }

                    if (root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number)
                    {
                        var id = idProp.GetInt32();
                        if (_pending.TryRemove(id, out var tcs))
                        {
                            tcs.TrySetResult(line);
                        }
                    }
                }
                catch (JsonException ex)
                {
                    // A reply we cannot parse must fail its request at once instead of hanging until the
                    // timeout. Lines without a readable top-level id are stray diagnostics: ignore them.
                    if (TryReadTopLevelId(line, out var badId) && _pending.TryRemove(badId, out var badTcs))
                    {
                        badTcs.TrySetException(new ToolFailureException("BadResponse",
                            $"MCP server '{Namespace}' sent a reply to request {badId} that could not be parsed: {ex.Message}"));
                    }
                }
            }
        }
        catch (OperationCanceledException) { } // normal shutdown
        catch (Exception ex)
        {
            if (ReferenceEquals(_proc, owner))
                FailAllPending(
                    new ToolFailureException(
                        "ConnectorUnavailable", $"MCP stdio reader failed for '{Namespace}': {ex.Message}"));
            return;
        }

        if (ReferenceEquals(_proc, owner))
            FailAllPending(
                new ToolFailureException(
                    "ConnectorUnavailable", $"MCP stdio server '{Namespace}' closed stdout unexpectedly."));
    }

    private async Task SendServerReplyAsync(string payload)
    {
        try
        {
            await SendNotificationAsync(payload, _disposeCts.Token);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException
            or OperationCanceledException)
        { } // shutdown or pipe write errors on server replies
    }

    private async Task DrainStderrLoopAsync(StreamReader stderr)
    {
        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                var line = await stderr.ReadLineAsync(_disposeCts.Token);
                if (line is null)
                    break;

                lock (_stderrLock)
                {
                    if (_stderrTail.Count >= MaxStderrTailLines)
                        _stderrTail.Dequeue();
                    _stderrTail.Enqueue(line);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException
            or OperationCanceledException)
        { } // shutdown read errors
    }

    /// <summary>
    /// Finds the numeric "id" of the root object by scanning tokens, so a reply that is too deep or broken
    /// further on can still be matched to its request. Returns false for anything that is not such an object.
    /// </summary>
    internal static bool TryReadTopLevelId(string line, out int id)
    {
        id = 0;
        var trimmed = line.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] != '{')
            return false;

        var bytes = System.Text.Encoding.UTF8.GetBytes(line);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = int.MaxValue / 2 });
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 &&
                    reader.ValueTextEquals("id"u8))
                {
                    return reader.Read() && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out id);
                }
            }
        }
        catch (JsonException)
        {
            // The id did not appear before the point where the text breaks.
        }

        return false;
    }

    private void FailAllPending(Exception ex)
    {
        foreach (var (id, _) in _pending)
        {
            if (_pending.TryRemove(id, out var tcs))
            {
                tcs.TrySetException(ex);
            }
        }
    }

    private async Task InitializeAndFetchToolsAsync(CancellationToken ct)
    {
        var initId = Interlocked.Increment(ref _nextId);
        var initReq =
            $"{{\"jsonrpc\":\"2.0\",\"id\":{initId},\"method\":\"initialize\",\"params\":{{\"protocolVersion\":\"{OfferedProtocolVersion}\",\"capabilities\":{{}},\"clientInfo\":{{\"name\":\"OmlCodeMode\",\"version\":\"0.2.0\"}}}}}}";
        var initResp = await SendRequestAsync(initId, initReq, ct);
        NegotiatedProtocolVersion = ReadNegotiatedVersion(initResp);

        await SendNotificationAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", ct);

        var list = new List<ToolDescriptor>();
        var infos = new List<McpToolInfo>();
        string? cursor = null;

        for (var page = 0; page < MaxListPages; page++)
        {
            var listId = Interlocked.Increment(ref _nextId);
            var listReq = cursor is null
                ? $"{{\"jsonrpc\":\"2.0\",\"id\":{listId},\"method\":\"tools/list\"}}"
                : BuildPagedListPayload(listId, cursor);
            var listResp = await SendRequestAsync(listId, listReq, ct);

            using var doc = JsonDocument.Parse(listResp, MessageParseOptions);
            if (!doc.RootElement.TryGetProperty("result", out var res))
                break;

            if (res.TryGetProperty("tools", out var toolsArr) && toolsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in toolsArr.EnumerateArray())
                {
                    var name = t.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                    if (name.Length == 0) continue;
                    var desc = t.TryGetProperty("description", out var dp) ? dp.GetString() ?? "" : "";
                    var inSchema =
                        t.TryGetProperty("inputSchema", out var ins) && ins.ValueKind == JsonValueKind.Object
                        ? ins.GetRawText() : null;
                    list.Add(
                        new ToolDescriptor(Namespace, name, desc, $"{Namespace}.{name}(...)", "ask", null, inSchema));
                    infos.Add(new McpToolInfo(
                        name,
                        desc,
                        inSchema,
                        t.TryGetProperty("outputSchema", out var outs) && outs.ValueKind == JsonValueKind.Object
                            ? outs.GetRawText() : null));
                }
            }

            if (res.TryGetProperty("nextCursor", out var nextProp) &&
                nextProp.ValueKind == JsonValueKind.String &&
                !string.IsNullOrEmpty(nextProp.GetString()))
            {
                cursor = nextProp.GetString();
            }
            else
            {
                break;
            }
        }

        _tools = list.ToArray();
        _toolInfos = infos.ToArray();
    }

    private string ReadNegotiatedVersion(string initResponse)
    {
        using var doc = JsonDocument.Parse(initResponse, MessageParseOptions);
        string? version = null;
        if (doc.RootElement.TryGetProperty("error", out var err))
        {
            var msg = err.TryGetProperty("message", out var m) ? m.GetString() : null;
            throw new ToolFailureException("ConnectorUnavailable",
                $"MCP server '{Namespace}' rejected initialize: {msg ?? "unknown error"}");
        }

        if (doc.RootElement.TryGetProperty("result", out var res) &&
            res.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String)
        {
            version = pv.GetString();
        }

        if (version is null || Array.IndexOf(SupportedProtocolVersions, version) < 0)
        {
            throw new ToolFailureException("ConnectorUnavailable",
                $"MCP server '{Namespace}' chose protocol version '{version ?? "(none)"}', which this client does not support " +
                $"(supported: {string.Join(", ", SupportedProtocolVersions)}).");
        }

        return version;
    }

    private static string BuildPagedListPayload(int id, string cursor)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteNumber("id", id);
            w.WriteString("method", "tools/list");
            w.WriteStartObject("params");
            w.WriteString("cursor", cursor);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildCallPayload(int id, string toolName, string argsJson)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { MaxDepth = 2 * MaxMessageDepth }))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteNumber("id", id);
            w.WriteString("method", "tools/call");
            w.WriteStartObject("params");
            w.WriteString("name", toolName);
            w.WritePropertyName("arguments");
            using var argDoc =
                string.IsNullOrWhiteSpace(argsJson) ? JsonDocument.Parse("{}")
                : JsonDocument.Parse(argsJson, MessageParseOptions);
            argDoc.RootElement.WriteTo(w);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string ExtractMcpText(JsonElement res)
    {
        if (res.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in content.EnumerateArray())
            {
                if (c.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    return t.GetString()!;
                }
            }
        }

        return res.GetRawText();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        FailAllPending(new ObjectDisposedException(nameof(McpStdioConnector)));
        StopProcess();
        _disposeCts.Cancel();
        _writeLock.Dispose();
        _startLock.Dispose();
        _gate?.Dispose();
        _disposeCts.Dispose();
    }

    /// <summary>Closes stdin, gives the server the grace period to exit, then kills the process tree.</summary>
    private void StopProcess()
    {
        var proc = _proc;
        var stdin = _stdin;
        _proc = null;
        _stdin = null;
        if (proc is null) return;

        try { stdin?.Close(); } catch { /* ignore */ }
        try
        {
            if (!proc.WaitForExit(_shutdownGrace))
                proc.Kill(entireProcessTree: true);
        }
        catch { /* ignore */ }
        try { proc.Dispose(); } catch { /* ignore */ }
    }
}

/// <summary>A tool from tools/list with its raw JSON schemas (null when the server gave none).</summary>
public sealed record McpToolInfo(string Name, string Description, string? InputSchemaJson, string? OutputSchemaJson);
