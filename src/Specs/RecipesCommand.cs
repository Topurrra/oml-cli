using System.Text.Json;
using OmlCli.Docs;

namespace OmlCli.Specs;

// `oml recipes [<name>]` and `oml doc recipes [<name>]`: the spec recipes of skill/recipes, embedded at build time as
// OmlCli.recipes.<name>.jsonc. No name lists them (name, what it builds, path); a name prints the recipe. Runs in the
// launcher, so it works without Service Studio. The search index (DocSearch.Recipes) reads the same resources.
static class RecipesCommand
{
    const string Prefix = "OmlCli.recipes.";
    internal const string Usage =
        "Usage: oml doc recipes [<name>] [--json]   (no name lists the spec recipes of skill/recipes: name, what it builds, path; a name prints that recipe; oml recipes is the same)";

    internal static List<string> Names() => typeof(RecipesCommand).Assembly.GetManifestResourceNames()
        .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".jsonc", StringComparison.Ordinal))
            .Select(n => n[Prefix.Length..^6]).Order(StringComparer.Ordinal).ToList();

    static string Path(string name) => $"skill/recipes/{name}.jsonc";

    // The first sentence of the file's first comment (a sentence may run over several comment lines).
    internal static string Description(string text)
    {
        var header = string.Join(" ", DocSearch.RecipeHeader(text).Split('\n').TakeWhile(l => l.Length > 0));
        var end = header.IndexOf(". ", StringComparison.Ordinal);
        return end < 0 ? header : header[..(end + 1)];
    }

    public static int Run(string[] args, bool json = false)
    {
        if (args.Contains("--json")) { json = true; args = args.Where(a => a != "--json").ToArray(); }
        if (args is ["--help" or "-h"]) { Console.WriteLine(Usage); return 0; }
        if (args.Length > 1 || args.Length == 1 && args[0].StartsWith('-'))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        var names = Names();
        if (args.Length == 0) return List(names, json);
        var q =
            SpecDocs.Norm(
                args[0].EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase) ? args[0][..^6]
                    : System.IO.Path.GetFileNameWithoutExtension(args[0]));
        var found = names.Where(n => SpecDocs.Norm(n) == q).ToList();
        if (found.Count == 0 && q.Length >= 3)
            found = names.Where(n => SpecDocs.Norm(n).StartsWith(q, StringComparison.Ordinal)).ToList();
        if (found.Count == 0 && q.Length >= 3) found = names.Where(n => SpecDocs.Norm(n).Contains(q)).ToList();
        if (found.Count != 1)
        {
            var close = found.Count > 1 ? found
                : names.Select(n => (n, d: SpecDocs.Distance(SpecDocs.Norm(n), q))).OrderBy(x => x.d)
                    .ThenBy(x => x.n.Length).Take(3).Select(x => x.n).ToList();
            Console.Error.WriteLine(
                $"{(found.Count > 1 ? "Several recipes match" : "No recipe named")} '{args[0]}'. Closest: {string.Join(", ", close)}. Run 'oml doc recipes' for the list.");
            return 2;
        }
        Console.WriteLine(SpecDocs.Resource(Prefix + found[0] + ".jsonc").TrimEnd());
        return 0;
    }

    static int List(List<string> names, bool json)
    {
        var rows =
            names.Select(
                n => (name: n, description: Description(SpecDocs.Resource(Prefix + n + ".jsonc")), path: Path(n)))
                    .ToList();
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(rows.Select(r => new { r.name, r.description, r.path })));
            return 0;
        }
        foreach (var r in rows) Console.WriteLine($"{r.name}  -  {r.description}  ({r.path})");
        Console.WriteLine();
        Console.WriteLine(
            "oml doc recipes <name> prints one recipe. Copy it, replace the names, and apply it to a new staged output.");
        return 0;
    }
}
