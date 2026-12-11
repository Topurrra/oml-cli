using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OmlCodeMode.Errors;

namespace OmlCodeMode.Sandbox;

/// <summary>
/// Windows guest confinement (phase C1).
/// <list type="bullet">
/// <item><b>appcontainer</b>: Job Object + AppContainer (lowbox) token with zero capabilities (no network, no user
/// files). The container SID is derived from a fixed name and the lowbox token is built directly, so no AppContainer
/// profile is created and nothing is written to the registry. The SID gets read+execute on the owned Python home only,
/// and modify on a per-guest scratch folder that also holds a copy of the runner script.</item>
/// <item><b>job</b>: Job Object + low-integrity restricted token (no privileges). Cannot write user files; reads and
/// network stay open.</item> </list>
/// Both: clean environment block, python -I -B, active process limit 1 plus the child-process-restricted policy, memory
/// cap, all UI restrictions, optional CPU cap, kill on job close, no console. The guest starts suspended, joins the
/// job, then resumes. </summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsGuestIsolation
{
    internal const string ContainerName = "OmlCodeMode.Guest.v1";

    internal const string PythonHomeHint =
        "Run `omlcodemode setup-python` once (it downloads the python.org embeddable package), or unzip the 'Windows embeddable package (64-bit)' " +
        "of Python 3.13 to a folder codemode owns and set sandbox.pythonHome to that folder.";

    private static readonly object s_sidLock = new();
    private static nint s_containerSid;
    private static string? s_containerSidString;

    // ---------------------------------------------------------------- plan

    internal static GuestPlan ResolvePlan(
        string executable, string[] arguments, GuestIsolationOptions options, string mode)
    {
        string? configured =
            string.IsNullOrWhiteSpace(options.PythonHome) ? null : Path.GetFullPath(options.PythonHome);
        // config pythonHome, then <exe dir>\python, then the setup-python folder
        var home = PythonSetup.FindHome(configured);
        var homeOk = home is not null;

        if (mode == GuestIsolationLevel.AppContainer && !homeOk)
        {
            throw CodemodeException.ConfigError(
                configured is null
                    ? "sandbox.isolation is \"appcontainer\" but no Python home was found (sandbox.pythonHome is not set)."
                    : $"sandbox.pythonHome '{configured}' has no python.exe.",
                PythonHomeHint);
        }

        var level = mode == GuestIsolationLevel.Auto
            ? (homeOk ? GuestIsolationLevel.AppContainer : GuestIsolationLevel.Job)
            : mode;

        if (mode == GuestIsolationLevel.Auto && !homeOk)
        {
            GuestLauncher.WarnOnce(
                "codemode: guest isolation is 'job' (low integrity, no child processes, but it can still read files and use the network). " +
                "Run `omlcodemode setup-python` once for full isolation (shown once per home; every run result reports stats.isolation; to silence it for good, set sandbox.isolation to \"job\").",
                options.NoticeDir);
        }

        // Strip py-launcher version flags (-3, -3.13, -V:3.13): python.exe does not understand them.
        var isLauncher = IsPyLauncher(executable);
        string? versionFlag = null;
        var rest = new List<string>(arguments.Length);
        var leading = true;
        foreach (var a in arguments)
        {
            if (leading && isLauncher && IsLauncherFlag(a))
            {
                versionFlag ??= a;
                continue;
            }

            leading = false;
            rest.Add(a);
        }

        var runnerIdx = rest.FindIndex(static a => a.EndsWith(".py", StringComparison.OrdinalIgnoreCase));
        var memBytes = options.MemoryLimitMb > 0 ? (long)options.MemoryLimitMb * 1024 * 1024 : 0;
        var cpu = Math.Clamp(options.CpuRatePercent, 0, 100);

        if (level == GuestIsolationLevel.AppContainer)
        {
            if (runnerIdx < 0)
            {
                throw CodemodeException.ConfigError(
                    "sandbox.isolation \"appcontainer\" needs the guest runner script (a .py file) in sandbox.arguments.",
                    "Set sandbox.arguments to [\"<path>/sandbox/sandbox_runner.py\"].");
            }

            if (!File.Exists(rest[runnerIdx]))
            {
                throw CodemodeException.ConfigError(
                    $"Guest runner script '{rest[runnerIdx]}' not found.",
                    "Fix the .py path in sandbox.arguments.");
            }

            var sid = EnsureContainerSid();
            EnsureGrant(home!, FILE_READ_EXECUTE);
            // Strictly opt-in: only the folders listed in sandbox.readPaths, each read+execute, each re-checked here.
            foreach (var p in options.ReadPaths ?? [])
            {
                var full = GuestAccess.CheckReadPath(p);
                EnsureGrant(full, FILE_READ_EXECUTE);
            }

            // -I ignores PYTHONUTF8, so UTF-8 mode is asked for on the command line.
            var args = new List<string> { "-I", "-B", "-X", "utf8" };
            args.AddRange(rest);
            return new GuestPlan(
                level, Path.Combine(home!, "python.exe"), args.ToArray(), 4 + runnerIdx, home, memBytes, cpu, sid);
        }

        var exe = isLauncher ? ResolvePyLauncherTarget(executable, versionFlag) : ResolveOnPath(executable);
        var jobArgs = new List<string>();
        if (IsPythonLike(executable)) jobArgs.AddRange(["-I", "-B", "-X", "utf8"]);
        jobArgs.AddRange(rest);
        return new GuestPlan(GuestIsolationLevel.Job, exe, jobArgs.ToArray(), -1, null, memBytes, cpu, null);
    }

    private static bool IsPyLauncher(string exe) =>
        Path.GetFileNameWithoutExtension(exe).Equals("py", StringComparison.OrdinalIgnoreCase);

    private static bool IsLauncherFlag(string a) =>
        a.StartsWith("-V:", StringComparison.OrdinalIgnoreCase) ||
        (a.Length >= 2 && a[0] == '-' && char.IsAsciiDigit(a[1]) && a.AsSpan(1).IndexOfAnyExcept("0123456789.-") < 0);

    private static bool IsPythonLike(string exe)
    {
        var n = Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
        return n is "py" or "python" or "python3" or "pythonw" || n.StartsWith("python3.", StringComparison.Ordinal);
    }

    /// <summary>The py launcher starts python.exe as a child, which the one-process job limit forbids: run the target
    /// directly.</summary>
    private static string ResolvePyLauncherTarget(string launcher, string? versionFlag)
    {
        var want = versionFlag?.TrimStart('-');
        if (want is not null && want.StartsWith("V:", StringComparison.OrdinalIgnoreCase))
        {
            want = want[2..];
            var slash = want.IndexOf('/');
            if (slash >= 0) want = want[(slash + 1)..];
        }

        if (want is not null && want.EndsWith("-64", StringComparison.Ordinal)) want = want[..^3];

        var found = FindRegisteredPython(want);
        if (found is not null) return found;

        // Fallback: ask the launcher once.
        try
        {
            var psi = new ProcessStartInfo(launcher)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (versionFlag is not null) psi.ArgumentList.Add(versionFlag);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("import sys; sys.stdout.write(sys.executable)");
            using var p = Process.Start(psi);
            if (p is not null)
            {
                var outText = p.StandardOutput.ReadToEnd();
                if (p.WaitForExit(15_000) && p.ExitCode == 0 && File.Exists(outText.Trim()))
                    return outText.Trim();
                try { p.Kill(); }
                catch (Exception ex) when (ex is InvalidOperationException
                    or Win32Exception) { } // the probe may be gone
            }
        }
        catch (Exception) { } // any probe failure becomes the config error below

        throw CodemodeException.ConfigError(
            $"Could not find the Python that '{launcher} {versionFlag}' starts.",
            "Set sandbox.executable to the full path of python.exe.");
    }

    /// <summary>PEP 514 lookup (read-only), the same registry the py launcher reads. Plain Win32 to keep the AOT binary
    /// small.</summary>
    private static unsafe string? FindRegisteredPython(string? want)
    {
        (nint Root, uint View)[] roots =
        [
            (HKEY_CURRENT_USER, 0),
            (HKEY_LOCAL_MACHINE, KEY_WOW64_64KEY),
            (HKEY_LOCAL_MACHINE, KEY_WOW64_32KEY),
        ];

        string? best = null;
        Version? bestVersion = null;
        char* name = stackalloc char[256];
        foreach (var (root, view) in roots)
        {
            nint core;
            if (RegOpenKeyExW(root, @"Software\Python\PythonCore", 0, KEY_READ | view, &core) != 0) continue;
            try
            {
                for (uint i = 0; ; i++)
                {
                    uint len = 256;
                    if (RegEnumKeyExW(core, i, name, &len, 0, 0, 0, 0) != 0) break;
                    var tag = new string(name, 0, (int)len);
                    if (!Version.TryParse(tag.Contains('.') ? tag : tag + ".0", out var v))
                        continue; // skips 3.13-32, 3.14t, ...
                    if (want is not null && !(tag == want || tag.StartsWith(want + ".", StringComparison.Ordinal)))
                        continue;
                    var exe = RegString(core, tag + @"\InstallPath", "ExecutablePath");
                    if (exe is null && RegString(core, tag + @"\InstallPath", null) is { } dir)
                        exe = Path.Combine(dir, "python.exe");
                    if (exe is null || !File.Exists(exe)) continue;
                    if (bestVersion is null || v > bestVersion)
                    {
                        best = exe;
                        bestVersion = v;
                    }
                }
            }
            finally
            {
                RegCloseKey(core);
            }
        }

        return best;
    }

    private static unsafe string? RegString(nint key, string subKey, string? value)
    {
        uint size = 0;
        if (RegGetValueW(key, subKey, value, RRF_RT_REG_SZ, 0, null, &size) != 0 || size < 2) return null;
        var buf = new char[size / 2 + 1];
        fixed (char* p = buf)
        {
            if (RegGetValueW(key, subKey, value, RRF_RT_REG_SZ, 0, p, &size) != 0) return null;
            return new string(p, 0, (int)(size / 2)).TrimEnd('\0');
        }
    }

    private static string ResolveOnPath(string exe)
    {
        if (Path.IsPathRooted(exe))
        {
            if (File.Exists(exe)) return exe;
            throw CodemodeException.ConfigError(
                $"Sandbox executable '{exe}' not found.", "Fix sandbox.executable in codemode.json.");
        }

        string[] names = Path.HasExtension(exe) ? [exe] : [exe + ".exe", exe];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // The WindowsApps python.exe is the Microsoft Store installer stub, never a real interpreter.
            if (dir.Contains(@"\WindowsApps", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var n in names)
            {
                try
                {
                    var p = Path.Combine(dir, n);
                    if (File.Exists(p)) return p;
                }
                catch (ArgumentException) { } // a bad PATH entry
            }
        }

        throw CodemodeException.ConfigError(
            $"Could not find '{exe}' on PATH.",
            "Set sandbox.executable to the full path of python.exe.");
    }

    // ---------------------------------------------------------------- ACLs

    private static string EnsureContainerSid()
    {
        lock (s_sidLock)
        {
            if (s_containerSidString is not null) return s_containerSidString;
            unsafe
            {
                nint sid;
                var hr = DeriveAppContainerSidFromAppContainerName(ContainerName, &sid);
                if (hr != 0)
                {
                    throw CodemodeException.ConfigError(
                        $"Could not derive the AppContainer SID (HRESULT 0x{hr:X8}).",
                        "AppContainer needs Windows 8 or later; set sandbox.isolation to \"job\" on this machine.");
                }

                nint str;
                if (ConvertSidToStringSidW(sid, &str) == 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                s_containerSidString = Marshal.PtrToStringUni(str)!;
                LocalFree(str);
                s_containerSid = sid; // kept for the life of the process
            }

            return s_containerSidString;
        }
    }

    /// <summary>
    /// Adds an inheritable (OI|CI) allow ACE for the container SID unless one with these rights is already there.
    /// Plain Win32 rather than System.Security.AccessControl: same effect, much less native code in the AOT binary.
    /// SetNamedSecurityInfo propagates the inheritable ACE to existing children.
    /// </summary>
    private static unsafe void EnsureGrant(string dir, uint rights)
    {
        nint dacl, sd;
        var rc = GetNamedSecurityInfoW(dir, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, null, null, &dacl, null, &sd);
        if (rc != 0) throw new Win32Exception((int)rc);
        try
        {
            if (dacl == 0 || HasAllowAce(dacl, s_containerSid, rights)) return; // a null DACL already allows everything

            var ea = new EXPLICIT_ACCESS_W
            {
                grfAccessPermissions = rights,
                grfAccessMode = GRANT_ACCESS,
                grfInheritance = SUB_CONTAINERS_AND_OBJECTS_INHERIT,
                Trustee = new TRUSTEE_W { TrusteeForm = TRUSTEE_IS_SID, ptstrName = s_containerSid },
            };
            nint newDacl;
            rc = SetEntriesInAclW(1, &ea, dacl, &newDacl);
            if (rc != 0) throw new Win32Exception((int)rc);
            try
            {
                rc = SetNamedSecurityInfoW(dir, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, 0, 0, newDacl, 0);
                if (rc != 0) throw new Win32Exception((int)rc);
            }
            finally
            {
                LocalFree(newDacl);
            }
        }
        finally
        {
            LocalFree(sd);
        }
    }

    /// <summary>The container SID (derived from the fixed name; nothing is registered).</summary>
    internal static string ContainerSidString() => EnsureContainerSid();

    /// <summary>Adds the inheritable read+execute ACE for the container SID on <paramref name="dir"/> (no-op when
    /// already there).</summary>
    internal static void GrantRead(string dir)
    {
        EnsureContainerSid();
        EnsureGrant(dir, FILE_READ_EXECUTE);
    }

    /// <summary>True when <paramref name="dir"/> carries our inheritable read+execute ACE.</summary>
    internal static unsafe bool HasReadGrant(string dir)
    {
        EnsureContainerSid();
        nint dacl, sd;
        var rc = GetNamedSecurityInfoW(dir, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, null, null, &dacl, null, &sd);
        if (rc != 0) throw new Win32Exception((int)rc);
        try
        {
            return dacl != 0 && HasAllowAce(dacl, s_containerSid, FILE_READ_EXECUTE);
        }
        finally
        {
            LocalFree(sd);
        }
    }

    /// <summary>
    /// Removes every explicit ACE of the container SID from <paramref name="dir"/> (the SID is ours alone, so these are
    /// exactly the ACEs we added) and lets Windows drop the inherited copies on the children. Returns false when there
    /// was nothing to remove. </summary>
    internal static unsafe bool RevokeAccess(string dir)
    {
        EnsureContainerSid();
        nint dacl, sd;
        var rc = GetNamedSecurityInfoW(dir, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, null, null, &dacl, null, &sd);
        if (rc != 0) throw new Win32Exception((int)rc);
        try
        {
            if (dacl == 0 || !HasAnyAce(dacl, s_containerSid)) return false;

            var ea = new EXPLICIT_ACCESS_W
            {
                grfAccessPermissions = 0,
                grfAccessMode = REVOKE_ACCESS,
                grfInheritance = 0,
                Trustee = new TRUSTEE_W { TrusteeForm = TRUSTEE_IS_SID, ptstrName = s_containerSid },
            };
            nint newDacl;
            rc = SetEntriesInAclW(1, &ea, dacl, &newDacl);
            if (rc != 0) throw new Win32Exception((int)rc);
            try
            {
                rc = SetNamedSecurityInfoW(dir, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, 0, 0, newDacl, 0);
                if (rc != 0) throw new Win32Exception((int)rc);
            }
            finally
            {
                LocalFree(newDacl);
            }

            return true;
        }
        finally
        {
            LocalFree(sd);
        }
    }

    private static unsafe bool HasAnyAce(nint acl, nint sid)
    {
        ACL_SIZE_INFORMATION info;
        if (GetAclInformation(acl, &info, (uint)sizeof(ACL_SIZE_INFORMATION), AclSizeInformation) == 0) return false;
        for (uint i = 0; i < info.AceCount; i++)
        {
            nint ace;
            if (GetAce(acl, i, &ace) == 0) continue;
            var header = (ACE_HEADER*)ace;
            if (header->AceType != ACCESS_ALLOWED_ACE_TYPE) continue;
            if ((header->AceFlags & INHERITED_ACE) != 0) continue; // only explicit entries are ours
            if (EqualSid(ace + sizeof(ACE_HEADER) + sizeof(uint), sid) != 0) return true;
        }

        return false;
    }

    private static unsafe bool HasAllowAce(nint acl, nint sid, uint rights)
    {
        ACL_SIZE_INFORMATION info;
        if (GetAclInformation(acl, &info, (uint)sizeof(ACL_SIZE_INFORMATION), AclSizeInformation) == 0) return false;
        for (uint i = 0; i < info.AceCount; i++)
        {
            nint ace;
            if (GetAce(acl, i, &ace) == 0) continue;
            var header = (ACE_HEADER*)ace;
            const byte inheritBoth = OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE;
            if (header->AceType != ACCESS_ALLOWED_ACE_TYPE || (header->AceFlags & inheritBoth) != inheritBoth) continue;
            var mask = *(uint*)(ace + sizeof(ACE_HEADER));
            var aceSid = ace + sizeof(ACE_HEADER) + sizeof(uint);
            if ((mask & rights) == rights && EqualSid(aceSid, sid) != 0) return true;
        }

        return false;
    }

    /// <summary>Low mandatory label (no-write-up), so a low-integrity guest can write its scratch folder.</summary>
    private static unsafe void SetLowLabel(string dir)
    {
        nint sd;
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW("S:(ML;OICI;NW;;;LW)", 1, &sd, 0) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            int present, defaulted;
            nint sacl;
            if (GetSecurityDescriptorSacl(sd, &present, &sacl, &defaulted) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            var rc = SetNamedSecurityInfoW(dir, SE_FILE_OBJECT, LABEL_SECURITY_INFORMATION, 0, 0, 0, sacl);
            if (rc != 0) throw new Win32Exception((int)rc);
        }
        finally
        {
            LocalFree(sd);
        }
    }

    // ---------------------------------------------------------------- start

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

    // ---------------------------------------------------------------- Win32

    private const uint TOKEN_ALL_ACCESS = 0x000F01FF;

    // ACLs
    private const uint FILE_READ_EXECUTE = 0x001200A9; // FileSystemRights.ReadAndExecute | Synchronize
    private const uint FILE_MODIFY = 0x001301BF;       // FileSystemRights.Modify | Synchronize
    private const uint DACL_SECURITY_INFORMATION = 0x00000004;
    private const int GRANT_ACCESS = 1;
    private const int REVOKE_ACCESS = 4;
    private const byte INHERITED_ACE = 0x10;
    private const uint SUB_CONTAINERS_AND_OBJECTS_INHERIT = 0x3;
    private const int TRUSTEE_IS_SID = 0;
    private const int AclSizeInformation = 2;
    private const byte ACCESS_ALLOWED_ACE_TYPE = 0;
    private const byte OBJECT_INHERIT_ACE = 0x1;
    private const byte CONTAINER_INHERIT_ACE = 0x2;

    // Registry (read-only)
    private static readonly nint HKEY_CURRENT_USER = unchecked((nint)(int)0x80000001);
    private static readonly nint HKEY_LOCAL_MACHINE = unchecked((nint)(int)0x80000002);
    private const uint KEY_READ = 0x00020019;
    private const uint KEY_WOW64_64KEY = 0x0100;
    private const uint KEY_WOW64_32KEY = 0x0200;
    private const uint RRF_RT_REG_SZ = 0x00000002;

    // Named pipes
    internal const uint PIPE_ACCESS_INBOUND = 0x1;
    internal const uint PIPE_ACCESS_OUTBOUND = 0x2;
    internal const uint FILE_FLAG_FIRST_PIPE_INSTANCE = 0x00080000;
    internal const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    internal const uint PIPE_REJECT_REMOTE_CLIENTS = 0x8;
    internal const uint GENERIC_READ = 0x80000000;
    internal const uint GENERIC_WRITE = 0x40000000;
    internal const uint OPEN_EXISTING = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct TRUSTEE_W
    {
        public nint pMultipleTrustee;
        public int MultipleTrusteeOperation;
        public int TrusteeForm;
        public int TrusteeType;
        public nint ptstrName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EXPLICIT_ACCESS_W
    {
        public uint grfAccessPermissions;
        public int grfAccessMode;
        public uint grfInheritance;
        public TRUSTEE_W Trustee;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ACL_SIZE_INFORMATION
    {
        public uint AceCount;
        public uint AclBytesInUse;
        public uint AclBytesFree;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ACE_HEADER
    {
        public byte AceType;
        public byte AceFlags;
        public ushort AceSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SECURITY_ATTRIBUTES
    {
        public uint nLength;
        public nint lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint GetNamedSecurityInfoW(
        string name, int objectType, uint securityInfo, nint* owner, nint* group, nint* dacl, nint* sacl, nint* sd);

    [LibraryImport("advapi32.dll")]
    private static unsafe partial uint SetEntriesInAclW(
        uint count, EXPLICIT_ACCESS_W* entries, nint oldAcl, nint* newAcl);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int GetAclInformation(nint acl, void* info, uint length, int infoClass);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int GetAce(nint acl, uint index, nint* ace);

    [LibraryImport("advapi32.dll")]
    private static partial int EqualSid(nint sid1, nint sid2);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int RegOpenKeyExW(nint key, string subKey, uint options, uint desired, nint* result);

    [LibraryImport("advapi32.dll")]
    private static unsafe partial int RegEnumKeyExW(
        nint key, uint index, char* name, uint* nameLength, nint reserved, nint cls, nint clsLength, nint lastWrite);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int RegGetValueW(
        nint key, string? subKey, string? value, uint flags, nint type, void* data, uint* dataLength);

    [LibraryImport("advapi32.dll")]
    private static partial int RegCloseKey(nint key);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial nint CreateNamedPipeW(
        string name,
            uint openMode,
            uint pipeMode,
            uint maxInstances,
            uint outBufferSize,
            uint inBufferSize,
            uint defaultTimeout,
            SECURITY_ATTRIBUTES* sa);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint CreateFileW(
        string name, uint access, uint share, nint sa, uint disposition, uint flags, nint template);

    /// <summary>Owner-only security descriptor for the guest pipes. Caller LocalFrees it.</summary>
    internal static unsafe nint OwnerOnlySecurityDescriptor()
    {
        nint sd;
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW("D:P(A;;GA;;;OW)", 1, &sd, 0) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return sd;
    }

    internal static void FreeLocal(nint mem) => LocalFree(mem);

    [StructLayout(LayoutKind.Sequential)]
    private struct OBJECT_ATTRIBUTES
    {
        public uint Length;
        public nint RootDirectory;
        public nint ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtCreateLowBoxToken(
        nint* tokenHandle, nint existingToken, uint desiredAccess, OBJECT_ATTRIBUTES* objectAttributes, nint packageSid,
        uint capabilityCount, nint capabilities, uint handleCount, nint handles);

    internal const uint CREATE_SUSPENDED = 0x00000004;
    internal const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    internal const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    // DETACHED_PROCESS, not CREATE_NO_WINDOW: a console would need a conhost.exe child, which the one-process job limit
    // kills (the guest then dies with 0xC0000142). No console also means no window can ever appear.
    internal const uint DETACHED_PROCESS = 0x00000008;
    internal const uint STARTF_USESTDHANDLES = 0x00000100;
    internal const int PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002;
    internal const int PROC_THREAD_ATTRIBUTE_CHILD_PROCESS_POLICY = 0x0002000E;
    internal const uint PROCESS_CREATION_CHILD_PROCESS_RESTRICTED = 0x01;

    private const int JobObjectBasicUIRestrictions = 4;
    internal const int JobObjectExtendedLimitInformation = 9;
    private const int JobObjectCpuRateControlInformation = 15;
    private const uint JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 0x00000008;
    private const uint JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x00000100;
    private const uint JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION = 0x00000400;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    private const uint JOB_OBJECT_UILIMIT_ALL = 0x000000FF; // handles, clipboard r/w, system parameters,
    // display settings, global atoms, desktop, exit windows
    private const uint JOB_OBJECT_CPU_RATE_CONTROL_ENABLE = 0x1;
    private const uint JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP = 0x4;

    private const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const uint TOKEN_DUPLICATE = 0x0002;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint TOKEN_ADJUST_DEFAULT = 0x0080;
    private const uint DISABLE_MAX_PRIVILEGE = 0x1;
    private const int TokenIntegrityLevel = 25;
    private const uint SE_GROUP_INTEGRITY = 0x00000020;
    private const int SE_FILE_OBJECT = 1;
    private const uint LABEL_SECURITY_INFORMATION = 0x00000010;

    [StructLayout(LayoutKind.Sequential)]
    internal struct STARTUPINFOW
    {
        public uint cb;
        public nint lpReserved;
        public nint lpDesktop;
        public nint lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public nint lpReserved2;
        public nint hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct STARTUPINFOEXW
    {
        public STARTUPINFOW StartupInfo;
        public nint lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROCESS_INFORMATION
    {
        public nint hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount,
            ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_UI_RESTRICTIONS
    {
        public uint UIRestrictionsClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
    {
        public uint ControlFlags;
        public uint CpuRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public nint Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_MANDATORY_LABEL
    {
        public SID_AND_ATTRIBUTES Label;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int SetInformationJobObject(nint hJob, int infoClass, void* info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static unsafe partial int QueryInformationJobObject(
        nint hJob, int infoClass, void* info, uint length, uint* returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int AssignProcessToJobObject(nint hJob, nint hProcess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int TerminateJobObject(nint hJob, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int TerminateProcess(nint hProcess, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static unsafe partial int InitializeProcThreadAttributeList(nint list, int count, int flags, nint* size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static unsafe partial int UpdateProcThreadAttribute(
        nint list, uint flags, nint attribute, void* value, nint size, nint previous, nint returnSize);

    [LibraryImport("kernel32.dll")]
    internal static partial void DeleteProcThreadAttributeList(nint list);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    internal static unsafe partial int CreateProcessAsUserW(
        nint token,
            char* applicationName,
            char* commandLine,
            nint processAttributes,
            nint threadAttributes,
            int inheritHandles,
        uint creationFlags,
            char* environment,
            char* currentDirectory,
            STARTUPINFOEXW* startupInfo,
            PROCESS_INFORMATION* processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial uint ResumeThread(nint hThread);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static unsafe partial int GetExitCodeProcess(nint hProcess, uint* exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int SetHandleInformation(nint handle, uint mask, uint flags);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint mem);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int OpenProcessToken(nint process, uint access, nint* token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int CreateRestrictedToken(
        nint existing,
            uint flags,
            uint disableSidCount,
            nint sidsToDisable,
            uint deletePrivilegeCount,
            nint privilegesToDelete,
        uint restrictedSidCount, nint sidsToRestrict, nint* newToken);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int SetTokenInformation(nint token, int infoClass, void* info, uint length);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int ConvertStringSidToSidW(string sid, nint* psid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int ConvertSidToStringSidW(nint sid, nint* str);

    [LibraryImport("advapi32.dll")]
    private static partial uint GetLengthSid(nint sid);

    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int DeriveAppContainerSidFromAppContainerName(string name, nint* sid);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string sddl, uint revision, nint* sd, nint size);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int GetSecurityDescriptorSacl(nint sd, int* present, nint* sacl, int* defaulted);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint SetNamedSecurityInfoW(
        string name, int objectType, uint securityInfo, nint owner, nint group, nint dacl, nint sacl);
}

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
