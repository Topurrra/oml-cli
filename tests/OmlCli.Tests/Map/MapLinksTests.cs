using System.Text.Json.Nodes;
using OmlCli.Map;

namespace OmlCli.Tests.MapTests;

// The link tracing of map data, map api and map mock on a large synthetic map: 5000 wrapper actions over a REST method and
// 5000 callers that save the wrapper's output in an entity. Every chain must resolve (api out -> entity attribute), and fast:
// the old scan was quadratic and took minutes on such maps.
public class MapLinksTests
{
    [Fact]
    public void Ten_thousand_flows_resolve_every_wrapper_chain_within_five_seconds()
    {
        const int n = 5000;
        var flows = new List<(string, JsonObject)>();
        for (var i = 0; i < n; i++)
        {
            flows.Add(($"IS{i}", (JsonObject)JsonNode.Parse($$"""
                { "path": "W{{i}}", "outputs": ["Out"],
                  "calls": [{ "type": "rest", "node": "R", "api": "Api{{i}}", "target": "Get", "args": {} }],
                  "assigns": [{ "to": "Out", "value": "R.Response" }] }
                """)!));
            flows.Add(($"Core{i}", (JsonObject)JsonNode.Parse($$"""
                { "path": "C{{i}}",
                  "calls": [{ "type": "action", "node": "A", "module": "IS{{i}}", "target": "W{{i}}", "args": {} },
                            { "type": "entity", "node": "Save", "entity": "E{{i}}", "op": "create", "args": { "Source": "Rec" } }],
                  "assigns": [{ "to": "Rec.Name", "value": "A.Out.Name" }] }
                """)!));
        }
        var f = new Failures();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var links = MapCommand.Links(flows);
        watch.Stop();
        var resolved = links.Count(l => l.From.StartsWith("api:Api", StringComparison.Ordinal) && l.From.EndsWith(".Get.out:Response.Name", StringComparison.Ordinal) && l.To.StartsWith("entity:E", StringComparison.Ordinal));
        f.Check(resolved == n, $"map links: {resolved} of {n} wrapper chains resolved");
        f.Check(watch.Elapsed.TotalSeconds <= 5, $"map links: {2 * n} flows took {watch.Elapsed.TotalSeconds:0.0} s");
        f.Done();
    }
}
