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

    [Fact]
    public void TestedContractIsThree() => Assert.Equal(3, OmlCli.Core.StudioLink.Studio.MaxTestedContract);
}
