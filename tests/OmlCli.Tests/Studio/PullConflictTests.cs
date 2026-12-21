using System.Text.Json.Nodes;
using OmlCli.Studio;

namespace OmlCli.Tests.Studio;

public sealed class PullConflictTests
{
    const string FileName = "Independent Modules/Oml222Flows.oml";

    [Theory]
    [InlineData(9, 10, "Local and remote changes detected")]
    [InlineData(9, 9, "Local changes detected")]
    [InlineData(9, null, "Local changes detected")]
    [InlineData(null, 10, "Local changes detected")]
    public void Reports_the_actual_versions_when_known(int? baseline, int? remote, string reason)
    {
        var entry = new JsonObject { ["file"] = FileName, ["sha256"] = "original", ["version"] = baseline, ["latestSeen"] = 12 };
        var row = StudioBridge.PullConflict("Oml222Flows", FileName, entry, remote, "edited");
        Assert.Equal("Oml222Flows", row["name"]!.GetValue<string>());
        Assert.Equal(FileName, row["file"]!.GetValue<string>());
        Assert.Equal(reason, row["reason"]!.GetValue<string>());
        Assert.True(row["locallyModified"]!.GetValue<bool>());
        Assert.Equal(baseline, row["baselineVersion"]?.GetValue<int>());
        Assert.Equal(remote, row["remoteVersion"]?.GetValue<int>());
    }

    [Fact]
    public void Does_not_attribute_an_untracked_file_to_a_previous_pull()
    {
        var moved = new JsonObject { ["file"] = "Other/Oml222Flows.oml", ["sha256"] = "original", ["version"] = 9 };
        foreach (var entry in new JsonObject?[] { null, moved })
        {
            var row = StudioBridge.PullConflict("Oml222Flows", FileName, entry, 10, "other");
            Assert.False(row.ContainsKey("locallyModified"));
            Assert.False(row.ContainsKey("baselineVersion"));
        }
    }
}
