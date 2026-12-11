using System.Text.Json;

namespace OmlCli.Shared;

// The launcher's one way into Core. Core compiles against Service Studio's assemblies and runs in their load context
// (ServiceStudioContext in Program.cs), so the launcher never names a Core type: it reads [assembly: CoreEntry] from
// the loaded OmlCli.Core and calls everything else through this interface. This assembly is resolved from the default
// load context by both sides, so the interface is one type and the cast holds.
public interface ICoreEntry
{
    // Once, right after the launcher loads Core: what Core asks the launcher for.
    void Connect(CoreHost host);

    // One command line (oml inspect, oml apply, ...): Core's dispatch, after the commands.* gate.
    int Run(string serviceStudioDir, string[] args);

    // oml image.
    int RunImage(string[] args);

    // oml mcp, before each Core command: keeps modules open between calls. Returns why to refuse the call, or null.
    string? Serve();

    // One command of oml dashboard or oml watch, with its output collected and the dashboard's allow-list applied.
    (int Code, string Stdout, string Stderr) Capture(string serviceStudioDir, string[] args);

    // Why no command may run any more (a self-test past its limit may still hold the model), or null.
    string? SelfTestAbandoned { get; }

    // oml doctor --selftest: the self-test report as JSON, printed by nobody.
    string SelfTestReport(string serviceStudioDir);

    // oml spec check: the names only the module can judge, and the Model API types of add and set edits (JSON lists).
    string SpecCheckNames(string serviceStudioDir, string source, string[] specs);
    string SpecCheckModelOps(string serviceStudioDir, string specText);

    // oml spec check without Service Studio: the spec records apply reads (by their type name: Spec, ScreenSpec, ...),
    // and the checks apply runs on an aggregate's lists.
    Type SpecRecord(string name);
    List<string> QueryProblems(JsonElement aggregate);
    IReadOnlyDictionary<int, (string Column, string Written)> GroupedSortMoves(JsonElement aggregate);

    // A warm worker: once before it takes commands, then before and after each one. WarmBegin returns why the worker
    // must stop taking commands, or null; WarmEnd returns the working set in MB.
    void WarmUp(string serviceStudioDir);
    string? WarmBegin(string serviceStudioDir, long callerStartupMs);
    long WarmEnd(long limitMb);
}

// What the launcher hands Core in ICoreEntry.Connect.
// Gate: the project's commands.* gate (ProjectConfig.GateJson): the refusal as JSON, or null. Every way into Core (the
// CLI,
//   oml batch, oml mcp, a warm worker, the dashboard) passes Cli.Run, which asks it, so a turned-off command never runs
//   there.
// Isolate: true makes the launcher read no project profile (every setting its default), false gives it back (the
// self-test). LauncherRun: the oml batch steps that live in the launcher (spec, doc, memory, map, explain-warning).
// SelfTestLimitSeconds and RefuseLoadsContaining: the hidden test options --selftest-limit and --test-refuse-load (0
// and null: not given).
public sealed record CoreHost(
    Func<string[], string?> Gate,
    Action<bool> Isolate,
    Func<string[], int> LauncherRun,
    int SelfTestLimitSeconds,
    string? RefuseLoadsContaining);

// Names Core's ICoreEntry implementation, so the launcher finds it with one attribute read and no type name in a
// string.
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class CoreEntryAttribute(Type type) : Attribute
{
    public Type Type { get; } = type;
}
