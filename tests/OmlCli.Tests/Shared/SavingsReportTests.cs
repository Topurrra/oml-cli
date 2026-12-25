using OmlCli.Shared;

namespace OmlCli.Tests.Shared;

public sealed class SavingsReportTests
{
    [Fact]
    public void Parses_legacy_and_new_usage_rows_and_builds_savings_report()
    {
        var legacy = UsageLog.ParseLine(
            "{\"ts\":\"2026-12-25T10:00:00.000Z\",\"cmd\":\"inspect\",\"exit\":0,\"ms\":120,\"bytes\":400}",
            1);
        Assert.NotNull(legacy);
        Assert.Equal(400, legacy!.Bytes);
        Assert.Equal(0, legacy.SavedBytes);
        Assert.Null(legacy.Via);

        var modern = UsageLog.ParseLine(
            "{\"ts\":\"2026-12-26T10:00:00.000Z\",\"cmd\":\"exec git\",\"exit\":0,\"ms\":40,\"bytes\":400,\"rawBytes\":4000,\"savedBytes\":3600,\"savedMs\":450,\"via\":\"shell\"}",
            2);
        var spill = UsageLog.ParseLine(
            "{\"ts\":\"2026-12-26T10:05:00.000Z\",\"cmd\":\"inspect\",\"exit\":0,\"ms\":200,\"bytes\":800,\"rawBytes\":40800,\"savedBytes\":40000,\"savedMs\":5000,\"via\":\"spill\"}",
            3);
        Assert.NotNull(modern);
        Assert.NotNull(spill);

        var now = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        var report = SavingsReport.Build([legacy, modern!, spill!], 30, now);

        Assert.Equal(3, report["runs"]!.GetValue<int>());
        Assert.Equal(2, report["optimizedRuns"]!.GetValue<int>());
        Assert.Equal(10900, report["savedTokens"]!.GetValue<long>());
        Assert.Equal(5450, report["savedMs"]!.GetValue<long>());
        Assert.Equal("5.5s", report["savedTime"]!.GetValue<string>());
        Assert.Equal(2, report["byVia"]!.AsArray().Count);
        Assert.Equal("inspect", report["topCommands"]!.AsArray()[0]!["command"]!.GetValue<string>());

        var human = SavingsReport.FormatHuman(report);
        Assert.Contains("oml token & time savings", human);
        Assert.Contains("10.9k", human);
        Assert.Contains("5.5s", human);
    }

    [Fact]
    public void Formats_tokens_and_durations_compactly()
    {
        Assert.Equal("0", SavingsReport.FormatTokens(0));
        Assert.Equal("420", SavingsReport.FormatTokens(420));
        Assert.Equal("12.4k", SavingsReport.FormatTokens(12_400));
        Assert.Equal("2.5M", SavingsReport.FormatTokens(2_500_000));

        Assert.Equal("0s", SavingsReport.FormatDuration(0));
        Assert.Equal("320ms", SavingsReport.FormatDuration(320));
        Assert.Equal("14.2s", SavingsReport.FormatDuration(14_200));
        Assert.Equal("2m 5s", SavingsReport.FormatDuration(125_000));
        Assert.Equal("1h 12m", SavingsReport.FormatDuration(4_320_000));
    }
}
