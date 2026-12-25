namespace OmlCli.Shared;

// The project configuration as the launcher hands it to everything that reads a setting: the launcher itself, Core and
// the rest of OmlCli.Shared. The launcher (ProjectConfig.ApplyEnvironment) builds one on every run from the project's
// file and nothing else, so a value in a person's environment can never stand in for one and no child process inherits
// one (it lives in this process's memory, not in its environment). A member that is off, null or empty is the setting's
// default.
// Core runs in its own load context but shares this one copy of OmlCli.Shared, and Shared's own readers (the usage
// log, the Service Studio address, the output mode) run in the launcher without any call into Core. A single holder
// is therefore the one route every reader can use; ICoreEntry could carry it only to Core.
sealed record ProjectSettings
{
    public string LibraryAutoUpdate { get; init; } = "off";
    public string? PrefetchPrefix { get; init; }
    public string? Author { get; init; }
    public bool FlowLayoutKeep { get; init; }
    public string? StudioUrl { get; init; }
    public int? StudioPort { get; init; }
    public bool AutoApproveInstall { get; init; }
    public bool AutoApprovePublish { get; init; }
    public bool AutoApproveReferences { get; init; }
    public bool AutoApproveDeletes { get; init; }
    public bool AutoApproveData { get; init; }

    // The gated commands the profile turns off (install, publish, references, studio).
    public IReadOnlyList<string> CommandsOff { get; init; } = [];
    public bool UsageLogOff { get; init; }
    public string? Output { get; init; }
    public long OutputMaxAnswerKb { get; init; } = 32;
    public bool StrictExpressions { get; init; }
    public bool AllowPublic { get; init; }
    public bool ChainOff { get; init; }
    public long? StoreMaxKb { get; init; }
    public int? OpenWaitSeconds { get; init; }

    // What oml's self-test runs on: the settings that change what a command decides or writes are back at their
    // defaults (the author too: the module is built without one).
    public ProjectSettings ForSelfTest() => this with
    {
        Author = null,
        AutoApproveInstall = false,
        AutoApproveDeletes = false,
        AutoApproveData = false,
        AutoApprovePublish = false,
        AutoApproveReferences = false,
        CommandsOff = [],
        FlowLayoutKeep = false,
        StrictExpressions = false,
        OutputMaxAnswerKb = 0,
    };

    static ProjectSettings current = new();

    // The settings of the run in progress. Set in one place: ProjectConfig.ApplyEnvironment (the self-test and tests
    // swap it and put it back).
    public static ProjectSettings Current
    {
        get => Volatile.Read(ref current);
        set => Volatile.Write(ref current, value);
    }
}
