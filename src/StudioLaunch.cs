using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace OmlCli;

// The one place where oml starts Service Studio or shell-opens a .oml file in it. Linked into OmlCli.Core as well (see the
// Core csproj), so the launcher's `oml studio start` and Core's publish/references follow the same three rules. Service
// Studio opens a window for every start, and an agent in a loop once opened about 46 of them. The rules make an agent's
// launch harder and bound an accidental loop; they cannot prove that a person is there, and they do not stop an agent that
// sets out to get past them (see what is not caught below):
//  1. A person is likely present: a console (stdin and stdout not redirected) with no agent or CI variable set (the gates'
//     rule, ProjectConfig.PersonAtTerminal; --ask and OML_ASK never count, an agent can add them), or a call that oml mcp's
//     gated tool ran (its MCP client asks the person first): OML_GATED_APPROVED=1, which oml mcp sets for its gated child
//     only, and which counts only when this process's parent is that oml mcp and that oml mcp's own parent is not a shell
//     (ApprovedByMcp: an MCP client starts oml mcp itself; a shell is an agent or a script that started its own). Known
//     wrappers between them (env, timeout, nohup, xargs, winpty, ...) are looked through: `env oml mcp` from a shell is a
//     shell's. The variable set in an agent's shell, or passed through another oml command that starts oml, is refused.
//  2. One launch at a time on this machine: a named mutex held from the launch until Service Studio has opened the module
//     (or the launch call has returned). A second launch is refused while one is starting; the mutex dies with its
//     process, so a crashed oml never blocks the next launch. A batch publish takes it for each module it opens.
//  3. At most LaunchLimit (3) starts of a new Service Studio process in LaunchWindow (10 minutes) on this machine, whoever
//     asks. A start is `oml studio start`, or a file opened while no ServiceStudio.exe of the install that opens it runs in
//     this Windows session (StartsStudio). A file opened in a Service Studio that runs already opens there, in no new
//     window, and does not count, so a batch publish into a running Service Studio is never stopped by the limit. The launch
//     record (one time per start, read and written while the mutex is held) refuses the next start and says when it frees up.
// What is not caught:
//  - an agent whose terminal is a real console and that sets no agent variable; for example Start-Process (or start) with
//    the agent variables removed gives oml a console of its own (tests/studio-check.ps1's Console-Run does exactly this);
//  - an oml mcp started by a program that is neither a shell nor a wrapper (a short Python script is enough), and oml
//    code's own oml mcp when code.requireTerminal is off: the agent approves those gated calls itself;
//  - the launch record is a plain file this user can write: deleting it resets rule 3 (tests/lib.ps1 Clear-LaunchRecord);
//  - a process named ServiceStudio.exe in the folder of the program that opens the file makes rule 3 count nothing.
// So rules 2 and 3 bound an accidental loop, not an agent that sets out to get past them.
// No environment variable moves the mutex or the record: every start counts, a test's too. Tests: OML_STUDIO_OPEN_WITH runs
// another program with the file instead of shell-opening it (the install that opens it is then that program's folder), and
// OML_STUDIO_OPEN_WAIT shortens the wait for the module to open (seconds); the tests save the machine's record, clear it,
// and put it back when they end.
static class StudioLaunch
{
    public const string ApprovedVariable = "OML_GATED_APPROVED";
    public const int LaunchLimit = 3;
    public static readonly TimeSpan LaunchWindow = TimeSpan.FromMinutes(10);

    public static bool PersonPresent() => PersonAtConsole() || ApprovedByMcp(out _);

    // A console with no agent or CI variable set: the gates' rule (ProjectConfig.PersonAtTerminal). --ask is no person here.
    static bool PersonAtConsole() => !Prompt.AgentSession() && !Console.IsInputRedirected && !Console.IsOutputRedirected;

    // The refusal for an agent opening a .oml file, or null when a person is present.
    public static string? FileRefusal(string file)
    {
        if (PersonAtConsole() || ApprovedByMcp(out var shell)) return null;
        return shell is not null
            ? $"oml mcp was started by {shell}, so its gated call is not a person's approval and oml does not open Service Studio. Open {file} in Service Studio yourself, then run with the module name; or ask the person to run this command in their own terminal."
            : $"oml does not open Service Studio without a person, and an agent's call is not one. Open {file} in Service Studio yourself, then run with the module name; or ask the person to run this command in their own terminal, or call it through oml mcp's gated tool (the person approves it).";
    }

    // The refusal for starting Service Studio itself (oml studio start), or null when a person is present.
    public static string? StartRefusal()
    {
        if (PersonAtConsole() || ApprovedByMcp(out var shell)) return null;
        return shell is not null
            ? $"oml mcp was started by {shell}, so its gated call is not a person's approval and oml does not start Service Studio. Start Service Studio yourself (oml studio start in your own terminal, or the Start-menu shortcut from oml studio setup), then run with the module name."
            : "oml does not start Service Studio without a person, and an agent's call is not one. Start Service Studio yourself (oml studio start in your own terminal, or the Start-menu shortcut from oml studio setup), then run with the module name; or call oml studio start through oml mcp's gated tool (the person approves it).";
    }

    // The programs that count as a shell when they started oml mcp (by file name, without .exe). busybox runs its sh applet.
    static readonly string[] Shells = ["cmd", "powershell", "pwsh", "bash", "sh", "wsl", "zsh", "fish", "dash", "nu", "busybox"];
    // The programs that only run another one (`env oml mcp`, `timeout 600 oml mcp`, ...): oml mcp's client is looked for
    // above them. `start` and `time` are also shell built-ins; their .exe forms (and conhost, winpty's agent) are listed here.
    static readonly string[] Wrappers = ["env", "timeout", "nohup", "nice", "stdbuf", "time", "xargs", "winpty", "winpty-agent", "conhost", "start", "setsid", "sudo", "runas"];
    const int WrapperDepth = 8;

    // How FileRefusal and StartRefusal name a shell that started oml mcp, with the wrappers between them.
    internal static string ShellWording(string shell, IReadOnlyList<string> through) =>
        $"{shell}, a shell, not by an MCP client" + (through.Count == 0 ? "" : $" (through {string.Join(", ", through)})");

    // oml mcp's approved gated call: the variable is set, the parent process is oml mcp itself (the same oml.exe, started
    // before this process: a reused process id belongs to a later process), and oml mcp's own parent, its client, is not a
    // shell (`shell` words it then, ShellWording). A known wrapper (Wrappers) is no client: its own parent is checked, up to
    // WrapperDepth wrappers. The variable alone is not enough: an agent can set it in its own shell. Any doubt (not Windows,
    // a process that is gone or cannot be read, more wrappers than WrapperDepth) is no.
    static bool ApprovedByMcp(out string? shell)
    {
        shell = null;
        if (Environment.GetEnvironmentVariable(ApprovedVariable) != "1" || !OperatingSystem.IsWindows()) return false;
        try
        {
            var self = GetCurrentProcess();
            if (ParentId(self) is not { } parentId) return false;
            var parent = OpenProcess(QueryLimitedInformation, false, parentId);
            if (parent == IntPtr.Zero) return false;
            try
            {
                if (!StartedBefore(parent, self) || ImagePath(parent) is not { } image || Environment.ProcessPath is not { } own
                    || !string.Equals(Path.GetFullPath(image), Path.GetFullPath(own), StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(FirstCommand(CommandLine(parent)), "mcp", StringComparison.OrdinalIgnoreCase)) return false;
                // oml mcp's client: the program that started it, above any wrapper.
                var through = new List<string>();
                var child = parent;
                var opened = new List<IntPtr>();
                try
                {
                    while (true)
                    {
                        if (ParentId(child) is not { } clientId) return false;
                        var client = OpenProcess(QueryLimitedInformation, false, clientId);
                        if (client == IntPtr.Zero) return false;
                        opened.Add(client);
                        if (!StartedBefore(client, child) || ImagePath(client) is not { } clientImage) return false;
                        var name = Path.GetFileNameWithoutExtension(clientImage);
                        if (Shells.Contains(name, StringComparer.OrdinalIgnoreCase)) { shell = ShellWording(Path.GetFileName(clientImage), through); return false; }
                        if (!Wrappers.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
                        if (through.Count >= WrapperDepth) return false;
                        through.Add(Path.GetFileName(clientImage));
                        child = client;
                    }
                }
                finally { foreach (var h in opened) CloseHandle(h); }
            }
            finally { CloseHandle(parent); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or ArgumentException or NotSupportedException or IOException or System.Security.SecurityException) { return false; }
    }

    // The id of the process that started this one, or null.
    static int? ParentId(IntPtr process)
    {
        var basic = new BasicInformation();
        return NtQueryInformationProcess(process, 0, ref basic, Marshal.SizeOf<BasicInformation>(), out _) == 0 ? (int)basic.InheritedFromUniqueProcessId : null;
    }

    // `earlier` was started before (or with) `later`.
    static bool StartedBefore(IntPtr earlier, IntPtr later) =>
        GetProcessTimes(earlier, out var first, out _, out _, out _) && GetProcessTimes(later, out var second, out _, out _, out _) && first <= second;

    static string? ImagePath(IntPtr process)
    {
        var size = 32768;
        var image = new StringBuilder(size);
        return QueryFullProcessImageName(process, 0, image, ref size) ? image.ToString() : null;
    }

    // The command of an oml command line: the first word after the program that is not an option (or a .dll, for dotnet oml.dll).
    internal static string? FirstCommand(string? commandLine)
    {
        if (commandLine is null) return null;
        var words = new List<string>();
        var word = new StringBuilder();
        var (quoted, any) = (false, false);
        foreach (var c in commandLine + " ")
        {
            if (c == '"') { quoted = !quoted; any = true; continue; }
            if (char.IsWhiteSpace(c) && !quoted) { if (any) words.Add(word.ToString()); word.Clear(); any = false; continue; }
            word.Append(c); any = true;
        }
        return words.Skip(1).FirstOrDefault(w => !w.StartsWith('-') && !w.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
    }

    static string? CommandLine(IntPtr process)
    {
        NtQueryInformationProcess(process, CommandLineInformation, IntPtr.Zero, 0, out var length);
        if (length <= 0 || length > 1 << 20) return null;
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (NtQueryInformationProcess(process, CommandLineInformation, buffer, length, out _) != 0) return null;
            // A UNICODE_STRING: Length in bytes, MaximumLength, then the pointer to the text (at IntPtr.Size).
            return Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, IntPtr.Size), (ushort)Marshal.ReadInt16(buffer) / 2);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    const int QueryLimitedInformation = 0x1000, CommandLineInformation = 60;
    [StructLayout(LayoutKind.Sequential)] struct BasicInformation { public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId; }
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref BasicInformation info, int length, out int returned);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr process, int infoClass, IntPtr info, int length, out int returned);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, int id);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "QueryFullProcessImageNameW")] static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

    // How long to wait for Service Studio to open a module.
    public static int OpenWaitSeconds => int.TryParse(Environment.GetEnvironmentVariable("OML_STUDIO_OPEN_WAIT"), out var s) && s > 0 ? s : 180;

    sealed class Held(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            try { mutex.ReleaseMutex(); } catch (ApplicationException) { }   // not the owner (another thread): the process end releases it
            mutex.Dispose();
        }
    }

    // The launch slot, or null with `refusal` set when another launch is starting, or when this launch starts a new Service
    // Studio and the machine had LaunchLimit starts in LaunchWindow. fileOpen: the launch opens a .oml file (OpenFile), which
    // starts Service Studio only when none of its install runs (StartsStudio, checked with the mutex held); false: oml studio
    // start, always a start. A start is counted when its slot is taken. Dispose the slot on the thread that took it.
    public static IDisposable? Begin(out string? refusal, bool fileOpen)
    {
        const string name = "oml-studio-launch";
        var mutex = new Mutex(false, @"Global\" + name);
        bool got;
        try { got = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { got = true; }   // the process that held it ended: the slot is free
        if (!got)
        {
            mutex.Dispose();
            refusal = "Another launch of Service Studio is starting on this machine (oml allows one at a time). Wait for it to finish, then run this again.";
            return null;
        }
        var slot = new Held(mutex);
        if ((!fileOpen || StartsStudio()) && LaunchRecordRefusal(name) is { } tooMany)
        {
            slot.Dispose();
            refusal = tooMany;
            return null;
        }
        refusal = null;
        return slot;
    }

    // Counts this launch in the machine's launch record, or returns the refusal when LaunchLimit launches happened in the
    // last LaunchWindow. Called with the launch mutex held. The record is %ProgramData%\oml-cli\<name>.txt (every Windows
    // user of the machine), or %LOCALAPPDATA%\oml-cli\<name>.txt when Windows does not let this user write that one. A
    // record another program holds open is waited for (about 3 s), then refused: it never sends the count elsewhere. When
    // no folder can hold it at all, the launch goes ahead under the mutex alone.
    static string? LaunchRecordRefusal(string name)
    {
        var now = DateTime.UtcNow;
        string[] folders = [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "oml-cli"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "oml-cli")];
        foreach (var folder in folders)
        {
            var file = Path.Combine(folder, name + ".txt");
            FileStream? stream;
            try
            {
                Directory.CreateDirectory(folder);
                stream = OpenRecord(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { continue; }   // this user cannot write here: the next folder
            if (stream is null)
                return $"The launch record {file} is held open by another program, so oml cannot count this launch and does not launch Service Studio. Close that program (or wait a moment), then run this again; or open the file in Service Studio yourself and run with the module name.";
            try
            {
                using (stream)
                {
                    using var copy = new MemoryStream();
                    stream.CopyTo(copy);
                    // One UTC time (ticks) per line; a time from the future (a clock set back) is dropped.
                    var recent = Encoding.ASCII.GetString(copy.ToArray()).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        .Select(line => long.TryParse(line, out var ticks) && ticks > 0 && ticks < DateTime.MaxValue.Ticks ? new DateTime(ticks, DateTimeKind.Utc) : DateTime.MinValue)
                        .Where(t => t > now - LaunchWindow && t <= now.AddMinutes(1)).OrderBy(t => t).ToList();
                    if (recent.Count >= LaunchLimit)
                    {
                        var free = (recent[recent.Count - LaunchLimit] + LaunchWindow).ToLocalTime();
                        return $"Service Studio was launched {recent.Count} times on this machine in the last {LaunchWindow.TotalMinutes:0} minutes, the most oml allows; oml starts it again after {free:HH:mm} (local time). "
                            + "Until then start Service Studio yourself and open the file there, then run with the module name: oml opens a file in a Service Studio that runs already without counting it. The limit guards against a loop of launches.";
                    }
                    recent.Add(now);
                    var text = Encoding.ASCII.GetBytes(string.Join("\n", recent.Select(t => t.Ticks)) + "\n");
                    stream.SetLength(0);
                    stream.Position = 0;
                    stream.Write(text);
                    return null;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return $"oml could not count this launch in {file} ({e.Message}), so it does not launch Service Studio. Check that the disk has room and the file can be written, then run this again; or open the file in Service Studio yourself and run with the module name.";
            }
        }
        return null;
    }

    // The record opened for this launch alone. A sharing violation (another process has it open) is retried for about 3 s,
    // then null. Access problems throw: the caller tries the next folder.
    static FileStream? OpenRecord(string file)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when (e is not (DirectoryNotFoundException or PathTooLongException) && (e.HResult & 0xFFFF) is 32 or 33)
            {
                if (attempt >= 30) return null;
                Thread.Sleep(100);
            }
        }
    }

    // Whether opening a .oml file now starts a new Service Studio process: no ServiceStudio.exe of the install that opens it
    // runs in this Windows session. That install is the folder of the program that opens the file: OML_STUDIO_OPEN_WITH
    // (tests), else the .oml file association, else Locations.ServiceStudio. A file opened in a running Service Studio opens
    // there, in no new window. Any doubt (not Windows, no folder, a process that cannot be read) is yes: the open counts.
    internal static bool StartsStudio()
    {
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
                    try { if (ImagePath(handle) is { } image && string.Equals(LongPath(Path.GetFullPath(image)), expected, StringComparison.OrdinalIgnoreCase)) return false; }
                    finally { CloseHandle(handle); }
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException or NotSupportedException or IOException) { }
            }
            return true;
        }
        finally { foreach (var p in running) p.Dispose(); }
    }

    // The folder of the program that opens a .oml file (see StartsStudio), or null.
    static string? OpenerFolder()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("OML_STUDIO_OPEN_WITH") is { Length: > 0 } fake) return Path.GetDirectoryName(Path.GetFullPath(fake));
            var size = 4096;
            var exe = new StringBuilder(size);
            if (AssocQueryString(0, AssocExecutable, ".oml", null, exe, ref size) == 0 && exe.Length > 0) return Path.GetDirectoryName(Path.GetFullPath(exe.ToString()));
            return Locations.ServiceStudio is { Length: > 0 } studio ? Path.GetFullPath(studio) : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or ArgumentException or NotSupportedException or IOException or System.Security.SecurityException) { return null; }
    }

    // The path with 8.3 short names (RUNNER~1) spelled out, so two spellings of one file compare equal; as given when it fails.
    static string LongPath(string path)
    {
        var buffer = new StringBuilder(32768);
        return GetLongPathName(path, buffer, buffer.Capacity) is var n && n > 0 && n < buffer.Capacity ? buffer.ToString() : path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetLongPathNameW")] static extern int GetLongPathName(string shortPath, StringBuilder longPath, int length);
    const int AssocExecutable = 2;   // ASSOCSTR_EXECUTABLE
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, EntryPoint = "AssocQueryStringW")] static extern int AssocQueryString(int flags, int str, string assoc, string? extra, StringBuilder? output, ref int length);

    // Opens a .oml file in Service Studio (its file association), or in the OML_STUDIO_OPEN_WITH program (tests).
    public static void OpenFile(string path)
    {
        if (Environment.GetEnvironmentVariable("OML_STUDIO_OPEN_WITH") is { Length: > 0 } fake)
        {
            var info = new ProcessStartInfo(fake) { UseShellExecute = false, CreateNoWindow = true };
            info.ArgumentList.Add(path);
            Process.Start(info)?.Dispose();
            return;
        }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
    }

    // A .oml file is never shell-opened without a person (Explorer's "open" would start Service Studio).
    public static bool IsOmlFile(string path) => path.EndsWith(".oml", StringComparison.OrdinalIgnoreCase);
}
