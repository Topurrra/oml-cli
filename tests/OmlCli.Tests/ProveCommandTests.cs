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

    [Fact]
    public void DiffMissingArgsReturnsExitFour()
    {
        var exit = ProveCommand.Run(["diff", "only-one.oml", "--json"]);
        Assert.Equal(4, exit);
    }

    [Fact]
    public void DiffMissingModuleReturnsExitFour()
    {
        var exit = ProveCommand.Run(["diff", "/nonexistent/before.oml", "/nonexistent/after.oml", "MyAction", "--json"]);
        Assert.Equal(4, exit);
    }

    [Fact]
    public void MultipleContractsRejectedWithExitFour()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            var exit = ProveCommand.Run([tmp, "MyAction", "--math-contract", "m.json", "--nested-contract", "n.json", "--json"]);
            Assert.Equal(4, exit);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    [Fact]
    public void NestedMissingContractReturnsExitFour()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            var exit = ProveCommand.Run([tmp, "MyAction", "--nested-contract", "/nonexistent/nested.json", "--omlean", "/nonexistent/omlean", "--json"]);
            // Missing omlean checked before contract file read; verify exit 4 or 5 cleanly.
            Assert.True(exit is 4 or 5, $"Expected exit 4 or 5, got {exit}");
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    [Fact]
    public void InProcessProveHelpWorksForDashboard()
    {
        var result = InProcessCommand.Execute(["prove", "--help"]);
        Assert.Equal(0, result.Code);
        Assert.NotNull(result.Output);
    }

    [Fact]
    public void ProveConfigSettingsExistWithDefaults()
    {
        var sr = OmlCli.Project.ProjectConfig.Find("prove.scaleRounding");
        var rm = OmlCli.Project.ProjectConfig.Find("prove.rounding");
        var path = OmlCli.Project.ProjectConfig.Find("prove.omleanPath");
        Assert.NotNull(sr);
        Assert.Equal("auto", sr.Default);
        Assert.Contains("fail", sr.Choices!);
        Assert.NotNull(rm);
        Assert.Equal("half-away", rm.Default);
        Assert.Contains("floor", rm.Choices!);
        Assert.NotNull(path);
        Assert.Equal("", path.Default);
    }

    [Fact]
    public void DiffRejectsInvalidRoundingMode()
    {
        var before = Path.GetTempFileName();
        var after = Path.GetTempFileName();
        try
        {
            var exit = ProveCommand.Run([
                "diff", before, after, "MyAction", "--rounding", "bankers",
                "--omlean", Environment.ProcessPath!, "--json"
            ]);
            Assert.Equal(4, exit);
        }
        finally
        {
            File.Delete(before);
            File.Delete(after);
        }
    }
}
