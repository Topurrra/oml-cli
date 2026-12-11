using System.Text.RegularExpressions;
using OmlCli.Core.Reviews;
using OmlCli.Shared;
using OutSystems.Model;

namespace OmlCli.Core.Inspection;

// "Which module has GetCustomer?": lists every match with its module, so the developer picks the right one
// instead of the agent guessing between modules that use the same name.
static class Finder
{
    public static object Find(string name, string? modulePath, List<string> searchIn)
    {
        var matcher = new Matcher(name);
        var problems = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var unreadable = new Unreadable();

        if (modulePath is not null)
        {
            var path = Path.GetFullPath(modulePath);
            seen.Add(path);
            using var borrowed = Model.Borrow(path);
            matcher.Walk(borrowed.Module, path, false, (owner, own) => owner == own ? "this module" : "referenced");
        }

        foreach (var file in searchIn.SelectMany(Files))
        {
            if (!seen.Add(file)) continue;
            try
            {
                using var m = Model.Load(file); // a folder scan: do not keep every file open
                matcher.Walk(m, file, true, (_, _) => "producer file");
            }
            catch (Exception e) when (e is CliError or ModelError or InvalidOperationException or IOException
                or NotSupportedException)
            {
                problems.Add(new { file, error = e.Message });
            }
        }
        return Result(matcher, modulePath, searchIn, problems, unreadable);
    }

    // The matches of one search over any number of modules.
    sealed class Matcher
    {
        internal readonly string Name;
        readonly Regex pattern;
        // A whole name that finds nothing (Dispatch when the module has DispatchRpc): the names that start with or
        // contain it, offered as close names, never as matches.
        internal readonly bool Exact;
        // Nested elements (below the top level) match an exact name and any wildcard with a literal part (Get*,
        // *Popup); a bare '*' keeps its meaning, the top-level list, so it does not dump every node of the module.
        readonly bool deep;
        // Sorted at the end: the model lists a module's elements in an order that changes between loads.
        internal readonly List<(int source, string module, string name,
            string kind, string path, string file, object row)> Matches = [];
        internal readonly HashSet<string> Modules = [];
        internal readonly List<(string module, string name, string kind, bool starts)> Close = [];

        internal Matcher(string name)
        {
            Name = name;
            pattern =
                new Regex(
                    "^" + Regex.Escape(name).Replace(@"\*", ".*") + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            Exact = !name.Contains('*');
            deep = Exact || name.Trim('*').Length > 0;
        }

        void Near(string owner, object element, string n)
        {
            if (!Exact || n.Length == Name.Length || n.IndexOf(Name, StringComparison.OrdinalIgnoreCase) is var at
                && at < 0) return;
            Close.Add((owner, n, Kind(element), at == 0));
        }

        void Add(Func<object> row, string owner, object element, string source)
        {
            if (!Unreadable.Try(owner + "." + Model.NameOf(element), () =>
                {
                    var r = row();
                    Matches.Add(
                        (
                            Array.IndexOf(Sources, source),
                            owner,
                            Model.NameOf(element) ?? "",
                            Kind(element),
                            Field(r, "path"),
                            Field(r, "file"),
                            r));
                })) return;
            Modules.Add(owner);
        }

        // The elements of one module that match: its own and, with ownOnly false, those of its references.
        internal void Walk(IESpace m, string file, bool ownOnly, Func<string, string, string> sourceOf)
        {
            var own = ((OutSystems.Model.Applications.IModule)m).Name;
            var all =
                Unreadable.Try(
                    "elements of " + own,
                    () => ownOnly ? Refs.All(m).Where(c => c.owner == own).ToArray() : Refs.All(m).ToArray(),
                    []);
            foreach (var (owner, element) in all)
                if (Model.NameOf(element) is { } n && pattern.IsMatch(n))
                {
                    var source = sourceOf(owner, own);
                    Add(() => Row(m, owner, element, source, file), owner, element, source);
                }
                else if (Model.NameOf(element) is { } other) Near(owner, element, other);
            if (deep)
                foreach (var element in Unreadable.Try(
                    "nested elements of " + own,
                    () =>
                        Nested(m, all.Where(c => c.owner == own).Select(c => c.element))
                            .Where(e => pattern.IsMatch(Model.NameOf(e)!)).ToArray(),
                    []))
                {
                    var source = sourceOf(own, own);
                    Add(() => Row(m, own, element, source, file, nested: true), own, element, source);
                }
        }
    }

    static System.Text.Json.Nodes.JsonObject Result(
        Matcher found, string? modulePath, List<string> searchIn, List<object> problems, Unreadable unreadable)
    {
        var (name, matches, modules, exact) = (found.Name, found.Matches, found.Modules, found.Exact);
        var near = matches.Count > 0 ? [] : found.Close.DistinctBy(c => (c.module, c.name, c.kind))
            .OrderBy(c => !c.starts).ThenBy(c => c.name.Length).ThenBy(c => c.name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.name, StringComparer.Ordinal).ThenBy(c => c.module, StringComparer.Ordinal)
                .ThenBy(c => c.kind, StringComparer.Ordinal)
            .ToList();
        string Where() =>
            string.Join(
                " ",
                (modulePath is null ? [] : new[] { Quote(modulePath) })
                    .Concat(searchIn.Select(i => "--in " + Quote(i))));
        var result = System.Text.Json.JsonSerializer.SerializeToNode(new
        {
            name,
            // A fixed order (commands.md, find): this module's, then referenced, then other files'; each by module,
            // name, kind, then path and file (one module saved as two files in a folder ties on the rest;
            // tests/paths-check.ps1).
            matches = matches.OrderBy(x => x.source).ThenBy(x => x.module, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.module, StringComparer.Ordinal)
                .ThenBy(x => x.name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.name, StringComparer.Ordinal)
                    .ThenBy(x => x.kind, StringComparer.Ordinal)
                .ThenBy(x => x.path, StringComparer.Ordinal).ThenBy(x => x.file, StringComparer.Ordinal)
                .Select(x => x.row).ToList(),
            // No match at all says so in words: compact output drops the empty matches list, and a bare {"name"} read
            // as a hit. Something could not be read: "No match in what could be read" (never "No match:", which says
            // the name is free).
            hint = modules.Count > 1 ? $"Found in {modules.Count} modules: use the qualified Module.Name in the spec."
                : near.Count > 0 && (problems.Count > 0 || unreadable.Items() is not null)
                    ? $"No match in what could be read: no element is named {name}; {near.Count} name(s) hold it, first {near[0].module}.{near[0].name} ({near[0].kind}); {name} may be in what could not (problems, unreadable)."
                : near.Count > 0
                    ? $"No match: no element is named {name}; {near.Count} name(s) hold it, first {near[0].module}.{near[0].name} ({near[0].kind})."
                : matches.Count == 0 && (problems.Count > 0 || unreadable.Items() is not null)
                    ? $"No match in what could be read: {name} may be in what could not (problems, unreadable)."
                : matches.Count == 0
                    ? (exact ? $"No match: no element is named {name} in what was searched, so the name is free there."
                    : $"No match: no element matches {name} in what was searched.")
                : null,
            close = near.Count > 0
                ? near.Select(c => new { module = c.module, qualified = $"{c.module}.{c.name}", kind = c.kind })
                    .ToArray() : null,
            next = near.Count > 0 ? $"oml find {near[0].name} {Where()}" : null,
            problems,
        })!.AsObject();
        if (unreadable.Items() is { } items)
            result["unreadable"] =
                System.Text.Json.JsonSerializer.SerializeToNode(items); // absent, not null, also with --pretty
        return result;
    }

    // The named elements of a module at any depth below its top level (a block's data action, a screen's client action,
    // an aggregate, a local, a flow node), the way find --text walks it: widgets, expressions, references and generated
    // elements left out. Elements the top-level list (Refs.All) already holds are skipped by their GlobalKey.
    internal static IEnumerable<object> Nested(IESpace m, IEnumerable<object> top)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in top) if (t is IObjectSignature s && s.GlobalKey.ToString() is { } k) known.Add(k);
        var seen = new HashSet<IObjectSignature>();
        var pending = new Stack<IObjectSignature>();
        pending.Push((IObjectSignature)m);
        while (pending.TryPop(out var o))
            foreach (var c in Unreadable.Try(
                () => "children of " + Unreadable.Where(o), () => ElementPaths.Children(o).ToArray(), []))
            {
                if (!seen.Add(c) || c is IReference or IExpression) continue;
                pending.Push(c);
                if (c is OutSystems.Model.UI.IWidgetSignature || ReviewModel.Generated(c)
                    || Model.NameOf(c) is not { Length: > 0 }) continue;
                if (c.GlobalKey.ToString() is { } key && known.Contains(key)) continue;
                yield return c;
            }
    }

    // Who calls an action that was found: the project map answers in one call (oml map uses), never a scan of every
    // flow. With a map of this project (.oml/map.json, written by map build), the call to make; without one, how to
    // build it. modulesFolder: where the searched modules are, for the build when the project has no modules folder.
    public static void AddCallers(
        System.Text.Json.Nodes.JsonObject result, string name, string? projectRoot, string? modulesFolder = null)
    {
        if (result["matches"] is not System.Text.Json.Nodes.JsonArray matches) return;
        var actions =
            matches.OfType<System.Text.Json.Nodes.JsonObject>()
                .Where(m => m["kind"]?.GetValue<string>() is { } k && k.EndsWith("Action", StringComparison.Ordinal))
                .ToList();
        if (actions.Count == 0) return;
        // map uses takes exact names: every action found by its own name, never the pattern (Get* finds nothing there).
        var names =
            actions.Select(a => a["name"]?.GetValue<string>()).OfType<string>().Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToList();
        if (names.Count == 0) names = [name];
        var route = CallersRoute(names, projectRoot, modulesFolder);
        result["callers"] = route.StartsWith("oml map uses", StringComparison.Ordinal)
            ? route + "; do not read flows one by one."
            : "Who calls it: " + route + ". Do not read flows one by one.";
    }

    // The call that lists who calls these elements: oml map uses on the project's map when it is built (a project.json
    // in the map store, not only the .oml/map.json that oml create writes ahead), else the map build to run first. The
    // build names a valid map name (MapBuild's 1-40 lower-case letters, digits and hyphens) and a modules folder that
    // works from the current folder; --project is always given, so the call works from anywhere.
    public static string CallersRoute(IReadOnlyList<string> names, string? projectRoot, string? modulesFolder = null)
    {
        var target = names.Count == 1 ? names[0] : "<Name>";
        var each = names.Count == 1 ? "" : $" (one call per name: {string.Join(", ", names)})";
        string? project = null;
        var pointer = projectRoot is null ? null : Path.Combine(projectRoot, ".oml", "map.json");
        try
        {
            if (pointer is not null && File.Exists(pointer))
                project = JsonText.TryParse(File.ReadAllText(pointer))?["project"]?.GetValue<string>();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { } // map pointer is optional
        if (project is not null && File.Exists(Path.Combine(MapBuild.Root, project, "project.json")))
            return $"oml map uses {target} --project {project}{each} lists every flow and node that calls it";
        var folder =
            projectRoot is not null && Path.Combine(projectRoot, "modules") is var m && Directory.Exists(m) ? m
            : modulesFolder;
        project ??=
            MapName(
                projectRoot
                    ?? (folder is null ? null
                    : Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))
                        .Equals("modules", StringComparison.OrdinalIgnoreCase)
                        ? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder)) : folder));
        var here = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.CurrentDirectory));
        // Away from the project folder (a subfolder, or outside it): the whole path, which works from anywhere.
        var away =
            projectRoot is not null
            && !string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot)),
                here,
                StringComparison.OrdinalIgnoreCase);
        var shown = folder is null ? "<folder of the modules>"
            : !away && Path.GetRelativePath(here, folder) is var rel && !rel.StartsWith("..", StringComparison.Ordinal)
                && !Path.IsPathRooted(rel) ? Quote(rel) : Quote(Path.GetFullPath(folder));
        var where = away ? $", best run in {projectRoot}, which then remembers the project" : "";
        return $"build the project map once (a write{where}), then ask it: oml map build {project} --in {shown}, then oml map uses {target} --project {project}{each}";
    }

    // A map name from a folder name: lower case, other characters as hyphens, at most 40 (map build refuses the rest).
    static string MapName(string? folder)
    {
        var raw = folder is null ? "" : Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)).ToLowerInvariant();
        var name = System.Text.RegularExpressions.Regex.Replace(raw, "[^a-z0-9]+", "-").Trim('-');
        if (name.Length > 40) name = name[..40].TrimEnd('-');
        return name.Length > 0 ? name : "project";
    }

    static readonly string[] Sources = ["this module", "referenced", "producer file"];

    static IEnumerable<string> Files(string path)
    {
        var full = Path.GetFullPath(path);
        if (File.Exists(full)) return new[] { full };
        if (Directory.Exists(full))
            return Directory.EnumerateFiles(full, "*.oml", SearchOption.AllDirectories)
                .Order(StringComparer.OrdinalIgnoreCase);
        throw new CliError($"Not found: {full}", 2);
    }

    static string Kind(object element) => element is IObjectSignature o
        ? o.GetInterface().Name[1..]
            .Replace("Signature", "") is "MobileScreen" or "WebScreen" or "MobileBlock" or "WebBlock" ? Describe.Kind(o)
            : o.GetInterface().Name[1..].Replace("Signature", "")
        : element.GetType().Name;

    static string Quote(string s) => s.Contains(' ') ? "\"" + s + "\"" : s;

    // A text field of a row (an anonymous object), "" when it has none.
    static string Field(object row, string name) => row.GetType().GetProperty(name)?.GetValue(row) as string ?? "";

    static object Row(IESpace m, string owner, object element, string source, string file, bool nested = false)
    {
        var kind = Kind(element);
        // A nested element (below the top level) gets its whole path; a body getter that a kind does not implement is
        // no row part.
        object? Read(string property)
        {
            if (!nested) return Reflect.Get(element, property);
            try { return Reflect.Property(element, property)?.GetValue(element); }
            catch (System.Reflection.TargetInvocationException e) when (e.InnerException is NotImplementedException
                or NotSupportedException)
            { return null; }
        }
        object? Params(string property) => Read(property) is System.Collections.IEnumerable list
            ? list.Cast<object>()
                .Select(
                    p =>
                        new
                        {
                            name = Model.NameOf(p),
                            type = Model.Describe(
                            m, Reflect.Get(p, "DataType") as OutSystems.Model.Types.ITypeSignature)
                        }).ToArray()
            : null;
        return new
        {
            module = owner,
            name = Model.NameOf(element),
            qualified = $"{owner}.{Model.NameOf(element)}",
            path = element is IObjectSignature target
                ? (nested && ElementPaths.FullPath(m, target) is { } full && ElementPaths.Exact(m, full, target) ? full
                : ElementPaths.PathTo(m, target)) : null, // what describe, tree and edits accept
            kind,
            isPublic = source == "referenced" ? null : Reflect.Get(element, "Public") as bool?, // a reference proxy is never public itself
            inputs = Params("InputParameters"),
            outputs = Params("OutputParameters"),
            source,
            file,
        };
    }
}
