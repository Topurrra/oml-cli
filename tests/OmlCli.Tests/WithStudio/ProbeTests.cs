using OmlCli.Core.Commands;
using OmlCli.Core.Models;
using OmlCli.Shared;
namespace OmlCli.Tests.WithStudio;

// The compatibility probe oml runs on a new Service Studio build (SelfTest.Run, also oml selftest and oml doctor --selftest):
// it passes on the installed build, reports the shape oml prints, and records the build in the self-test record of this
// run's scratch LOCALAPPDATA.
[Collection(StudioCollection.Name)]
public sealed class ProbeTests(StudioFixture studio) : StudioTest(studio)
{
    [Fact]
    public void The_probe_passes_on_this_build_and_records_it()
    {
        Start();
        File.WriteAllText(Locations.SelfTestRecord, "");
        var (code, report) = SelfTest.Run();
        var json = System.Text.Json.JsonSerializer.Serialize(report);
        Assert.True(code == 0, "probe: " + json);
        Assert.Matches("""^\{"serviceStudio":"[^"]+","passed":true,"failures":\[\]\}$""", json);
        Assert.True(SelfTest.Passed(Model.InstalledBuild()), "the probe did not record the build");
    }
}
