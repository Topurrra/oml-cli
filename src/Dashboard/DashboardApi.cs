using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Cli;
using OmlCli.Project;
using OmlCli.Studio;
using Result = OmlCli.Cli.InProcessCommand.Result;

namespace OmlCli;

// The dashboard's API: one handler per action of the page. Each builds the arguments of a normal oml command from
// checked input and runs it through Dashboard.Oml. Read-only by design: no install, publish, references or apply is
// reachable from here. It writes only the picked project's settings, clears oml's own allow-listed logs
// (DashboardSettings.cs), adds or retracts a project memory record on a person's edit (DashboardAgents.cs, behind
// memory.write), builds the application map the Impact page reads, and, for What changed, runs oml watch
// (DashboardWatch.cs: it downloads module copies under .oml/watch, behind commands.studio, and changes nothing in the
// environment). The folder picker only lists (DashboardFiles.cs). To add an endpoint, add a case to Api and a handler
// below.
static partial class Dashboard
{
    internal sealed record Reply(int Status, JsonNode Body);

    sealed class BadInput(string message) : Exception(message);

    static async Task<Reply> Api(HttpListenerRequest request, string route)
    {
        try
        {
            var get = request.HttpMethod == "GET";
            JsonObject Body() => ReadBody(request);
            return (get, route) switch
            {
                (true, "info") => Info(),
                (true, "doctor") => await DoctorCached(request.QueryString["fresh"] == "1"),
                (true, "queue") => QueueState(),
                (true, "studio") => Wrap(await Oml("studio")),
                // What oml saw last of Service Studio's version and the oml studio tools that work with it: oml's own
                // record, Service Studio is not asked.
                (true, "studio/canary") => new Reply(
                    200,
                    new JsonObject
                    {
                        ["code"] = 0,
                        ["output"] = StudioBridge.CanaryRecord(),
                        ["cli"] = "oml studio status"
                    }),
                // "Check now": oml studio status asks oml's part inside Service Studio (no dialog) and writes the
                // record.
                (false, "studio/canary") => Wrap(await Oml("studio", "status")),
                // The person's permit for their agent (oml studio permit): read only here. A permit is made and revoked
                // in the person's own terminal.
                (true, "studio/permit") => new Reply(
                    200,
                    new JsonObject
                    {
                        ["code"] = 0,
                        ["output"] = StudioBridge.PermitRecord(),
                        ["cli"] = "oml studio permit"
                    }),
                (true, "watch") => WatchLast(request.QueryString["dir"]),
                (false, "watch/run") => await WatchRun(Body()),
                (true, "studio/apps") => Wrap(await Oml("studio", "apps")),
                (false, "studio/changes") => await StudioChanges(Body()),
                (false, "studio/api") => await StudioApi(Body()),
                (false, "pull") => await Pull(Body()),
                (false, "inspect") => await InspectModule(Body()),
                (false, "describe") => await DescribeElement(Body()),
                (false, "find") => await FindElements(Body()),
                (false, "architecture") => await ArchitectureReport(Body()),
                (true, "map/list") => Wrap(await Oml("map", "list")),
                (false, "map/impact") => await ImpactReport(Body()),
                (false, "modules/folder") => FolderModules(Body()),
                (false, "modules/app") => Wrap(await Oml("app", "list", PackageFile(Body()))),
                (false, "modules/extract") => await ExtractPackage(Body()),
                (false, "modules/upload") => UploadModules(Body()),
                (false, "extension/inspect") => Wrap(
                    await Oml(
                        "extension", "inspect", ExistingFile(Body(), "path", [".xif"], "an extension .xif file"))),
                (true, "templates") => Wrap(await Oml("templates")),
                (false, "convert/fonts") => await ConvertFonts(Body()),
                (false, "convert/images") => await ConvertImages(Body()),
                (false, "review") => await ReviewModules(Body()),
                (false, "search") => await SearchDocs(Body()),
                (false, "doc/open") => await OpenDoc(Body()),
                (false, "find/text") => await FindText(Body()),
                (false, "tree") => await TreeElement(Body()),
                (false, "flow") => await FlowElement(Body()),
                (false, "validate") => await ValidateModule(Body()),
                (true, "spec/schema") => Wrap(await Oml("spec", "schema")),
                (true, "recipes") => Recipes(),
                (true, "dif") => DifRead(null),
                (false, "dif") => DifRead(
                    Str(Body(), "path") ?? throw new BadInput("Type the path of a Markdown (.md) file.")),
                (true, "doc/rules") => Doc("rules.md"),
                (true, "doc/checklist") => Doc("doc.ui-checklist.md"),
                (true, "doc/best-practices") => Doc("doc.best-practices.md"),
                (true, "log") => UsageLines(AllProjects(request)),
                (true, "log/summary") => Wrap(await Oml("log", "summary")),
                (true, "savings") => Savings(request.QueryString["days"], AllProjects(request)),
                (true, "overview") => Overview(AllProjects(request)),
                // Check a module: oml check <module.oml> and nothing else (read only: no --out, --json, --init-rules or
                // rules file).
                (false, "module/check") => await ModuleCheck(Body()),
                // Formal verification via OMLean (DashboardProve.cs). Read-only on .oml files.
                (true, "prove/scan") => ProveScan(request.QueryString["dir"]),
                (false, "prove/actions") => await ProveActions(Body()),
                (false, "prove") => await ProveAction(Body()),
                (false, "prove/diff") => await ProveDiff(Body()),
                // The folder picker: drives, usual folders and one folder's entries. Read only (DashboardFiles.cs).
                (true, "fs") => FolderList(
                    request.QueryString["path"], request.QueryString["types"], request.QueryString["hidden"] == "1"),
                // The Impact page builds the map of the picked module's folder itself (DashboardAgents.cs).
                (false, "impact/map") => await ImpactMap(Body()),
                (true, "prompts") => Prompts(),
                // Project memory: the records, an edit (a new record that supersedes the old one) and a retraction.
                (true, "memory") => MemoryRecords(
                    request.QueryString["dir"] is { Length: > 0 } memDir ? memDir : null,
                    request.QueryString["all"] == "1"),
                (false, "memory/edit") => await MemoryEdit(Body()),
                (false, "memory/retract") => await MemoryRetract(Body()),
                (true, "config") => await ConfigShow(request.QueryString["dir"]),
                (false, "config/refresh") => RefreshProject(Body()),
                (false, "config/set") => await ConfigSet(Body()),
                (false, "config/init") => await ConfigInit(Body()),
                (true, "config/presets") => await ConfigPresets(request.QueryString["dir"]),
                (false, "config/preset") => await ConfigPreset(Body()),
                (true, "projects") => Projects(),
                (false, "projects/check") => ProjectCheck(Body()),
                (true, "logs") => LogInfo(
                    request.QueryString["log"], request.QueryString["dir"] is { Length: > 0 } logDir ? logDir : null),
                (false, "logs/clear") => LogClear(Body()),
                (true, "code") => CodePrograms(request.QueryString["dir"] is { Length: > 0 } dir ? dir : null),
                (true, "afk") => await Afk("show", request.QueryString["dir"], request.QueryString["date"]),
                (true, "afk/list") => await Afk("list", request.QueryString["dir"], null),
                (false, "shutdown") => Shutdown(),
                _ => new Reply(404, new JsonObject { ["error"] = "No such dashboard action." }),
            };
        }
        catch (BadInput e) { return new Reply(400, new JsonObject { ["error"] = e.Message }); }
    }

    static Reply Wrap(Result r, JsonObject? extra = null)
    {
        var body = new JsonObject
        {
            ["code"] = r.Code,
            ["output"] = r.Output?.DeepClone(),
            ["stderr"] = r.Stderr,
            ["cli"] = r.Cli
        };
        foreach (var (name, value) in extra ?? new JsonObject()) body[name] = value?.DeepClone();
        return new Reply(200, body);
    }

    static JsonObject ReadBody(HttpListenerRequest request)
    {
        if (request.ContentLength64 > MaxBody)
            throw new BadInput("The upload is larger than 200 MB. Send fewer or smaller files.");
        using var limited = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = request.InputStream.Read(buffer)) > 0)
        {
            if (limited.Length + read > MaxBody)
                throw new BadInput("The upload is larger than 200 MB. Send fewer or smaller files.");
            limited.Write(buffer, 0, read);
        }
        if (limited.Length == 0) return new JsonObject();
        try
        {
            return JsonNode.Parse(limited.ToArray()) as JsonObject
                ?? throw new BadInput("The request must be a JSON object.");
        }
        catch (JsonException) { throw new BadInput("The request is not valid JSON."); }
    }

    static string? Str(JsonObject body, string name) =>
        body[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0 ? s.Trim() : null;

    // A path a person typed or pasted. Windows "Copy as path" adds quotes; a leading dash would read as an option.
    static string UserPath(string? text, string what)
    {
        if (text is null) throw new BadInput($"Type the path of {what}.");
        text = text.Trim().Trim('"');
        if (text.StartsWith('-')) throw new BadInput($"A path cannot start with '-': {text}");
        try { return Path.GetFullPath(Environment.ExpandEnvironmentVariables(text)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new BadInput($"This is not a valid path: {text}");
        }
    }

    static string ModuleFile(JsonObject body, string name = "path")
    {
        var path = UserPath(Str(body, name), "an .oml module file");
        if (!path.EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
            throw new BadInput($"The module must be an .oml file: {path}");
        if (!File.Exists(path)) throw new BadInput($"File not found: {path}");
        return path;
    }

    static string ExistingFile(JsonObject body, string name, string[] types, string what)
    {
        var path = UserPath(Str(body, name), what);
        if (!types.Contains(Path.GetExtension(path).ToLowerInvariant())) throw new BadInput($"Use {what}: {path}");
        if (!File.Exists(path)) throw new BadInput($"File not found: {path}");
        return path;
    }

    static string PackageFile(JsonObject body) =>
        ExistingFile(body, "path", [".oap", ".osp"], "an application package (.oap or .osp)");

    // An application name as Service Studio shows it: any text a person sees there, but never an option.
    static string AppName(string? text, string what)
    {
        if (text is null) throw new BadInput($"Choose {what}.");
        if (text.Length > 200 || text.StartsWith('-') || text.Any(char.IsControl))
            throw new BadInput($"Not {what}: {text}");
        return text;
    }

    // Producer folders or files for --in.
    static List<string> SearchIn(JsonObject body)
    {
        var result = new List<string>();
        foreach (var item in body["in"] as JsonArray ?? [])
        {
            if (item is not JsonValue v || !v.TryGetValue<string>(out var text) || text.Trim().Length == 0) continue;
            var path = UserPath(text, "a folder or .oml file");
            if (!Directory.Exists(path) && !File.Exists(path)) throw new BadInput($"Folder or file not found: {path}");
            result.Add(path);
        }
        return result;
    }

    static readonly Regex NamePattern = new(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_*][A-Za-z0-9_*]*)?$|^[A-Za-z0-9_*]+$");

    static string ElementName(string? text, string what = "an element name")
    {
        if (text is null) throw new BadInput($"Type {what}.");
        if (text.Length > 200 || !NamePattern.IsMatch(text))
            throw new BadInput(
                $"'{text}' is not a valid OutSystems name. Use letters, digits and _, or * as a wildcard.");
        return text;
    }

    static Reply Info()
    {
        return new Reply(200, new JsonObject
        {
            ["version"] = typeof(Dashboard).Assembly.GetName().Version?.ToString(3),
            ["workFolder"] = WorkRoot,
            ["serviceStudio"] = Locations.ServiceStudio,
            ["log"] = new JsonObject
            {
                ["enabled"] = UsageLog.Enabled,
                ["file"] = UsageLog.FilePath ?? UsageLog.DefaultPath
            },
            ["browser"] = Locations.BrowserPath() is not null,
            // The folder the dashboard started in and its project: the default of every page that asks for a project.
            ["folder"] = Environment.CurrentDirectory,
            ["project"] = CodeMode.ProjectRoot(Environment.CurrentDirectory),
        });
    }

    // Home and Agent activity count the commands of this project unless the page asks for all projects (?scope=all).
    static bool AllProjects(HttpListenerRequest request) => request.QueryString["scope"] == "all";

    // The usage log keeps module file NAMES only (never folders), so "this project" means the commands that named one
    // of the .oml files under the project folder. A bounded walk: at most 20,000 files or 2 seconds, then it stops and
    // says so.
    static (HashSet<string> names, bool stoppedEarly, string root) ProjectModules()
    {
        var root = CodeMode.ProjectRoot(Environment.CurrentDirectory);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var seen = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(
                root,
                "*.oml",
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                }))
            {
                names.Add(Path.GetFileName(file));
                if (++seen >= 20000 || watch.Elapsed > TimeSpan.FromSeconds(2)) return (names, true, root);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // a folder that cannot be read stops the walk
        return (names, false, root);
    }

    static JsonObject Scope(bool all, (HashSet<string> names, bool stoppedEarly, string root) p) => new()
    {
        ["scope"] = all ? "all" : "project",
        ["project"] = p.root,
        ["modules"] = p.names.Count,
        ["stoppedEarly"] = p.stoppedEarly,
    };
}
