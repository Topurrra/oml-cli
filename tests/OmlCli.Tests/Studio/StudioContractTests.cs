using OmlCli.Core.Models;
using OmlCli.Core.StudioLink;
using OmlCli.Shared.Studio;
using Client = OmlCli.Core.StudioLink.Studio;

namespace OmlCli.Tests.Studio;

// The MCP contract number oml reads from what Service Studio already sends (server instructions, createSessionToken description).
public sealed class StudioContractTests
{
    [Theory]
    [InlineData("Service Studio 11.55.101.65529, MCP contract 3.", 3)]
    [InlineData("Asks the user. This server speaks MCP contract 12. The skill is in", 12)]
    public void NumberIsReadFromText(string text, int expected) =>
        Assert.Equal(expected, OmlCli.Core.StudioLink.Studio.ContractNumber(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Service Studio 11.55.97")]
    public void NoNumberIsNull(string? text) => Assert.Null(OmlCli.Core.StudioLink.Studio.ContractNumber(text));

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void KnownContractsHaveNoWarning(int contract) => Assert.Null(Client.ContractInfo(contract).Warning);

    [Fact]
    public void FutureContractStillWarns() => Assert.Contains("contract 6", Client.ContractInfo(6).Warning);

    [Theory]
    [InlineData(false, "omlRefreshReferences")]
    [InlineData(true, "refreshReferences")]
    public void FullRefreshOmitsTheFilterAndUsesWriteTimeout(bool modern, string tool)
    {
        var request = Client.RefreshRequest("Orders", modern, null);
        Assert.Equal(tool, request.Tool);
        Assert.True(StudioSettings.IsWrite(request.Tool));
        Assert.Equal("Orders", request.Input["eSpaceName"]!.GetValue<string>());
        Assert.False(request.Input.ContainsKey("producers"));
    }

    [Fact]
    public void TargetedRefreshNeverFallsBackToRefreshAll()
    {
        var request = Client.RefreshRequest("Orders", true, ["Core", "Data"]);
        Assert.Equal("refreshReferences", request.Tool);
        Assert.Equal("""["Core","Data"]""", request.Input["producers"]!.ToJsonString());
        Assert.Throws<CliError>(() => Client.RefreshRequest("Orders", false, ["Core"]));
        Assert.Throws<CliError>(() => Client.RefreshRequest("Orders", true, []));
    }

    [Fact]
    public void FailedServerReadIsNotARefresh()
    {
        var reply = new System.Text.Json.Nodes.JsonObject { ["message"] = "Refresh failed: server unavailable", ["hasErrors"] = false };
        Assert.False(StudioGuards.RefreshOutcome(reply).refreshed);
    }
}
