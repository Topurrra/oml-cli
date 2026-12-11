using System.Runtime.InteropServices;
using System.Text;

namespace OmlCli.Shared.Studio;

static partial class StudioLaunch
{
    // The programs that count as a shell when they started oml mcp (by file name, without .exe). busybox runs its sh
    // applet.
    static readonly string[] Shells =
        ["cmd", "powershell", "pwsh", "bash", "sh", "wsl", "zsh", "fish", "dash", "nu", "busybox"];
    // The programs that only run another one (`env oml mcp`, `timeout 600 oml mcp`, ...): oml mcp's client is looked
    // for above them. `start` and `time` are also shell built-ins; their .exe forms (and conhost, winpty's agent) are
    // listed here. Only these names are looked through: any other program above oml mcp counts as its client. runas is
    // not listed: it starts its program through the seclogon service, so svchost, never runas, is the parent.
    static readonly string[] Wrappers =
        [
            "env",
            "timeout",
            "nohup",
            "nice",
            "stdbuf",
            "time",
            "xargs",
            "winpty",
            "winpty-agent",
            "conhost",
            "start",
            "setsid",
            "sudo"];
    const int WrapperDepth = 8;
    internal static readonly string DepthDoubt =
        $"oml could not confirm the MCP client that started oml mcp (more than {WrapperDepth} wrappers stand between them)";
    // The doubt when reading a process fails after the parent is confirmed as oml mcp (ApprovedByMcp's catch).
    internal static string CaughtDoubt(Exception e) =>
        $"oml could not finish checking the MCP client that started oml mcp ({e.GetType().Name}: {e.Message})";

    // How FileRefusal and StartRefusal name a shell that started oml mcp, with the wrappers between them.
    internal static string ShellWording(string shell, IReadOnlyList<string> through) =>
        $"{shell}, a shell, not by an MCP client"
            + (through.Count == 0 ? "" : $" (through {string.Join(", ", through)})");

    // The approval oml mcp gives its gated child (InternalEnv.GatedApproved): "<oml mcp's process id>.<its start
    // time>.<nonce>". The nonce is 128 random bits made when oml mcp first needs one; it lives in that process's memory
    // and as the name of a mutex that process holds, so only that oml mcp and the child it started carry it. The child
    // checks the value against its real parent (ApprovedByMcp), so a value typed by hand, left in a shell, or copied to
    // another process is no approval.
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

    static long ProcessStart(IntPtr process) =>
        GetProcessTimes(process, out var created, out _, out _, out _) ? created : 0;

    // Does the approval value name this process's real parent (its id and start time) and a nonce that parent holds?
    static bool ApprovalNamesParent(string value, int parentId, IntPtr parent)
    {
        var parts = value.Split('.');
        if (parts.Length != 3 || !int.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out var id)
            || id != parentId
            || !long.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var start) || start == 0
            || start != ProcessStart(parent)) return false;
        if (parts[2].Length != 32 || !parts[2].All(Uri.IsHexDigit)) return false;
        if (!Mutex.TryOpenExisting(ApprovalMutexPrefix + parts[2], out var held)) return false;
        held.Dispose();
        return true;
    }

    // oml mcp's approved gated call: the approval value is set and names the parent process (ApprovalNamesParent), the
    // parent process is oml mcp itself (the same oml.exe, started
    // before this process: a reused process id belongs to a later process), and oml mcp's own parent, its client, is
    // not a shell (`shell` words it then, ShellWording). A known wrapper (Wrappers) is no client: its own parent is
    // checked, up to WrapperDepth wrappers. The value alone is not enough: an agent can set one in its own shell. Any
    // doubt (not Windows, a process that is gone or cannot be read, more wrappers than WrapperDepth) is no; past the
    // check that the parent is oml mcp, `doubt` says which, so the refusal does not send the caller back to the tool it
    // came through.
    static bool ApprovedByMcp(out string? shell, out string? doubt)
    {
        shell = null;
        doubt = null;
        if (Environment.GetEnvironmentVariable(InternalEnv.GatedApproved) is not { Length: > 0 } approval
            || !OperatingSystem.IsWindows()) return false;
        // Set once the parent is confirmed as oml mcp: from then on a failure is a doubt, so the refusal does not offer
        // the gated tool the call came through.
        var fromMcp = false;
        try
        {
            var self = GetCurrentProcess();
            if (ParentId(self) is not { } parentId) return false;
            var parent = OpenProcess(QueryLimitedInformation, false, parentId);
            if (parent == IntPtr.Zero) return false;
            try
            {
                if (!ApprovalNamesParent(approval, parentId, parent) || !StartedBefore(parent, self)
                    || ImagePath(parent) is not { } image || Environment.ProcessPath is not { } own
                    || !string.Equals(
                        Path.GetFullPath(image), Path.GetFullPath(own), StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(FirstCommand(CommandLine(parent)), "mcp", StringComparison.OrdinalIgnoreCase))
                    return false;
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
                        string Gone() =>
                            $"oml could not confirm the MCP client that started oml mcp (the program that started {below} is gone or cannot be read)";
                        if (ParentId(child) is not { } clientId) { doubt = Gone(); return false; }
                        var client = OpenProcess(QueryLimitedInformation, false, clientId);
                        if (client == IntPtr.Zero) { doubt = Gone(); return false; }
                        opened.Add(client);
                        if (!StartedBefore(client, child) || ImagePath(client) is not { } clientImage)
                        {
                            doubt = Gone();
                            return false;
                        }
                        var name = Path.GetFileNameWithoutExtension(clientImage);
                        if (Shells.Contains(name, StringComparer.OrdinalIgnoreCase))
                        {
                            shell = ShellWording(Path.GetFileName(clientImage), through);
                            return false;
                        }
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
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or ArgumentException
            or NotSupportedException or IOException or System.Security.SecurityException)
        {
            if (fromMcp) doubt = CaughtDoubt(e);
            return false;
        }
    }

    // The id of the process that started this one, or null.
    static int? ParentId(IntPtr process)
    {
        var basic = new BasicInformation();
        return NtQueryInformationProcess(process, 0, ref basic, Marshal.SizeOf<BasicInformation>(), out _) == 0
            ? unchecked((int)basic.InheritedFromUniqueProcessId.ToInt64()) : null;
    }

    // `earlier` was started before (or with) `later`.
    static bool StartedBefore(IntPtr earlier, IntPtr later) =>
        GetProcessTimes(earlier, out var first, out _, out _, out _)
            && GetProcessTimes(later, out var second, out _, out _, out _) && first <= second;

    static string? ImagePath(IntPtr process)
    {
        var size = 32768;
        var image = new StringBuilder(size);
        return QueryFullProcessImageName(process, 0, image, ref size) ? image.ToString() : null;
    }

    // The command of an oml command line: the first word after the program that is not an option (or a .dll, for dotnet
    // oml.dll).
    internal static string? FirstCommand(string? commandLine)
    {
        if (commandLine is null) return null;
        var words = new List<string>();
        var word = new StringBuilder();
        var (quoted, any) = (false, false);
        foreach (var c in commandLine + " ")
        {
            if (c == '"') { quoted = !quoted; any = true; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any) words.Add(word.ToString());
                word.Clear();
                any = false;
                continue;
            }
            word.Append(c); any = true;
        }
        return words.Skip(1)
            .FirstOrDefault(w => !w.StartsWith('-') && !w.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
    }

    static string? CommandLine(IntPtr process)
    {
        _ = NtQueryInformationProcess(process, CommandLineInformation, IntPtr.Zero, 0, out var length);
        if (length <= 0 || length > 1 << 20) return null;
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (NtQueryInformationProcess(process, CommandLineInformation, buffer, length, out _) != 0) return null;
            // A UNICODE_STRING: Length in bytes, MaximumLength, then the pointer to the text (at IntPtr.Size).
            return Marshal.PtrToStringUni(
                Marshal.ReadIntPtr(buffer, IntPtr.Size), (ushort)Marshal.ReadInt16(buffer) / 2);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    const int QueryLimitedInformation = 0x1000, CommandLineInformation = 60;
    [StructLayout(LayoutKind
        .Sequential)]
    struct BasicInformation { public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId; }
    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(
        IntPtr process, int infoClass, ref BasicInformation info, int length, out int returned);
    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(
        IntPtr process, int infoClass, IntPtr info, int length, out int returned);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, int id);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")]
    static extern bool GetProcessTimes(
        IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet
        .Unicode, SetLastError = true, EntryPoint = "QueryFullProcessImageNameW")]
    static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);
}
