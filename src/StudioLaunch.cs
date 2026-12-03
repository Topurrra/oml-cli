using System.Diagnostics;

namespace OmlCli;

// The one place where oml starts Service Studio or shell-opens a .oml file in it. Linked into OmlCli.Core as well (see the
// Core csproj), so the launcher's `oml studio start` and Core's publish/references follow the same two rules:
//  1. A person is present. Service Studio opens a window for every launch, and an agent in a loop once opened about 46 of
//     them. A person is: --ask (Prompt.Person), a console with no agent or CI variable (the gates' rule, here without the
//     MCP server, whose stdin is a pipe), or a call that oml mcp's gated tool ran after the approval of the person (or the
//     code-mode runtime's rule for it): OML_GATED_APPROVED=1, set by oml mcp for its gated child only.
//  2. One launch at a time on this machine: a named mutex held from the launch until Service Studio has opened the module
//     (or the launch call has returned). A second launch is refused while one is starting; the mutex dies with its process,
//     so a crashed oml never blocks the next launch.
// Tests: OML_STUDIO_OPEN_WITH runs another program with the file instead of shell-opening it (never a real Service Studio),
// OML_STUDIO_OPEN_WAIT shortens the wait for the module to open (seconds), OML_STUDIO_LAUNCH_LOCK is added to the mutex name.
static class StudioLaunch
{
    public const string ApprovedVariable = "OML_GATED_APPROVED";

    public static bool PersonPresent() =>
        Prompt.Person()
        || Environment.GetEnvironmentVariable(ApprovedVariable) == "1"
        || !Console.IsInputRedirected && !Console.IsOutputRedirected && !Prompt.AgentSession();

    // The refusal for an agent opening a .oml file, or null when a person is present.
    public static string? FileRefusal(string file) => PersonPresent() ? null
        : $"oml does not open Service Studio without a person, and an agent's call is not one. Open {file} in Service Studio yourself, then run with the module name. A person at a terminal whose output goes to a pipe adds --ask.";

    // The refusal for starting Service Studio itself (oml studio start), or null when a person is present.
    public static string? StartRefusal() => PersonPresent() ? null
        : "oml does not start Service Studio without a person, and an agent's call is not one. Start Service Studio yourself (oml studio start in a terminal, or the Start-menu shortcut from oml studio setup), then run with the module name. A person at a terminal whose output goes to a pipe adds --ask.";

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
