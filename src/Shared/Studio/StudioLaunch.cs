using OmlCli.Shared.Terminal;

namespace OmlCli.Shared.Studio;

// The one place where oml starts Service Studio or shell-opens a .oml file in it, so the launcher's `oml studio start`
// and Core's publish/references follow the same three rules. Service
// Studio opens a window for every start, and an agent in a loop once opened about 46 of them. The rules make an agent's
// launch harder and bound an accidental loop; they cannot prove that a person is there, and they do not stop an agent
// that sets out to get past them (see what is not caught below):
//  1. A person is likely present: a console (stdin and stdout not redirected) with no agent or CI variable set (the
//  gates'
//     rule, ProjectConfig.PersonAtTerminal; --ask never counts, an agent can add them), or a call that oml mcp's
//     gated tool ran (its MCP client asks the person first): the approval value (IssueApproval), which oml mcp gives
//     its gated child only, and which counts only when it names this process's parent (its process id and start time)
//     and a nonce that only that oml mcp holds, this process's parent is that oml mcp, and that oml mcp's own parent is
//     not a shell (ApprovedByMcp: an MCP client starts oml mcp itself; a shell is an agent or a script that started its
//     own). Known wrappers between them (env, timeout, nohup, xargs, winpty, ...) are looked through: `env oml mcp`
//     from a shell is a shell's. A value typed in an agent's shell, copied from another process, or passed through
//     another oml command that starts oml, is refused.
//  2. One launch at a time on this machine: a named mutex held from the launch until Service Studio has opened the
//  module
//     (or the launch call has returned). A second launch is refused while one is starting; the mutex dies with its
//     process, so a crashed oml never blocks the next launch. A batch publish takes it for each module it opens.
//  3. At most LaunchLimit (3) starts of a new Service Studio process in LaunchWindow (10 minutes) on this machine,
//  whoever
//     asks. A start is `oml studio start`, or a file opened while no ServiceStudio.exe of the install that opens it
//     runs in this Windows session (StartsStudio). A file opened in a Service Studio that runs already is taken to open
//     there, in no new window (not yet verified live: tests/live-pass.md), and does not count, so a batch publish into
//     a running Service Studio is never stopped by the limit. The launch record (one time per start, read and written
//     while the mutex is held) refuses the next start and says when it frees up.
// What is not caught:
//  - an agent whose terminal is a real console and that sets no agent variable; for example Start-Process (or start)
//  with
//    the agent variables removed gives oml a console of its own (tests/studio-check.ps1's Console-Run does exactly
//    this);
//  - an oml mcp started by a program that is neither a shell nor a listed wrapper (a short Python script, node, find
//  -exec,
//    a renamed env.exe), and oml code's own oml mcp when code.requireTerminal is off: the agent approves those gated
//    calls;
//  - the launch record is a plain file this user can write: deleting it resets rule 3 (tests/lib.ps1
//  Clear-LaunchRecord);
//  - a process named ServiceStudio.exe in the folder of the program that opens the file makes rule 3 count nothing, and
//    the hidden --open-with option (see OpenWith; stand-in programs only) picks that folder (a renamed exe there is
//    enough);
//  - rule 3 never bounds opens into a running Service Studio: publish and references connect to a running one before
//  they
//    open a file (Studio.OpenModule), so in real use their file opens count nothing and rest on the premise above. If a
//    hung Service Studio or a failed hand-off ever starts a second instance, an agent past rule 1 can repeat opens
//    about once a second, uncounted;
//  - outsystems.openWaitSeconds (a setting of the project configuration) shortens rule 2's hold (the wait for the
//  module to open);
//  - the person's permit (StudioPermit.cs) is a plain file this user can write, and a process that redirects
//  LOCALAPPDATA
//    reads another one: a process of the same user can make a permit itself. The permit, like the guard, protects
//    against well-behaved agents, not hostile code; the log it writes is a plain file too. Under a permit rule 1 holds
//    only for the permit's environment, which is the one Service Studio reports (a live ask of oml studio, else the
//    last one seen).
// So rules 2 and 3 bound an accidental loop, not an agent that sets out to get past them. A permit the person made (oml
// studio permit --until <time> --environment <host>, at most 24 hours) satisfies rule 1 for that environment alone;
// rules 2 and 3 stay. No environment variable moves the mutex or the record of a real launch. A stand-in host
// (IsFakeHost: not OutSystems' own program) gets a record and a mutex of its own in this process's temp folder, so a
// test never counts in the machine's record. Tests: the hidden command-line option --open-with <program> (OpenWith)
// runs another program with the file instead of shell-opening it (the install that opens it is then that program's
// folder), and outsystems.openWaitSeconds shortens the wait for the module to open (seconds); a test's fake host counts
// in the record of its own temp folder (tests/lib.ps1 Get-LaunchRecordFiles), never in the machine's.
static partial class StudioLaunch
{
    public const int LaunchLimit = 3;
    public static readonly TimeSpan LaunchWindow = TimeSpan.FromMinutes(10);

    public static bool PersonPresent() => PersonAtConsole() || ApprovedByMcp(out _, out _);

    // A console with no agent or CI variable set: the gates' rule (ProjectConfig.PersonAtTerminal). --ask is no person
    // here.
    static bool PersonAtConsole() =>
        !Prompt.AgentSession() && !Console.IsInputRedirected && !Console.IsOutputRedirected;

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

    // The refusal texts. shell: a shell started oml mcp (ShellWording). doubt: the call came through oml mcp's gated
    // tool, but its client could not be confirmed (ApprovedByMcp), so the text never offers that tool as the way out.
    internal static string FileRefusalText(string file, string? shell, string? doubt, string? permitNote = null)
    {
        var yourself =
            $"Open {file} in Service Studio yourself, then run with the module name; or ask the person to run this command in their own terminal";
        return (shell is not null
            ? $"oml mcp was started by {shell}, so its gated call is not a person's approval and oml does not open Service Studio. {yourself}."
            : doubt is not null
                ? $"This call came through oml mcp's gated tool, but {doubt}, so oml does not take it as a person's approval and does not open Service Studio. {yourself}."
            : $"oml does not open Service Studio without a person, and an agent's call is not one. {yourself}, or call it through oml mcp's gated tool (the person approves it).")
            + Ending(permitNote);
    }

    // What follows an agent refusal: why a permit does not cover the launch (when one exists), then how the person
    // allows it.
    static string Ending(string? permitNote) => (permitNote is null ? "" : " " + permitNote) + " " + PermitHint;

    internal static string StartRefusalText(string? shell, string? doubt, string? permitNote = null)
    {
        const string yourself =
            "Start Service Studio yourself (oml studio start in your own terminal, or the Start-menu shortcut from oml studio setup), then run with the module name";
        return (shell is not null
            ? $"oml mcp was started by {shell}, so its gated call is not a person's approval and oml does not start Service Studio. {yourself}."
            : doubt is not null
                ? $"This call came through oml mcp's gated tool, but {doubt}, so oml does not take it as a person's approval and does not start Service Studio. {yourself}."
            : $"oml does not start Service Studio without a person, and an agent's call is not one. {yourself}; or call oml studio start through oml mcp's gated tool (the person approves it).")
            + Ending(permitNote);
    }
}
