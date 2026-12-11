using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli;

static partial class Dashboard
{
    // The Check action: `oml check <module.oml>`, the read-only form (it prints findings and writes nothing). Only the
    // module path is taken; any other field is refused, so the page can never reach --out, --json, --init-rules,
    // --rules, another command through it.
    static readonly string[] CheckFields = ["path", "timings"];

    static async Task<Reply> ModuleCheck(JsonObject body)
    {
        if (body.Select(p => p.Key).FirstOrDefault(k => !CheckFields.Contains(k)) is { } extra)
            throw new BadInput(
                $"Check takes only the module path, not '{extra}'. Rules files, reports and team checks stay in the CLI: oml check --help.");
        var module = ModuleFile(body);
        var r = await Oml("check", module);
        return Wrap(
            r,
            new JsonObject
            {
                ["module"] = Path.GetFileNameWithoutExtension(module),
                ["path"] = module,
                ["checkedAt"] = DateTime.Now.ToString("o")
            });
    }

    // doctor sends one MCP initialize to Service Studio. The page gets the last result of this dashboard run, so a page
    // load does not reach Service Studio again; "Check again" asks with fresh=1.
    static Reply? doctorReply;
    static int doctorRuns;

    static async Task<Reply> DoctorCached(bool fresh)
    {
        if (!fresh && doctorReply is { } cached) return cached;
        var run = Interlocked.Increment(ref doctorRuns); // tells a kept result from a new one
        return doctorReply =
            Wrap(
                await Oml("doctor"),
                new JsonObject
                {
                    ["checkedAt"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    ["run"] = run
                });
    }

    static async Task<Reply> Pull(JsonObject body)
    {
        var module = ElementName(Str(body, "module"), "the name of the module open in Service Studio");
        var output = Path.Combine(NewWorkFolder("pulled"), module + ".oml");
        var r = await Oml("pull", module, "--out", output);
        // Exit 1: the copy was saved but has errors the person must compare with Service Studio (see output.attention).
        return Wrap(
            r,
            new JsonObject
            {
                ["path"] =
                    (r.Code == 0 || (r.Code == 1 && (r.Output as JsonObject)?["attention"] is not null))
                    && File.Exists(output) ? output : null
            });
    }

    static async Task<Reply> InspectModule(JsonObject body)
    {
        var args = new List<string> { "inspect", ModuleFile(body), "--own" };
        if (Flag(body, "history")) args.Add("--history");
        return Wrap(await Oml([.. Timed(body, args)]));
    }

    static async Task<Reply> DescribeElement(JsonObject body)
    {
        // A path from find --text or tree (PvCard/PvRoot) is accepted too. --css takes no --in or --history.
        var args = new List<string> { "describe", ModuleFile(body), ElementPath(Str(body, "name")) };
        if (Flag(body, "css")) args.Add("--css");
        else
        {
            foreach (var folder in SearchIn(body)) args.AddRange(["--in", folder]);
            if (Flag(body, "history")) args.Add("--history");
        }
        return Wrap(await Oml([.. Timed(body, args)]));
    }

    // The Dif page's flow fences: one flow as nodes and connectors (oml flow).
    static async Task<Reply> FlowElement(JsonObject body) =>
        Wrap(await Oml("flow", ModuleFile(body), ElementPath(Str(body, "name"))));

    static async Task<Reply> FindElements(JsonObject body)
    {
        var args = new List<string> { "find", ElementName(Str(body, "name"), "a name or a pattern such as Order*") };
        if (Str(body, "path") is not null) args.Add(ModuleFile(body));
        var folders = SearchIn(body);
        foreach (var folder in folders) args.AddRange(["--in", folder]);
        if (args.Count == 2) throw new BadInput("Choose a module, or add a folder with producer modules.");
        return Wrap(await Oml([.. Timed(body, args)]));
    }

    static readonly string[] ShownOutputOptions = ["--out", "architecture.html", "--json", "architecture.json"];

    static async Task<Reply> ArchitectureReport(JsonObject body)
    {
        string? upload = null;
        try
        {
            var inputs = new List<string>();
            if (body["files"] is JsonArray)
            {
                upload = SaveUploads(body, [".oml", ".oap"]).folder;
                inputs.Add(upload);
            }
            else
            {
                foreach (var item in (body["in"] as JsonArray ?? []).Select(
                    i => i is JsonValue v && v.TryGetValue<string>(out var s) ? s : null)
                        .Where(i => !string.IsNullOrWhiteSpace(i)))
                {
                    var path = UserPath(item, "a folder or file");
                    if (!Directory.Exists(path) && !File.Exists(path))
                        throw new BadInput($"Folder or file not found: {path}");
                    inputs.Add(path);
                }
                if (inputs.Count == 0)
                    throw new BadInput("Type a folder with .oap or .oml files, or drop the files here.");
            }
            var folder = NewWorkFolder("architecture");
            var html = Path.Combine(folder, "architecture.html");
            var json = Path.Combine(folder, "architecture.json");
            var args = new List<string> { "architecture" };
            foreach (var input in inputs) args.AddRange(["--in", input]);
            var options = ArchitectureOptions(body);
            args.AddRange(options);
            args.AddRange(["--out", html]);
            // The JSON is always written (it names the applications, for the page's application switches); the page
            // offers its download only when asked.
            var wantJson = body["json"] is JsonValue jv && jv.TryGetValue<bool>(out var j) && j;
            args.AddRange(["--json", json]);
            var r = await Oml([.. Timed(body, args)]);
            var extra = Report(html, wantJson ? json : null);
            extra["applications"] = ArchitectureApps(json);
            if (upload is not null)
                // The folder is named in words, not quoted as if it were a real path.
                r = r with
                {
                    Cli =
                        "oml architecture --in <folder with these files> " + CliText(
                            options.Concat(ShownOutputOptions))[4..],
                    Output = Scrub(r.Output, upload)
                };
            return Wrap(r, extra);
        }
        finally { if (upload is not null) BestEffort.DeleteFolder(upload); }
    }

    // The application names of an architecture JSON file, for the page's switches.
    static JsonArray ArchitectureApps(string json)
    {
        try
        {
            if (File.Exists(json) && JsonNode.Parse(File.ReadAllText(json))?["applications"] is JsonArray apps)
                return new JsonArray(
                    apps.OfType<JsonObject>().Select(a => (JsonNode?)a["name"]?.ToString()).Where(n => n is not null)
                        .ToArray());
        }
        catch (Exception e) when (e is IOException or JsonException) { }   // no switches on the page when the report JSON is missing or damaged
        return [];
    }

    // --app (repeated) and --layers of the architecture page.
    static List<string> ArchitectureOptions(JsonObject body)
    {
        var args = new List<string>();
        foreach (var app in (body["apps"] as JsonArray ?? []).Select(
            v => v is JsonValue a && a.TryGetValue<string>(out var t) ? t.Trim() : "").Where(t => t.Length > 0))
            args.AddRange(["--app", AppName(app, "an application name")]);
        if (Str(body, "layers") is not null)
            args.AddRange(["--layers", ExistingFile(body, "layers", [".json"], "a layers .json file")]);
        return args;
    }

    // A generated HTML report: shown in the sandboxed frame, and downloadable with its JSON from /download/<id>.
    static JsonObject Report(string html, string? json)
    {
        var extra = new JsonObject { ["path"] = File.Exists(html) ? html : null };
        if (File.Exists(html))
        {
            extra["view"] = AddView(File.ReadAllText(html));
            extra["download"] = AddDownload(Path.GetFileName(html), "text/html; charset=utf-8", html);
        }
        if (json is not null && File.Exists(json))
            extra["jsonDownload"] = AddDownload(Path.GetFileName(json), "application/json", json);
        return extra;
    }

    static readonly string[] ModuleTypes = [".oml", ".oap"];
    static readonly TimeSpan FolderTimeLimit = TimeSpan.FromSeconds(10);

    static Reply FolderModules(JsonObject body)
    {
        var folder = UserPath(Str(body, "folder"), "a folder");
        if (!Directory.Exists(folder)) throw new BadInput($"Folder not found: {folder}");
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        // A large tree (a whole drive, a network share) must not hold the page: stop after 10 seconds and say so
        // (stoppedEarly). Every file found is listed.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var found = new List<string>();
        var timedOut = false;
        foreach (var file in Directory.EnumerateFiles(folder, "*", options))
        {
            if (clock.Elapsed > FolderTimeLimit) { timedOut = true; break; }
            if (!ModuleTypes.Contains(Path.GetExtension(file).ToLowerInvariant())) continue;
            found.Add(file);
        }
        var files = new JsonArray();
        foreach (var file in found.Order(StringComparer.OrdinalIgnoreCase))
        {
            var info = new FileInfo(file);
            files.Add(new JsonObject
            {
                ["path"] = file,
                ["name"] = info.Name,
                ["kind"] = info.Extension.TrimStart('.').ToLowerInvariant(),
                ["bytes"] = info.Length,
                ["modified"] = info.LastWriteTimeUtc.ToString("o")
            });
        }
        return new Reply(200, new JsonObject
        {
            ["folder"] = folder,
            ["files"] = files,
            ["stoppedEarly"] = timedOut,
            ["cli"] = $"Get-ChildItem {Quote(folder)} -Recurse -Include *.oml,*.oap"
        });
    }

    static async Task<Reply> ExtractPackage(JsonObject body)
    {
        var package = PackageFile(body);
        var output = Path.Combine(NewWorkFolder("extracted"), Path.GetFileNameWithoutExtension(package));
        return Wrap(await Oml("app", "extract", package, output), new JsonObject { ["folder"] = output });
    }

    // Dropped .oml and .oap files are kept (not temporary): they become modules of the working set.
    static Reply UploadModules(JsonObject body)
    {
        var (temp, names) = SaveUploads(body, ModuleTypes);
        try
        {
            var folder = NewWorkFolder("uploaded");
            var files = new JsonArray();
            foreach (var name in names)
            {
                var path = Path.Combine(folder, name);
                File.Move(Path.Combine(temp, "in", name), path);
                files.Add(
                    new JsonObject
                    {
                        ["name"] = name,
                        ["path"] = path,
                        ["kind"] = Path.GetExtension(name).TrimStart('.').ToLowerInvariant(),
                        ["bytes"] = new FileInfo(path).Length
                    });
            }
            return new Reply(200, new JsonObject { ["folder"] = folder, ["files"] = files });
        }
        finally { BestEffort.DeleteFolder(temp); }
    }
}
