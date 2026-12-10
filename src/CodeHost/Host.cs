using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Policy;
using OmlCodeMode.Runtime;
using OmlCodeMode.Sandbox;

namespace OmlCli.CodeHost;

// oml code's host in this process: `oml code run`, `get`, `approve`, `reject`, `cancel`, `wait`, `show`, `executions`
// and `verify` run on OmlCodeMode (the user's C# runtime: approvals, the hash-chained execution log, the parallel batch
// with one outcome per call, the execution id) with the same arguments, JSON fields, exit codes, records and hints as
// the Python host (codemode_runtime 0.5.0 with oml_code.py). Programs run in the engine's sandbox: its executor
// (WarmSandboxPool: one process per command, started before the host is built, not replaced after the run) and its
// runner (codemode/engine/sandbox_runner.py and sandbox_runner_lib.py, NDJSON v1, as vendored), on the engine's guest
// API: tool calls (call, call_batch), repeat/grep/head/tail, summarize/shape/pick/table/diff, typed --arg text and its notes
// (args + the run context), helper modules. oml's guest helper (codemode/engine/oml_guest.py, about half the 0.5.0
// library's size; the library itself no longer goes into the guest) keeps what the engine's guest
// does differently and what oml's records depend on: how a program runs (top-level return anywhere, the value of a
// trailing if/with/try, SystemExit as an outcome, no special `result` variable), state across programs, steps, search,
// describe, catalog, run(snippet), tools.ns.tool, the helpers object, and the outcome with oml's hints, so programs,
// records, JSON fields and hints are as before. The guest process is what the 0.5.0 runner's was on main: a plain child
// process (no job isolation: it may write files and start processes), `python -I`, an empty scratch folder as its
// working folder, and a clean environment: exactly the names main's had (PATH, SYSTEMROOT, SYSTEMDRIVE, WINDIR, TEMP,
// TMP, TMPDIR, LANG, LC_ALL; sandbox.cleanEnvAllow). A record says which sandbox ran it (start.sandbox); a paused execution of the older sandbox is not
// approved or rejected here (run it again), while show and verify still read it.
//
// Not taken from the engine (it does it differently, or refuses it):
//   - The engine's step/state ($step.get/$step.put, a per-run dict) and session: oml's state is the session dict under
//     the name `state`, and oml's step is one recorded step with no calls inside; both keep oml's record format so a
//     record replays and verifies on either host. The engine's result repr, notes and failed-program variables need a
//     run context (a compile of the engine's report code on every run, 0.76 ms measured) and differ in detail (the
//     engine computes every result's repr, adds reprs of variables, and its trailing-block rules are its own); oml's
//     helper does those as the 0.5.0 runner did. The engine's preload of helper modules (sandbox.preloadHelpers) is not
//     used: it measured slower for a one-shot command (Executor). The engine's search/describe/describe_many/
//     catalog/snippet/skills read its own catalog and write no record; oml's are requests to oml's catalog.
//   - sandbox.envPassthrough (refused): a config with executor.env_passthrough goes to the Python host.
//   - approval.requireTerminal false (refused): oml decides require_terminal, standing and the TTL itself (Approve).
//   - McpStdioConnector: oml keeps McpConnector (its result shapes, inherit_env and masking match the Python host's).
//
// Taken from OmlCodeMode 397ca6d (the policy table in tests/CodeHostTests, the replay and timing checks in code-check):
//   - PolicyEngine decides every call (OmlPolicy builds it from the config; PyPolicy is gone).
//   - The runtime times each call out (ToolTimeoutsMs, resolved per tool by TimeoutLimits) and records a timed-out or
//     failed call as call_failed, which a resumed pass replays as the same failure without calling again. A
//     connector's failure is a ToolFailureException; McpConnector's own timer and its failure-as-a-value are gone.
//
// Kept here, not taken from it:
//   - McpConnector, not McpStdioConnector (397ca6d has schemas, a lazy start, notifications/cancelled, a grace period and
//     protocol negotiation now; see the header of McpConnector.cs for what is still missing: deep replies, inherit_env
//     globs, secret masking, unwrapping, startup and concurrency limits).
//   - The pass number from oml's record, which the abort paths write too: the runtime's PassNumber agrees with it now
//     (one "pass" entry per resume), but a pass killed between the runtime's entry and oml's would leave a gap.
//
// Everything else stays on the Python host (oml_code.py): serve, daemon (retired: code.daemon has no effect, the Python
// host is always told it is off), doctor, config, prompt, instructions, search, describe, init, demo, snippet, agent,
// bench, prune; run with --interactive, --detach, --check, --reuse or --daemon; executions while a listed one says
// running (the Python host settles it); "last"
// for a named agent; a config with a connector other than mcp-stdio, an executor command, compact_results or anything
// this host does not know; and get, approve, reject, cancel, wait and verify of an execution the Python host recorded
// (show reads both). The hidden option --host python (CodeMode.Run) sends every command there. TryRun returns null for all of those.
internal sealed partial class Host : IDisposable
{
    public const string Version = "OmlCodeMode f52b9a1";
    const string NoProgramHint = "Write the program to a file with your editor or file tool and pass it with -f FILE. A short one can be the argument; - reads it from stdin.";
    static readonly JsonObject DefaultLimits = new()
    {
        ["timeout_s"] = 60,
        ["call_timeout_s"] = 30,
        ["startup_timeout_s"] = 20,
        ["max_calls"] = 200,
        ["max_value_bytes"] = 1_000_000,
        ["max_result_chars"] = 24_000,
        ["max_log_chars"] = 8_000,
        ["max_state_bytes"] = 1_000_000,
        ["catalog_cache_s"] = 300,
        ["max_guidance_chars"] = 4000,
    };

    public string Home { get; }
    public string EngineHome { get; }
    public string Codemode { get; }
    public JsonObject Config { get; }
    public JsonObject Limits { get; } = (JsonObject)DefaultLimits.DeepClone();
    public OmlPolicy Policy { get; }
    public Dictionary<string, McpConnector> Connectors { get; } = new(StringComparer.Ordinal);
    public Catalog Catalog { get; }
    public double ApprovalTtl { get; } = 86400;
    public string Standing { get; } = "all";
    public bool RequireTerminal { get; } = true;
    public string Agent { get; private set; } = "anonymous";
    readonly List<(string Pattern, double Seconds)> _callTimeouts = [];
    readonly string _python;
    ISandboxExecutor? _executor;
    GuestHelper? _guest;

    Host(string home, string codemode, string python, JsonObject config)
    {
        Home = home;
        EngineHome = Path.Combine(home, "host");
        Codemode = codemode;
        _python = python;
        Config = config;
        if (config["limits"] is JsonObject limits)
            foreach (var (k, v) in limits)
            {
                if (k == "call_timeouts")
                {
                    foreach (var (p, s) in v as JsonObject ?? throw Unsupported())
                        _callTimeouts.Add((p, s is JsonValue sv && sv.TryGetValue<double>(out var sec) ? sec : throw Unsupported()));
                    continue;
                }
                if (!DefaultLimits.ContainsKey(k) || v is not JsonValue n || !n.TryGetValue<double>(out _)) throw Unsupported();
                Limits[k] = v.DeepClone();
            }
        Policy = OmlPolicy.From(config["policy"] as JsonObject);
        if (config["approval"] is JsonObject approval)
            foreach (var (k, v) in approval)
                switch (k)
                {
                    case "require_terminal" when v is JsonValue b && b.TryGetValue<bool>(out var on): RequireTerminal = on; break;
                    case "ttl_s" when v is JsonValue t && t.TryGetValue<double>(out var ttl): ApprovalTtl = ttl; break;
                    case "standing" when PyJson.Str(v) is "off" or "same-tool" or "all": Standing = PyJson.Str(v)!; break;
                    default: throw Unsupported();
                }
        if (config["executor"] is JsonObject executor)
            foreach (var (k, v) in executor)
                switch (k)
                {
                    case "warm_pool_size": break;
                    // The engine's sandbox starts with a clean environment and passes nothing through: the Python host runs it.
                    case "env_passthrough" when v is JsonArray { Count: 0 }: break;
                    case "command" when v is null: break;
                    default: throw Unsupported(); // a container or jail command: the Python host runs it
                }
        if (config["compact_results"] is JsonValue compact && compact.TryGetValue<bool>(out var c) && c) throw Unsupported();
        foreach (var key in config.Select(p => p.Key))
            if (key is not ("connectors" or "policy" or "approval" or "limits" or "executor" or "helpers" or "retention" or "work_dir" or "guidance" or "llm" or "agent" or "compact_results"))
                throw Unsupported();
        foreach (var (name, spec) in config["connectors"] as JsonObject ?? [])
        {
            if (spec is not JsonObject s || PyJson.Str(s["type"]) != "mcp-stdio") throw Unsupported();
            var connector = new McpConnector(name, s, Limit("startup_timeout_s"));
            Connectors[name] = connector;
        }
        if (PyJson.Str(config["agent"]) is { Length: > 0 } agent) Agent = agent;
        Catalog = new Catalog(this);
    }

    sealed class UnsupportedConfig : Exception;
    static UnsupportedConfig Unsupported() => new();

    public double Limit(string key) => Number(Limits[key]) ?? 0;

    // A JSON number, whether parsed or built here (a JsonValue built from an int does not convert to double).
    static double? Number(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.Number
        && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    public double CallTimeout(string connector, string path)
    {
        foreach (var (pattern, seconds) in _callTimeouts) if (OmlPolicy.Glob(path, pattern)) return seconds;
        var spec = Config["connectors"]?[connector] as JsonObject;
        return spec?["call_timeout_s"] is JsonValue v && v.TryGetValue<double>(out var s) && s > 0 ? s : Limit("call_timeout_s");
    }

    // -- the command line -----------------------------------------------------------------------------------------

    sealed class Options
    {
        public string Command = "";
        public bool Json;
        public string? Agent, Code, File, Id, By, Reason;
        public string Session = "default";
        public List<(string Kind, string Text)> Args = [];
        public string? ArgsJson, ArgsFile;
        public List<string> Select = [];
        public bool Full, Stale, SameTool, AllRemaining, UntilDone;
        public double Timeout = 60, Every = 30;
        public int Limit = 20;
    }

    // The arguments as the Python host's argparse reads them, or null when this host does not take the command.
    static Options? Parse(string[] args)
    {
        var o = new Options();
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string? inline = null;
            if (a.StartsWith("--", StringComparison.Ordinal) && a.IndexOf('=') is > 2 and var eq) { inline = a[(eq + 1)..]; a = a[..eq]; }
            string Value()
            {
                if (inline is not null) return inline;
                if (i + 1 >= args.Length) throw new HostError("UsageError", $"argument {a}: expected one argument", null, 2);
                return args[++i];
            }
            switch (a)
            {
                case "--json": o.Json = true; break;
                case "--config" or "--home": Value(); break; // oml gives both; this host takes them from oml
                case "--agent": o.Agent = Value(); break;
                case "-f" or "--file": o.File = Value(); break;
                case "--session": o.Session = Value(); break;
                case "--arg": o.Args.Add(("arg", Value())); break;
                case "--arg-text": o.Args.Add(("text", Value())); break;
                case "--arg-json": o.Args.Add(("json", Value())); break;
                case "--args-json": o.ArgsJson = Value(); break;
                case "--args-file": o.ArgsFile = Value(); break;
                case "--select": o.Select.Add(Value()); break;
                case "--full": o.Full = true; break;
                case "--by": o.By = Value(); break;
                case "--reason": o.Reason = Value(); break;
                case "--stale": o.Stale = true; break;
                case "--same-tool": o.SameTool = true; break;
                case "--all-remaining": o.AllRemaining = true; break;
                case "--until-done": o.UntilDone = true; break;
                case "--timeout": o.Timeout = double.Parse(Value(), CultureInfo.InvariantCulture); break;
                case "--every": o.Every = double.Parse(Value(), CultureInfo.InvariantCulture); break;
                case "--limit": o.Limit = int.Parse(Value(), CultureInfo.InvariantCulture); break;
                case "-": positional.Add(a); break;
                default:
                    if (a.StartsWith('-')) return null; // --interactive, --detach, --check, --reuse, --daemon, --help, ...
                    positional.Add(a);
                    break;
            }
        }
        if (positional.Count == 0) return null;
        o.Command = positional[0];
        var rest = positional.Skip(1).ToList();
        var allowed = o.Command switch
        {
            "run" => new[] { "--json", "--config", "--home", "--agent", "-f", "--file", "--session", "--arg", "--arg-text", "--arg-json", "--args-json", "--args-file", "--select" },
            "get" => ["--json", "--config", "--home", "--agent", "--full", "--select"],
            "approve" => ["--json", "--config", "--home", "--agent", "--by", "--stale", "--same-tool", "--all-remaining"],
            "reject" => ["--json", "--config", "--home", "--agent", "--by", "--reason"],
            "cancel" => ["--json", "--config", "--home", "--agent", "--by"],
            "wait" => ["--json", "--config", "--home", "--agent", "--timeout", "--until-done", "--every", "--select"],
            "show" or "verify" => ["--json", "--config", "--home", "--agent"],
            "executions" => ["--json", "--config", "--home", "--agent", "--limit"],
            _ => null,
        };
        if (allowed is null) return null;
        foreach (var a in args.Where(x => x.StartsWith('-') && x != "-").Select(x => x.Contains('=') && x.StartsWith("--", StringComparison.Ordinal) ? x[..x.IndexOf('=')] : x))
            if (!allowed.Contains(a)) return null;
        if (o.Command == "run") { if (rest.Count > 1) return null; o.Code = rest.FirstOrDefault(); }
        else if (o.Command == "executions") { if (rest.Count != 0) return null; }
        else { if (rest.Count != 1) return null; o.Id = rest[0]; }
        if (o.SameTool && o.AllRemaining) return null;
        return o;
    }

    // Runs `oml code <args>` here, or returns null for the Python host. root, home and config as CodeMode wrote them.
    public static int? TryRun(string[] args, string home, string configPath, string codemode, Func<string?> python)
    {
        if (PortedWord(args) is { } word) return RunPorted(word, args, home, configPath, codemode, python);
        Options? o;
        try { o = Parse(args); }
        catch (Exception e) when (e is HostError or FormatException) { return null; } // argparse says what is wrong, as before
        if (o is null) return null;
        string? id = null;
        if (o.Command is not ("run" or "executions"))
        {
            id = ResolveId(home, o.Id!);
            if (id is null) return null; // the Python host says what is wrong
            // show reads any record; the others act through the runtime's log, which only this host's executions have.
            if (o.Command != "show" && !File.Exists(Path.Combine(home, "host", "executions", id + ".jsonl"))) return null;
        }
        // A listed execution that says "running" may have lost its process; the Python host settles that (runtime.py _settled).
        if (o.Command == "executions" && Listed(home, o.Limit).Any(r => r.Status == "running")) return null;
        JsonObject config;
        try { config = PyJson.Parse(File.ReadAllText(configPath)) as JsonObject ?? new JsonObject(); }
        catch (Exception e) when (e is IOException or JsonException) { return null; }
        var exe = o.Command is "run" or "approve" or "verify" ? python() : ""; // only a pass starts a sandbox
        if (exe is null) return null; // no Python: the Python host's path says so (PythonNotFound)
        Host host;
        // A pass starts its sandbox first, while the host is built: the guest's start-up is most of a short run.
        var sandbox = exe.Length > 0 ? Sandbox.Start(exe, codemode, config) : null;
        try { host = new Host(home, codemode, exe, config); }
        catch (Exception e) when (e is UnsupportedConfig or HostError) // the Python host runs it (a policy it refuses: it says why)
        {
            if (sandbox is not null) Stop(sandbox);
            return null;
        }
        host._sandbox = sandbox;
        using (host)
        {
            host.Agent = o.Agent ?? Environment.GetEnvironmentVariable("CODEMODE_AGENT") ?? host.Agent;
            // "last" of a named agent is that agent's last execution (records.py resolve_id): the Python host finds it.
            if (o.Id == "last" && host.Agent != "anonymous") return null;
            using var cancel = new CancellationTokenSource();
            ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cancel.Cancel(); };
            Console.CancelKeyPress += stop;
            try
            {
                return o.Command switch
                {
                    "run" => host.Run(o, cancel.Token),
                    "get" => host.Get(id!, o),
                    "wait" => host.Get(id!, o),
                    "approve" => host.Approve(id!, o, cancel.Token),
                    "reject" => host.Reject(id!, o, "reject"),
                    "show" => host.Show(id!, o),
                    "executions" => host.Executions(o),
                    "verify" => host.Verify(id!, o, cancel.Token),
                    _ => host.Reject(id!, o, "cancel"),
                };
            }
            catch (HostError e) { return host.Error(e, o.Json); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return 130; }
            finally { Console.CancelKeyPress -= stop; }
        }
    }

    int Error(HostError e, bool json)
    {
        if (json) Out(PyJson.Dumps(new JsonObject { ["status"] = "error", ["error"] = e.ToJson() }));
        else
        {
            Err("error: " + e.Message);
            if (!string.IsNullOrEmpty(e.Hint)) Err("hint: " + e.Hint);
        }
        return e.Exit;
    }

    // Python's text streams: every \n is the platform's line end (\r\n on Windows), as the Python host printed it.
    static void Out(string text) => Write(Console.Out, text);
    static void Err(string text) => Write(Console.Error, text);

    static void Write(TextWriter stream, string text)
    {
        stream.Write((text + "\n").Replace("\n", Environment.NewLine));
        stream.Flush();
    }

    // -- run ----------------------------------------------------------------------------------------------------

    int Run(Options o, CancellationToken ct)
    {
        // Started first: the sandbox's Python and the oml MCP server start while the program and the config are read.
        Executor();
        var code = ReadCode(o);
        if (Connectors.TryGetValue("oml", out var oml) && code.Contains("oml", StringComparison.Ordinal)) _ = oml.EnsureStartedAsync();
        if (code.Trim().Length == 0) throw new HostError("UsageError", "the program is empty", "Pass Python source as the code.", 2);
        if (Encoding.UTF8.GetByteCount(code) > Limit("max_value_bytes")) throw new HostError("UsageError", "the program is larger than limits.max_value_bytes", null, 2);
        Stores.CheckSession(o.Session);
        var (values, typed) = ProgramArgs(o);
        if (PyJson.Canonical(values).Length > Limit("max_value_bytes")) throw new HostError("UsageError", "the program arguments are larger than limits.max_value_bytes", null, 2);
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
            if (values[name] is null || values[name] is JsonValue v && v.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False) kept[name] = text;
        if (kept.Count > 0) start["args_text"] = kept;
        start["project_root"] = Environment.CurrentDirectory.Replace('\\', '/');
        start["helpers_sha256"] = KeepHelpers();
        start["reuse_from"] = null;
        start["state_in"] = Stores.LoadSession(Home, o.Session);
        start["limits"] = Limits.DeepClone();
        start["policy_sha256"] = Policy.Hash();
        start["policy_mode"] = Policy.Mode;
        start["connectors"] = new JsonArray(Connectors.Keys.Order(StringComparer.Ordinal).Select(k => (JsonNode?)k).ToArray());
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
            var ids = Directory.GetFiles(engine, "ex_*.jsonl").Select(Path.GetFileNameWithoutExtension).OfType<string>().ToList();
            var finished = new List<(string Id, DateTime When)>();
            foreach (var id in ids)
            {
                var record = Path.Combine(Record.Folder(Home), id + ".jsonl");
                if (!File.Exists(record)) { File.Delete(Path.Combine(engine, id + ".jsonl")); continue; }
                if (Record.Open(Home, id).Status is "completed" or "error" or "rejected") finished.Add((id, File.GetLastWriteTimeUtc(record)));
            }
            var ordered = finished.OrderByDescending(f => f.When).ToList();
            for (var i = 0; i < ordered.Count; i++)
                if ((maxAge > 0 && DateTime.UtcNow - ordered[i].When > TimeSpan.FromDays(maxAge)) || (maxCount > 0 && i >= maxCount))
                {
                    File.Delete(Path.Combine(Record.Folder(Home), ordered[i].Id + ".jsonl"));
                    File.Delete(Path.Combine(engine, ordered[i].Id + ".jsonl"));
                }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    void Interrupted(Gateway gateway)
    {
        if (gateway.Record is null) return;
        gateway.Record.Append(new JsonObject
        {
            ["type"] = "end",
            ["status"] = "error",
            ["error"] = new JsonObject { ["type"] = "Interrupted", ["message"] = "the execution was interrupted from the keyboard", ["hint"] = "A call that was in flight may or may not have completed: check the target." },
        });
    }

    // No envLookup: the runtime never puts host values into a call's arguments, and oml builds no connector from the
    // runtime's config. No knownSecrets: McpConnector masks the connectors' secrets as the Python host does ("[redacted]").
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
        MaxValueBytes: int.MaxValue, MaxParallelCalls: Connectors.Count == 0 ? 16 : Connectors.Values.Min(c => c.MaxConcurrency), TimeoutMs: 0,
        EnableSecretFirewall: false, ToolTimeoutsMs: new TimeoutLimits(this));

    // ToolTimeoutsMs for the runtime: the runtime asks for the exact tool path first ("kanzo.list_tasks!allow"), and
    // this answers every path with config.call_timeout: the first matching limits.call_timeouts pattern, else the
    // connector's call_timeout_s, else limits.call_timeout_s. The runtime's own glob keys take the longest match and have
    // no connector level, which is not the order Python's config documents.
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
        public IEnumerator<KeyValuePair<string, int>> GetEnumerator() => Enumerable.Empty<KeyValuePair<string, int>>().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    string ReadCode(Options o)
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
                    throw new HostError("UsageError", "no program given: stdin is open but nothing arrived on it within 5s", NoProgramHint, 2);
                return Decode(read.Result);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Python's own words for the common case, so a caller that matched on them still does.
            var why = e is FileNotFoundException or DirectoryNotFoundException ? "[Errno 2] No such file or directory: '" + o.File!.Replace('/', '\\').Replace("\\", "\\\\") + "'" : e.Message;
            throw new HostError("UsageError", $"cannot read {o.File}: {why}", NoProgramHint, 2);
        }
        catch (DecoderFallbackException e)
        {
            throw new HostError("UsageError", "the program is not valid UTF-8 text: " + e.Message, "Save the file as UTF-8. A file written by a shell redirect may be in another encoding.", 2);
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
        if (data.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) text = Strict(Encoding.UTF8).GetString(data, 3, data.Length - 3);
        else if (data.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE, 0, 0 })) text = new UTF32Encoding(false, true, true).GetString(data, 4, data.Length - 4);
        else if (data.AsSpan().StartsWith(new byte[] { 0, 0, 0xFE, 0xFF })) text = new UTF32Encoding(true, true, true).GetString(data, 4, data.Length - 4);
        else if (data.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE })) text = new UnicodeEncoding(false, true, true).GetString(data, 2, data.Length - 2);
        else if (data.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF })) text = new UnicodeEncoding(true, true, true).GetString(data, 2, data.Length - 2);
        else text = Strict(Encoding.UTF8).GetString(data);
        return text.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    static Encoding Strict(Encoding e) => Encoding.GetEncoding(e.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    (JsonObject Values, Dictionary<string, string> Typed) ProgramArgs(Options o)
    {
        var values = new JsonObject();
        var typed = new Dictionary<string, string>();
        foreach (var (label, text) in new[] { ("--args-file", o.ArgsFile is null ? null : ReadArgsFile(o.ArgsFile)), ("--args-json", o.ArgsJson) })
        {
            if (text is null) continue;
            JsonNode? value;
            try { value = PyJson.Parse(text); }
            catch (JsonException e) { throw new HostError("UsageError", $"{label} is not valid JSON: {e.Message}", "Pass an object, for example {\"app\": \"web\"}.", 2); }
            if (value is not JsonObject obj) throw new HostError("UsageError", $"{label} must be a JSON object", "For example {\"app\": \"web\"}.", 2);
            foreach (var (k, v) in obj.ToList()) { obj.Remove(k); values[k] = v; }
        }
        foreach (var (kind, item) in o.Args)
        {
            var option = kind switch { "json" => "--arg-json", "text" => "--arg-text", _ => "--arg" };
            var eq = item.IndexOf('=');
            if (eq <= 0)
                throw new HostError("UsageError", $"{option} takes NAME={(kind == "json" ? "JSON" : "VALUE")}, got '{item}'",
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
            if (kind == "arg" && (parsed is null || parsed is JsonValue pv && pv.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)) typed[name] = text;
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

    // -- the engine's sandbox -------------------------------------------------------------------------------------

    public const string EngineSandbox = "OmlCodeMode NDJSON v1";

    // oml's guest helper (codemode/engine/oml_guest.py): runs the program in the engine's guest the way oml programs run.
    internal GuestHelper OmlGuest() => _guest ??= new GuestHelper("_oml", ReadShipped(Codemode, "oml_guest.py"));

    // The guest's helper modules for a pass: oml's own first, then the project's (helpers.<name>) as the execution
    // started with them (the record keeps their sources, so a resumed pass loads the same ones).
    internal IReadOnlyList<GuestHelper> GuestHelpers(JsonObject start) => HelperList(HelpersOf(start));

    List<GuestHelper> HelperList(JsonObject sources)
    {
        var list = new List<GuestHelper> { OmlGuest() };
        foreach (var (name, source) in sources.OrderBy(p => p.Key, StringComparer.Ordinal))
            if (PyJson.Str(source) is { } text) list.Add(new GuestHelper(name, text));
        return list;
    }

    static string ReadShipped(string codemode, string name)
    {
        var path = Path.Combine(codemode, "engine", name);
        try { return File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw ShippedMissing(path, e.Message);
        }
    }

    static HostError ShippedMissing(string path, string why) =>
        new("ConfigError", $"oml's sandbox file {path.Replace('\\', '/')} cannot be read: {why}", "Reinstall oml: codemode/engine/ ships with it.", 2);

    // The engine's executor and its runner. A pass command starts it before anything else (Sandbox.Start in TryRun, on
    // another thread while the host is built), so the guest's start-up overlaps building the host, reading the program
    // and starting the oml MCP server. One warm process (WarmSandboxPool) that serves this one command and is not replaced
    // (replenish off; with a replacement process 1 + 1 took 159.7 ms instead of 153.5, medians of 15). The helpers are
    // not preloaded: the run frame reaches the
    // guest before its Python has started, so a preload only adds the engine lib's compile to the start (interleaved
    // medians of 15: 1 + 1 159.7 ms preloaded, 156.0 without; one oml call 215.6 and 211.7). The guest gets what the
    // 0.5.0 runner's process got on main: a plain child process (isolation off: it may write files and start processes,
    // as before), `python -I`, a clean environment (main's exact list)
    // and an empty scratch folder of its own as its working folder, deleted afterwards. No memory cap, as before. The
    // engine's own time limit is above oml's (limits.timeout_s, in Gateway).
    ISandboxExecutor Executor()
    {
        if (_executor is not null) return _executor;
        _sandbox ??= Sandbox.Start(_python, Codemode, Config);
        var started = _sandbox.GetAwaiter().GetResult();
        _scratch = started.Scratch;
        _guest ??= started.Guest;
        if (started.Error is not null) throw started.Error;
        return _executor = started.Pool!;
    }

    Task<Sandbox>? _sandbox;
    string? _scratch;

    sealed record Sandbox(ISandboxExecutor? Pool, string? Scratch, GuestHelper? Guest, HostError? Error)
    {
        // Everything the guest needs that does not wait on the host: the runner on disk, the config's time limit, oml's helper.
        public static Task<Sandbox> Start(string python, string codemode, JsonObject config) => Task.Run(() =>
        {
            try
            {
                var runner = Path.Combine(codemode, "engine", "sandbox_runner.py");
                if (!File.Exists(runner)) throw ShippedMissing(runner, "it does not exist");
                var guest = new GuestHelper("_oml", ReadShipped(codemode, "oml_guest.py"));
                var timeoutS = Number(config["limits"]?["timeout_s"]) ?? Number(DefaultLimits["timeout_s"]) ?? 60;
                var timeout = (int)Math.Clamp(timeoutS * 1000 + 60_000, 200, int.MaxValue);
                var scratch = NewScratch();
                var pool = new WarmSandboxPool(python, ["-I", runner], scratch, 1, timeout, Isolation, cleanEnv: true, replenish: false, cleanEnvAllow: GuestEnv);
                return new Sandbox(pool, scratch, guest, null);
            }
            catch (HostError e) { return new Sandbox(null, null, null, e); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return new Sandbox(null, null, null, new HostError("ExecutorStartFailed", "could not make the sandbox's scratch folder: " + e.Message, "Check that the temp folder (TEMP) exists and can be written.", 1));
            }
        });
    }

    // The guest's environment: exactly the names the 0.5.0 runner's process got on main (the engine replaces its own
    // list by this one; SYSTEMROOT is always kept).
    static readonly string[] GuestEnv = ["PATH", "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR", "TEMP", "TMP", "TMPDIR", "LANG", "LC_ALL"];

    static readonly GuestIsolationOptions Isolation = new(Mode: GuestIsolationLevel.Off, MemoryLimitMb: 0);

    static string NewScratch() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codemode-sbx-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    // One process per check, for the doctor.
    ISandboxExecutor NewExecutor(string python)
    {
        var runner = Path.Combine(Codemode, "engine", "sandbox_runner.py");
        var timeout = (int)Math.Clamp(Limit("timeout_s") * 1000 + 60_000, 200, int.MaxValue);
        _scratch ??= NewScratch();
        return new SubprocessSandboxExecutor(python, ["-I", runner], _scratch, timeout, Isolation, cleanEnv: true, cleanEnvAllow: GuestEnv);
    }

    // The helper modules (config "helpers"), kept under their hash in <home>/helpers as the Python host keeps them.
    string? KeepHelpers()
    {
        var sources = CurrentHelpers();
        if (sources.Count == 0) return null;
        var text = PyJson.Canonical(sources);
        var digest = PyJson.Sha256Hex(text);
        var path = Path.Combine(Home, "helpers", digest + ".json");
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = $"{path}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, text, Encoding.ASCII);
            try { File.Move(temp, path, overwrite: true); } catch (IOException) { File.Delete(temp); }
        }
        return digest;
    }

    JsonObject? _helpers;

    // The helper modules as they are on disk now: name.py becomes helpers.name; _private.py is skipped.
    public JsonObject CurrentHelpers()
    {
        if (_helpers is not null) return _helpers;
        var folder = PyJson.Str(Config["helpers"]);
        if (string.IsNullOrEmpty(folder)) return _helpers = new JsonObject();
        if (!Directory.Exists(folder))
            throw new HostError("ConfigError", $"the helpers folder {folder} does not exist", "Create it and put .py files in it, or remove \"helpers\" from the config.", 2);
        var sources = new JsonObject();
        foreach (var file in Directory.GetFiles(folder, "*.py").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.StartsWith('_')) continue;
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z0-9_]+$"))
                throw new HostError("ConfigError", $"the helper file {Path.GetFileName(file)} cannot be used: its name must be lowercase letters, digits and underscores", null, 2);
            sources[name] = Decode(File.ReadAllBytes(file));
        }
        return _helpers = sources;
    }

    public JsonObject HelpersOf(JsonObject start)
    {
        if (PyJson.Str(start["helpers_sha256"]) is not { Length: > 0 } digest) return new JsonObject();
        try { return PyJson.Parse(File.ReadAllText(Path.Combine(Home, "helpers", digest + ".json"), Encoding.ASCII)) as JsonObject ?? new JsonObject(); }
        catch (Exception e) when (e is IOException or JsonException)
        {
            throw new HostError("StateError", $"the helper modules execution {PyJson.Str(start["id"])} started with are no longer in the data folder", "Run the program again; it will use the helpers as they are now.", 2);
        }
    }

    // -- ids ----------------------------------------------------------------------------------------------------

    // A full id, a unique prefix, "last", or a log file's name: across both hosts' executions, newest by start time.
    static string? ResolveId(string home, string reference)
    {
        var name = Path.GetFileName(reference.Replace('\\', '/'));
        if (name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) name = name[..^6];
        var dir = Record.Folder(home);
        if (!Directory.Exists(dir)) return null;
        var ids = Directory.GetFiles(dir, "ex_*.jsonl").Select(Path.GetFileNameWithoutExtension).OfType<string>().ToList();
        if (name == "last") return ids.OrderByDescending(Started).ThenByDescending(x => x, StringComparer.Ordinal).FirstOrDefault();
        if (ids.Contains(name)) return name;
        var matches = ids.Where(x => x.StartsWith(name, StringComparison.Ordinal)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    // ex_20261204T101112123456_abcd (Python) or ex_20261204101112123_abcdef (OmlCodeMode).
    static DateTime Started(string id)
    {
        var stamp = id.Length > 3 ? id[3..].Split('_')[0] : "";
        if (stamp.Length >= 21 && stamp[8] == 'T' && DateTime.TryParseExact(stamp[..15], "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var p))
            return p.AddTicks(long.Parse(stamp[15..21], CultureInfo.InvariantCulture) * 10);
        if (stamp.Length >= 17 && DateTime.TryParseExact(stamp[..17], "yyyyMMddHHmmssfff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var c))
            return c;
        return DateTime.MinValue;
    }

    // -- the outcome of a pass, in the record and to the caller ----------------------------------------------------

    int Finish(Gateway gateway, ExecutionOutcome outcome, Options o)
    {
        var record = gateway.Record ?? throw new HostError("Error", outcome.Error?.Message ?? "the execution did not start", outcome.Error?.Hint, 1);
        var stats = gateway.Stats;
        var start = record.Start;
        if (outcome.Status == ExecutionStatus.Paused)
        {
            record.Append(new JsonObject { ["type"] = "pass_end", ["pass"] = gateway.PassNo, ["status"] = "paused", ["pending"] = new JsonArray(gateway.Pending.Select(s => (JsonNode?)s).ToArray()), ["stats"] = stats.DeepClone() });
        }
        else if (outcome.Status == ExecutionStatus.Completed && gateway.DoneFrame is { } done)
        {
            var stateIn = start["state_in"] as JsonObject ?? new JsonObject();
            var stateOut = done["state"] as JsonObject ?? new JsonObject();
            foreach (var k in done["state_untouched"] as JsonArray ?? [])
                if (PyJson.Str(k) is { } key && stateIn.ContainsKey(key) && !stateOut.ContainsKey(key)) stateOut[key] = stateIn[key]?.DeepClone();
            var (set, delete, warnings) = StateDelta(PyJson.Str(start["session"]) ?? "default", stateIn, stateOut);
            Stores.ApplyDelta(Home, PyJson.Str(start["session"]) ?? "default", set, delete);
            if (stateIn.Count > 0 && !record.Calls.Values.Any(c => PyJson.Str(c["kind"]) == "tool"))
                warnings.Add("No tool was called, although state was not empty when this program started: the result came from state or from the program alone. If you expected work to be done, check state for a value an earlier program left (a flag, a saved result) and run again.");
            foreach (var note in (done["notes"] as JsonArray ?? []).Take(5)) warnings.Add(PyJson.Str(note) is { } n ? (n.Length > 600 ? n[..600] : n) : note?.ToJsonString() ?? "");
            var result = done["result"]?.DeepClone();
            var resultText = PyJson.Canonical(result);
            var fits = resultText.Length <= Limit("max_value_bytes");
            record.Append(new JsonObject { ["type"] = "pass_end", ["pass"] = gateway.PassNo, ["status"] = "completed" });
            record.Append(new JsonObject
            {
                ["type"] = "end",
                ["status"] = "completed",
                ["result"] = fits ? result : null,
                ["result_omitted"] = !fits,
                ["result_chars"] = resultText.Length,
                ["result_sha256"] = PyJson.Sha256Hex(resultText),
                ["result_repr"] = done["result_repr"] is JsonValue rr && rr.TryGetValue<bool>(out var isRepr) && isRepr,
                ["state_out_sha256"] = PyJson.Sha256Hex(PyJson.Canonical(stateOut)),
                ["state_delta"] = new JsonObject { ["set"] = new JsonArray(set.Select(p => (JsonNode?)p.Key).Order(Comparer<JsonNode?>.Create((a, b) => string.CompareOrdinal(a!.GetValue<string>(), b!.GetValue<string>()))).ToArray()), ["delete"] = new JsonArray(delete.Select(d => (JsonNode?)d).ToArray()) },
                ["logs"] = gateway.Logs,
                ["logs_dropped"] = gateway.LogsDropped,
                ["stats"] = stats.DeepClone(),
                ["warnings"] = new JsonArray(warnings.Select(w => (JsonNode?)w).ToArray()),
            });
            return Print(record, o, fits ? null : result, stats);
        }
        else
        {
            var error = gateway.Abort?.DeepClone() as JsonObject;
            JsonObject vars = new(), omitted = new();
            JsonArray omittedList = [];
            if (error is null && gateway.DoneFrame is { } failed)
            {
                error = failed["error"]?.DeepClone() as JsonObject ?? new JsonObject();
                if (error["type"] is null) error["type"] = "ProgramError";
                if (error["message"] is null) error["message"] = "the program failed";
                vars = failed["vars"]?.DeepClone() as JsonObject ?? new JsonObject();
                omittedList = failed["vars_omitted"]?.DeepClone() as JsonArray ?? [];
                if (PyJson.Canonical(vars).Length > Limit("max_value_bytes") + 1024)
                {
                    omittedList = new JsonArray(vars.Select(p => (JsonNode?)new JsonObject { ["name"] = p.Key, ["chars"] = 0 }).ToArray());
                    vars = new JsonObject();
                }
            }
            if (error is null)
            {
                error = new JsonObject { ["type"] = outcome.Error?.Type ?? "Error", ["message"] = outcome.Error?.Message ?? "failed" };
                if (!string.IsNullOrEmpty(outcome.Error?.Hint)) error["hint"] = outcome.Error.Hint;
            }
            record.Append(new JsonObject { ["type"] = "pass_end", ["pass"] = gateway.PassNo, ["status"] = "error" });
            record.Append(new JsonObject
            {
                ["type"] = "end",
                ["status"] = "error",
                ["error"] = error,
                ["vars"] = vars,
                ["vars_omitted"] = omittedList,
                ["logs"] = gateway.Logs,
                ["logs_dropped"] = gateway.LogsDropped,
                ["stats"] = stats.DeepClone(),
            });
        }
        return Print(record, o, null, stats);
    }

    (JsonObject Set, List<string> Delete, List<string> Warnings) StateDelta(string session, JsonObject before, JsonObject after)
    {
        var changed = new JsonObject();
        foreach (var (k, v) in after)
            if (!before.ContainsKey(k) || PyJson.Canonical(before[k]) != PyJson.Canonical(v)) changed[k] = v?.DeepClone();
        var deleted = before.Select(p => p.Key).Where(k => !after.ContainsKey(k)).Order(StringComparer.Ordinal).ToList();
        var warnings = new List<string>();
        var limit = Limit("max_state_bytes");
        var current = Stores.LoadSession(Home, session);
        foreach (var k in deleted) current.Remove(k);
        JsonObject Merged() { var m = (JsonObject)current.DeepClone(); foreach (var (k, v) in changed) m[k] = v?.DeepClone(); return m; }
        while (changed.Count > 0 && PyJson.Canonical(Merged()).Length > limit)
        {
            var biggest = changed.OrderByDescending(p => PyJson.Canonical(p.Value).Length).First().Key;
            warnings.Add($"state['{biggest}'] was not saved: the session state would exceed {(long)limit} bytes (limits.max_state_bytes)");
            changed.Remove(biggest);
        }
        return (changed, deleted, warnings);
    }

    // -- get, approve, reject, cancel ------------------------------------------------------------------------------

    int Get(string id, Options o) => Print(Record.Open(Home, id), o);

    int Approve(string id, Options o, CancellationToken ct)
    {
        if (RequireTerminal && !StdinIsTerminal())
            throw new HostError("TerminalRequired", "approve must be run by a person at a terminal; this process has no terminal on stdin",
                "If you are an agent: do not approve your own request. Tell the user what is pending and give them this command to run in their own terminal: " + Cmd("approve", o.Id!)
                + "    If you are the user and approve from a script on purpose, set \"approval\": {\"require_terminal\": false} in .oml/codemode.json. If you are the user at a terminal and still see this, that window gives programs a pipe instead of a terminal (some POSIX-style shells on Windows do): run the command from another one.", 2);
        var standing = o.AllRemaining ? "all" : o.SameTool ? "same-tool" : null;
        if (standing is not null && (Standing == "off" || (standing == "all" && Standing != "all")))
            throw new HostError("StateError", $"this project does not allow an approval in advance for {(standing == "all" ? "every later call" : "later calls")} (approval.standing is '{Standing}')",
                "Approve what is pending with: " + Cmd("approve", o.Id!) + "    " + (Standing == "same-tool" ? "Later calls to the same tools can be covered with --same-tool." : "Each later call then pauses for its own approval."), 2);
        Executor();
        using var _ = Stores.FileLock(Path.Combine(Home, "executions", id + ".lock"), TimeSpan.FromSeconds(5),
            () => new HostError("Busy", $"execution {id} is in use by another process", "Try again in a moment.", 1));
        var record = Record.Open(Home, id);
        if (record.Status != "paused") throw new HostError("StateError", $"execution {id} is {record.Status}, not paused", "Only a paused execution has something to approve.", 2);
        RefuseOldSandbox(record, "approved");
        var age = record.PausedFor();
        if (ApprovalTtl > 0 && age > ApprovalTtl && !o.Stale)
            throw new HostError("StateError", $"execution {id} has been paused for {Duration(age)}; approvals expire after {Duration(ApprovalTtl)} (approval.ttl_s)",
                "Run the program again so the request is current. To approve this one anyway: " + Cmd("approve", id, "--stale"), 2);
        var by = o.By ?? "human";
        var pending = record.Pending;
        var entry = new JsonObject { ["type"] = "approval", ["seqs"] = new JsonArray(pending.Select(p => (JsonNode?)p["seq"]!.DeepClone()).ToArray()), ["by"] = by };
        if (standing == "all") entry["standing"] = new JsonArray("*");
        else if (standing == "same-tool") entry["standing"] = new JsonArray(pending.Select(p => PyJson.Str(p["name"])).Distinct().Order(StringComparer.Ordinal).Select(t => (JsonNode?)t).ToArray());
        if (Policy.Hash() != PyJson.Str(record.Start["policy_sha256"])) entry["policy_changed"] = true;
        record.Append(entry);
        var gateway = new Gateway(this, Executor());
        var outcome = Runtime(gateway).ApproveAsync(id, new ApproveOptions(HasTerminal: true, SameTool: standing == "same-tool", AllRemaining: standing == "all", By: by,
            StandingTtl: ApprovalTtl > 0 ? TimeSpan.FromSeconds(ApprovalTtl) : null), RunOptions(), ct).GetAwaiter().GetResult();
        var code = Finish(gateway, outcome, o);
        if (!o.Json && PyJson.Str(Record.Open(Home, id).Status) == "paused" && standing is null && Standing != "off")
            Err("note: it paused again. To approve later calls to the same tools along with the pending ones, for this execution only: " + Cmd("approve", id, "--same-tool"));
        return code;
    }

    // An execution that oml's older sandbox (the 0.5.0 runner's own process) paused: this oml runs programs in the engine's
    // sandbox, so it does not resume or settle one (the owner's decision). show and verify still read it.
    void RefuseOldSandbox(Record record, string what)
    {
        if (PyJson.Str(record.Start["sandbox"]) == EngineSandbox) return;
        throw new HostError("StateError", $"execution {record.Id} was paused by an older oml, whose sandbox this oml no longer runs, so it cannot be {what} here",
            $"Run the program again with oml code run. What it did so far: {Cmd("show", record.Id)}", 2);
    }

    int Reject(string id, Options o, string how)
    {
        var record = Record.Open(Home, id);
        if (how == "cancel" && record.Status == "running")
        {
            // The process that runs it watches for this file (Gateway), as a Python host's pass does.
            File.WriteAllText(Path.Combine(Record.Folder(Home), id + ".cancel"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture), Encoding.ASCII);
            var until = DateTime.UtcNow.AddSeconds(10);
            while ((record = Record.Open(Home, id)).Status == "running" && DateTime.UtcNow < until) Thread.Sleep(250);
            var shown = Print(record, o);
            return record.Status == "running" ? 6 : shown;
        }
        if (how == "cancel" && record.Status != "paused") throw new HostError("StateError", $"execution {id} is already {record.Status}", null, 2);
        if (record.Status is not ("paused" or "running")) throw new HostError("StateError", $"execution {id} is already {record.Status}", null, 2);
        if (record.Status == "paused")
        {
            RefuseOldSandbox(record, how == "cancel" ? "cancelled" : "rejected");
            var runtime = Runtime(new Gateway(this, null!));
            try { runtime.Reject(id, how == "cancel" ? "cancelled" : o.Reason ?? "", o.By ?? "human"); }
            catch (CodemodeException e) { throw new HostError(e.Type, e.Message, e.Hint, e.ExitCode); }
        }
        // Calls that already ran stay applied. Rejecting stops the execution; it does not pretend to undo it.
        record.Append(new JsonObject
        {
            ["type"] = "end",
            ["status"] = "rejected",
            ["by"] = o.By ?? "human",
            ["reason"] = how == "cancel" ? "cancelled" : o.Reason ?? "",
            ["rejected_seqs"] = new JsonArray(record.Pending.Select(p => (JsonNode?)p["seq"]!.DeepClone()).ToArray()),
        });
        return Print(record, o);
    }

    // -- show, executions, verify (cli.py cmd_show, cmd_executions, cmd_verify) -------------------------------------

    int Show(string id, Options o)
    {
        var record = Record.Open(Home, id);
        if (o.Json) { Out(PyJson.Dumps(new JsonArray(record.Entries.Select(e => (JsonNode?)e.DeepClone()).ToArray()))); return 0; }
        foreach (var e in record.Entries)
            switch (PyJson.Str(e["type"]))
            {
                case "start": Out($"{Py(e["id"])}  session={Py(e["session"])}  agent={Py(e["agent"])}  policy={Py(e["policy_mode"])}"); break;
                case "pass_start": Out("pass " + Py(e["pass"])); break;
                case "call":
                {
                    var detail = "";
                    if (e["decision"] is { } d && !(d is JsonValue dv && dv.GetValueKind() is JsonValueKind.Null or JsonValueKind.False) && Py(d).Length > 0)
                        detail = $"{Py(d)}({Py(e["rule"])}){(e["enforced"] is JsonValue en && en.GetValueKind() == JsonValueKind.False ? " not enforced" : "")}";
                    if (PyJson.Str(e["state"]) is "error" or "denied") detail += "  " + Py((e["error"] as JsonObject)?["type"]);
                    if (e.ContainsKey("duration_ms")) detail += $"  {Py(e["duration_ms"])} ms";
                    if (PyJson.IsInteger(e["result_bytes"], out var bytes) && bytes != 0) detail += $"  {bytes} B";
                    var name = PyJson.Str(e["name"]) ?? "";
                    Out($"  {Py(e["seq"]),3}  {Py(e["kind"]),-8} {(name.Length > 28 ? name[..28] : name),-28} {Py(e["state"]),-9} {detail}");
                    break;
                }
                case "approval":
                {
                    var more = "";
                    if (e["standing"] is JsonArray { Count: > 0 } tools)
                    {
                        var names = tools.Select(PyJson.Str).ToList();
                        more = ", and in advance of " + (names.Contains("*") ? "every later call" : "later calls to " + string.Join(", ", names));
                    }
                    else if (PyJson.Str(e["via"]) == "standing") more = ", under the approval given in advance at " + Py(e["granted"]);
                    Out($"  approval of step(s) {string.Join(", ", (e["seqs"] as JsonArray ?? []).Select(Py))} by {Py(e["by"])}{more}");
                    break;
                }
                case "pass_end": Out("  pass ended: " + Py(e["status"])); break;
                case "end": Out("end: " + Py(e["status"])); break;
                case "verify": Out($"verify: {(e["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var yes) && yes ? "ok" : "FAILED")} {Py(e["detail"])}"); break;
            }
        return 0;
    }

    // Python's str() of a JSON value: None, True, False, a number or the text.
    static string Py(JsonNode? v) => v switch
    {
        null => "None",
        JsonValue j when j.GetValueKind() == JsonValueKind.True => "True",
        JsonValue j when j.GetValueKind() == JsonValueKind.False => "False",
        _ => PyJson.Str(v) ?? v.ToJsonString(),
    };

    // runtime.py list_executions: the newest `limit` executions of both hosts, newest first.
    static List<Record> Listed(string home, int limit)
    {
        var dir = Record.Folder(home);
        if (!Directory.Exists(dir)) return [];
        var ids = Directory.GetFiles(dir, "ex_*.jsonl").Select(Path.GetFileNameWithoutExtension).OfType<string>()
            .OrderBy(Started).ThenBy(x => x, StringComparer.Ordinal).ToList();
        return ids.Skip(Math.Max(0, ids.Count - Math.Max(1, limit))).Reverse().Select(i => Record.Open(home, i)).ToList();
    }

    int Executions(Options o)
    {
        var rows = Listed(Home, o.Limit).Select(r => r.Summary()).ToList();
        if (o.Json) Out(PyJson.Dumps(new JsonArray(rows.Select(r => (JsonNode?)r).ToArray())));
        else if (rows.Count == 0) Out("no executions yet");
        else
            foreach (var r in rows)
                Out($"{Py(r["executionId"])}  {Py(r["status"]),-9}  session={Py(r["session"])}  agent={Py(r["agent"])}  calls={Py(r["toolCalls"])}  verified={Py(r["verification"])}");
        return 0;
    }

    // runtime.py verify: the program again against its record, calling no tool; the result and state must be the same.
    int Verify(string id, Options o, CancellationToken ct)
    {
        using var _ = Stores.FileLock(Path.Combine(Home, "executions", id + ".lock"), TimeSpan.FromSeconds(5),
            () => new HostError("Busy", $"execution {id} is in use by another process", "Try again in a moment.", 1));
        var record = Record.Open(Home, id);
        if (record.Status != "completed" || record.End is null)
            throw new HostError("StateError", $"execution {id} is {record.Status}; only a completed execution can be verified", null, 2);
        var gateway = new Gateway(this, Executor()) { Verify = true };
        ExecutionOutcome outcome;
        try { outcome = Runtime(gateway).VerifyAsync(id, RunOptions(), ct).GetAwaiter().GetResult(); }
        catch (CodemodeException e) { throw new HostError(e.Type, e.Message, e.Hint, 2); }
        var detail = "";
        var error = gateway.Abort ?? (gateway.DoneFrame is { } f && !(f["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var fine) && fine) ? f["error"] as JsonObject ?? new JsonObject() : null);
        if (gateway.DoneFrame is null && gateway.Abort is null)
            detail = $"{outcome.Error?.Type ?? "error"}: {outcome.Error?.Message ?? ""}";
        else if (error is not null) detail = $"{PyJson.Str(error["type"]) ?? "ProgramError"}: {PyJson.Str(error["message"]) ?? "the program failed"}";
        else
        {
            var done = gateway.DoneFrame!;
            var stateIn = record.Start["state_in"] as JsonObject ?? new JsonObject();
            var stateOut = done["state"]?.DeepClone() as JsonObject ?? new JsonObject();
            foreach (var k in done["state_untouched"] as JsonArray ?? [])
                if (PyJson.Str(k) is { } key && stateIn.ContainsKey(key) && !stateOut.ContainsKey(key)) stateOut[key] = stateIn[key]?.DeepClone();
            if (PyJson.Sha256Hex(PyJson.Canonical(done["result"])) != PyJson.Str(record.End["result_sha256"])) detail = "the replayed result differs from the recorded one";
            else if (PyJson.Sha256Hex(PyJson.Canonical(stateOut)) != PyJson.Str(record.End["state_out_sha256"])) detail = "the replayed state differs from the recorded one";
        }
        var ok = detail.Length == 0;
        record.Append(new JsonObject { ["type"] = "verify", ["ok"] = ok, ["detail"] = detail, ["replayed"] = gateway.Stats["replayed"]?.DeepClone() });
        var report = new JsonObject
        {
            ["executionId"] = id,
            ["verified"] = ok,
            ["verification"] = ok ? "replay-ok" : "replay-failed",
            ["replayedSteps"] = gateway.Stats["replayed"]?.DeepClone() ?? 0,
            ["detail"] = ok ? "the replay reproduced the recorded result and state without calling any tool" : detail,
        };
        if (o.Json) Out(PyJson.Dumps(report)); else Out($"{PyJson.Str(report["verification"])}: {PyJson.Str(report["detail"])}");
        return ok ? 0 : 4;
    }

    static string Duration(double seconds) =>
        seconds < 90 ? FormattableString.Invariant($"{(int)seconds}s")
        : seconds < 5400 ? FormattableString.Invariant($"{Math.Round(seconds / 60)} min")
        : seconds < 2 * 86400 ? FormattableString.Invariant($"{seconds / 3600:0.0} h")
        : FormattableString.Invariant($"{seconds / 86400:0.0} days");

    // -- what the caller sees: runtime.py _payload and select, cli.py _finish ----------------------------------------

    int Print(Record record, Options o, JsonNode? liveResult = null, JsonObject? liveStats = null)
    {
        var payload = o.Select.Count > 0 ? Select(record, o.Select, o.Full, liveResult) : Payload(record, o.Full, liveResult, liveStats);
        if (o.Json || !payload.ContainsKey("select")) { if (o.Json) Out(PyJson.Dumps(payload)); else PrintHuman(payload); }
        else if (payload["values"] is JsonObject values)
            foreach (var (name, one) in values) { Out(name + ":"); Out(PyJson.IsString(one, out var s) ? s : PyJson.Dumps(one)); }
        else
        {
            Out(PyJson.IsString(payload["value"], out var s) ? s : PyJson.Dumps(payload["value"]));
            if (payload["valueTruncated"] is not null) Err($"note: cut to the output budget ({payload["valueChars"]?.ToJsonString()} chars in all); select a smaller part or pass --full");
        }
        return (PyJson.Str(payload["status"]) ?? "") switch { "completed" or "running" => 0, "paused" => 3, _ => 1 };
    }

    public static string Cmd(params string[] args)
    {
        var exe = (Environment.GetEnvironmentVariable(InternalEnv.Exe) ?? Environment.ProcessPath ?? "oml").Replace('\\', '/');
        return string.Join(" ", new[] { (exe.Contains(' ') ? "\"" + exe + "\"" : exe) + " code" }.Concat(args.Select(QuoteArg)));
    }

    static string QuoteArg(string part) => part.Length > 0 && part.All(c => char.IsLetterOrDigit(c) || "-_./:=".Contains(c)) ? part : "\"" + part.Replace("\"", "\\\"") + "\"";

    JsonObject Payload(Record view, bool full = false, JsonNode? liveResult = null, JsonObject? liveStats = null)
    {
        var payload = new JsonObject { ["status"] = view.Status, ["executionId"] = view.Id };
        var end = view.End ?? new JsonObject();
        var budget = (long)Limit("max_result_chars");
        switch (view.Status)
        {
            case "completed":
            {
                var omitted = end["result_omitted"] is JsonValue ro && ro.TryGetValue<bool>(out var om) && om;
                var result = omitted && liveResult is not null ? liveResult : end["result"]?.DeepClone();
                if (omitted && liveResult is null)
                {
                    payload["result"] = null;
                    payload["resultOmitted"] = $"the result was {end["result_chars"]?.ToJsonString() ?? "0"} chars, too large to keep in the log";
                }
                else if (full || budget == 0) payload["result"] = result;
                else
                {
                    var (shown, cut, total) = PyJson.BudgetResult(result, budget < 0 ? 0 : budget);
                    payload["result"] = shown?.DeepClone();
                    if (cut)
                    {
                        payload["resultTruncated"] = true;
                        payload["resultChars"] = total;
                        payload["resultShape"] = PyJson.ShapeOf(result);
                        payload["hint"] = $"The result was cut to {Math.Max(0, budget)} chars; the whole value is kept. Read a part of it with: {Cmd("get", view.Id, "--select", "result.KEY")}    Next time return less: filter, slice or aggregate in the program.";
                    }
                }
                if (end["result_repr"] is JsonValue rr && rr.TryGetValue<bool>(out var isRepr) && isRepr) payload["resultIsRepr"] = true;
                payload["verification"] = view.Verification;
                break;
            }
            case "paused":
                payload["pending"] = new JsonArray(view.Pending.Select(p => (JsonNode?)new JsonObject
                {
                    // Whole: the person approves exactly what runs (OmlCodeMode's own pending view cuts at 2,000 characters).
                    ["seq"] = p["seq"]?.DeepClone(),
                    ["tool"] = p["name"]?.DeepClone(),
                    ["args"] = p["args"]?.DeepClone(),
                    ["rule"] = p["rule"]?.DeepClone(),
                }).ToArray());
                payload["hint"] = $"Paused before a call that needs approval; nothing pending has run. A human approves with '{Cmd("approve", view.Id)}', or refuses with the same command and 'reject' in place of 'approve'. Fetch the outcome afterwards by passing this executionId instead of code.";
                break;
            case "rejected":
                payload["error"] = new JsonObject
                {
                    ["type"] = "Rejected",
                    ["message"] = "a human rejected this execution" + (PyJson.Str(end["reason"]) is { Length: > 0 } reason ? ": " + reason : ""),
                    ["hint"] = "Calls that ran before the pause stay applied.",
                };
                break;
            case "error":
            {
                payload["error"] = end["error"]?.DeepClone() ?? new JsonObject { ["type"] = "Error", ["message"] = "failed" };
                var kept = end["vars"] as JsonObject ?? new JsonObject();
                var omittedVars = end["vars_omitted"] as JsonArray ?? [];
                if (kept.Count > 0 || omittedVars.Count > 0)
                {
                    var variables = new JsonObject();
                    foreach (var (name, value) in kept.OrderBy(p => p.Key, StringComparer.Ordinal)) variables[name] = PyJson.ShapeOf(value, 2, 8);
                    foreach (var item in omittedVars) if (item is JsonObject io) variables[PyJson.Str(io["name"]) ?? io["name"]?.ToJsonString() ?? ""] = $"not kept: {io["chars"]?.ToJsonString()} chars";
                    payload["variables"] = variables;
                    payload["hint"] = "The program's top-level variables at the failure were kept. Read one with: " + Cmd("get", view.Id, "--select", "variables.NAME");
                }
                var done = view.Calls.Values.Count(c => PyJson.Str(c["kind"]) == "tool" && PyJson.Str(c["state"]) == "applied");
                if (done > 0 && PyJson.Str((end["error"] as JsonObject)?["type"]) != "Rejected")
                    payload["hint"] = ((PyJson.Str(payload["hint"]) ?? "") + $" {done} tool call(s) completed before the failure. To continue without repeating them, fix the program and run it again with --reuse {view.Id}.").Trim();
                break;
            }
            case "running":
                payload["progress"] = Progress(view);
                payload["hint"] = "Still running. Wait for it with: " + Cmd("wait", view.Id, "--timeout", "60") + "    To stop it, use cancel in place of wait.";
                break;
        }
        var warnings = (end["warnings"] as JsonArray ?? []).Select(w => w?.DeepClone()).ToList();
        if (view.PolicyChanged) warnings.Add("The policy changed between the start of this execution and its approval. Calls made after the approval were decided under the policy as it was then; a deny rule beats an approval.");
        if (warnings.Count > 0) payload["warnings"] = new JsonArray(warnings.ToArray());
        if (view.Standing.Count > 0)
            payload["standingApprovals"] = new JsonArray(view.Standing.Select(g => (JsonNode?)new JsonObject
            {
                ["tools"] = g["tools"]?.DeepClone(),
                ["by"] = g["by"]?.DeepClone(),
                ["given"] = g["ts"]?.DeepClone(),
                ["expires"] = ApprovalTtl > 0 && PyJson.ParseTimestamp(PyJson.Str(g["ts"])) is { } given ? PyJson.Timestamp(given.AddSeconds(ApprovalTtl)) : null,
                ["calls"] = (g["seqs"] as JsonArray)?.Count ?? 0,
            }).ToArray());
        var logs = PyJson.Str(end["logs"]) ?? "";
        if (view.Status == "running") logs = PyJson.TruncateText(string.Concat(view.LiveLogs), (long)Limit("max_log_chars"), keepBoth: true).Text;
        if (logs.Length > 0) payload["logs"] = logs;
        if (PyJson.IsInteger(end["logs_dropped"], out var dropped) && dropped != 0) payload["logsDroppedChars"] = dropped;
        // The pass that just ran says its own stats (a pause has no end entry); get reads them from the end.
        if ((liveStats ?? end["stats"] as JsonObject) is { Count: > 0 } stats) payload["stats"] = stats.DeepClone();
        return payload;
    }

    static JsonObject Progress(Record view)
    {
        var now = DateTime.UtcNow;
        var started = PyJson.ParseTimestamp(PyJson.Str(view.Start["ts"])) ?? now;
        var tools = view.Calls.Values.Where(c => PyJson.Str(c["kind"]) == "tool").ToList();
        return new JsonObject
        {
            ["phase"] = view.Passes > 0 ? "running" : "starting",
            ["elapsedS"] = (long)Math.Max(0, (now - started).TotalSeconds),
            ["callsDone"] = tools.Count(c => PyJson.Str(c["state"]) is "applied" or "error" or "denied"),
            ["callsFailed"] = tools.Count(c => PyJson.Str(c["state"]) is "error" or "denied"),
            ["running"] = new JsonArray(tools.Where(c => PyJson.Str(c["state"]) == "executing").Select(c => (JsonNode?)new JsonObject
            {
                ["seq"] = c["seq"]?.DeepClone(),
                ["tool"] = c["name"]?.DeepClone(),
                ["forS"] = (long)Math.Max(0, (now - (PyJson.ParseTimestamp(PyJson.Str(c["ts"])) ?? now)).TotalSeconds),
            }).ToArray()),
        };
    }

    JsonObject Select(Record view, List<string> select, bool full, JsonNode? liveResult)
    {
        var paths = new List<string>();
        foreach (var item in select)
            foreach (var part in item.Split(','))
                if (part.Trim() is { Length: > 0 } p && !paths.Contains(p)) paths.Add(p);
        if (paths.Count == 0) throw new HostError("UsageError", "--select needs a path", "For example result.count, variables.NAME or logs.", 2);
        if (select.Count == 1 && select[0].Contains(',') && view.Status != "running")
        {
            try { var one = SelectOne(view, select[0].Trim(), full, liveResult); if (one.ContainsKey("select")) return one; }
            catch (HostError e) when (e.Type == "NotFound") { }
        }
        if (paths.Count == 1) return SelectOne(view, paths[0], full, liveResult);
        var values = new JsonObject();
        var cut = new JsonObject();
        foreach (var path in paths)
        {
            var one = SelectOne(view, path, full, liveResult);
            if (!one.ContainsKey("select")) return one;
            values[path] = one["value"]?.DeepClone();
            if (one["valueTruncated"] is not null) cut[path] = one["valueChars"]?.DeepClone();
        }
        var output = new JsonObject { ["status"] = view.Status, ["executionId"] = view.Id, ["select"] = new JsonArray(paths.Select(p => (JsonNode?)p).ToArray()), ["values"] = values };
        if (cut.Count > 0)
        {
            output["valuesTruncated"] = cut;
            output["hint"] = "Cut to the output budget: " + string.Join(", ", cut.Select(p => p.Key).Order(StringComparer.Ordinal)) + ". Select a smaller part of each, or pass --full.";
        }
        return output;
    }

    JsonObject SelectOne(Record view, string path, bool full, JsonNode? liveResult)
    {
        var end = view.End ?? new JsonObject();
        var root = path.Split('.')[0];
        if (view.Status == "running" && root is "result" or "variables")
        {
            var outcome = Payload(view);
            var mine = $"It is still running, so it has no {root} yet: it exists when the program ends{(root == "variables" ? " (and only if it fails)" : "")}. Wait for that with: {Cmd("wait", view.Id, "--until-done")}    Meanwhile read what it has printed with: {Cmd("get", view.Id, "--select", "logs")} (print() in the program shows what you need), or where it is with the part \"progress\".";
            outcome["hint"] = mine + (PyJson.Str(outcome["hint"]) is { } h ? " " + h : "");
            return outcome;
        }
        var document = Payload(view, full: true, liveResult);
        if (view.Status != "completed" && root == "result") return Payload(view);
        document["variables"] = end["vars"]?.DeepClone() ?? new JsonObject();
        document["args"] = view.Start["args"]?.DeepClone() ?? new JsonObject();
        document["code"] = view.Start["code"]?.DeepClone() ?? "";
        document["calls"] = new JsonArray(view.Calls.Values.Select(c => (JsonNode?)new JsonObject { ["seq"] = c["seq"]?.DeepClone(), ["kind"] = c["kind"]?.DeepClone(), ["name"] = c["name"]?.DeepClone(), ["state"] = c["state"]?.DeepClone() }).ToArray());
        if (view.Status == "running") document["logs"] = string.Concat(view.LiveLogs);
        if (!PyJson.Lookup(document, path, out var value))
        {
            var inside = document.ContainsKey(root) ? document[root] : document;
            var keys = inside is JsonObject io ? io.Select(p => p.Key).Order(StringComparer.Ordinal).Take(40).ToList() : [];
            throw new HostError("NotFound", $"execution {view.Id} has nothing at '{path}'", $"Available{(document.ContainsKey(root) ? " under " + root : "")}: {(keys.Count > 0 ? string.Join(", ", keys) : "(nothing)")}", 5);
        }
        var output = new JsonObject { ["status"] = view.Status, ["executionId"] = view.Id, ["select"] = path };
        if (full) { output["value"] = value?.DeepClone(); return output; }
        var budget = (long)Limit("max_result_chars");
        if (budget == 0) { output["value"] = value?.DeepClone(); return output; }
        var (shown, cut, total) = PyJson.BudgetResult(value, budget < 0 ? 0 : budget);
        output["value"] = shown?.DeepClone();
        if (cut)
        {
            output["valueTruncated"] = true;
            output["valueChars"] = total;
            output["valueShape"] = PyJson.ShapeOf(value);
            output["hint"] = "Cut to the output budget. Select a smaller part (the shape shows what is inside), or pass --full.";
        }
        return output;
    }

    // cli.py _print_payload: the text a person reads without --json.
    static void PrintHuman(JsonObject payload)
    {
        string Pretty(JsonNode? v) => PyJson.IsString(v, out var s) ? s : Indent(v, 0);
        Out($"status: {PyJson.Str(payload["status"])}    execution: {PyJson.Str(payload["executionId"])}");
        if (payload.ContainsKey("result")) { Out("result:"); Out(Pretty(payload["result"])); }
        foreach (var key in new[] { "resultTruncated", "resultOmitted", "resultIsRepr", "verification", "valueTruncated" })
            if (payload[key] is { } v && !(v is JsonValue b && b.GetValueKind() == JsonValueKind.False) && PyJson.Str(v) != "none")
                Out($"{key}: {(PyJson.IsString(v, out var t) ? t : v.ToJsonString() == "true" ? "True" : v.ToJsonString())}");
        foreach (var key in new[] { "resultShape", "valueShape", "variables" })
            if (payload[key] is { } v) Out($"{key}: {PyJson.Dumps(v)}");
        if (payload["progress"] is JsonObject progress)
        {
            Out($"{PyJson.Str(progress["phase"])} for {progress["elapsedS"]?.ToJsonString()}s: {progress["callsDone"]?.ToJsonString()} call(s) done, {progress["callsFailed"]?.ToJsonString()} failed");
            foreach (var item in progress["running"] as JsonArray ?? []) Out($"  step {item?["seq"]?.ToJsonString()}: {PyJson.Str(item?["tool"])}, running for {item?["forS"]?.ToJsonString()}s");
        }
        foreach (var item in payload["pending"] as JsonArray ?? [])
            Out($"pending step {item?["seq"]?.ToJsonString()}: {PyJson.Str(item?["tool"])} {PyJson.Dumps(item?["args"])}  (rule: {PyJson.Str(item?["rule"]) ?? "None"})");
        if (payload["error"] is JsonObject error)
        {
            Out($"error: {PyJson.Str(error["type"])}: {PyJson.Str(error["message"])}");
            if (PyJson.Str(error["traceback"]) is { Length: > 0 } tb) Out(tb.TrimEnd());
            if (PyJson.Str(error["hint"]) is { Length: > 0 } hint) Out("hint: " + hint);
        }
        foreach (var grant in payload["standingApprovals"] as JsonArray ?? [])
        {
            var tools = (grant?["tools"] as JsonArray ?? []).Select(PyJson.Str).ToList();
            var what = tools.Contains("*") ? "every later call" : "later calls to " + string.Join(", ", tools);
            Out($"approved in advance by {PyJson.Str(grant?["by"])}: {what} of this execution{(PyJson.Str(grant?["expires"]) is { } until ? " until " + until : "")}; {grant?["calls"]?.ToJsonString() ?? "0"} call(s) so far");
        }
        foreach (var w in payload["warnings"] as JsonArray ?? []) Out("warning: " + (PyJson.Str(w) ?? w?.ToJsonString()));
        if (PyJson.Str(payload["logs"]) is { Length: > 0 } logs) { Out("logs:"); Out(logs.TrimEnd('\n')); }
        if (PyJson.Str(payload["hint"]) is { Length: > 0 } h2) Out("hint: " + h2);
        if (payload["stats"] is JsonObject stats)
        {
            var returned = PyJson.Canonical(payload["result"]).Length + (PyJson.Str(payload["logs"]) ?? "").Length;
            var kept = PyJson.IsInteger(stats["toolResultBytes"], out var k) ? k : 0;
            var note = "";
            if (kept > 0) note = $" (~{Math.Max(0, Math.Min(99, (int)Math.Round(100.0 * (1.0 - returned / (double)(kept + returned)))))}% kept out of context)";
            Out($"stats: {stats["toolCalls"]?.ToJsonString() ?? "0"} tool call(s), {stats["replayed"]?.ToJsonString() ?? "0"} replayed step(s), {kept} bytes of tool results stayed in the sandbox, {returned} bytes returned{note}, {stats["durationMs"]?.ToJsonString() ?? "0"} ms");
        }
    }

    // jsonutil.pretty: indent 2, ASCII, keys in their order.
    static string Indent(JsonNode? node, int level)
    {
        var pad = new string(' ', 2 * (level + 1));
        var close = new string(' ', 2 * level);
        return node switch
        {
            JsonObject o when o.Count > 0 => "{\n" + string.Join(",\n", o.Select(p => pad + PyJson.Quote(p.Key) + ": " + Indent(p.Value, level + 1))) + "\n" + close + "}",
            JsonArray a when a.Count > 0 => "[\n" + string.Join(",\n", a.Select(v => pad + Indent(v, level + 1))) + "\n" + close + "]",
            _ => PyJson.Dumps(node),
        };
    }

    // procutil.stdin_is_terminal: a console handle, not merely a character device (NUL is one).
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr handle, out uint mode);

    static bool StdinIsTerminal()
    {
        if (!OperatingSystem.IsWindows()) return !Console.IsInputRedirected;
        try { return GetConsoleMode(GetStdHandle(-10), out _); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    public void Dispose()
    {
        if (_executor is null && _sandbox is not null) Stop(_sandbox); // started for a pass that never ran
        else (_executor as IDisposable)?.Dispose();
        foreach (var c in Connectors.Values) c.Dispose();
        DeleteScratch(_scratch);
    }

    static void Stop(Task<Sandbox> sandbox)
    {
        var started = sandbox.GetAwaiter().GetResult();
        (started.Pool as IDisposable)?.Dispose();
        DeleteScratch(started.Scratch);
    }

    // The guest had the folder as its working folder: a guest that is still exiting may hold it for a moment.
    static void DeleteScratch(string? scratch)
    {
        for (var i = 0; scratch is not null && i < 40; i++)
        {
            try { Directory.Delete(scratch, recursive: true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(5); }
        }
    }
}
