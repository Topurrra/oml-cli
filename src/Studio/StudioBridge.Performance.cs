using System.Text.Json.Nodes;
using OmlCli.Shared.Terminal;

namespace OmlCli.Studio;

static partial class StudioBridge
{
    static int Performance(string[] options)
    {
        if (options is not ([] or ["--history"] or ["--reset"]))
            throw new BridgeError("Usage: oml studio performance [--history | --reset]");
        using var client = Client.Find();
        var reset = options is ["--reset"];
        if (reset && !client.Takes("status", "resetTimings"))
            throw new BridgeError("Restart Service Studio with the updated add-on to reset timings.");
        var status = client.Call("studio", "status", reset ? Args(("resetTimings", true)) : Args());
        var report = PerformanceReport(status, options is ["--history"]);
        if (reset) report["reset"] = true;
        TerminalOutput.PrintNode(report);
        return 0;
    }

    internal static JsonObject PerformanceReport(JsonNode? status, bool history)
    {
        if (Prop(Prop(status, "Timings"), "Calls") is not JsonArray calls)
            throw new BridgeError("This bridge does not report timings. Update it and restart Service Studio.");
        var operations = new JsonArray();
        var samples = calls.OfType<JsonObject>().Where(c => Int(Prop(c, "Ms")) >= 0);
        foreach (var group in samples.GroupBy(c => Text(c, "What"), StringComparer.Ordinal)
            .OrderByDescending(g => g.Sum(c => (long)Int(Prop(c, "Ms"))!.Value)))
        {
            var times = group.Select(c => Int(Prop(c, "Ms"))!.Value).Order().ToArray();
            operations.Add(Row(("name", group.Key), ("calls", times.Length),
                ("averageMs", Math.Round(times.Average(), 1)),
                ("p95Ms", times[(int)Math.Ceiling(times.Length * .95) - 1]), ("maxMs", times[^1])));
        }
        return Row(("samples", calls.Count), ("operations", operations), ("cache", Prop(status, "Cache")?.DeepClone()),
            ("history", history ? calls.DeepClone() : null));
    }
}
