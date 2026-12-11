using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCodeMode.Models;
using OmlCodeMode.Policy;
using OmlCodeMode.Runtime;

namespace OmlCli.CodeHost;

internal sealed partial class Host
{
    int Run(Options o, CancellationToken ct)
    {
        // Started first: the sandbox's Python and the oml MCP server start while the program and the config are read.
        Executor();
        var code = ReadCode(o);
        // a background start, not tied to this run's token
        if (Connectors.TryGetValue("oml", out var oml) && code.Contains("oml", StringComparison.Ordinal))
            _ = oml.EnsureStartedAsync(CancellationToken.None);
        if (code.Trim().Length == 0)
            throw new HostError("UsageError", "the program is empty", "Pass Python source as the code.", 2);
        if (Encoding.UTF8.GetByteCount(code) > Limit("max_value_bytes"))
            throw new HostError("UsageError", "the program is larger than limits.max_value_bytes", null, 2);
        Stores.CheckSession(o.Session);
        var (values, typed) = ProgramArgs(o);
        if (PyJson.Canonical(values).Length > Limit("max_value_bytes"))
            throw new HostError("UsageError", "the program arguments are larger than limits.max_value_bytes", null, 2);
        var start = new JsonObject
        {
            ["type"] = "start",
            ["id"] = null,
            ["session"] = o.Session,
            ["agent"] = Agent,
            ["code"] = code,
            ["code_sha256"] = PyJson.Sha256Hex(code),
            ["args"] = values,
        };
        var kept = new JsonObject();
        foreach (var (name, text) in typed)
            if (values[name] is null || values[name] is JsonValue v
                && v.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                kept[name] = text;
        if (kept.Count > 0) start["args_text"] = kept;
        start["project_root"] = Environment.CurrentDirectory.Replace('\\', '/');
        start["helpers_sha256"] = KeepHelpers();
        start["reuse_from"] = null;
        start["state_in"] = Stores.LoadSession(Home, o.Session);
        start["limits"] = Limits.DeepClone();
        start["policy_sha256"] = Policy.Hash();
        start["policy_mode"] = Policy.Mode;
        start["connectors"] =
            new JsonArray(Connectors.Keys.Order(StringComparer.Ordinal).Select(k => (JsonNode?)k).ToArray());
        start["runtime_version"] = "0.5.0";
        start["host"] = Version;
        start["sandbox"] = EngineSandbox;
        var gateway = new Gateway(this, Executor()) { StartEntry = start };
        var runtime = Runtime(gateway);
        ExecutionOutcome outcome;
        try { outcome = runtime.ExecuteAsync(code, RunOptions(), ct).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Interrupted(gateway); throw; }
        start["id"] = gateway.ExecutionId;
        var exit = Finish(gateway, outcome, o);
        AutoPrune();
        return exit;
    }

    // records.py auto_prune for this host's executions: at most every 6 hours per data folder (its own stamp), the
    // finished ones older than retention.max_age_days or past the newest retention.max_executions go, record and the
    // runtime's log together; a runtime log whose record the Python host pruned goes too. Never fails a run.
    void AutoPrune()
    {
        try
        {
            var retention = Config["retention"] as JsonObject;
            var maxAge = Number(retention?["max_age_days"]) ?? 30;
            var maxCount = Number(retention?["max_executions"]) ?? 2000;
            if (maxAge <= 0 && maxCount <= 0) return;
            var stamp = Path.Combine(EngineHome, "pruned.stamp");
            if (File.Exists(stamp) && DateTime.UtcNow - File.GetLastWriteTimeUtc(stamp) < TimeSpan.FromHours(6)) return;
            File.WriteAllText(stamp, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            var engine = Path.Combine(EngineHome, "executions");
            var ids =
                Directory.GetFiles(engine, "ex_*.jsonl").Select(Path.GetFileNameWithoutExtension).OfType<string>()
                    .ToList();
            var finished = new List<(string Id, DateTime When)>();
            foreach (var id in ids)
            {
                var record = Path.Combine(Record.Folder(Home), id + ".jsonl");
                if (!File.Exists(record)) { File.Delete(Path.Combine(engine, id + ".jsonl")); continue; }
                if (Record.Open(Home, id).Status is "completed" or "error" or "rejected")
                    finished.Add((id, File.GetLastWriteTimeUtc(record)));
            }
            var ordered = finished.OrderByDescending(f => f.When).ToList();
            for (var i = 0; i < ordered.Count; i++)
                if ((maxAge > 0 && DateTime.UtcNow - ordered[i].When > TimeSpan.FromDays(maxAge))
                    || (maxCount > 0 && i >= maxCount))
                {
                    File.Delete(Path.Combine(Record.Folder(Home), ordered[i].Id + ".jsonl"));
                    File.Delete(Path.Combine(engine, ordered[i].Id + ".jsonl"));
                }
        }
        // best effort: a failed prune must not fail the run
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    static void Interrupted(Gateway gateway)
    {
        if (gateway.Record is null) return;
        gateway.Record.Append(new JsonObject
        {
            ["type"] = "end",
            ["status"] = "error",
            ["error"] = new JsonObject
            {
                ["type"] = "Interrupted",
                ["message"] = "the execution was interrupted from the keyboard",
                ["hint"] = "A call that was in flight may or may not have completed: check the target."
            },
        });
    }

    // No envLookup: the runtime never puts host values into a call's arguments, and oml builds no connector from the
    // runtime's config. No knownSecrets: McpConnector masks the connectors' secrets as the Python host does
    // ("[redacted]").
    CodeModeRuntime Runtime(Gateway gateway) => new(EngineHome, Engine(), gateway, connectors: Connectors.Values);

    // The runtime's own engine sees only the decision oml already made (Gateway.Classify): "!allow" runs, "!ask" pauses
    // unless approved, "!deny" never reaches it. Anything else is asked about (fail closed).
    static PolicyEngine Engine() => new(
    [
        new PolicyRule("*!deny", PolicyAction.Deny, "oml-deny"),
        new PolicyRule("*!allow", PolicyAction.Allow, "oml-allow"),
        new PolicyRule("*!ask", PolicyAction.Ask, "oml-ask"),
    ], PolicyAction.Ask);

    // Never cut and never rewritten: no result, log or value cap in the runtime (oml's own limits apply in Gateway), no
    // pattern firewall (it would rewrite module data that looks like a card number or a key; oml masks the connectors'
    // own secrets itself). Each call's time limit is the runtime's, in the Python host's order (TimeoutLimits). The
    // batch runs at most as many calls at once as the smallest max_concurrency, so no call waits behind the connector's
    // own gate while its time runs (Python starts a call's clock when the call starts).
    ExecuteOptions RunOptions() => new(AgentName: Agent, MaxCalls: int.MaxValue, MaxResultChars: 0, MaxLogChars: 0,
        MaxValueBytes: int.MaxValue, MaxParallelCalls: Connectors.Count == 0 ? 16
            : Connectors.Values.Min(c => c.MaxConcurrency), TimeoutMs: 0,
        EnableSecretFirewall: false, ToolTimeoutsMs: new TimeoutLimits(this));

    // ToolTimeoutsMs for the runtime: the runtime asks for the exact tool path first ("kanzo.list_tasks!allow"), and
    // this answers every path with config.call_timeout: the first matching limits.call_timeouts pattern, else the
    // connector's call_timeout_s, else limits.call_timeout_s. The runtime's own glob keys take the longest match and
    // have no connector level, which is not the order Python's config documents.
    sealed class TimeoutLimits(Host host) : IReadOnlyDictionary<string, int>
    {
        public bool TryGetValue(string key, out int value)
        {
            var path = key.Split('!')[0];
            var dot = path.IndexOf('.');
            var seconds = host.CallTimeout(dot > 0 ? path[..dot] : path, path);
            value = (int)Math.Clamp(Math.Round(Math.Max(0.1, seconds) * 1000), 1, int.MaxValue);
            return true;
        }

        public int this[string key] => TryGetValue(key, out var v) ? v : 0;
        public int Count => 1; // never empty: the runtime looks up only a map with entries
        public bool ContainsKey(string key) => true;
        public IEnumerable<string> Keys => [];
        public IEnumerable<int> Values => [];
        public IEnumerator<KeyValuePair<string, int>> GetEnumerator() =>
            Enumerable.Empty<KeyValuePair<string, int>>().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    static string ReadCode(Options o)
    {
        try
        {
            if (o.File is not null) return Decode(File.ReadAllBytes(o.File));
            if (o.Code is not null && o.Code != "-") return o.Code;
            if (o.Code == "-") return Decode(ReadStdin());
            if (Console.IsInputRedirected || !StdinIsTerminal())
            {
                var read = Task.Run(ReadStdin);
                if (!read.Wait(TimeSpan.FromSeconds(5)))
                    throw new HostError(
                        "UsageError",
                        "no program given: stdin is open but nothing arrived on it within 5s",
                        NoProgramHint,
                        2);
                return Decode(read.Result);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Python's own words for the common case, so a caller that matched on them still does.
            var why =
                e is FileNotFoundException or DirectoryNotFoundException
                ? "[Errno 2] No such file or directory: '" + o.File!.Replace('/', '\\').Replace("\\", "\\\\") + "'"
                : e.Message;
            throw new HostError("UsageError", $"cannot read {o.File}: {why}", NoProgramHint, 2);
        }
        catch (DecoderFallbackException e)
        {
            throw new HostError(
                "UsageError",
                "the program is not valid UTF-8 text: " + e.Message,
                "Save the file as UTF-8. A file written by a shell redirect may be in another encoding.",
                2);
        }
        throw new HostError("UsageError", "no program given", NoProgramHint, 2);
    }

    static byte[] ReadStdin()
    {
        using var stdin = Console.OpenStandardInput();
        using var buffer = new MemoryStream();
        stdin.CopyTo(buffer);
        return buffer.ToArray();
    }

    // textio.decode_text: by BOM, else strict UTF-8; every line end becomes \n.
    static string Decode(byte[] data)
    {
        string text;
        if (data.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
            text = Strict(Encoding.UTF8).GetString(data, 3, data.Length - 3);
        else if (data.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE, 0, 0 }))
            text = new UTF32Encoding(false, true, true).GetString(data, 4, data.Length - 4);
        else if (data.AsSpan().StartsWith(new byte[] { 0, 0, 0xFE, 0xFF }))
            text = new UTF32Encoding(true, true, true).GetString(data, 4, data.Length - 4);
        else if (data.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }))
            text = new UnicodeEncoding(false, true, true).GetString(data, 2, data.Length - 2);
        else if (data.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF }))
            text = new UnicodeEncoding(true, true, true).GetString(data, 2, data.Length - 2);
        else text = Strict(Encoding.UTF8).GetString(data);
        return text.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    static Encoding Strict(Encoding e) =>
        Encoding.GetEncoding(e.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    static (JsonObject Values, Dictionary<string, string> Typed) ProgramArgs(Options o)
    {
        var values = new JsonObject();
        var typed = new Dictionary<string, string>();
        foreach (var (label, text) in new[]
        {
            ("--args-file", o.ArgsFile is null ? null : ReadArgsFile(o.ArgsFile)),
            ("--args-json", o.ArgsJson)
        })
        {
            if (text is null) continue;
            JsonNode? value;
            try { value = PyJson.Parse(text); }
            catch (JsonException e)
            {
                throw new HostError(
                    "UsageError",
                    $"{label} is not valid JSON: {e.Message}",
                    "Pass an object, for example {\"app\": \"web\"}.",
                    2);
            }
            if (value is not JsonObject obj)
                throw new HostError(
                    "UsageError", $"{label} must be a JSON object", "For example {\"app\": \"web\"}.", 2);
            foreach (var (k, v) in obj.ToList()) { obj.Remove(k); values[k] = v; }
        }
        foreach (var (kind, item) in o.Args)
        {
            var option = kind switch { "json" => "--arg-json", "text" => "--arg-text", _ => "--arg" };
            var eq = item.IndexOf('=');
            if (eq <= 0)
                throw new HostError(
                    "UsageError",
                    $"{option} takes NAME={(kind == "json" ? "JSON" : "VALUE")}, got '{item}'",
                    "--arg NAME=VALUE reads VALUE as JSON when it is valid JSON (3, true, [1, 2]) and as text otherwise; --arg-text NAME=VALUE always gives the text; --arg-json NAME=JSON always reads JSON.", 2);
            var name = item[..eq];
            var text = item[(eq + 1)..];
            typed.Remove(name);
            if (kind == "text") { values[name] = text; continue; }
            JsonNode? parsed;
            try { parsed = PyJson.Parse(text); }
            catch (JsonException e)
            {
                if (kind == "arg") { values[name] = text; continue; }
                throw new HostError("UsageError", $"--arg-json {name}: the value is not valid JSON: {e.Message}",
                    $"Write a JSON value, such as --arg-json {name}=40, {name}=true or {name}=[1,2]. For text, pass it with --arg-text {name}=VALUE, which gives the text as it is.", 2);
            }
            values[name] = parsed;
            if (kind == "arg"
                && (parsed is null || parsed is JsonValue pv
                && pv.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
                typed[name] = text;
        }
        return (values, typed);
    }

    static string ReadArgsFile(string path)
    {
        try { return Decode(File.ReadAllBytes(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw new HostError("UsageError", $"cannot read --args-file {path}: {e.Message}", null, 2);
        }
    }
}
