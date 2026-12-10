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
//     rule, ProjectConfig.PersonAtTerminal; --ask never counts, an agent can add them), or a call that oml mcp's
//     gated tool ran (its MCP client asks the person first): the approval value (IssueApproval), which oml mcp gives its
//     gated child only, and which counts only when it names this process's parent (its process id and start time) and a
//     nonce that only that oml mcp holds, this process's parent is that oml mcp, and that oml mcp's own parent is not a shell
//     (ApprovedByMcp: an MCP client starts oml mcp itself; a shell is an agent or a script that started its own). Known
//     wrappers between them (env, timeout, nohup, xargs, winpty, ...) are looked through: `env oml mcp` from a shell is a
//     shell's. A value typed in an agent's shell, copied from another process, or passed through another oml command that
//     starts oml, is refused.
//  2. One launch at a time on this machine: a named mutex held from the launch until Service Studio has opened the module
//     (or the launch call has returned). A second launch is refused while one is starting; the mutex dies with its
//     process, so a crashed oml never blocks the next launch. A batch publish takes it for each module it opens.
//  3. At most LaunchLimit (3) starts of a new Service Studio process in LaunchWindow (10 minutes) on this machine, whoever
//     asks. A start is `oml studio start`, or a file opened while no ServiceStudio.exe of the install that opens it runs in
//     this Windows session (StartsStudio). A file opened in a Service Studio that runs already is taken to open there, in no
//     new window (not yet verified live: tests/live-pass.md), and does not count, so a batch publish into a running Service
//     Studio is never stopped by the limit. The launch record (one time per start, read and written while the mutex is held)
//     refuses the next start and says when it frees up.
// What is not caught:
//  - an agent whose terminal is a real console and that sets no agent variable; for example Start-Process (or start) with
//    the agent variables removed gives oml a console of its own (tests/studio-check.ps1's Console-Run does exactly this);
//  - an oml mcp started by a program that is neither a shell nor a listed wrapper (a short Python script, node, find -exec,
//    a renamed env.exe), and oml code's own oml mcp when code.requireTerminal is off: the agent approves those gated calls;
//  - the launch record is a plain file this user can write: deleting it resets rule 3 (tests/lib.ps1 Clear-LaunchRecord);
//  - a process named ServiceStudio.exe in the folder of the program that opens the file makes rule 3 count nothing, and
//    the hidden --open-with option (see OpenWith; stand-in programs only) picks that folder (a renamed exe there is enough);
//  - rule 3 never bounds opens into a running Service Studio: publish and references connect to a running one before they
//    open a file (Studio.OpenModule), so in real use their file opens count nothing and rest on the premise above. If a
//    hung Service Studio or a failed hand-off ever starts a second instance, an agent past rule 1 can repeat opens about
//    once a second, uncounted;
//  - outsystems.openWaitSeconds (a setting of the project configuration) shortens rule 2's hold (the wait for the module to open);
//  - the person's permit (StudioPermit.cs) is a plain file this user can write, and a process that redirects LOCALAPPDATA
//    reads another one: a process of the same user can make a permit itself. The permit, like the guard, protects
//    against well-behaved agents, not hostile code; the log it writes is a plain file too. Under a permit rule 1 holds only for
//    the permit's environment, which is the one Service Studio reports (a live ask of oml studio, else the last one seen).
// So rules 2 and 3 bound an accidental loop, not an agent that sets out to get past them. A permit the person made (oml studio
// permit --until <time> --environment <host>, at most 24 hours) satisfies rule 1 for that environment alone; rules 2 and 3 stay.
// No environment variable moves the mutex or the record of a real launch. A stand-in host (IsFakeHost: not OutSystems' own
// program) gets a record and a mutex of its own in this process's temp folder, so a test never counts in the machine's record.
// Tests: the hidden command-line option --open-with <program> (OpenWith) runs another program with the file
// instead of shell-opening it (the install that opens it is then that program's folder), and outsystems.openWaitSeconds shortens
// the wait for the module to open (seconds); a test's fake host counts in the record of its own temp folder (tests/lib.ps1 Get-LaunchRecordFiles), never in the machine's.
static partial class StudioLaunch
{
    public const int LaunchLimit = 3;
    public static readonly TimeSpan LaunchWindow = TimeSpan.FromMinutes(10);

    public static bool PersonPresent() => PersonAtConsole() || ApprovedByMcp(out _, out _);

    // A console with no agent or CI variable set: the gates' rule (ProjectConfig.PersonAtTerminal). --ask is no person here.
    static bool PersonAtConsole() => !Prompt.AgentSession() && !Console.IsInputRedirected && !Console.IsOutputRedirected;

    // The refusal for an agent opening a .oml file, or null when a person is present.
    public static string? FileRefusal(string file)
    {
        permitLaunchHost = null;
        if (PersonAtConsole() || ApprovedByMcp(out var shell, out var doubt)) return null;
        var (covered, note) = PermitCovers(fileOpen: true);
        return covered ? null : FileRefusalText(file, shell, doubt, note);
    }

    // The refusal for starting Service Studio itself (oml studio start), or null when a person is present.
    public static string? StartRefusal()
    {
        permitLaunchHost = null;
        if (PersonAtConsole() || ApprovedByMcp(out var shell, out var doubt)) return null;
        var (covered, note) = PermitCovers(fileOpen: false);
        return covered ? null : StartRefusalText(shell, doubt, note);
    }

    // The refusal texts. shell: a shell started oml mcp (ShellWording). doubt: the call came through oml mcp's gated tool, but
    // its client could not be confirmed (ApprovedByMcp), so the text never offers that tool as the way out.
    internal static string FileRefusalText(string file, string? shell, string? doubt, string? permitNote = null)
    {
        var yourself = $"Open {file} in Service Studio yourself, then run with the module name; or ask the person to run this command in their own terminal";
        return (shell is not null ? $"oml mcp was started by {shell}, so its gated call is not a person's approval and oml does not open Service Studio. {yourself}."
            : doubt is not null ? $"This call came through oml mcp's gated tool, but {doubt}, so oml does not take it as a person's approval and does not open Service Studio. {yourself}."
            : $"oml does not open Service Studio without a person, and an agent's call is not one. {yourself}, or call it through oml mcp's gated tool (the person approves it).")
            + Ending(permitNote);
    }

    // The one line after a refused publish from an agent shell: the two ways forward.
    internal static string PublishNext(string file) => $"Next: call `oml.gated` via `oml mcp`, or run `oml publish {file}` in your own terminal.";
    // Whether an error text is one of the file refusals above (they all say oml does not open Service Studio).
    internal static bool IsFileRefusal(string message) => message.Contains("does not open Service Studio", StringComparison.Ordinal);

    // What follows an agent refusal: why a permit does not cover the launch (when one exists), then how the person allows it.
    static string Ending(string? permitNote) => (permitNote is null ? "" : " " + permitNote) + " " + PermitHint;

    internal static string StartRefusalText(string? shell, string? doubt, string? permitNote = null)
    {
        const string yourself = "Start Service Studio yourself (oml studio start in your own terminal, or the Start-menu shortcut from oml studio setup), then run with the module name";
        return (shell is not null ? $"oml mcp was started by {shell}, so its gated call is not a person's approval and oml does not start Service Studio. {yourself}."
            : doubt is not null ? $"This call came through oml mcp's gated tool, but {doubt}, so oml does not take it as a person's approval and does not start Service Studio. {yourself}."
            : $"oml does not start Service Studio without a person, and an agent's call is not one. {yourself}; or call oml studio start through oml mcp's gated tool (the person approves it).")
            + Ending(permitNote);
    }

    // The programs that count as a shell when they started oml mcp (by file name, without .exe). busybox runs its sh applet.
    static readonly string[] Shells = ["cmd", "powershell", "pwsh", "bash", "sh", "wsl", "zsh", "fish", "dash", "nu", "busybox"];
    // The programs that only run another one (`env oml mcp`, `timeout 600 oml mcp`, ...): oml mcp's client is looked for
    // above them. `start` and `time` are also shell built-ins; their .exe forms (and conhost, winpty's agent) are listed here.
    // Only these names are looked through: any other program above oml mcp counts as its client. runas is not listed: it
    // starts its program through the seclogon service, so svchost, never runas, is the parent.
    static readonly string[] Wrappers = ["env", "timeout", "nohup", "nice", "stdbuf", "time", "xargs", "winpty", "winpty-agent", "conhost", "start", "setsid", "sudo"];
    const int WrapperDepth = 8;
    internal static readonly string DepthDoubt = $"oml could not confirm the MCP client that started oml mcp (more than {WrapperDepth} wrappers stand between them)";
    // The doubt when reading a process fails after the parent is confirmed as oml mcp (ApprovedByMcp's catch).
    internal static string CaughtDoubt(Exception e) => $"oml could not finish checking the MCP client that started oml mcp ({e.GetType().Name}: {e.Message})";

    // How FileRefusal and StartRefusal name a shell that started oml mcp, with the wrappers between them.
    internal static string ShellWording(string shell, IReadOnlyList<string> through) =>
        $"{shell}, a shell, not by an MCP client" + (through.Count == 0 ? "" : $" (through {string.Join(", ", through)})");

    // The approval oml mcp gives its gated child (InternalEnv.GatedApproved): "<oml mcp's process id>.<its start time>.<nonce>".
    // The nonce is 128 random bits made when oml mcp first needs one; it lives in that process's memory and as the name of a
    // mutex that process holds, so only that oml mcp and the child it started carry it. The child checks the value against its
    // real parent (ApprovedByMcp), so a value typed by hand, left in a shell, or copied to another process is no approval.
    static string? approvalNonce;
    static Mutex? approvalMutex;
    const string ApprovalMutexPrefix = @"Local\oml-gated-";

    public static string IssueApproval()
    {
        lock (typeof(StudioLaunch))
        {
            if (approvalNonce is null)
            {
                var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
                approvalMutex = new Mutex(false, ApprovalMutexPrefix + nonce);   // kept for the life of this process
                approvalNonce = nonce;
            }
        }
        return $"{Environment.ProcessId}.{ProcessStart(GetCurrentProcess())}.{approvalNonce}";
    }

    static long ProcessStart(IntPtr process) => GetProcessTimes(process, out var created, out _, out _, out _) ? created : 0;

    // Does the approval value name this process's real parent (its id and start time) and a nonce that parent holds?
    static bool ApprovalNamesParent(string value, int parentId, IntPtr parent)
    {
        var parts = value.Split('.');
        if (parts.Length != 3 || !int.TryParse(parts[0], out var id) || id != parentId || !long.TryParse(parts[1], out var start) || start == 0 || start != ProcessStart(parent)) return false;
        if (parts[2].Length != 32 || !parts[2].All(Uri.IsHexDigit)) return false;
        if (!Mutex.TryOpenExisting(ApprovalMutexPrefix + parts[2], out var held)) return false;
        held.Dispose();
        return true;
    }

    // oml mcp's approved gated call: the approval value is set and names the parent process (ApprovalNamesParent), the parent
    // process is oml mcp itself (the same oml.exe, started
    // before this process: a reused process id belongs to a later process), and oml mcp's own parent, its client, is not a
    // shell (`shell` words it then, ShellWording). A known wrapper (Wrappers) is no client: its own parent is checked, up to
    // WrapperDepth wrappers. The value alone is not enough: an agent can set one in its own shell. Any doubt (not Windows,
    // a process that is gone or cannot be read, more wrappers than WrapperDepth) is no; past the check that the parent is oml
    // mcp, `doubt` says which, so the refusal does not send the caller back to the tool it came through.
    static bool ApprovedByMcp(out string? shell, out string? doubt)
    {
        shell = null;
        doubt = null;
        if (Environment.GetEnvironmentVariable(InternalEnv.GatedApproved) is not { Length: > 0 } approval || !OperatingSystem.IsWindows()) return false;
        // Set once the parent is confirmed as oml mcp: from then on a failure is a doubt, so the refusal does not offer the
        // gated tool the call came through.
        var fromMcp = false;
        try
        {
            var self = GetCurrentProcess();
            if (ParentId(self) is not { } parentId) return false;
            var parent = OpenProcess(QueryLimitedInformation, false, parentId);
            if (parent == IntPtr.Zero) return false;
            try
            {
                if (!ApprovalNamesParent(approval, parentId, parent) || !StartedBefore(parent, self) || ImagePath(parent) is not { } image || Environment.ProcessPath is not { } own
                    || !string.Equals(Path.GetFullPath(image), Path.GetFullPath(own), StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(FirstCommand(CommandLine(parent)), "mcp", StringComparison.OrdinalIgnoreCase)) return false;
                fromMcp = true;
                // oml mcp's client: the program that started it, above any wrapper.
                var through = new List<string>();
                var child = parent;
                var opened = new List<IntPtr>();
                try
                {
                    while (true)
                    {
                        var below = through.Count == 0 ? "oml mcp" : through[^1];
                        string Gone() => $"oml could not confirm the MCP client that started oml mcp (the program that started {below} is gone or cannot be read)";
                        if (ParentId(child) is not { } clientId) { doubt = Gone(); return false; }
                        var client = OpenProcess(QueryLimitedInformation, false, clientId);
                        if (client == IntPtr.Zero) { doubt = Gone(); return false; }
                        opened.Add(client);
                        if (!StartedBefore(client, child) || ImagePath(client) is not { } clientImage) { doubt = Gone(); return false; }
                        var name = Path.GetFileNameWithoutExtension(clientImage);
                        if (Shells.Contains(name, StringComparer.OrdinalIgnoreCase)) { shell = ShellWording(Path.GetFileName(clientImage), through); return false; }
                        if (!Wrappers.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
                        if (through.Count >= WrapperDepth) { doubt = DepthDoubt; return false; }
                        through.Add(Path.GetFileName(clientImage));
                        child = client;
                    }
                }
                finally { foreach (var h in opened) CloseHandle(h); }
            }
            finally { CloseHandle(parent); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or ArgumentException or NotSupportedException or IOException or System.Security.SecurityException)
        {
            if (fromMcp) doubt = CaughtDoubt(e);
            return false;
        }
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
    public static int OpenWaitSeconds => int.TryParse(InternalEnv.Get(InternalEnv.OpenWaitSeconds), out var s) && s > 0 ? s : 180;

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
    public static IDisposable? Begin(out string? refusal, bool fileOpen, string? program = null)
    {
        const string name = "oml-studio-launch";
        // A stand-in host (a test's fake, a program that is not OutSystems' Service Studio) never touches the machine's record or
        // lock: it has a record and a lock of its own, tied to this process's temp folder (a test's own work folder).
        lastLaunchFake = IsFakeHost(program ?? (fileOpen ? OpenerProgram() : null));
        var mutex = new Mutex(false, @"Global\" + (lastLaunchFake ? FakeScope() : name));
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
        if ((!fileOpen || StartsStudio()) && LaunchRecordRefusal(name, fileOpen, lastLaunchFake) is { } tooMany)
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
    static string? LaunchRecordRefusal(string name, bool fileOpen, bool fake)
    {
        var now = DateTime.UtcNow;
        string[] folders = fake ? [FakeRecordFolder()]
            : [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "oml-cli"), Locations.OmlFolder];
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
                        return LimitText(recent.Count, (recent[recent.Count - LaunchLimit] + LaunchWindow).ToLocalTime(), fileOpen, fileOpen && OperatingSystem.IsWindows() ? OpenerFolder() : null);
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

    // The limit's refusal. oml studio start: start Service Studio by hand. A file open counts only when no Service Studio of
    // the install that opens .oml files runs (StartsStudio), so the text names that install (opener) and says to open the
    // file by hand; it never claims that a running Service Studio would take the file (it may run from another install).
    // opener null (no install found, or not Windows): StartsStudio could not check, so the text says that, not "none runs".
    internal static string LimitText(int count, DateTime freeLocal, bool fileOpen, string? opener)
    {
        var head = $"Service Studio was launched {count} times on this machine in the last {LaunchWindow.TotalMinutes:0} minutes, the most oml allows; oml starts it again after {freeLocal:HH:mm} (local time). ";
        var why = opener is null
            ? "This open counts as a start of a new Service Studio: oml could not check which Service Studio runs (it found no install that opens .oml files)."
            : $"This open would start a new Service Studio: none of the install that opens .oml files ({opener}) runs.";
        return head + (fileOpen
            ? why + " Until then open the file in Service Studio yourself, then run with the module name. The limit guards against a loop of launches."
            : "Until then start Service Studio yourself (the Start-menu shortcut from oml studio setup). The limit guards against a loop of launches.");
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
    // runs in this Windows session. That install is the folder of the program that opens the file: the test seam
    // (OpenWith), else the .oml file association, else Locations.ServiceStudio. A file opened in a running Service Studio is
    // taken to open there, in no new window (not yet verified live: tests/live-pass.md, as the header says). Any doubt (not
    // Windows, no folder, a process that cannot be read) is yes: the open counts.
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

    // True while the launch Begin took the slot for is a stand-in host's (see IsFakeHost); LogPermitLaunch reads it.
    static bool lastLaunchFake;

    // A host that is not OutSystems' Service Studio: the program exists and its file version names another company (a test's
    // fake ServiceStudio.exe, a .cmd launcher). A program that is missing or cannot be read counts as the real one: the guard
    // stays on whenever there is a doubt. Never decided by an environment variable, so no setting moves a real launch out of
    // the machine's record.
    internal static bool IsFakeHost(string? program)
    {
        if (program is null) return false;
        try
        {
            if (!File.Exists(program)) return false;
            return FileVersionInfo.GetVersionInfo(program).CompanyName is not { } company || !company.Contains("OutSystems", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    // The record folder and lock name of stand-in hosts: the temp folder of this process (regress gives every unit its own).
    static string FakeRecordFolder() => Path.Combine(Path.GetTempPath(), "oml-cli");
    static string FakeScope()
    {
        var folder = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\', '/').ToLowerInvariant();
        return "oml-studio-launch-fake-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(folder)), 0, 6);
    }

    // The test seam for the program that opens a .oml file: the hidden command-line option --open-with <program>, taken from the
    // command line in Program.Run by TakeOpenWith and kept in process memory (AppContext, which the launcher and Core share).
    // It is never read from the environment, a child process does not inherit it, and a call that comes through oml mcp or oml
    // code carries no such option. It is accepted only for a stand-in host (IsFakeHost: an existing program that is not
    // OutSystems' own), so it cannot name the real ServiceStudio.exe, and it picks nothing that an agent could not start by
    // itself: every launch rule (a person, one at a time, the limit, the permit) is checked before the program runs.
    const string OpenWithKey = "oml.studio.openWith";
    const string OpenWithOption = "--open-with";

    static string? OpenWith => AppContext.GetData(OpenWithKey) as string;

    // Takes --open-with <program> out of the command line. error: why the program is not accepted (null when it is or none was given).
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
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { error = $"Unknown option {OpenWithOption}."; }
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
                if (AssocQueryString(0, AssocExecutable, ".oml", null, exe, ref size) == 0 && exe.Length > 0) return Path.GetFullPath(exe.ToString());
            }
            return Locations.ServiceStudio is { Length: > 0 } studio ? Path.Combine(Path.GetFullPath(studio), "ServiceStudio.exe") : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or ArgumentException or NotSupportedException or IOException or System.Security.SecurityException) { return null; }
    }

    // The folder of the program that opens a .oml file (see StartsStudio), or null.
    static string? OpenerFolder()
    {
        try
        {
            if (OpenWith is { } fake) return Path.GetDirectoryName(fake);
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

    // Opens a .oml file in Service Studio (its file association), or in the test seam's program (OpenWith). When this
    // starts a new Service Studio (none of the install runs), it starts outside the caller's job and console (StartDetached),
    // so closing the terminal that ran oml does not close it; a file handed to a Service Studio that runs already starts nothing.
    public static void OpenFile(string path)
    {
        if (OpenWith is { } fake)
        {
            var pid = StartDetached(Quote(fake) + " " + Quote(path), null, gui: false, out _);
            LogPermitLaunch("open " + path, pid);
            return;
        }
        // Only a .oml file is ever shell-opened here (the callers check it already; this keeps any other file type from running).
        if (!IsOmlFile(path)) throw new InvalidOperationException($"Only a .oml file opens in Service Studio, not {path}.");
        // "start" is cmd's ShellExecute: the same association the shell open used, with no parsing of the association's command.
        // cmd itself starts detached, so what it starts is not in the caller's job either. A path cmd would read as more than a
        // name (% ! ") is shell-opened as before.
        if (OperatingSystem.IsWindows() && StartsStudio() && path.IndexOfAny(['%', '!', '"', '^', '&']) < 0
            && Path.Combine(Environment.SystemDirectory, "cmd.exe") is { } cmd && File.Exists(cmd))
        {
            StartDetached(Quote(cmd) + " /c start \"\" " + Quote(path), null, gui: false, out _);
            LogPermitLaunch("open " + path, null);
            return;
        }
        using var shell = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        LogPermitLaunch("open " + path, ProcessId(shell));
    }

    static string Quote(string s) => "\"" + s + "\"";

    // Starts a program outside the caller's job object and console, and returns its process id. A terminal (Windows Terminal,
    // VS Code's, a CI agent) can put its whole tree in a job object with kill-on-close, and a program that shares the
    // caller's console is closed with it: Process.Start with UseShellExecute does neither, so Service Studio ended when the
    // terminal that ran oml studio start was closed. CREATE_BREAKAWAY_FROM_JOB leaves the job (refused with access denied
    // when the job does not allow breakaway: then it starts without, and inJob says so), DETACHED_PROCESS (gui) or
    // CREATE_NO_WINDOW (a console program such as cmd or a test's launcher) leaves the console, and CREATE_NEW_PROCESS_GROUP
    // keeps the caller's Ctrl+C away. The caller's environment is inherited (DOTNET_STARTUP_HOOKS is set for this process only).
    internal static int? StartDetached(string commandLine, string? workingDirectory, bool gui, out bool inJob)
    {
        inJob = false;
        if (!OperatingSystem.IsWindows())
        {
            var parts = commandLine.Split('"', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            using var p = Process.Start(new ProcessStartInfo(parts[0]) { UseShellExecute = false, WorkingDirectory = workingDirectory ?? "" });
            return ProcessId(p);
        }
        const uint NewProcessGroup = 0x200, Detached = 0x8, NoWindow = 0x08000000, Breakaway = 0x01000000, UnicodeEnvironment = 0x400;
        var flags = NewProcessGroup | (gui ? Detached : NoWindow) | UnicodeEnvironment;
        // 1. Leave the job (CREATE_BREAKAWAY_FROM_JOB); the job must allow it, else access denied (5).
        var info = new StartupInfoEx { Startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfoEx>() } };
        var line = new StringBuilder(commandLine);
        if (CreateProcess(null, line, IntPtr.Zero, IntPtr.Zero, false, flags | Breakaway, IntPtr.Zero, workingDirectory, ref info, out var created)) return Finish(created, false, out inJob);
        var error = Marshal.GetLastWin32Error();
        if (error != 5) throw new System.ComponentModel.Win32Exception(error);
        // 2. The job does not allow breakaway: plain start, the program stays in the caller's job (inJob says so, and the
        //    caller tells the person to start Service Studio from a terminal that allows it, or from the Start menu).
        //    Never name another process (Explorer) as the parent: that is parent-process spoofing (MITRE ATT&CK T1134.004),
        //    which endpoint protection flags, and a bank's security team would rightly stop oml for it.
        info = new StartupInfoEx { Startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfoEx>() } };
        line = new StringBuilder(commandLine);
        if (!CreateProcess(null, line, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, workingDirectory, ref info, out created)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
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

    [StructLayout(LayoutKind.Sequential)] struct StartupInfoEx { public StartupInfo Startup; public IntPtr AttributeList; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int cb; public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateProcessW")]
    static extern bool CreateProcess(string? application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles,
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
