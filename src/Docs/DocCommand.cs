using System.Text;
using System.Text.RegularExpressions;
using OmlCli.Shared.Checks;
using OmlCli.Shared.Search;
using OmlCli.Skills;
using OmlCli.Specs;

namespace OmlCli.Docs;

// `oml doc [<topic>[#section]]` and `oml doc warning <id | title words>`: the knowledge files in skill/reference,
// embedded at build time as OmlCli.doc.<topic>.md; `oml doc read <file>`: a document as Markdown (DocRead). Runs in the
// launcher, so it works without Service Studio.
static class DocCommand
{
    const string Prefix = "OmlCli.doc.";
    const string DocUsage =
        "Usage: oml doc [<topic>[#section]]   (no topic lists the topics)\n       oml doc commands[#<section>]   (the command reference: its sections, or one section)\n       oml doc --search \"<words>\" [--top N] [--explain] [--in <folder> | --library]   (ranked search of the topics, spec keys, recipes, warnings and commands; --in: a folder of .md files and documents; --library: the OutSystems 11 docs; without them it also searches the folders of docs.folders)\n       oml doc recipes [<name>]   (the spec recipes of skill/recipes: no name lists them with what each builds and its path; a name prints the recipe; oml recipes is the same)\n       oml doc open \"<note | [[Note#Heading]]>\"   (a note of docs.folders, or one section of it; lists its [[links]])\n       oml doc read <file> [--lines FIRST:LAST] [--out <file.md> [--force]] [--assets <folder>] [--format <fmt>] [--anydoc-compat] [--hidden] [--formulas] [--no-front-matter] [--full]   (a document as Markdown: docx, doc, xlsx, xls, xlsb, pptx, ppt, odt, ods, odp, rtf, epub, pdf, html, eml, msg, csv, tsv, md, txt)";
    const string WarnUsage =
        "Usage: oml doc warning <id | title words>   (for example: oml doc warning NoErrorHandlingInFlow, oml doc warning security warning)";

    // The knowledge files, plus `rules`: skill/rules.md, embedded once as OmlCli.rules.md (the dashboard shows it too).
    internal static List<string> Topics() => typeof(DocCommand).Assembly.GetManifestResourceNames()
        .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".md", StringComparison.Ordinal))
            .Select(n => n[Prefix.Length..^3]).Append("rules").Order(StringComparer.Ordinal).ToList();

    internal static string Text(string topic) =>
        SpecDocs.Resource(topic == "rules" ? "OmlCli.rules.md" : Prefix + topic + ".md");

    static int Fail(string message) { Console.Error.WriteLine(message); return 2; }

    public static int Run(string[] args) => args switch
    {
        [] => List(),
        ["--help" or "-h"] => Help(DocUsage),
        ["--search", .. var rest] => DocSearch.Run(rest, specOnly: false),
        ["read", .. var rest] => DocRead.Run(rest),
        ["open", .. var rest] => DocNotes.Open(rest),
        ["recipes", .. var rest] => RecipesCommand.Run(rest, OmlCli.Shared.Terminal.TerminalOutput.ForceJson),
        ["library", .. var rest] => Library.Run(rest),
        ["warning", .. var rest] when rest.Length > 0 => Warn(rest),
        ["--search-verify"] => DocSearch.Verify(),
        ["--search-bench", .. var rest] => DocSearch.Bench(rest),
        ["--search-list"] => DocSearch.List(),
        ["--search-terms", .. var rest] => DocSearch.Terms(rest),
        ["--search-stems", .. var rest] => DocSearch.Stems(rest),
        [var topic] => Show(topic),
        _ => Fail(DocUsage),
    };

    static int Help(string usage) { Console.WriteLine(usage); return 0; }

    static int List()
    {
        foreach (var topic in Topics()) Console.WriteLine($"{topic}  -  {Summary(Text(topic))}");
        var company = CompanySkills.Installed();
        if (company.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Skills (oml skills; they override OutSystems best practices, never rules):");
            foreach (var (name, file) in company) Console.WriteLine(
                $"{name}  -  {CompanySkills.Header(File.ReadAllText(file))!.Value.Description}");
        }
        Console.WriteLine();
        Console.WriteLine(
            "Frontend skills (UI design rules and UI workflows for OutSystems): oml doc frontend lists them; oml doc <name> prints one.");
        Console.WriteLine(
            "oml doc <topic> prints one topic; oml doc <topic>#<section> prints one section (oml doc ui-reactive#forms).");
        Console.WriteLine(
            "oml doc commands lists the sections of the command reference; oml doc commands#<section> prints one (oml doc commands#memory).");
        Console.WriteLine("oml doc recipes lists the spec recipes (skill/recipes); oml doc recipes <name> prints one.");
        Console.WriteLine("oml doc warning <id> prints the cause and fix of one validation message.");
        Console.WriteLine(
            "oml doc --search \"<words>\" finds the section, spec key, recipe or warning that answers a question.");
        Console.WriteLine(
            "oml doc read <file> prints a Word, Excel, PowerPoint, OpenDocument, RTF, EPUB, PDF (text layer), HTML, email, CSV or text file as Markdown.");
        return 0;
    }

    // First sentence of the first paragraph under the title.
    static string Summary(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#')) ?? "";
        var end = line.IndexOf(". ", StringComparison.Ordinal);
        return end < 0 ? line : line[..(end + 1)];
    }

    static int Show(string query)
    {
        var hash = query.IndexOf('#');
        var (name, section) = hash < 0 ? (query, null) : (query[..hash], query[(hash + 1)..]);
        if (name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
        if (name.Equals(Commands, StringComparison.OrdinalIgnoreCase)) return ShowCommands(section);
        // A skill (oml skills): its names never clash with a topic.
        if (CompanySkills.Installed().TryGetValue(name, out var skill))
        {
            var body = CompanySkills.Text(skill);
            if (string.IsNullOrWhiteSpace(section)) { Console.WriteLine(body); return 0; }
            return ShowSection(name, body, section);
        }
        // A frontend skill (skill/frontend): `frontend`, `<skill>` or `<skill>/<file>`. Exact names only.
        if (FrontendSkills.Text(name) is { } frontend)
        {
            if (string.IsNullOrWhiteSpace(section)) { Console.WriteLine(frontend); return 0; }
            return ShowSection(name, frontend, section);
        }
        var topics = Topics();
        var q = SpecDocs.Norm(name);
        var matches = topics.Where(t => SpecDocs.Norm(t) == q).ToList();
        if (matches.Count == 0 && q.Length >= 3)
            matches = topics.Where(t => SpecDocs.Norm(t).StartsWith(q, StringComparison.Ordinal)).ToList();
        if (matches.Count != 1)
        {
            var close = matches.Count > 1 ? matches : Closest(topics.Concat(FrontendSkills.All()), q);
            return Fail(
                $"Unknown doc topic '{name}'. Closest: {string.Join(", ", close)}. Run 'oml doc' for the list.");
        }
        var text = Text(matches[0]).TrimEnd();
        if (string.IsNullOrWhiteSpace(section)) { Console.WriteLine(text); return 0; }
        return ShowSection(matches[0], text, section);
    }

    // `oml doc commands[#section]`: skill/reference/commands.md, about 47k tokens. It is not a topic: no section gives
    // the list of sections instead of the whole file, and the search index leaves it out (oml --help lines are
    // entries).
    const string Commands = "commands";

    static int ShowCommands(string? section)
    {
        var text = SpecDocs.Resource("OmlCli.commands.md").TrimEnd();
        if (!string.IsNullOrWhiteSpace(section)) return ShowSection(Commands, text, section);
        Console.WriteLine(
            "The command reference is too long to print whole. Print one section: oml doc commands#<section>. Usage of one command: oml <command> --help.");
        Console.WriteLine("Sections: " + string.Join(", ", Headings(text).Select(h => SpecDocs.Slug(h.Title))));
        return 0;
    }

    static List<(int Index, int Level, string Title)> Headings(string[] lines)
    {
        var headings = new List<(int Index, int Level, string Title)>();
        var fence = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal)) fence = !fence;
            if (!fence && Regex.Match(lines[i], @"^(#{2,6}) (.+?)\s*$") is { Success: true } m)
                headings.Add((i, m.Groups[1].Length, m.Groups[2].Value));
        }
        return headings;
    }

    static List<(int Index, int Level, string Title)> Headings(string text) => Headings(text.Split('\n'));

    static List<string> Closest(IEnumerable<string> names, string q) =>
        names.Select(
            n =>
                (
                    n,
                    d: SpecDocs.Norm(n).Contains(q) || q.Contains(SpecDocs.Norm(n)) ? 0
                        : SpecDocs.Distance(SpecDocs.Norm(n), q)))
            .OrderBy(x => x.d).ThenBy(x => x.n.Length).Take(3).Select(x => x.n).ToList();

    // A section runs from its heading to the next heading of the same or a higher level.
    static int ShowSection(string topic, string text, string query)
    {
        var lines = text.Split('\n');
        var headings = Headings(lines);
        var q = SpecDocs.Norm(query);
        var found =
            headings.Where(
                h =>
                    SpecDocs.Norm(h.Title) == q
                    || string.Equals(SpecDocs.Slug(h.Title), query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (found.Count == 0 && q.Length >= 3)
            found = headings.Where(h => SpecDocs.Norm(h.Title).StartsWith(q, StringComparison.Ordinal)).ToList();
        if (found.Count == 0 && q.Length >= 3) found = headings.Where(h => SpecDocs.Norm(h.Title).Contains(q)).ToList();
        if (found.Count == 0)
            return Fail(
                $"No section '{query}' in {topic}. Sections: {string.Join(", ", headings.Select(h => SpecDocs.Slug(h.Title)))}.");
        if (found.Count > 1)
            return Fail(
                $"Section '{query}' matches several sections of {topic}: {string.Join(", ", found.Select(h => SpecDocs.Slug(h.Title)))}. Use one of them.");
        var start = found[0];
        var end = headings.FirstOrDefault(h => h.Index > start.Index && h.Level <= start.Level).Index;
        if (end <= start.Index) end = lines.Length;
        Console.WriteLine(string.Join("\n", lines[start.Index..end]).TrimEnd());
        return 0;
    }

    public static int Warn(string[] args)
    {
        if (args is ["--help" or "-h"]) return Help(WarnUsage);
        // --catalog [<prefix>] lists the verification ids oml knows (its own catalog, not the docs).
        if (args is ["--catalog", ..])
        {
            var prefix = args.Length > 1 ? args[1] : null;
            var real = VerifyCatalog.Matching(prefix);
            if (real.Length == 0) { Console.Error.WriteLine("No verification ids match."); return 2; }
            Console.WriteLine(
                $"Verification ids ({real.Length}); a prefix narrows the list (oml doc warning --catalog Entity_):");
            foreach (var id in real) Console.WriteLine(id);
            return 0;
        }
        if (args is [var option, ..] && option.StartsWith("--", StringComparison.Ordinal)) return Fail(WarnUsage);
        var query = string.Join(" ", args).Trim().Trim('`');
        if (query.Length == 0) return Fail(WarnUsage);
        var rows = WarningTable.Rows;
        var found = rows.Where(r => r.Ids.Any(i => i.Equals(query, StringComparison.OrdinalIgnoreCase))).ToList();
        if (found.Count == 0)
        {
            var words = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            found =
                rows.Where(
                    r =>
                        words.All(
                            w =>
                                (r.Title + " " + string.Join(" ", r.Ids))
                                    .Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
        }
        if (found.Count == 0)
        {
            // An `oml check` rule id (query-in-loop): a check finding is not a validation message; its own text
            // answers.
            if (CheckCatalog.All.FirstOrDefault(
                r => r.Id.Equals(query, StringComparison.OrdinalIgnoreCase)) is { } rule)
            {
                Console.WriteLine($"## {rule.Id} (oml check rule: {rule.Severity}, {rule.Category})");
                Console.WriteLine();
                Console.WriteLine($"{rule.Title}. {rule.Detail}");
                Console.WriteLine();
                Console.WriteLine("Fix: " + rule.Fix);
                if (rule.AiMentorName.Length > 0) Console.WriteLine($"AI Mentor names it \"{rule.AiMentorName}\".");
                return 0;
            }
            if (VerifyCatalog.IsKnown(query))
            {
                Console.WriteLine($"## {query}");
                Console.WriteLine();
                Console.WriteLine(
                    "This is a verification message id the IDE can emit. oml ships no fix text for it: the message text lives in the platform's resources. " +
                                  "It is in oml's catalog of real ids, so you can rely on it being one the IDE can emit. See `oml doc warning --catalog` for the list.");
                return 0;
            }

            // Rank the rows with the search engine (ids, titles, causes and fixes; typos and synonyms). A row is close
            // only when it holds at least half of the query's own words (or their typo fixes); otherwise say so.
            var index = DocSearch.Index;
            var close = index.Ask(query, 5, d => d.Kind == "warning" && d.Names.Length > 0).Hits
                .Where(h => index.CoverageOf(h.Document, query) >= 0.5).Select(h => h.Document.Names[0]).ToList();
            return Fail(close.Count == 0
                ? $"No validation message matches '{query}', and none is a close match. Full list: oml doc warnings."
                : $"No validation message matches '{query}'. Closest: {string.Join(", ", close)}. Full list: oml doc warnings.");
        }
        var sb = new StringBuilder();
        foreach (var group in found.GroupBy(r => r.Section))
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.AppendLine("## " + group.Key).AppendLine("| Id | Title | Cause | Fix |").AppendLine("|---|---|---|---|");
            foreach (var r in group) sb.AppendLine(r.Line);
        }
        Console.Write(sb.ToString());
        return 0;
    }
}
