using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Core.Authoring;
using OmlCli.Core.Commands;
using OmlCli.Core.Inspection;
#if !OML_READONLY
using OmlCli.Core.Packaging;
#endif
using OmlCli.Shared;
using OmlCli.Shared.Checks;
using OmlCli.Shared.Terminal;
using OutSystems.Model;
using OutSystems.Model.Applications;
using OutSystems.Model.Types;
using OutSystems.Model.UI;

namespace OmlCli.Core.Checks;

// Only snapshots leave ReadModule: no model objects survive the per-file using scope.
static partial class Architecture
{
    internal sealed record Element(string kind, string name);
    internal sealed record Edge(string from, string to, bool strong, Element[] elements);
    internal sealed record Finding(
        string id, Severity severity, string title, string[] modules, string detail, string fix);
    internal sealed record Snapshot(JsonObject data, Element[] exports, int missingDescriptions);
    // skipped: inputs that could not be read, with the reason (also listed in warnings).
    internal sealed record Result(
        JsonObject document, List<string> warnings, List<(string input, string reason)> skipped);
    static readonly string[] Layers = ["EndUser", "Core", "Foundation"];
    // OutSystems docs: these kinds make a dependency strong (consumer must be republished). Screens, service actions,
    // entities and structures are weak.
    static readonly string[] StrongKinds =
        ["ServerAction", "ClientAction", "Block", "Theme", "Script", "Image", "Resource", "Role", "Process"];
    internal static bool Strong(Element[] elements) => elements.Any(e => StrongKinds.Contains(e.kind));
    static string Text(JsonObject o, string key) => o[key]!.GetValue<string>();
    static int Count(JsonObject o, string key) => o["counts"]![key]!.GetValue<int>();
    static JsonObject Obj(object value) => JsonSerializer.SerializeToNode(value)!.AsObject();
    static string Name(object o) => Model.NameOf(o) ?? "";

#if !OML_READONLY
    public static int Run(List<string> args)
    {
        var watch = Stopwatch.StartNew();
        var sources = new List<string>();
        var apps = new List<string>();
        var singles = new Dictionary<string, string>();
        var force = false;
        var publishOrder = false;
        var simMoves = new List<(string Module, string Layer)>();
        var simDrops = new List<(string From, string To)>();
        for (var i = 1; i < args.Count; i++)
        {
            var option = args[i];
            if (option == "--force") { force = true; continue; }
            if (option == "--publish-order") { publishOrder = true; continue; }
            if (option is not ("--in" or "--app" or "--layers" or "--out" or "--json" or "--team-label" or "--changed"
                    or "--compare" or "--simulate-move" or "--simulate-drop")
                || i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new CliError(
                    "architecture accepts repeated --in <folder|file.oml|file.oap>, --app <Name>, --layers <file.json>, --out <file.html>, --json <file.json>, --compare <earlier.json>, --simulate-move <Module:Layer>, --simulate-drop <From:To>, --force, --publish-order [--changed <names file|folder>] and --team-label <Name>.",
                    2);
            var value = args[++i];
            if (option == "--in") sources.Add(value);
            else if (option == "--app") apps.Add(value);
            else if (option == "--simulate-move")
            {
                var parts = value.Split(':', 2);
                if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || !Layers.Contains(parts[1]))
                    throw new CliError($"Invalid --simulate-move '{value}': use <Module>:<EndUser|Core|Foundation>.", 2);
                simMoves.Add((parts[0].Trim(), parts[1].Trim()));
            }
            else if (option == "--simulate-drop")
            {
                var parts = value.Split(':', 2);
                if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
                    throw new CliError($"Invalid --simulate-drop '{value}': use <FromModule>:<ToModule>.", 2);
                simDrops.Add((parts[0].Trim(), parts[1].Trim()));
            }
            else if (!singles.TryAdd(option, value)) throw new CliError($"Duplicate option {option}.", 2);
        }
        if (sources.Count == 0) throw new CliError("architecture requires --in <folder|file.oml|file.oap>.", 2);
        if (publishOrder && singles.ContainsKey("--compare"))
            throw new CliError(
                "--compare does not work with --publish-order: it compares the page and --json file, and --publish-order writes neither. Drop one of them.",
                2);
        if (publishOrder) return PublishOrderRun(sources, apps, singles, force);
        if (singles.ContainsKey("--changed")) throw new CliError("--changed works only with --publish-order.", 2);
        var earlier = singles.TryGetValue("--compare", out var comparePath) ? ReadEarlier(comparePath) : null;
        var html = Path.GetFullPath(singles.GetValueOrDefault("--out", "architecture.html"));
        var jsonPath = singles.TryGetValue("--json", out var jp) ? Path.GetFullPath(jp) : null;
        if (string.Equals(html, jsonPath, StringComparison.OrdinalIgnoreCase))
            throw new CliError("HTML and JSON outputs must have different paths.", 2);
        foreach (var path in new[] { html, jsonPath }.OfType<string>())
        {
            // --force replaces an output file only: never an input (a file, or a module file inside an input folder),
            // the layers file, or a folder.
            if (force && IsInput(path, sources, singles.GetValueOrDefault("--layers")))
                throw new CliError($"Output is also an input: {path}. Use another output path.", 2);
            if (!force) Fresh(path);
            else if (Directory.Exists(path)) throw new CliError($"Output is a folder: {path}.", 2);
        }
        try
        {
            var overrides = ReadOverrides(singles.GetValueOrDefault("--layers"));
            var result = Read(sources, apps, singles.GetValueOrDefault("--team-label"), overrides,
                simMoves: simMoves, simDrops: simDrops);
            JsonObject? compare = null;
            if (earlier is not null)
            {
                compare = CompareNode(earlier, comparePath!, result.document);
                result.document["compare"] = compare;
            }
            var simulation = result.document["simulation"];
            var json = result.document.ToJsonString(JsonOutput.EscapedIndented);
            var page = ArchitecturePage.Render(json);
            using (var stream = new FileStream(html, force ? FileMode.Create : FileMode.CreateNew))
            using (var writer = new StreamWriter(stream)) writer.Write(page);
            if (jsonPath is not null)
            {
                using var stream = new FileStream(jsonPath, force ? FileMode.Create : FileMode.CreateNew);
                using var writer = new StreamWriter(stream);
                writer.Write(json);
            }
            var findings = result.document["findings"]!.AsArray();
            return Cli.Emit(new
            {
                modules = result.document["modules"]!.AsArray().Count,
                applications = result.document["applications"]!.AsArray().Count,
                edges = result.document["edges"]!.AsArray().Count,
                findings = new
                {
                    high = findings.Count(f => Text(f!.AsObject(), "severity") == Severity.High.Text),
                    medium = findings.Count(f => Text(f!.AsObject(), "severity") == Severity.Medium.Text),
                    low = findings.Count(f => Text(f!.AsObject(), "severity") == Severity.Low.Text)
                },
                deadPublicCount = result.document["deadPublic"]?.AsArray().Count ?? 0,
                simulation,
                compare = compare is null ? null : new
                {
                    since = compare["since"]?.GetValue<string>(),
                    addedModules = compare["addedModules"]!.AsArray().Count,
                    removedModules = compare["removedModules"]!.AsArray().Count,
                    addedEdges = compare["addedEdges"]!.AsArray().Count,
                    removedEdges = compare["removedEdges"]!.AsArray().Count
                },
                warnings = result.warnings,
                html,
                json = jsonPath,
                elapsedSeconds = Math.Round(watch.Elapsed.TotalSeconds, 3)
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { throw new CliError(e.Message, 2); }
    }

    // --publish-order: print the modules producers first. It writes no file.
    static int PublishOrderRun(List<string> sources, List<string> apps, Dictionary<string, string> singles, bool force)
    {
        if (force || singles.ContainsKey("--out") || singles.ContainsKey("--json")
            || singles.ContainsKey("--team-label"))
            throw new CliError(
                "--publish-order prints the order and writes no file; it does not take --out, --json, --force or --team-label.",
                2);
        try
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var result = Read(sources, apps, null, ReadOverrides(singles.GetValueOrDefault("--layers")), fileOf: files);
            var warnings = result.warnings;
            var inputs =
                result.document["modules"]!.AsArray().Select(m => m!.AsObject())
                    .Where(m => !m["external"]!.GetValue<bool>()).ToList();
            // An extension is published from Integration Studio, not by oml publish.
            warnings.AddRange(
                inputs.Where(m => Text(m, "kind") == "Extension")
                    .Select(
                        m => $"Extension {Text(m, "name")} is not in the order: publish it from Integration Studio."));
            var own = inputs.Where(m => Text(m, "kind") != "Extension").Select(m => Text(m, "name")).ToList();
            ISet<string>? changed = null;
            if (singles.TryGetValue("--changed", out var list)) changed = ReadChanged(list, own, files, warnings);
            var (order, cycles) = PublishOrder.Compute(own,
                result.document["edges"]!.AsArray()
                    .Select(e => (Text(e!.AsObject(), "from"), Text(e.AsObject(), "to"))), changed);
            // Printed as a built tree so that an empty cycles list stays in the output (Emit drops empty values).
            TerminalOutput.PrintNode(JsonSerializer.SerializeToNode(new
            {
                order = order.Select(
                    o => new { module = o.module, file = files.GetValueOrDefault(o.module), level = o.level })
                        .ToArray(),
                cycles,
                warnings
            })!);
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { throw new CliError(e.Message, 2); }
    }

    // A folder: the modules whose file differs from, or is missing in, the same-named file there (a loose .oml file; a
    // module from a package counts as changed). A file: one module name per line (empty lines and lines starting with #
    // are skipped), or a JSON array of names.
    static HashSet<string> ReadChanged(
        string path, List<string> modules, Dictionary<string, string> files, List<string> warnings)
    {
        var full = Path.GetFullPath(path);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(full))
        {
            foreach (var name in modules)
            {
                var file = files.GetValueOrDefault(name);
                var before =
                    file is null || !File.Exists(file) ? null
                    : Directory.EnumerateFiles(full, Path.GetFileName(file), SearchOption.AllDirectories)
                        .FirstOrDefault();
                if (before is null || !File.ReadAllBytes(file!).AsSpan().SequenceEqual(File.ReadAllBytes(before)))
                    result.Add(name);
            }
            return result;
        }
        if (!File.Exists(full)) throw new CliError($"--changed expects a module list file or a folder: {full}", 2);
        var text = File.ReadAllText(full);
        var names = text.TrimStart().StartsWith('[') ? JsonSerializer.Deserialize<string[]>(text)!
            : text.Split((char)10).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'));
        foreach (var name in names)
        {
            if (!modules.Contains(name, StringComparer.OrdinalIgnoreCase))
                warnings.Add($"Changed module {name} is not in the input.");
            else result.Add(name);
        }
        return result;
    }

    static bool IsInput(string path, List<string> sources, string? layers)
    {
        var same = (string a, string b) =>
            string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        if (layers is not null && same(layers, path)) return true;
        return sources.Any(s => same(s, path)
            || Directory.Exists(s) && Path.GetExtension(path).ToLowerInvariant() is ".oml" or ".oap" or ".xif"
               && Path.GetFullPath(path)
                   .StartsWith(
                       Path.TrimEndingDirectorySeparator(Path.GetFullPath(s)) + Path.DirectorySeparatorChar,
                       StringComparison.OrdinalIgnoreCase));
    }

    static void Fresh(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
            throw new CliError(
                $"Output already exists: {path}. Use a new output path, delete that file first, or add --force.", 2);
    }

    internal static Dictionary<string, string> ReadOverrides(string? path)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (path is null) return result;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new CliError(
                "Layers must be a JSON object mapping module patterns to EndUser, Core, or Foundation.", 2);
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.String
                || !(Layers.Contains(p.Value.GetString()) || p.Value.GetString() == Orchestration))
                throw new CliError(
                    $"Invalid layer for '{p.Name}'; use EndUser, Orchestration, Core, or Foundation.", 2);
            if (!result.TryAdd(p.Name, p.Value.GetString()!))
                throw new CliError($"Duplicate layer pattern '{p.Name}'.", 2);
        }
        return result;
    }

#endif
    // Orchestration is a classification on top of the three bands, not a fourth band: only a layers-file value
    // "Orchestration" or the name suffix _Orch sets it. Such a module is in the Core band (the architecture page and
    // the existing rules see Core) and its data carries orchestration: true, which only the opt-in orchestration rules
    // of oml check read.
    internal const string Orchestration = "Orchestration";

    // The layers-file value that applies to a name: the exact name, else the most specific wildcard, then lexical
    // order.
    static string? Override(string name, IReadOnlyDictionary<string, string> overrides)
    {
        if (overrides.TryGetValue(name, out var exact)) return exact;
        foreach (var p in overrides.Where(p => p.Key.Contains('*')).OrderByDescending(p => p.Key.Count(c => c != '*'))
            .ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            if (Regex.IsMatch(
                name,
                "^" + Regex.Escape(p.Key).Replace("\\*", ".*") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return p.Value;
        return null;
    }

    internal static bool IsOrchestration(string name, IReadOnlyDictionary<string, string> overrides) =>
        Override(name, overrides) is { } value ? value == Orchestration
            : name.EndsWith("_Orch", StringComparison.OrdinalIgnoreCase);

    internal static (string layer, string reason) Layer(string name, string kind, int screens, int entities,
        int actions, IReadOnlyDictionary<string, string> overrides)
    {
        if (Override(name, overrides) is { } value)
            return value == Orchestration ? ("Core", "override: Orchestration") : (value, "override");
        if (name.EndsWith("_Orch", StringComparison.OrdinalIgnoreCase)) return ("Core", "suffix _Orch (Orchestration)");
        if (kind is "Library" or "Extension" || name.Equals("OutSystemsUI", StringComparison.OrdinalIgnoreCase)
            || name.Trim('(', ')').Equals("System", StringComparison.OrdinalIgnoreCase))
            return (
                "Foundation",
                "content: " + (kind is "Library" or "Extension" ? kind.ToLowerInvariant() : "platform module"));
        var suffixes = new[]
        {
            new[] { "_UI", "_Portal", "_App" },
            new[] { "_CW", "_CS", "_BL", "_Core", "_API", "_IS", "_Sync" },
            new[] { "_Lib", "_Th", "_Theme", "_Pat", "_Ext", "_Drv" }
        };
        for (var i = 0; i < suffixes.Length; i++)
            foreach (var suffix in suffixes[i])
                if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return (Layers[i], "suffix " + suffix);
        if (screens > 0) return ("EndUser", "content: has screens");
        if (entities > 0 || actions > 0) return ("Core", "content: has entities or business logic");
        return ("Foundation", "content: only blocks, themes, scripts or utilities");
    }

    // visit: called for each loaded .oml module while it is open (oml check reads its flows there).
    // fileOf: filled with the file of each module (a package member is shown as package.oap!member.oml).
    internal static Result Read(IReadOnlyList<string> sources, IReadOnlyList<string> apps, string? team,
        IReadOnlyDictionary<string, string> overrides, Action<IESpace, string>? visit =
            null, Dictionary<string, string>? fileOf = null, bool extraRules = false,
        IReadOnlyList<(string Module, string Layer)>? simMoves = null,
        IReadOnlyList<(string From, string To)>? simDrops = null)
    {
        var warnings = new List<string>();
        var skipped = new List<(string input, string reason)>();
        void Skip(string input, string reason)
        {
            warnings.Add($"Skipped {input}: {reason}");
            skipped.Add((input, reason));
        }
        var files = CollectInputs(sources, Skip);
        var temp = Path.Combine(Path.GetTempPath(), "oml-architecture-" + Guid.NewGuid().ToString("N"));
        var pending =
            files.Where(f => Path.GetExtension(f).Equals(".oml", StringComparison.OrdinalIgnoreCase))
                .Select(f => (path: f, app: "(no application)")).ToList();
        var membership = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var packageOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Shown(string path) =>
            packageOf.TryGetValue(path, out var pkg) ? pkg + "!" + Path.GetFileName(path) : path;
        try
        {
            ExtractPackages(files, temp, pending, membership, packageOf, warnings, Skip);
            var snapshots = new Dictionary<string, Snapshot>(StringComparer.OrdinalIgnoreCase);
            var allEdges = new List<Edge>();
            var producerKinds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // A module found twice (a loose .oml beside the package it came from, or two files): one warning for all.
            var duplicates = new List<string>();
            // Loose files win duplicate names; package membership still supplies their application.
            foreach (var file in pending)
                ReadPendingFile(
                    file.path,
                    apps,
                    overrides,
                    visit,
                    fileOf,
                    Shown,
                    membership,
                    packageOf,
                    snapshots,
                    allEdges,
                    producerKinds,
                    duplicates,
                    Skip);
            if (duplicates.Count > 0)
                warnings.Add(
                    $"{duplicates.Count} module(s) are in more than one input (a loose .oml beside its package, or two files); each was read once, loose files first: {string.Join(", ", duplicates.Distinct(StringComparer.OrdinalIgnoreCase))}.");
            var modules = snapshots.ToDictionary(p => p.Key, p => p.Value.data, StringComparer.OrdinalIgnoreCase);
            AddExternalProducers(modules, allEdges, producerKinds, overrides);
            var findings = Analyze(snapshots, modules, allEdges);
            // The module and application rules only `oml check` asks for (CheckRulesArchitecture2.cs): `oml
            // architecture` never lists them.
#if !OML_READONLY
            if (extraRules) findings.AddRange(AnalyzeMore(snapshots, modules, allEdges));
#endif
            var doc = BuildDocument(new { sources, apps, team }, snapshots, modules, allEdges, findings);
            if (simMoves is { Count: > 0 } || simDrops is { Count: > 0 })
                doc["simulation"] = Simulate(snapshots, modules, allEdges, findings,
                    simMoves ?? [], simDrops ?? []);
            return new(doc, warnings, skipped);
        }
        finally { BestEffort.DeleteFolder(temp); }
    }

    static void ExtractPackages(
        SortedSet<string> files,
        string temp,
        List<(string path, string app)> pending,
        Dictionary<string, string> membership,
        Dictionary<string, string> packageOf,
        List<string> warnings,
        Action<string, string> skip)
    {
#if OML_READONLY
        foreach (var package in files.Where(f => Path.GetExtension(f).Equals(".oap", StringComparison.OrdinalIgnoreCase)))
            skip(package, "Use individual .oml files in the analyst edition.");
#else
        var n = 0;
        foreach (var package in files.Where(
            f => Path.GetExtension(f).Equals(".oap", StringComparison.OrdinalIgnoreCase)))
        {
            var folder = Path.Combine(temp, (n++).ToString(CultureInfo.InvariantCulture));
            try
            {
                var members = Packages.Read(
                    package,
                    (applications, _) =>
                        applications.SelectMany(a => a.Modules.Select(m => (name: m.Name, app: a.Name))).ToArray());
                Packages.Extract(package, folder);
                foreach (var m in members)
                {
                    if (membership.TryGetValue(m.name, out var old) && old != m.app)
                        warnings.Add($"Module {m.name} is listed in both {old} and {m.app}; using {old}.");
                    else membership[m.name] = m.app;
                }
                foreach (var file in Directory.EnumerateFiles(folder)
                    .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".oml" or ".xif"))
                {
                    pending.Add((file, ""));
                    packageOf[file] = package;
                }
            }
            catch (Exception e) { skip(package, (e.InnerException ?? e).Message); }
        }
#endif
    }

    static void ReadPendingFile(
        string path,
        IReadOnlyList<string> apps,
        IReadOnlyDictionary<string, string> overrides,
        Action<IESpace, string>? visit,
        Dictionary<string, string>? fileOf,
        Func<string, string> shown,
        Dictionary<string, string> membership,
        Dictionary<string, string> packageOf,
        Dictionary<string, Snapshot> snapshots,
        List<Edge> allEdges,
        Dictionary<string, string> producerKinds,
        List<string> duplicates,
        Action<string, string> skip)
    {
        try
        {
            if (Path.GetExtension(path).Equals(".xif", StringComparison.OrdinalIgnoreCase))
            {
                using var extension = (OutSystems.Model.Extensions.IExtension)Reflect.Call(
                    Model.Services(), "LoadExtension", File.ReadAllBytes(path))!;
                var extensionName = ((IModule)extension).Name;
                var extensionApp = membership.GetValueOrDefault(extensionName, "(no application)");
                if (apps.Count > 0 && !apps.Contains(extensionApp, StringComparer.OrdinalIgnoreCase)) return;
                if (!snapshots.TryAdd(extensionName, ReadExtension(extension, extensionApp, overrides)))
                    duplicates.Add(extensionName);
                else if (fileOf is not null) fileOf[extensionName] = shown(path);
                return;
            }
            using var open = Model.Borrow(path);
            var module = open.Module;
            var name = Name(module);
            if (snapshots.ContainsKey(name)) { duplicates.Add(name); return; }
            var app = membership.GetValueOrDefault(name)
                ?? (packageOf.ContainsKey(path) ? null : ApplicationHint(path)) ?? "(no application)";
            if (apps.Count > 0 && !apps.Contains(app, StringComparer.OrdinalIgnoreCase)) return;
            var snapshot = ReadModule(module, app, overrides);
            var edges = ReadEdges(module);
            visit?.Invoke(module, app);
            foreach (var reference in module.References)
                producerKinds[reference.Name] =
                    reference.Kind.ToString().Contains("Extension", StringComparison.OrdinalIgnoreCase)
                    ? "Extension"
                    : reference.ModuleType.ToString().Contains("Library", StringComparison.OrdinalIgnoreCase)
                        ? "Library" : "Unknown";
            snapshots.Add(name, snapshot);
            if (fileOf is not null) fileOf[name] = shown(path);
            allEdges.AddRange(edges);
        }
        // --debug adds where it failed, for a bug report.
        catch (Exception e)
        {
            skip(path, TerminalOutput.Debug ? (e.InnerException ?? e).ToString() : (e.InnerException ?? e).Message);
        }
    }

    // A module that others use but that no input holds (a library, an extension, a platform module) is listed as
    // external.
    static void AddExternalProducers(
        Dictionary<string, JsonObject> modules,
        List<Edge> allEdges,
        Dictionary<string, string> producerKinds,
        IReadOnlyDictionary<string, string> overrides)
    {
        foreach (var producer in allEdges.Select(e => e.to).Distinct(StringComparer.OrdinalIgnoreCase))
            if (!modules.ContainsKey(producer))
            {
                var layer = Layer(producer, producerKinds.GetValueOrDefault(producer, "Unknown"), 0, 0, 0, overrides);
                modules[producer] =
                    Obj(
                        new
                        {
                            name = producer,
                            application = "(external)",
                            external = true,
                            layer = layer
                            .layer,
                            layerReason = layer.reason
                        });
            }
    }

    // The .oml and .oap files under the sources; a source that cannot be read is skipped with its reason.
    static SortedSet<string> CollectInputs(IReadOnlyList<string> sources, Action<string, string> skip)
    {
        var files = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            try
            {
                var full = Path.GetFullPath(source);
                if (Directory.Exists(full))
                {
                    foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
                        .Where(IsInput)) files.Add(file);
                }
                else if (File.Exists(full) && IsInput(full)) files.Add(full);
                else skip(source, "expected an existing folder, .oml or .oap file.");
            }
            catch (Exception e) { skip(source, e.Message); }
        }
        return files;
    }

    static JsonObject BuildDocument(
        object input,
        Dictionary<string, Snapshot> snapshots,
        Dictionary<string, JsonObject> modules,
        List<Edge> allEdges,
        List<Finding> findings)
    {
        var document = Obj(new
        {
            schema = 1,
            generatedAt = DateTimeOffset.UtcNow.ToString("O"),
            omlVersion = typeof(Cli).Assembly.GetName().Version?.ToString(3),
            input,
            applications = snapshots.Values.GroupBy(s => Text(s.data, "application"), StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(
                        g =>
                            new
                            {
                                name = g.Key,
                                modules = g.Select(s => Text(s.data, "name"))
                                .Order(StringComparer.OrdinalIgnoreCase).ToArray()
                            }),
            modules = modules.Values.OrderBy(m => Text(m, "name"), StringComparer.OrdinalIgnoreCase).ToArray(),
            edges = allEdges.OrderBy(e => e.from, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.to, StringComparer.OrdinalIgnoreCase).ToArray(),
            findings,
            publishOrder = ComputeSimplePublishOrder(snapshots, allEdges),
            blastRadius = ComputeBlastRadius(modules, allEdges),
            deadPublic = ComputeDeadPublic(snapshots, allEdges),
        });
        document["layout"] = ArchitectureLayout.Compute(document);
        return document;
    }

    // The application of a loose .oml file from the applications file oml studio pull --app or --all writes at the top
    // of its folder (<folder>/oml-applications.json, the file's path under that folder: "OUIAI/MCP_Core.oml": "OUIAI").
    // It is looked for in the file's folder and the two above it; null when none names the file. A package's membership
    // wins.
    internal const string ApplicationsFile = "oml-applications.json";

}
