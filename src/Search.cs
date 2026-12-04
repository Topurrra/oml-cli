using OmlSearch.Adapters.OutSystems;
using OmlSearch.Domain;
using OmlSearch.Index;
using OmlSearch.Models;
using OmlSearch.Text;

namespace OmlCli;

// The text helpers of oml's search (`oml doc --search`, `oml spec --search`, `oml doc warning`, `oml find --text`, memory
// recall). The engine itself is the user's OmlSearch (src\OmlSearch, vendored: BM25F, Block-Max WAND, proximity, SymSpell,
// memory-mapped OML2 segments) with its OutSystems domain pack (synonyms, glossary, kind ranks); this file only keeps the
// names the rest of oml uses for the normalization, so the words of a query and of a text are cut the same way everywhere.
// Compiled into the launcher and into Core (module search).
// A document under construction: the corpus builders (doc sections, module elements, memory records) fill its fields one by
// one, and ToDocument() gives the engine's immutable SearchDocument. Kind and Open are always set, as the engine's defaults
// ("doc", "") would hide a forgotten one.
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
        Id = id ?? Id, Kind = Kind, Title = Title, Open = Open, Keys = Keys, Body = Body, Shown = Shown, Names = Names, Parent = Parent, TitleIsName = TitleIsName,
    };

    public static List<SearchDocument> All(IEnumerable<SearchDoc> docs) => docs.Select(d => d.ToDocument()).ToList();
}

static class SearchEngineExtensions
{
    // A search by words (SearchText.Plain): what every oml command that searches calls.
    public static SearchResult Ask(this ISearchEngine engine, string query, int top = 10, Func<SearchDocument, bool>? filter = null) =>
        engine.Search(SearchText.Plain(query), top, filter);

    public static double CoverageOf(this ISearchEngine engine, SearchDocument doc, string query) => engine.Coverage(doc, SearchText.Plain(query));
}

static class SearchText
{
    // The words of the synonym groups, for `oml doc --search-verify`.
    public static IEnumerable<string> SynonymWords() => OutSystemsDomainPack.Instance.SynonymGroups.SelectMany(g => g).Distinct();

    // Letters and digits only, lower case: the form exact matches compare.
    public static string Norm(string s) => TextAnalyzer.Norm(s);
    public static IEnumerable<string> Words(string text) => TextAnalyzer.Words(text);
    public static List<string> Parts(string word) => TextAnalyzer.Parts(word);
    public static List<string> Terms(string text, bool normalize = true) => TextAnalyzer.Terms(text, normalize);
    public static List<(string Raw, string Term)> Tokens(string text, bool normalize = true) => TextAnalyzer.Tokens(text, normalize);
    public static bool IsStopWord(string word) => TextAnalyzer.IsStopWord(word);
    public static string Stem(string w) => TextAnalyzer.Stem(w);
    public static int Distance(string a, string b, int max = int.MaxValue) => TextAnalyzer.Distance(a, b, max);
    public static string Snippet(string body, IReadOnlyCollection<string> terms, bool normalize, int max = int.MaxValue) => TextAnalyzer.Snippet(body, terms, normalize, max);

    static readonly CompiledDomainPack Pack = new(OutSystemsDomainPack.Instance);

    // oml's searches take words, as they always did: the engine's own operators (a "phrase", -term to exclude, kind:x tag:x id:x
    // filters, prefix*) are not part of any oml command. A leading '-' ("--change" in a title), a quote or a trailing '*' in a
    // question would silently exclude, require or cut documents, so each is read as the plain word it was before the engine
    // had them. A hyphen inside a word (z-index) is not touched.
    public static string Plain(string query)
    {
        if (query.IndexOfAny(['"', '-', '*', ':']) < 0) return query;
        var tokens = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(t =>
        {
            t = t.Replace("\"", "").TrimStart('-').TrimEnd('*');
            var colon = t.IndexOf(':');
            return colon > 0 && t[..colon].ToLowerInvariant() is "kind" or "tag" or "id" ? t.Replace(':', ' ') : t;
        });
        return string.Join(' ', tokens.Where(t => t.Length > 0));
    }

    // The other words of a word's synonym groups (both normalized), or none.
    public static string[] SynonymsOf(string term) => Pack.SynonymsOf(term);

    // The weighted terms a query searches: its own terms (1), typo fixes for the words the vocabulary lacks (when one is given),
    // synonyms of both and concept links (lower weights). The engine does this inside a search and does not expose it; this
    // is the same rule for the places that show or use the terms (`oml doc --search-terms`, the snippets of `oml find --text`).
    public static Dictionary<string, double> QueryTerms(string query, SearchOptions options, SearchVocabulary? vocabulary = null)
    {
        var weights = new Dictionary<string, double>(StringComparer.Ordinal);
        void Add(string t, double w) { if (w > weights.GetValueOrDefault(t)) weights[t] = w; }
        var own = new List<string>();
        foreach (var (raw, term) in Tokens(query, options.Normalize).DistinctBy(t => t.Term).Take(64))
        {
            own.Add(term);
            Add(term, 1);
            // A word of the synonym map is a known word (modal), not a typo, even when the vocabulary lacks it.
            if (options.Typos && vocabulary is not null && !vocabulary.Terms.Contains(term) && raw.Length >= 4 && raw.All(char.IsLetter) && SynonymsOf(term).Length == 0)
                foreach (var fix in vocabulary.Corrections(raw)) Add(fix, options.TypoWeight);
        }
        if (options.Synonyms)
            foreach (var (t, w) in weights.ToList())
                foreach (var syn in SynonymsOf(t)) Add(syn, w * options.SynonymWeight);
        if (options.ConceptWeight > 0)
        {
            var have = own.ToHashSet(StringComparer.Ordinal);
            foreach (var (when, add) in Pack.Concepts.Where(c => c.When.Length >= options.ConceptMinWords && c.When.All(have.Contains)))
                foreach (var t in add) Add(t, options.ConceptWeight);
        }
        return weights;
    }
}

// The words of a set of documents (as typed, lower case, with the term each stands for and how often it occurs): what the
// engine keeps inside its segment for typo fixes, rebuilt here for the maintainer views (typo fixes in `--search-terms`,
// the stemmer's merges in `--search-stems`).
sealed class SearchVocabulary
{
    readonly Dictionary<string, string> words = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> counts = new(StringComparer.Ordinal);
    public HashSet<string> Terms { get; } = new(StringComparer.Ordinal);

    public SearchVocabulary(IEnumerable<SearchDocument> docs, bool normalize = true)
    {
        foreach (var doc in docs)
            foreach (var field in new[] { doc.Title, doc.Keys, doc.Body })
                foreach (var (raw, term) in SearchText.Tokens(field, normalize))
                {
                    words.TryAdd(raw, term);
                    counts[raw] = counts.GetValueOrDefault(raw) + 1;
                    Terms.Add(term);
                }
    }

    // The terms of the words within one edit of the word as typed, compared before stemming (two edits for words of 8 letters
    // or more); the closest, at most three.
    public IEnumerable<string> Corrections(string raw)
    {
        var max = raw.Length >= 8 ? 2 : 1;
        return words.Keys.Where(k => k.Length >= 3 && Math.Abs(k.Length - raw.Length) <= max && k.All(char.IsLetter))
            .Select(k => (term: words[k], d: SearchText.Distance(k, raw, max), n: counts[k])).Where(x => x.d <= max)
            .GroupBy(x => x.term).Select(g => (term: g.Key, d: g.Min(x => x.d), n: g.Sum(x => x.n)))
            .OrderBy(x => x.d).ThenByDescending(x => x.n).ThenBy(x => x.term, StringComparer.Ordinal).Take(3).Select(x => x.term);
    }

    // Stems that several different words share, each word with its count: the stemmer's merges, for a person to review
    // (tests/search-stems.txt). Words seen fewer than `min` times, and plain letters or digits, are left out.
    public IEnumerable<(string Term, string[] Words)> Merges(int min) =>
        words.Where(w => counts[w.Key] >= min && w.Key.All(char.IsAsciiLetterLower))
            .GroupBy(w => w.Value).Where(g => g.Count() > 1).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (g.Key, g.Select(w => $"{w.Key} {counts[w.Key]}").Order(StringComparer.Ordinal).ToArray()));
}
