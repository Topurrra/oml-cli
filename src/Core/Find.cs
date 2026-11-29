using System.Text.RegularExpressions;
using OutSystems.Model;

namespace OmlCli;

// "Which module has GetCustomer?": lists every match with its module, so the developer picks the right one
// instead of the agent guessing between modules that use the same name.
static class Finder
{
    public static object Find(string name, string? modulePath, List<string> searchIn)
    {
        var pattern = new Regex("^" + Regex.Escape(name).Replace(@"\*", ".*") + "$", RegexOptions.IgnoreCase);
        var matches = new List<object>();
        var problems = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modules = new HashSet<string>();
        // A whole name that finds nothing (Dispatch when the module has DispatchRpc): the names that start with or contain
        // it, offered as close names, never as matches.
        var exact = !name.Contains('*');
        var close = new List<(string module, string name, string kind, bool starts)>();
        void Near(string owner, object element, string n)
        {
            if (!exact || n.Length == name.Length || n.IndexOf(name, StringComparison.OrdinalIgnoreCase) is var at && at < 0) return;
            close.Add((owner, n, Kind(element), at == 0));
        }
        using var unreadable = new Unreadable();
        void Add(Func<object> row, string owner, object element)
        {
            if (!Unreadable.Try(owner + "." + Model.NameOf(element), () => matches.Add(row()))) return;
            modules.Add(owner);
        }

        if (modulePath is not null)
        {
            var path = Path.GetFullPath(modulePath);
            seen.Add(path);
            using var borrowed = Model.Borrow(path); var m = borrowed.Module;
            var own = ((OutSystems.Model.Applications.IModule)m).Name;
            foreach (var (owner, element) in Unreadable.Try("elements of " + own, () => Refs.All(m).ToArray(), []))
                if (Model.NameOf(element) is { } n && pattern.IsMatch(n))
                    Add(() => Row(m, owner, element, owner == own ? "this module" : "referenced", path), owner, element);
                else if (Model.NameOf(element) is { } other) Near(owner, element, other);
        }

        foreach (var file in searchIn.SelectMany(Files))
        {
            if (!seen.Add(file)) continue;
            try
            {
                using var m = Model.Load(file); // a folder scan: do not keep every file open
                var own = ((OutSystems.Model.Applications.IModule)m).Name;
                foreach (var (owner, element) in Unreadable.Try("elements of " + own, () => Refs.All(m).Where(c => c.owner == own).ToArray(), []))
                    if (Model.NameOf(element) is { } n && pattern.IsMatch(n))
                        Add(() => Row(m, owner, element, "producer file", file), owner, element);
                    else if (Model.NameOf(element) is { } other) Near(owner, element, other);
            }
            catch (Exception e) when (e is CliError or ModelError or InvalidOperationException or IOException or NotSupportedException)
            {
                problems.Add(new { file, error = e.Message });
            }
        }

        var near = matches.Count > 0 ? [] : close.DistinctBy(c => (c.module, c.name, c.kind))
            .OrderBy(c => !c.starts).ThenBy(c => c.name.Length).ThenBy(c => c.name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.module, StringComparer.Ordinal)
            .Take(10).ToList();
        string Where() => string.Join(" ", (modulePath is null ? [] : new[] { Quote(modulePath) }).Concat(searchIn.Select(i => "--in " + Quote(i))));
        var result = System.Text.Json.JsonSerializer.SerializeToNode(new
        {
            name,
            matches,
            hint = modules.Count > 1 ? $"Found in {modules.Count} modules: use the qualified Module.Name in the spec."
                : near.Count > 0 ? $"No element is named {name}; {near.Count} name(s) hold it, first {near[0].module}.{near[0].name} ({near[0].kind})." : null,
            close = near.Count > 0 ? near.Select(c => new { module = c.module, qualified = $"{c.module}.{c.name}", kind = c.kind }).ToArray() : null,
            next = near.Count > 0 ? $"oml find {near[0].name} {Where()}" : null,
            problems,
        })!.AsObject();
        if (unreadable.Items() is { } items) result["unreadable"] = System.Text.Json.JsonSerializer.SerializeToNode(items); // absent, not null, also with --pretty
        return result;
    }

    static IEnumerable<string> Files(string path)
    {
        var full = Path.GetFullPath(path);
        if (File.Exists(full)) return new[] { full };
        if (Directory.Exists(full)) return Directory.EnumerateFiles(full, "*.oml", SearchOption.AllDirectories);
        throw new CliError($"Not found: {full}", 2);
    }

    static string Kind(object element) => element is IObjectSignature o ? o.GetInterface().Name[1..].Replace("Signature", "") : element.GetType().Name;

    static string Quote(string s) => s.Contains(' ') ? "\"" + s + "\"" : s;

    static object Row(IESpace m, string owner, object element, string source, string file)
    {
        var kind = Kind(element);
        object? Params(string property) => Reflect.Get(element, property) is System.Collections.IEnumerable list
            ? list.Cast<object>().Select(p => new { name = Model.NameOf(p), type = Model.Describe(m, Reflect.Get(p, "DataType") as OutSystems.Model.Types.ITypeSignature) }).ToArray()
            : null;
        return new
        {
            module = owner,
            name = Model.NameOf(element),
            qualified = $"{owner}.{Model.NameOf(element)}",
            path = element is IObjectSignature target ? ElementPaths.PathTo(m, target) : null, // what describe, tree and edits accept
            kind,
            isPublic = source == "referenced" ? null : Reflect.Get(element, "Public") as bool?, // a reference proxy is never public itself
            inputs = Params("InputParameters"),
            outputs = Params("OutputParameters"),
            source,
            file,
        };
    }
}
