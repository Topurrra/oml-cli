using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Index;

public sealed partial class SegmentSearchIndex
{
    private static Func<string, bool>? CombineIdFilters(Func<string, bool>? a, Func<string, bool>? b) =>
        a is null ? b : b is null ? a : id => a(id) && b(id);

    /// <summary>
    /// The decoded id of every document, built on the second search that passes an id filter without a key (one-off
    /// filters pay nothing, callers that repeat them stop decoding a string per candidate, about 60 ns each). Null for
    /// the first use and for segments above <see cref="MaxCachedIdDocs"/>. Segments are immutable, so it never goes
    /// stale.
    /// </summary>
    private string[]? DecodedIdsForUnkeyedUse()
    {
        var ids = Volatile.Read(ref _decodedIds);
        if (ids is not null) return ids;
        if (_header.DocCount > MaxCachedIdDocs || Interlocked.Increment(ref _unkeyedGates) < 2) return null;
        lock (_decodedIdsLock)
        {
            if (_decodedIds is { } done) return done;
            var span = _buffer.Span;
            var built = new string[_header.DocCount];
            for (var i = 0; i < built.Length; i++) built[i] = DecodeDocId(span, i);
            Volatile.Write(ref _decodedIds, built);
            return built;
        }
    }

    /// <summary>
    /// The gate for the combined id filters (<paramref name="mask"/>, then the scope's). It remembers answers only when
    /// every filter present carries a key: the store's tombstone version for the mask (<paramref name="maskVersion"/>,
    /// -1 for none) and <see cref="SearchScope.IdFilterKey"/> for the scope's. One memo per segment, replaced when the
    /// key changes.
    /// </summary>
    private IdGate? MakeIdGate(Func<string, bool>? mask, long maskVersion, SearchScope? scope)
    {
        var combined = CombineIdFilters(mask, scope?.IdFilter);
        var docBits = PlanMeta(scope)?.Bits;
        if (combined is null)
        {
            return docBits is null ? null : new IdGate(null, null, null, docBits);
        }

        var scopeFilter = scope?.IdFilter;
        if ((mask is not null && maskVersion < 0) ||
            (scopeFilter is not null && scope!.IdFilterKey is null))
        {
            // No key, so answers cannot be remembered: the decoded ids can (second unkeyed use on, small segments
            // only).
            return new IdGate(combined, null, DecodedIdsForUnkeyedUse(), docBits);
        }

        var key = new IdMemoKey(mask is null ? -1 : maskVersion, scopeFilter is null ? null : scope!.IdFilterKey);
        var memo = Volatile.Read(ref _idMemo);
        if (memo is null || !memo.Key.Equals(key))
        {
            memo = new IdMemo(key, _header.DocCount);
            Volatile.Write(ref _idMemo, memo);
        }

        return new IdGate(combined, memo, null, docBits);
    }

    /// <summary>
    /// Required words (+word) and phrases of a query as one conjunction: a cursor per distinct required term, advanced
    /// leapfrog style (rarest first), plus the positional check of each multi-word phrase on the current document.
    /// Matches exactly what <see cref="MatchesAllPositivePhrases"/> accepts.
    /// </summary>
    private sealed class RequiredMatcher : IDisposable
    {
        private readonly TermCursor[][] _phrases;
        private readonly List<TermCursor> _owned;

        private RequiredMatcher(TermCursor[] cursors, TermCursor[][] phrases, bool impossible, List<TermCursor> owned)
        {
            Cursors = cursors;
            _phrases = phrases;
            Impossible = impossible;
            _owned = owned;
        }

        /// <summary>Distinct required term cursors, rarest first.</summary>
        public TermCursor[] Cursors { get; }

        /// <summary>A required term is not in the index: nothing can match.</summary>
        public bool Impossible { get; }

        /// <param name="shared">Scoring cursors to reuse for the same terms (decoded once; they only ever move
        /// forward together).</param>
        public static RequiredMatcher Create(
            SegmentSearchIndex index, ReadOnlySpan<byte> span, List<string> phrases, TermCursor[]? shared = null)
        {
            var byTid = new Dictionary<int, TermCursor>();
            var owned = new List<TermCursor>();
            var sharedByTid = new Dictionary<int, TermCursor>();
            if (shared is not null)
            {
                foreach (var c in shared) sharedByTid.TryAdd(c.TermId, c);
            }

            var multi = new List<TermCursor[]>();
            foreach (var phrase in phrases)
            {
                var terms = index.PhrasePrimaryTerms(phrase);
                if (terms.Length == 0) continue;
                var seq = new TermCursor[terms.Length];
                for (var i = 0; i < terms.Length; i++)
                {
                    var tid = index.LookupTermId(span, terms[i]);
                    if (tid < 0)
                    {
                        foreach (var c in owned) c.Dispose();
                        return new RequiredMatcher([], [], impossible: true, []);
                    }

                    if (!byTid.TryGetValue(tid, out var cur))
                    {
                        if (!sharedByTid.TryGetValue(tid, out cur))
                        {
                            cur = new TermCursor(span, index._header, tid, 1.0, 1.0, index.ReadTermMeta(span, tid))
                            {
                                Order = int.MaxValue
                            };
                            owned.Add(cur);
                        }

                        byTid[tid] = cur;
                    }

                    seq[i] = cur;
                }

                if (seq.Length > 1) multi.Add(seq);
            }

            var cursors = byTid.Values.ToArray();
            Array.Sort(cursors, static (a, b) => a.Df != b.Df ? a.Df.CompareTo(b.Df) : a.TermId.CompareTo(b.TermId));
            return new RequiredMatcher(cursors, multi.ToArray(), impossible: false, owned);
        }

        /// <summary>The first document at or after <paramref name="target"/> holding every required term
        /// (int.MaxValue when none).</summary>
        public int Next(int target)
        {
            var c0 = Cursors[0];
            c0.AdvanceTo(target);
            var cand = c0.CurrentDocId;
            var i = 1;
            while (cand != int.MaxValue)
            {
                if (i == Cursors.Length) return cand;
                var c = Cursors[i];
                c.AdvanceTo(cand);
                if (c.CurrentDocId == cand)
                {
                    i++;
                    continue;
                }

                cand = c.CurrentDocId;
                if (cand == int.MaxValue) break;
                c0.AdvanceTo(cand);
                cand = c0.CurrentDocId;
                i = 1;
            }

            return int.MaxValue;
        }

        /// <summary>True when there is a phrase of two or more words (else <see cref="PhrasesMatch"/> is always
        /// true).</summary>
        public bool HasPhrases => _phrases.Length > 0;

        /// <summary>Every multi-word phrase occurs in order in the document <see cref="Next"/> returned.</summary>
        public bool PhrasesMatch()
        {
            foreach (var seq in _phrases)
            {
                if (!CheckPhraseAlignedAtCursors(seq)) return false;
            }

            return true;
        }

        public void Dispose()
        {
            foreach (var c in _owned) c.Dispose();
        }
    }

    private Dictionary<int, (int Tier, double Boost)> CollectExactMatches(ReadOnlySpan<byte> span, string positiveText)
    {
        var map = new Dictionary<int, (int Tier, double Boost)>();
        if (string.IsNullOrWhiteSpace(positiveText) || _header.ExactKeyCount == 0)
        {
            return map;
        }

        var mode = Mode;
        var q = TextAnalyzer.Norm(positiveText, mode);
        foreach (var key in new[] { q, TextAnalyzer.Stem(q, mode) }.Distinct(StringComparer.Ordinal))
        {
            if (key.Length == 0) continue;
            var docs = LookupExactPostings(span, key);
            foreach (var d in docs)
            {
                if (map.ContainsKey(d)) continue;
                var kind = DecodeKind(span, d);
                map[d] = (_domain.GetKindRank(kind), _options.ExactQuery);
            }
        }

        var parts = TextAnalyzer.Words(positiveText, mode).ToList();
        if (parts.Count >= 2)
        {
            var idWords = parts
                .Where(static w => w.Skip(1).Any(char.IsUpper) || w.Contains('.') || w.Contains('_'))
                .Select(w => TextAnalyzer.Norm(w, mode))
                .Distinct(StringComparer.Ordinal);

            foreach (var w in idWords)
            {
                if (w.Length == 0) continue;
                foreach (var d in LookupExactPostings(span, w))
                {
                    if (map.TryGetValue(d, out var prev))
                    {
                        map[d] = (prev.Tier, prev.Boost + _options.ExactWord);
                    }
                    else
                    {
                        map[d] = (0, _options.ExactWord);
                    }
                }
            }
        }

        return map;
    }

    /// <summary>
    /// The documents a query's -terms and -"phrases" exclude. Phrases are expanded into a set as before; a -term is
    /// not: it keeps a cursor on its posting list and answers <see cref="Contains"/> by skipping to the document asked
    /// about, so the blocks of a common term that the scan never visits are never decoded. Scans ask in increasing
    /// order; an earlier document than the last asked rewinds the cursors, so any order is correct (only slower). Not
    /// thread safe: <see cref="Materialize"/> first when several threads ask.
    /// </summary>
    private sealed class DocExclusion : IDisposable
    {
        private HashSet<int>? _set;
        private List<TermCursor>? _terms;
        private int _last = -1;

        public HashSet<int> Set => _set ??= new HashSet<int>();

        public void AddTerm(TermCursor c) => (_terms ??= new List<TermCursor>()).Add(c);

        /// <summary>Non-zero exactly when some document is excluded.</summary>
        public int Count => (_set?.Count ?? 0) + (_terms?.Count ?? 0);

        /// <summary>The excluded documents are exactly one term's posting list (its cursor not yet moved).</summary>
        public TermCursor? SingleUnmovedTerm =>
            (_set is null || _set.Count == 0) && _terms is { Count: 1 } t && _last < 0 ? t[0] : null;

        public bool Contains(int doc)
        {
            if (_terms is { } terms)
            {
                if (doc < _last)
                {
                    foreach (var c in terms) c.Reset();
                }

                _last = doc;
                foreach (var c in terms)
                {
                    c.AdvanceTo(doc);
                    if (c.CurrentDocId == doc) return true;
                }
            }

            return _set is not null && _set.Contains(doc);
        }

        /// <summary>Turns the term cursors into plain set members (readable from several threads afterwards).</summary>
        public DocExclusion Materialize()
        {
            if (_terms is { } terms)
            {
                var set = Set;
                foreach (var c in terms)
                {
                    c.Reset();
                    while (c.CurrentDocId != int.MaxValue)
                    {
                        set.Add(c.CurrentDocId);
                        c.MoveNext();
                    }

                    c.Dispose();
                }

                _terms = null;
            }

            return this;
        }

        public void Dispose()
        {
            if (_terms is { } terms)
            {
                foreach (var c in terms) c.Dispose();
                _terms = null;
            }
        }
    }

    private DocExclusion? ComputeExcludedDocs(ReadOnlySpan<byte> span, ParsedQuery parsed)
    {
        if (parsed.NegativeTerms.Count == 0 && parsed.NegativePhrases.Count == 0)
        {
            return null;
        }

        var excluded = new DocExclusion();
        var seen = new HashSet<int>();
        foreach (var neg in parsed.NegativeTerms)
        {
            foreach (var term in TextAnalyzer.Terms(neg, _options.Normalize, Mode))
            {
                var tid = LookupTermId(span, term);
                if (tid < 0 || !seen.Add(tid)) continue;
                var meta = ReadTermMeta(span, tid);
                if (meta.Df <= 0 || meta.BlockCount <= 0) continue;
                excluded.AddTerm(new TermCursor(span, _header, tid, 1.0, 1.0, meta));
            }
        }

        foreach (var phrase in parsed.NegativePhrases)
        {
            CollectPhraseDocs(span, phrase, excluded.Set);
        }

        return excluded;
    }

    private bool PassesFilters(
        ReadOnlySpan<byte> span,
        int docId,
        List<FieldFilter>? filters,
        Func<SearchDocument, bool>? userFilter,
        IdGate? idFilter = null)
    {
        if (idFilter is not null && !idFilter.Accepts(this, span, docId))
        {
            return false;
        }

        SearchDocument? doc = null;
        if (userFilter is not null)
        {
            doc = DecodeDoc(span, docId);
            if (!userFilter(doc))
            {
                return false;
            }
        }

        if (filters is not null)
        {
            foreach (var f in filters)
            {
                bool match;
                if (f.Expr is not null)
                {
                    doc ??= DecodeDocLight(span, docId);
                    match = f.Expr.Matches(doc);
                }
                else if (f.Meta)
                {
                    match = MetaMatches(span, docId, f, ref doc);
                }
                else if (f.Field is "title" or "keys" or "body")
                {
                    match = ScopedTermsMatch(span, docId, f);
                }
                else
                {
                    doc ??= DecodeDocLight(span, docId);
                    match = f.Field switch
                    {
                        "kind" => string.Equals(doc.Kind, f.Value, StringComparison.OrdinalIgnoreCase),
                        "id" => doc.Id.Contains(f.Value, StringComparison.OrdinalIgnoreCase),
                        "tag" => doc.Tags.Any(t => string.Equals(t, f.Value, StringComparison.OrdinalIgnoreCase)),
                        _ => true,
                    };
                }

                if (f.Negated ? match : !match)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Metadata (or kind / id / tag) comparison for a <c>--filter</c> style filter; a missing value never
    /// matches.</summary>
    private bool MetaMatches(ReadOnlySpan<byte> span, int docId, FieldFilter f, ref SearchDocument? doc)
    {
        var mf = f.AsMetadataFilter();
        switch (f.Field)
        {
            case "kind":
                return mf.Compare(DecodeKind(span, docId));
            case "id":
                return mf.Compare(DecodeDocId(span, docId));
            case "tag":
                doc ??= DecodeDocLight(span, docId);
                return doc.Tags.Any(mf.Compare);
            default:
                var v = ReadMetadataValue(span, docId, f.KeyUtf8);
                return v is not null && mf.Compare(v);
        }
    }

    /// <summary>title:/keys:/body: scope: every analysed word of the value occurs in that field of the
    /// document.</summary>
    private bool ScopedTermsMatch(ReadOnlySpan<byte> span, int docId, FieldFilter f)
    {
        var field = _header.Fields ? (f.Field == "title" ? 0 : f.Field == "keys" ? 1 : 2) : 0;
        var any = false;
        foreach (var term in TextAnalyzer.Tokens(f.Value, _options.Normalize, Mode)
                     .Select(static t => t.Term)
                     .Distinct(StringComparer.Ordinal))
        {
            any = true;
            var tid = LookupTermId(span, term);
            if (tid < 0)
            {
                return false;
            }

            using var c = new TermCursor(span, _header, tid, 1.0, 1.0, ReadTermMeta(span, tid));
            c.AdvanceTo(docId);
            if (c.CurrentDocId != docId || c.CurrentTf(field) <= 0)
            {
                return false;
            }
        }

        return any;
    }

    private bool ParametersMatchBuild() =>
        Math.Abs(_options.TitleWeight - _header.BuildTitleWeight) < 1e-9 &&
        Math.Abs(_options.KeysWeight - _header.BuildKeysWeight) < 1e-9 &&
        Math.Abs(_options.BodyWeight - _header.BuildBodyWeight) < 1e-9 &&
        Math.Abs(_options.K1 - _header.BuildK1) < 1e-9 &&
        Math.Abs(_options.TitleB - _header.BuildTitleB) < 1e-9 &&
        Math.Abs(_options.KeysB - _header.BuildKeysB) < 1e-9 &&
        Math.Abs(_options.BodyB - _header.BuildBodyB) < 1e-9;
}
