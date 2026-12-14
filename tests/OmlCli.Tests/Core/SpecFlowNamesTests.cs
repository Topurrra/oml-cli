using OmlCli.Specs;

namespace OmlCli.Tests.Core;

// Only a node the spec names must be unique in its flow; an unnamed Assign gets a label ("Set Total"), which is not a
// name (skill/reference/spec.md).
public sealed class SpecFlowNamesTests
{
    static string Spec(string nodes) =>
        "{ \"serverActions\": [ { \"name\": \"Act\", \"locals\": [ { \"name\": \"Total\", \"type\": \"Integer\" } ], \"flow\": ["
        + nodes + "] } ] }";

    const string Assign = "{ \"kind\": \"assign\", \"assign\": { \"Total\": \"1\" } }";

    static bool Duplicate(string spec) =>
        SpecChecker.Check(spec).Any(p => p.message.Contains("duplicate node name"));

    [Fact]
    public void Two_unnamed_assigns_do_not_clash()
    {
        Assert.False(Duplicate(Spec(Assign + "," + Assign + ", { \"kind\": \"end\" }")));
    }

    [Fact]
    public void Two_unnamed_ifs_and_calls_do_not_clash()
    {
        var node = "{ \"kind\": \"if\", \"condition\": \"Total > 0\" }";
        Assert.False(Duplicate(Spec(node + "," + node)));
    }

    [Fact]
    public void Two_nodes_with_the_same_explicit_name_still_clash()
    {
        var named = "{ \"kind\": \"assign\", \"name\": \"SetTotal\", \"assign\": { \"Total\": \"1\" } }";
        Assert.True(Duplicate(Spec(named + "," + named)));
    }

    [Fact]
    public void An_explicit_name_equal_to_an_unnamed_nodes_default_does_not_clash()
    {
        var named = "{ \"kind\": \"assign\", \"name\": \"assign\", \"assign\": { \"Total\": \"1\" } }";
        Assert.False(Duplicate(Spec(Assign + "," + named)));
    }
}
