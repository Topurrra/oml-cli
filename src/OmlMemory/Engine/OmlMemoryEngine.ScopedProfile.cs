using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlMemory.Compression;
using OmlMemory.Contradiction;
using OmlMemory.Extraction;
using OmlMemory.Graph;
using OmlMemory.Models;
using OmlMemory.Storage;
using OmlSearch.Index;
using OmlSearch.Models;
using OmlSearch.Text;
namespace OmlMemory.Engine;

// The lexical scoped recall (ScoreScopedDirect) on word ids kept per record. The scorer read every record of the scope
// on every query: split its fields into words, looked each word up, counted the query's terms (5 to 13 ms for a scope
// of
// 6k to 10k records). Here each record's fields are turned into term ids once (the same terms, in the same fields, as
// the
// scorer's word scan makes) and a query only counts ids: the same term frequencies, field lengths and document
// frequencies, so the same scores, bit for bit (the score arithmetic is the scorer's own, unchanged).
public sealed partial class OmlMemoryEngine
{
    /// <summary>Test switch: false scores scoped recalls by reading the records' text on every query (the
    /// reference).</summary>
    internal bool ScopedProfiles = true;

    /// <summary>A record's term ids for the scoped scorer: field 0 is Ids[0..End0), field 1 Ids[End0..End1), field 2
    /// the rest.</summary>
    private sealed class LexProfile(
        MemoryRecord rec, int gen, int[] ids, int end0, int end1, int len0, int len1, int len2)
    {
        public MemoryRecord Rec { get; } = rec;
        public int Gen { get; } = gen;
        public int[] Ids { get; } = ids;
        public int End0 { get; } = end0;
        public int End1 { get; } = end1;
        public int Len0 { get; } = len0;
        public int Len1 { get; } = len1;
        public int Len2 { get; } = len2;

        /// <summary>The substring masks of the record's text and of its other searched strings (null: not ASCII, the
        /// tests run).</summary>
        public SubstringMask? TextMask { get; } = SubstringMask.OfText(rec);

        public SubstringMask? OtherMask { get; } = SubstringMask.OfOther(rec);
    }

    // Under _lexLock. The term numbering, the word -> term ids cache and the profiles all start over together (a new
    // generation) when the numbering holds many more terms than the live records can use.
    private readonly object _lexLock = new();
    private readonly Dictionary<string, int> _lexTermIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int[]> _lexWordIds = new(StringComparer.Ordinal);
    private readonly Dictionary<int, LexProfile> _lexProfiles = [];
    private int _lexGen = 1;

    /// <summary>How many profiles were made (tests).</summary>
    internal int LexProfilesMade;

    [ThreadStatic]
    private static int[]? t_lexMarks;
    [ThreadStatic]
    private static int[]? t_lexQi;
    [ThreadStatic]
    private static int t_lexStamp;

    /// <summary>
    /// The profiles of <paramref name="candidates"/> (made where missing) and the query terms' ids (-1: no record has
    /// the
    /// term), all of one generation, plus the size of the numbering.
    /// </summary>
    private (LexProfile[] Profiles, int[] QueryIds, int TermCount) LexProfiles(
        List<MemoryRecord> candidates, List<string> qStems, SearchOptions opts)
    {
        var profiles = new LexProfile[candidates.Count];
        lock (_lexLock)
        {
            var limit = Math.Max(262_144, 8 * _liveBySeq.Count);
            if (_lexTermIds.Count > limit || _lexWordIds.Count > limit)
            {
                _lexTermIds.Clear();
                _lexWordIds.Clear();
                _lexProfiles.Clear();
                _lexGen++;
            }
            else if (_lexProfiles.Count > 2 * Math.Max(32_768, _liveBySeq.Count))
            {
                // Profiles of records that are no longer live (or were replaced) go.
                List<int>? gone = null;
                foreach (var (seq, p) in _lexProfiles)
                {
                    if (!_liveBySeq.TryGetValue(seq, out var live) || !ReferenceEquals(live, p.Rec)) (gone ??= [])
                        .Add(seq);
                }

                if (gone is not null)
                {
                    foreach (var seq in gone) _lexProfiles.Remove(seq);
                }
            }

            for (var i = 0; i < profiles.Length; i++)
            {
                var r = candidates[i];
                if (!_lexProfiles.TryGetValue(r.Seq, out var p) || !ReferenceEquals(p.Rec, r) || p.Gen != _lexGen)
                {
                    p = MakeLexProfile(r, opts);
                    _lexProfiles[r.Seq] = p;
                }

                profiles[i] = p;
            }

            var qIds = new int[qStems.Count];
            for (var k = 0; k < qIds.Length; k++)
            {
                qIds[k] = _lexTermIds.TryGetValue(qStems[k], out var id) ? id : -1;
            }

            return (profiles, qIds, _lexTermIds.Count);
        }
    }

    /// <summary>Caller holds _lexLock.</summary>
    private LexProfile MakeLexProfile(MemoryRecord rec, SearchOptions opts)
    {
        LexProfilesMade++;
        var ids = new List<int>(32);
        int l0 = 0, l1 = 0, l2 = 0;
        int end0, end1;
        if (opts.Fields)
        {
            LexField(rec.Text, ids, ref l0, opts);
            end0 = ids.Count;
            LexField(rec.Scope, ids, ref l1, opts);
            foreach (var e in rec.Entities) LexField(e, ids, ref l1, opts);
            LexField(rec.Kind, ids, ref l1, opts);
            foreach (var t in rec.Tags) LexField(t, ids, ref l1, opts);
            end1 = ids.Count;
            LexField(rec.Why, ids, ref l2, opts);
        }
        else
        {
            LexField(rec.Text, ids, ref l0, opts);
            LexField(rec.Scope, ids, ref l0, opts);
            foreach (var e in rec.Entities) LexField(e, ids, ref l0, opts);
            LexField(rec.Kind, ids, ref l0, opts);
            foreach (var t in rec.Tags) LexField(t, ids, ref l0, opts);
            LexField(rec.Why, ids, ref l0, opts);
            end0 = end1 = ids.Count;
        }

        return new LexProfile(rec, _lexGen, [.. ids], end0, end1, l0, l1, l2);
    }

    /// <summary>The term ids of one field's text, words found exactly as ScoreScopedDirect's CountField finds
    /// them.</summary>
    private void LexField(string text, List<int> ids, ref int totalLen, SearchOptions opts)
    {
        if (string.IsNullOrEmpty(text)) return;
        var mode = opts.Analyzer;
        if (mode != AnalyzerMode.None && text.AsSpan().ContainsAnyExceptInRange('\0', 'ͯ'))
        {
            foreach (var w in TextAnalyzer.Words(text, mode))
            {
                if (!_lexWordIds.TryGetValue(w, out var wt))
                {
                    wt = LexWordIds(w, mode);
                    _lexWordIds[w] = wt;
                }

                totalLen += wt.Length;
                ids.AddRange(wt);
            }

            return;
        }

        var lookup = _lexWordIds.GetAlternateLookup<ReadOnlySpan<char>>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var c = i < text.Length ? text[i] : ' ';
            var inner = c is '.' or '_' or '#' or '-' && start >= 0 && i + 1 < text.Length
                && char.IsLetterOrDigit(text[i + 1]);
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
                    wt = LexWordIds(w, mode);
                    _lexWordIds[w] = wt;
                }

                totalLen += wt.Length;
                ids.AddRange(wt);
                start = -1;
            }
        }
    }

    /// <summary>The ids of the terms the scorer's AnalyzeWord makes for one word (WordTerms: same terms, same
    /// count).</summary>
    private int[] LexWordIds(string word, AnalyzerMode mode)
    {
        var terms = WordTerms(word, mode);
        var ids = new int[terms.Length];
        for (var i = 0; i < terms.Length; i++)
        {
            if (!_lexTermIds.TryGetValue(terms[i], out var id))
            {
                id = _lexTermIds.Count;
                _lexTermIds[terms[i]] = id;
            }

            ids[i] = id;
        }

        return ids;
    }

    /// <summary>
    /// ScoreScopedDirect on profiles (opts.Normalize only): the same candidates are matched with the same term counts,
    /// field lengths and document frequencies, and scored by the same code, so the hits, their order and their scores
    /// are
    /// the same.
    /// </summary>
    private (List<ScopedMatch> Hits, bool Weak) ScoreScopedProfiled(
        string query,
        List<MemoryRecord> candidates,
        int candidateTop,
        SearchOptions opts)
    {
        var mode = opts.Analyzer;
        var qTokens = TextAnalyzer.Tokens(query, opts.Normalize, mode);
        if (qTokens.Count == 0 || candidates.Count == 0)
        {
            return ([], true);
        }

        var qStems = new List<string>(qTokens.Count);
        var qSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, norm) in qTokens)
        {
            if (qSeen.Add(norm)) qStems.Add(norm);
        }

        var m = qStems.Count;
        if (m == 0) return ([], true);

        var (profiles, qIds, termCount) = LexProfiles(candidates, qStems, opts);

        // The query terms' ids are stamped (this thread's arrays, sized to the numbering): an id read from a profile is
        // the
        // query term qi when its stamp is current.
        var marks = t_lexMarks;
        var qiOf = t_lexQi;
        if (marks is null || marks.Length < termCount)
        {
            var size = Math.Max(1024, (int)Math.Min(int.MaxValue, (long)termCount * 2));
            marks = t_lexMarks = new int[size];
            qiOf = t_lexQi = new int[size];
            t_lexStamp = 0;
        }

        if (t_lexStamp == int.MaxValue)
        {
            Array.Clear(marks);
            t_lexStamp = 0;
        }

        var stamp = ++t_lexStamp;
        for (var k = 0; k < m; k++)
        {
            var id = qIds[k];
            if (id < 0) continue;
            marks[id] = stamp;
            qiOf![id] = k;
        }

        var qLower = opts.Exact ? query.Trim().ToLowerInvariant() : "";
        var qRawWords = opts.Exact && m > 1
            ? TextAnalyzer.Words(query, mode).Select(static w => w.ToLowerInvariant()).Distinct(StringComparer.Ordinal)
                .ToArray()
            : [];

        // The exact-text bonus tests substrings; a test whose needle's mask is not inside the field's mask cannot
        // succeed
        // and is skipped (a null mask: always tested).
        var qLowerMask = qLower.Length > 0 ? SubstringMask.Of(qLower) : null;
        var qWordMasks = new SubstringMask?[qRawWords.Length];
        for (var k = 0; k < qRawWords.Length; k++) qWordMasks[k] = SubstringMask.Of(qRawWords[k]);

        var df = new int[m];
        long sumLen0 = 0, sumLen1 = 0, sumLen2 = 0;

        // The matched candidates' term counts, three rows of m per candidate, in one buffer (no arrays per candidate).
        var stride = 3 * m;
        var tfBuf = new int[Math.Max(stride * 64, stride)];
        var matchedAt = new List<int>(Math.Min(candidates.Count, 1024));
        var distinctOf = new List<int>(Math.Min(candidates.Count, 1024));
        var bonusOf = new List<double>(Math.Min(candidates.Count, 1024));
        var matchedFlag = new bool[m];

        for (var ci = 0; ci < profiles.Length; ci++)
        {
            var p = profiles[ci];
            sumLen0 += p.Len0;
            sumLen1 += p.Len1;
            sumLen2 += p.Len2;

            var pIds = p.Ids;
            var first = -1;
            for (var k = 0; k < pIds.Length; k++)
            {
                if (marks[pIds[k]] == stamp)
                {
                    first = k;
                    break;
                }
            }

            if (first < 0) continue;

            var at = matchedAt.Count * stride;
            if (at + stride > tfBuf.Length) Array.Resize(ref tfBuf, tfBuf.Length * 2);
            Array.Clear(matchedFlag);
            for (var k = first; k < pIds.Length; k++)
            {
                var id = pIds[k];
                if (marks[id] != stamp) continue;
                var qi = qiOf![id];
                var field = k < p.End0 ? 0 : k < p.End1 ? 1 : 2;
                tfBuf[at + field * m + qi]++;
                matchedFlag[qi] = true;
            }

            var distinctHit = 0;
            for (var qi = 0; qi < m; qi++)
            {
                if (matchedFlag[qi])
                {
                    df[qi]++;
                    distinctHit++;
                }
            }

            var rec = p.Rec;
            double exactBonus = 0;
            if (opts.Exact && qLower.Length > 0)
            {
                // ScoreScopedDirect's tests (pure, so their order does not matter), each skipped when the field's mask
                // shows it cannot succeed.
                if ((SubstringMask.MayContain(p.TextMask, qLowerMask)
                    && rec.Text.Contains(qLower, StringComparison.OrdinalIgnoreCase)) ||
                    (SubstringMask.MayContain(p.OtherMask, qLowerMask) &&
                     (rec.Why.Contains(qLower, StringComparison.OrdinalIgnoreCase)
                         || rec.Scope.Contains(qLower, StringComparison.OrdinalIgnoreCase))))
                {
                    exactBonus += opts.ExactQuery;
                }

                if (qRawWords.Length > 0)
                {
                    var exactWordsHit = 0;
                    for (var k = 0; k < qRawWords.Length; k++)
                    {
                        var w = qRawWords[k];
                        var wm = qWordMasks[k];
                        if ((SubstringMask.MayContain(p.TextMask, wm)
                            && rec.Text.Contains(w, StringComparison.OrdinalIgnoreCase)) ||
                            (SubstringMask.MayContain(p.OtherMask, wm)
                                && (rec.Scope.Contains(w, StringComparison.OrdinalIgnoreCase)
                                || EntityEquals(rec.Entities, w))))
                        {
                            exactWordsHit++;
                        }
                    }

                    exactBonus += exactWordsHit * opts.ExactWord;
                }
            }

            matchedAt.Add(ci);
            distinctOf.Add(distinctHit);
            bonusOf.Add(exactBonus);
        }

        if (matchedAt.Count == 0) return ([], true);

        // From here as FinishScopedScores, on the buffer.
        double n = candidates.Count;
        var avg0 = Math.Max(1.0, sumLen0 / n);
        var avg1 = Math.Max(1.0, sumLen1 / n);
        var avg2 = Math.Max(1.0, sumLen2 / n);
        var idf = new double[m];
        for (var qi = 0; qi < m; qi++)
        {
            idf[qi] = Math.Log(1.0 + (n - df[qi] + 0.5) / (df[qi] + 0.5));
        }

        var scores = new double[matchedAt.Count];
        var order = new List<int>(matchedAt.Count);
        for (var j = 0; j < scores.Length; j++)
        {
            var p = profiles[matchedAt[j]];
            var tf = tfBuf.AsSpan(j * stride, stride);
            scores[j] = ScopedScore(
                bonusOf[j], tf[..m], tf.Slice(m, m), tf.Slice(2 * m, m), p.Len0, p.Len1, p.Len2, avg0, avg1, avg2, idf,
                opts);
            order.Add(j);
        }

        // Same items and order as OrderByDescending(Score).ThenBy(Seq).Take(candidateTop).
        var top = TopSorted(order, candidateTop, (a, b) =>
        {
            var c = scores[b].CompareTo(scores[a]);
            return c != 0 ? c : profiles[matchedAt[a]].Rec.Seq.CompareTo(profiles[matchedAt[b]].Rec.Seq);
        });

        var topHits = new List<ScopedMatch>(top.Count);
        foreach (var j in top)
        {
            var p = profiles[matchedAt[j]];
            topHits.Add(new ScopedMatch(
                p.Rec, [], [], [], p.Len0, p.Len1, p.Len2, bonusOf[j], distinctOf[j])
            { Score = scores[j] });
        }

        var topCov = topHits[0].MatchedDistinct / (double)m;
        var weak = topHits[0].Score < opts.WeakScore && topCov < opts.WeakCoverage;
        return (topHits, weak);
    }

    /// <summary><c>Entities.Any(e => e.Equals(w, OrdinalIgnoreCase))</c> without a closure.</summary>
    private static bool EntityEquals(string[] entities, string w)
    {
        foreach (var e in entities)
        {
            if (e.Equals(w, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>
    /// Which chars, char pairs and triples (ASCII, lower-cased; pairs and triples hashed to 128 and 256 bits) occur in
    /// some
    /// strings. A string that one of them contains ignoring case has all its chars, pairs and triples in the mask, so a
    /// needle whose mask is not inside a field's mask is not in that field. ASCII only: a string with any other char
    /// gives
    /// no mask (null), and then the test always runs (ignoring case outside ASCII is not a per-char lower-casing).
    /// </summary>
    internal sealed class SubstringMask
    {
        private ulong _c0, _c1, _p0, _p1, _t0, _t1, _t2, _t3;

        /// <summary>The mask of one needle; null when it is empty or not ASCII (no filtering then).</summary>
        public static SubstringMask? Of(string s)
        {
            if (s.Length == 0 || !System.Text.Ascii.IsValid(s)) return null;
            var m = new SubstringMask();
            m.Add(s);
            return m;
        }

        /// <summary>The mask of a record's text (null if it is not ASCII).</summary>
        public static SubstringMask? OfText(MemoryRecord r) => Of(r.Text)
            ?? (r.Text.Length == 0 ? new SubstringMask() : null);

        /// <summary>The mask of a record's other searched strings: why, scope, entities (null if any is not
        /// ASCII).</summary>
        public static SubstringMask? OfOther(MemoryRecord r)
        {
            if (!System.Text.Ascii.IsValid(r.Why) || !System.Text.Ascii.IsValid(r.Scope)) return null;
            foreach (var e in r.Entities)
            {
                if (!System.Text.Ascii.IsValid(e)) return null;
            }

            var m = new SubstringMask();
            m.Add(r.Why);
            m.Add(r.Scope);
            foreach (var e in r.Entities) m.Add(e);
            return m;
        }

        private void Add(string s)
        {
            for (var i = 0; i < s.Length; i++)
            {
                var a = Lower(s[i]);
                if (a < 64) _c0 |= 1UL << a;
                else _c1 |= 1UL << (a - 64);
                if (i + 1 >= s.Length) continue;
                var b = Lower(s[i + 1]);
                var pair = (int)(((uint)(a | (b << 7)) * 2654435761u) >> 25);
                if (pair < 64) _p0 |= 1UL << pair;
                else _p1 |= 1UL << (pair - 64);
                if (i + 2 >= s.Length) continue;
                var c = Lower(s[i + 2]);
                var tri = (int)(((uint)(a | (b << 7) | (c << 14)) * 2246822519u) >> 24);
                switch (tri >> 6)
                {
                    case 0: _t0 |= 1UL << tri; break;
                    case 1: _t1 |= 1UL << (tri - 64); break;
                    case 2: _t2 |= 1UL << (tri - 128); break;
                    default: _t3 |= 1UL << (tri - 192); break;
                }
            }
        }

        private static int Lower(char c) => c is >= 'A' and <= 'Z' ? c + 32 : c;

        /// <summary>False only if a needle with mask <paramref name="needle"/> cannot be in a string with mask
        /// <paramref name="field"/> (either null: true).</summary>
        public static bool MayContain(SubstringMask? field, SubstringMask? needle) =>
            field is null || needle is null ||
            ((field._c0 & needle._c0) == needle._c0 && (field._c1 & needle._c1) == needle._c1 &&
             (field._p0 & needle._p0) == needle._p0 && (field._p1 & needle._p1) == needle._p1 &&
             (field._t0 & needle._t0) == needle._t0 && (field._t1 & needle._t1) == needle._t1 &&
             (field._t2 & needle._t2) == needle._t2 && (field._t3 & needle._t3) == needle._t3);
    }
}
