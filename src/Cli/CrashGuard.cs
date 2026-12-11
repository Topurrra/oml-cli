using System.Runtime.InteropServices;
using System.Text.Json;
using OmlCli.Shared.Terminal;

namespace OmlCli.Cli;

// The last handler of an oml process: an exception nothing caught (a background thread, a thread Service Studio
// started) is printed the oml way, one JSON line on stderr with the message and the type, and the process ends with
// exit code 4 (ExitCode). 4 is oml's crash code and nothing else: 1 means findings or a failed item (check --diff,
// studio check, a step that does not stop oml batch) and 2 usage or environment, so a crash never reads as a normal
// result in CI or a batch. It is installed first thing in Program.Main, before Core or any Service Studio assembly
// loads, and it ends the process inside the handler, so no handler that runs later is ever called. Service Studio's own
// crash handling (its RuntimeImplementation subscribes to AppDomain.UnhandledException and to
// TaskScheduler.UnobservedTaskException, and starts "ServiceStudio.exe -recoverCrash <pid> ..." to report the crash)
// therefore never runs in an oml process.
static class CrashGuard
{
    internal const int ExitCode = 4;
    static int handling;

    internal static void Install()
    {
        AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
        // A task nobody awaited is not fatal (as before); it is marked observed so no later handler acts on it either.
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();
    }

    // The one line a crash prints; also what `oml crash-test` and tests/crash-check.ps1 expect.
    internal static string Line(object? exceptionObject)
    {
        var e = exceptionObject as Exception;
        while (e is System.Reflection.TargetInvocationException { InnerException: { } inner }) e = inner;
        var message = e?.Message ?? exceptionObject?.ToString() ?? "unknown exception";
        var type = e?.GetType().FullName ?? exceptionObject?.GetType().FullName ?? "unknown";
        return JsonSerializer.Serialize(
            new
            {
                error = message,
                type,
                hint = "This is a bug in oml (an unhandled exception). Report the command and this message."
            });
    }

    static void OnUnhandled(object? sender, UnhandledExceptionEventArgs args)
    {
        // A second thread that fails while the first one reports waits: the first one ends the process.
        if (Interlocked.Exchange(ref handling, 1) == 1) { Thread.Sleep(Timeout.Infinite); return; }
        try
        {
            if (TerminalOutput.Debug) Console.Error.WriteLine(args.ExceptionObject);
            Console.Error.WriteLine(Line(args.ExceptionObject));
            Console.Error.Flush();
        }
        catch { } // nothing left to report to
        // Environment.Exit runs ProcessExit handlers and can wait on a thread that holds a lock: end it after 5 s
        // regardless, with the same exit code (Process.Kill would give -1, FailFast its own code; crash-test
        // --hang-exit checks it).
        var watchdog = new Thread(() =>
        {
            Thread.Sleep(5000);
            if (OperatingSystem.IsWindows()) try
                {
                    TerminateProcess(GetCurrentProcess(), ExitCode);
                }
                catch (Exception e) when (e is DllNotFoundException
                    or EntryPointNotFoundException)
                { } // not Windows: below
            Environment.FailFast("oml: the crash handler could not end the process with exit code 4.");
        })
        { IsBackground = true };
        watchdog.Start();
        Environment.Exit(ExitCode);
    }

    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateProcess(IntPtr process, uint exitCode);
}
