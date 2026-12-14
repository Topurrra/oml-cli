using System.Text.Json.Nodes;
using OmlCli.Core.Checks;
using OmlCli.Core.Models;

namespace OmlCli.Tests;

// The pure part of `oml architecture --compare`: no Service Studio.
public class ArchitectureCompareTests
{
    static (string, string) E(string a, string b) => (a, b);
    static string Edges(IEnumerable<(string from, string to)> e) => string.Join(",", e.Select(x => x.from + ">" + x.to));

    [Fact]
    public void Added_and_removed_modules_and_edges()
    {
        var d = Architecture.Diff(
            ["A", "B", "C"], ["B", "C", "D"], [E("A", "B"), E("B", "C")], [E("B", "C"), E("C", "D")]);
        Assert.Equal("D", string.Join(",", d.addedModules));
        Assert.Equal("A", string.Join(",", d.removedModules));
        Assert.Equal("C>D", Edges(d.addedEdges));
        Assert.Equal("A>B", Edges(d.removedEdges));
    }

    [Fact]
    public void Unchanged_gives_empty_lists()
    {
        var d = Architecture.Diff(["A", "B"], ["B", "A"], [E("A", "B")], [E("A", "B")]);
        Assert.Empty(d.addedModules);
        Assert.Empty(d.removedModules);
        Assert.Empty(d.addedEdges);
        Assert.Empty(d.removedEdges);
    }

    [Fact]
    public void Duplicates_count_once()
    {
        var d = Architecture.Diff(["A"], ["A", "B", "B"], [], [E("A", "B"), E("A", "B")]);
        Assert.Equal("B", string.Join(",", d.addedModules));
        Assert.Equal("A>B", Edges(d.addedEdges));
    }

    [Fact]
    public void Empty_sides()
    {
        var none = Architecture.Diff([], [], [], []);
        Assert.Empty(none.addedModules);
        Assert.Empty(none.removedEdges);
        var all = Architecture.Diff([], ["B", "A"], [], [E("B", "A")]);
        Assert.Equal("A,B", string.Join(",", all.addedModules));
        Assert.Equal("B>A", Edges(all.addedEdges));
        var gone = Architecture.Diff(["B", "A"], [], [E("B", "A")], []);
        Assert.Equal("A,B", string.Join(",", gone.removedModules));
    }

    [Fact]
    public void Order_of_input_changes_nothing_and_sorting_is_ordinal()
    {
        string[] now = ["b", "B", "a", "A", "_x"];
        (string, string)[] edges = [E("b", "a"), E("B", "A"), E("A", "b"), E("A", "B")];
        var one = Architecture.Diff([], now, [], edges);
        var two = Architecture.Diff([], now.Reverse(), [], edges.Reverse());
        Assert.Equal("A,B,_x,a,b", string.Join(",", one.addedModules));
        Assert.Equal("A>B,A>b,B>A,b>a", Edges(one.addedEdges));
        Assert.Equal(string.Join(",", one.addedModules), string.Join(",", two.addedModules));
        Assert.Equal(Edges(one.addedEdges), Edges(two.addedEdges));
    }

    [Fact]
    public void Names_are_compared_exactly()
    {
        var d = Architecture.Diff(["shop"], ["Shop"], [], []);
        Assert.Equal("Shop", string.Join(",", d.addedModules));
        Assert.Equal("shop", string.Join(",", d.removedModules));
    }

    static string Earlier(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), "oml-compare-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        return path;
    }

    [Theory]
    [InlineData("{", "not valid JSON")]
    [InlineData("[1]", "not a JSON object")]
    [InlineData("{\"schema\":2}", "schema")]
    [InlineData("{}", "schema")]
    public void Bad_earlier_file_exits_2_with_the_fix(string text, string part)
    {
        var path = Earlier(text);
        try
        {
            var e = Assert.Throws<CliError>(() => Architecture.ReadEarlier(path));
            Assert.Equal(2, e.ExitCode);
            Assert.Contains(part, e.Message);
            Assert.Contains("--json", e.Message);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Missing_earlier_file_exits_2()
    {
        var e = Assert.Throws<CliError>(() => Architecture.ReadEarlier(Path.Combine(Path.GetTempPath(), "no-such-oml.json")));
        Assert.Equal(2, e.ExitCode);
        Assert.Contains("not found", e.Message);
    }

    [Fact]
    public void Reads_modules_edges_and_since_and_builds_the_node()
    {
        var path = Earlier(
            "{\"schema\":1,\"generatedAt\":\"2026-01-01T00:00:00Z\",\"modules\":[{\"name\":\"A\"},{\"name\":\"B\"}],\"edges\":[{\"from\":\"A\",\"to\":\"B\"}]}");
        try
        {
            var earlier = Architecture.ReadEarlier(path);
            Assert.Equal("2026-01-01T00:00:00Z", earlier.since);
            var now = JsonNode.Parse(
                "{\"modules\":[{\"name\":\"B\"},{\"name\":\"C\"}],\"edges\":[{\"from\":\"C\",\"to\":\"B\"}]}")!.AsObject();
            var node = Architecture.CompareNode(earlier, "old.json", now);
            Assert.Equal(
                "{\"since\":\"2026-01-01T00:00:00Z\",\"file\":\"old.json\",\"addedModules\":[\"C\"],\"removedModules\":[\"A\"],\"addedEdges\":[{\"from\":\"C\",\"to\":\"B\"}],\"removedEdges\":[{\"from\":\"A\",\"to\":\"B\"}]}",
                node.ToJsonString());
        }
        finally { File.Delete(path); }
    }
}
