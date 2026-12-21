using System.Text.Json.Nodes;
using OmlCli.Docs;
using OmlCli.Studio;

namespace OmlCli.Tests.Docs;

public class LibraryScheduleTests
{
    [Theory]
    [InlineData("weekly", 7)]
    [InlineData("monthly", 30)]
    public void ChecksFromLastFetchOrSuccessfulCheck(string mode, int days)
    {
        var date = DateTimeOffset.UnixEpoch;
        var source = new JsonObject { ["commit"] = new string('a', 40), ["fetchedUtc"] = "1970-01-01T00:00:00Z" };
        Assert.Null(Library.NextCheck(source, null, "off"));
        Assert.Equal(date.AddDays(days), Library.NextCheck(source, null, mode));
        Assert.Equal(date.AddDays(days + 2), Library.NextCheck(source, date.AddDays(2), mode));
        source["commit"] = "local copy";
        Assert.Null(Library.NextCheck(source, null, mode));
    }

    [Fact]
    public void MissingStagedFolderRestoresOriginal()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var target = root.CreateSubdirectory("docs").FullName;
            var page = Path.Combine(target, "page.md");
            File.WriteAllText(page, "original");
            Assert.ThrowsAny<IOException>(() => Library.ReplaceSource(Path.Combine(root.FullName, "missing"), target));
            Assert.Equal("original", File.ReadAllText(page));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void PerformanceGroupsTimingsWithoutConnectionDetails()
    {
        var status = JsonNode.Parse("""{"User":"private","Timings":{"Calls":[{"What":"list","Ms":5},{"What":"list","Ms":15}]}}""");
        var summary = StudioBridge.PerformanceReport(status, false);
        Assert.Null(summary["history"]);
        Assert.Equal(10d, summary["operations"]![0]!["averageMs"]!.GetValue<double>());
        Assert.Equal(15, summary["operations"]![0]!["p95Ms"]!.GetValue<int>());
        var report = StudioBridge.PerformanceReport(status, true);
        Assert.Equal(2, report["history"]!.AsArray().Count);
        Assert.Null(report["User"]);
    }
}
