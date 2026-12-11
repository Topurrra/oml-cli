using OmlCli.Mcp;
using OmlCli.Project;
namespace OmlCli.Tests.ProjectConfigTests;

// A project folder in the temp folder with an optional .oml/oml-config.json, deleted on Dispose. Never the user's own folders.
internal sealed class ScratchProject : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "oml-tests-config-" + Guid.NewGuid().ToString("N")[..12]);

    public ScratchProject(string? configJson = null, string fileName = ProjectConfig.FileName)
    {
        Directory.CreateDirectory(Path.Combine(Root, ".oml"));
        if (configJson is not null) File.WriteAllText(Path.Combine(Root, ".oml", fileName), configJson);
    }

    public string ConfigPath => Path.Combine(Root, ".oml", ProjectConfig.FileName);

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

// Sets a process-wide switch of ProjectConfig for one test and puts it back.
internal sealed class StateScope : IDisposable
{
    readonly bool defaultsOnly = ProjectConfig.DefaultsOnly;
    readonly bool person = ProjectConfig.PersonInSelfTest;
    readonly bool mcp = McpServer.Active;
    readonly string? startedIn = ProjectConfig.StartedIn;

    // asAgent: oml mcp is active, so nobody at a terminal asks for a change (an agent's route).
    public StateScope(bool defaultsOnly = false, bool person = false, bool asAgent = false)
    {
        ProjectConfig.DefaultsOnly = defaultsOnly;
        ProjectConfig.PersonInSelfTest = person;
        McpServer.Active = asAgent;
        ProjectConfig.StartedIn = null;
    }

    public void Dispose()
    {
        ProjectConfig.DefaultsOnly = defaultsOnly;
        ProjectConfig.PersonInSelfTest = person;
        McpServer.Active = mcp;
        ProjectConfig.StartedIn = startedIn;
    }
}
