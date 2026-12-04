using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Sandbox;

namespace OmlCli.CodeHost;

// One pass of one execution, between the Python sandbox and OmlCodeMode's runtime: the ISandboxExecutor the runtime
// runs a program with. The guest is codemode_runtime/sandbox_runner.py, unchanged; this side speaks its protocol as the
// Python host does (engine.py): the bootstrap reads {"op": "init", "runner": source}, the runner answers "ready", gets
// one "run" job (code, state, args, helpers, project root), then sends call / search / describe / catalog / snippet /
// step / step_set / state_get requests (one reply each, same id), log frames, and one done frame.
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

    readonly Host _host;
    readonly Sandbox _sandbox;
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

    public Gateway(Host host, Sandbox sandbox) { _host = host; _sandbox = sandbox; }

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
        SandboxProcess? proc = null;
        try
        {
            try { proc = _sandbox.Acquire(); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                throw new AbortPass("ExecutorStartFailed", "could not start the sandbox: " + e.Message, "Check executor.command in the config; the default needs no setup.");
            }
            using (var ready = CancellationTokenSource.CreateLinkedTokenSource(limit.Token))
            {
                ready.CancelAfter(TimeSpan.FromSeconds(Math.Max(0.1, _host.Limit("startup_timeout_s"))));
                JsonObject first;
                try { first = await proc.ReceiveAsync(ready.Token); }
                catch (OperationCanceledException) when (!limit.IsCancellationRequested)
                {
                    throw new AbortPass("ExecutorStartFailed", $"the sandbox did not report ready within {_host.Limit("startup_timeout_s"):0.###}s", "The executor command must run the bootstrap: python -I -u -c {bootstrap}.");
                }
                catch (EndOfStreamException)
                {
                    throw new AbortPass("ExecutorStartFailed", $"the sandbox process exited (code {proc.ExitCode()}) before it started", "See the logs for its stderr.");
                }
                if (PyJson.Str(first["op"]) != "ready") throw new AbortPass("ProtocolError", "the sandbox did not start with a ready frame");
            }
            var inline = new JsonObject();
            var lazy = new List<string>();
            foreach (var (k, v) in _stateIn)
                if (PyJson.Canonical(v).Length > LazyStateThreshold) lazy.Add(k); else inline[k] = v?.DeepClone();
            lazy.Sort(StringComparer.Ordinal);
            proc.Send(new JsonObject
            {
                ["op"] = "run", ["code"] = code, ["state"] = inline, ["state_lazy"] = new JsonArray(lazy.Select(k => (JsonNode?)k).ToArray()),
                ["args"] = start["args"]?.DeepClone() ?? new JsonObject(), ["helpers"] = _host.HelpersOf(start),
                ["project_root"] = PyJson.Str(start["project_root"]) ?? "",
                ["args_text"] = start["args_text"]?.DeepClone() ?? new JsonObject(),
                ["vars_budget"] = (long)_host.Limit("max_value_bytes"),
            });
            while (true)
            {
                JsonObject frame;
                try { frame = await proc.ReceiveAsync(limit.Token); }
                catch (EndOfStreamException)
                {
                    proc.WaitExit(500);
                    throw new AbortPass("SandboxCrashed", $"the sandbox process exited (code {proc.ExitCode()}) before it finished", "See the logs for its stderr.");
                }
                catch (InvalidDataException e)
                {
                    throw new AbortPass("ProtocolError", e.Message, "The executor must run the bootstrap, and nothing else may write to its stdout.");
                }
                var op = PyJson.Str(frame["op"]);
                if (op == "log") { _logs.Append(PyJson.Str(frame["text"]) ?? ""); continue; }
                if (op == "done")
                {
                    DoneFrame = frame;
                    proc.WaitExit(1000);
                    var recorded = Record.Calls.Count == 0 ? 0 : Record.Calls.Keys.Max();
                    if (Verify && frame["ok"] is JsonValue okFrame && okFrame.TryGetValue<bool>(out var completed) && completed && _seq != recorded)
                        throw new AbortPass("VerifyMismatch", $"the log has {recorded} steps but the replay made {_seq}", DivergenceHint);
                    break;
                }
                JsonObject reply = op switch
                {
                    "call" => await OnCall(frame, gateway, limit.Token),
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
                reply["id"] = frame["id"]?.DeepClone();
                proc.Send(reply);
            }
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
            if (proc is not null)
            {
                proc.Kill();
                var stderr = proc.StderrTail().Trim();
                if (stderr.Length > 0) _logs.Append("\n[sandbox stderr]\n" + stderr + "\n");
            }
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
                ["type"] = type, ["message"] = $"{path} did not answer within {timeout:0.###}s; it may still be running",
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

// The Python sandbox processes: one is started (and handed the runner) as soon as the host starts, so its start-up
// overlaps reading the config and starting the oml server; a program takes it, and a pass that needs another (an
// approval's second pass) gets a fresh one. Each process runs one program once and is thrown away.
internal sealed class Sandbox : IDisposable
{
    readonly string _python;
    readonly string _runner;
    readonly string[] _passthrough;
    readonly List<SandboxProcess> _standby = [];
    readonly int _warm;

    public Sandbox(string python, string runner, string[] passthrough, int warm)
    {
        _python = python; _runner = runner; _passthrough = passthrough; _warm = Math.Max(0, warm);
        for (var i = 0; i < _warm; i++) _standby.Add(Start());
    }

    public SandboxProcess Acquire()
    {
        lock (_standby)
        {
            while (_standby.Count > 0)
            {
                var p = _standby[0];
                _standby.RemoveAt(0);
                if (p.ExitCode() is null) return p;
                p.Kill();
            }
        }
        return Start();
    }

    SandboxProcess Start()
    {
        var start = new ProcessStartInfo(_python)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.ASCII, StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var a in new[] { "-I", "-u", "-c", Bootstrap() }) start.ArgumentList.Add(a);
        start.Environment.Clear();
        foreach (var name in SandboxEnvNames().Concat(_passthrough))
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        var dir = Path.Combine(Path.GetTempPath(), "codemode-sbx-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        start.WorkingDirectory = dir;
        var process = Process.Start(start) ?? throw new InvalidOperationException("the sandbox did not start");
        var proc = new SandboxProcess(process, dir);
        proc.Send(new JsonObject { ["op"] = "init", ["runner"] = _runner });
        return proc;
    }

    static string Bootstrap() => "import sys,json;exec(compile(json.loads(sys.stdin.buffer.readline())['runner'],'codemode-runner','exec'))";
    static IEnumerable<string> SandboxEnvNames() => ["PATH", "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR", "TEMP", "TMP", "TMPDIR", "LANG", "LC_ALL"];

    public void Dispose()
    {
        lock (_standby) { foreach (var p in _standby) p.Kill(); _standby.Clear(); }
    }
}

// One sandbox process: frames in (ASCII JSON lines, written on its own thread so a sandbox that stops reading cannot
// block the host), frames out, and the tail of its stderr.
internal sealed class SandboxProcess
{
    readonly Process _process;
    readonly string _dir;
    readonly Channel<object> _frames = Channel.CreateUnbounded<object>();
    readonly Channel<string?> _outbox = Channel.CreateUnbounded<string?>();
    readonly StringBuilder _stderr = new();

    public SandboxProcess(Process process, string dir)
    {
        _process = process;
        _dir = dir;
        new Thread(ReadFrames) { IsBackground = true, Name = "sandbox frames" }.Start();
        new Thread(() =>
        {
            var buffer = new char[4096];
            int read;
            try
            {
                while ((read = _process.StandardError.Read(buffer, 0, buffer.Length)) > 0)
                    lock (_stderr) { _stderr.Append(buffer, 0, read); if (_stderr.Length > 32000) _stderr.Remove(0, _stderr.Length - 32000); }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        }) { IsBackground = true, Name = "sandbox stderr" }.Start();
        _ = Task.Run(async () =>
        {
            var stream = _process.StandardInput.BaseStream;
            await foreach (var line in _outbox.Reader.ReadAllAsync())
            {
                if (line is null) return;
                try { var bytes = Encoding.ASCII.GetBytes(line); await stream.WriteAsync(bytes); await stream.FlushAsync(); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { return; }
            }
        });
    }

    void ReadFrames()
    {
        try
        {
            while (_process.StandardOutput.ReadLine() is { } line)
            {
                JsonObject? frame;
                try { frame = PyJson.Parse(line) as JsonObject ?? throw new JsonException("not an object"); }
                catch (JsonException)
                {
                    _frames.Writer.TryWrite(new InvalidDataException("expected a JSON frame, got: " + (line.Length > 120 ? line[..120] : line).Trim()));
                    return;
                }
                _frames.Writer.TryWrite(frame);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        _frames.Writer.TryWrite(new EndOfStreamException());
    }

    public void Send(JsonObject frame) => _outbox.Writer.TryWrite(PyJson.Dumps(frame, compact: true) + "\n");

    public async Task<JsonObject> ReceiveAsync(CancellationToken ct)
    {
        var item = await _frames.Reader.ReadAsync(ct);
        if (item is Exception e) { _frames.Writer.TryWrite(e); throw e; }
        return (JsonObject)item;
    }

    public int? ExitCode() { try { return _process.HasExited ? _process.ExitCode : null; } catch (InvalidOperationException) { return null; } }

    public void WaitExit(int ms) { try { _process.WaitForExit(ms); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } }

    public string StderrTail() { lock (_stderr) return _stderr.Length > 8000 ? _stderr.ToString(_stderr.Length - 8000, 8000) : _stderr.ToString(); }

    public void Kill()
    {
        _outbox.Writer.TryWrite(null);
        try { if (!_process.HasExited) _process.Kill(true); _process.WaitForExit(2000); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        Thread.Sleep(0);
        try { Directory.Delete(_dir, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
