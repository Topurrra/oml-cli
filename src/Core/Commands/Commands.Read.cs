using OmlCli.Core.Authoring;
using OmlCli.Core.Checks;
using OmlCli.Core.Inspection;
using OmlCli.Core.Packaging;
using OmlCli.Core.Reviews;
using OmlCli.Core.Specs;
using OmlCli.Shared;
using OmlCli.Shared.Search;
namespace OmlCli.Core.Commands;

// Commands that read a module (or the installed Service Studio) and change nothing.
public static partial class Cli
{
    static int? CmdVersion(List<string> args)
    {
        // oml version takes no option: one given is refused, never ignored.
        if (args.FirstOrDefault(
            a =>
                a.StartsWith('-')
                && a is not ("--pretty" or "--json" or "--human" or "--ask" or "--debug" or "--no-profile"
                or "--timings")) is { } option)
            throw new CliError(CliUsage.UnknownOption("version", option), 2);
        var build = Model.InstalledBuild();
        return Emit(new
        {
            oml = typeof(Cli).Assembly.GetName().Version?.ToString(3),
            serviceStudio = build,
            selfTestPassed = SelfTest.Passed(build),
            runtime = Environment.Version.ToString()
        });
    }

    static int? CmdSelfTest(List<string> args)
    {
        var (code, report) = SelfTest.Run();
        Emit(report);
        return code;
    }

    static int? CmdApi(List<string> args)
    {
        if (args.Count >= 2) return Emit(Api.Types(args.Skip(1)));
        Console.Out.Write(Api.Usage);
        return 0;
    }

    static int? CmdWidgets(List<string> args) => Emit(Api.Widgets());

    static int? CmdFind(List<string> args)
    {
        if (args.Count < 2) return null;
        if (args.Contains("--text")) return FindText(args);
        if (args[1].StartsWith("--", StringComparison.Ordinal)) return null;   // the name comes first
        // A module where the name goes: never searched as a name (it would find nothing and look like an empty module).
        if (args[1].EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Count >= 3 && !args[2].StartsWith("--", StringComparison.Ordinal)
                && !args[2].EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
                throw new CliError(
                    $"The name comes first: oml find {Quote(args[2])} {Quote(args[1])}{string.Concat(args.Skip(3).Select(a => " " + Quote(a)))}",
                    2);
            throw new CliError(
                $"find takes the element name first, then the module: oml find <Name> {Quote(args[1])}. Every element of the module: oml inspect {Quote(args[1])}; words in it: oml find {Quote(args[1])} --text \"<words>\".",
                2);
        }
        var searchIn = new List<string>();
        var given = new List<string>();
        for (var i = 2; i < args.Count; i++)
            if (args[i] == "--in" && i + 1 < args.Count) searchIn.Add(args[++i]);
            else if (args[i] == "--module" && i + 1 < args.Count) given.Add(args[++i]);   // the module, as --module names it elsewhere
            else if (args[i].StartsWith("--", StringComparison.Ordinal))
                throw new CliError(
                    CliUsage.UnknownOption(
                        args.ToArray(), args[i], form: l => !l.Contains("--text", StringComparison.Ordinal)),
                    2);
            else given.Add(args[i]);
        // One module: its own and its referenced elements. Several: the own elements of each, as with --in.
        string? module = given.Count == 1 ? given[0] : null;
        if (given.Count > 1) searchIn.InsertRange(0, given);
        // No module and no --in: every module of the project (the profile's modules folder), else this folder's .oml
        // files.
        (string from, List<string> files)? project = null;
        if (module is null && searchIn.Count == 0)
        {
            project = ProjectModules();
            searchIn.AddRange(project.Value.files);
        }
        var result = (System.Text.Json.Nodes.JsonObject)Finder.Find(args[1], module, searchIn);
        if (project is { } p)
            result["searched"] = new System.Text.Json.Nodes.JsonObject
            {
                ["from"] = p.from,
                ["modules"] =
                    new System.Text.Json.Nodes.JsonArray(
                        p.files.Select(f => (System.Text.Json.Nodes.JsonNode?)Path.GetFileName(f)).ToArray()),
            };
        // The project of the modules searched (a module of project B searched from project A belongs to B's map), else
        // the one of the current folder; the folder of the modules for a map build when there is no project.
        var places =
            given.Concat(searchIn).Select(Path.GetFullPath)
                .Select(f => Directory.Exists(f) ? f : Path.GetDirectoryName(f)).OfType<string>().ToList();
        var root =
            places.Select(ProjectRoot).FirstOrDefault(r => r is not null) ?? ProjectRoot(Environment.CurrentDirectory);
        Finder.AddCallers(result, args[1], root, places.FirstOrDefault());
        return Emit(result);
    }

    static string Quote(string s) => s.Contains(' ') ? "\"" + s + "\"" : s;

    // flow, tree and describe with the element first and the module second: the order to use.
    static void ModuleFirst(List<string> args)
    {
        if (args.Count >= 3 && !File.Exists(args[1]) && args[2].EndsWith(".oml", StringComparison.OrdinalIgnoreCase)
            && File.Exists(args[2]))
            throw new CliError(
                $"The module comes first: oml {args[0]} {Quote(args[2])} {Quote(args[1])}{string.Concat(args.Skip(3).Select(a => " " + Quote(a)))}",
                2);
    }

    // The nearest folder from here upwards with an oml project profile (.oml/oml-config.json, or the older
    // .oml/config.json, as ProjectConfig.RootOf reads it), or null.
    internal static string? ProjectRoot(string start)
    {
        try
        {
            for (var dir = new DirectoryInfo(Path.GetFullPath(start)); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, ".oml", "oml-config.json"))
                    || File.Exists(Path.Combine(dir.FullName, ".oml", "config.json"))) return dir.FullName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException
            or System.Security.SecurityException) { } // invalid or unreadable start path: treat as outside a project
        return null;
    }

    // The modules a command reads when none is given: the project's modules folder (oml create makes it), else the
    // .oml files of the current folder. Refused when there are none, with the call to make instead.
    internal static (string from, List<string> files) ProjectModules()
    {
        var here = Environment.CurrentDirectory;
        if (ProjectRoot(here) is { } root && Path.Combine(root, "modules") is var folder && Directory.Exists(folder)
            && Directory.EnumerateFiles(folder, "*.oml", SearchOption.AllDirectories)
                .Order(StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } project)
            return ($"the project's modules folder {folder}", project);
        var local = Directory.EnumerateFiles(here, "*.oml").Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (local.Count > 0) return ($"the current folder {here}", local);
        throw new CliError(
            $"No module given, and no .oml file to search: {(ProjectRoot(here) is { } r ? $"the project {r} has none in modules/" : "this folder is in no oml project")} and {here} has none. "
            + "Name the module or a folder: oml find <Name> <module.oml>, or oml find <Name> --in <folder>.", 2);
    }

    // find <module.oml>... [--in <folder|file.oml>]... --text "<words>" [--top N]: rank the modules' own elements by
    // name, description and the text inside them. One module keeps its answer shape; several are ranked together, each
    // hit naming its module and file.
    static int? FindText(List<string> args)
    {
        const string usage = "Usage: oml find <module.oml>... [--in <folder|file.oml>]... --text \"<words>\" [--top N]";
        string? query = null;
        var modules = new List<string>();
        var top = 5;
        var folders = false;
        for (var i = 1; i < args.Count; i++)
        {
            if (args[i] == "--text" && i + 1 < args.Count) query = args[++i];
            else if (args[i] == "--top" && i + 1 < args.Count
                && int.TryParse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture, out top)
                && top is >= 1 and <= 50) i++;
            else if (args[i] == "--in" && i + 1 < args.Count)
            {
                var place = args[++i];
                if (Directory.Exists(place))
                {
                    folders = true;
                    modules.AddRange(
                        Directory.EnumerateFiles(place, "*.oml").OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
                }
                else if (File.Exists(place)) modules.Add(place);
                else throw new CliError($"--in: no folder or file {place}.", 2);
            }
            else if (args[i] == "--module" && i + 1 < args.Count) modules.Add(args[++i]);
            else if (!args[i].StartsWith("--", StringComparison.Ordinal)) modules.Add(args[i]);
            else
                throw new CliError(
                    $"find --text takes modules, --in <folder|file.oml>, --text and --top 1-50. {usage}", 2);
        }
        if (string.IsNullOrWhiteSpace(query)) throw new CliError(usage, 2);
        modules = modules.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (modules.Count == 0 && folders) throw new CliError("No .oml file in the --in folder. " + usage, 2);
        // No module and no --in: every module of the project (the profile's modules folder), else this folder's .oml
        // files.
        string? from = null;
        if (modules.Count == 0)
        {
            var project = ProjectModules();
            (from, modules, folders) = (project.from, project.files, true);
        }
        // The read store: a module with a fresh store gives its stored documents and paths; one read live gets its
        // store written while it is open (ReadStore). --timings reads live.
        var useStore = !Timings.Enabled;
        ReadStore.FindData? Stored(string f) =>
            useStore ? ReadStore.Open(f, Model.ServiceStudioDir, ReadStore.FindPart)?.Find() : null;
        if (modules.Count == 1 && !folders)
        {
            if (Stored(modules[0]) is { } data)
                return Emit(
                    ModuleSearchRank.One(
                        data.Documents(""),
                        d => data.PathOf(d.Id),
                        query.Trim(),
                        top,
                        System.Diagnostics.Stopwatch.StartNew()));
            using var open = Open(modules[0]);
            var code = Emit(Timings.Measure("search", () => ModuleSearch.Find(open.Module, query.Trim(), top)));
            if (useStore) ReadStoreBuild.RefreshFind(open.Module, modules[0]);
            return code;
        }
        var found =
            Timings.Measure(
                "search",
                () => ModuleSearch.FindMany(modules, f => { var o = Open(f); return (o.Module, o); }, query.Trim(), top,
            stored: Stored, loaded: useStore ? (f, m) => ReadStoreBuild.RefreshFind(m, f) : null));
        if (from is null) return Emit(found);
        var shown = System.Text.Json.JsonSerializer.SerializeToNode(found)!.AsObject();
        shown["searched"] = new System.Text.Json.Nodes.JsonObject
        {
            ["from"] = from,
            ["modules"] =
                new System.Text.Json.Nodes.JsonArray(
                    modules.Select(f => (System.Text.Json.Nodes.JsonNode?)Path.GetFileName(f)).ToArray()),
        };
        return Emit(shown);
    }

    static int? CmdInspect(List<string> args)
    {
        if (args.Count < 2) return null;
        string? only = null, since = null, folder = null;
        bool own = false, history = false, recursive = false;
        var first = args[1] == "--in" ? 3 : 2;
        if (args[1] == "--in" && args.Count < 3) return null;
        if (args[1] == "--in") folder = args[2];
        for (var i = first; i < args.Count; i++)
        {
            if (args[i] == "--recursive" && folder is not null) { recursive = true; continue; }
            if (args[i] == "--own") { own = true; continue; }
            if (args[i] == "--history") { history = true; continue; }
            if (args[i] == "--only" && i + 1 < args.Count) { only = args[++i]; continue; }
            if (args[i] == "--changed-since" && i + 1 < args.Count) { since = args[++i]; continue; }
            // Section names without --only (or a second one after a space): --only with the sections joined by commas.
            if (!args[i].StartsWith('-')
                && args[i].Split(
                    ',',
                    StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } words
                && words.All(w => Inspect.SectionNames.Contains(w, StringComparer.OrdinalIgnoreCase)))
            {
                var sections =
                    string.Join(
                        ",",
                        (only is null ? []
                            : only.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                                .Concat(words));
                var call = string.Join(" ", args.Take(first).Select(Quote));
                throw new CliError($"Sections go after --only, joined by commas: oml {call} --only {sections}.", 2);
            }
            // An element name: inspect reads the whole module; describe, flow and tree read one element.
            if (!args[i].StartsWith('-') && folder is null
                && !args[i].EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
                throw new CliError(
                    $"inspect reads a whole module and takes no element name ({args[i]}). One element: oml describe {Quote(args[1])} {Quote(args[i])}; its flow: oml flow {Quote(args[1])} {Quote(args[i])}; where it is used: "
                    + Finder.CallersRoute(
                        [args[i]],
                        ProjectRoot(Path.GetDirectoryName(Path.GetFullPath(args[1])) ?? ".")
                            ?? ProjectRoot(Environment.CurrentDirectory),
                        Path.GetDirectoryName(Path.GetFullPath(args[1]))) + ".", 2);
            throw new CliError(
                "inspect accepts --own, --only <sections>, --history, --changed-since <yyyy-mm-dd>, and with --in <folder>: --recursive.",
                2);
        }
        if (folder is not null) return InspectFolder(folder, recursive, own, only, history, since);
        using var open = Open(args[1]); var module = open.Module;
        return Emit(Timings.Measure("inspect", () => Inspect.Filter(module, own, only, history, since, args[1])));
    }

    // inspect --in <folder>: every .oml in one process, so Service Studio's model loads once. A module that fails gives
    // an error entry.
    static int? InspectFolder(string folder, bool recursive, bool own, string? only, bool history, string? since)
    {
        if (!Directory.Exists(folder)) throw new CliError($"Folder not found: {folder}", 2);
        var files =
            Directory.EnumerateFiles(
                folder, "*.oml", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        var modules = new System.Text.Json.Nodes.JsonArray();
        var failed = false;
        // Inside `oml batch` or the dashboard the sharing is already on and belongs to the caller: leave it on.
        var nested = Model.ShareModules;
        Model.ShareModules = true;
        try
        {
            foreach (var file in files)
            {
                Model.TrimShared();
                var name = Path.GetRelativePath(folder, file);
                var loaded = false;
                try
                {
                    using var open = Open(file);
                    loaded = true;
                    var result =
                        System.Text.Json.JsonSerializer.SerializeToNode(
                            Inspect.Filter(open.Module, own, only, history, since, file))!.AsObject();
                    var entry = new System.Text.Json.Nodes.JsonObject { ["file"] = name };
                    foreach (var (k, v) in result.ToArray()) { result.Remove(k); entry[k] = v; }
                    modules.Add(entry);
                }
                // After the load, a CliError is a bad option (--only, --changed-since): the same for every file, so it
                // stops the command.
                catch (CliError) when (loaded) { throw; }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    failed = true;
                    modules.Add(new System.Text.Json.Nodes.JsonObject { ["file"] = name, ["error"] = e.Message });
                }
            }
        }
        finally { if (!nested) Model.EndSharing(); }
        // Packages are not read here (each holds several modules): name them and how to get their modules.
        var packages =
            Directory.EnumerateFiles(
                folder, "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
            .Where(Model.IsPackage).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (packages.Count > 0 && files.Count == 0)
            throw new CliError(
                $"{folder} has no .oml modules, only {packages.Count} package(s): {string.Join(", ", packages.Select(p => Path.GetRelativePath(folder, p)))}. {Model.PackageNext(packages[0])}",
                2);
        if (packages.Count > 0)
            Emit(
                new { modules, packages = packages.Select(p => Path.GetRelativePath(folder, p))
                    .ToList(), next = "The packages were not read. " + Model.PackageNext(packages[0]) });
        else Emit(new { modules });
        return failed ? 1 : 0;
    }

    static int? CmdDescribe(List<string> args)
    {
        if (args.Count < 3) return null;
        ModuleFirst(args);
        // Depth 1 by default: the bodies of the actions it calls are printed too, as Service Studio shows them one
        // click away.
        var depth = 1;
        var depthGiven = false;
        var history = false;
        var css = false;
        var all = false;
        var sql = false;
        var js = false;
        string? outFile = null;
        var searchIn = new List<string>();
        var names = new List<string>();
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i] == "--js") { js = true; continue; }
            if (args[i] == "--depth" && i + 1 < args.Count
                && int.TryParse(args[++i], System.Globalization.CultureInfo.InvariantCulture, out depth) && depth >= 0)
                {
                    depthGiven = true;
                    continue;
                }
            if (args[i] == "--in" && i + 1 < args.Count) { searchIn.Add(args[++i]); continue; }
            if (args[i] == "--history") { history = true; continue; }
            if (args[i] == "--css") { css = true; continue; }
            if (args[i] == "--all") { all = true; continue; }
            if (args[i] == "--sql") { sql = true; continue; }
            if (args[i] == "--out" && i + 1 < args.Count) { outFile = args[++i]; continue; }
            if (args[i].StartsWith("--", StringComparison.Ordinal))
                throw new CliError(
                    "describe requires --depth N (non-negative), --in <folder|file.oml>, --history, --css, --js or --sql [--out <file>].",
                    2);
            names.Add(args[i]);
        }
        // `describe <module> --css --all`: every style sheet (themes, screens, blocks).
        if (all)
        {
            if (!css || names.Count > 0 || depthGiven || searchIn.Count > 0 || history)
                throw new CliError(
                    "--all goes with --css only, without element names: describe <module.oml> --css --all.", 2);
            using var whole = Open(args[1]);
            return Emit(Describe.AllStyleSheets(whole.Module));
        }
        if (names.Count == 0) throw new CliError("describe needs at least one element name.", 2);
        if (outFile is not null && !sql && !css && !js)
            throw new CliError(
                "--out goes with --sql, --css or --js: describe <module.oml> <Action> --sql --out <file.sql>, <Screen> --css --out <file.css>, or <Script> --js --out <file.js>.",
                2);
        if (outFile is not null && (css || js) && names.Count != 1)
            throw new CliError(
                $"describe --{(css ? "css" : "js")} --out takes one element: its {(css ? "style sheet goes to the file as plain CSS" : "JavaScript goes to the file as plain text")}.",
                2);
        if (js && (css || sql || depthGiven || history || searchIn.Count > 0))
            throw new CliError(
                "describe --js prints only JavaScript: it takes no --depth, --in, --history, --css or --sql.", 2);
        if (sql)
        {
            if (css || depthGiven || history || searchIn.Count > 0)
                throw new CliError(
                    "describe --sql prints only SQL statements: it takes no --depth, --in, --history or --css.", 2);
            using var sqlOpen = Open(args[1]);
            return DescribeSql(sqlOpen.Module, names, outFile);
        }
        if (css && (depthGiven || searchIn.Count > 0 || history))
            throw new CliError("describe --css prints only style sheets: it takes no --depth, --in or --history.", 2);
        // The plain form (depth 1, nothing else) is what the read store holds: served from it when it is fresh, and the
        // store written after a live read when it is not (ReadStore).
        var storable =
            !js && !css && !history && searchIn.Count == 0 && depth == 1 && outFile is null && !Timings.Enabled;
        if (storable && ReadStore.DescribeAnswer(args.ToArray(), Model.ServiceStudioDir) is { } stored)
            return Emit(stored);
        using var open = Open(args[1]); var module = open.Module;
        if (js) return DescribeJs(module, names, outFile);
        if (css) return DescribeCss(module, names, outFile);
        // One name keeps the single-object shape and fails as before; several give an array, a bad name an error entry.
        if (names.Count == 1)
        {
            var answer =
                Timings.Measure("describe", () => Describe.Run(module, names[0], depth, searchIn, history: history));
            var code = Emit(answer);
            if (storable) ReadStoreBuild.Learn(module, args[1], names, [answer]);
            return code;
        }
        var results =
            Timings.Measure(
                "describe", () => Describe.Many(module, names, depth, searchIn, collectErrors: true, history: history));
        Emit(results);
        if (storable) ReadStoreBuild.Learn(module, args[1], names, results);
        return results.Any(r => r is Describe.DescribeError) ? 1 : 0;
    }

    static int DescribeJs(OutSystems.Model.IESpace module, List<string> names, string? outFile)
    {
        var bodies = names.Select(n => Describe.JavaScript(module, n)).ToList();
        if (outFile is not null)
        {
            File.WriteAllText(outFile, bodies[0].javaScript, new System.Text.UTF8Encoding(false));
            return Emit(
                new { bodies[0].element, bodies[0].kind, @out = Path.GetFullPath(outFile), chars = bodies[
                    0].javaScript.Length });
        }
        return Emit(bodies.Count == 1 ? bodies[0] : bodies);
    }

    static int DescribeCss(OutSystems.Model.IESpace module, List<string> names, string? outFile)
    {
        var sheets = names.Select(n => Describe.StyleSheet(module, n)).ToList();
        // --out: the plain CSS in a file to edit and give back as {"file": ...}; the answer names it without the sheet.
        if (outFile is not null)
        {
            var one = sheets[0];
            File.WriteAllText(outFile, one.styleSheet, new System.Text.UTF8Encoding(false));
            return Emit(new { one.element, one.kind, @out = Path.GetFullPath(outFile), chars = one.styleSheet.Length });
        }
        return Emit(sheets.Count == 1 ? sheets[0] : sheets);
    }

    // describe --sql: the whole SQL statements of the named SQL nodes, or of every SQL node inside the named actions,
    // screens or blocks, as plain text (a statement of any length, which a JSON line would hide behind escapes). With
    // --out the text goes to a UTF-8 file, read in parts by the agent's file tool, and the output says where. Several
    // statements are each headed by "-- <path>".
    static int DescribeSql(OutSystems.Model.IESpace module, List<string> names, string? outFile)
    {
        var parts = new List<(string path, string text)>();
        foreach (var n in names)
        {
            var element = ElementPaths.Resolve(module, n);
            List<OutSystems.Model.IObjectSignature> nodes =
                element is OutSystems.Model.Logic.Nodes.ISQLNode ? [element]
                : ModuleReferences.Descendants(element).OfType<OutSystems.Model.Logic.Nodes.ISQLNode>()
                    .Cast<OutSystems.Model.IObjectSignature>().ToList();
            foreach (var node in nodes)
                parts.Add(
                    (
                        ElementPaths.PathTo((OutSystems.Model.IObjectSignature)module, node) ?? Model.NameOf(node) ?? n,
                        Describe.Expr(node, "Statement").Replace("\r\n", "\n")));
        }
        if (parts.Count == 0)
            throw new CliError(
                $"no SQL node in {string.Join(", ", names)}: name an action, screen or block that has one, or the SQL node itself (oml tree lists them).",
                1);
        var text =
            string.Join(
                "\n\n",
                parts.Select(p => (parts.Count > 1 || outFile is not null ? $"-- {p.path}\n" : "") + p.text.TrimEnd()))
                    + "\n";
        if (outFile is null) { Console.Out.Write(text); return 0; }
        File.WriteAllText(outFile, text, new System.Text.UTF8Encoding(false));
        return Emit(
            new { file = Path.GetFullPath(
                outFile), statements = parts.Count, characters = text.Length, lines = text.Count(
                    c => c == '\n'), paths = parts.Select(p => p.path).ToArray() });
    }

    // export <module.oml> <Element>...: screens, blocks, emails and server actions as structured JSON. One name prints
    // one object, several an array in the order asked; a name that fails gives { element, error } in its place and exit
    // code 1.
    static int? CmdExport(List<string> args)
    {
        if (args.Count < 3) return null;
        var names = args.Skip(2).ToList();
        if (names.FirstOrDefault(n => n.StartsWith("--", StringComparison.Ordinal)) is { } option)
            throw new CliError(
                $"export takes a module and the names of screens, blocks or emails; it has no option {option}.", 2);
        using var open = Open(args[1]); var module = open.Module;
        var results = Timings.Measure("export", () => Export.Many(module, names));
        Emit(results.Count == 1 ? results[0] : results);
        return results.Any(r => r is Export.ExportError) ? 1 : 0;
    }

    static int? CmdTree(List<string> args)
    {
        if (args.Count is not (3 or 5)) return null;
        ModuleFirst(args);
        var depth = int.MaxValue;
        if (args.Count == 5
            && !(args[3] == "--depth"
            && int.TryParse(args[4], System.Globalization.CultureInfo.InvariantCulture, out depth) && depth >= 1))
            throw new CliError("tree takes --depth N (1 or more): the levels of parts printed under the element.", 2);
        using var open = Open(args[1]);
        return Emit(Inspect.Tree(open.Module, args[2], depth));
    }

    static int? CmdFlow(List<string> args)
    {
        if (args.Count != 3) return null;
        ModuleFirst(args);
        using var open = Open(args[1]);
        return Emit(FlowGraph.Read(open.Module, args[2], args[1]));
    }

    // Only `map build` loads modules; the other map commands run in the launcher.
    static int? CmdMap(List<string> args) => args.Count >= 3 && args[1] == "build" ? MapBuild.Run(args) : null;

    static int? CmdCensus(List<string> args)
    {
        // --own (as agents give it to inspect): only the module's own elements, not what its references bring in.
        if (args.Count is not (2 or 3) || args.Count == 3 && args[2] != "--own") return null;
        using var open = Open(args[1]);
        return Emit(Inspect.Census(open.Module, own: args.Count == 3));
    }

    static int? CmdValidate(List<string> args)
    {
        if (args.Count is not (2 or 3)) return null;
        using var open = Open(args[1]); var module = open.Module;
        var all = Model.All(module);
        // Service Studio's editor flags broken JavaScript; headless validation does not, so oml compiles it with
        // node.exe.
        var scripts = Timings.Measure("javascript collect", () => JavaScriptSyntax.Collect(module));
        var (scriptErrors, scriptNote) = Timings.Measure("javascript check", () => JavaScriptSyntax.Check(scripts));
        var errors =
            all.Where(m => m.Type == OutSystems.Model.ValidationMessageType.Error).Concat(scriptErrors).ToArray();
        var allWarnings = all.Where(m => m.Type == OutSystems.Model.ValidationMessageType.Warning).ToArray();
        var warnings = args.Contains("--warnings") ? allWarnings : null;
        var name = ((OutSystems.Model.Applications.IModule)module).Name;
        // `summary` comes first, so output cut short still shows the totals.
        Emit(new
        {
            summary = new { module = name, errors = errors.Length, warnings = allWarnings.Length },
            note = scriptNote,
            errorCount = errors.Length,
            errors = Model.Grouped(errors, module: name),
            warningCount = warnings?.Length,
            warnings = warnings is null ? null : Model.Grouped(warnings, module: name)
        });
        return errors.Length == 0 ? 0 : 1;
    }

    // `oml inspect --header <file.oml>...` and `oml inspect --header --diff <a> <b>`: the module header, read without
    // loading the model (name, version, upgrade level, key, hashes, signature, type). Fast and never touches the module
    // content.
    static int? CmdMeta(List<string> args)
    {
        if (args.Count < 2) return null;
        if (args[1] == "--diff")
        {
            if (args.Count != 4) return null;
            var diff = MetaDiff(args[2], args[3]);
            Emit(diff);
            return diff.GetType().GetProperty("error") is null ? 0 : 1;
        }
        var results = new List<object>();
        var failed = false;
        // --in <folder>: the header of every module file in it (packages get the package note).
        var files = args[1] == "--in" ? args.Count == 3 && Directory.Exists(args[2])
                ? Directory.EnumerateFiles(args[2])
                    .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".oml" or ".oap" or ".osp")
                    .Order(StringComparer.OrdinalIgnoreCase).ToList()
                : throw new CliError(
                    args.Count == 3 ? $"Folder not found: {args[2]}" : "inspect --header --in takes one folder.", 2)
            : args.Skip(1).ToList();
        if (files.FirstOrDefault(f => f.StartsWith("--", StringComparison.Ordinal)) is { } option)
            throw new CliError(
                $"inspect --header does not take {option}; it takes module files, --in <folder>, or --diff <a> <b>.",
                2);
        foreach (var file in files)
        {
            // A package is not a module: its zip would read as an "older ZIP module" with an empty header.
            if (Model.IsPackage(file))
            {
                failed = true;
                results.Add(
                    new { path = Path.GetFullPath(
                        file), error = $"{Model.PackageKind(file)}, not a module. {Model.PackageNext(file)}" });
                continue;
            }
            var info = ModuleHeader.Read(file);
            if (info is null)
            {
                failed = true;
                results.Add(
                    new { path = Path.GetFullPath(
                        file), error = "not a readable module (old ZIP modules are not decoded)" });
            }
            else
                results.Add(
                    new { path = Path.GetFullPath(file), info, ui = info.ESpaceType is { Length: > 0 } t
                        ? WebUi.UiType(t) : null });
        }
        Emit(results.Count == 1 ? results[0] : results);
        return failed ? 1 : 0;
    }

    static object MetaDiff(string a, string b)
    {
        var left = ModuleHeader.Read(a);
        var right = ModuleHeader.Read(b);
        if (left is null || right is null)
            return new { error = left is null ? $"cannot read {a}" : $"cannot read {b}" };
        var differing = new List<object>();
        void Compare(string field, object? l, object? r)
        {
            if (!Equals(l, r)) differing.Add(new { field, left = l, right = r });
        }
        Compare("name", left.Name, right.Name);
        Compare("version", left.Version, right.Version);
        Compare("lastUpgradeVersion", left.LastUpgradeVersion, right.LastUpgradeVersion);
        Compare("key", left.Key, right.Key);
        Compare("contentHash", left.ContentHash, right.ContentHash);
        Compare("generalHash", left.GeneralHash, right.GeneralHash);
        Compare("signature", left.Signature, right.Signature);
        Compare("elementsOrderVersion", left.ElementsOrderVersion, right.ElementsOrderVersion);
        Compare("compilationUnitsListVersion", left.CompilationUnitsListVersion, right.CompilationUnitsListVersion);
        Compare("eSpaceType", left.ESpaceType, right.ESpaceType);
        Compare("valid", left.Valid, right.Valid);
        Compare("needsRecover", left.NeedsRecover, right.NeedsRecover);
        Compare("productId", left.ProductId, right.ProductId);
        Compare("lastChangedBy", left.LastChangedBy, right.LastChangedBy);
        Compare("lastModifiedUtc", left.LastModifiedUtc, right.LastModifiedUtc);
        Compare("isTemplatesBundle", left.IsTemplatesBundle, right.IsTemplatesBundle);
        Compare("hasLuvUpgrade", left.HasLuvUpgrade, right.HasLuvUpgrade);
        return new { a = Path.GetFullPath(a), b = Path.GetFullPath(b), same = differing.Count == 0, differing };
    }

    // `oml expression "<text>"`: parse an expression; ok when it parses, error otherwise (exit 1).
    static int? CmdExpr(List<string> args)
    {
        if (args is [_, "--corpus", var corpus]) return ExprCorpus(corpus);
        if (args.Count != 2) return null;
        var result = Expressions.TryParse(args[1]);
        if (result.Ok) return Emit(new { ok = true, canonical = result.Text });
        Emit(new { ok = false, error = result.Error });
        return 1;
    }

    // Maintainer check (`oml expression --corpus <module.oml>`, not in --help): parse every expression a valid module
    // holds. The module was saved by Service Studio, so each failure is a gap in the parser, not a bad expression.
    static int ExprCorpus(string path)
    {
        using var m = Model.Load(path);
        var failures = new List<object>();
        var count = 0;
        foreach (var o in ModuleReferences.Descendants((OutSystems.Model.IObjectSignature)m))
            foreach (var prop in o.GetType().GetProperties()
                .Where(
                    p =>
                        typeof(OutSystems.Model.IExpression).IsAssignableFrom(p.PropertyType)
                        && p.GetIndexParameters().Length == 0))
            {
                string? text; // an expression without Root is a literal (style classes, attribute text), not an expression
                try
                {
                    text = prop.GetValue(o) is OutSystems.Model.IExpression { Root: not null } e ? e.Text : null;
                }
                catch (Exception e) when (e is System.Reflection.TargetInvocationException or InvalidOperationException
                    or NotSupportedException) { continue; }
                if (string.IsNullOrWhiteSpace(text)) continue;
                count++;
                var parsed = Expressions.TryParse(text);
                if (!parsed.Ok && failures.Count < 50)
                    failures.Add(
                        new { owner = Model.OwnerName(o), property = prop.Name, text, error = parsed.Error?.Message });
                else if (!parsed.Ok) failures.Add(null!);
            }
        var shown = failures.Where(f => f is not null).ToArray();
        return Emit(
            new { module = Path.GetFullPath(path), expressions = count, failed = failures.Count, failures = shown });
    }
    static int? CmdOpenApi(List<string> args) => args.Count >= 2 ? OpenApi.Run(args) : null;

    // Writes a spec file; reads the two modules and never saves them.
    static int? CmdTest(List<string> args) => args.Count >= 4 && args[1] == "bdd" ? TestScaffold.Run(args)
        : args.Count >= 4 && args[1] == "scenarios" ? Scenarios.Run(args)
        : args.Count >= 4 && args[1] == "data" && args[2] == "module" ? TestDataModule.Run(args) : null;

    static int? CmdArchitecture(List<string> args) => Architecture.Run(args);

    static int? CmdCheck(List<string> args) => Check.Run(args);

    static int? CmdReview(List<string> args) => Review.Run(args);

    static int? CmdArchitectureRender(List<string> args)
    {
        if (args.Count != 3) return null;
        var output = Path.GetFullPath(args[2]);
        if (File.Exists(output))
            throw new CliError(
                $"Output already exists: {output}. Use a new output path, or delete that file first.", 2);
        try
        {
            var html = ArchitecturePage.Render(File.ReadAllText(args[1]));
            using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(file, new System.Text.UTF8Encoding(false));
            writer.Write(html);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { throw new CliError(e.Message, 2); }
        return Emit(new { output });
    }
}
