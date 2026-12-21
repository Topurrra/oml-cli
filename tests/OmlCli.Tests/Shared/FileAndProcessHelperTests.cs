using OmlCli.Shared;

namespace OmlCli.Tests.Shared;

// AtomicFile, FileLock, ChildProcess and the OptionReader the commands share.
public sealed class FileAndProcessHelperTests : IDisposable
{
    readonly string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "oml-helpers-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(dir, recursive: true);

    [Fact]
    public void AtomicFile_writes_new_and_replaces_old_and_leaves_no_temp()
    {
        var path = Path.Combine(dir, "sub", "a.json");
        AtomicFile.WriteText(path, "one");
        AtomicFile.WriteText(path, "two");
        Assert.Equal("two", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(Path.Combine(dir, "sub")));
    }

    [Fact]
    public void AtomicFile_without_overwrite_refuses_an_existing_file_at_once()
    {
        var path = Path.Combine(dir, "b.bin");
        File.WriteAllBytes(path, [1]);
        Assert.ThrowsAny<IOException>(() => AtomicFile.Write(path, [2], overwrite: false));
        Assert.Equal([1], File.ReadAllBytes(path));
        Assert.Equal([path], Directory.GetFiles(dir));
    }

    [Fact]
    public void FileLock_waits_then_hands_the_last_error_to_fail()
    {
        var path = Path.Combine(dir, ".lock");
        using var held = FileLock.Acquire(path, TimeSpan.Zero, e => e);
        var failure = Assert.Throws<IOException>(() => FileLock.Acquire(path, TimeSpan.FromMilliseconds(100), e => e, pollMs: 10));
        Assert.True(FileLock.IsContention(failure));
    }

    [Fact]
    public void FileLock_is_free_again_after_dispose()
    {
        var path = Path.Combine(dir, ".lock");
        FileLock.Acquire(path, TimeSpan.Zero, e => e).Dispose();
        FileLock.Acquire(path, TimeSpan.Zero, e => e).Dispose();
    }

    // The memory lock used to wait 30 seconds, then say another command held it, for a folder that is not there; and
    // let a missing folder escape unexplained. A failure that waiting cannot cure goes to `fail` at once.
    [Fact]
    public void FileLock_reports_a_missing_folder_at_once_and_not_as_contention()
    {
        var path = Path.Combine(dir, "missing", ".lock");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var failure = Assert.Throws<DirectoryNotFoundException>(() => FileLock.Acquire(path, TimeSpan.FromSeconds(30), e => e));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), "waited for a failure that waiting cannot cure");
        Assert.False(FileLock.IsContention(failure));
    }

    [Fact]
    public void ChildProcess_reads_both_streams_of_a_chatty_child_without_blocking()
    {
        var big = Path.Combine(dir, "big.txt");
        File.WriteAllText(big, string.Concat(Enumerable.Repeat("0123456789abcdef\r\n", 40_000)));
        var script = Path.Combine(dir, "chatty.cmd");
        File.WriteAllText(script, $"@echo off\r\ntype \"{big}\"\r\ntype \"{big}\" 1>&2\r\nexit /b 3\r\n");
        var result = ChildProcess.Run(OperatingSystem.IsWindows() ? "cmd.exe" : "sh",
            OperatingSystem.IsWindows() ? ["/c", script] : ["-c", "cat \"$1\"; cat \"$1\" >&2; exit 3", "chatty", big], null, TimeSpan.FromSeconds(60));
        Assert.False(result.TimedOut);
        Assert.Equal(3, result.ExitCode);
        Assert.Equal(new FileInfo(big).Length, result.Stdout.Length);
        Assert.Equal(new FileInfo(big).Length, result.Stderr.Length);
    }

    [Fact]
    public void ChildProcess_kills_a_child_at_the_time_limit()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = ChildProcess.Run(OperatingSystem.IsWindows() ? "cmd.exe" : "sleep",
            OperatingSystem.IsWindows() ? ["/c", "ping -n 60 127.0.0.1 >nul"] : ["1"], null, TimeSpan.FromMilliseconds(500));
        Assert.True(result.TimedOut);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void ChildProcess_passes_stdin_and_reports_a_missing_file()
    {
        var result = ChildProcess.Run(OperatingSystem.IsWindows() ? "cmd.exe" : "grep",
            OperatingSystem.IsWindows() ? ["/c", "findstr x"] : ["x"], "axb\r\nzzz\r\n", TimeSpan.FromSeconds(30));
        Assert.Equal("axb", result.Stdout.Trim());
        Assert.ThrowsAny<System.ComponentModel.Win32Exception>(() => ChildProcess.Run(Path.Combine(dir, "nothing.exe"), [], null, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void OptionReader_strict_refuses_repeats_and_option_looking_values_with_the_given_exception()
    {
        string[] values = ["--out"], flags = ["--force"];
        Assert.Throws<ArgumentException>(() => Read(["--out", "a", "--out", "b"]));
        Assert.Throws<ArgumentException>(() => Read(["--force", "--force"]));
        Assert.Equal("--out needs a value.", Assert.Throws<ArgumentException>(() => Read(["--out", "--force"])).Message);
        Assert.Equal("--out needs a value.", Assert.Throws<ArgumentException>(() => Read(["--out"])).Message);
        var ok = Read(["x.png", "--out", "y", "--force"]);
        Assert.Equal(["x.png"], ok.Paths);
        Assert.Equal("y", ok.Get("--out"));
        Assert.True(ok.Has("--force"));
        AssetFiles.Options Read(string[] args) => AssetFiles.Parse(args, values, flags);
    }

    [Fact]
    public void OptionReader_incomplete_value_can_be_reported_as_an_unknown_option()
    {
        var failure = Assert.Throws<CommandException>(() => OptionReader.Read(["--dir"], ["--dir"], [], "hint", a => "unknown " + a, incompleteIsUnknown: true));
        Assert.Equal("unknown --dir", failure.Message);
        Assert.Equal("--dir needs a value.", Assert.Throws<CommandException>(() => OptionReader.Read(["--dir"], ["--dir"], [], "hint")).Message);
    }
}
