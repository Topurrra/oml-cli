using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.CodeHost;

internal sealed partial class Host
{
    // What the caller sees: runtime.py _payload and select, cli.py _finish.
    int Print(Record record, Options o, JsonNode? liveResult = null, JsonObject? liveStats = null)
    {
        var payload =
            o.Select.Count > 0 ? Select(record, o.Select, o.Full, liveResult)
            : Payload(record, o.Full, liveResult, liveStats);
        if (o.Json || !payload.ContainsKey("select"))
        {
            if (o.Json) Out(PyJson.Dumps(payload)); else PrintHuman(payload);
        }
        else if (payload["values"] is JsonObject values)
            foreach (var (name, one) in values)
            {
                Out(name + ":");
                Out(PyJson.IsString(one, out var s) ? s : PyJson.Dumps(one));
            }
        else
        {
            Out(PyJson.IsString(payload["value"], out var s) ? s : PyJson.Dumps(payload["value"]));
            if (payload["valueTruncated"] is not null && payload["resultOmitted"] is null)
                Err(
                    $"note: cut to the output budget ({payload["valueChars"]?.ToJsonString()} chars in all); select a smaller part or pass --full");
        }
        if (!o.Json && payload.ContainsKey("select") && PyJson.Str(payload["resultOmitted"]) is { } omitted)
            Err("note: " + omitted + (PyJson.Str(payload["hint"]) is { } hint ? " " + hint : ""));
        return (PyJson.Str(payload["status"]) ?? "") switch { "completed" or "running" => 0, "paused" => 3, _ => 1 };
    }

    public static string Cmd(params string[] args)
    {
        var exe =
            (Environment.GetEnvironmentVariable(InternalEnv.Exe) ?? Environment.ProcessPath ?? "oml")
                .Replace('\\', '/');
        return string.Join(
            " ", new[] { (exe.Contains(' ') ? "\"" + exe + "\"" : exe) + " code" }.Concat(args.Select(QuoteArg)));
    }

    static string QuoteArg(string part) =>
        part.Length > 0 && part.All(c => char.IsLetterOrDigit(c) || "-_./:=".Contains(c)) ? part
        : "\"" + part.Replace("\"", "\\\"") + "\"";

    JsonObject Payload(Record view, bool full = false, JsonNode? liveResult = null, JsonObject? liveStats = null)
    {
        var payload = new JsonObject { ["status"] = view.Status, ["executionId"] = view.Id };
        var end = view.End ?? new JsonObject();
        switch (view.Status)
        {
            case "completed": AddCompleted(payload, view, end, full, liveResult); break;
            case "paused": AddPending(payload, view); break;
            case "rejected": AddRejected(payload, end); break;
            case "error": AddFailure(payload, view, end); break;
            case "running":
                payload["progress"] = Progress(view);
                payload["hint"] =
                    "Still running. Wait for it with: " + Cmd(
                        "wait", view.Id, "--timeout", "60") + "    To stop it, use cancel in place of wait.";
                break;
        }
        AddNotes(payload, view, end, liveStats);
        return payload;
    }

    const string ReturnLess = "Filter, slice or aggregate in the program to return a smaller result.";

    void AddCompleted(JsonObject payload, Record view, JsonObject end, bool full, JsonNode? liveResult)
    {
        var budget = (long)Limit("max_result_chars");
        var omitted = end["result_omitted"] is JsonValue ro && ro.TryGetValue<bool>(out var om) && om;
        var result = omitted ? liveResult : end["result"]?.DeepClone();
        if (omitted)
            payload["resultOmitted"] =
                $"The result ({end["result_chars"]?.ToJsonString() ?? "0"} chars) exceeded limits.max_value_bytes and was not saved in the log.";
        if (result is null || full || budget == 0) payload["result"] = result;
        else
        {
            var (shown, cut, total) = PyJson.BudgetResult(result, budget < 0 ? 0 : budget);
            payload["result"] = shown?.DeepClone();
            if (cut)
            {
                payload["resultTruncated"] = true;
                payload["resultChars"] = total;
                payload["resultShape"] = PyJson.ShapeOf(result, depth: 2, keys: 8);
                payload["hint"] = omitted
                    ? $"The result was cut to {Math.Max(0, budget)} chars. {ReturnLess}"
                    : $"The result was cut to {Math.Max(0, budget)} chars; the whole value is kept. Read a part of it with: {Cmd("get", view.Id, "--select", "result.KEY")}    Next time return less: filter, slice or aggregate in the program.";
            }
        }
        if (end["result_repr"] is JsonValue rr && rr.TryGetValue<bool>(out var isRepr) && isRepr)
            payload["resultIsRepr"] = true;
        payload["verification"] = view.Verification;
    }

    static void AddPending(JsonObject payload, Record view)
    {
        payload["pending"] = new JsonArray(view.Pending.Select(p => (JsonNode?)new JsonObject
        {
            // Whole: the person approves exactly what runs (OmlCodeMode's own pending view cuts at 2,000 characters).
            ["seq"] = p["seq"]?.DeepClone(),
            ["tool"] = p["name"]?.DeepClone(),
            ["args"] = p["args"]?.DeepClone(),
            ["rule"] = p["rule"]?.DeepClone(),
        }).ToArray());
        payload["hint"] =
            $"Paused before a call that needs approval; nothing pending has run. A human approves with '{Cmd("approve", view.Id)}', or refuses with the same command and 'reject' in place of 'approve'. Fetch the outcome afterwards by passing this executionId instead of code.";
    }

    static void AddRejected(JsonObject payload, JsonObject end)
    {
        payload["error"] = new JsonObject
        {
            ["type"] = "Rejected",
            ["message"] =
                "a human rejected this execution"
                + (PyJson.Str(end["reason"]) is { Length: > 0 } reason ? ": " + reason : ""),
            ["hint"] = "Calls that ran before the pause stay applied.",
        };
    }

    static void AddFailure(JsonObject payload, Record view, JsonObject end)
    {
        payload["error"] = end["error"]?.DeepClone() ?? new JsonObject { ["type"] = "Error", ["message"] = "failed" };
        var kept = end["vars"] as JsonObject ?? new JsonObject();
        var omittedVars = end["vars_omitted"] as JsonArray ?? [];
        if (kept.Count > 0 || omittedVars.Count > 0)
        {
            var variables = new JsonObject();
            foreach (var (name, value) in kept.OrderBy(p => p.Key, StringComparer.Ordinal)) variables[name] =
                PyJson.ShapeOf(value, 2, 8);
            foreach (var item in omittedVars) if (item is JsonObject io)
                variables[PyJson.Str(io["name"]) ?? io["name"]?.ToJsonString() ?? ""] =
                    $"not kept: {io["chars"]?.ToJsonString()} chars";
            payload["variables"] = variables;
            payload["hint"] =
                "The program's top-level variables at the failure were kept. Read one with: " + Cmd(
                    "get", view.Id, "--select", "variables.NAME");
        }
        var done = view.Calls.Values.Count(c => PyJson.Str(c["kind"]) == "tool" && PyJson.Str(c["state"]) == "applied");
        if (done > 0 && PyJson.Str((end["error"] as JsonObject)?["type"]) != "Rejected")
            payload["hint"] =
                ((PyJson.Str(payload["hint"]) ?? "")
                + $" {done} tool call(s) completed before the failure. To continue without repeating them, fix the program and run it again with --reuse {view.Id}.").Trim();
    }

    // The warnings, standing approvals, logs and stats that every status carries.
    void AddNotes(JsonObject payload, Record view, JsonObject end, JsonObject? liveStats)
    {
        var warnings = (end["warnings"] as JsonArray ?? []).Select(w => w?.DeepClone()).ToList();
        if (view.PolicyChanged)
            warnings.Add(
                "The policy changed between the start of this execution and its approval. Calls made after the approval were decided under the policy as it was then; a deny rule beats an approval.");
        if (warnings.Count > 0) payload["warnings"] = new JsonArray(warnings.ToArray());
        if (view.Standing.Count > 0)
            payload["standingApprovals"] = new JsonArray(view.Standing.Select(g => (JsonNode?)new JsonObject
            {
                ["tools"] = g["tools"]?.DeepClone(),
                ["by"] = g["by"]?.DeepClone(),
                ["given"] = g["ts"]?.DeepClone(),
                ["expires"] =
                    ApprovalTtl > 0 && PyJson.ParseTimestamp(PyJson.Str(g["ts"])) is { } given
                    ? PyJson.Timestamp(given.AddSeconds(ApprovalTtl)) : null,
                ["calls"] = (g["seqs"] as JsonArray)?.Count ?? 0,
            }).ToArray());
        var logs = PyJson.Str(end["logs"]) ?? "";
        if (view.Status == "running")
            logs = PyJson.TruncateText(string.Concat(view.LiveLogs), (long)Limit("max_log_chars"), keepBoth: true).Text;
        if (logs.Length > 0) payload["logs"] = logs;
        if (PyJson.IsInteger(end["logs_dropped"], out var dropped) && dropped != 0)
            payload["logsDroppedChars"] = dropped;
        // The pass that just ran says its own stats (a pause has no end entry); get reads them from the end.
        if ((liveStats ?? end["stats"] as JsonObject) is { Count: > 0 } stats) payload["stats"] = stats.DeepClone();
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
            ["running"] =
                new JsonArray(
                    tools.Where(c => PyJson.Str(c["state"]) == "executing").Select(c => (JsonNode?)new JsonObject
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
        if (paths.Count == 0)
            throw new HostError(
                "UsageError", "--select needs a path", "For example result.count, variables.NAME or logs.", 2);
        var document = SelectionDocument(view, liveResult);
        if (select.Count == 1 && select[0].Contains(',') && view.Status != "running")
        {
            try
            {
                var one = SelectOne(view, select[0].Trim(), full, document);
                if (one.ContainsKey("select")) return one;
            }
            // no such path as a whole: the comma separates several paths
            catch (HostError e) when (e.Type == "NotFound") { }
        }
        if (paths.Count == 1) return SelectOne(view, paths[0], full, document);
        var values = new JsonObject();
        var cut = new JsonObject();
        string? omitted = null;
        foreach (var path in paths)
        {
            var one = SelectOne(view, path, full, document);
            if (!one.ContainsKey("select")) return one;
            omitted ??= PyJson.Str(one["resultOmitted"]);
            values[path] = one["value"]?.DeepClone();
            if (one["valueTruncated"] is not null) cut[path] = one["valueChars"]?.DeepClone();
        }
        var output = new JsonObject
        {
            ["status"] = view.Status,
            ["executionId"] = view.Id,
            ["select"] = new JsonArray(paths.Select(p => (JsonNode?)p).ToArray()),
            ["values"] = values
        };
        if (omitted is not null) output["resultOmitted"] = omitted;
        if (cut.Count > 0)
        {
            output["valuesTruncated"] = cut;
            var names = string.Join(", ", cut.Select(p => p.Key).Order(StringComparer.Ordinal));
            output["hint"] = $"Cut to the output budget: {names}. "
                + (omitted is not null ? ReturnLess : "Select a smaller part of each, or pass --full.");
        }
        return output;
    }

    JsonObject SelectionDocument(Record view, JsonNode? liveResult)
    {
        var document = Payload(view, full: true, liveResult);
        document["variables"] = view.End?["vars"]?.DeepClone() ?? new JsonObject();
        document["args"] = view.Start["args"]?.DeepClone() ?? new JsonObject();
        document["code"] = view.Start["code"]?.DeepClone() ?? "";
        document["calls"] =
            new JsonArray(
                view.Calls.Values.Select(
                    c => (JsonNode?)new JsonObject
                    {
                        ["seq"] = c["seq"]?.DeepClone(),
                        ["kind"] = c["kind"]?.DeepClone(),
                        ["name"] = c["name"]?.DeepClone(),
                        ["state"] = c["state"]?.DeepClone()
                    }).ToArray());
        if (view.Status == "running") document["logs"] = string.Concat(view.LiveLogs);
        return document;
    }

    JsonObject SelectOne(Record view, string path, bool full, JsonObject document)
    {
        var root = path.Split('.')[0];
        if (view.Status == "running" && root is "result" or "variables")
        {
            var outcome = Payload(view);
            var mine =
                $"It is still running, so it has no {root} yet: it exists when the program ends{(root == "variables" ? " (and only if it fails)" : "")}. Wait for that with: {Cmd("wait", view.Id, "--until-done")}    Meanwhile read what it has printed with: {Cmd("get", view.Id, "--select", "logs")} (print() in the program shows what you need), or where it is with the part \"progress\".";
            outcome["hint"] = mine + (PyJson.Str(outcome["hint"]) is { } h ? " " + h : "");
            return outcome;
        }
        if (view.Status != "completed" && root == "result") return Payload(view);
        var omitted = root == "result" ? PyJson.Str(document["resultOmitted"]) : null;
        if (omitted is not null && document["result"] is null)
            throw new HostError("NotFound", $"Cannot read '{path}' from execution {view.Id}. {omitted}", ReturnLess, 5);
        if (!PyJson.Lookup(document, path, out var value))
        {
            var inside = document.ContainsKey(root) ? document[root] : document;
            var keys =
                inside is JsonObject io ? io.Select(p => p.Key).Order(StringComparer.Ordinal).Take(40).ToList() : [];
            throw new HostError(
                "NotFound",
                $"execution {view.Id} has nothing at '{path}'",
                $"Available{(document.ContainsKey(root) ? " under " + root : "")}: {(keys.Count > 0 ? string.Join(", ", keys) : "(nothing)")}",
                5);
        }
        var output = new JsonObject { ["status"] = view.Status, ["executionId"] = view.Id, ["select"] = path };
        if (omitted is not null) output["resultOmitted"] = omitted;
        if (full) { output["value"] = value?.DeepClone(); return output; }
        var budget = (long)Limit("max_result_chars");
        if (budget == 0) { output["value"] = value?.DeepClone(); return output; }
        var (shown, cut, total) = PyJson.BudgetResult(value, budget < 0 ? 0 : budget);
        output["value"] = shown?.DeepClone();
        if (cut)
        {
            output["valueTruncated"] = true;
            output["valueChars"] = total;
            output["valueShape"] = PyJson.ShapeOf(value, depth: 2, keys: 8);
            output["hint"] = "Cut to the output budget. "
                + (omitted is not null ? ReturnLess : "Select a smaller part (the shape shows what is inside), or pass --full.");
        }
        return output;
    }

    // cli.py _print_payload: the text a person reads without --json.
    static void PrintHuman(JsonObject payload)
    {
        string Pretty(JsonNode? v) => PyJson.IsString(v, out var s) ? s : Indent(v, 0);
        Out($"status: {PyJson.Str(payload["status"])}    execution: {PyJson.Str(payload["executionId"])}");
        if (payload.ContainsKey("result")) { Out("result:"); Out(Pretty(payload["result"])); }
        foreach (var key in new[]
        {
            "resultTruncated",
            "resultOmitted",
            "resultIsRepr",
            "verification",
            "valueTruncated"
        })
            if (payload[key] is { } v && !(v is JsonValue b && b.GetValueKind() == JsonValueKind.False)
                && PyJson.Str(v) != "none")
                Out(
                    $"{key}: {(PyJson.IsString(v, out var t) ? t : v.ToJsonString() == "true" ? "True" : v.ToJsonString())}");
        foreach (var key in new[] { "resultShape", "valueShape", "variables" })
            if (payload[key] is { } v) Out($"{key}: {PyJson.Dumps(v)}");
        if (payload["progress"] is JsonObject progress)
        {
            Out(
                $"{PyJson.Str(progress["phase"])} for {progress["elapsedS"]?.ToJsonString()}s: {progress["callsDone"]?.ToJsonString()} call(s) done, {progress["callsFailed"]?.ToJsonString()} failed");
            foreach (var item in progress["running"] as JsonArray ?? [])
                Out(
                    $"  step {item?["seq"]?.ToJsonString()}: {PyJson.Str(item?["tool"])}, running for {item?["forS"]?.ToJsonString()}s");
        }
        foreach (var item in payload["pending"] as JsonArray ?? [])
            Out(
                $"pending step {item?["seq"]?.ToJsonString()}: {PyJson.Str(item?["tool"])} {PyJson.Dumps(item?["args"])}  (rule: {PyJson.Str(item?["rule"]) ?? "None"})");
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
            Out(
                $"approved in advance by {PyJson.Str(grant?["by"])}: {what} of this execution{(PyJson.Str(grant?["expires"]) is { } until ? " until " + until : "")}; {grant?["calls"]?.ToJsonString() ?? "0"} call(s) so far");
        }
        foreach (var w in payload["warnings"] as JsonArray ?? [])
            Out("warning: " + (PyJson.Str(w) ?? w?.ToJsonString()));
        if (PyJson.Str(payload["logs"]) is { Length: > 0 } logs) { Out("logs:"); Out(logs.TrimEnd('\n')); }
        if (PyJson.Str(payload["hint"]) is { Length: > 0 } h2) Out("hint: " + h2);
        if (payload["stats"] is JsonObject stats)
        {
            var returned = PyJson.Canonical(payload["result"]).Length + (PyJson.Str(payload["logs"]) ?? "").Length;
            var kept = PyJson.IsInteger(stats["toolResultBytes"], out var k) ? k : 0;
            var note = "";
            if (kept > 0)
                note =
                    $" (~{Math.Max(0, Math.Min(99, (int)Math.Round(100.0 * (1.0 - returned / (double)(kept + returned)))))}% kept out of context)";
            Out(
                $"stats: {stats["toolCalls"]?.ToJsonString() ?? "0"} tool call(s), {stats["replayed"]?.ToJsonString() ?? "0"} replayed step(s), {kept} bytes of tool results stayed in the sandbox, {returned} bytes returned{note}, {stats["durationMs"]?.ToJsonString() ?? "0"} ms");
        }
    }

    // jsonutil.pretty: indent 2, ASCII, keys in their order.
    static string Indent(JsonNode? node, int level)
    {
        var pad = new string(' ', 2 * (level + 1));
        var close = new string(' ', 2 * level);
        return node switch
        {
            JsonObject o when o.Count > 0 => "{\n" + string.Join(
                ",\n",
                o.Select(p => pad + PyJson.Quote(p.Key) + ": " + Indent(p.Value, level + 1))) + "\n" + close + "}",
            JsonArray a when a.Count > 0 => "[\n" + string.Join(
                ",\n", a.Select(v => pad + Indent(v, level + 1))) + "\n" + close + "]",
            _ => PyJson.Dumps(node),
        };
    }
}
