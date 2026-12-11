using System.Diagnostics;
using System.Text.Json.Nodes;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Sandbox;

namespace OmlCli.CodeHost;

// The tool calls of one pass: each request is planned (replayed from the record or decided by policy), written ahead,
// sent to the runtime in one batch and settled into the record.
internal sealed partial class Gateway
{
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
        if (frame["calls"] is not JsonArray calls || calls.Count == 0)
            throw new AbortPass("ProtocolError", "the sandbox sent a call request with no calls");
        var maxCalls = (long)_host.Limit("max_calls");
        if (calls.Count > maxCalls)
            return Simple(
                "batch",
                "parallel",
                new JsonObject { ["calls"] = calls.Count },
                () => throw new ToolFail("CallLimitExceeded",
                $"one parallel() batch of {calls.Count} calls is over the limit of {maxCalls} tool calls per execution (limits.max_calls)", "Split the work over several programs, or raise limits.max_calls."));
        var plan = PlanCalls(calls);
        var send = plan.Where(i => i.RuntimePath is not null).ToList();
        var waiting = plan.Where(i => i.Waiting).ToList();
        foreach (var i in send.Where(i => i.Rec is null && !i.Waiting)) i.Live = true;
        if (waiting.Count == 0) WriteAhead(plan);
        BatchCallOutcome[] results = [];
        var watch = Stopwatch.StartNew();
        if (send.Count > 0) results = await SendBatch(gateway, send, waiting, ct);
        var duration = (long)watch.Elapsed.TotalMilliseconds;
        return new JsonObject { ["ok"] = true, ["results"] = Settle(plan, results, duration) };
    }

    // Every call of a request gets its sequence number and is replayed from the record or decided by policy (Classify).
    List<Item> PlanCalls(JsonArray calls)
    {
        var plan = new List<Item>();
        foreach (var raw in calls)
        {
            var o = raw as JsonObject ?? new JsonObject();
            var item = new Item
            {
                Path = PyJson.Str(o["tool"]) ?? "",
                Args = o["args"] as JsonObject is { } a ? (JsonObject)a.DeepClone() : new JsonObject()
            };
            (item.Seq, item.Fp, var rec) = Next("tool", item.Path, item.Args);
            _toolCalls++;
            var state = rec is null ? null : PyJson.Str(rec["state"]);
            if (state is "applied" or "error" or "denied")
            {
                item.Rec = rec;
                _replayed++;
                // Sent to the runtime again only if it went there the first time: its log replays it at the same
                // number.
                if (PyJson.Str(rec!["runtime"]) is { } recorded) item.RuntimePath = recorded;
            }
            else if (Verify)
                throw new AbortPass("VerifyMismatch", $"step {item.Seq} ({item.Path}) has no recorded outcome");
            else if (state == "executing")
                throw new AbortPass(
                    "IndeterminateCall",
                    $"step {item.Seq} ({item.Path}) was started earlier and its outcome was never recorded; it will not be run again",
                    $"Check the target system by hand to see whether the call took effect. Then reject this execution and run the program again (the Python host's run --reuse {Record!.Id} skips the calls recorded before this one).");
            else Classify(item, approved: state == "pending");
            plan.Add(item);
        }
        return plan;
    }

    void WriteAhead(List<Item> plan)
    {
        foreach (var i in plan.Where(i => i.Live))
        {
            if (i.Grant is not null)
                Record!.Append(
                    new JsonObject
                    {
                        ["type"] = "approval",
                        ["seqs"] = new JsonArray(i.Seq),
                        ["by"] = i.Grant["by"]?.DeepClone(),
                        ["via"] = "standing",
                        ["granted"] = i.Grant["ts"]?.DeepClone()
                    });
            // Write-ahead: the log names every side effect before it happens.
            Append(
                i.Seq, "tool", i.Path, i.Args, i.Fp, Extra(i.Info, ("state", "executing"), ("runtime", i.RuntimePath)));
        }
    }

    async Task<BatchCallOutcome[]> SendBatch(
        IHostGateway gateway, List<Item> send, List<Item> waiting, CancellationToken ct)
    {
        try
        {
            return await gateway.CallBatchAsync(
                send.Select(i => (i.RuntimePath!, PyJson.Dumps(i.Args, compact: true))).ToList(), ct);
        }
        catch (PauseExecutionException)
        {
            // The runtime paused before anything in this batch ran, as Python does: a batch is fully decided or not
            // started.
            foreach (var i in waiting.Count > 0 ? waiting
                : send.Where(x => x.Rec is null && PyJson.Str(x.Info["decision"]) == "ask"))
            {
                if (!(i.Rec is not null && PyJson.Str(i.Rec["state"]) == "pending"))
                    Append(
                        i.Seq,
                        "tool",
                        i.Path,
                        i.Args,
                        i.Fp,
                        Extra(i.Info, ("state", "pending"), ("runtime", i.RuntimePath)));
                Pending.Add(i.Seq);
            }
            throw;
        }
        catch (CodemodeException e) { throw new AbortPass(e.Type, e.Message, e.Hint); }
    }

    // The outcome of every call, written to the record when it is new, as the reply the sandbox gets.
    JsonArray Settle(List<Item> plan, BatchCallOutcome[] results, long duration)
    {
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
                        extra =
                            Extra(i.Info, ("state", "error"), ("runtime", i.RuntimePath), ("duration_ms", duration));
                        extra["error"] = WithCallHint(Failure(outcome.Error, i.RuntimePath!), i.Path);
                    }
                    else
                    {
                        var value = PyJson.Parse(outcome.ResultJson ?? "null");
                        try
                        {
                            var size = Size(value, $"the result of {i.Path}");
                            extra =
                                Extra(
                                    i.Info,
                                    ("state", "applied"),
                                    ("runtime", i.RuntimePath),
                                    ("duration_ms", duration),
                                    ("result_bytes", size));
                            extra["result"] = value;
                        }
                        catch (ToolFail tooLarge)
                        {
                            var error = tooLarge.Error();
                            error["message"] = PyJson.Str(error["message"]) + " The call ran; its result was not kept.";
                            error["hint"] =
                                "Do not repeat the call to get the result: it ran. Call the tool in a way that returns less; limits.max_value_bytes sets the limit.";
                            extra =
                                Extra(
                                    i.Info, ("state", "error"), ("runtime", i.RuntimePath), ("duration_ms", duration));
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
            if (reply["ok"]!.GetValue<bool>())
                _resultBytes += PyJson.IsInteger((i.Final ?? i.Rec!)["result_bytes"], out var b) ? b : 0;
            output.Add(reply);
        }
        return output;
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
                ["hint"] =
                    $"Give this tool more time: \"call_timeouts\": {{\"{path}\": {Math.Max(60, (int)(timeout * 4))}}} under limits, or call_timeout_s on the {ns} connector. Check the target before you retry: the call may have completed.",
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
            o[k] = v switch
            {
                null => null,
                string s => s,
                long l => l,
                int n => n,
                bool b => b,
                JsonNode node => node,
                _ => v.ToString()
            };
        return o;
    }

    // A tool that said no and gave nothing to act on: how to call it (engine.py _invoke).
    JsonObject WithCallHint(JsonObject error, string path)
    {
        if (PyJson.Str(error["type"]) is "ToolError" or "BadArguments"
            && string.IsNullOrEmpty(PyJson.Str(error["hint"])))
            error["hint"] = $"Call it as: {_host.Catalog.Signature(path)}. describe('{path}') shows the schema.";
        return error;
    }

    // engine.py _classify: what happens to a call that has no recorded outcome.
    void Classify(Item item, bool approved)
    {
        if (DateTime.UtcNow > _deadline)
        {
            item.Fail =
                Failed(
                    "error",
                    "ToolTimeout",
                    $"{item.Path} was not started: the program has reached its time limit (limits.timeout_s = {_host.Limit("timeout_s"):0.###})",
                    "End the program now and return what it has.");
            return;
        }
        if (_toolCalls > (long)_host.Limit("max_calls"))
        {
            item.Fail =
                Failed(
                    "error",
                    "CallLimitExceeded",
                    $"this execution made more than {(long)_host.Limit("max_calls")} tool calls (limits.max_calls)",
                    "Split the work over several programs, or raise limits.max_calls.");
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
        item.Info = new JsonObject
        {
            ["decision"] = decision.Action,
            ["rule"] = decision.Rule,
            ["enforced"] = decision.Enforced
        };
        if (decision.Effective == "deny")
        {
            item.Fail =
                Failed(
                    "denied",
                    "PolicyDenied",
                    $"{entry.Path} is denied by policy (rule '{decision.Rule}'){(approved ? "; the earlier approval does not override a deny rule" : "")}",
                "Do not retry or look for another way to make this call. Tell the user it was denied and by which rule.");
            return;
        }
        if (approved) { item.Info["approved"] = true; item.RuntimePath = entry.Path + "!ask"; return; }
        if (decision.Effective == "ask")
        {
            item.RuntimePath = entry.Path + "!ask";
            var grant = Record!.StandingFor(entry.Path, _host.ApprovalTtl);
            if (grant is not null)
            {
                item.Grant = grant;
                item.Info["approved"] = true;
                item.Info["standing"] = true;
                return;
            }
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
