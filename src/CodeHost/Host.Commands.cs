using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;

namespace OmlCli.CodeHost;

internal sealed partial class Host
{
    int Get(string id, Options o) => Print(Record.Open(Home, id), o);

    int? Wait(string id, Options o)
    {
        var record = Record.Open(Home, id);
        // The Python host owns polling, heartbeats and recovery when the worker dies (runtime.py _settled).
        return record.Status == "running" ? NotHandled : Print(record, o);
    }

    int Approve(string id, Options o, CancellationToken ct)
    {
        if (RequireTerminal && !StdinIsTerminal())
            throw new HostError(
                "TerminalRequired",
                "approve must be run by a person at a terminal; this process has no terminal on stdin",
                "If you are an agent: do not approve your own request. Tell the user what is pending and give them this command to run in their own terminal: " + Cmd("approve", o.Id!)
                + "    If you are the user and approve from a script on purpose, set \"approval\": {\"require_terminal\": false} in .oml/codemode.json. If you are the user at a terminal and still see this, that window gives programs a pipe instead of a terminal (some POSIX-style shells on Windows do): run the command from another one.", 2);
        var standing = o.AllRemaining ? "all" : o.SameTool ? "same-tool" : null;
        if (standing is not null && (Standing == "off" || (standing == "all" && Standing != "all")))
            throw new HostError(
                "StateError",
                $"this project does not allow an approval in advance for {(standing == "all" ? "every later call" : "later calls")} (approval.standing is '{Standing}')",
                "Approve what is pending with: " + Cmd(
                    "approve",
                    o.Id!) + "    "
                        + (Standing == "same-tool" ? "Later calls to the same tools can be covered with --same-tool."
                        : "Each later call then pauses for its own approval."), 2);
        Executor();
        using var _ = Stores.FileLock(Path.Combine(Home, "executions", id + ".lock"), TimeSpan.FromSeconds(5),
            () => new HostError("Busy", $"execution {id} is in use by another process", "Try again in a moment.", 1));
        var record = Record.Open(Home, id);
        if (record.Status != "paused")
            throw new HostError(
                "StateError",
                $"execution {id} is {record.Status}, not paused",
                "Only a paused execution has something to approve.",
                2);
        RefuseOldSandbox(record, "approved");
        var age = record.PausedFor();
        if (ApprovalTtl > 0 && age > ApprovalTtl && !o.Stale)
            throw new HostError(
                "StateError",
                $"execution {id} has been paused for {Duration(age)}; approvals expire after {Duration(ApprovalTtl)} (approval.ttl_s)",
                "Run the program again so the request is current. To approve this one anyway: " + Cmd(
                    "approve", id, "--stale"), 2);
        var by = o.By ?? "human";
        var pending = record.Pending;
        var entry = new JsonObject
        {
            ["type"] = "approval",
            ["seqs"] = new JsonArray(pending.Select(p => (JsonNode?)p["seq"]!.DeepClone()).ToArray()),
            ["by"] = by
        };
        if (standing == "all") entry["standing"] = new JsonArray("*");
        else if (standing == "same-tool")
            entry["standing"] =
                new JsonArray(
                    pending.Select(p => PyJson.Str(p["name"])).Distinct().Order(StringComparer.Ordinal)
                        .Select(t => (JsonNode?)t).ToArray());
        if (Policy.Hash() != PyJson.Str(record.Start["policy_sha256"])) entry["policy_changed"] = true;
        record.Append(entry);
        var gateway = new Gateway(this, Executor());
        var outcome =
            Runtime(gateway)
                .ApproveAsync(
                    id,
                    new ApproveOptions(
                        HasTerminal: true,
                        SameTool: standing == "same-tool",
                        AllRemaining: standing == "all",
                        By: by,
            StandingTtl: ApprovalTtl > 0 ? TimeSpan.FromSeconds(ApprovalTtl) : null), RunOptions(), ct).GetAwaiter()
                .GetResult();
        var code = Finish(gateway, outcome, o);
        if (!o.Json && PyJson.Str(Record.Open(Home, id).Status) == "paused" && standing is null && Standing != "off")
            Err(
                "note: it paused again. To approve later calls to the same tools along with the pending ones, for this execution only: " + Cmd("approve", id, "--same-tool"));
        return code;
    }

    // An execution that oml's older sandbox (the 0.5.0 runner's own process) paused: this oml runs programs in the
    // engine's sandbox, so it does not resume or settle one. show and verify still read it.
    static void RefuseOldSandbox(Record record, string what)
    {
        if (PyJson.Str(record.Start["sandbox"]) == EngineSandbox) return;
        throw new HostError(
            "StateError",
            $"execution {record.Id} was paused by an older oml, whose sandbox this oml no longer runs, so it cannot be {what} here",
            $"Run the program again with oml code run. What it did so far: {Cmd("show", record.Id)}", 2);
    }

    int Reject(string id, Options o, string how)
    {
        var record = Record.Open(Home, id);
        if (how == "cancel" && record.Status == "running")
        {
            // The process that runs it watches for this file (Gateway), as a Python host's pass does.
            File.WriteAllText(
                Path.Combine(Record.Folder(Home), id + ".cancel"),
                Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                Encoding.ASCII);
            var until = DateTime.UtcNow.AddSeconds(10);
            while ((record = Record.Open(Home, id)).Status == "running" && DateTime.UtcNow < until) Thread.Sleep(250);
            var shown = Print(record, o);
            return record.Status == "running" ? 6 : shown;
        }
        if (how == "cancel" && record.Status != "paused")
            throw new HostError("StateError", $"execution {id} is already {record.Status}", null, 2);
        if (record.Status is not ("paused" or "running"))
            throw new HostError("StateError", $"execution {id} is already {record.Status}", null, 2);
        if (record.Status == "paused")
        {
            RefuseOldSandbox(record, how == "cancel" ? "cancelled" : "rejected");
            var runtime = Runtime(new Gateway(this));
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

    // cli.py cmd_show: the record's entries, one line each.
    int Show(string id, Options o)
    {
        var record = Record.Open(Home, id);
        if (o.Json)
        {
            Out(PyJson.Dumps(new JsonArray(record.Entries.Select(e => (JsonNode?)e.DeepClone()).ToArray())));
            return 0;
        }
        foreach (var e in record.Entries)
            switch (PyJson.Str(e["type"]))
            {
                case "start":
                    Out(
                        $"{Py(e["id"])}  session={Py(e["session"])}  agent={Py(e["agent"])}  policy={Py(e["policy_mode"])}");
                    break;
                case "pass_start": Out("pass " + Py(e["pass"])); break;
                case "call":
                {
                    var detail = "";
                    if (e["decision"] is { } d
                        && !(d is JsonValue dv && dv.GetValueKind() is JsonValueKind.Null or JsonValueKind.False)
                        && Py(d).Length > 0)
                        detail =
                            $"{Py(d)}({Py(e["rule"])}){(e["enforced"] is JsonValue en && en.GetValueKind() == JsonValueKind.False ? " not enforced" : "")}";
                    if (PyJson.Str(e["state"]) is "error" or "denied")
                        detail += "  " + Py((e["error"] as JsonObject)?["type"]);
                    if (e.ContainsKey("duration_ms")) detail += $"  {Py(e["duration_ms"])} ms";
                    if (PyJson.IsInteger(e["result_bytes"], out var bytes) && bytes != 0) detail += $"  {bytes} B";
                    var name = PyJson.Str(e["name"]) ?? "";
                    Out(
                        $"  {Py(e["seq"]),3}  {Py(e["kind"]),-8} {(name.Length > 28 ? name[..28] : name),-28} {Py(e["state"]),-9} {detail}");
                    break;
                }
                case "approval":
                {
                    var more = "";
                    if (e["standing"] is JsonArray { Count: > 0 } tools)
                    {
                        var names = tools.Select(PyJson.Str).ToList();
                        more =
                            ", and in advance of "
                            + (names.Contains("*") ? "every later call" : "later calls to " + string.Join(", ", names));
                    }
                    else if (PyJson.Str(e["via"]) == "standing")
                        more = ", under the approval given in advance at " + Py(e["granted"]);
                    Out(
                        $"  approval of step(s) {string.Join(", ", (e["seqs"] as JsonArray ?? []).Select(Py))} by {Py(e["by"])}{more}");
                    break;
                }
                case "pass_end": Out("  pass ended: " + Py(e["status"])); break;
                case "end": Out("end: " + Py(e["status"])); break;
                case "verify":
                    Out(
                        $"verify: {(e["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var yes) && yes ? "ok" : "FAILED")} {Py(e["detail"])}");
                    break;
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
        return ids.Skip(Math.Max(0, ids.Count - Math.Max(1, limit))).Reverse().Select(i => Record.Open(home, i))
            .ToList();
    }

    int Executions(Options o)
    {
        var rows = Listed(Home, o.Limit).Select(r => r.Summary()).ToList();
        if (o.Json) Out(PyJson.Dumps(new JsonArray(rows.Select(r => (JsonNode?)r).ToArray())));
        else if (rows.Count == 0) Out("no executions yet");
        else
            foreach (var r in rows)
                Out(
                    $"{Py(r["executionId"])}  {Py(r["status"]),-9}  session={Py(r["session"])}  agent={Py(r["agent"])}  calls={Py(r["toolCalls"])}  verified={Py(r["verification"])}");
        return 0;
    }

    // runtime.py verify: the program again against its record, calling no tool; the result and state must be the same.
    int Verify(string id, Options o, CancellationToken ct)
    {
        using var _ = Stores.FileLock(Path.Combine(Home, "executions", id + ".lock"), TimeSpan.FromSeconds(5),
            () => new HostError("Busy", $"execution {id} is in use by another process", "Try again in a moment.", 1));
        var record = Record.Open(Home, id);
        if (record.Status != "completed" || record.End is null)
            throw new HostError(
                "StateError",
                $"execution {id} is {record.Status}; only a completed execution can be verified",
                null,
                2);
        var gateway = new Gateway(this, Executor()) { Verify = true };
        ExecutionOutcome outcome;
        try { outcome = Runtime(gateway).VerifyAsync(id, RunOptions(), ct).GetAwaiter().GetResult(); }
        catch (CodemodeException e) { throw new HostError(e.Type, e.Message, e.Hint, 2); }
        var detail = "";
        var error =
            gateway.Abort
            ?? (gateway.DoneFrame is { } f && !(f["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var fine) && fine)
            ? f["error"] as JsonObject ?? new JsonObject() : null);
        if (gateway.DoneFrame is null && gateway.Abort is null)
            detail = $"{outcome.Error?.Type ?? "error"}: {outcome.Error?.Message ?? ""}";
        else if (error is not null)
            detail =
                $"{PyJson.Str(error["type"]) ?? "ProgramError"}: {PyJson.Str(error["message"]) ?? "the program failed"}";
        else
        {
            var done = gateway.DoneFrame!;
            var stateIn = record.Start["state_in"] as JsonObject ?? new JsonObject();
            var stateOut = done["state"]?.DeepClone() as JsonObject ?? new JsonObject();
            foreach (var k in done["state_untouched"] as JsonArray ?? [])
                if (PyJson.Str(k) is { } key && stateIn.ContainsKey(key) && !stateOut.ContainsKey(key))
                    stateOut[key] = stateIn[key]?.DeepClone();
            if (PyJson.Sha256Hex(PyJson.Canonical(done["result"])) != PyJson.Str(record.End["result_sha256"]))
                detail = "the replayed result differs from the recorded one";
            else if (PyJson.Sha256Hex(PyJson.Canonical(stateOut)) != PyJson.Str(record.End["state_out_sha256"]))
                detail = "the replayed state differs from the recorded one";
        }
        var ok = detail.Length == 0;
        record.Append(
            new JsonObject
            {
                ["type"] = "verify",
                ["ok"] = ok,
                ["detail"] = detail,
                ["replayed"] = gateway.Stats["replayed"]?.DeepClone()
            });
        var report = new JsonObject
        {
            ["executionId"] = id,
            ["verified"] = ok,
            ["verification"] = ok ? "replay-ok" : "replay-failed",
            ["replayedSteps"] = gateway.Stats["replayed"]?.DeepClone() ?? 0,
            ["detail"] = ok ? "the replay reproduced the recorded result and state without calling any tool" : detail,
        };
        if (o.Json) Out(PyJson.Dumps(report));
        else Out($"{PyJson.Str(report["verification"])}: {PyJson.Str(report["detail"])}");
        return ok ? 0 : 4;
    }

    static string Duration(double seconds) =>
        seconds < 90 ? FormattableString.Invariant($"{(int)seconds}s")
        : seconds < 5400 ? FormattableString.Invariant($"{Math.Round(seconds / 60)} min")
        : seconds < 2 * 86400 ? FormattableString.Invariant($"{seconds / 3600:0.0} h")
        : FormattableString.Invariant($"{seconds / 86400:0.0} days");
}
