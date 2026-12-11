using System.Globalization;
using System.Text.Json.Nodes;
using OmlCodeMode.Models;

namespace OmlCli.CodeHost;

internal sealed partial class Host
{
    // A full id, a unique prefix, "last", or a log file's name: across both hosts' executions, newest by start time.
    static string? ResolveId(string home, string reference)
    {
        var name = Path.GetFileName(reference.Replace('\\', '/'));
        if (name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) name = name[..^6];
        var dir = Record.Folder(home);
        if (!Directory.Exists(dir)) return null;
        var ids =
            Directory.GetFiles(dir, "ex_*.jsonl").Select(Path.GetFileNameWithoutExtension).OfType<string>().ToList();
        if (name == "last")
            return ids.OrderByDescending(Started).ThenByDescending(x => x, StringComparer.Ordinal).FirstOrDefault();
        if (ids.Contains(name)) return name;
        var matches = ids.Where(x => x.StartsWith(name, StringComparison.Ordinal)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    // ex_20261204T101112123456_abcd (Python) or ex_20261204101112123_abcdef (OmlCodeMode).
    static DateTime Started(string id)
    {
        var stamp = id.Length > 3 ? id[3..].Split('_')[0] : "";
        if (stamp.Length >= 21 && stamp[8] == 'T'
            && DateTime.TryParseExact(
                stamp[..15],
                "yyyyMMdd'T'HHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var p))
            return p.AddTicks(long.Parse(stamp[15..21], CultureInfo.InvariantCulture) * 10);
        if (stamp.Length >= 17
            && DateTime.TryParseExact(
                stamp[..17],
                "yyyyMMddHHmmssfff",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var c))
            return c;
        return DateTime.MinValue;
    }

    // The outcome of a pass: written to the record, then printed to the caller.
    int Finish(Gateway gateway, ExecutionOutcome outcome, Options o)
    {
        var record =
            gateway.Record
            ?? throw new HostError(
                "Error", outcome.Error?.Message ?? "the execution did not start", outcome.Error?.Hint, 1);
        var stats = gateway.Stats;
        if (outcome.Status == ExecutionStatus.Paused) AppendPaused(record, gateway, stats);
        else if (outcome.Status == ExecutionStatus.Completed && gateway.DoneFrame is { } done)
        {
            var (result, fits) = AppendCompleted(record, gateway, done, stats);
            return Print(record, o, fits ? null : result, stats);
        }
        else AppendFailed(record, gateway, outcome, stats);
        return Print(record, o, null, stats);
    }

    static void AppendPaused(Record record, Gateway gateway, JsonObject stats) =>
        record.Append(
            new JsonObject
            {
                ["type"] = "pass_end",
                ["pass"] = gateway.PassNo,
                ["status"] = "paused",
                ["pending"] = new JsonArray(gateway.Pending.Select(s => (JsonNode?)s).ToArray()),
                ["stats"] = stats.DeepClone()
            });

    // The session state the program left, its result and warnings go into the record; Fits says whether the result is
    // kept there.
    (JsonNode? Result, bool Fits) AppendCompleted(Record record, Gateway gateway, JsonObject done, JsonObject stats)
    {
        var start = record.Start;
        var stateIn = start["state_in"] as JsonObject ?? new JsonObject();
        var stateOut = done["state"] as JsonObject ?? new JsonObject();
        foreach (var k in done["state_untouched"] as JsonArray ?? [])
            if (PyJson.Str(k) is { } key && stateIn.ContainsKey(key) && !stateOut.ContainsKey(key))
                stateOut[key] = stateIn[key]?.DeepClone();
        var (set, delete, warnings) = StateDelta(PyJson.Str(start["session"]) ?? "default", stateIn, stateOut);
        Stores.ApplyDelta(Home, PyJson.Str(start["session"]) ?? "default", set, delete);
        if (stateIn.Count > 0 && !record.Calls.Values.Any(c => PyJson.Str(c["kind"]) == "tool"))
            warnings.Add(
                "No tool was called, although state was not empty when this program started: the result came from state or from the program alone. If you expected work to be done, check state for a value an earlier program left (a flag, a saved result) and run again.");
        foreach (var note in (done["notes"] as JsonArray ?? []).Take(5))
            warnings.Add(PyJson.Str(note) is { } n ? (n.Length > 600 ? n[..600] : n) : note?.ToJsonString() ?? "");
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
            ["state_delta"] = new JsonObject
            {
                ["set"] =
                    new JsonArray(
                        set.Select(p => (JsonNode?)p.Key)
                            .Order(
                                Comparer<JsonNode?>.Create(
                                    (a, b) => string.CompareOrdinal(a!.GetValue<string>(), b!.GetValue<string>())))
                                        .ToArray()),
                ["delete"] = new JsonArray(delete.Select(d => (JsonNode?)d).ToArray())
            },
            ["logs"] = gateway.Logs,
            ["logs_dropped"] = gateway.LogsDropped,
            ["stats"] = stats.DeepClone(),
            ["warnings"] = new JsonArray(warnings.Select(w => (JsonNode?)w).ToArray()),
        });
        return (result, fits);
    }

    void AppendFailed(Record record, Gateway gateway, ExecutionOutcome outcome, JsonObject stats)
    {
        var error = gateway.Abort?.DeepClone() as JsonObject;
        JsonObject vars = new();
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
                omittedList =
                    new JsonArray(
                        vars.Select(p => (JsonNode?)new JsonObject { ["name"] = p.Key, ["chars"] = 0 }).ToArray());
                vars = new JsonObject();
            }
        }
        if (error is null)
        {
            error = new JsonObject
            {
                ["type"] = outcome.Error?.Type ?? "Error",
                ["message"] = outcome.Error?.Message ?? "failed"
            };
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

    (JsonObject Set, List<string> Delete, List<string> Warnings) StateDelta(
        string session, JsonObject before, JsonObject after)
    {
        var changed = new JsonObject();
        foreach (var (k, v) in after)
            if (!before.ContainsKey(k) || PyJson.Canonical(before[k]) != PyJson.Canonical(v))
                changed[k] = v?.DeepClone();
        var deleted =
            before.Select(p => p.Key).Where(k => !after.ContainsKey(k)).Order(StringComparer.Ordinal).ToList();
        var warnings = new List<string>();
        var limit = Limit("max_state_bytes");
        var current = Stores.LoadSession(Home, session);
        foreach (var k in deleted) current.Remove(k);
        JsonObject Merged()
        {
            var m = (JsonObject)current.DeepClone();
            foreach (var (k, v) in changed) m[k] = v?.DeepClone();
            return m;
        }
        while (changed.Count > 0 && PyJson.Canonical(Merged()).Length > limit)
        {
            var biggest = changed.OrderByDescending(p => PyJson.Canonical(p.Value).Length).First().Key;
            warnings.Add(
                $"state['{biggest}'] was not saved: the session state would exceed {(long)limit} bytes (limits.max_state_bytes)");
            changed.Remove(biggest);
        }
        return (changed, deleted, warnings);
    }
}
