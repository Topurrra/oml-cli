using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OmlCodeMode.Errors;

namespace OmlCodeMode.Sandbox;

/// <summary>
/// Windows guest confinement.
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

    private static readonly System.Buffers.SearchValues<char> VersionChars =
        System.Buffers.SearchValues.Create("0123456789.-");

    private static bool IsLauncherFlag(string a) =>
        a.StartsWith("-V:", StringComparison.OrdinalIgnoreCase) ||
        (a.Length >= 2 && a[0] == '-' && char.IsAsciiDigit(a[1]) && a.AsSpan(1).IndexOfAnyExcept(VersionChars) < 0);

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
                    or Win32Exception)
                { } // the probe may be gone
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
                _ = RegCloseKey(core); // best effort: the key closes with the process anyway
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
}
