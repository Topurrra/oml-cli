using System.Text.Json.Nodes;

namespace OmlCli.Studio;

static partial class StudioBridge
{
    // The names close to a word, every one of them, closest first: a near spelling (at most a third of the word's
    // letters changed, at least 2), by edit distance; then a name that contains the word; then a name the word
    // contains, each by how many letters they differ in length. So a short name inside a misspelt one (OML in
    // oml222thme) never comes before the near spelling (Oml222Theme), and a next that runs the first name asks about
    // the right one. Ties: the longer shared start, then the name. A name equal to the word (in any case) is first;
    // callers that look for another name leave it out.
    internal static string[] Closest(string word, IEnumerable<string> names)
    {
        var w = word.Trim().ToLowerInvariant();
        if (w.Length == 0) return [];
        var near = Math.Max(2, w.Length / 3);
        return names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(n =>
            {
                var l = n.Trim().ToLowerInvariant();
                var d = EditDistance(w, l);
                var tier =
                    d <= near ? 0 : l.Contains(w, StringComparison.Ordinal) ? 1
                    : w.Contains(l, StringComparison.Ordinal) ? 2 : 3;
                var shared = 0;
                while (shared < w.Length && shared < l.Length && w[shared] == l[shared]) shared++;
                return (Name: n, Tier: tier, Score: tier == 0 ? d : Math.Abs(l.Length - w.Length), Shared: shared);
            })
            .Where(x => x.Tier < 3)
            .OrderBy(x => x.Tier).ThenBy(x => x.Score).ThenByDescending(x => x.Shared)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Name).ToArray();
    }

    static int EditDistance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var previous = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var current = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), previous + (a[i - 1] == b[j - 1] ? 0 : 1));
                previous = current;
            }
        }
        return row[b.Length];
    }

    // The add-on's "Close matches: A, B." sentence (its own list of names that contain the word).
    static readonly System.Text.RegularExpressions.Regex CloseMatchesSentence =
        new(@"\s*Close matches: ([^.]*)\.", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    static System.Text.RegularExpressions.Regex CloseMatches() => CloseMatchesSentence;

    // The add-on's messages are written for its MCP clients and name its tools; a person or agent at oml's command line
    // runs oml commands. Each sentence that names a tool is said as the oml command that does the same (the add-on's
    // own words for MCP clients stay as they are), and the add-on's "Close matches" list is put in the closest-first
    // order of Closest, so the first name is the likeliest one, as in oml's own messages.
    static readonly (string Tool, string Oml)[] AddinWords =
    [
        (
            "Service Studio's listOpenModules gives the current ones.",
            "the module's name works instead (oml studio tabs lists the open modules by name)."),
        ("Service Studio's listOpenModules lists it", "oml studio tabs lists it"),
        (" listModules lists the modules there.", " oml studio modules lists the modules there."),
        (" listModules lists them.", " oml studio modules lists them."),
        (
            "check its application (listModules) and moveModule it there",
            "check its application (oml studio modules) and move it there in Service Studio"),
        ("Call closeModule on ", "Run oml studio close "),
        // An element no module exposes (the add-on words it for each caller, its MCP tools by name): oml's commands
        // instead. oml has no way to ask about a part, so that clause goes.
        (
            "searchPublicElements (oml studio search) finds names that are close.",
            "oml studio search finds names that are close."),
        ("searchPublicElements finds names that are close.", "oml studio search finds names that are close."),
        ("; getElementConsumers takes the entity as element and the record, attribute or action as part).", ")."),
        (
            "the server's module-level consumer list (getConsumers) has none",
            "the server's module-level consumer list (oml studio consumers <Module>) has none"),
        (
            "Call getElementConsumers with element (and part) to search again.",
            "Run the same oml studio command again to search again."),
        (
            "as getElementConsumers gives them for one element",
            "as oml studio consumers <Producer> --element <Name> gives them for one element"),
        ("as getConsumers gives them for one module", "as oml studio consumers <Module> gives them for one module"),
        // layout (an older add-on): its refusal of a --flows name and its sizeNote named its tools.
        ("as getFlowLayout's Path gives them (\"/Customer_CreateOrUpdate\")", "as each flow's path gives them"),
        ("the way layoutFlows places it", "the way a layout places it"),
    ];

    internal static string UserWords(string message)
    {
        foreach (var (tool, oml) in AddinWords) message = message.Replace(tool, oml, StringComparison.Ordinal);
        if (System.Text.RegularExpressions.Regex.Match(
            message, @"No module named (.+?)(?: on [^:]+)?[.:]") is { Success: true } named)
            message = CloseMatches().Replace(message, m =>
            {
                var listed =
                    m.Groups[1].Value.Split(
                        ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var ranked = Closest(named.Groups[1].Value, listed);
                return $" Close matches: {string.Join(", ", ranked.Concat(listed.Except(ranked, StringComparer.OrdinalIgnoreCase)))}.";
            });
        return message;
    }

    // The application's name as the environment spells it (names match in any case), and every application's name.
    static (string? Name, string[] All) FindApp(Client client, string app)
    {
        var page = Page.Of(client.Call("apps", "listApplications", Args()));
        var names = NamesOf(page);
        if (!names.Contains(app, StringComparer.OrdinalIgnoreCase))
            names = NamesOf(FetchedNow(client, "apps", "listApplications", page));
        return (names.FirstOrDefault(n => n.Equals(app, StringComparison.OrdinalIgnoreCase)), names);
    }

    static string[] NamesOf(Page page) => page.Items.Select(x => Text(x, "Name")).Where(n => n.Length > 0).ToArray();

    // A whole list (limit MaxLimit) that oml studio answered from what it keeps (CacheAge above 0) may predate a module
    // or application created since: before a name is called missing, it is read again, fetched now. The same page when
    // it was fetched just now, or when this oml studio takes no refresh.
    static Page FetchedNow(Client client, string verb, string tool, Page kept) =>
        kept.CacheAge is > 0 && client.Takes(tool, "refresh")
            ? Page.Of(client.Call(verb, tool, Args(("refresh", true)))) : kept;

}
