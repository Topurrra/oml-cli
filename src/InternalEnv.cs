namespace OmlCli;

// oml's own parent-to-child plumbing. Never a user option and never documented: nothing here is a setting a person turns on
// or off (settings are keys of the project configuration, `oml config set <key> <value>`). Linked into OmlCli.Core as well.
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

    // Launcher-to-Core mirrors. The launcher (ProjectConfig.ApplyEnvironment) sets each one from the project configuration
    // on every run, or clears it; Core, a separate assembly in the same process, reads them. They live in the process's
    // AppContext data, not in the environment, so no child process inherits one and a value in a person's environment
    // can never stand in for one.
    public const string Author = "oml.mirror.author";
    public const string FlowLayoutKeep = "oml.mirror.flowLayoutKeep";
    public const string StudioUrl = "oml.mirror.studioUrl";
    public const string StudioPort = "oml.mirror.studioPort";
    public const string AutoApproveInstall = "oml.mirror.autoApprove.install";
    public const string AutoApprovePublish = "oml.mirror.autoApprove.publish";
    public const string AutoApproveReferences = "oml.mirror.autoApprove.references";
    public const string AutoApproveDeletes = "oml.mirror.autoApprove.deletes";
    public const string AutoApproveData = "oml.mirror.autoApprove.data";
    public const string CommandsOff = "oml.mirror.commandsOff";
    public const string UsageLogOff = "oml.mirror.usageLogOff";
    public const string Output = "oml.mirror.output";
    public const string StrictExpressions = "oml.mirror.strictExpressions";
    public const string AllowPublic = "oml.mirror.apply.allowPublic";
    public const string ChainOff = "oml.mirror.chainOff";
    public const string StoreMaxKb = "oml.mirror.storeMaxKb";
    public const string OpenWaitSeconds = "oml.mirror.openWaitSeconds";

    public static string? Get(string name) => AppContext.GetData(name) as string;
    public static void Set(string name, string? value) => AppContext.SetData(name, value);
    public static bool Is(string name) => Get(name) == "1";
}
