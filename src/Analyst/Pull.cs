using System.Text.Json.Nodes;
using OmlCli.Project;
namespace OmlCli.Studio;
static partial class StudioBridge
{
    const string Usage = "oml studio pull --app App --out modules";
    static readonly string[] Verbs = ["pull"], CoreVerbs = [];
    internal const string ManifestName = "oml-studio.json";
    // The application of each pulled file, by its path in the folder; oml map build, architecture and check read it
    // (Architecture.ApplicationHint), so a loose .oml gets its application.
    internal const string ApplicationsName = "oml-applications.json";
    internal const string NoApplication = "(no application)";
    // A list asks for every row: no limit is sent, and oml studio answers the whole list. --limit N (1 to MaxLimit, the
    // most oml studio takes as a limit) asks for the first N, and the answer says how many more there are.
    const int MaxLimit = 2000;
    static bool IsExtension(JsonNode? module) =>
        Text(module, "Kind").Equals("Extension", StringComparison.OrdinalIgnoreCase);
    static void RejectLinks(string path)
    {
        for (var file = Path.GetFullPath(path); file != null; file = Path.GetDirectoryName(file))
        {
            if (OperatingSystem.IsMacOS() && file is "/var" or "/tmp" or "/etc") continue;
            if (new FileInfo(file).LinkTarget != null || new DirectoryInfo(file).LinkTarget != null)
                throw new BridgeError("Choose a download folder without links.");
        }
    }
    static void ValidateDownload(string folder, string relative)
    {
        var parts = relative.Split('/', '\\');
        if (parts.Length != 2 || parts.Any(p => p != Safe(p)) ||
            Path.GetExtension(relative).ToLowerInvariant() is not (".oml" or ".xif"))
            throw new BridgeError("Invalid download manifest path.");
        RejectLinks(Path.Combine(folder, relative));
    }

    internal static int Discover(string[] args)
    {
        try
        {
            using var client = Client.Find();
            var status = client.Status();
            // Status() verifies the Ready connection. Some servers omit the display name.
            if (args[1] == "status")
            {
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
                    { ready = true, environment = status.Host, version = status.Version, prefixes = ProjectPrefixes() }));
                return 0;
            }
            client.Refresh = true;
            var prefix = args.Length == 4 ? args[3].Trim() : "";
            var page = Page.Of(client.Call("apps", "listApplications", Args()));
            var apps = NamesOf(page).Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { apps }));
            return 0;
        }
        catch (BridgeError e)
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { ready = false, error = e.Message }));
            return 1;
        }
    }

    internal static int Run(string[] args)
    {
        var (verb, positional, options, flags) = Parse(args);
        string? One(string option) => options.GetValueOrDefault(option);
        var destination = One("--out")!;
        RejectLinks(destination);
        if (positional == null)
        {
            RejectLinks(Path.Combine(destination, ManifestName));
            RejectLinks(Path.Combine(destination, ApplicationsName));
        }
        if (flags.Contains("--all") && !flags.Contains("--no-prefix") && ProjectPrefixes() == null)
            throw new BridgeError("Save a project prefix in the dashboard or select an application with --app.");
        using var client = Client.Find();
        client.Refresh = true;
        client.Status();
        var result = verb switch
        {
                "pull" when positional is not null => PullOne(client, positional, One("--version"), One("--out")!),
                _ => PullMany(
                    client,
                    flags.Contains("--all") ? null
                        : One("--app")!
                            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
                    One("--version") ?? "published",
                    One("--out")!,
                    prefixes: flags.Contains("--all") && !flags.Contains("--no-prefix") ? ProjectPrefixes() : null),

        };
        Console.WriteLine(result.Item1);
        return result.Item2;
    }
    static string[]? ProjectPrefixes() =>
        ProjectConfig.Load(null).Get("project.prefix")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 } p ? p
            : null;

    static bool HasPrefix(string app, string[] prefixes) =>
        prefixes.Any(p => app.StartsWith(p, StringComparison.OrdinalIgnoreCase));
}
