using System.Text.Json.Nodes;
using OmlCli.Core.Models;
using OmlCli.Specs;

namespace OmlCli.Tests.Core;

// A secret site property's default is never printed (Service Studio's own MCP never merges it either). The checks that
// need a module are in WithStudio/SecretSitePropertyStudioTests.cs.
public sealed class SecretSitePropertyTests
{
    const string Placeholder = "placeholder-not-a-value";

    static string Spec(string property) => "{ \"siteProperties\": [" + property + "] }";

    [Theory]
    [InlineData("\"secret\": true")]
    [InlineData("\"isSecret\": true")]
    public void Spec_check_warns_about_a_secret_default(string flag)
    {
        var problems = SpecChecker.Check(
            Spec("{ \"name\": \"ApiKey\", \"default\": \"" + Placeholder + "\", " + flag + " }"));
        var warning = Assert.Single(problems);
        Assert.StartsWith("warning ", warning.message, StringComparison.Ordinal);
        Assert.Equal("siteProperties[0].default", warning.path);
        Assert.Contains("ApiKey", warning.message, StringComparison.Ordinal);
        Assert.Contains("Service Center", warning.message, StringComparison.Ordinal);
        Assert.DoesNotContain(Placeholder, warning.message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{ \"name\": \"Limit\", \"type\": \"Integer\", \"default\": \"5\" }")]
    [InlineData("{ \"name\": \"ApiKey\", \"secret\": true }")]
    [InlineData("{ \"name\": \"ApiKey\", \"secret\": false, \"default\": \"x\" }")]
    public void Spec_check_is_quiet_without_a_secret_default(string property) =>
        Assert.Empty(SpecChecker.Check(Spec(property)));

    [Fact]
    public void Query_answer_masks_site_property_defaults_unless_known_not_secret()
    {
        var data = JsonNode.Parse(
            "{ \"Root\": { \"SiteProperties\": [ { \"Name\": \"A\", \"DefaultValue\": \"" + Placeholder
            + "\", \"IsSecret\": true }, { \"Name\": \"B\", \"DefaultValue\": \"plain\", \"IsSecret\": false },"
            + " { \"Name\": \"C\", \"DefaultValue\": \"" + Placeholder + "\" } ],"
            + " \"Entities\": [ { \"Name\": \"E\", \"DefaultValue\": \"kept\" } ] } }")!;
        Assert.True(SecretValue.MaskQuery(data));
        var rows = data["Root"]!["SiteProperties"]!.AsArray();
        Assert.Equal(SecretValue.Mask, rows[0]!["DefaultValue"]!.GetValue<string>());
        Assert.Equal("plain", rows[1]!["DefaultValue"]!.GetValue<string>());
        Assert.Equal(SecretValue.Mask, rows[2]!["DefaultValue"]!.GetValue<string>());
        Assert.Equal("kept", data["Root"]!["Entities"]![0]!["DefaultValue"]!.GetValue<string>());
        Assert.DoesNotContain(Placeholder, data.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Query_answer_without_site_properties_is_unchanged()
    {
        var data = JsonNode.Parse("{ \"Root\": { \"Name\": \"M\" } }")!;
        Assert.False(SecretValue.MaskQuery(data));
        Assert.Equal("{\"Root\":{\"Name\":\"M\"}}", data.ToJsonString());
    }
}
