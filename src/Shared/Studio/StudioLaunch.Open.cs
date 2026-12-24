using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace OmlCli.Shared.Studio;

static partial class StudioLaunch
{
    // Whether opening a .oml file now starts a new Service Studio process: no ServiceStudio.exe of the install that
    // opens it runs in this Windows session. That install is the folder of the program that opens the file: the test
    // seam (OpenWith), else the .oml file association, else Locations.ServiceStudio. A file opened in a running Service
    // Studio is taken to open there, in no new window (not yet verified live: tests/live-pass.md, as the header says).
    // Any doubt (not Windows, no folder, a process that cannot be read) is yes: the open counts.
    internal static bool StartsStudio()
    {
        if (OperatingSystem.IsMacOS())
        {
            var runningMac = Process.GetProcessesByName("ServiceStudio");
            try
            {
                if (runningMac.Length == 0) return true;
                var expectedMac = OpenerProgram() is { } op ? Path.GetFullPath(op) : null;
                foreach (var p in runningMac)
                {
                    try
                    {
                        var file = p.MainModule?.FileName;
                        if (file is null || expectedMac is null
                            || string.Equals(Path.GetFullPath(file), expectedMac, StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception
                        or ArgumentException or NotSupportedException or IOException)
                    {
                        return false;
                    }
                }
                return true;
            }
            finally { foreach (var p in runningMac) p.Dispose(); }
        }
        if (!OperatingSystem.IsWindows() || OpenerFolder() is not { } folder) return true;
        var expected = LongPath(Path.Combine(folder, "ServiceStudio.exe"));
        int session;
        using (var own = Process.GetCurrentProcess()) session = own.SessionId;
        var running = Process.GetProcessesByName("ServiceStudio");
        try
        {
            foreach (var p in running)
            {
                try
                {
                    if (p.SessionId != session) continue;
                    var handle = OpenProcess(QueryLimitedInformation, false, p.Id);
                    if (handle == IntPtr.Zero) continue;
                    try
                    {
                        if (ImagePath(handle) is { } image
                            && string.Equals(
                                LongPath(Path.GetFullPath(image)),
                                expected,
                                StringComparison.OrdinalIgnoreCase)) return false;
                    }
                    finally { CloseHandle(handle); }
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception
                    or ArgumentException or NotSupportedException
                    or IOException)
                { }   // a process that ended or cannot be read does not count as running
            }
            return true;
        }
        finally { foreach (var p in running) p.Dispose(); }
    }

    // True while the launch Begin took the slot for is a stand-in host's (see IsFakeHost); LogPermitLaunch reads it.
    static bool lastLaunchFake;

    // A host that is not OutSystems' Service Studio: the program exists and its file version names another company (a
    // test's fake ServiceStudio.exe, a .cmd launcher). A program that is missing or cannot be read counts as the real
    // one: the guard stays on whenever there is a doubt. Never decided by an environment variable, so no setting moves
    // a real launch out of the machine's record.
    internal static bool IsFakeHost(string? program)
    {
        // Mach-O app hosts have no Windows company metadata. Never classify one as a test double.
        if (program is null || OperatingSystem.IsMacOS()) return false;
        try
        {
            if (!File.Exists(program)) return false;
            return FileVersionInfo.GetVersionInfo(program).CompanyName is not { } company
                || !company.Contains("OutSystems", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        { return false; }
    }

    // The record folder and lock name of stand-in hosts: the temp folder of this process (regress gives every unit its
    // own).
    static string FakeRecordFolder() => Path.Combine(Path.GetTempPath(), "oml-cli");
    static string FakeScope()
    {
        var folder = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\', '/').ToLowerInvariant();
        return "oml-studio-launch-fake-" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(folder)), 0, 6);
    }

    // The test seam for the program that opens a .oml file: the hidden command-line option --open-with <program>, taken
    // from the command line in Program.Run by TakeOpenWith and kept in process memory (AppContext, which the launcher
    // and Core share). It is never read from the environment, a child process does not inherit it, and a call that
    // comes through oml mcp or oml code carries no such option. It is accepted only for a stand-in host (IsFakeHost: an
    // existing program that is not OutSystems' own), so it cannot name the real ServiceStudio.exe, and it picks nothing
    // that an agent could not start by itself: every launch rule (a person, one at a time, the limit, the permit) is
    // checked before the program runs.
    const string OpenWithKey = "oml.studio.openWith";
    const string OpenWithOption = "--open-with";

    static string? OpenWith => AppContext.GetData(OpenWithKey) as string;

    // Takes --open-with <program> out of the command line. error: why the program is not accepted (null when it is or
    // none was given).
    internal static string[] TakeOpenWith(string[] args, out string? error)
    {
        error = null;
        var at = Array.IndexOf(args, OpenWithOption);
        if (at < 0) return args;
        var rest = args.Take(at).Concat(args.Skip(at + 2)).ToArray();
        try
        {
            var program = at + 1 < args.Length ? Path.GetFullPath(args[at + 1]) : null;
            if (program is null || !IsFakeHost(program)) error = $"Unknown option {OpenWithOption}.";
            else AppContext.SetData(OpenWithKey, program);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException)
        {
            error = $"Unknown option {OpenWithOption}.";
        }
        return rest;
    }

    // The program that opens a .oml file (see StartsStudio): the test seam (OpenWith), else the file association's
    // executable, else Locations.ServiceStudio's ServiceStudio.exe; null when it cannot be told.
    static string? OpenerProgram()
    {
        try
        {
            if (OpenWith is { } fake) return fake;
            if (OperatingSystem.IsWindows())
            {
                var size = 4096;
                var exe = new StringBuilder(size);
                if (AssocQueryString(0, AssocExecutable, ".oml", null, exe, ref size) == 0 && exe.Length > 0)
                    return Path.GetFullPath(exe.ToString());
            }
            return Locations.ServiceStudio is { Length: > 0 } studio
                ? Path.Combine(Path.GetFullPath(studio), Locations.StudioExecutable) : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or ArgumentException
            or NotSupportedException or IOException or System.Security.SecurityException)
        { return null; }
    }

    // The folder of the program that opens a .oml file (see StartsStudio), or null.
    static string? OpenerFolder()
    {
        try
        {
            if (OpenWith is { } fake) return Path.GetDirectoryName(fake);
            var size = 4096;
            var exe = new StringBuilder(size);
            if (AssocQueryString(0, AssocExecutable, ".oml", null, exe, ref size) == 0 && exe.Length > 0)
                return Path.GetDirectoryName(Path.GetFullPath(exe.ToString()));
            return Locations.ServiceStudio is { Length: > 0 } studio ? Path.GetFullPath(studio) : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or ArgumentException
            or NotSupportedException or IOException or System.Security.SecurityException)
        { return null; }
    }

    // The path with 8.3 short names (RUNNER~1) spelled out, so two spellings of one file compare equal; as given when
    // it fails.
    static string LongPath(string path)
    {
        var buffer = new StringBuilder(32768);
        return GetLongPathName(path, buffer, buffer.Capacity) is var n && n > 0 && n < buffer.Capacity
            ? buffer.ToString() : path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet
        .Unicode, EntryPoint = "GetLongPathNameW")]
    static extern int GetLongPathName(
            string shortPath, StringBuilder longPath, int length);
    const int AssocExecutable = 2;   // ASSOCSTR_EXECUTABLE
    [DllImport("shlwapi.dll", CharSet = CharSet
        .Unicode, EntryPoint = "AssocQueryStringW")]
    static extern int AssocQueryString(
            int flags, int str, string assoc, string? extra, StringBuilder? output, ref int length);

    // Opens a .oml file in Service Studio (its file association), or in the test seam's program (OpenWith). When this
    // starts a new Service Studio (none of the install runs), it starts outside the caller's job and console
    // (StartDetached), so closing the terminal that ran oml does not close it; a file handed to a Service Studio that
    // runs already starts nothing.
    public static void OpenFile(string path)
    {
        if (OpenWith is { } fake)
        {
            var pid = StartDetached(Quote(fake) + " " + Quote(path), null, gui: false, out _);
            LogPermitLaunch("open " + path, pid);
            return;
        }
        // Only a .oml file is ever shell-opened here (the callers check it already; this keeps any other file type from
        // running).
        if (!IsOmlFile(path))
            throw new InvalidOperationException($"Only a .oml file opens in Service Studio, not {path}.");
        // "start" is cmd's ShellExecute: the same association the shell open used, with no parsing of the association's
        // command. cmd itself starts detached, so what it starts is not in the caller's job either. A path cmd would
        // read as more than a name (% ! ") is shell-opened as before.
        if (OperatingSystem.IsWindows() && StartsStudio() && path.IndexOfAny(['%', '!', '"', '^', '&']) < 0
            && Path.Combine(Environment.SystemDirectory, "cmd.exe") is { } cmd && File.Exists(cmd))
        {
            StartDetached(Quote(cmd) + " /c start \"\" " + Quote(path), null, gui: false, out _);
            LogPermitLaunch("open " + path, null);
            return;
        }
        if (OperatingSystem.IsMacOS())
        {
            var fullPath = Path.GetFullPath(path);
            if (StudioBridgeRpc.TryCall("openFile", new System.Text.Json.Nodes.JsonObject { ["path"] = fullPath }, out _, out var bridgeErr, timeoutSeconds: 15))
            {
                LogPermitLaunch("open " + fullPath, null);
                return;
            }
            if (bridgeErr is not null && !bridgeErr.Contains("Unknown tool", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(bridgeErr);

            var studioExe = OpenerProgram()
                ?? Path.Combine(Locations.ServiceStudio, Locations.StudioExecutable);
            if (!File.Exists(studioExe))
                throw new FileNotFoundException(
                    $"Service Studio executable not found at {studioExe}. Install Service Studio 11 or set OML_STUDIO_APP.",
                    studioExe);
            var macStart = new ProcessStartInfo(studioExe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(studioExe) ?? "",
                RedirectStandardOutput = false,
                RedirectStandardError = false,
            };
            macStart.ArgumentList.Add(fullPath);
            using var macProc = Process.Start(macStart);
            LogPermitLaunch("open " + fullPath, ProcessId(macProc));
            return;
        }
        using var shell = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        LogPermitLaunch("open " + path, ProcessId(shell));
    }

    internal static List<string> SplitCommandLine(string commandLine)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        foreach (var ch in commandLine)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
                continue;
            }
            if (!inQuotes && char.IsWhiteSpace(ch))
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                continue;
            }
            current.Append(ch);
            hasToken = true;
        }
        if (hasToken) tokens.Add(current.ToString());
        return tokens;
    }

    static string Quote(string s) => "\"" + s + "\"";

    // Starts a program outside the caller's job object and console, and returns its process id. A terminal (Windows
    // Terminal, VS Code's, a CI agent) can put its whole tree in a job object with kill-on-close, and a program that
    // shares the caller's console is closed with it: Process.Start with UseShellExecute does neither, so Service Studio
    // ended when the terminal that ran oml studio start was closed. CREATE_BREAKAWAY_FROM_JOB leaves the job (refused
    // with access denied when the job does not allow breakaway: then it starts without, and inJob says so),
    // DETACHED_PROCESS (gui) or CREATE_NO_WINDOW (a console program such as cmd or a test's launcher) leaves the
    // console, and CREATE_NEW_PROCESS_GROUP keeps the caller's Ctrl+C away. The caller's environment is inherited
    // (DOTNET_STARTUP_HOOKS is set for this process only).
    internal static int? StartDetached(string commandLine, string? workingDirectory, bool gui, out bool inJob)
    {
        inJob = false;
        if (!OperatingSystem.IsWindows())
        {
            var parts = SplitCommandLine(commandLine);
            if (parts.Count == 0)
                throw new InvalidOperationException("Cannot start an empty command line.");
            var infoNonWin = new ProcessStartInfo(parts[0])
            {
                UseShellExecute = false,
                WorkingDirectory = workingDirectory ?? ""
            };
            for (var i = 1; i < parts.Count; i++)
                infoNonWin.ArgumentList.Add(parts[i]);
            using var p = Process.Start(infoNonWin);
            return ProcessId(p);
        }
        const uint NewProcessGroup = 0x200, Detached = 0x8, NoWindow = 0x08000000, Breakaway =
            0x01000000, UnicodeEnvironment = 0x400;
        var flags = NewProcessGroup | (gui ? Detached : NoWindow) | UnicodeEnvironment;
        // 1. Leave the job (CREATE_BREAKAWAY_FROM_JOB); the job must allow it, else access denied (5).
        var info = new StartupInfoEx { Startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfoEx>() } };
        var line = new StringBuilder(commandLine);
        if (CreateProcess(
            null,
            line,
            IntPtr.Zero,
            IntPtr.Zero,
            false,
            flags | Breakaway,
            IntPtr.Zero,
            workingDirectory,
            ref info,
            out var created)) return Finish(created, false, out inJob);
        var error = Marshal.GetLastWin32Error();
        if (error != 5) throw new System.ComponentModel.Win32Exception(error);
        // 2. The job does not allow breakaway: plain start, the program stays in the caller's job (inJob says so, and
        // the
        //    caller tells the person to start Service Studio from a terminal that allows it, or from the Start menu).
        //    Never name another process (Explorer) as the parent: that is parent-process spoofing (MITRE ATT&CK
        //    T1134.004), which endpoint protection flags, and a bank's security team would rightly stop oml for it.
        info = new StartupInfoEx { Startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfoEx>() } };
        line = new StringBuilder(commandLine);
        if (!CreateProcess(
            null,
            line,
            IntPtr.Zero,
            IntPtr.Zero,
            false,
            flags,
            IntPtr.Zero,
            workingDirectory,
            ref info,
            out created)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return Finish(created, true, out inJob);
    }

    static int Finish(ProcessInfo created, bool check, out bool inJob)
    {
        inJob = false;
        try
        {
            if (check && IsProcessInJob(created.hProcess, IntPtr.Zero, out var inAJob)) inJob = inAJob;
            return created.dwProcessId;
        }
        finally { CloseHandle(created.hThread); CloseHandle(created.hProcess); }
    }

    [StructLayout(LayoutKind
        .Sequential)]
    struct StartupInfoEx { public StartupInfo Startup; public IntPtr AttributeList; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int cb; public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind
        .Sequential)]
    struct ProcessInfo { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateProcessW")]
    static extern bool CreateProcess(
        string? application,
        StringBuilder commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        bool inheritHandles,
        uint flags, IntPtr environment, string? currentDirectory, ref StartupInfoEx startup, out ProcessInfo process);
    [DllImport("kernel32.dll")] static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);

    // The id of a process oml started, or null (a shell open may hand the file to a process that is already running).
    static int? ProcessId(Process? p)
    {
        try { return p?.Id; }
        catch (InvalidOperationException) { return null; }
    }

    // A .oml file is never shell-opened without a person (Explorer's "open" would start Service Studio).
    public static bool IsOmlFile(string path) => path.EndsWith(".oml", StringComparison.OrdinalIgnoreCase);
}
