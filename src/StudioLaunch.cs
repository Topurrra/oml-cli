using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace OmlCli;

// The one place where oml starts Service Studio or shell-opens a .oml file in it. Linked into OmlCli.Core as well (see the
// Core csproj), so the launcher's `oml studio start` and Core's publish/references follow the same three rules. Service
// Studio opens a window for every launch, and an agent in a loop once opened about 46 of them. The rules make such a flood
// impossible and an agent's launch harder; they cannot prove that a person is there:
//  1. A person is likely present: a console (stdin and stdout not redirected) with no agent or CI variable set (the gates'
//     rule, ProjectConfig.PersonAtTerminal; --ask and OML_ASK never count, an agent can add them), or a call that oml mcp's
//     gated tool ran (its MCP client asks the person first): OML_GATED_APPROVED=1, which oml mcp sets for its gated child
//     only, and which counts only when this process's parent is that oml mcp and that oml mcp's own parent is not a shell
//     (ApprovedByMcp: an MCP client starts oml mcp itself; a shell is an agent or a script that started its own). The
//     variable set in an agent's shell, or passed through another oml command that starts oml, is refused. What is not
//     caught: an agent that drives a real console, or starts oml mcp from a program that is not a shell (rule 3 bounds it).
//  2. One launch at a time on this machine: a named mutex held from the launch until Service Studio has opened the module
//     (or the launch call has returned). A second launch is refused while one is starting; the mutex dies with its process,
//     so a crashed oml never blocks the next launch.
//  3. At most LaunchLimit (3) launches in LaunchWindow (10 minutes) on this machine, whoever asks: the launch record
//     (one time per launch, read and written while the mutex is held) refuses the next one and says when it frees up.
// Tests: OML_STUDIO_OPEN_WITH runs another program with the file instead of shell-opening it (never a real Service Studio),
// OML_STUDIO_OPEN_WAIT shortens the wait for the module to open (seconds), and OML_STUDIO_LAUNCH_LOCK is added to the mutex
// and launch record names, only while OML_STUDIO_OPEN_WITH names a program that is not ServiceStudio.exe (FakeLauncher):
// a test's launches never use up the person's, and a real launch always counts in the machine's record.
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
            ? $"oml mcp was started by {shell}, a shell, not by an MCP client, so its gated call is not a person's approval and oml does not open Service Studio. Open {file} in Service Studio yourself, then run with the module name; or ask the person to run this command in their own terminal."
            : $"oml does not open Service Studio without a person, and an agent's call is not one. Open {file} in Service Studio yourself, then run with the module name; or ask the person to run this command in their own terminal, or call it through oml mcp's gated tool (the person approves it).";
    }

    // The refusal for starting Service Studio itself (oml studio start), or null when a person is present.
    public static string? StartRefusal()
    {
        if (PersonAtConsole() || ApprovedByMcp(out var shell)) return null;
        return shell is not null
            ? $"oml mcp was started by {shell}, a shell, not by an MCP client, so its gated call is not a person's approval and oml does not start Service Studio. Start Service Studio yourself (oml studio start in your own terminal, or the Start-menu shortcut from oml studio setup), then run with the module name."
            : "oml does not start Service Studio without a person, and an agent's call is not one. Start Service Studio yourself (oml studio start in your own terminal, or the Start-menu shortcut from oml studio setup), then run with the module name; or call oml studio start through oml mcp's gated tool (the person approves it).";
    }

    // The programs that count as a shell when they started oml mcp (by file name, without .exe).
    static readonly string[] Shells = ["cmd", "powershell", "pwsh", "bash", "sh", "wsl", "zsh", "fish", "dash", "nu"];

    // oml mcp's approved gated call: the variable is set, the parent process is oml mcp itself (the same oml.exe, started
    // before this process: a reused process id belongs to a later process), and oml mcp's own parent, its client, is not a
    // shell (`shell` names it then). The variable alone is not enough: an agent can set it in its own shell. Any doubt (not
    // Windows, a process that is gone or cannot be read) is no.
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
                // oml mcp's client: the program that started it.
                if (ParentId(parent) is not { } clientId) return false;
                var client = OpenProcess(QueryLimitedInformation, false, clientId);
                if (client == IntPtr.Zero) return false;
                try
                {
                    if (!StartedBefore(client, parent) || ImagePath(client) is not { } clientImage) return false;
                    if (Shells.Contains(Path.GetFileNameWithoutExtension(clientImage), StringComparer.OrdinalIgnoreCase)) { shell = Path.GetFileName(clientImage); return false; }
                    return true;
                }
                finally { CloseHandle(client); }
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

    // The program is OutSystems' own (ServiceStudio.exe's version information names OutSystems): a launch of it opens a real
    // Service Studio window. Any doubt (no file, no version information) is yes, so the launch counts.
    public static bool OutSystemsProgram(string exe)
    {
        try { return System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).CompanyName is not { Length: > 0 } company || company.Contains("OutSystems", StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    // OML_STUDIO_OPEN_WITH names a test's program, not Service Studio (see the header).
    static bool FakeLauncher => Environment.GetEnvironmentVariable("OML_STUDIO_OPEN_WITH") is { Length: > 0 } fake
        && !Path.GetFileName(fake.Trim('"')).StartsWith("ServiceStudio", StringComparison.OrdinalIgnoreCase);

    // The launch slot, or null with `refusal` set when another launch is starting or the machine had LaunchLimit launches in
    // LaunchWindow. Dispose it on the thread that took it. The launch this slot is for is counted when it is taken.
    // fakeLauncher: the launch goes to OML_STUDIO_OPEN_WITH's program (a .oml file opened through OpenFile); a caller that
    // starts ServiceStudio.exe itself passes false, so the test suffix never applies to it.
    public static IDisposable? Begin(out string? refusal) => Begin(out refusal, FakeLauncher);

    public static IDisposable? Begin(out string? refusal, bool fakeLauncher)
    {
        var suffix = fakeLauncher ? new string((Environment.GetEnvironmentVariable("OML_STUDIO_LAUNCH_LOCK") ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').ToArray()) : "";
        var name = "oml-studio-launch" + (suffix.Length == 0 ? "" : "-" + suffix);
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
        if (LaunchRecordRefusal(name, fakeLauncher) is { } tooMany)
        {
            slot.Dispose();
            refusal = tooMany;
            return null;
        }
        refusal = null;
        return slot;
    }

    // Counts this launch in the machine's launch record, or returns the refusal when LaunchLimit launches happened in the
    // last LaunchWindow. Called with the launch mutex held, so no other oml reads or writes the record meanwhile. The record
    // is %ProgramData%\oml-cli\<name>.txt (every Windows user of the machine), or %LOCALAPPDATA%\oml-cli\<name>.txt when
    // Windows does not let this user write that one; a test's fake launches go to %TEMP%\oml-cli. When no folder can hold
    // it, the launch goes ahead under the mutex alone.
    static string? LaunchRecordRefusal(string name, bool fakeLauncher)
    {
        var now = DateTime.UtcNow;
        string[] folders = fakeLauncher
            ? new[] { Path.Combine(Path.GetTempPath(), "oml-cli") }
            : new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "oml-cli"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "oml-cli") };
        foreach (var folder in folders)
        {
            try
            {
                Directory.CreateDirectory(folder);
                using var stream = new FileStream(Path.Combine(folder, name + ".txt"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                // One UTC time (ticks) per line; a time from the future (a clock set back) is dropped.
                var recent = Encoding.ASCII.GetString(copy.ToArray()).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => long.TryParse(line, out var ticks) && ticks > 0 && ticks < DateTime.MaxValue.Ticks ? new DateTime(ticks, DateTimeKind.Utc) : DateTime.MinValue)
                    .Where(t => t > now - LaunchWindow && t <= now.AddMinutes(1)).OrderBy(t => t).ToList();
                if (recent.Count >= LaunchLimit)
                {
                    var free = (recent[recent.Count - LaunchLimit] + LaunchWindow).ToLocalTime();
                    return $"Service Studio was launched {recent.Count} times on this machine in the last {LaunchWindow.TotalMinutes:0} minutes, the most oml allows; oml launches it again after {free:HH:mm} (local time). "
                        + "Until then use the Service Studio that is open: open the file there yourself, then run with the module name. The limit guards against a loop of launches.";
                }
                recent.Add(now);
                var text = Encoding.ASCII.GetBytes(string.Join("\n", recent.Select(t => t.Ticks)) + "\n");
                stream.SetLength(0);
                stream.Position = 0;
                stream.Write(text);
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return null;
    }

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
