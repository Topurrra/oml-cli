using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCodeMode.Connectors;
using OmlCodeMode.Models;

namespace OmlCli.CodeHost;

// An "mcp-stdio" connector (oml's own `oml mcp`, kanzo, any stdio MCP server) as the Python runtime runs one
// (connectors/mcp_stdio.py): the server starts on the first call with the host's base variables plus the config's env
// (${NAME} read here, never written), several calls are in flight at once up to max_concurrency, and a result is
// unwrapped the same way (structured content, one JSON text parsed, an oml envelope {exit, output} kept as data even
// when marked isError). OmlCodeMode 0add4d1's McpStdioConnector multiplexes and drains stderr too, but passes the whole
// host environment to the server, leaves the server's own requests (ping) unanswered, returns the raw MCP result and
// starts the server when it is built, so oml keeps this one (Host.cs says more).
//
// A call never throws for a tool failure: the failure comes back as {"\u0000omlToolError": {type, message, hint}}, a
// value the runtime records and replays like any other, and the gateway turns it into the ToolError the program sees.
// The runtime gives each call of a batch its own outcome now, but it records only the calls that succeed: a failure it
// saw itself would be made again when an approved execution resumes.
internal sealed class McpConnector : IConnector, IDisposable
{
    public const string ErrorKey = "\u0000omlToolError";
    public const string Redacted = "[redacted]";

    static readonly string[] BaseEnv = ["PATH", "HOME", "USER", "LOGNAME", "SHELL", "LANG", "LC_ALL", "LC_CTYPE", "TZ", "TERM", "TMPDIR",
        "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME", "XDG_RUNTIME_DIR",
        "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "PROGRAMDATA", "ALLUSERSPROFILE", "PUBLIC",
        "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMW6432", "COMMONPROGRAMFILES", "COMMONPROGRAMFILES(X86)", "COMMONPROGRAMW6432",
        "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR", "COMSPEC", "PATHEXT", "TEMP", "TMP", "USERNAME",
        "OS", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS"];
    static readonly Regex SecretName = new("TOKEN|SECRET|PASSWORD|PASSWD|CREDENTIAL|AUTH|COOKIE|BEARER|API[_-]?KEY|PRIVATE[_-]?KEY|ACCESS[_-]?KEY", RegexOptions.IgnoreCase);
    static readonly Regex Reference = new(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}");

    readonly JsonObject _spec;
    readonly double _startupS;
    readonly SemaphoreSlim _gate;
    readonly SemaphoreSlim _startLock = new(1, 1);
    readonly object _writeLock = new();
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _waiting = new();
    readonly StringBuilder _stderr = new();
    Process? _process;
    Task? _started;
    string? _startError;
    long _nextId;
    List<string> _secrets = [];
    public List<JsonObject> Tools { get; private set; } = [];
    public string Namespace { get; }

    public McpConnector(string name, JsonObject spec, double startupS)
    {
        Namespace = name;
        _spec = spec;
        _startupS = spec["startup_timeout_s"] is JsonValue s && s.TryGetValue<double>(out var t) ? t : startupS;
        var max = spec["max_concurrency"] is JsonValue m && m.TryGetValue<int>(out var n) && n > 0 ? n : 8;
        _gate = new SemaphoreSlim(max, max);
    }

    public IReadOnlyList<string> Secrets => _secrets;

    public IReadOnlyList<ToolDescriptor> ListTools() =>
        Tools.Select(t => new ToolDescriptor(Namespace, PyJson.Str(t["name"]) ?? "", PyJson.Str(t["description"]) ?? "", Namespace + "." + PyJson.Str(t["name"]) + "(...)", "ask")).ToList();

    // Starts the server (once) and lists its tools. Returns null, or why the server is not available.
    public async Task<string?> EnsureStartedAsync(CancellationToken ct = default)
    {
        await _startLock.WaitAsync(ct);
        try { _started ??= StartAsync(); }
        finally { _startLock.Release(); }
        try { await _started.WaitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { _startError ??= e.Message; }
        return _startError;
    }

    async Task StartAsync()
    {
        var command = _spec["command"] as JsonArray;
        if (command is null || command.Count == 0 || command.Any(c => !PyJson.IsString(c, out _)))
            throw new InvalidOperationException($"connectors.{Namespace}.command must be a non-empty list of strings");
        var parts = command.Select(c => Expand(c!.GetValue<string>(), $"connectors.{Namespace}.command")).ToList();
        var start = new ProcessStartInfo(Which(parts[0]))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var p in parts.Skip(1)) start.ArgumentList.Add(p);
        if (PyJson.Str(_spec["cwd"]) is { Length: > 0 } cwd) start.WorkingDirectory = cwd;
        start.Environment.Clear();
        var inherit = _spec["inherit_env"];
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            var key = (string)e.Key;
            var upper = key.ToUpperInvariant();
            var wanted = inherit is JsonValue all && all.TryGetValue<bool>(out var everything) && everything
                || inherit is JsonArray list && list.Any(x => PyJson.Str(x) is { } g && !g.StartsWith('!') && PyPolicy.Glob(upper, g.ToUpperInvariant()));
            var leftOut = inherit is JsonArray l2 && l2.Any(x => PyJson.Str(x) is { } g && g.StartsWith('!') && PyPolicy.Glob(upper, g[1..].ToUpperInvariant()));
            if (leftOut) continue;
            if (BaseEnv.Contains(upper)) start.Environment[key] = (string?)e.Value;
            else if (wanted)
            {
                start.Environment[key] = (string?)e.Value;
                if (SecretName.IsMatch(key) && e.Value is string v) _secrets.Add(v);
            }
        }
        var listed = (_spec["secrets"] as JsonArray)?.Select(PyJson.Str).OfType<string>().ToHashSet() ?? [];
        if (_spec["env"] is JsonObject env)
            foreach (var (key, raw) in env)
            {
                var text = PyJson.Str(raw) ?? raw?.ToJsonString() ?? "";
                var value = Expand(text, $"connectors.{Namespace}.env.{key}");
                start.Environment[key] = value;
                var refs = Reference.Matches(text).Select(m => m.Groups[1].Value).ToList();
                if (listed.Contains(key) || (refs.Count > 0 && (SecretName.IsMatch(key) || refs.Any(r => SecretName.IsMatch(r)))))
                {
                    _secrets.Add(value);
                    _secrets.AddRange(value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(p => p.Length >= 12));
                }
            }
        _secrets = _secrets.Where(s => s.Length >= 6).Distinct().ToList();
        try { _process = Process.Start(start) ?? throw new InvalidOperationException("the server did not start"); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException($"could not start the {Namespace} server ({string.Join(" ", parts)}): {e.Message}");
        }
        var process = _process;
        _ = Task.Run(() =>
        {
            var buffer = new char[4096];
            int read;
            try
            {
                while ((read = process.StandardError.Read(buffer, 0, buffer.Length)) > 0)
                    lock (_stderr) { _stderr.Append(buffer, 0, read); if (_stderr.Length > 16000) _stderr.Remove(0, _stderr.Length - 8000); }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        });
        var reader = new Thread(() => ReadLoop(process)) { IsBackground = true, Name = "mcp " + Namespace };
        reader.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, _startupS)));
        try
        {
            await RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "oml-code", ["version"] = typeof(McpConnector).Assembly.GetName().Version?.ToString(3) },
            }, timeout.Token);
            Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
            var tools = new List<JsonObject>();
            string? cursor = null;
            do
            {
                var p = new JsonObject();
                if (cursor is not null) p["cursor"] = cursor;
                var listed2 = await RequestAsync("tools/list", p, timeout.Token);
                foreach (var t in listed2["tools"] as JsonArray ?? []) if (t is JsonObject o) tools.Add(o);
                cursor = PyJson.Str(listed2["nextCursor"]);
            } while (cursor is not null);
            Tools = tools;
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException($"the {Namespace} server did not answer within {_startupS:0.#}s{StderrNote()}");
        }
    }

    string StderrNote()
    {
        lock (_stderr) return _stderr.Length == 0 ? "" : "; its stderr: " + _stderr.ToString().Trim();
    }

    static string Expand(string value, string where) => Reference.Replace(value, m =>
        Environment.GetEnvironmentVariable(m.Groups[1].Value) is { } v ? v
            : throw new InvalidOperationException($"{where} refers to ${{{m.Groups[1].Value}}}, which is not set"));

    // shutil.which: PATH and PATHEXT, so a .cmd shim on PATH starts as Python starts it.
    static string Which(string exe)
    {
        if (Path.IsPathRooted(exe) || exe.Contains('/') || exe.Contains('\\')) return exe;
        var exts = OperatingSystem.IsWindows() ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries) : [""];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (OperatingSystem.IsWindows() && Path.HasExtension(exe) && File.Exists(Path.Combine(dir, exe))) return Path.Combine(dir, exe);
            foreach (var ext in exts)
                if (File.Exists(Path.Combine(dir, exe + ext))) return Path.Combine(dir, exe + ext);
        }
        return exe;
    }

    void ReadLoop(Process process)
    {
        try
        {
            while (process.StandardOutput.ReadLine() is { } line)
            {
                if (line.Trim().Length == 0) continue;
                JsonObject? message;
                try { message = JsonNode.Parse(line, null, PyJson.Deep) as JsonObject; }
                catch (JsonException) { continue; }
                if (message is null) continue;
                var hasMethod = message["method"] is not null;
                if (!hasMethod && PyJson.IsInteger(message["id"], out var id) && _waiting.TryRemove(id, out var waiter)) { waiter.TrySetResult(message); continue; }
                if (hasMethod && message["id"] is { } requestId)
                {
                    // A request of the server's own (ping, roots/list): ping is answered, the rest are not supported.
                    var method = PyJson.Str(message["method"]);
                    Send(method == "ping"
                        ? new JsonObject { ["jsonrpc"] = "2.0", ["id"] = requestId.DeepClone(), ["result"] = new JsonObject() }
                        : new JsonObject { ["jsonrpc"] = "2.0", ["id"] = requestId.DeepClone(), ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" } });
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        var gone = new IOException($"the {Namespace} server closed its output{StderrNote()}");
        foreach (var key in _waiting.Keys) if (_waiting.TryRemove(key, out var w)) w.TrySetException(gone);
    }

    void Send(JsonObject message)
    {
        var line = PyJson.Dumps(message, compact: true);
        lock (_writeLock)
        {
            _process!.StandardInput.Write(line);
            _process.StandardInput.Write('\n');
            _process.StandardInput.Flush();
        }
    }

    async Task<JsonObject> RequestAsync(string method, JsonObject parameters, CancellationToken ct, Action<long>? sent = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var waiter = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = waiter;
        try
        {
            Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
            sent?.Invoke(id);
            var answer = await waiter.Task.WaitAsync(ct);
            if (answer["error"] is JsonObject error)
                throw new McpError(PyJson.Str(error["message"]) ?? "the server answered with an error");
            return answer["result"] as JsonObject ?? new JsonObject();
        }
        finally { _waiting.TryRemove(id, out _); }
    }

    sealed class McpError(string message) : Exception(message);

    // One call's own limit in seconds, by tool name (limits.call_timeouts, the connector's call_timeout_s,
    // limits.call_timeout_s), never past the program's own deadline.
    public Func<string, double> TimeoutFor { get; set; } = _ => 300;

    public async Task<string> CallAsync(string toolName, string argsJson, CancellationToken ct = default)
    {
        var tool = toolName.Split('!')[0]; // the decision the gateway encoded for the runtime's engine (Gateway.Classify)
        var original = Tools.Select(t => PyJson.Str(t["name"])).FirstOrDefault(n => n is not null && Sanitize(n) == tool) ?? tool;
        if (await EnsureStartedAsync(ct) is { } why) return Failure("ConnectorUnavailable", $"the {Namespace} server is not available: {why}", "Check the connector's command in the config, or run: oml code doctor.");
        var timeout = TimeoutFor(tool);
        await _gate.WaitAsync(ct);
        var watch = Stopwatch.StartNew();
        long sentId = 0;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(Math.Max(0.1, timeout)));
            JsonObject result;
            try
            {
                result = await RequestAsync("tools/call", new JsonObject { ["name"] = original, ["arguments"] = PyJson.Parse(argsJson) ?? new JsonObject() }, limit.Token, id => sentId = id);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled", ["params"] = new JsonObject { ["requestId"] = sentId, ["reason"] = "timeout" } }); }
                catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { }
                return Failure("ToolTimeout", $"{Namespace}.{tool} did not answer within {timeout:0.###}s; it may still be running",
                    $"Give this tool more time: \"call_timeouts\": {{\"{Namespace}.{tool}\": {Math.Max(60, (int)(timeout * 4))}}} under limits, or call_timeout_s on the {Namespace} connector. Check the target before you retry: the call may have completed.");
            }
            catch (McpError e) { return Failure("ToolError", Redact(e.Message)); }
            catch (IOException e) { return Failure("ToolCrashed", Redact(e.Message)); }
            return Unwrap(result);
        }
        finally { _gate.Release(); }
    }

    public static string Sanitize(string name) => Regex.Replace(name, "[^A-Za-z0-9_]", "_");

    // mcp_common.unwrap_result with oml's patch: an isError result whose one text is an oml envelope stays data.
    string Unwrap(JsonObject result)
    {
        var content = result["content"] as JsonArray ?? [];
        var texts = content.OfType<JsonObject>().Where(b => PyJson.Str(b["type"]) == "text").Select(b => PyJson.Str(b["text"]) ?? "").ToList();
        if (result["isError"] is JsonValue flag && flag.TryGetValue<bool>(out var isError) && isError)
        {
            if (texts.Count == 1 && TryJson(texts[0], out var envelope) && envelope is JsonObject e && e.ContainsKey("exit") && e.ContainsKey("output"))
                return Value(e);
            return Failure("ToolError", Redact(texts.Count > 0 ? string.Join("\n", texts) : "the tool reported an error"));
        }
        if (result["structuredContent"] is { } structured) return Value(structured);
        var others = content.OfType<JsonObject>().Where(b => PyJson.Str(b["type"]) != "text").Select(b => (JsonNode?)new JsonObject
        {
            ["type"] = b["type"]?.DeepClone(), ["mimeType"] = b["mimeType"]?.DeepClone(), ["chars"] = (PyJson.Str(b["data"]) ?? b["data"]?.ToJsonString() ?? "").Length,
        }).ToArray();
        if (others.Length > 0) return Value(new JsonObject { ["text"] = new JsonArray(texts.Select(t => (JsonNode?)t).ToArray()), ["other"] = new JsonArray(others) });
        if (texts.Count == 1) return TryJson(texts[0], out var parsed) ? Value(parsed) : Value(JsonValue.Create(texts[0]));
        return texts.Count == 0 ? "null" : Value(new JsonArray(texts.Select(t => (JsonNode?)t).ToArray()));
    }

    static bool TryJson(string text, out JsonNode? value)
    {
        try { value = PyJson.Parse(text); return true; }
        catch (JsonException) { value = null; return false; }
    }

    string Value(JsonNode? value) => PyJson.Dumps(RedactNode(value?.DeepClone()), compact: true);

    string Failure(string type, string message, string? hint = null)
    {
        var error = new JsonObject { ["type"] = type, ["message"] = Redact(message) };
        if (hint is not null) error["hint"] = hint;
        return PyJson.Dumps(new JsonObject { [ErrorKey] = error }, compact: true);
    }

    public string Redact(string text)
    {
        foreach (var s in _secrets) if (text.Contains(s, StringComparison.Ordinal)) text = text.Replace(s, Redacted, StringComparison.Ordinal);
        return text;
    }

    JsonNode? RedactNode(JsonNode? node)
    {
        if (_secrets.Count == 0) return node;
        switch (node)
        {
            case JsonObject o:
                var copy = new JsonObject();
                foreach (var (k, v) in o.ToList()) { o.Remove(k); copy[Redact(k)] = RedactNode(v); }
                return copy;
            case JsonArray a:
                var items = a.ToList();
                a.Clear();
                foreach (var item in items) a.Add(RedactNode(item));
                return a;
            case JsonValue v when PyJson.IsString(v, out var s):
                var r = Redact(s);
                return ReferenceEquals(r, s) || r == s ? v : JsonValue.Create(r);
            default:
                return node;
        }
    }

    public void Dispose()
    {
        try { _process?.StandardInput.Close(); } catch (Exception e) when (e is IOException or InvalidOperationException) { }
        try { if (_process is { HasExited: false }) { if (!_process.WaitForExit(1500)) _process.Kill(true); } }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        _process?.Dispose();
    }
}
