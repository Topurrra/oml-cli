using System.Globalization;
using System.Text.Json;
using OmlCli.Shared;
using OmlCli.Shared.Terminal;

namespace OmlCli.Tests.Shared;

[Collection(ProcessStateCollection.Name)]
public sealed class UsageSessionTests
{
    static readonly DateTime Origin = DateTime.UtcNow.Date.AddHours(-4).AddSeconds(55);

    readonly record struct Call(int Start, int Duration, string? Session = null, bool InRun = false);

    static JsonElement[] Sessions(params Call[] calls)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(file, calls.Select(c => JsonSerializer.Serialize(new
            {
                ts = Origin.AddSeconds(c.Start + c.Duration),
                cmd = "inspect",
                ms = c.Duration * 1000,
                session = c.Session,
                run = c.InRun,
            })));
            var result = ConsoleCapture.Run(() => UsageLog.Summary(["--file", file, "--hours", "48"]));
            Assert.Equal(0, result.Value);
            using var report = JsonDocument.Parse(result.Stdout);
            return report.RootElement.GetProperty("sessions").EnumerateArray().Select(s => s.Clone()).ToArray();
        }
        finally { File.Delete(file); }
    }

    static void Check(JsonElement session, int count, int work, int wall, int idle)
    {
        Assert.Equal(count, session.GetProperty("commands").GetInt32());
        Assert.Equal(work, session.GetProperty("omlSeconds").GetInt32());
        Assert.Equal(wall, session.GetProperty("wallSeconds").GetInt32());
        Assert.Equal(idle, session.GetProperty("betweenCommandsSeconds").GetInt32());
    }

    [Fact]
    public void Overlap_counts_both_durations_but_only_one_wall_interval()
    {
        var session = Assert.Single(Sessions(new(0, 10), new(1, 10)));
        Check(session, count: 2, work: 20, wall: 11, idle: 0);
        Assert.Equal(Origin.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            session.GetProperty("start").GetString());
        Assert.Equal(Origin.AddSeconds(11).ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture),
            session.GetProperty("end").GetString());
    }

    [Fact]
    public void Nested_and_out_of_order_completions_keep_the_outer_end_and_the_real_gap()
    {
        var session = Assert.Single(Sessions(new(2, 3), new(70, 10), new(0, 60), new(20, 2)));
        Check(session, count: 4, work: 75, wall: 80, idle: 10);
    }

    [Fact]
    public void A_gap_can_be_bridged_by_a_long_call_even_when_completion_times_are_far_apart()
    {
        var session = Assert.Single(Sessions(new(0, 5), new(4, 2400), new(2404, 5)));
        Check(session, count: 3, work: 2410, wall: 2409, idle: 0);
    }

    [Fact]
    public void Disjoint_commands_split_only_after_more_than_thirty_idle_minutes()
    {
        var sessions = Sessions(new(0, 10, "a"), new(1810, 5, "a"), new(3616, 1, "a"));
        Assert.Collection(sessions,
            s => Check(s, count: 2, work: 15, wall: 1815, idle: 1800),
            s => Check(s, count: 1, work: 1, wall: 1, idle: 0));
    }

    [Fact]
    public void Separate_agents_and_steps_inside_a_run_do_not_fill_another_sessions_idle_time()
    {
        var sessions = Sessions(new(15, 8, "b"), new(0, 10, "a"), new(30, 10, "a"), new(10, 20, "a", true));
        Assert.Collection(sessions,
            s => Check(s, count: 2, work: 20, wall: 40, idle: 20),
            s => Check(s, count: 1, work: 8, wall: 8, idle: 0));
    }
}
