using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace OmlCli;

// The one place where oml starts Service Studio or shell-opens a .oml file in it. Linked into OmlCli.Core as well (see the
// Core csproj), so the launcher's `oml studio start` and Core's publish/references follow the same two rules:
//  1. A person is present. Service Studio opens a window for every launch, and an agent in a loop once opened about 46 of
//     them. A person is: --ask (Prompt.Person) or a console, each only when no agent or CI variable is set (the gates'
//     rule, ProjectConfig.PersonAtTerminal; the MCP server's stdin is a pipe), or a call that oml mcp's gated tool ran
//     after the person's approval (or the code-mode runtime's, which reaches oml through oml mcp): OML_GATED_APPROVED=1,
//     which oml mcp sets for its gated child only, and which counts only when this process's parent is that oml mcp
//     (ApprovedByMcp). An agent that sets the variable in its own shell, or passes it through another oml command that
//     starts oml, is refused.
//  2. One launch at a time on this machine: a named mutex held from the launch until Service Studio has opened the module
//     (or the launch call has returned). A second launch is refused while one is starting; the mutex dies with its process,
//     so a crashed oml never blocks the next launch.
// Tests: OML_STUDIO_OPEN_WITH runs another program with the file instead of shell-opening it (never a real Service Studio),
// OML_STUDIO_OPEN_WAIT shortens the wait for the module to open (seconds), OML_STUDIO_LAUNCH_LOCK is added to the mutex name.
static class StudioLaunch
{
    public const string ApprovedVariable = "OML_GATED_APPROVED";

    public static bool PersonPresent() =>
        !Prompt.AgentSession() && (Prompt.Person() || !Console.IsInputRedirected && !Console.IsOutputRedirected)
        || ApprovedByMcp();

    // The refusal for an agent opening a .oml file, or null when a person is present.
    public static string? FileRefusal(string file) => PersonPresent() ? null
        : $"oml does not open Service Studio without a person, and an agent's call is not one. Open {file} in Service Studio yourself, then run with the module name; or ask the person to run this command in their own terminal, or call it through oml mcp's gated tool (the person approves it).";

    // The refusal for starting Service Studio itself (oml studio start), or null when a person is present.
    public static string? StartRefusal() => PersonPresent() ? null
        : "oml does not start Service Studio without a person, and an agent's call is not one. Start Service Studio yourself (oml studio start in your own terminal, or the Start-menu shortcut from oml studio setup), then run with the module name; or call oml studio start through oml mcp's gated tool (the person approves it).";

    // oml mcp's approved gated call: the variable is set and the parent process is oml mcp itself, the same oml.exe,
    // started before this process (a reused process id belongs to a later process). The variable alone is not enough:
    // an agent can set it in its own shell. Any doubt (not Windows, a parent that is gone or cannot be read) is no.
    static bool ApprovedByMcp()
    {
        if (Environment.GetEnvironmentVariable(ApprovedVariable) != "1" || !OperatingSystem.IsWindows()) return false;
        try
        {
            var self = GetCurrentProcess();
            var basic = new BasicInformation();
            if (NtQueryInformationProcess(self, 0, ref basic, Marshal.SizeOf<BasicInformation>(), out _) != 0) return false;
            var parent = OpenProcess(QueryLimitedInformation, false, (int)basic.InheritedFromUniqueProcessId);
            if (parent == IntPtr.Zero) return false;
            try
            {
                if (!GetProcessTimes(parent, out var parentStart, out _, out _, out _) || !GetProcessTimes(self, out var ownStart, out _, out _, out _) || parentStart > ownStart) return false;
                var size = 32768;
                var image = new StringBuilder(size);
                if (!QueryFullProcessImageName(parent, 0, image, ref size) || Environment.ProcessPath is not { } own
                    || !string.Equals(Path.GetFullPath(image.ToString()), Path.GetFullPath(own), StringComparison.OrdinalIgnoreCase)) return false;
                return string.Equals(FirstCommand(CommandLine(parent)), "mcp", StringComparison.OrdinalIgnoreCase);
            }
            finally { CloseHandle(parent); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or ArgumentException or NotSupportedException or IOException or System.Security.SecurityException) { return false; }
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

    // The launch slot, or null with `refusal` set when another launch is starting. Dispose it on the thread that took it.
    public static IDisposable? Begin(out string? refusal)
    {
        var suffix = Environment.GetEnvironmentVariable("OML_STUDIO_LAUNCH_LOCK");
        var mutex = new Mutex(false, @"Global\oml-studio-launch" + (string.IsNullOrEmpty(suffix) ? "" : "-" + suffix));
        bool got;
        try { got = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { got = true; }   // the process that held it ended: the slot is free
        if (!got)
        {
            mutex.Dispose();
            refusal = "Another launch of Service Studio is starting on this machine (oml allows one at a time). Wait for it to finish, then run this again.";
            return null;
        }
        refusal = null;
        return new Held(mutex);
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
