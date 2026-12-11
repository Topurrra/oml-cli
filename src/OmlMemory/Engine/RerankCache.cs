using OmlMemory.Models;
using OmlSearch.Semantic.Model2Vec;
using OmlSearch.Text;

namespace OmlMemory.Engine;

/// <summary>
/// What the reranker keeps of a record between recalls (M16): its search terms in order as ids (the same terms
/// <c>TextAnalyzer.Terms(text, true, mode)</c> gives), its chat speaker, and, for a Model2Vec embedder, the token ids
/// of the text the index embeds, so the dense cosine needs no tokenising. Everything is a pure function of the record,
/// so the features are the numbers they always were; a miss costs what the work cost before. The cache is bounded and
/// starts over when full. Callers hold <c>lock (cache)</c> while they read it; the arrays inside an entry are never
/// changed.
/// </summary>
internal sealed class RerankCache(AnalyzerMode mode)
{
    internal const int MaxEntries = 16384;
    internal const int MaxVocab = 262144;

    internal sealed class Entry(MemoryRecord record, int[] terms, string? speaker)
    {
        public MemoryRecord Record { get; } = record;

        /// <summary>The terms in text order (with repeats) as vocabulary ids.</summary>
        public int[] Terms { get; } = terms;

        /// <summary>The lower-case chat speaker (see <see cref="OmlMemoryEngine.ChatSpeaker"/>), or null.</summary>
        public string? Speaker { get; } = speaker;

        public object? TokenOwner;
        public int[]? TokenIds;
    }

    private readonly Dictionary<string, int> _vocab = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int[]> _wordIds = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Entry> _entries = [];

    public int EntryCount => _entries.Count;

    public int VocabCount => _vocab.Count;

    /// <summary>
    /// Starts over when full. Call once before a batch of reads, never in the middle of one (ids are only comparable
    /// within a generation).
    /// </summary>
    public void ResetIfFull()
    {
        if (_entries.Count < MaxEntries && _vocab.Count < MaxVocab) return;
        _vocab.Clear();
        _wordIds.Clear();
        _entries.Clear();
    }

    public int Id(string term)
    {
        if (!_vocab.TryGetValue(term, out var id))
        {
            id = _vocab.Count;
            _vocab[term] = id;
        }

        return id;
    }

    public int[] Ids(List<string> terms)
    {
        var ids = new int[terms.Count];
        for (var i = 0; i < ids.Length; i++) ids[i] = Id(terms[i]);
        return ids;
    }

    public Entry Get(MemoryRecord r)
    {
        if (_entries.TryGetValue(r.Seq, out var e) && ReferenceEquals(e.Record, r)) return e;
        e = new Entry(r, TermIds(r.Text), OmlMemoryEngine.ChatSpeaker(r.Text));
        _entries[r.Seq] = e;
        return e;
    }

    /// <summary>
    /// The token ids of the text the index embeds for the record (see <see cref="Model2VecEmbedder.TokenizeIds"/>),
    /// kept on the entry.
    /// </summary>
    public static int[] TokenIds(Entry e, Model2VecEmbedder embedder)
    {
        if (ReferenceEquals(e.TokenOwner, embedder) && e.TokenIds is { } have) return have;
        var buf = new int[Model2VecEmbedder.MaxEmbedTokens];
        var n = embedder.TokenizeIds(OmlMemoryEngine.EmbeddableText(e.Record).AsSpan(), buf);
        var ids = buf.AsSpan(0, n).ToArray();
        e.TokenIds = ids;
        e.TokenOwner = embedder;
        return ids;
    }

    /// <summary>
    /// The ids of <c>TextAnalyzer.Terms(text, true, mode)</c>, in order. Words are looked up in the word cache (a
    /// word's terms are made once), found as <c>OmlMemoryEngine.DistinctTerms</c> finds them; text the script rules
    /// touch takes the analyzer's own path.
    /// </summary>
    internal int[] TermIds(string text)
    {
        if (mode != AnalyzerMode.None && text.AsSpan().ContainsAnyExceptInRange('\0', 'ͯ'))
        {
            return Ids(TextAnalyzer.Terms(text, true, mode));
        }

        var list = new List<int>(text.Length / 5 + 4);
        var lookup = _wordIds.GetAlternateLookup<ReadOnlySpan<char>>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var c = i < text.Length ? text[i] : ' ';
            var inner = c is '.' or '_' or '#' or '-'
                && start >= 0
                && i + 1 < text.Length
                && char.IsLetterOrDigit(text[i + 1]);
            if (char.IsLetterOrDigit(c) || inner)
            {
                if (start < 0) start = i;
                continue;
            }

            if (start >= 0)
            {
                var span = text.AsSpan(start, i - start);
                if (!lookup.TryGetValue(span, out var ids))
                {
                    var w = span.ToString();
                    ids = Ids([.. OmlMemoryEngine.WordTermsOf(w, mode)]);
                    _wordIds[w] = ids;
                }

                list.AddRange(ids);
                start = -1;
            }
        }

        return [.. list];
    }
}
