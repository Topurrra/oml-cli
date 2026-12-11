using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OmlCodeMode.Errors;
namespace OmlCodeMode.Sandbox;

/// <summary>A guest started by <see cref="WindowsGuestIsolation"/>: suspended, put in its job, resumed. Disposing kills
/// the job.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsGuestProcess : IGuestProcess
{
    private readonly nint _process;
    private readonly nint _job;
    private readonly string _scratch;
    private readonly FileStream _stdin;
    private readonly FileStream _stdout;
    private readonly FileStream _stderr;
    private readonly StreamWriter _input;
    private readonly StreamReader _output;
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly RegisteredWaitHandle _exitWait;
    private readonly ProcessHandleWait _waitHandle;
    private readonly StringBuilder _stderrTail = new();
    private readonly Task _stderrPump;
    private int _disposed;

    public string Level { get; }
    public long MemoryLimitBytes { get; }
    public int ProcessId { get; }

    private WindowsGuestProcess(
        string level, nint process, int pid, nint job, string scratch, long memoryLimit,
        FileStream stdin, FileStream stdout, FileStream stderr)
    {
        Level = level;
        _process = process;
        ProcessId = pid;
        _job = job;
        _scratch = scratch;
        MemoryLimitBytes = memoryLimit;
        _stdin = stdin;
        _stdout = stdout;
        _stderr = stderr;
        _input = new StreamWriter(stdin, new UTF8Encoding(false), 4096);
        _output = new StreamReader(stdout, new UTF8Encoding(false), false, 4096);
        _waitHandle = new ProcessHandleWait(process);
        _exitWait =
            ThreadPool.RegisterWaitForSingleObject(
                _waitHandle,
                static (s, _) => ((TaskCompletionSource)s!).TrySetResult(),
                _exited,
                Timeout.Infinite,
                executeOnlyOnce: true);
        _stderrPump = Task.Run(PumpStderrAsync);
    }

    public TextWriter Input => _input;
    public TextReader Output => _output;
    public Task Exited => _exited.Task;

    public int? ExitCode
    {
        get
        {
            unsafe
            {
                uint code;
                if (WindowsGuestIsolation.GetExitCodeProcess(_process, &code) == 0
                    || code == 259 /* STILL_ACTIVE */) return null;
                return unchecked((int)code);
            }
        }
    }

    public bool MemoryLimitHit
    {
        get
        {
            if (MemoryLimitBytes <= 0) return false;
            unsafe
            {
                var ext = default(WindowsGuestIsolation.JOBOBJECT_EXTENDED_LIMIT_INFORMATION);
                uint ret;
                if (WindowsGuestIsolation.QueryInformationJobObject(
                    _job,
                    WindowsGuestIsolation.JobObjectExtendedLimitInformation,
                    &ext,
                        (uint)sizeof(WindowsGuestIsolation.JOBOBJECT_EXTENDED_LIMIT_INFORMATION), &ret) == 0)
                    return false;
                // Allocation failures happen just below the cap; within 2 MB counts as hitting it.
                return (long)ext.PeakProcessMemoryUsed >= MemoryLimitBytes - 2 * 1024 * 1024;
            }
        }
    }

    public string StderrTail
    {
        get { lock (_stderrTail) return _stderrTail.ToString(); }
    }

    internal static WindowsGuestProcess Create(GuestPlan plan, string[] args, string scratch)
    {
        var baseName = $@"\\.\pipe\omlcm-{Environment.ProcessId}-{Guid.NewGuid():N}";
        FileStream? sIn = null, sOut = null, sErr = null;
        nint cIn = 0, cOut = 0, cErr = 0;
        nint job = 0;
        try
        {
            (sIn, cIn) = CreatePipe(baseName + "-in", serverWrites: true);
            (sOut, cOut) = CreatePipe(baseName + "-out", serverWrites: false);
            (sErr, cErr) = CreatePipe(baseName + "-err", serverWrites: false);

            job = WindowsGuestIsolation.CreateJob(plan);
            var (process, pid) = Launch(plan, args, scratch, job, cIn, cOut, cErr);
            return new WindowsGuestProcess(
                plan.Level, process, pid, job, scratch, plan.MemoryLimitBytes, sIn, sOut, sErr);
        }
        catch
        {
            sIn?.Dispose();
            sOut?.Dispose();
            sErr?.Dispose();
            if (job != 0) WindowsGuestIsolation.CloseHandle(job);
            throw;
        }
        finally
        {
            // Our copies of the child ends must go, or EOF never arrives.
            if (cIn != 0) WindowsGuestIsolation.CloseHandle(cIn);
            if (cOut != 0) WindowsGuestIsolation.CloseHandle(cOut);
            if (cErr != 0) WindowsGuestIsolation.CloseHandle(cErr);
        }
    }

    /// <summary>One-instance, local-only, owner-only named pipe: overlapped server end for the host, synchronous client
    /// end for the guest.</summary>
    private static unsafe (FileStream Server, nint Client) CreatePipe(string path, bool serverWrites)
    {
        var sd = WindowsGuestIsolation.OwnerOnlySecurityDescriptor();
        nint server;
        try
        {
            var sa = new WindowsGuestIsolation.SECURITY_ATTRIBUTES
            {
                nLength = (uint)sizeof(WindowsGuestIsolation.SECURITY_ATTRIBUTES),
                lpSecurityDescriptor = sd,
            };
            server = WindowsGuestIsolation.CreateNamedPipeW(
                path,
                (serverWrites ? WindowsGuestIsolation.PIPE_ACCESS_OUTBOUND : WindowsGuestIsolation.PIPE_ACCESS_INBOUND)
                    |
                WindowsGuestIsolation.FILE_FLAG_OVERLAPPED | WindowsGuestIsolation.FILE_FLAG_FIRST_PIPE_INSTANCE,
                WindowsGuestIsolation.PIPE_REJECT_REMOTE_CLIENTS,
                1, 65536, 65536, 0, &sa);
        }
        finally
        {
            WindowsGuestIsolation.FreeLocal(sd);
        }

        if (server == -1) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var serverHandle = new SafeFileHandle(server, ownsHandle: true);
        try
        {
            var client = WindowsGuestIsolation.CreateFileW(
                path, serverWrites ? WindowsGuestIsolation.GENERIC_READ : WindowsGuestIsolation.GENERIC_WRITE,
                0, 0, WindowsGuestIsolation.OPEN_EXISTING, 0, 0);
            if (client == -1) throw new Win32Exception(Marshal.GetLastPInvokeError());
            return (
                new FileStream(serverHandle, serverWrites ? FileAccess.Write : FileAccess.Read, 0, isAsync: true),
                client);
        }
        catch
        {
            serverHandle.Dispose();
            throw;
        }
    }

    private static unsafe (nint Process, int Pid) Launch(
        GuestPlan plan, string[] args, string scratch, nint job, nint hIn, nint hOut, nint hErr)
    {
        const uint HANDLE_FLAG_INHERIT = 1;
        var appContainer = plan.Level == GuestIsolationLevel.AppContainer;
        var token =
            appContainer ? WindowsGuestIsolation.CreateAppContainerToken()
            : WindowsGuestIsolation.CreateLowIntegrityToken();
        const int attrCount = 2;
        nint attrSize = 0;
        WindowsGuestIsolation.InitializeProcThreadAttributeList(0, attrCount, 0, &attrSize);
        var attrList = Marshal.AllocHGlobal(attrSize);
        var attrInit = false;
        nint* handles = stackalloc nint[3];
        handles[0] = hIn;
        handles[1] = hOut;
        handles[2] = hErr;
        try
        {
            if (WindowsGuestIsolation.InitializeProcThreadAttributeList(attrList, attrCount, 0, &attrSize) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            attrInit = true;

            if (WindowsGuestIsolation.UpdateProcThreadAttribute(
                attrList,
                0,
                WindowsGuestIsolation.PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                handles,
                3 * sizeof(nint),
                0,
                0) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            var childPolicy = WindowsGuestIsolation.PROCESS_CREATION_CHILD_PROCESS_RESTRICTED;
            if (WindowsGuestIsolation.UpdateProcThreadAttribute(
                attrList,
                0,
                WindowsGuestIsolation.PROC_THREAD_ATTRIBUTE_CHILD_PROCESS_POLICY,
                &childPolicy,
                sizeof(uint),
                0,
                0) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            var si = default(WindowsGuestIsolation.STARTUPINFOEXW);
            si.StartupInfo.cb = (uint)sizeof(WindowsGuestIsolation.STARTUPINFOEXW);
            si.StartupInfo.dwFlags = WindowsGuestIsolation.STARTF_USESTDHANDLES;
            si.StartupInfo.hStdInput = hIn;
            si.StartupInfo.hStdOutput = hOut;
            si.StartupInfo.hStdError = hErr;
            si.lpAttributeList = attrList;

            var cmd = (WindowsGuestIsolation.BuildCommandLine(plan.Executable, args) + "\0").ToCharArray();
            var env = WindowsGuestIsolation.BuildEnvironmentBlock(scratch, Path.GetDirectoryName(plan.Executable)!);
            const uint flags =
                WindowsGuestIsolation.CREATE_SUSPENDED | WindowsGuestIsolation.CREATE_UNICODE_ENVIRONMENT |
                               WindowsGuestIsolation.EXTENDED_STARTUPINFO_PRESENT
                                   | WindowsGuestIsolation.DETACHED_PROCESS;
            var pi = default(WindowsGuestIsolation.PROCESS_INFORMATION);

            // Child ends are inheritable only for the moment of CreateProcess; the handle list limits the child to
            // exactly these three.
            for (var i = 0; i < 3; i++)
                WindowsGuestIsolation.SetHandleInformation(handles[i], HANDLE_FLAG_INHERIT, HANDLE_FLAG_INHERIT);
            int ok;
            int err;
            fixed (char* pApp = plan.Executable)
            fixed (char* pCmd = cmd)
            fixed (char* pEnv = env)
            fixed (char* pCwd = scratch)
            {
                ok =
                    WindowsGuestIsolation.CreateProcessAsUserW(token, pApp, pCmd, 0, 0, 1, flags, pEnv, pCwd, &si, &pi);
                err = Marshal.GetLastPInvokeError();
            }

            for (var i = 0; i < 3; i++) WindowsGuestIsolation.SetHandleInformation(handles[i], HANDLE_FLAG_INHERIT, 0);

            if (ok == 0)
            {
                throw CodemodeException.ConfigError(
                    $"Could not start the {plan.Level} guest '{plan.Executable}': {new Win32Exception(err).Message} (Win32 error {err}).",
                    plan.Level == GuestIsolationLevel.AppContainer
                        ? "Check that sandbox.pythonHome is an unzipped Python embeddable package, or set sandbox.isolation to \"job\"."
                        : "Set sandbox.executable to the full path of python.exe, or set sandbox.isolation to \"off\".");
            }

            if (WindowsGuestIsolation.AssignProcessToJobObject(job, pi.hProcess) == 0)
            {
                var aerr = Marshal.GetLastPInvokeError();
                WindowsGuestIsolation.TerminateProcess(pi.hProcess, 1);
                WindowsGuestIsolation.CloseHandle(pi.hThread);
                WindowsGuestIsolation.CloseHandle(pi.hProcess);
                throw CodemodeException.ConfigError(
                    $"Could not put the guest in its Job Object: {new Win32Exception(aerr).Message} (Win32 error {aerr}).",
                    "The host itself runs in a job that forbids nesting; set sandbox.isolation to \"off\" in this environment.");
            }

            WindowsGuestIsolation.ResumeThread(pi.hThread);
            WindowsGuestIsolation.CloseHandle(pi.hThread);
            return (pi.hProcess, (int)pi.dwProcessId);
        }
        finally
        {
            if (attrInit) WindowsGuestIsolation.DeleteProcThreadAttributeList(attrList);
            Marshal.FreeHGlobal(attrList);
            if (token != 0) WindowsGuestIsolation.CloseHandle(token);
        }
    }

    private async Task PumpStderrAsync()
    {
        var buf = new byte[4096];
        var decoder = new UTF8Encoding(false).GetDecoder();
        var chars = new char[4096 + 16];
        try
        {
            while (true)
            {
                var n = await _stderr.ReadAsync(buf).ConfigureAwait(false);
                if (n <= 0) break;
                var c = decoder.GetChars(buf, 0, n, chars, 0);
                lock (_stderrTail)
                {
                    _stderrTail.Append(chars, 0, c);
                    if (_stderrTail.Length > 8192) _stderrTail.Remove(0, _stderrTail.Length - 4096);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } // pipe closed
    }

    public void Kill()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        WindowsGuestIsolation.TerminateJobObject(_job, 1);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        WindowsGuestIsolation.TerminateJobObject(_job, 1);
        WindowsGuestIsolation.WaitForSingleObject(_process, 2000);
        _exitWait.Unregister(null);
        try { _input.Dispose(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } // broken pipe
        try { _output.Dispose(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } // broken pipe
        try { _stderr.Dispose(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } // broken pipe
        try { _stdin.Dispose(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } // broken pipe
        try { _stdout.Dispose(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } // broken pipe
        try { _stderrPump.Wait(500); } catch (AggregateException) { } // the pump catches its own errors; defensive
        _waitHandle.Dispose();
        WindowsGuestIsolation.CloseHandle(_job);
        WindowsGuestIsolation.CloseHandle(_process);
        WindowsGuestIsolation.TryDeleteDir(_scratch);
    }

    private sealed class ProcessHandleWait : WaitHandle
    {
        public ProcessHandleWait(nint handle)
        {
            SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: false);
        }
    }
}
