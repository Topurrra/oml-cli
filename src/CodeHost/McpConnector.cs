using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCodeMode.Connectors;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;

namespace OmlCli.CodeHost;

internal sealed record CatalogEntry(
    string Path,
    string Connector,
    string Name,
    string Original,
    string OriginalPath,
    string Description,
    JsonNode? InputSchema,
    JsonNode? OutputSchema)
{
    // Policy and dispatch must agree on the same tool, regardless of tools/list order.
    internal static Dictionary<string, CatalogEntry> Index(string connector, IEnumerable<JsonObject> tools)
    {
        var entries = new Dictionary<string, CatalogEntry>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in tools)
        {
            var original = PyJson.Str(t["name"]) ?? "";
            var name = Regex.Replace(original, "[^A-Za-z0-9_]", "_");
            if (ambiguous.Contains(name)) continue;
            if (entries.Remove(name))
            {
                ambiguous.Add(name);
                continue;
            }
            entries.Add(name, new CatalogEntry(connector + "." + name, connector, name, original,
                connector + "." + original, PyJson.Str(t["description"]) ?? "", t["inputSchema"], t["outputSchema"]));
        }
        return entries;
    }
}

// An "mcp-stdio" connector (oml's own `oml mcp`, kanzo, any stdio MCP server) as the Python runtime runs one
// (connectors/mcp_stdio.py): the server starts on the first call with the host's base variables plus the config's env
// (${NAME} read here, never written), several calls are in flight at once up to max_concurrency, and a result is
// unwrapped the same way (structured content, one JSON text parsed, an oml envelope {exit, output} kept as data even
// when marked isError). Replies nested deeper than 64 levels (JsonDocument's default) are parsed with PyJson.Deep, so
// a deep reply does not hang the call until its time limit; inherit_env takes glob patterns and "!" exclusions; the
// secrets of env and inherited variables are masked as "[redacted]" in results and failures; ${NAME} expansion gives a
// clear "not set" error; a failure carries the server's stderr; startup_timeout_s and max_concurrency apply; and the
// tool-name mapping (normalized names, "!" decision suffix) is the Python host's. OmlCodeMode has no MCP client of its own.
//
// A tool failure is a ToolFailureException (type, message, hint): the runtime records it as call_failed and replays the
// same failure on a resumed pass, never calling again. The call's time limit is the runtime's (Host.RunOptions); when
// it cancels a call this side tells the server (notifications/cancelled), as Python does.
internal sealed class McpConnector : IConnector, IDisposable
{
    public const string Redacted = "[redacted]";

    static readonly string[] BaseEnv =
        ["PATH", "HOME", "USER", "LOGNAME", "SHELL", "LANG", "LC_ALL", "LC_CTYPE", "TZ", "TERM", "TMPDIR",
        "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME", "XDG_RUNTIME_DIR",
        "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "PROGRAMDATA", "ALLUSERSPROFILE", "PUBLIC",
        "PROGRAMFILES",
            "PROGRAMFILES(X86)",
            "PROGRAMW6432",
            "COMMONPROGRAMFILES",
            "COMMONPROGRAMFILES(X86)",
            "COMMONPROGRAMW6432",
        "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR", "COMSPEC", "PATHEXT", "TEMP", "TMP", "USERNAME",
        "OS", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS"];
    static readonly Regex SecretName =
        new(
            "TOKEN|SECRET|PASSWORD|PASSWD|CREDENTIAL|AUTH|COOKIE|BEARER|API[_-]?KEY|PRIVATE[_-]?KEY|ACCESS[_-]?KEY",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Reference = new(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}");

    readonly JsonObject spec;
    readonly double startupS;
    readonly SemaphoreSlim gate;
    readonly SemaphoreSlim startLock = new(1, 1);
    readonly object writeLock = new();
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> waiting = new();
    readonly StringBuilder stderr = new();
    Process? serverProcess;
    Task? started;
    string? startError;
    long nextId;
    List<string> secrets = [];
    public IReadOnlyDictionary<string, CatalogEntry> Entries { get; private set; } = new Dictionary<string, CatalogEntry>();
    public List<JsonObject> Tools { get; private set; } = [];
    public string Namespace { get; }

    public McpConnector(string name, JsonObject spec, double startupS)
    {
        Namespace = name;
        this.spec = spec;
        this.startupS = spec["startup_timeout_s"] is JsonValue s && s.TryGetValue<double>(out var t) ? t : startupS;
        var max = spec["max_concurrency"] is JsonValue m && m.TryGetValue<int>(out var n) && n > 0 ? n : 8;
        MaxConcurrency = max;
        gate = new SemaphoreSlim(max, max);
    }

    public int MaxConcurrency { get; }

    public IReadOnlyList<string> Secrets => secrets;

    public IReadOnlyList<ToolDescriptor> ListTools() =>
        Tools.Select(
            t =>
                new ToolDescriptor(
                    Namespace,
                    PyJson.Str(t["name"]) ?? "",
                    PyJson.Str(t["description"]) ?? "",
                    Namespace + "." + PyJson.Str(t["name"]) + "(...)",
                    "ask")).ToList();

    // Starts the server (once) and lists its tools. Returns null, or why the server is not available.
    public async Task<string?> EnsureStartedAsync(CancellationToken ct = default)
    {
        await startLock.WaitAsync(ct);
        try { started ??= StartAsync(); }
        finally { startLock.Release(); }
        try { await started.WaitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // whatever stopped the start is the reason the server is unavailable
        catch (Exception e) { startError ??= e.Message; }
        return startError;
    }

    List<string> CommandParts()
    {
        var command = spec["command"] as JsonArray;
        if (command is null || command.Count == 0 || command.Any(c => !PyJson.IsString(c, out _)))
            throw new InvalidOperationException($"connectors.{Namespace}.command must be a non-empty list of strings");
        return command.Select(c => Expand(c!.GetValue<string>(), $"connectors.{Namespace}.command")).ToList();
    }

    // The server's process: the command, its folder and an environment of the base names, the inherited ones the config
    // names and the config's own env. Values that look like secrets are kept for Redact.
    ProcessStartInfo StartInfo(List<string> parts)
    {
        var start = new ProcessStartInfo(Which(parts[0]))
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
        foreach (var p in parts.Skip(1)) start.ArgumentList.Add(p);
        if (PyJson.Str(spec["cwd"]) is { Length: > 0 } cwd) start.WorkingDirectory = cwd;
        start.Environment.Clear();
        var inherit = spec["inherit_env"];
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            var key = (string)e.Key;
            var upper = key.ToUpperInvariant();
            var wanted = inherit is JsonValue all && all.TryGetValue<bool>(out var everything) && everything
                || inherit is JsonArray list
                    && list.Any(
                        x =>
                            PyJson.Str(x) is { } g && !g.StartsWith('!')
                            && OmlPolicy.Glob(upper, g.ToUpperInvariant()));
            var leftOut =
                inherit is JsonArray l2
                && l2.Any(
                    x =>
                        PyJson.Str(x) is { } g && g.StartsWith('!')
                        && OmlPolicy.Glob(upper, g[1..].ToUpperInvariant()));
            if (leftOut) continue;
            if (BaseEnv.Contains(upper)) start.Environment[key] = (string?)e.Value;
            else if (wanted)
            {
                start.Environment[key] = (string?)e.Value;
                if (SecretName.IsMatch(key) && e.Value is string v) secrets.Add(v);
            }
        }
        var listed = (spec["secrets"] as JsonArray)?.Select(PyJson.Str).OfType<string>().ToHashSet() ?? [];
        if (spec["env"] is JsonObject env)
            foreach (var (key, raw) in env)
            {
                var text = PyJson.Str(raw) ?? raw?.ToJsonString() ?? "";
                var value = Expand(text, $"connectors.{Namespace}.env.{key}");
                start.Environment[key] = value;
                var refs = Reference.Matches(text).Select(m => m.Groups[1].Value).ToList();
                if (listed.Contains(key)
                    || (refs.Count > 0 && (SecretName.IsMatch(key) || refs.Any(r => SecretName.IsMatch(r)))))
                {
                    secrets.Add(value);
                    secrets.AddRange(
                        value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(p => p.Length >= 12));
                }
            }
        secrets = secrets
            .Where(s => s.Length >= 6 && !OmlCodeMode.Security.GatewaySecretFirewall.IsPlaceholderValue(s))
            .Distinct().ToList();
        return start;
    }

    async Task StartAsync()
    {
        var parts = CommandParts();
        var start = StartInfo(parts);
        try { serverProcess = Process.Start(start) ?? throw new InvalidOperationException("the server did not start"); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"could not start the {Namespace} server ({string.Join(" ", parts)}): {e.Message}");
        }
        var process = serverProcess;
        _ = Task.Run(() =>
        {
            var buffer = new char[4096];
            int read;
            try
            {
                while ((read = process.StandardError.Read(buffer, 0, buffer.Length)) > 0)
                    lock (stderr)
                    {
                        stderr.Append(buffer, 0, read);
                        if (stderr.Length > 16000) stderr.Remove(0, stderr.Length - 8000);
                    }
            }
            // the stderr only feeds a failure note
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        });
        var reader = new Thread(() => ReadLoop(process)) { IsBackground = true, Name = "mcp " + Namespace };
        reader.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, startupS)));
        try
        {
            await RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject
                {
                    ["name"] = "oml-code",
                    ["version"] = typeof(McpConnector).Assembly.GetName().Version?.ToString(3)
                },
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
            Entries = CatalogEntry.Index(Namespace, tools);
            Tools = tools;
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException(
                FormattableString.Invariant(
                    $"the {Namespace} server did not answer within {startupS:0.#}s{StderrNote()}"));
        }
    }

    string StderrNote()
    {
        lock (stderr) return stderr.Length == 0 ? "" : "; its stderr: " + stderr.ToString().Trim();
    }

    static string Expand(string value, string where) => Reference.Replace(value, m =>
        Environment.GetEnvironmentVariable(m.Groups[1].Value) is { } v ? v
            : throw new InvalidOperationException($"{where} refers to ${{{m.Groups[1].Value}}}, which is not set"));

    // shutil.which: PATH and PATHEXT, so a .cmd shim on PATH starts as Python starts it.
    static string Which(string exe)
    {
        if (Path.IsPathRooted(exe) || exe.Contains('/') || exe.Contains('\\')) return exe;
        var exts =
            OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries) : [""];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (OperatingSystem.IsWindows() && Path.HasExtension(exe) && File.Exists(Path.Combine(dir, exe)))
                return Path.Combine(dir, exe);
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
                if (!hasMethod && PyJson.IsInteger(message["id"], out var id) && waiting.TryRemove(id, out var waiter))
                {
                    waiter.TrySetResult(message);
                    continue;
                }
                if (hasMethod && message["id"] is { } requestId)
                {
                    // A request of the server's own (ping, roots/list): ping is answered, the rest are not supported.
                    var method = PyJson.Str(message["method"]);
                    Send(method == "ping"
                        ? new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = requestId.DeepClone(),
                            ["result"] = new JsonObject()
                        }
                        : new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = requestId.DeepClone(),
                            ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" }
                        });
                }
            }
        }
        // the server closed its output: the waiters are failed below
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        var gone = new IOException($"the {Namespace} server closed its output{StderrNote()}");
        foreach (var key in waiting.Keys) if (waiting.TryRemove(key, out var w)) w.TrySetException(gone);
    }

    void Send(JsonObject message)
    {
        var line = PyJson.Dumps(message, compact: true);
        lock (writeLock)
        {
            serverProcess!.StandardInput.Write(line);
            serverProcess.StandardInput.Write('\n');
            serverProcess.StandardInput.Flush();
        }
    }

    async Task<JsonObject> RequestAsync(
        string method, JsonObject parameters, CancellationToken ct, Action<long>? sent = null)
    {
        var id = Interlocked.Increment(ref nextId);
        var waiter = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = waiter;
        try
        {
            Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
            sent?.Invoke(id);
            var answer = await waiter.Task.WaitAsync(ct);
            if (answer["error"] is JsonObject error)
                throw new McpError(PyJson.Str(error["message"]) ?? "the server answered with an error");
            return answer["result"] as JsonObject ?? new JsonObject();
        }
        finally { waiting.TryRemove(id, out _); }
    }

    sealed class McpError(string message) : Exception(message);

    public async Task<string> CallAsync(string toolName, string argsJson, CancellationToken ct = default)
    {
        // the decision the gateway encoded for the runtime's engine (Gateway.Classify)
        var tool = toolName.Split('!')[0];
        if (await EnsureStartedAsync(ct) is { } why)
            throw Failure(
                "ConnectorUnavailable",
                $"the {Namespace} server is not available: {why}",
                "Check the connector's command in the config, or run: oml code doctor.");
        if (!Entries.TryGetValue(tool, out var entry))
            throw Failure("UnknownTool", $"Unknown or ambiguous tool '{Namespace}.{tool}'.");
        var original = entry.Original;
        await gate.WaitAsync(ct);
        long sentId = 0;
        try
        {
            JsonObject result;
            try
            {
                result =
                    await RequestAsync(
                        "tools/call",
                        new JsonObject
                        {
                            ["name"] = original,
                            ["arguments"] = PyJson.Parse(argsJson) ?? new JsonObject()
                        },
                        ct,
                        id => sentId = id);
            }
            catch (OperationCanceledException) when (sentId != 0)
            {
                // The runtime's per-call limit (or the program's end): the server may stop the work.
                try
                {
                    Send(
                        new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["method"] = "notifications/cancelled",
                            ["params"] = new JsonObject { ["requestId"] = sentId, ["reason"] = "timeout" }
                        });
                }
                // the server is gone: nobody to tell
                catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { }
                throw;
            }
            catch (McpError e) { throw Failure("ToolError", Redact(e.Message)); }
            catch (IOException e) { throw Failure("ToolCrashed", Redact(e.Message)); }
            return Unwrap(result);
        }
        finally { gate.Release(); }
    }

    // mcp_common.unwrap_result with oml's patch: an isError result whose one text is an oml envelope stays data.
    string Unwrap(JsonObject result)
    {
        var content = result["content"] as JsonArray ?? [];
        var texts =
            content.OfType<JsonObject>().Where(b => PyJson.Str(b["type"]) == "text")
                .Select(b => PyJson.Str(b["text"]) ?? "").ToList();
        if (result["isError"] is JsonValue flag && flag.TryGetValue<bool>(out var isError) && isError)
        {
            if (texts.Count == 1 && TryJson(texts[0], out var envelope) && envelope is JsonObject e
                && e.ContainsKey("exit") && e.ContainsKey("output"))
                return Value(e);
            throw Failure(
                "ToolError", Redact(texts.Count > 0 ? string.Join("\n", texts) : "the tool reported an error"));
        }
        if (result["structuredContent"] is { } structured) return Value(structured);
        var others =
            content.OfType<JsonObject>().Where(b => PyJson.Str(b["type"]) != "text")
                .Select(b => (JsonNode?)new JsonObject
                {
                    ["type"] = b["type"]?.DeepClone(),
                    ["mimeType"] = b["mimeType"]?.DeepClone(),
                    ["chars"] = (PyJson.Str(b["data"]) ?? b["data"]?.ToJsonString() ?? "").Length,
                }).ToArray();
        if (others.Length > 0)
            return Value(
                new JsonObject
                {
                    ["text"] = new JsonArray(texts.Select(t => (JsonNode?)t).ToArray()),
                    ["other"] = new JsonArray(others)
                });
        if (texts.Count == 1)
            return TryJson(texts[0], out var parsed) ? Value(parsed) : Value(JsonValue.Create(texts[0]));
        return texts.Count == 0 ? "null" : Value(new JsonArray(texts.Select(t => (JsonNode?)t).ToArray()));
    }

    static bool TryJson(string text, out JsonNode? value)
    {
        try { value = PyJson.Parse(text); return true; }
        catch (JsonException) { value = null; return false; }
    }

    string Value(JsonNode? value) => PyJson.Dumps(RedactNode(value?.DeepClone()), compact: true);

    ToolFailureException Failure(string type, string message, string? hint = null) => new(type, Redact(message), hint);

    public string Redact(string text)
    {
        foreach (var s in secrets) if (text.Contains(s, StringComparison.Ordinal))
            text = text.Replace(s, Redacted, StringComparison.Ordinal);
        return text;
    }

    JsonNode? RedactNode(JsonNode? node)
    {
        if (secrets.Count == 0) return node;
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
        // already closed
        try
        {
            serverProcess?.StandardInput.Close();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException) { }
        try { if (serverProcess is { HasExited: false }) { if (!serverProcess.WaitForExit(1500)) serverProcess.Kill(true); } }
        // already gone, or not ours to kill
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        serverProcess?.Dispose();
    }
}
