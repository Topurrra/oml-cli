using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Studio;

namespace OmlCli;

// The Environment pages' actions: the last `oml watch` report (a file read, nothing runs), `oml watch` itself, and the
// reads oml studio answers (applications, the change feed, an application's API). Same rules as DashboardApi.cs:
// arguments are built from checked input. watch writes files under <project>/.oml/watch and the module copies it
// downloads there, behind commands.studio like oml studio pull; it changes and publishes nothing in the environment.
static partial class Dashboard
{
    // The latest report of the project (whatever environment it was for), or null with the folder it would be in.
    static Reply WatchLast(string? dir)
    {
        var root = StudioBridge.WatchRoot(ProjectDir(dir));
        var file = Path.Combine(root, StudioBridge.WatchLatest);
        JsonNode? report = null;
        if (File.Exists(file))
        {
            try { report = JsonNode.Parse(File.ReadAllText(file)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            { throw new BadInput($"The last report {file} cannot be read ({e.Message}). Run watch again."); }
        }
        return new Reply(200, new JsonObject { ["report"] = report, ["folder"] = root, ["file"] = file });
    }

    static readonly Regex SinceText = new(@"^\d{4}-\d{2}-\d{2}(T\d{2}:\d{2}(:\d{2})?)?$");

    static string Since(JsonObject body) =>
        Str(body, "since") is { } s && SinceText.IsMatch(s) ? s
            : throw new BadInput("Choose a date, such as 2026-12-01.");

    static async Task<Reply> WatchRun(JsonObject body)
    {
        var args = new List<string> { "watch" };
        if (ProjectDir(Str(body, "dir")) is { } dir) args.AddRange(["--dir", dir]);
        if (Str(body, "app") is { } app) args.AddRange(["--app", AppName(app, "an application")]);
        if (Str(body, "since") is not null) args.AddRange(["--since", Since(body)]);
        return Wrap(await Oml([.. args]));
    }

    static async Task<Reply> StudioChanges(JsonObject body)
    {
        var args = new List<string> { "studio", "changes", "--since", Since(body) };
        if (Str(body, "app") is { } app) args.AddRange(["--app", AppName(app, "an application")]);
        return Wrap(await Oml([.. args]));
    }

    static async Task<Reply> StudioApi(JsonObject body) =>
        Wrap(await Oml("studio", "api", AppName(Str(body, "application"), "an application")));
}
