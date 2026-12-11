using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using OmlMemory.Compression;
using OmlMemory.Contradiction;
using OmlMemory.Graph;
using OmlMemory.Models;
using OmlMemory.Storage;
using OmlSearch.Index;
using OmlSearch.Models;
using OmlSearch.Text;

namespace OmlMemory.Engine;

public sealed partial class OmlMemoryEngine
{
    /// <summary>
    /// One candidate in contradiction/slot-update resolution; caches the per-record text analysis so the
    /// pairwise comparisons tokenize each record once instead of once per pair.
    /// </summary>
    private sealed class OverrideCandidate(
        MemoryRecord record,
        double score,
        string snippet,
        AnalyzerMode mode = AnalyzerMode.None,
        RecordAnalysis? analysis = null)
    {
        private LexicalContradictionDetector.PreparedText? _prepared;
        private HashSet<string>? _terms;

        public MemoryRecord Record { get; } = record;

        public double Score { get; set; } = score;

        public string Snippet { get; } = snippet;

        public List<int> Overrides { get; } = [];

        /// <summary>The claim tokens as ids local to one resolution (see ResolveOverrideCandidates), or null.</summary>
        public int[]? ClaimIds;

        public string[]? ClaimTokens => analysis?.ClaimTokens;

        /// <summary>
        /// The polarity signature of the text (kept on the record's analysis), or null without an analysis.
        /// </summary>
        public LexicalContradictionDetector.PolaritySignature? Polarity => analysis?.Polarity;

        public LexicalContradictionDetector.PreparedText Prepared => _prepared ??= analysis is not null
            ? new LexicalContradictionDetector.PreparedText(
                Record.Text,
                new HashSet<string>(analysis.ClaimTokens, StringComparer.Ordinal))
            : new LexicalContradictionDetector.PreparedText(Record.Text);

        public HashSet<string> Terms => _terms ??= analysis is not null
            ? new HashSet<string>(analysis.Terms, StringComparer.Ordinal)
            : TextAnalyzer.Terms(Record.Text, true, mode).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// A record's text analysis for the pairwise checks (contradiction tokens, distinct search terms), computed on
    /// first use and kept in a bounded cache, so repeated adds into one scope and repeated recalls do not tokenize the
    /// same records again. Pure functions of the text (and of the engine's fixed analyzer mode); read only, races are
    /// benign.
    /// </summary>
    private sealed class RecordAnalysis(string text, OmlMemoryEngine owner)
    {
        private string[]? _claimTokens;
        private string[]? _terms;

        public string Text { get; } = text;

        /// <summary>The members of the contradiction detector's token set of the text (distinct).</summary>
        public string[] ClaimTokens => _claimTokens ??= [.. owner.PrepareClaim(Text).TokenSet];

        /// <summary>The distinct search terms of the text.</summary>
        public string[] Terms => _terms ??= [.. owner.DistinctTerms(Text)];

        private LexicalContradictionDetector.PolaritySignature? _polarity;

        /// <summary>
        /// What of the text can take part in a contradiction (antonym sides, negation), from the claim tokens (an
        /// immutable object, so the benign race publishes it whole).
        /// </summary>
        public LexicalContradictionDetector.PolaritySignature Polarity =>
            _polarity ??= LexicalContradictionDetector.Signature(ClaimTokens, Text);

        /// <summary>The signature if it is already made, else null (nothing is computed).</summary>
        public LexicalContradictionDetector.PolaritySignature? PolarityIfMade => Volatile.Read(ref _polarity);

        /// <summary>The words as ids for the add-time scans (see OmlMemoryEngine.IdScan.cs).</summary>
        internal RecordIds? Ids;

        private int _earlyPasses;

        /// <summary>
        /// Counts a pass of the clash early exits; true from the second one on (then the signature is worth making).
        /// </summary>
        public bool NoteEarlyPass() => Interlocked.Increment(ref _earlyPasses) >= 2;
    }

    // Word-level caches behind RecordAnalysis: a word's contradiction tokens and its search terms (parts, stop words,
    // stems) are made once; texts are then split and looked up. Both are pure functions of the word (and of the
    // engine's fixed analyzer mode). They start over when they grow past WordCacheMax distinct words.
    private const int WordCacheMax = 65536;
    private readonly Dictionary<string, string[]> _claimWordCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> _termWordCache = new(StringComparer.Ordinal);

    /// <summary>Same as <c>new PreparedText(text)</c>, with the words' tokens from the word cache.</summary>
    internal LexicalContradictionDetector.PreparedText PrepareClaim(string text)
    {
        HashSet<string> tokens;
        lock (_claimWordCache)
        {
            if (_claimWordCache.Count > WordCacheMax) _claimWordCache.Clear();
            tokens = LexicalContradictionDetector.Tokens(text, _claimWordCache);
        }

        return new LexicalContradictionDetector.PreparedText(text, tokens);
    }

    /// <summary>
    /// The set of <c>TextAnalyzer.Terms(text, true, Mode)</c>: the words found exactly as TextAnalyzer.Words finds them
    /// (the span scan below for text the script rules do not touch, the analyzer's own scan otherwise, as the scoped
    /// scorer does), each word's terms made once as TextAnalyzer.Tokens makes them and kept in the word cache.
    /// </summary>
    internal HashSet<string> DistinctTerms(string text)
    {
        var mode = Mode;
        var set = new HashSet<string>(StringComparer.Ordinal);
        lock (_termWordCache)
        {
            if (_termWordCache.Count > WordCacheMax) _termWordCache.Clear();
            if (mode != AnalyzerMode.None && text.AsSpan().ContainsAnyExceptInRange('\0', 'ͯ'))
            {
                foreach (var w in TextAnalyzer.Words(text, mode))
                {
                    if (!_termWordCache.TryGetValue(w, out var wt))
                    {
                        wt = WordTerms(w, mode);
                        _termWordCache[w] = wt;
                    }

                    foreach (var t in wt) set.Add(t);
                }

                return set;
            }

            var lookup = _termWordCache.GetAlternateLookup<ReadOnlySpan<char>>();
            var start = -1;
            for (var i = 0; i <= text.Length; i++)
            {
                var c = i < text.Length ? text[i] : ' ';
                var inner = c is '.' or '_' or '#' or '-' &&
                    start >= 0 && i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1]);
                if (char.IsLetterOrDigit(c) || inner)
                {
                    if (start < 0) start = i;
                    continue;
                }

                if (start >= 0)
                {
                    var span = text.AsSpan(start, i - start);
                    if (!lookup.TryGetValue(span, out var wt))
                    {
                        var w = span.ToString();
                        wt = WordTerms(w, mode);
                        _termWordCache[w] = wt;
                    }

                    foreach (var t in wt) set.Add(t);
                    start = -1;
                }
            }
        }

        return set;
    }

    /// <summary>The terms TextAnalyzer.Tokens(text, normalize: true, mode) makes for one word, in order.</summary>
    private static string[] WordTerms(string word, AnalyzerMode mode)
    {
        var parts = TextAnalyzer.Parts(word);
        var terms = new List<string>(parts.Count + 1);
        foreach (var part in parts)
        {
            var lower = TextAnalyzer.Lower(part, mode);
            if (TextAnalyzer.IsStopWord(lower)) continue;
            terms.Add(TextAnalyzer.Stem(lower, mode));
        }

        if (parts.Count > 1)
        {
            terms.Add(TextAnalyzer.Stem(TextAnalyzer.Norm(word, mode), mode));
        }

        return [.. terms];
    }

    // At most this many records' analyses are kept (a few MB); the cache starts over when it is full.
    /// <summary>
    /// A scoped recall's own search index over exactly <see cref="Seqs"/> (in that order), shared by recalls that see
    /// the same records.
    /// </summary>
    private sealed class ScopedIndexEntry(int[] seqs, ISearchEngine index)
    {
        public int[] Seqs { get; } = seqs;

        public ISearchEngine Index { get; } = index;

        public int Refs { get; set; }

        public bool Evicted { get; set; }
    }

    // The hybrid (or domain-pack) scoped recall builds an index of the scope's records for each query, which embeds
    // every record again. The last few are kept, keyed by the exact record list: the same records in the same order
    // give the same documents and so the same index and the same results; any change to the scope gives a new list.
    private const int ScopedIndexCacheMax = 8;
    private readonly List<ScopedIndexEntry> _scopedIndexes = [];
    private int _scopedIndexBuilds;

    /// <summary>Scoped indexes built so far (tests).</summary>
    internal int ScopedIndexBuilds => Volatile.Read(ref _scopedIndexBuilds);

    private ScopedIndexEntry AcquireScopedIndex(List<MemoryRecord> records, SearchOptions searchOpts)
    {
        var seqs = new int[records.Count];
        for (var i = 0; i < seqs.Length; i++)
        {
            seqs[i] = records[i].Seq;
        }

        lock (_scopedIndexes)
        {
            for (var i = 0; i < _scopedIndexes.Count; i++)
            {
                var e = _scopedIndexes[i];
                if (e.Seqs.AsSpan().SequenceEqual(seqs))
                {
                    _scopedIndexes.RemoveAt(i);
                    _scopedIndexes.Insert(0, e);
                    e.Refs++;
                    return e;
                }
            }
        }

        var docs = new List<SearchDocument>(records.Count);
        foreach (var r in records)
        {
            docs.Add(ToSearchDocument(r));
        }

        ISearchEngine index = searchOpts.Embedder is null
            ? new BaselineSearchIndex(docs, searchOpts)
            : SegmentSearchIndex.Build(docs, searchOpts);
        Interlocked.Increment(ref _scopedIndexBuilds);
        var entry = new ScopedIndexEntry(seqs, index) { Refs = 1 };
        lock (_scopedIndexes)
        {
            _scopedIndexes.Insert(0, entry);
            while (_scopedIndexes.Count > ScopedIndexCacheMax)
            {
                var old = _scopedIndexes[^1];
                _scopedIndexes.RemoveAt(_scopedIndexes.Count - 1);
                old.Evicted = true;
                if (old.Refs == 0)
                {
                    old.Index.Dispose();
                }
            }
        }

        return entry;
    }

    private void ReleaseScopedIndex(ScopedIndexEntry entry)
    {
        lock (_scopedIndexes)
        {
            entry.Refs--;
            if (entry.Evicted && entry.Refs == 0)
            {
                entry.Index.Dispose();
            }
        }
    }

    private void DisposeScopedIndexes()
    {
        lock (_scopedIndexes)
        {
            foreach (var e in _scopedIndexes)
            {
                e.Evicted = true;
                if (e.Refs == 0)
                {
                    e.Index.Dispose();
                }
            }

            _scopedIndexes.Clear();
        }
    }

    // A plain dictionary under a lock (recalls run in parallel under the read lock): it shares its compiled code with
    // the engine's other Dictionary<int, class> maps, which matters for a cold ReadyToRun process. At most this many
    // records' analyses are kept (two small string arrays each, about 9 MB when full, the strings themselves shared
    // through the word caches); the cache starts over when it is full.
    private const int AnalysisCacheMax = 32768;
    private readonly Dictionary<int, RecordAnalysis> _analysis = [];

    private RecordAnalysis Analysis(MemoryRecord r)
    {
        lock (_analysis)
        {
            if (_analysis.TryGetValue(r.Seq, out var a) && ReferenceEquals(a.Text, r.Text))
            {
                return a;
            }

            if (_analysis.Count >= AnalysisCacheMax)
            {
                _analysis.Clear();
            }

            a = new RecordAnalysis(r.Text, this);
            _analysis[r.Seq] = a;
            return a;
        }
    }
}
