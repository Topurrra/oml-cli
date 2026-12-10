using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using OmlCli.Menu;
using OmlCli.Shared.Search;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Sandbox;

namespace OmlCli.CodeHost;

// One pass of one execution, between the Python sandbox and OmlCodeMode's runtime: the ISandboxExecutor the runtime
// runs a program with. The sandbox is the engine's own: its executor (Host.Executor: WarmSandboxPool) starts
// codemode/engine/sandbox_runner.py and speaks NDJSON v1 with it, and the program runs on the engine's guest API. oml's
// guest helper (codemode/engine/oml_guest.py, loaded by the engine like oml's helper modules) runs it the way
// oml programs run (see the helper's header), so programs and records stay as they were. Bridge answers the guest:
// tool calls arrive as the engine's call (one) or call_batch (parallel: one outcome per call), the program's typed args and their text as the
// engine's args and run context, and oml's own requests as reserved calls: $oml.job (the program, state, project root),
// $oml.req (search / describe / catalog / snippet / step / step_set / state_get, answered and recorded as before),
// $oml.out (the outcome: the done frame oml has always recorded) and $oml.sources (helper sources for a traceback).
// Printed output arrives as the engine's log frames; the engine's own report (notes about typed --arg numbers) is merged
// into the outcome.
//
// Every tool call goes through the runtime's gateway (CallBatchAsync), in order, so OmlCodeMode decides replay, pauses
// for approval, writes its hash-chained log, times each call out and runs a batch side by side, one outcome per call.
// The policy (OmlPolicy: OmlCodeMode's PolicyEngine on the config's rules, with observe mode, the tool's second name and
// oml's own record of approvals and standing grants), steps, state and the catalog are decided here, before the call
// reaches the runtime, and the decision travels in the tool path the runtime sees: "oml.gated!ask". The runtime's
// engine has exactly three rules for that suffix (Host.Engine), so its pause is oml's decision, never its own guess.
internal sealed class Gateway : ISandboxExecutor
{
    const int LazyStateThreshold = 8192;
    const string DivergenceHint = "A resumed execution runs the program again and must make the same requests in the same order. Wrap anything that changes between runs (time, randomness, file listings) in step(name, fn).";

    const string EngineProgram = "helpers._oml.main()"; // what the engine's runner runs: oml's helper runs the real program

    readonly Host _host;
    readonly ISandboxExecutor _executor;
    public Record? Record { get; private set; }
    public JsonObject? StartEntry { get; init; }    // the first pass writes it once the runtime named the execution
    public bool Verify { get; init; }               // `oml code verify`: every request must be in the record
    public string? ExecutionId { get; private set; }

    // What the pass found: read by Host after the runtime returns.
    public int PassNo { get; private set; }
    public JsonObject? DoneFrame { get; private set; }
    public JsonObject? Abort { get; private set; }
    public List<int> Pending { get; } = [];
    public string Logs { get; private set; } = "";
    public long LogsDropped { get; private set; }
    public JsonObject Stats { get; } = new();
    readonly Stopwatch _watch = new();

    int _seq, _toolCalls, _replayed;
    long _resultBytes;
    readonly Dictionary<int, (string Name, string Fp)> _openSteps = [];
    JsonObject _stateIn = new();
    DateTime _deadline;
    readonly StringBuilder _logs = new();

    public Gateway(Host host, ISandboxExecutor executor) { _host = host; _executor = executor; }

    sealed class AbortPass(string type, string message, string? hint = null) : Exception(message)
    {
        public JsonObject Error()
        {
            var e = new JsonObject { ["type"] = type, ["message"] = Message };
            if (!string.IsNullOrEmpty(hint)) e["hint"] = hint;
            return e;
        }
    }

    public async Task<SandboxRunResult> ExecuteAsync(string code, IHostGateway gateway, CancellationToken ct = default)
    {
        _watch.Start();
        // The runtime names the execution (IHostGateway.ExecutionId). Its PassNumber is not used: it counts one pass per
        // approved call, not per approval (feedback.md), so the pass number comes from oml's own record.
        ExecutionId = gateway.ExecutionId;
        Record = Record.Open(_host.Home, ExecutionId);
        if (StartEntry is not null && Record.Entries.Count == 0) { StartEntry["id"] = ExecutionId; Record.Append(StartEntry); }
        PassNo = Record.Passes + 1;
        if (!Verify) Record.Append(new JsonObject { ["type"] = "pass_start", ["pass"] = PassNo, ["pid"] = Environment.ProcessId });
        var start = Record.Start;
        _stateIn = start["state_in"] as JsonObject ?? new JsonObject();
        _deadline = DateTime.UtcNow.AddSeconds(_host.Limit("timeout_s"));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(Math.Max(0.1, _host.Limit("timeout_s"))));
        // `oml code cancel` from another process asks with a file (records.py request_cancel); every pass watches it.
        var cancelFile = Path.Combine(Record.Folder(_host.Home), ExecutionId + ".cancel");
        try { File.Delete(cancelFile); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var cancelled = false;
        using var watching = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!watching.IsCancellationRequested)
            {
                try { await Task.Delay(500, watching.Token); } catch (OperationCanceledException) { return; }
                if (File.Exists(cancelFile)) { cancelled = true; limit.Cancel(); return; }
            }
        });
        try
        {
            var bridge = new Bridge(this, gateway, Job(code), start);
            var running = _executor.ExecuteAsync(EngineProgram, bridge, limit.Token);
            SandboxRunResult? run = null;
            // The outcome is complete when the guest has handed it over ($oml.out; printed output was flushed before
            // it). What the executor does after that (the guest's own exit and the wait for it, now short in the engine)
            // does not hold up the answer: waiting for it anyway measured 2-3 ms slower a run (medians of 11, engine
            // f52b9a1). The guest is in the executor's kill-on-close job, so no process outlives the run either way. Only
            // a run whose report is wanted (typed --arg notes) waits for the guest's done frame.
            if (bridge.RunContextJson is null && await Task.WhenAny(running, _outcome.Task) != running)
                _ = running.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            else run = await running;
            if (bridge.Failure is { } failure) throw failure;
            limit.Token.ThrowIfCancellationRequested();
            if (DoneFrame is null) throw Lost(run!);
            MergeReport(run?.ReportJson);
        }
        catch (AbortPass abort) { Abort = abort.Error(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Abort = cancelled ? new AbortPass("Cancelled", "the execution was cancelled").Error()
                : new AbortPass("Timeout", $"the program ran longer than {_host.Limit("timeout_s"):0.###}s (limits.timeout_s)", "Do less in one program, or raise limits.timeout_s.").Error();
        }
        finally
        {
            watching.Cancel();
            try { File.Delete(cancelFile); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Finish();
        }
        if (Abort is not null)
            return new SandboxRunResult(false, null, Logs, new ExecutionError(PyJson.Str(Abort["type"]) ?? "Error", PyJson.Str(Abort["message"]) ?? "", PyJson.Str(Abort["hint"])));
        if (DoneFrame!["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var fine) && !fine)
        {
            var error = DoneFrame["error"] as JsonObject ?? new JsonObject();
            return new SandboxRunResult(false, null, Logs, new ExecutionError(PyJson.Str(error["type"]) ?? "ProgramError", PyJson.Str(error["message"]) ?? "the program failed", PyJson.Str(error["hint"]), PyJson.Str(error["traceback"])));
        }
        return new SandboxRunResult(true, PyJson.Canonical(DoneFrame["result"]), Logs);
    }

    // What oml's guest helper asks for at the start ($oml.job): the program, the session's state (keys over 8 KB stay
    // here until the program reads one), the project root and the budget for a failed program's variables. The args
    // and helper modules travel the engine's way (Bridge.ArgsJson, RunContextJson, Helpers).
    JsonObject Job(string code)
    {
        var inline = new JsonObject();
        var lazy = new List<string>();
        foreach (var (k, v) in _stateIn)
            if (PyJson.Canonical(v).Length > LazyStateThreshold) lazy.Add(k); else inline[k] = v?.DeepClone();
        lazy.Sort(StringComparer.Ordinal);
        return new JsonObject
        {
            ["code"] = code,
            ["state"] = inline,
            ["state_lazy"] = new JsonArray(lazy.Select(k => (JsonNode?)k).ToArray()),
            ["project_root"] = PyJson.Str(Record!.Start["project_root"]) ?? "",
            ["vars_budget"] = (long)_host.Limit("max_value_bytes"),
        };
    }

    // The engine's report (the notes about numbers typed with --arg) goes after oml's own notes, as the 0.5.0 runner
    // listed them.
    void MergeReport(string? reportJson)
    {
        if (string.IsNullOrEmpty(reportJson) || DoneFrame is null || DoneFrame["ok"] is not JsonValue ok || !ok.TryGetValue<bool>(out var fine) || !fine) return;
        if (PyJson.Parse(reportJson) is not JsonObject report || report["notes"] is not JsonArray more || more.Count == 0) return;
        if (DoneFrame["notes"] is not JsonArray notes) DoneFrame["notes"] = notes = [];
        foreach (var note in more) notes.Add(note?.DeepClone());
    }

    // The engine's sandbox ended without oml's done frame: the reason in the words oml used before.
    AbortPass Lost(SandboxRunResult run)
    {
        var error = run.Error;
        switch (error?.Type)
        {
            case "ExecutorStartFailed" or "SandboxIsolationUnavailable":
                return new AbortPass("ExecutorStartFailed", "could not start the sandbox: " + error.Message,
                    error.Hint ?? "Check that the Python oml found runs (oml code doctor), or install Python 3.9 or newer so that py -3, python or python3 runs it.");
            case "SandboxCrashed":
            {
                // The engine puts the exit code and the end of the sandbox's stderr in the message; oml shows the stderr in the logs.
                var message = error.Message;
                var code = System.Text.RegularExpressions.Regex.Match(message, @" Guest exit code (-?\d+)");
                var stderr = message.IndexOf(" Guest stderr: ", StringComparison.Ordinal);
                if (stderr >= 0) _logs.Append("\n[sandbox stderr]\n" + message[(stderr + 15)..].Trim() + "\n");
                return new AbortPass("SandboxCrashed", $"the sandbox process exited{(code.Success ? $" (code {code.Groups[1].Value})" : "")} before it finished", "See the logs for its stderr.");
            }
            case null:
                return new AbortPass("ProtocolError", "the sandbox ended without the program's outcome", "Run oml code doctor: codemode/engine/oml_guest.py must be next to the engine's sandbox_runner.py.");
            default:
                return new AbortPass(error.Type, error.Message, error.Hint);
        }
    }

    // One request of the 0.5.0 program library, answered as the 0.5.0 runner's host answered it.
    async Task<JsonObject> Dispatch(JsonObject frame, IHostGateway gateway, CancellationToken ct)
    {
        var op = PyJson.Str(frame["op"]);
        return op switch
        {
            "call" => await OnCall(frame, gateway, ct),
            "search" => OnSearch(frame),
            "describe" => OnDescribe(frame),
            "catalog" => Simple("catalog", PyJson.Str(frame["namespace"]) ?? "*",
                PyJson.Str(frame["namespace"]) is { } ns ? new JsonObject { ["namespace"] = ns } : null, () => _host.Catalog.List(PyJson.Str(frame["namespace"]))),
            "snippet" => Simple("snippet", PyJson.Str(frame["name"]) ?? "", null,
                () => new JsonObject { ["code"] = Stores.GetSnippet(_host.Home, PyJson.Str(frame["name"]) ?? "")["code"]?.DeepClone() }),
            "state_get" => Simple("state_get", PyJson.Str(frame["key"]) ?? "", null, () => _stateIn[PyJson.Str(frame["key"]) ?? ""]?.DeepClone()),
            "step" => OnStep(frame),
            "step_set" => OnStepSet(frame),
            _ => throw new AbortPass("ProtocolError", $"the sandbox sent an unknown request '{op}'"),
        };
    }

    void OnDone(JsonObject frame)
    {
        DoneFrame = frame;
        var recorded = Record!.Calls.Count == 0 ? 0 : Record.Calls.Keys.Max();
        if (Verify && frame["ok"] is JsonValue okFrame && okFrame.TryGetValue<bool>(out var completed) && completed && _seq != recorded)
            throw new AbortPass("VerifyMismatch", $"the log has {recorded} steps but the replay made {_seq}", DivergenceHint);
        _outcome.TrySetResult();
    }

    readonly TaskCompletionSource _outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // What the engine's executor sees as the host. Tool calls come as the engine's call (oml's call) or call_batch (oml's
    // parallel) and get one outcome per call; oml's own requests come as reserved calls. The engine runner's own
    // search at start gets an empty catalog, so it makes no namespace proxies (oml programs use tools.ns.tool), and its
    // describe finds nothing (oml's describe is a request). A failure decided here ends the pass: the executor turns any
    // exception into a crash, so the reason is kept in Failure.
    sealed class Bridge(Gateway owner, IHostGateway runtime, JsonObject job, JsonObject start) : IHostGateway
    {
        public AbortPass? Failure { get; private set; }
        public string ExecutionId => runtime.ExecutionId;
        public int PassNumber => runtime.PassNumber;
        public IReadOnlyList<GuestHelper> Helpers => owner._host.GuestHelpers(start);
        public string ArgsJson => start["args"] is JsonObject args ? PyJson.Dumps(args, compact: true) : "{}";

        // Numbers typed with --arg keep their text (the engine's ArgInt/ArgFloat), and the notes about them come back in
        // the report. Only a run with such numbers has a context, so a plain run compiles none of the engine's lib.
        public string? RunContextJson => start["args_text"] is JsonObject { Count: > 0 } typed
            ? PyJson.Dumps(new JsonObject { ["at"] = typed.DeepClone(), ["notes"] = true }, compact: true)
            : null;

        public async Task<string> CallToolAsync(string toolPath, string argsJson, CancellationToken ct = default)
        {
            try
            {
                switch (toolPath)
                {
                    case "$oml.job":
                        return PyJson.Dumps(job, compact: true);
                    case "$oml.req":
                    {
                        var frame = PyJson.Parse(argsJson) as JsonObject ?? throw new AbortPass("ProtocolError", "the sandbox sent a request that is not an object");
                        return PyJson.Dumps(await owner.Dispatch(frame, runtime, ct), compact: true);
                    }
                    case "$oml.out":
                        owner.OnDone(PyJson.Parse(argsJson) as JsonObject ?? throw new AbortPass("ProtocolError", "the sandbox sent an outcome that is not an object"));
                        return "null";
                    case "$oml.sources":
                        return PyJson.Dumps(owner._host.HelpersOf(start), compact: true);
                    default:
                        if (toolPath.StartsWith('$'))
                            throw new ToolFailureException("UnknownTool", $"'{toolPath}' is not part of oml's program API", "Use search('words') to find a tool.");
                        // The engine's call(): oml's call() uses it for one call, and it takes the batch path for one call.
                        var outcome = (await CallBatchAsync([(toolPath, argsJson)], ct))[0];
                        if (outcome.Ok) return outcome.ResultJson ?? "null";
                        throw new ToolFailureException(outcome.Error?.Type ?? "ToolError", outcome.Error?.Message ?? "", outcome.Error?.Hint);
                }
            }
            catch (AbortPass abort) { Failure = abort; throw; }
        }

        public async Task<BatchCallOutcome[]> CallBatchAsync(IReadOnlyList<(string ToolPath, string ArgsJson)> calls, CancellationToken ct = default)
        {
            try
            {
                var batch = new JsonArray();
                foreach (var (path, args) in calls)
                    batch.Add(new JsonObject { ["tool"] = path, ["args"] = PyJson.Parse(args) as JsonObject ?? new JsonObject() });
                var reply = await owner.Dispatch(new JsonObject { ["op"] = "call", ["calls"] = batch }, runtime, ct);
                // A batch refused as a whole (over limits.max_calls) is every call's error; oml's parallel raises it.
                var results = reply["results"] as JsonArray ?? new JsonArray(calls.Select(_ => (JsonNode?)reply.DeepClone()).ToArray());
                return results.Select(r => r is JsonObject o && o["ok"] is JsonValue v && v.TryGetValue<bool>(out var ok) && ok
                        ? new BatchCallOutcome(true, PyJson.Dumps(o["value"], compact: true))
                        : new BatchCallOutcome(false, null, ErrorOf((r as JsonObject)?["error"] as JsonObject))).ToArray();
            }
            catch (AbortPass abort) { Failure = abort; throw; }
        }

        static ExecutionError ErrorOf(JsonObject? e) =>
            new(PyJson.Str(e?["type"]) ?? "ToolError", PyJson.Str(e?["message"]) ?? "", PyJson.Str(e?["hint"]));

        public IReadOnlyList<ToolDescriptor> SearchTools(string query, string? ns = null, int limit = 20) => [];
        public ToolDescriptor? DescribeTool(string target) => null;
        public void Log(string message) => owner._logs.Append(message);
    }

    void Finish()
    {
        var text = _logs.ToString();
        var budget = (long)_host.Limit("max_log_chars");
        // BoundedLog: a quarter from the start, the rest from the end, with a count of what fell out between.
        if (text.Length > budget)
        {
            var head = (int)(budget / 4);
            var tail = (int)(budget - head);
            LogsDropped = text.Length - budget;
            Logs = text[..head] + $"\n[... {LogsDropped} chars dropped ...]\n" + (tail > 0 ? text[^tail..] : "");
        }
        else Logs = text;
        Stats["toolCalls"] = _toolCalls;
        Stats["replayed"] = _replayed;
        Stats["toolResultBytes"] = _resultBytes;
        Stats["durationMs"] = (long)_watch.Elapsed.TotalMilliseconds;
    }

    // -- replay and recording, as engine.py: every request gets the next sequence number ---------------------------

    (int Seq, string Fp, JsonObject? Rec) Next(string kind, string name, JsonNode? args)
    {
        _seq++;
        var fp = PyJson.Fingerprint(kind, name, args);
        Record!.Calls.TryGetValue(_seq, out var rec);
        if (rec is not null && PyJson.Str(rec["fp"]) != fp)
        {
            var same = PyJson.Str(rec["kind"]) == kind && PyJson.Str(rec["name"]) == name;
            throw new AbortPass("ReplayDivergence", $"at step {_seq} the log has {PyJson.Str(rec["kind"])} '{PyJson.Str(rec["name"])}' but the program now asks for {kind} '{name}'{(same ? " with different arguments" : "")}", DivergenceHint);
        }
        if (rec is null && Verify) throw new AbortPass("VerifyMismatch", $"the program asked for {kind} '{name}' at step {_seq}, which is not in the log", DivergenceHint);
        return (_seq, fp, rec);
    }

    JsonObject Append(int seq, string kind, string name, JsonNode? args, string fp, JsonObject extra)
    {
        var entry = new JsonObject { ["type"] = "call", ["seq"] = seq, ["pass"] = PassNo, ["kind"] = kind, ["name"] = name, ["args"] = args?.DeepClone(), ["fp"] = fp };
        foreach (var (k, v) in extra.ToList()) { extra.Remove(k); entry[k] = v; }
        return Record!.Append(entry);
    }

    static JsonObject Reply(JsonObject rec) => PyJson.Str(rec["state"]) == "applied"
        ? new JsonObject { ["ok"] = true, ["value"] = rec["result"]?.DeepClone() }
        : new JsonObject { ["ok"] = false, ["error"] = rec["error"]?.DeepClone() ?? new JsonObject { ["type"] = "ToolError", ["message"] = "failed" } };

    long Size(JsonNode? value, string what)
    {
        var size = PyJson.Canonical(value).Length;
        var limit = (long)_host.Limit("max_value_bytes");
        if (size > limit)
            throw new ToolFail("ValueTooLarge", $"{what} is {size} bytes; the limit is {limit} (limits.max_value_bytes). Ask for less: filter, paginate or summarise at the source.");
        return size;
    }

    internal sealed class ToolFail(string type, string message, string? hint = null) : Exception(message)
    {
        public string Type { get; } = type;
        public JsonObject Error()
        {
            var e = new JsonObject { ["type"] = Type, ["message"] = Message };
            if (!string.IsNullOrEmpty(hint)) e["hint"] = hint;
            return e;
        }
    }

    JsonObject Simple(string kind, string name, JsonNode? args, Func<JsonNode?> compute)
    {
        var (seq, fp, rec) = Next(kind, name, args);
        if (rec is not null) { _replayed++; return Reply(rec); }
        try
        {
            var value = compute();
            Size(value, $"the {kind} result");
            return Reply(Append(seq, kind, name, args, fp, new JsonObject { ["state"] = "applied", ["result"] = value }));
        }
        catch (ToolFail f) { return Reply(Append(seq, kind, name, args, fp, new JsonObject { ["state"] = "error", ["error"] = f.Error() })); }
        catch (HostError e) { return Reply(Append(seq, kind, name, args, fp, new JsonObject { ["state"] = "error", ["error"] = e.ToJson() })); }
    }

    JsonObject OnSearch(JsonObject frame)
    {
        var query = PyJson.Str(frame["query"]) ?? "";
        var limit = PyJson.IsInteger(frame["limit"], out var l) ? (int)l : Catalog.DefaultLimit(query);
        var ns = PyJson.Str(frame["namespace"]);
        var describe = frame["describe"] is JsonValue d && d.TryGetValue<bool>(out var yes) && yes;
        var args = new JsonObject { ["limit"] = limit };
        if (ns is not null) args["namespace"] = ns;
        if (describe) args["describe"] = true;
        return Simple("search", query, args, () =>
        {
            var (hits, total) = _host.Catalog.Search(query, limit, ns, describe);
            return new JsonObject { ["hits"] = hits, ["total"] = total };
        });
    }

    JsonObject OnDescribe(JsonObject frame)
    {
        var compact = frame["compact"] is JsonValue c && c.TryGetValue<bool>(out var yes) && yes;
        if (frame["targets"] is JsonArray targets)
        {
            var clean = targets.Select(t => PyJson.Str(t) ?? t?.ToJsonString() ?? "").ToList();
            var joined = string.Join(",", clean);
            return Simple("describe_many", joined.Length > 120 ? joined[..120] : joined,
                new JsonObject { ["targets"] = new JsonArray(clean.Select(t => (JsonNode?)t).ToArray()), ["compact"] = compact },
                () => _host.Catalog.DescribeMany(clean, compact));
        }
        var target = PyJson.Str(frame["target"]) ?? "";
        return Simple("describe", target, compact ? new JsonObject { ["compact"] = true } : null, () => _host.Catalog.Describe(target, compact));
    }

    JsonObject OnStep(JsonObject frame)
    {
        var name = PyJson.Str(frame["name"]) ?? "";
        var (seq, fp, rec) = Next("step", name, null);
        if (rec is not null)
        {
            _replayed++;
            return PyJson.Str(rec["state"]) == "applied" ? new JsonObject { ["ok"] = true, ["hit"] = true, ["value"] = rec["result"]?.DeepClone() } : Reply(rec);
        }
        _openSteps[seq] = (name, fp);
        return new JsonObject { ["ok"] = true, ["hit"] = false, ["seq"] = seq };
    }

    JsonObject OnStepSet(JsonObject frame)
    {
        if (!PyJson.IsInteger(frame["seq"], out var s) || !_openSteps.Remove((int)s, out var open))
            throw new AbortPass("ProtocolError", "the sandbox closed a step that is not open");
        var seq = (int)s;
        if (frame.ContainsKey("error"))
        {
            var raw = frame["error"] as JsonObject ?? new JsonObject();
            Append(seq, "step", open.Name, null, open.Fp, new JsonObject { ["state"] = "error", ["error"] = new JsonObject { ["type"] = "StepError", ["message"] = PyJson.Str(raw["message"]) ?? "" } });
            return new JsonObject { ["ok"] = true };
        }
        var value = frame["value"]?.DeepClone();
        try { Size(value, $"the value of step '{open.Name}'"); }
        catch (ToolFail f) { return Reply(Append(seq, "step", open.Name, null, open.Fp, new JsonObject { ["state"] = "error", ["error"] = f.Error() })); }
        Append(seq, "step", open.Name, null, open.Fp, new JsonObject { ["state"] = "applied", ["result"] = value });
        return new JsonObject { ["ok"] = true };
    }

    // -- tool calls -------------------------------------------------------------------------------------------------

    sealed class Item
    {
        public int Seq;
        public string Path = "";
        public JsonObject Args = new();
        public string Fp = "";
        public JsonObject? Rec;          // recorded outcome (replay)
        public JsonObject? Final;        // the entry to reply from
        public JsonObject? Fail;         // (state, error) decided here: {"state": ..., "error": ...}
        public JsonObject Info = new();  // decision, rule, enforced, approved, standing
        public string? RuntimePath;      // what the runtime sees: "ns.tool!allow" or "ns.tool!ask"
        public bool Waiting;             // asks a person, not approved and not covered
        public bool Live;
        public JsonObject? Grant;
    }

    async Task<JsonObject> OnCall(JsonObject frame, IHostGateway gateway, CancellationToken ct)
    {
        if (frame["calls"] is not JsonArray calls || calls.Count == 0) throw new AbortPass("ProtocolError", "the sandbox sent a call request with no calls");
        var maxCalls = (long)_host.Limit("max_calls");
        if (calls.Count > maxCalls)
            return Simple("batch", "parallel", new JsonObject { ["calls"] = calls.Count }, () => throw new ToolFail("CallLimitExceeded",
                $"one parallel() batch of {calls.Count} calls is over the limit of {maxCalls} tool calls per execution (limits.max_calls)", "Split the work over several programs, or raise limits.max_calls."));
        var plan = new List<Item>();
        foreach (var raw in calls)
        {
            var o = raw as JsonObject ?? new JsonObject();
            var item = new Item { Path = PyJson.Str(o["tool"]) ?? "", Args = o["args"] as JsonObject is { } a ? (JsonObject)a.DeepClone() : new JsonObject() };
            (item.Seq, item.Fp, var rec) = Next("tool", item.Path, item.Args);
            _toolCalls++;
            var state = rec is null ? null : PyJson.Str(rec["state"]);
            if (state is "applied" or "error" or "denied")
            {
                item.Rec = rec;
                _replayed++;
                // Sent to the runtime again only if it went there the first time: its log replays it at the same number.
                if (PyJson.Str(rec!["runtime"]) is { } recorded) item.RuntimePath = recorded;
            }
            else if (Verify) throw new AbortPass("VerifyMismatch", $"step {item.Seq} ({item.Path}) has no recorded outcome");
            else if (state == "executing")
                throw new AbortPass("IndeterminateCall", $"step {item.Seq} ({item.Path}) was started earlier and its outcome was never recorded; it will not be run again",
                    $"Check the target system by hand to see whether the call took effect. Then reject this execution and run the program again (the Python host's run --reuse {Record!.Id} skips the calls recorded before this one).");
            else Classify(item, approved: state == "pending");
            plan.Add(item);
        }

        var send = plan.Where(i => i.RuntimePath is not null).ToList();
        var waiting = plan.Where(i => i.Waiting).ToList();
        foreach (var i in send.Where(i => i.Rec is null && !i.Waiting)) i.Live = true;
        if (waiting.Count == 0)
            foreach (var i in plan.Where(i => i.Live))
            {
                if (i.Grant is not null)
                    Record!.Append(new JsonObject { ["type"] = "approval", ["seqs"] = new JsonArray(i.Seq), ["by"] = i.Grant["by"]?.DeepClone(), ["via"] = "standing", ["granted"] = i.Grant["ts"]?.DeepClone() });
                // Write-ahead: the log names every side effect before it happens.
                Append(i.Seq, "tool", i.Path, i.Args, i.Fp, Extra(i.Info, ("state", "executing"), ("runtime", i.RuntimePath)));
            }
        BatchCallOutcome[] results = [];
        var watch = Stopwatch.StartNew();
        if (send.Count > 0)
        {
            try
            {
                results = await gateway.CallBatchAsync(send.Select(i => (i.RuntimePath!, PyJson.Dumps(i.Args, compact: true))).ToList(), ct);
            }
            catch (PauseExecutionException)
            {
                // The runtime paused before anything in this batch ran, as Python does: a batch is fully decided or not started.
                foreach (var i in waiting.Count > 0 ? waiting : send.Where(x => x.Rec is null && PyJson.Str(x.Info["decision"]) == "ask"))
                {
                    if (!(i.Rec is not null && PyJson.Str(i.Rec["state"]) == "pending"))
                        Append(i.Seq, "tool", i.Path, i.Args, i.Fp, Extra(i.Info, ("state", "pending"), ("runtime", i.RuntimePath)));
                    Pending.Add(i.Seq);
                }
                throw;
            }
            catch (CodemodeException e) { throw new AbortPass(e.Type, e.Message, e.Hint); }
        }
        var duration = (long)watch.Elapsed.TotalMilliseconds;
        var output = new JsonArray();
        var sent = 0;
        foreach (var i in plan)
        {
            if (i.RuntimePath is not null)
            {
                var outcome = results[sent++];
                if (i.Rec is null)
                {
                    JsonObject extra;
                    // A failure (the connector's, or the runtime's per-call time limit) is this call's error, not the
                    // batch's. The runtime records it as call_failed and replays it on a resumed pass without calling.
                    if (!outcome.Ok)
                    {
                        extra = Extra(i.Info, ("state", "error"), ("runtime", i.RuntimePath), ("duration_ms", duration));
                        extra["error"] = WithCallHint(Failure(outcome.Error, i.RuntimePath!), i.Path);
                    }
                    else
                    {
                        var value = PyJson.Parse(outcome.ResultJson ?? "null");
                        try
                        {
                            var size = Size(value, $"the result of {i.Path}");
                            extra = Extra(i.Info, ("state", "applied"), ("runtime", i.RuntimePath), ("duration_ms", duration), ("result_bytes", size));
                            extra["result"] = value;
                        }
                        catch (ToolFail tooLarge)
                        {
                            var error = tooLarge.Error();
                            error["message"] = PyJson.Str(error["message"]) + " The call ran; its result was not kept.";
                            error["hint"] = "Do not repeat the call to get the result: it ran. Call the tool in a way that returns less; limits.max_value_bytes sets the limit.";
                            extra = Extra(i.Info, ("state", "error"), ("runtime", i.RuntimePath), ("duration_ms", duration));
                            extra["error"] = error;
                        }
                    }
                    i.Final = Append(i.Seq, "tool", i.Path, i.Args, i.Fp, extra);
                }
            }
            if (i.Final is null && i.Rec is null && i.Fail is not null)
            {
                var extra = Extra(i.Info, ("state", PyJson.Str(i.Fail["state"])));
                extra["error"] = i.Fail["error"]?.DeepClone();
                i.Final = Append(i.Seq, "tool", i.Path, i.Args, i.Fp, extra);
            }
            var reply = Reply(i.Final ?? i.Rec!);
            if (reply["ok"]!.GetValue<bool>()) _resultBytes += PyJson.IsInteger((i.Final ?? i.Rec!)["result_bytes"], out var b) ? b : 0;
            output.Add(reply);
        }
        return new JsonObject { ["ok"] = true, ["results"] = output };
    }

    JsonObject Failure(ExecutionError? error, string runtimePath)
    {
        var type = error?.Type ?? "ToolError";
        var message = error?.Message ?? "the call failed";
        // ToolFailureException.Message is "Type: message"; the runtime passes that on as the message.
        if (message.StartsWith(type + ": ", StringComparison.Ordinal)) message = message[(type.Length + 2)..];
        if (type == "ToolTimeout")
        {
            // The runtime's per-call limit (Host.RunOptions) in the Python host's words (engine.py _timeout_error).
            var path = runtimePath.Split('!')[0];
            var ns = path[..Math.Max(0, path.IndexOf('.'))];
            var timeout = _host.CallTimeout(ns, path);
            return new JsonObject
            {
                ["type"] = type,
                ["message"] = $"{path} did not answer within {timeout:0.###}s; it may still be running",
                ["hint"] = $"Give this tool more time: \"call_timeouts\": {{\"{path}\": {Math.Max(60, (int)(timeout * 4))}}} under limits, or call_timeout_s on the {ns} connector. Check the target before you retry: the call may have completed.",
            };
        }
        var e = new JsonObject { ["type"] = type, ["message"] = message };
        if (!string.IsNullOrEmpty(error?.Hint)) e["hint"] = error.Hint;
        return e;
    }

    static JsonObject Extra(JsonObject info, params (string Key, object? Value)[] more)
    {
        var o = (JsonObject)info.DeepClone();
        foreach (var (k, v) in more)
            o[k] = v switch { null => null, string s => s, long l => l, int n => n, bool b => b, JsonNode node => node, _ => v.ToString() };
        return o;
    }

    // A tool that said no and gave nothing to act on: how to call it (engine.py _invoke).
    JsonObject WithCallHint(JsonObject error, string path)
    {
        if (PyJson.Str(error["type"]) is "ToolError" or "BadArguments" && string.IsNullOrEmpty(PyJson.Str(error["hint"])))
            error["hint"] = $"Call it as: {_host.Catalog.Signature(path)}. describe('{path}') shows the schema.";
        return error;
    }

    // engine.py _classify: what happens to a call that has no recorded outcome.
    void Classify(Item item, bool approved)
    {
        if (DateTime.UtcNow > _deadline)
        {
            item.Fail = Failed("error", "ToolTimeout", $"{item.Path} was not started: the program has reached its time limit (limits.timeout_s = {_host.Limit("timeout_s"):0.###})", "End the program now and return what it has.");
            return;
        }
        if (_toolCalls > (long)_host.Limit("max_calls"))
        {
            item.Fail = Failed("error", "CallLimitExceeded", $"this execution made more than {(long)_host.Limit("max_calls")} tool calls (limits.max_calls)", "Split the work over several programs, or raise limits.max_calls.");
            return;
        }
        Catalog.Entry entry;
        try
        {
            Size(item.Args, $"the arguments of {item.Path}");
            entry = _host.Catalog.Resolve(item.Path);
        }
        catch (ToolFail f) { item.Fail = new JsonObject { ["state"] = "error", ["error"] = f.Error() }; return; }
        var decision = _host.Policy.Decide(entry.Path, item.Args, entry.OriginalPath);
        item.Info = new JsonObject { ["decision"] = decision.Action, ["rule"] = decision.Rule, ["enforced"] = decision.Enforced };
        if (decision.Effective == "deny")
        {
            item.Fail = Failed("denied", "PolicyDenied", $"{entry.Path} is denied by policy (rule '{decision.Rule}'){(approved ? "; the earlier approval does not override a deny rule" : "")}",
                "Do not retry or look for another way to make this call. Tell the user it was denied and by which rule.");
            return;
        }
        if (approved) { item.Info["approved"] = true; item.RuntimePath = entry.Path + "!ask"; return; }
        if (decision.Effective == "ask")
        {
            item.RuntimePath = entry.Path + "!ask";
            var grant = Record!.StandingFor(entry.Path, _host.ApprovalTtl);
            if (grant is not null) { item.Grant = grant; item.Info["approved"] = true; item.Info["standing"] = true; return; }
            item.Waiting = true;
            return;
        }
        item.RuntimePath = entry.Path + "!allow";
    }

    static JsonObject Failed(string state, string type, string message, string? hint = null)
    {
        var error = new JsonObject { ["type"] = type, ["message"] = message };
        if (hint is not null) error["hint"] = hint;
        return new JsonObject { ["state"] = state, ["error"] = error };
    }
}
