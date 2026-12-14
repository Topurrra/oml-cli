using OmlCli.Shared.Terminal;
using CoreCli = OmlCli.Core.Commands.Cli;

namespace OmlCli.Tests.Gates;

// Core's commands.* gate (src/Core/Commands/Cli.cs) comes from the launcher (CoreEntry.Connect). A Core nobody connected
// used to run every command, publish and install included, as if no switch were off; now it runs nothing.
[Collection(ProcessStateCollection.Name)]
public class CoreGateTests
{
    [Theory]
    [InlineData("publish", "App.oml")]
    [InlineData("install", "App.oml", "--yes")]
    [InlineData("inspect", "App.oml")]
    public void A_core_without_its_gate_runs_nothing(params string[] line)
    {
        var gate = CoreCli.Gate;
        try
        {
            CoreCli.Gate = null;
            var (code, stdout, _) = ConsoleCapture.Run(() => CoreCli.Run(Path.GetTempPath(), line));
            Assert.Equal(2, code);
            Assert.Contains("runs nothing", stdout);
            Assert.Contains("oml.exe", stdout);
        }
        finally { CoreCli.Gate = gate; }
    }
}
