using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OmlCodeMode.Errors;
namespace OmlCodeMode.Sandbox;

internal static partial class WindowsGuestIsolation
{
    internal static IGuestProcess Start(GuestPlan plan)
    {
        var scratch = Path.Combine(Path.GetTempPath(), "omlcm-guest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            var args = (string[])plan.Arguments.Clone();
            if (plan.Level == GuestIsolationLevel.AppContainer)
            {
                EnsureGrant(scratch, FILE_MODIFY);
                // The container cannot read the runner where it lives: give it a private copy.
                var runnerCopy = Path.Combine(scratch, Path.GetFileName(args[plan.RunnerIndex]));
                File.Copy(args[plan.RunnerIndex], runnerCopy);
                // The runner reads its sibling sandbox_runner_lib.py on first use of a feature that lives there.
                var libSource =
                    Path.Combine(
                        Path.GetDirectoryName(Path.GetFullPath(args[plan.RunnerIndex]))!, "sandbox_runner_lib.py");
                if (File.Exists(libSource)) File.Copy(libSource, Path.Combine(scratch, "sandbox_runner_lib.py"));
                args[plan.RunnerIndex] = runnerCopy;
            }
            else
            {
                SetLowLabel(scratch);
            }

            return WindowsGuestProcess.Create(plan, args, scratch);
        }
        catch
        {
            TryDeleteDir(scratch);
            throw;
        }
    }

    /// <summary>Deletes a guest's scratch folder, retrying briefly: the guest may still hold it open just after
    /// exit.</summary>
    internal static void TryDeleteDir(string dir)
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(40); // the guest is still letting go of the folder
            }
        }
    }

    internal static string BuildEnvironmentBlock(string scratch, string exeDir)
    {
        var sysRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = sysRoot,
            ["windir"] = sysRoot,
            ["SystemDrive"] = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:",
            ["TEMP"] = scratch,
            ["TMP"] = scratch,
            ["PATH"] = exeDir + ";" + Path.Combine(sysRoot, "System32"),
            ["PYTHONDONTWRITEBYTECODE"] = "1",
            ["PYTHONNOUSERSITE"] = "1",
            ["PYTHONIOENCODING"] = "utf-8",
            ["PYTHONUTF8"] = "1",
        };

        var sb = new StringBuilder();
        foreach (var (k, v) in env) sb.Append(k).Append('=').Append(v).Append('\0');
        sb.Append('\0');
        return sb.ToString();
    }

    internal static string BuildCommandLine(string exe, IEnumerable<string> args)
    {
        var sb = new StringBuilder();
        AppendArg(sb, exe);
        foreach (var a in args)
        {
            sb.Append(' ');
            AppendArg(sb, a);
        }

        return sb.ToString();
    }

    private static void AppendArg(StringBuilder sb, string arg)
    {
        if (arg.Length != 0 && arg.AsSpan().IndexOfAny(" \t\n\v\"") < 0)
        {
            sb.Append(arg);
            return;
        }

        sb.Append('"');
        for (var i = 0; i < arg.Length; i++)
        {
            var backslashes = 0;
            while (i < arg.Length && arg[i] == '\\')
            {
                backslashes++;
                i++;
            }

            if (i == arg.Length)
            {
                sb.Append('\\', backslashes * 2);
                break;
            }

            if (arg[i] == '"')
            {
                sb.Append('\\', backslashes * 2 + 1).Append('"');
            }
            else
            {
                sb.Append('\\', backslashes).Append(arg[i]);
            }
        }

        sb.Append('"');
    }

    internal static unsafe nint CreateJob(GuestPlan plan)
    {
        var job = CreateJobObjectW(0, null);
        if (job == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            var ext = default(JOBOBJECT_EXTENDED_LIMIT_INFORMATION);
            ext.BasicLimitInformation.LimitFlags =
                JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_ACTIVE_PROCESS
                    | JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION |
                (plan.MemoryLimitBytes > 0 ? JOB_OBJECT_LIMIT_PROCESS_MEMORY : 0);
            ext.BasicLimitInformation.ActiveProcessLimit = 1;
            ext.ProcessMemoryLimit = (nuint)plan.MemoryLimitBytes;
            if (SetInformationJobObject(
                job, JobObjectExtendedLimitInformation, &ext, (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            var ui = new JOBOBJECT_BASIC_UI_RESTRICTIONS { UIRestrictionsClass = JOB_OBJECT_UILIMIT_ALL };
            if (SetInformationJobObject(
                job, JobObjectBasicUIRestrictions, &ui, (uint)sizeof(JOBOBJECT_BASIC_UI_RESTRICTIONS)) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            if (plan.CpuRatePercent > 0)
            {
                var cpu = new JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
                {
                    ControlFlags = JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP,
                    CpuRate = (uint)(plan.CpuRatePercent * 100),
                };
                if (SetInformationJobObject(
                    job,
                    JobObjectCpuRateControlInformation,
                    &cpu,
                    (uint)sizeof(JOBOBJECT_CPU_RATE_CONTROL_INFORMATION)) == 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            return job;
        }
        catch
        {
            CloseHandle(job);
            throw;
        }
    }

    /// <summary>
    /// A plain job object with only KILL_ON_JOB_CLOSE (no other limit, so the isolation level "off" stays unconfined)
    /// holding the process; closing the handle kills the process and every descendant, also after the process itself
    /// has exited. Returns 0 when the job cannot be made or the process cannot be assigned (the caller falls back to a
    /// tree kill). </summary>
    internal static unsafe nint CreateKillOnCloseJob(nint hProcess)
    {
        var job = CreateJobObjectW(0, null);
        if (job == 0) return 0;
        var ext = default(JOBOBJECT_EXTENDED_LIMIT_INFORMATION);
        ext.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (SetInformationJobObject(
            job, JobObjectExtendedLimitInformation, &ext, (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)) == 0
            || AssignProcessToJobObject(job, hProcess) == 0)
        {
            CloseHandle(job);
            return 0;
        }

        return job;
    }

    /// <summary>Restricted (no privileges) copy of our own token at low integrity. Caller closes it.</summary>
    internal static unsafe nint CreateLowIntegrityToken()
    {
        nint self = 0, restricted = 0, lowSid = 0;
        try
        {
            if (OpenProcessToken(
                GetCurrentProcess(),
                TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_QUERY | TOKEN_ADJUST_DEFAULT,
                &self) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (CreateRestrictedToken(self, DISABLE_MAX_PRIVILEGE, 0, 0, 0, 0, 0, 0, &restricted) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (ConvertStringSidToSidW("S-1-16-4096", &lowSid) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            var tml = new TOKEN_MANDATORY_LABEL
            {
                Label = new SID_AND_ATTRIBUTES { Sid = lowSid, Attributes = SE_GROUP_INTEGRITY }
            };
            if (SetTokenInformation(
                restricted, TokenIntegrityLevel, &tml, (uint)sizeof(TOKEN_MANDATORY_LABEL) + GetLengthSid(lowSid)) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            var result = restricted;
            restricted = 0;
            return result;
        }
        finally
        {
            if (self != 0) CloseHandle(self);
            if (restricted != 0) CloseHandle(restricted);
            if (lowSid != 0) LocalFree(lowSid);
        }
    }

    /// <summary>
    /// AppContainer (lowbox) token with zero capabilities, made from our own token. CreateProcess with
    /// PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES fails with ERROR_FILE_NOT_FOUND unless an AppContainer profile is
    /// registered (CreateAppContainerProfile writes to HKCU); building the lowbox token directly, as Chromium's sandbox
    /// does, needs no profile. Caller closes it.
    /// </summary>
    internal static unsafe nint CreateAppContainerToken()
    {
        nint self = 0;
        try
        {
            if (OpenProcessToken(GetCurrentProcess(), TOKEN_ALL_ACCESS, &self) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            var oa = new OBJECT_ATTRIBUTES { Length = (uint)sizeof(OBJECT_ATTRIBUTES) };
            nint lowbox;
            var status = NtCreateLowBoxToken(&lowbox, self, TOKEN_ALL_ACCESS, &oa, s_containerSid, 0, 0, 0, 0);
            if (status != 0)
            {
                throw CodemodeException.ConfigError(
                    $"Could not create the AppContainer token (NTSTATUS 0x{status:X8}).",
                    "AppContainer needs Windows 8 or later; set sandbox.isolation to \"job\" on this machine.");
            }

            return lowbox;
        }
        finally
        {
            if (self != 0) CloseHandle(self);
        }
    }
}
