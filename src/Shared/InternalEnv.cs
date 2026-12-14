namespace OmlCli.Shared;

// oml's own parent-to-child plumbing. Never a user option and never documented: nothing here is a setting a person
// turns on or off (settings are keys of the project configuration, `oml config set <key> <value>`).
// Every other file refers to these names; no other file spells one.
static class InternalEnv
{
    // Process environment variables one oml sets for a program it starts. A value that was inherited from a shell
    // means nothing by itself: each reader checks it (StudioLaunch.ApprovedByMcp for the approval) or overwrites it.
    public const string Exe = "OML_EXE";                       // this oml.exe, for the oml code runtime and its programs
    public const string CodeProject = "OML_CODE_PROJECT";      // the project root oml code works in
    public const string CodeDaemon = "OML_CODE_DAEMON";        // "0" for the oml code runtime's Python host: its daemon is retired
    public const string GatedApproved = "OML_GATED_APPROVED";  // oml mcp's gated tool to its child: see StudioLaunch.IssueApproval
    public const string UiRequest = "OML_UI_REQUEST";          // the request a Service Studio dialog script reads
}
