using System.Reflection;
using System.Runtime.CompilerServices;
using OmlCli.Core.Commands;
using OmlCli.Core.Models;
using OmlCli.Core.Specs;
using OmlCli.Project;
using OmlCli.Shared;
using OutSystems.Model;
using OutSystems.Model.Enumerations;

namespace OmlCli.Tests.WithStudio;

// Inside the namespace, so it wins over the launcher's namespace OmlCli.Cli.
using Cli = OmlCli.Core.Commands.Cli;

// The tests that run oml's engine on Service Studio's model (they were the product's self-test). They share the model, the
// working folder and process-wide statics, so they run one after the other and beside no other test.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class StudioCollection : ICollectionFixture<StudioFixture>
{
    public const string Name = "Service Studio";
}

// Once per run: finds Service Studio, connects Core as oml.exe's launcher does (Program.LoadCore), starts the model and saves
// the blank module every test starts from. Without Service Studio every test skips with SkipReason. The self-test record is
// that of a scratch LOCALAPPDATA, never the person's: it is written with this build, so a model command a test runs does not
// start the compatibility probe by itself (ProbeTests runs it on purpose).
public sealed class StudioFixture : IDisposable
{
    public string? SkipReason { get; }
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "oml-studio-tests-" + Guid.NewGuid().ToString("N")[..8]);
    public string Blank => Path.Combine(Root, "blank.oml");

    readonly string? savedLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    readonly Lazy<(string? path, string? problem)> built;

    public StudioFixture()
    {
        Directory.CreateDirectory(Root);
        built = new(Build);
        var ss = Locations.ServiceStudio;
        if (!File.Exists(Path.Combine(ss, "OutSystems.Model.V1.dll"))) { SkipReason = $"Service Studio 11 not installed: {Locations.ServiceStudioLooked}"; return; }
        if (Program.CoreProblem(ss) is { } problem) { SkipReason = $"Service Studio 11 not installed: {ss} ({problem})"; return; }
        Environment.SetEnvironmentVariable("LOCALAPPDATA", Path.Combine(Root, "localappdata"));
        try { Start(ss); }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or BadImageFormatException or TypeLoadException or MissingMemberException or TargetInvocationException)
        {
            SkipReason = $"Service Studio 11 not installed: {ss} (its model assemblies did not load: {(e.InnerException ?? e).Message})";
        }
    }

    // Apart from the constructor, so that a missing model assembly is thrown inside its try and not when the constructor is compiled.
    [MethodImpl(MethodImplOptions.NoInlining)]
    void Start(string ss)
    {
        new CoreEntry().Connect(new CoreHost(
            Gate: ProjectConfig.GateJson,
            Isolate: on => ProjectConfig.DefaultsOnly = on,
            LauncherRun: step => throw new InvalidOperationException($"oml batch step {step[0]} lives in the launcher; the Service Studio tests do not run it."),
            SelfTestLimitSeconds: 0,
            RefuseLoadsContaining: null));
        Model.ServiceStudioDir = ss;
        Directory.CreateDirectory(Path.GetDirectoryName(Locations.SelfTestRecord)!);
        File.WriteAllLines(Locations.SelfTestRecord, [Model.InstalledBuild()]);
        var services = Model.Services();
        using var module = services.CreateESpace(SegmentationKind.CrossDevice, "OmlSelfTest", "", false, services.NewKey());
        Model.Save(module, Blank);
    }

    // The module the compatibility probe builds (SelfTest.Spec on the blank module), built once on first use and copied into
    // each test's folder, because some tests change the file they are given.
    public string BuiltIn(string folder)
    {
        var (path, problem) = built.Value;
        Assert.True(path is not null, "apply of the self-test spec: " + problem);
        var copy = Path.Combine(folder, "built.oml");
        File.Copy(path!, copy, overwrite: true);
        return copy;
    }

    (string?, string?) Build()
    {
        var spec = Path.Combine(Root, "spec.json");
        File.WriteAllText(spec, SelfTest.Spec);
        var path = Path.Combine(Root, "built.oml");
        var (code, report) = Apply.Execute(Blank, spec, path);
        return code == 0 ? (path, null) : (null, System.Text.Json.JsonSerializer.Serialize(report));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LOCALAPPDATA", savedLocalAppData);
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

// One test of the collection: Start skips it without Service Studio, and gives it its own folder as the working folder, with
// oml's defaults (no project profile, none of the launcher's mirrors), as the product's self-test ran. Dispose gives all back.
// A test method itself names no Service Studio type (it calls a method that does): the runtime resolves the types a method
// names when it compiles it, before Start can skip, so without Service Studio such a test would fail instead of skipping.
public abstract class StudioTest(StudioFixture studio) : IDisposable
{
    protected StudioFixture Studio { get; } = studio;
    string? dir;
    string? folder;
    Dictionary<string, string?>? mirrors;

    protected (string blank, string dir, List<string> failures) Start()
    {
        Assert.SkipUnless(Studio.SkipReason is null, Studio.SkipReason ?? "");
        dir = Path.Combine(Studio.Root, GetType().Name + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        folder = Environment.CurrentDirectory;
        Isolate(true);
        Directory.SetCurrentDirectory(dir);
        return (Studio.Blank, dir, []);
    }

    // The module built from SelfTest.Spec, as a file of this test's own.
    protected string BuiltModule() => Studio.BuiltIn(dir ?? throw new InvalidOperationException("Call Start first."));

    // True when the report, as JSON, contains this text (as JSON escapes it).
    protected static bool Says(object report, string text) =>
        System.Text.Json.JsonSerializer.Serialize(report).Contains(System.Text.Json.JsonSerializer.Serialize(text)[1..^1]);

    protected static IEnumerable<IObjectSignature> Descendants(IObjectSignature root)
    {
        foreach (var child in root.Children)
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    // Every broken expectation of the test, each on its own line, as the self-test reported them.
    protected static void Done(List<string> failures) =>
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures.Select(f => "FAIL " + f)));

    void Isolate(bool on)
    {
        if (on)
        {
            mirrors ??= SelfTest.IsolatedMirrors.ToDictionary(v => v, InternalEnv.Get);
            foreach (var v in mirrors.Keys) InternalEnv.Set(v, null);
        }
        else if (mirrors is not null)
            foreach (var (v, value) in mirrors) InternalEnv.Set(v, value);
        Cli.Isolate?.Invoke(on);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        if (dir is null) return;
        try { Directory.SetCurrentDirectory(folder!); } catch (IOException) { Directory.SetCurrentDirectory(Path.GetTempPath()); }
        Isolate(false);
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
