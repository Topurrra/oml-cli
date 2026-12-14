using System.Diagnostics;
using System.Text;

namespace OmlCli.Shared;

// What a child process said and did. TimedOut: it was killed (with its children) because it ran past the limit.
internal sealed record ChildResult(string Stdout, string Stderr, int ExitCode, bool TimedOut);

// Runs one child process to the end, or kills it at the time limit. Both output streams are read as it runs, so a child
// that writes a lot cannot fill a pipe and wait for the reader that waits for it.
internal static class ChildProcess
{
    const int DrainMs = 5000;

    // stdin: written to the child, then closed; null leaves its input alone. Timeout.InfiniteTimeSpan waits for the
    // child. configure: set what is particular to this child (environment, working folder).
    // Throws Win32Exception when the file does not start, InvalidOperationException when the system gave no process.
    public static ChildResult Run(
        string file, IEnumerable<string> args, string? stdin, TimeSpan timeout, Action<ProcessStartInfo>? configure = null)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            RedirectStandardInput = stdin is not null,
            StandardInputEncoding = stdin is null ? null : new UTF8Encoding(false),
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        configure?.Invoke(info);

        using var process = Process.Start(info) ?? throw new InvalidOperationException("The process did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (stdin is not null)
        {
            try { process.StandardInput.Write(stdin); process.StandardInput.Close(); }
            catch (IOException) { } // the child ended without reading it; its exit code and output say why
        }
        if (!process.WaitForExit(timeout))
        {
            try { process.Kill(true); } catch (InvalidOperationException) { } // exited in the meantime
            return new(Done(stdout), Done(stderr), -1, TimedOut: true);
        }
        // A grandchild that still holds the pipe must not hold the command: what has arrived by now is what it said.
        Task.WaitAll([stdout, stderr], DrainMs);
        return new(Done(stdout), Done(stderr), process.ExitCode, TimedOut: false);
    }

    static string Done(Task<string> read) => read.IsCompletedSuccessfully ? read.Result : "";
}
