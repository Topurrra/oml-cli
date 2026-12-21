using OmlCli.Project;
using OmlCli.Shared;
namespace OmlCli.Tests.ProjectConfigTests;

// The settings the launcher hands to Core (ProjectSettings): built from a project's file, replaced whole on every run.
// Process-wide state (ProjectSettings.Current, StateScope), so the class is in the ProcessState collection.
[Collection(ProcessStateCollection.Name)]
public sealed class ProjectSettingsTests : IDisposable
{
    readonly ProjectSettings saved = ProjectSettings.Current;

    public void Dispose() => ProjectSettings.Current = saved;

    static ProjectSettings Build(string? json)
    {
        using var project = new ScratchProject(json);
        using var _ = new StateScope();
        var before = Environment.CurrentDirectory;   // the current folder always counts as a concerned project
        try
        {
            Environment.CurrentDirectory = project.Root;
            return ProjectConfig.SettingsOf(ProjectConfig.Load(project.Root), ProjectConfig.ConcernOf([], project.Root), () => null);
        }
        finally { Environment.CurrentDirectory = before; }
    }

    [Fact]
    public void A_folder_with_no_file_gets_the_defaults()
    {
        var s = Build(null);
        Assert.Null(s.Author);
        Assert.Null(s.StudioUrl);
        Assert.Null(s.StudioPort);
        Assert.Null(s.Output);
        Assert.False(s.AutoApproveInstall || s.AutoApprovePublish || s.AutoApproveReferences || s.AutoApproveDeletes || s.AutoApproveData);
        Assert.False(s.StrictExpressions || s.AllowPublic);
        Assert.Empty(s.CommandsOff);
        Assert.Equal(180, s.OpenWaitSeconds);
        Assert.Equal(262144, s.StoreMaxKb);
    }

    [Fact]
    public void PrefetchRequiresPrefixAndRespectsExplicitOptOut()
    {
        Assert.Null(Build(null).PrefetchPrefix);
        Assert.Null(Build("""{"performance":{"prefetch":"project"}}""").PrefetchPrefix);
        Assert.Equal("Orders,Shop", Build("""{"project":{"prefix":"Orders,Shop"}}""").PrefetchPrefix);
        Assert.Null(Build("""{"project":{"prefix":"Orders"},"performance":{"prefetch":"off"}}""").PrefetchPrefix);
    }

    [Fact]
    public void Each_flag_follows_its_setting()
    {
        var s = Build("""
            { "autoApprove": { "install": true, "publish": true, "references": true, "deletes": true, "dataDeletion": true },
              "apply": { "allowPublic": true, "strictExpressions": true, "autoLayout": false },
              "usage": { "log": false }, "batch": { "chainInMemory": false },
              "output": { "format": "human" }, "author": "Ada",
              "commands": { "studio": false } }
            """);
        Assert.True(s.AutoApproveInstall && s.AutoApprovePublish && s.AutoApproveReferences && s.AutoApproveDeletes && s.AutoApproveData);
        Assert.True(s.AllowPublic && s.StrictExpressions && s.FlowLayoutKeep && s.UsageLogOff && s.ChainOff);
        Assert.Equal("human", s.Output);
        Assert.Equal("Ada", s.Author);
        Assert.Equal(["studio"], s.CommandsOff);
    }

    [Fact]
    public void A_command_turned_off_keeps_its_autoApprove_off_and_is_listed()
    {
        var s = Build("""{ "autoApprove": { "install": true, "publish": true }, "commands": { "install": false } }""");
        Assert.False(s.AutoApproveInstall);
        Assert.True(s.AutoApprovePublish);
        Assert.Equal(["install"], s.CommandsOff);
    }

    [Fact]
    public void The_studio_address_gives_its_url_and_port()
    {
        var s = Build("""{ "outsystems": { "mcpServer": "http://127.0.0.1:41900/mcp" } }""");
        Assert.Equal("http://127.0.0.1:41900/mcp", s.StudioUrl);
        Assert.Equal(41900, s.StudioPort);
    }

    [Fact]
    public void A_number_that_is_not_one_is_null_and_the_reader_uses_its_default()
    {
        var s = new ProjectSettings { OpenWaitSeconds = null, StoreMaxKb = null };
        ProjectSettings.Current = s;
        Assert.Equal(180, OmlCli.Shared.Studio.StudioLaunch.OpenWaitSeconds);
        Assert.Equal(256L * 1024 * 1024, OmlCli.Shared.Search.ReadStore.MaxBytes);
        ProjectSettings.Current = s with { OpenWaitSeconds = 0, StoreMaxKb = -5 };
        Assert.Equal(180, OmlCli.Shared.Studio.StudioLaunch.OpenWaitSeconds);
        Assert.Equal(256L * 1024 * 1024, OmlCli.Shared.Search.ReadStore.MaxBytes);
        ProjectSettings.Current = s with { OpenWaitSeconds = 7, StoreMaxKb = 10 };
        Assert.Equal(7, OmlCli.Shared.Studio.StudioLaunch.OpenWaitSeconds);
        Assert.Equal(10L * 1024, OmlCli.Shared.Search.ReadStore.MaxBytes);
    }

    [Fact]
    public void Core_sees_what_the_launcher_set_and_a_second_run_does_not_see_the_first()
    {
        using var first = new ScratchProject("""{ "autoApprove": { "deletes": true }, "apply": { "strictExpressions": true }, "author": "Ada" }""");
        using var second = new ScratchProject("{}");
        using var _ = new StateScope();
        var (oldDir, args) = (Environment.CurrentDirectory, Array.Empty<string>());
        try
        {
            Environment.CurrentDirectory = first.Root;
            ProjectConfig.ApplyEnvironment(args);
            Assert.True(OmlCli.Core.Models.Reflect.StrictExpressions);
            Assert.Equal("Ada", OmlCli.Core.Models.Authorship.Name);

            Environment.CurrentDirectory = second.Root;
            ProjectConfig.ApplyEnvironment(args);
            Assert.False(OmlCli.Core.Models.Reflect.StrictExpressions);
            Assert.False(ProjectSettings.Current.AutoApproveDeletes);
            Assert.Equal(AuthorDetect.Detect(), ProjectSettings.Current.Author);
        }
        finally { Environment.CurrentDirectory = oldDir; }
    }
}
