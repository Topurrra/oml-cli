using OmlSearch.Adapters.OutSystems;
using OmlSearch.Index;
using OmlSearch.Models;
using OmlSearch.Text;

namespace OmlCli.Shared.Search;

// The text helpers of oml's search (`oml doc --search`, `oml spec --search`, `oml doc warning`, `oml find --text`,
// memory recall). The engine itself is the user's OmlSearch (src\OmlSearch, vendored: BM25F, Block-Max WAND, proximity,
// SymSpell, memory-mapped OML2 segments) with its OutSystems domain pack (synonyms, glossary, kind ranks); this file
// only keeps the names the rest of oml uses for the normalization, so the words of a query and of a text are cut the
// same way everywhere. The launcher (doc search) and Core (module search) both use it.
// A document under construction: the corpus builders (doc sections, module elements, memory records) fill its fields
// one by one, and ToDocument() gives the engine's immutable SearchDocument. Kind and Open are always set, as the
// engine's defaults ("doc", "") would hide a forgotten one.
sealed class SearchDoc
{
    public required string Id, Kind, Title, Open;
    public string Keys = "";       // second field: keys, ids, related keys (module search: the description)
    public string Body = "";       // third field: the text (module search: expressions, SQL, labels)
    public string Shown = "";      // snippet text when set: shown to users, never scored (a command's description)
    public string[] Names = [];    // exact names: a query equal to one of them (or to the title) gets the exact boost
    public string? Parent { get; set; } // the section a table row belongs to
    public bool TitleIsName { get; set; } = true; // false: the title is not an exact name (a glossary entry)

    public SearchDocument ToDocument(string? id = null) => new()
    {
        Id = id ?? Id,
        Kind = Kind,
        Title = Title,
        Open = Open,
        Keys = Keys,
        Body = Body,
        Shown = Shown,
        Names = Names,
        Parent = Parent,
        TitleIsName = TitleIsName,
    };

    public static List<SearchDocument> All(IEnumerable<SearchDoc> docs) => docs.Select(d => d.ToDocument()).ToList();
}

static class SearchEngineExtensions
{
    // A search by words: what every oml command that searches calls. The engines are built with
    // SearchText.WordsOnly(options) (ParseOperators off), so the words of a query are words, never the engine's
    // operators.
    public static SearchResult Ask(
        this ISearchEngine engine, string query, int top = 10, Func<SearchDocument, bool>? filter = null) =>
        engine.Search(query, top, filter);

    public static double CoverageOf(this ISearchEngine engine, SearchDocument doc, string query) =>
        engine.Coverage(doc, query);
}

static class SearchText
{
    // The words of the synonym groups, for `oml doc --search-verify`.
    public static IEnumerable<string> SynonymWords() =>
        OutSystemsDomainPack.Instance.SynonymGroups.SelectMany(g => g).Distinct();

    // Letters and digits only, lower case: the form exact matches compare.
    public static string Norm(string s) => TextAnalyzer.Norm(s);
    public static IEnumerable<string> Words(string text) => TextAnalyzer.Words(text);
    public static List<string> Parts(string word) => TextAnalyzer.Parts(word);
    public static List<string> Terms(string text, bool normalize = true) => TextAnalyzer.Terms(text, normalize);
    public static List<(string Raw, string Term)> Tokens(string text, bool normalize = true) =>
        TextAnalyzer.Tokens(text, normalize);
    public static bool IsStopWord(string word) => TextAnalyzer.IsStopWord(word);
    public static string Stem(string w) => TextAnalyzer.Stem(w);
    public static int Distance(string a, string b, int max = int.MaxValue) => TextAnalyzer.Distance(a, b, max);
    public static string Snippet(
        string body,
        IReadOnlyCollection<string> terms,
        bool normalize,
        int max = int.MaxValue) => TextAnalyzer.Snippet(body, terms, normalize, max);

    // oml's searches take words, as they always did: the engine's own operators (a "phrase", -term to exclude, kind:x
    // tag:x id:x filters, prefix*) are not part of any oml command, so every options object oml searches with turns
    // them off (a title such as "oml dashboard --change" used as a query would exclude itself). A hyphen inside a word
    // (z-index) was never touched.
    public static SearchOptions WordsOnly(SearchOptions options) => options with { ParseOperators = false };
}

// The words of a set of documents (as typed, lower case, with the term each stands for and how often it occurs), for
// the stemmer's merges in `oml doc --search-stems`. The engine's analyzed query (SearchResult.Analyzed, AnalyzeQuery)
// gives the terms of one query, but not the merges across a whole corpus, so this stays.
sealed class SearchVocabulary
{
    readonly Dictionary<string, string> words = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> counts = new(StringComparer.Ordinal);

    public SearchVocabulary(IEnumerable<SearchDocument> docs, bool normalize = true)
    {
        foreach (var doc in docs)
            foreach (var field in new[] { doc.Title, doc.Keys, doc.Body })
                foreach (var (raw, term) in SearchText.Tokens(field, normalize))
                {
                    words.TryAdd(raw, term);
                    counts[raw] = counts.GetValueOrDefault(raw) + 1;
                }
    }

    // Stems that several different words share, each word with its count: the stemmer's merges, for a person to review
    // (tests/search-stems.txt). Words seen fewer than `min` times, and plain letters or digits, are left out.
    public IEnumerable<(string Term, string[] Words)> Merges(int min) =>
        words.Where(w => counts[w.Key] >= min && w.Key.All(char.IsAsciiLetterLower))
            .GroupBy(w => w.Value).Where(g => g.Count() > 1).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (g.Key, g.Select(w => $"{w.Key} {counts[w.Key]}").Order(StringComparer.Ordinal).ToArray()));
}
