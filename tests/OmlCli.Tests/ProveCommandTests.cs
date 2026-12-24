using OmlCli.Cli;
using Xunit;

namespace OmlCli.Tests;

public sealed class ProveCommandTests
{
    [Fact]
    public void HelpExitsZero()
    {
        var exit = ProveCommand.Run(["--help"]);
        Assert.Equal(0, exit);
    }

    [Fact]
    public void RecursionGuardRefusesNestedProve()
    {
        var prev = Environment.GetEnvironmentVariable("OMLEAN_IN_PROVE");
        try
        {
            Environment.SetEnvironmentVariable("OMLEAN_IN_PROVE", "1");
            var exit = ProveCommand.Run(["replay", "--result", "r.json", "--json"]);
            Assert.Equal(4, exit);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OMLEAN_IN_PROVE", prev);
        }
    }

    [Fact]
    public void MissingOmleanReturnsExitFive()
    {
        var prev = Environment.GetEnvironmentVariable("OMLEAN_BIN");
        var prevGuard = Environment.GetEnvironmentVariable("OMLEAN_IN_PROVE");
        try
        {
            Environment.SetEnvironmentVariable("OMLEAN_IN_PROVE", null);
            Environment.SetEnvironmentVariable("OMLEAN_BIN", null);
            var exit = ProveCommand.Run(["replay", "--omlean", "/nonexistent/omlean-missing-bin", "--json"]);
            Assert.Equal(5, exit);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OMLEAN_BIN", prev);
            Environment.SetEnvironmentVariable("OMLEAN_IN_PROVE", prevGuard);
        }
    }
}
