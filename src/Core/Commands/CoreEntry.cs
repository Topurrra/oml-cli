using System.Text.Json;
using OmlCli.Core.Authoring;
using OmlCli.Core.Specs;
using OmlCli.Core.Visuals;
using OmlCli.Shared;

[assembly: OmlCli.Shared.CoreEntry(typeof(OmlCli.Core.Commands.CoreEntry))]

namespace OmlCli.Core.Commands;

// Core's side of ICoreEntry: each member hands over to the command code that was the reflection target before.
sealed class CoreEntry : ICoreEntry
{
    public void Connect(CoreHost host)
    {
        Cli.Gate = host.Gate;
        Cli.Isolate = host.Isolate;
        Cli.LauncherRun = host.LauncherRun;
        if (host.SelfTestLimitSeconds > 0) SelfTest.LimitSeconds = host.SelfTestLimitSeconds;
        if (host.RefuseLoadsContaining is not null) Model.RefuseLoadsContaining = host.RefuseLoadsContaining;
    }

    public int Run(string serviceStudioDir, string[] args) => Cli.Run(serviceStudioDir, args);
    public int RunImage(string[] args) => ImageAssets.Run(args);
    public string? Serve() => Cli.Serve();
    public (int Code, string Stdout, string Stderr) Capture(string serviceStudioDir, string[] args) =>
        Cli.Capture(serviceStudioDir, args);
    public string? SelfTestAbandoned => SelfTest.Abandoned;
    public string SelfTestReport(string serviceStudioDir) => Cli.SelfTestReport(serviceStudioDir);
    public string SpecCheckNames(string serviceStudioDir, string source, string[] specs) =>
        Cli.SpecCheckNames(serviceStudioDir, source, specs);
    public string SpecCheckModelOps(string serviceStudioDir, string specText) =>
        Cli.SpecCheckModelOps(serviceStudioDir, specText);

    // The records SpecShapes names (the root and the typed edit operations); a name it adds must be added here.
    public Type SpecRecord(string name) => name switch
    {
        "Spec" => typeof(Spec),
        "AccessSpec" => typeof(AccessSpec),
        "ActionSpec" => typeof(ActionSpec),
        "ScreenSpec" => typeof(ScreenSpec),
        "OnExceptionSpec" => typeof(OnExceptionSpec),
        _ => throw new ArgumentException($"{name} is not a spec record that oml spec check reads.", nameof(name)),
    };

    public List<string> QueryProblems(JsonElement aggregate) => QueryShapes.Problems(aggregate);
    public IReadOnlyDictionary<int, (string Column, string Written)> GroupedSortMoves(JsonElement aggregate) =>
        QueryShapes.GroupedSorts(aggregate).Moves;

    public void WarmUp(string serviceStudioDir) => Cli.WarmUp(serviceStudioDir);
    public string? WarmBegin(string serviceStudioDir, long callerStartupMs) =>
        Cli.WarmBegin(serviceStudioDir, callerStartupMs);
    public long WarmEnd(long limitMb) => Cli.WarmEnd(limitMb);
}
