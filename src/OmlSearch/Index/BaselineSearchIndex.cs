using System.Diagnostics;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Text;

namespace OmlSearch.Index;

/// <summary>
/// Phase 0 baseline BM25F search index (clean domain-neutral port of oml-cli's SearchIndex).
/// Kept as the correctness and speed regression oracle for Phases 1 and 2.
/// </summary>
public sealed class BaselineSearchIndex : ISearchEngine
{
    private readonly IReadOnlyList<SearchDocument> _docs;
    private SearchOptions _options;
    private CompiledDomainPack _domain;
    private readonly Dictionary<string, int>[][] _tf;
    private readonly int[][] _length;
    private readonly double[] _average = new double[3];
    private readonly Dictionary<string, List<int>> _postings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _words = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _wordCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<int>> _exact = new(StringComparer.Ordinal);
    private readonly string[] _lowered;

    public BaselineSearchIndex(IReadOnlyList<SearchDocument> docs, SearchOptions? options = null)
    {
        _options = options ?? new SearchOptions();
        _domain = new CompiledDomainPack(_options.DomainPack);

        if (_options.GlossaryDocs && _options.DomainPack.Concepts.Count > 0)
        {
            var targets = docs
                .GroupBy(static d => d.Id, StringComparer.Ordinal)
                .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.Ordinal);
            var glossary = _options.DomainPack.BuildGlossaryDocuments(targets);
            if (glossary.Count > 0)
            {
                var combined = new List<SearchDocument>(docs.Count + glossary.Count);
                combined.AddRange(docs);
                combined.AddRange(glossary);
                _docs = combined;
            }
            else
            {
                _docs = docs;
            }
        }
        else
        {
            _docs = docs;
        }

        _tf = new Dictionary<string, int>[_docs.Count][];
        _length = new int[_docs.Count][];
        _lowered = new string[_docs.Count];

        for (var d = 0; d < _docs.Count; d++)
        {
            var doc = _docs[d];
            var fields = _options.Fields
                ? new[] { doc.Title, doc.Keys, doc.Body }
                : new[] { doc.Title + "\n" + doc.Keys + "\n" + doc.Body, "", "" };

            _tf[d] = new Dictionary<string, int>[3];
            _length[d] = new int[3];

            for (var f = 0; f < 3; f++)
            {
                var tokens = TextAnalyzer.Tokens(fields[f], _options.Normalize);
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var (raw, t) in tokens)
                {
                    counts[t] = counts.GetValueOrDefault(t) + 1;
                    _words.TryAdd(raw, t);
                    _wordCounts[raw] = _wordCounts.GetValueOrDefault(raw) + 1;
                }

                _tf[d][f] = counts;
                _length[d][f] = tokens.Count;
            }

            Link(d);
            if (_options.Substring)
            {
                _lowered[d] = (doc.Title + "\n" + doc.Keys + "\n" + doc.Body + "\n" + string.Join(" ", doc.Names))
                    .ToLowerInvariant();
            }
        }

        for (var f = 0; f < 3; f++)
        {
            _average[f] = _docs.Count == 0 ? 1.0 : Math.Max(1.0, _average[f] / _docs.Count);
        }
    }

    internal BaselineSearchIndex(
        IReadOnlyList<SearchDocument> docs,
        Dictionary<string, int>[][] tf,
        int[][] length,
        Dictionary<string, string> words,
        Dictionary<string, int> wordCounts,
        SearchOptions? options = null)
    {
        _docs = docs;
        _options = options ?? new SearchOptions();
        _domain = new CompiledDomainPack(_options.DomainPack);
        _tf = tf;
        _length = length;
        _lowered = new string[docs.Count];

        foreach (var (k, v) in words) _words[k] = v;
        foreach (var (k, v) in wordCounts) _wordCounts[k] = v;

        for (var d = 0; d < _docs.Count; d++)
        {
            Link(d);
            if (_options.Substring)
            {
                var doc = _docs[d];
                _lowered[d] = (doc.Title + "\n" + doc.Keys + "\n" + doc.Body + "\n" + string.Join(" ", doc.Names))
                    .ToLowerInvariant();
            }
        }

        for (var f = 0; f < 3; f++)
        {
            _average[f] = _docs.Count == 0 ? 1.0 : Math.Max(1.0, _average[f] / _docs.Count);
        }
    }

    public int Count => _docs.Count;
    public SearchOptions Options => _options;

    internal IReadOnlyList<SearchDocument> Docs => _docs;
    internal Dictionary<string, int>[][] Tf => _tf;
    internal int[][] Lengths => _length;
    internal Dictionary<string, string> Words => _words;
    internal Dictionary<string, int> WordCounts => _wordCounts;

    public BaselineSearchIndex WithQueryOptions(SearchOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _domain = new CompiledDomainPack(_options.DomainPack);
        if (_options.Substring)
        {
            for (var d = 0; d < _docs.Count; d++)
            {
                if (_lowered[d] is null)
                {
                    var doc = _docs[d];
                    _lowered[d] = (doc.Title + "\n" + doc.Keys + "\n" + doc.Body + "\n" + string.Join(" ", doc.Names))
                        .ToLowerInvariant();
                }
            }
        }

        return this;
    }

    private void Link(int d)
    {
        for (var f = 0; f < 3; f++)
        {
            _average[f] += _length[d][f];
            foreach (var t in _tf[d][f].Keys)
            {
                if (!_postings.TryGetValue(t, out var list))
                {
                    _postings[t] = list = new List<int>();
                }

                if (list.Count == 0 || list[^1] != d)
                {
                    list.Add(d);
                }
            }
        }

        var doc = _docs[d];
        var candidates = (doc.TitleIsName ? doc.Names.Append(doc.Title) : doc.Names)
            .Select(TextAnalyzer.Norm)
            .Where(static n => n.Length > 0)
            .SelectMany(static n => new[] { n, TextAnalyzer.Stem(n) })
            .Distinct(StringComparer.Ordinal);

        foreach (var name in candidates)
        {
            if (!_exact.TryGetValue(name, out var list))
            {
                _exact[name] = list = new List<int>();
            }

            list.Add(d);
        }
    }

    private List<(string Term, string[] Matches)> Own(string query)
    {
        var own = new List<(string, string[])>();
        foreach (var (raw, term) in TextAnalyzer.Tokens(query, _options.Normalize)
                     .DistinctBy(static t => t.Term).Take(64))
        {
            var typo = _options.Typos
                       && !_postings.ContainsKey(term)
                       && raw.Length >= 4
                       && raw.All(char.IsLetter)
                       && _domain.SynonymsOf(term).Length == 0;
            own.Add((term, typo ? [term, .. Corrections(raw)] : [term]));
        }

        return own;
    }

    public Dictionary<string, double> QueryTerms(string query) =>
        QueryTermsWithConcepts(query).Weights;

    private (List<(string Term, string[] Matches)> Own, Dictionary<string, double> Weights,
        List<string> ConceptAdditions) QueryTermsWithConcepts(string query)
    {
        var weights = new Dictionary<string, double>(StringComparer.Ordinal);
        var conceptAdditions = new List<string>();

        void Add(string t, double w)
        {
            if (w > weights.GetValueOrDefault(t))
            {
                weights[t] = w;
            }
        }

        var own = Own(query);
        foreach (var (term, matches) in own)
        {
            Add(term, 1.0);
            foreach (var fix in matches.Skip(1))
            {
                Add(fix, _options.TypoWeight);
            }
        }

        if (_options.Synonyms)
        {
            foreach (var (t, w) in weights.ToList())
            {
                if (!_postings.ContainsKey(t) || Idf(t) >= _options.SynonymMinIdf)
                {
                    foreach (var s in _domain.SynonymsOf(t))
                    {
                        Add(s, w * _options.SynonymWeight);
                    }
                }
            }
        }

        if (_options.ConceptWeight > 0 && _domain.Concepts.Count > 0)
        {
            var have = own.Select(static o => o.Term).ToHashSet(StringComparer.Ordinal);
            foreach (var (when, add) in _domain.Concepts)
            {
                if (when.Length >= _options.ConceptMinWords && when.All(have.Contains))
                {
                    foreach (var t in add)
                    {
                        Add(t, _options.ConceptWeight);
                        if (!conceptAdditions.Contains(t, StringComparer.Ordinal))
                        {
                            conceptAdditions.Add(t);
                        }
                    }
                }
            }
        }

        return (own, weights, conceptAdditions);
    }

    private double Idf(string term)
    {
        var df = _postings.TryGetValue(term, out var list) ? list.Count : 0;
        return Math.Log(1.0 + (_docs.Count - df + 0.5) / (df + 0.5));
    }

    private IEnumerable<string> Corrections(string raw)
    {
        var max = raw.Length >= 8 ? 2 : 1;
        return _words.Keys
            .Where(k => k.Length >= 3 && Math.Abs(k.Length - raw.Length) <= max && k.All(char.IsLetter))
            .Select(k => (term: _words[k], d: TextAnalyzer.Distance(k, raw, max)))
            .Where(x => x.d <= max)
            .GroupBy(static x => x.term, StringComparer.Ordinal)
            .Select(g => (term: g.Key, d: g.Min(static x => x.d)))
            .OrderBy(static x => x.d)
            .ThenByDescending(x => _postings[x.term].Count)
            .ThenBy(static x => x.term, StringComparer.Ordinal)
            .Take(3)
            .Select(static x => x.term);
    }

    public SearchResult Search(string query, int top = 10, Func<SearchDocument, bool>? filter = null)
    {
        var capped = Query.QueryGuard.Cap(query, _options.MaxQueryLength, out var capWarning);
        return capWarning is null ? SearchUncapped(query, top, filter)
            : Query.QueryGuard.WithWarning(SearchUncapped(capped!, top, filter), capWarning);
    }

    private SearchResult SearchUncapped(string query, int top, Func<SearchDocument, bool>? filter)
    {
        var sw = Stopwatch.StartNew();
        top = Math.Max(1, top);

        var (own, terms, conceptAdditions) = QueryTermsWithConcepts(query);
        var scores = new Dictionary<int, double>();
        var tier = new Dictionary<int, int>();

        if (_options.Substring)
        {
            var parts = query.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            for (var d = 0; d < _docs.Count; d++)
            {
                var hay = _lowered[d] ?? "";
                var n = parts.Count(w => hay.Contains(w, StringComparison.Ordinal));
                if (n > 0)
                {
                    scores[d] = n;
                }
            }
        }
        else
        {
            ReadOnlySpan<double> weight = [_options.TitleWeight, _options.KeysWeight, _options.BodyWeight];
            ReadOnlySpan<double> b = [_options.TitleB, _options.KeysB, _options.BodyB];

            foreach (var (term, wq) in terms)
            {
                if (!_postings.TryGetValue(term, out var list))
                {
                    continue;
                }

                var idf = Math.Log(1.0 + (_docs.Count - list.Count + 0.5) / (list.Count + 0.5));
                foreach (var d in list)
                {
                    double x = 0;
                    for (var f = 0; f < 3; f++)
                    {
                        if (_tf[d][f].TryGetValue(term, out var n))
                        {
                            x += weight[f] * n / (1.0 - b[f] + b[f] * _length[d][f] / _average[f]);
                        }
                    }

                    scores[d] = scores.GetValueOrDefault(d) + wq * idf * x / (_options.K1 + x);
                }
            }

            if (_options.Exact)
            {
                AddExact(query, scores, tier);
            }
        }

        var ranked = scores
            .Where(s => (s.Value > 0 || tier.ContainsKey(s.Key)) && (filter is null || filter(_docs[s.Key])))
            .OrderByDescending(s => tier.GetValueOrDefault(s.Key))
            .ThenByDescending(static s => s.Value)
            .ThenBy(s => _docs[s.Key].Id, StringComparer.Ordinal)
            .Select(s => (docIdx: s.Key, doc: _docs[s.Key], score: s.Value))
            .ToList();

        var shown = new List<(int docIdx, SearchDocument doc, double score)>();
        foreach (var hit in ranked)
        {
            if (shown.Any(s => string.Equals(s.doc.Parent, hit.doc.Id, StringComparison.Ordinal)
                               || (hit.doc.Open.Length > 0
                                   && string.Equals(s.doc.Open, hit.doc.Open, StringComparison.OrdinalIgnoreCase))))
            {
                continue;
            }

            shown.Add(hit);
            if (shown.Count == top)
            {
                break;
            }
        }

        var matched = terms.Keys.ToHashSet(StringComparer.Ordinal);
        var hits = new List<SearchHit>(shown.Count);
        foreach (var s in shown)
        {
            var sourceText = s.doc.Shown.Length > 0 ? s.doc.Shown : s.doc.Body.Length > 0 ? s.doc.Body : s.doc.Keys;
            var snippet = TextAnalyzer.Snippet(sourceText, matched, _options.Normalize);
            var mf = MatchedFieldsForIndex(s.docIdx, matched);
            hits.Add(new SearchHit(s.doc, Math.Round(s.score, 2), snippet, mf, tier.GetValueOrDefault(s.docIdx)));
        }

        var rawTerms = TextAnalyzer.Tokens(query, _options.Normalize)
            .Select(static t => t.Raw)
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();
        var analyzed = new AnalyzedQuery(
            query,
            query.Trim(),
            rawTerms,
            own.Select(static o => o.Term).ToArray(),
            terms,
            conceptAdditions);

        var weak = IsWeak(hits, query);
        sw.Stop();
        return new SearchResult(query, hits, weak, _docs.Count, Math.Round(sw.Elapsed.TotalMilliseconds, 3), analyzed);
    }

    public bool IsWeak(IReadOnlyList<SearchHit> hits, string query) =>
        hits.Count == 0
        || (hits[0].Score < _options.WeakScore && Coverage(hits[0].Document, query) < _options.WeakCoverage);

    private void AddExact(string query, Dictionary<int, double> scores, Dictionary<int, int> tier)
    {
        var q = TextAnalyzer.Norm(query);
        foreach (var key in new[] { q, TextAnalyzer.Stem(q) }.Distinct(StringComparer.Ordinal))
        {
            if (key.Length > 0 && _exact.TryGetValue(key, out var whole))
            {
                foreach (var d in whole)
                {
                    if (tier.ContainsKey(d))
                    {
                        continue;
                    }

                    tier[d] = _domain.GetKindRank(_docs[d].Kind);
                    scores[d] = scores.GetValueOrDefault(d) + _options.ExactQuery;
                }
            }
        }

        var parts = TextAnalyzer.Words(query).ToList();
        if (parts.Count < 2)
        {
            return;
        }

        var idWords = parts
            .Where(static w => w.Skip(1).Any(char.IsUpper) || w.Contains('.') || w.Contains('_'))
            .Select(TextAnalyzer.Norm)
            .Distinct(StringComparer.Ordinal);

        foreach (var w in idWords)
        {
            if (_exact.TryGetValue(w, out var list))
            {
                foreach (var d in list)
                {
                    scores[d] = scores.GetValueOrDefault(d) + _options.ExactWord;
                }
            }
        }
    }

    public double Coverage(SearchDocument doc, string query)
    {
        var d = IndexOf(doc);
        var own = Own(query);
        if (own.Count == 0)
        {
            return 0;
        }

        return own.Count(o => o.Matches.Any(t => _tf[d].Any(field => field.ContainsKey(t)))) / (double)own.Count;
    }

    public int[] MatchedFields(SearchDocument doc, string query)
    {
        var d = IndexOf(doc);
        var terms = QueryTerms(query).Keys.ToHashSet(StringComparer.Ordinal);
        return MatchedFieldsForIndex(d, terms);
    }

    private int[] MatchedFieldsForIndex(int d, HashSet<string> terms)
    {
        var list = new List<int>(3);
        for (var f = 0; f < 3; f++)
        {
            if (terms.Any(_tf[d][f].ContainsKey))
            {
                list.Add(f);
            }
        }

        return list.ToArray();
    }

    public IEnumerable<(string Term, string[] Words)> Merges(int min) =>
        _words.Where(w => _wordCounts[w.Key] >= min && w.Key.All(char.IsAsciiLetterLower))
            .GroupBy(static w => w.Value, StringComparer.Ordinal)
            .Where(static g => g.Count() > 1)
            .OrderBy(static g => g.Key, StringComparer.Ordinal)
            .Select(g => (
                g.Key, g.Select(w => $"{w.Key} {_wordCounts[w.Key]}").Order(StringComparer.Ordinal).ToArray()));

    private int IndexOf(SearchDocument doc)
    {
        for (var i = 0; i < _docs.Count; i++)
        {
            if (ReferenceEquals(_docs[i], doc))
            {
                return i;
            }
        }

        throw new ArgumentException("Document does not belong to this index.", nameof(doc));
    }

    public void Dispose() { }
}
