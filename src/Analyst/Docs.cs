using OmlCli.Specs;
namespace OmlCli.Docs;
static class DocCommand
{
    const string Prefix = "OmlCli.doc.";

    // The knowledge files, plus `rules`: skill/rules.md, embedded once as OmlCli.rules.md (the dashboard shows it too).
    internal static List<string> Topics() => typeof(DocCommand).Assembly.GetManifestResourceNames()
        .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".md", StringComparison.Ordinal))
            .Select(n => n[Prefix.Length..^3]).Append("rules").Order(StringComparer.Ordinal).ToList();

    internal static string Text(string topic) =>
        SpecDocs.Resource(topic == "rules" ? "OmlCli.rules.md" : Prefix + topic + ".md");
    internal static int Run(string[] args)
    {
        if (args is ["--search", .. var query]) return DocSearch.Run(query, false);
        if (args is ["read", .. var read]) return DocRead.Run(read);
        if (args.Length == 0) Console.WriteLine(string.Join(" ", Topics()));
        else if (args.Length == 1 && Topics().Contains(args[0])) Console.WriteLine(Text(args[0]));
        else throw new ArgumentException("Use oml doc to list topics.");
        return 0;
    }
}
