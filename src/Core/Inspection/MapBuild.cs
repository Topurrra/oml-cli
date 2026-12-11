using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Core.Authoring;
using OmlCli.Core.Checks;
using OmlCli.Core.Commands;
using OmlCli.Shared;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.Logic;
using OutSystems.Model.Logic.Nodes;
using OutSystems.Model.Processes;
using OutSystems.Model.Types;

namespace OmlCli.Core.Inspection;

// `oml map build <project> [--in <folder|file.oap|file.oml>]... [--app <Name>]...`: an application map of every module
// of a project, for agents to query without loading modules (`oml map overview|uses|impact|data|api`, in the launcher).
// The map holds what Service Studio itself sees: references, the public elements, every flow's calls (actions, REST
// methods, entity actions, process launches), the uses of actions outside the flows (screen and block expressions,
// properties), aggregate sources, assignments and argument expressions (the lineage of an API's output into an entity
// attribute and into the next API's input), processes (launch on an entity event, the launch action, the activities),
// timers, REST methods with their sample request and response, structures and entities.
// One file per input file, so a rebuild reads only the inputs whose bytes changed. Read only: no module is saved.
static partial class MapBuild
{
    // 2: a file with a module that could not be read is marked partial and read again.
    // 3: calls also hold actions used as functions in expressions ("function") and $actions of JavaScript nodes
    // ("javascript"); a file read by an older schema is read again, and the map queries call it stale until then.
    // 4: a call to a screen's or block's own action holds that action's path (schema 3 files have none, so a module
    // action and same-named screen actions looked alike).
    // 5: uses of an action outside the flows (otherUses: expressions on screens and blocks, properties that name it)
    // and the actions whose uses could not be read (usesUnread); schema 4 left a function used only on a screen unused.
    // Also the module's own actions (actions), so a copy of a module older than an action is not taken for "nothing
    // uses it".
    internal const string Schema = "5";
    static readonly Regex ProjectName = new("^[a-z0-9][a-z0-9-]{0,39}$", RegexOptions.CultureInvariant);

    internal static string Root => Locations.Maps;

    public static int Run(List<string> args)
    {
        var (project, sources, apps) = ParseBuildArgs(args);
        var folder = Path.Combine(Root, project);
        var projectFile = Path.Combine(folder, "project.json");
        var files = sources.SelectMany(s => Directory.Exists(s)
                ? Directory.EnumerateFiles(s, "*", SearchOption.AllDirectories)
                    .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".oap" or ".oml")
                : [s])
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0) throw new CliError("No .oap or .oml file in the inputs.", 2);

        var store = Path.Combine(folder, "sources");
        Directory.CreateDirectory(store);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var (read, reused, warnings) = (new List<string>(), new List<string>(), new List<string>());
        var failed = new List<(string file, string reason)>();
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var appFilter = string.Join("|", apps.Order(StringComparer.OrdinalIgnoreCase));
        foreach (var file in files)
        {
            var key = Key(file);
            keep.Add(key + ".json");
            var target = Path.Combine(store, key + ".json");
            var hash = Sha(file);
            // The application oml studio pull wrote for a loose .oml (Architecture.ApplicationHint): a file that moved
            // to another application, or got one, is read again.
            var appHint =
                Path.GetExtension(file).Equals(".oml", StringComparison.OrdinalIgnoreCase)
                ? Architecture.ApplicationHint(file) : null;
            if (TryReuse(file, target, hash, appFilter, appHint)) { reused.Add(file); continue; }
            var facts = new JsonArray();
            var result =
                Architecture.Read(
                    [file], apps, null, new Dictionary<string, string>(), visit: (m, app) => facts.Add(Module(m, app)));
            // A file that could not be read is in failed, with its reason: not said a second time as a "Skipped"
            // warning.
            warnings.AddRange(
                result.warnings.Where(w => !result.skipped.Any(x => w == $"Skipped {x.input}: {x.reason}")));
            // A file no module could be read from stays out of the map (and out of keep), so the next build tries it
            // again.
            if (facts.Count == 0 && result.skipped.Count > 0)
            {
                keep.Remove(key + ".json");
                failed.Add((file, result.skipped[0].reason));
                continue;
            }
            // Some modules read, some not: the map keeps what was read, the file is marked partial and read again next
            // time.
            foreach (var (input, reason) in result.skipped) failed.Add(
                (input == file ? file : file + "!" + Path.GetFileName(input), reason));
            var doc = new JsonObject
            {
                ["schema"] = Schema,
                ["file"] = file,
                ["sha256"] = hash,
                ["size"] = new FileInfo(file).Length,
                ["mtime"] = File.GetLastWriteTimeUtc(file).Ticks,
                ["apps"] = appFilter,
                ["appHint"] = appHint,
                ["readAt"] = DateTime.UtcNow.ToString("O"),
                ["modules"] = result.document["modules"]!.DeepClone(),
                ["edges"] = result.document["edges"]!.DeepClone(),
                ["applications"] = result.document["applications"]!.DeepClone(),
                ["facts"] = facts,
                ["partial"] = result.skipped.Count > 0 ? true : null,
            };
            File.WriteAllText(target, doc.ToJsonString());
            read.Add(file);
        }
        if (read.Count + reused.Count == 0)
            throw new CliError(
                "No module could be read: " + string.Join(
                    "; ", failed.Select(f => $"{Path.GetFileName(f.file)}: {f.reason}")),
                1);
        // An input that is gone (or no longer in the inputs) leaves the map.
        var removed =
            Directory.EnumerateFiles(store, "*.json").Where(f => !keep.Contains(Path.GetFileName(f))).ToList();
        foreach (var f in removed) File.Delete(f);
        WriteProjectInfo(projectFile, project, sources, apps, files.Count, failed);
        RememberProject(project, warnings);
        return Cli.Emit(new
        {
            project,
            map = folder,
            files = files.Count,
            read = read.Count,
            reused = reused.Count,
            removed = removed.Count,
            failed = failed.Select(f => new { file = f.file, reason = f.reason }).ToArray(),
            warnings,
            seconds = Math.Round(watch.Elapsed.TotalSeconds, 1),
            next = $"oml map overview --project {project}",
        });
    }

    // args: map build <project> [--in x]... [--app y]...; without --in the inputs and apps of the last build are used.
    static (string project, List<string> sources, List<string> apps) ParseBuildArgs(List<string> args)
    {
        if (args.Count < 3 || args[2].StartsWith("--", StringComparison.Ordinal))
            throw new CliError(
                "Usage: oml map build <project> [--in <folder|file.oap|file.oml>]... [--app <Name>]...", 2);
        var project = args[2].ToLowerInvariant();
        if (!ProjectName.IsMatch(project))
            throw new CliError(
                $"Project name '{args[2]}': use 1-40 lower-case letters, digits and hyphens, such as falcon.", 2);
        var sources = new List<string>();
        var apps = new List<string>();
        for (var i = 3; i < args.Count; i++)
        {
            if (args[i] is not ("--in" or "--app") || i + 1 >= args.Count)
                throw new CliError($"map build accepts --in <folder|file> and --app <Name>; got {args[i]}.", 2);
            (args[i] == "--in" ? sources : apps).Add(args[++i]);
        }
        var projectFile = Path.Combine(Root, project, "project.json");
        var previous = File.Exists(projectFile) ? JsonNode.Parse(File.ReadAllText(projectFile)) as JsonObject : null;
        if (sources.Count == 0)
        {
            sources = (previous?["inputs"] as JsonArray)?.Select(x => x!.GetValue<string>()).ToList() ?? [];
            if (sources.Count == 0)
                throw new CliError(
                    $"The map '{project}' has no inputs yet. Give --in <folder of the project's .oap files>.", 2);
            if (apps.Count == 0)
                apps = (previous?["apps"] as JsonArray)?.Select(x => x!.GetValue<string>()).ToList() ?? [];
        }
        sources = sources.Select(Path.GetFullPath).ToList();
        foreach (var s in sources) if (!Directory.Exists(s) && !File.Exists(s))
            throw new CliError($"Not found: {s}", 2);
        return (project, sources, apps);
    }

    static void WriteProjectInfo(
        string projectFile,
        string project,
        List<string> sources,
        List<string> apps,
        int fileCount,
        List<(string file, string reason)> failed)
    {
        var info = new JsonObject
        {
            ["project"] = project,
            ["inputs"] = new JsonArray(sources.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
            ["apps"] = new JsonArray(apps.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
            ["builtAt"] = DateTime.UtcNow.ToString("O"),
            ["files"] = fileCount,
            // The inputs that could not be read and why (a module OutSystems protects, say): oml studio uses tells "not
            // in the map" from "its file could not be read", which a pull and a rebuild do not fix.
            ["failed"] =
                new JsonArray(
                    failed.Select(
                        f => (JsonNode)new JsonObject
                        {
                            ["file"] = f.file,
                            ["module"] = Path.GetFileNameWithoutExtension(f.file.Split('!')[^1]),
                            ["reason"] = f.reason
                        }).ToArray()),
        };
        File.WriteAllText(projectFile, info.ToJsonString(JsonOutput.EscapedIndented));
    }

    // The current folder remembers its project, so later map commands here need no --project.
    static void RememberProject(string project, List<string> warnings)
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, ".oml"));
            File.WriteAllText(
                Path.Combine(Environment.CurrentDirectory, ".oml", "map.json"),
                new JsonObject { ["project"] = project }.ToJsonString() + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            warnings.Add("Could not write .oml/map.json in this folder: give --project <name> to later map commands.");
        }
    }

    // A stored file read from the same bytes, schema, application filter and hint is reused; its stamps follow the
    // file.
    static bool TryReuse(string file, string target, string hash, string appFilter, string? appHint)
    {
        if (!(File.Exists(target) && JsonNode.Parse(File.ReadAllText(target)) is JsonObject old
            && old["sha256"]?.GetValue<string>() == hash && old["schema"]?.GetValue<string>() == Schema
                && old["apps"]?.GetValue<string>() == appFilter
            && old["appHint"]?.GetValue<string>() == appHint && old["partial"] is null)) return false;
        // Same bytes, new write time (a project folder made again, a copy, an extract): the stored stamps follow the
        // file, or every map command would call the map stale for ever.
        var (size, mtime) = (new FileInfo(file).Length, File.GetLastWriteTimeUtc(file).Ticks);
        if (old["size"]?.GetValue<long>() != size || old["mtime"]?.GetValue<long>() != mtime
            || old["file"]?.GetValue<string>() != file)
        {
            old["size"] = size; old["mtime"] = mtime; old["file"] = file;
            File.WriteAllText(target, old.ToJsonString());
        }
        return true;
    }

    static string Key(string file) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(file.ToLowerInvariant())))
            .ToLowerInvariant()[..16];

    static string Sha(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    static string Name(object? o) => o is null ? "" : Model.NameOf(o) ?? "";

    // A timer's facts; a part the model cannot read is left blank (an action that cannot be read is then no timer use:
    // the referers of the action keep it as a use outside the flows, see ActionUsesOf).
    static JsonObject TimerFact(object t)
    {
        static string? Read(Func<string?> read)
        {
            try { return read(); }
            catch (Exception e) when (CannotRead(e))
            {
                return null;
            }
        }
        var run = TimerAction(t);
        return new JsonObject
        {
            ["name"] = Read(() => Name(t)) ?? "",
            ["action"] = run is null ? "" : Read(() => Name(run)) ?? "",
            ["actionModule"] = run is null ? null : Read(() => Owner(run!)),
            ["schedule"] = Read(() => Reflect.Get(t, "Schedule") as string),
        };
    }

    static object? TimerAction(object timer)
    {
        try { return Reflect.Get(timer, "Action"); }
        catch (Exception e) when (CannotRead(e)) { return null; }
    }

    // The module that owns an element: this module, or the reference it comes from.
    static string Owner(object element)
    {
        for (var o = element as IObjectSignature; o is not null; o = o.Parent)
            if (o is IESpace || o is IReference) return Name(o);
        return "";
    }

}
