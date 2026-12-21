using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;

namespace OmlCodeMode.Sandbox;

/// <summary>Isolation levels for the out-of-process Python guest (config: <c>sandbox.isolation</c>).</summary>
public static class GuestIsolationLevel
{
    /// <summary>AppContainer when an owned Python home is configured, otherwise <see cref="Job"/> (Windows); off
    /// elsewhere.</summary>
    public const string Auto = "auto";

    /// <summary>Job Object + AppContainer with zero capabilities: no network, no user files, clean
    /// environment.</summary>
    public const string AppContainer = "appcontainer";

    /// <summary>Job Object + low-integrity restricted token + clean environment. Reads and network stay open.</summary>
    public const string Job = "job";

    /// <summary>Plain child process: no confinement.</summary>
    public const string Off = "off";

    public static bool IsValid(string? value) =>
        value is not null && value.ToLowerInvariant() is Auto or AppContainer or Job or Off;
}

/// <summary>How the guest process is confined. <c>null</c> options on the executors mean <see
/// cref="GuestIsolationLevel.Off"/>.</summary>
public sealed record GuestIsolationOptions(
    string Mode = GuestIsolationLevel.Auto,
    string? PythonHome = null,
    int MemoryLimitMb = 512,
    int CpuRatePercent = 0,
    string[]? ReadPaths = null,
    string? NoticeDir = null);

/// <summary>A started guest: the protocol pipes plus lifetime control. Disposing kills it.</summary>
internal interface IGuestProcess : IDisposable
{
    string Level { get; }
    TextWriter Input { get; }
    TextReader Output { get; }
    Task Exited { get; }
    int? ExitCode { get; }
    long MemoryLimitBytes { get; }
    bool MemoryLimitHit { get; }
    string StderrTail { get; }
    void Kill();
}

/// <summary>Resolves the isolation plan once (lazily, on the first start) and starts guests with it.</summary>
public sealed class GuestLauncher
{
    private readonly string _executable;
    private readonly string[] _arguments;
    private readonly string? _workingDir;
    private readonly GuestIsolationOptions? _options;
    private readonly Lazy<GuestPlan> _plan;

    private readonly bool _cleanEnv;
    private readonly string[]? _cleanEnvAllow;

    /// <param name="cleanEnv">Opt-in: a guest that is not confined by an isolation level gets only the safe base
    /// environment, not the whole parent environment. Confined levels always get a clean block.</param> <param
    /// name="cleanEnvAllow"> Opt-in: the exact variable names an unconfined guest inherits. When given it REPLACES the
    /// built-in list (and implies a clean environment). Only SYSTEMROOT is kept besides (Windows): Python cannot start
    /// without it. Ignored by confined levels, which build their own block. </param>
    public GuestLauncher(
        string executable,
        string[]? arguments,
        string? workingDir,
        GuestIsolationOptions? options,
        bool cleanEnv = false,
        string[]? cleanEnvAllow = null)
    {
        _cleanEnv = cleanEnv;
        _cleanEnvAllow = cleanEnvAllow;
        _executable = executable;
        _arguments = arguments ?? [];
        _workingDir = workingDir;
        _options = options;
        _plan = new Lazy<GuestPlan>(ResolvePlan, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>
    /// The variables a clean-environment guest without isolation gets: the names of <paramref name="allow"/> (replacing
    /// the built-in list when not null) that <paramref name="lookup"/> finds, plus SYSTEMROOT on Windows when a list is
    /// given, because Python cannot start without it. Names match case-insensitively. </summary>
    public static Dictionary<string, string> BuildCleanEnv(Func<string, string?> lookup, string[]? allow = null)
    {
        var keep = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in allow ?? PlainGuestProcess.CleanEnvAllowList)
        {
            if (!string.IsNullOrWhiteSpace(name) && lookup(name.Trim()) is { } v) keep[name.Trim()] = v;
        }

        if (allow is not null && OperatingSystem.IsWindows() && !keep.ContainsKey("SYSTEMROOT")
            && lookup("SYSTEMROOT") is { } root)
            keep["SYSTEMROOT"] = root;
        return keep;
    }

    /// <summary>The level guests run at: off, job or appcontainer. Resolves the plan on first use (may throw a config
    /// error).</summary>
    public string Level => _plan.Value.Level;

    /// <summary>Where the one-line "how to get full isolation" warning goes. Default: stderr, once per
    /// process.</summary>
    public static Action<string> WarningSink { get; set; } = static m => Console.Error.WriteLine(m);

    private static int s_warned;

    /// <summary>Marker file written into the notice folder (the codemode home) once the warning has been shown
    /// there.</summary>
    internal const string NoticeMarkerName = ".isolation-notice";

    /// <summary>Warns once per process and, when <paramref name="noticeDir"/> is given, once per home (a marker file
    /// records it).</summary>
    internal static void WarnOnce(string message, string? noticeDir = null)
    {
        if (!string.IsNullOrWhiteSpace(noticeDir))
        {
            // Per home: creating the marker is the claim, so only the first run (or pool slot) in a home shows it.
            try
            {
                Directory.CreateDirectory(noticeDir);
                using var _ =
                    new FileStream(Path.Combine(noticeDir, NoticeMarkerName), FileMode.CreateNew, FileAccess.Write);
            }
            catch (IOException)
            {
                return; // already shown in this home
            }
            catch
            {
                // unwritable home: fall back to once per process
                if (Interlocked.Exchange(ref s_warned, 1) != 0) return;
            }

            try { WarningSink(message); } catch (Exception) { } // never fail a run over a warning
            return;
        }

        if (Interlocked.Exchange(ref s_warned, 1) == 0)
        {
            try { WarningSink(message); } catch (Exception) { } // never fail a run over a warning
        }
    }

    internal IGuestProcess Start()
    {
        if (OperatingSystem.IsMacOS())
            throw CodemodeException.ConfigError("Code Mode guest isolation is unavailable on macOS.",
                "Use direct oml commands instead.");
        var plan = _plan.Value;
        if (plan.Level == GuestIsolationLevel.Off || !OperatingSystem.IsWindows())
            return PlainGuestProcess.Start(_executable, _arguments, _workingDir, _cleanEnv, _cleanEnvAllow);

        return WindowsGuestIsolation.Start(plan);
    }

    private GuestPlan ResolvePlan()
    {
        var mode = (_options?.Mode ?? GuestIsolationLevel.Off).Trim().ToLowerInvariant();
        if (_options is null || mode == GuestIsolationLevel.Off || !OperatingSystem.IsWindows())
            return GuestPlan.Off(_executable, _arguments);

        if (!GuestIsolationLevel.IsValid(mode))
        {
            throw CodemodeException.ConfigError(
                $"Unknown sandbox.isolation '{_options.Mode}'.",
                "Use one of: auto, appcontainer, job, off.");
        }

        return WindowsGuestIsolation.ResolvePlan(_executable, _arguments, _options, mode);
    }
}

internal sealed record GuestPlan(
    string Level,
    string Executable,
    string[] Arguments,
    int RunnerIndex,
    string? PythonHome,
    long MemoryLimitBytes,
    int CpuRatePercent,
    string? ContainerSid)
{
    public static GuestPlan Off(string exe, string[] args) =>
        new(GuestIsolationLevel.Off, exe, args, -1, null, 0, 0, null);
}

/// <summary>The pre-C1 path: a plain System.Diagnostics.Process child.</summary>
internal sealed class PlainGuestProcess : IGuestProcess
{
    private readonly Process _proc;
    private readonly StringBuilder _stderr = new();

    private PlainGuestProcess(Process proc, nint job)
    {
        _proc = proc;
        _job = job;
        Exited = proc.WaitForExitAsync();
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_stderr)
            {
                _stderr.Append(e.Data).Append('\n');
                if (_stderr.Length > 8192) _stderr.Remove(0, _stderr.Length - 4096);
            }
        };
        proc.BeginErrorReadLine();
    }

    /// <summary>What a clean-environment guest may inherit: the basic system variables plus what Python and the py
    /// launcher need to start.</summary>
    internal static readonly string[] CleanEnvAllowList =
    [
        "PATH", "SYSTEMROOT", "COMSPEC", "TEMP", "TMP", "HOME", "USERPROFILE", "LANG", "LC_ALL",
        "SYSTEMDRIVE", "WINDIR", "PYTHONHOME", "PYTHONPATH", "PYTHONNOUSERSITE", "PYTHONDONTWRITEBYTECODE",
    ];

    public static PlainGuestProcess Start(
        string executable,
        string[] arguments,
        string? workingDir,
        bool cleanEnv = false,
        string[]? cleanEnvAllow = null)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };

        foreach (var a in arguments) psi.ArgumentList.Add(a);
        if (!string.IsNullOrWhiteSpace(workingDir)) psi.WorkingDirectory = workingDir;
        if (cleanEnv || cleanEnvAllow is not null)
        {
            var keep = GuestLauncher.BuildCleanEnv(Environment.GetEnvironmentVariable, cleanEnvAllow);
            psi.Environment.Clear();
            foreach (var (k, v) in keep) psi.Environment[k] = v;
        }

        Utf8Environment.Apply(psi);

        var proc = Process.Start(psi)
                   ?? throw CodemodeException.UsageError($"ExecutorStartFailed: Could not start '{executable}'.");
        // Process.Start cannot start suspended, so the job is assigned right after start. The guest only runs
        // program code (and so can only start children) after the host sends the run frame, which is later.
        nint job = 0;
        if (OperatingSystem.IsWindows())
        {
            try { job = WindowsGuestIsolation.CreateKillOnCloseJob(proc.Handle); } catch { job = 0; }
        }

        return new PlainGuestProcess(proc, job);
    }

    private nint _job;

    /// <summary>Ends the whole job (guest and descendants), or false when there is none.</summary>
    private bool CloseJob()
    {
        var job = Interlocked.Exchange(ref _job, 0);
        if (job == 0) return false;
        if (OperatingSystem.IsWindows()) WindowsGuestIsolation.CloseHandle(job);
        return true;
    }

    public string Level => GuestIsolationLevel.Off;
    public TextWriter Input => _proc.StandardInput;
    public TextReader Output => _proc.StandardOutput;
    public Task Exited { get; }
    public int? ExitCode => _proc.HasExited ? _proc.ExitCode : null;
    public long MemoryLimitBytes => 0;
    public bool MemoryLimitHit => false;

    public string StderrTail
    {
        get { lock (_stderr) return _stderr.ToString(); }
    }

    public void Kill()
    {
        // Windows: closing the job kills the guest and any descendant, even after the guest exited by itself.
        // Elsewhere (or if the job could not be made): a tree kill, which can only reach a guest that is still running;
        // children of a guest that already exited are not found (best effort).
        if (CloseJob()) return;
        try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException
            or Win32Exception)
        { } // exited between check and kill
    }

    public void Dispose()
    {
        Kill();
        try { _proc.Dispose(); } catch (Exception) { } // Dispose must not throw
    }
}

/// <summary>One program run over the NDJSON protocol on an already started guest. Shared by the subprocess executor and
/// the pool.</summary>
internal static class GuestSession
{
    public static async Task<SandboxRunResult> RunAsync(
        IGuestProcess guest,
        string code,
        IHostGateway gateway,
        int timeoutMs,
        CancellationToken ct,
        CancellationToken disposeToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeToken);
        timeoutCts.CancelAfter(timeoutMs);

        // If the guest dies but a stray copy of its pipe keeps stdout open, stop waiting shortly after the exit.
        using var exitCts = new CancellationTokenSource();
        _ = guest.Exited.ContinueWith(
            static (_, s) =>
            {
                try { ((CancellationTokenSource)s!).CancelAfter(1000); }
                catch (ObjectDisposedException) { } // the run already finished
            },
            exitCts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, exitCts.Token);

        try
        {
            await guest.Input.WriteLineAsync(
                SubprocessSandboxExecutor.BuildRunFrame(code, gateway.Helpers, gateway.ArgsJson, gateway.RunContextJson)
                    .AsMemory(),
                runCts.Token);
            await guest.Input.FlushAsync(runCts.Token);

            var run =
                await SubprocessSandboxExecutor.RunProtocolLoopAsync(guest.Output, guest.Input, gateway, runCts.Token);
            if (GotDoneFrame(run)) await WaitForOwnExitAsync(guest);
            return await FinishAsync(guest, run);
        }
        catch (PauseExecutionException)
        {
            guest.Kill();
            throw;
        }
        catch (CodemodeException)
        {
            guest.Kill();
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !disposeToken.IsCancellationRequested
            && timeoutCts.IsCancellationRequested)
        {
            guest.Kill();
            return new SandboxRunResult(
                false, null, "", new ExecutionError("Timeout", $"Program exceeded {timeoutMs} ms limit."), guest.Level);
        }
        catch (Exception ex)
        {
            guest.Kill();
            return await FinishAsync(
                guest,
                new SandboxRunResult(
                    false, null, "", new ExecutionError("SandboxCrashed", DescribeHostException(ex, guest))));
        }
    }

    /// <summary>How long a guest that sent its done frame gets to exit by itself before the host kills it.</summary>
    internal const int ExitGraceMs = 200;

    /// <summary>True when the guest ended the run with a done frame (a result or a reported error), not by dying or
    /// breaking the protocol.</summary>
    private static bool GotDoneFrame(SandboxRunResult run) =>
        run.Completed || run.Error?.Type is not ("SandboxCrashed" or "ProtocolError");

    /// <summary>
    /// The guest has said it is done, and the runner then leaves at once (os._exit), so a short wait lets it go by
    /// itself: ending a process that is already exiting costs more than waiting for it. A guest that does not exit
    /// within the grace is killed by Dispose, as before. </summary>
    private static async Task WaitForOwnExitAsync(IGuestProcess guest)
    {
        try { await guest.Exited.WaitAsync(TimeSpan.FromMilliseconds(ExitGraceMs)); }
        catch { /* still running: the caller kills it */ }
    }

    /// <summary>
    /// The message of a host-side exception plus why it happened: its type, the inner exception's message and a code
    /// where one exists (JSON position, Win32 error, HRESULT of an I/O error, the guest's exit code when it already
    /// ended). </summary>
    internal static string DescribeHostException(Exception ex, IGuestProcess? guest = null)
    {
        var parts = new List<string> { "host exception: " + ex.GetType().FullName };

        if (ex.InnerException is { } inner)
            parts.Add("inner: " + inner.GetType().Name + ": " + inner.Message);

        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case System.Text.Json.JsonException je:
                    parts.Add("JSON parse error at line " + (je.LineNumber + 1) + ", byte " + je.BytePositionInLine);
                    break;
                case System.ComponentModel.Win32Exception we:
                    parts.Add("Win32 error " + we.NativeErrorCode);
                    break;
                case IOException ioe:
                    parts.Add("HRESULT 0x" + ioe.HResult.ToString("X8", CultureInfo.InvariantCulture));
                    break;
                default:
                    continue;
            }

            break;
        }

        if (guest?.ExitCode is { } code) parts.Add("guest exit code " + code);
        return ex.Message + " [" + string.Join("; ", parts) + "]";
    }

    private static async Task<SandboxRunResult> FinishAsync(IGuestProcess guest, SandboxRunResult run)
    {
        run = run with { Isolation = guest.Level };
        if (run.Completed || guest.Level == GuestIsolationLevel.Off)
            return run;

        var type = run.Error?.Type;
        if (type is not ("SandboxCrashed" or "MemoryError" or "ProtocolError"))
            return run;

        // Give the process a moment to finish dying so the exit code and the stderr tail are complete.
        try { await guest.Exited.WaitAsync(TimeSpan.FromMilliseconds(500)); } catch { /* still running or gone */ }
        var stderr = guest.StderrTail.Trim();

        if (guest.MemoryLimitBytes > 0 &&
            (guest.MemoryLimitHit || type == "MemoryError" || stderr.Contains("MemoryError", StringComparison.Ordinal)
                ||
             stderr.Contains("out of memory", StringComparison.OrdinalIgnoreCase)))
        {
            var mb = guest.MemoryLimitBytes / (1024 * 1024);
            return run with
            {
                Error = new ExecutionError(
                    "MemoryLimit",
                    $"The guest went over its {mb} MB memory cap and was stopped.",
                    "Process less data per run, or raise sandbox.memoryLimitMb in codemode.json."),
            };
        }

        if (type != "SandboxCrashed")
            return run;

        var msg = run.Error!.Message;
        if (guest.ExitCode is { } code) msg += $" Guest exit code {code} (0x{code:X8}).";
        if (stderr.Length > 0) msg += " Guest stderr: " + (stderr.Length > 1500 ? stderr[^1500..] : stderr);
        return run with
        {
            Error = run.Error with
            {
                Message = msg,
                Hint = run.Error.Hint ?? (guest.Level == GuestIsolationLevel.AppContainer
                    ? "If the guest Python cannot start inside the AppContainer, run `omlcodemode setup-python` again (or point sandbox.pythonHome at an unzipped Python embeddable package), or set sandbox.isolation to \"job\"."
                    : "Run the same program with sandbox.isolation \"off\" to see whether the isolation causes it."),
            },
        };
    }
}
