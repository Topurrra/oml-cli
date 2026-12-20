using System.Text.Json.Nodes;
using OmlCli.CodeHost;

namespace OmlCli.Tests.Code;

public class CatalogTests
{
    static JsonObject Tool(string name, string description = "") =>
        new() { ["name"] = name, ["description"] = description };

    [Theory]
    [InlineData("a-b", "a_b")]
    [InlineData("a_b", "a-b")]
    [InlineData("a.b", "a-b")]
    public void Ambiguous_names_cannot_select_a_different_tool_during_dispatch(string first, string second)
    {
        var tools = CatalogEntry.Index("server", [Tool(first), Tool("safe"), Tool(second), Tool("a b")]);
        var only = Assert.Single(tools).Value;
        Assert.Equal("server.safe", only.Path);
    }

    [Fact]
    public void Connector_snapshots_do_not_share_descriptors()
    {
        var old = CatalogEntry.Index("server", [Tool("get-item", "old")]);
        var current = CatalogEntry.Index("server", [Tool("get_item", "current")]);

        Assert.Equal("old", old["get_item"].Description);
        Assert.Equal("server.get-item", old["get_item"].OriginalPath);
        Assert.Equal("current", current["get_item"].Description);
        Assert.Equal("server.get_item", current["get_item"].OriginalPath);
    }

    [Fact]
    public void The_same_descriptor_can_receive_different_policy_decisions()
    {
        var entry = CatalogEntry.Index("store", [Tool("get-item")])["get_item"];
        var policy = OmlPolicy.From(JsonNode.Parse("""
            {"allow": ["store.get_item"], "deny": [{"tool": "store.get-item", "args": {"key": "private"}}]}
            """)!.AsObject());
        string Decide(string key) =>
            policy.Decide(entry.Path, new JsonObject { ["key"] = key }, entry.OriginalPath).Effective;

        Assert.Equal("allow", Decide("public"));
        Assert.Equal("deny", Decide("private"));
        Assert.Equal("allow", Decide("public"));
    }
}
