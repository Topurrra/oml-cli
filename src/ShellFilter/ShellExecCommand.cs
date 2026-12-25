using System.Diagnostics;
using System.Text;

namespace OmlCli.ShellFilter;

internal static class ShellExecCommand
{
    public const string Usage =
        "Usage: oml exec [--raw] [--] <command> [args...]   (run a shell command and compress noisy output while keeping errors)";

    public static int Run(string[] args)
    {
        if (args.Length == 0 || args is ["--help" or "-h"])
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }

        var rawMode = false;
        var idx = 0;
        while (idx < args.Length)
        {
            if (args[idx] == "--") { idx++; break; }
            if (args[idx] == "--raw") { rawMode = true; idx++; continue; }
            break;
        }
        if (idx >= args.Length)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        var executable = args[idx];
        var cmdArgs = args[(idx + 1)..];
        var toolName = AnsiAndText.BaseToolName(executable);

        var psi = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in cmdArgs) psi.ArgumentList.Add(a);

        var watch = Stopwatch.StartNew();
        Process proc;
        try
        {
            proc = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start '{executable}'.");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Console.Error.WriteLine($"oml exec: {e.Message}");
            return 127;
        }

        string stdoutText;
        string stderrText;
        int exitCode;
        using (proc)
        {
            var errTask = proc.StandardError.ReadToEndAsync();
            stdoutText = proc.StandardOutput.ReadToEnd();
            stderrText = errTask.GetAwaiter().GetResult();
            proc.WaitForExit();
            exitCode = proc.ExitCode;
        }
        watch.Stop();
        var combinedRaw = string.IsNullOrEmpty(stderrText) ? stdoutText
            : string.IsNullOrEmpty(stdoutText) ? stderrText
            : stdoutText.TrimEnd('\n') + "\n" + stderrText;

        if (rawMode)
        {
            if (stdoutText.Length > 0) Console.Out.Write(stdoutText);
            if (stderrText.Length > 0) Console.Error.Write(stderrText);
            var b = Encoding.UTF8.GetByteCount(combinedRaw);
            UsageLog.Record(["exec", toolName], exitCode, watch.ElapsedMilliseconds, b, "", "", rawBytes: 0, via: "shell");
            return exitCode;
        }

        var filtered = ShellFilterEngine.Compress(executable, cmdArgs, stdoutText);
        var filteredErr = string.IsNullOrEmpty(stderrText)
            ? new ShellFilterEngine.FilterResult("", false, false)
            : ShellFilterEngine.Compress(executable, cmdArgs, stderrText);

        var outText = filtered.Output;
        var errText = filteredErr.Output;
        var truncated = filtered.Truncated || filteredErr.Truncated;

        string? teePath = null;
        if (exitCode != 0 || truncated)
        {
            teePath = ShellTee.SaveRaw(toolName, combinedRaw, exitCode, truncated);
            if (teePath is not null)
            {
                if (exitCode != 0 && errText.Length > 0)
                    errText += ShellTee.FormatHint(teePath);
                else
                    outText += ShellTee.FormatHint(teePath);
            }
        }

        if (outText.Length > 0)
        {
            Console.Out.Write(outText);
            if (!outText.EndsWith('\n')) Console.Out.Write('\n');
        }
        if (errText.Length > 0)
        {
            Console.Error.Write(errText);
            if (!errText.EndsWith('\n')) Console.Error.Write('\n');
        }

        var rawBytes = Encoding.UTF8.GetByteCount(combinedRaw);
        var sentBytes = Encoding.UTF8.GetByteCount(outText) + Encoding.UTF8.GetByteCount(errText);
        UsageLog.Record(
            ["exec", toolName],
            exitCode,
            watch.ElapsedMilliseconds,
            sentBytes,
            "",
            errText,
            rawBytes: rawBytes > 0 ? rawBytes : 0,
            via: "shell");
        return exitCode;
    }
}
