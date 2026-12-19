using OmlCli.Shared;

namespace OmlCli.Tests.Shared;

[Collection(ProcessStateCollection.Name)]
public sealed class UsageLogWriterTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    readonly string? previousLocal = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    readonly ProjectSettings previousSettings = ProjectSettings.Current;
    readonly bool previousSuppressed = UsageLog.Suppressed;
    readonly string path;

    public UsageLogWriterTests()
    {
        Environment.SetEnvironmentVariable("LOCALAPPDATA", root.FullName);
        ProjectSettings.Current = new ProjectSettings();
        UsageLog.Suppressed = false;
        path = UsageLog.DefaultPath;
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LOCALAPPDATA", previousLocal);
        ProjectSettings.Current = previousSettings;
        UsageLog.Suppressed = previousSuppressed;
        root.Delete(recursive: true);
    }

    static void Write(int id) => UsageLog.Record(["check", $"Orders{id}.oml"], 0, id, 1, "", "");

    [Fact]
    public void Disabled_logging_creates_neither_the_log_nor_its_lock()
    {
        ProjectSettings.Current = new ProjectSettings { UsageLogOff = true };
        Write(1);
        Assert.Empty(root.EnumerateFileSystemInfos());
    }

    [Fact]
    public void A_suppressed_child_skips_logging_even_with_an_enabled_snapshot()
    {
        UsageLog.Suppressed = true;
        UsageLog.Record(["check"], 0, 1, 1, "", "", logEnabled: true);
        Assert.Empty(root.EnumerateFileSystemInfos());
    }

    [Fact]
    public void A_busy_writer_skips_the_entry_and_the_next_command_can_log()
    {
        Directory.CreateDirectory(Locations.OmlFolder);
        using (FileLock.Acquire(path + ".lock", TimeSpan.Zero, e => e))
        {
            Write(1);
            Assert.False(File.Exists(path));
        }
        Write(2);
        Assert.Equal(2, Assert.Single(UsageLog.Read(path)).Ms);
    }

    [Fact]
    public void An_unwritable_log_does_not_fail_the_command_or_leave_the_lock_held()
    {
        Directory.CreateDirectory(path);
        Write(1);
        Directory.Delete(path);
        Write(2);
        Assert.Equal(2, Assert.Single(UsageLog.Read(path)).Ms);
    }

    [Fact]
    public void Concurrent_writers_keep_every_record_across_rotation_with_a_reader_open()
    {
        Directory.CreateDirectory(Locations.OmlFolder);
        // The first append crosses the threshold. Skip the padding when checking the rotated file.
        const long padding = UsageLog.MaxBytes - 1;
        using (var seed = File.Create(path)) seed.SetLength(padding);
        using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        const int count = 240;
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = 6 }, Write);
        Assert.True(File.Exists(path + ".1"));
        reader.Position = padding;
        using var text = new StreamReader(reader);
        var first = Assert.IsType<UsageLog.Row>(UsageLog.ParseLine(text.ReadLine()!, 1));
        Assert.Null(text.ReadLine());
        var rows = UsageLog.Read(path);
        Assert.Equal(count - 1, rows.Count);
        Assert.Equal(Enumerable.Range(0, count).Select(i => (long)i), rows.Select(r => r.Ms).Append(first.Ms).Order());
    }
}
