using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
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

public sealed partial class OmlMemoryEngine
{
    private bool ComputeWeakFromLexicalFlag(string query, List<MemoryHit> hits, bool lexicalWeak)
    {
        if (hits.Count == 0) return true;

        var topRec = hits[0].Record;
        var lexicalCov = ComputeLexicalCoverage(query, topRec, Mode);
        if (lexicalCov >= _options.SearchOptions.WeakCoverage)
        {
            return false;
        }

        if (_options.SearchOptions.Embedder is { } embedder)
        {
            var dim = embedder.Dimensions;
            if (dim > 0)
            {
                var qVec = new float[dim];
                var dVec = new float[dim];
                embedder.Embed(query.AsSpan(), qVec);
                var docText = BuildEmbeddableText(topRec);
                embedder.Embed(docText.AsSpan(), dVec);
                var cos = DotFloat(qVec, dVec);
                // A fused score alone is not evidence. Semantic similarity decides when the hit shares no query
                // term (pure paraphrase) or when lexical overlap is substantial. A hit that shares only a stray
                // word or two while missing nearly every other query term is a topical lure (same "warehouse",
                // different subject): there the lexical side disagrees, so the semantic score must clear a higher bar.
                var need = _options.SemanticStrongThreshold;
                if (lexicalCov > 0 && lexicalCov < _options.LexicalAgreementFloor)
                {
                    need += _options.LexicalDisagreementMargin;
                }

                return cos < need;
            }
        }

        return lexicalWeak;
    }

    /// <summary>One scoped BM25F candidate (a class, so the cold path uses shared generic code).</summary>
    private sealed class ScopedMatch(
        MemoryRecord rec, int[] tf0, int[] tf1, int[] tf2, int len0, int len1, int len2, double exactBonus,
        int matchedDistinct)
    {
        public MemoryRecord Rec { get; } = rec;
        public int[] Tf0 { get; } = tf0;
        public int[] Tf1 { get; } = tf1;
        public int[] Tf2 { get; } = tf2;
        public int Len0 { get; } = len0;
        public int Len1 { get; } = len1;
        public int Len2 { get; } = len2;
        public double ExactBonus { get; } = exactBonus;
        public int MatchedDistinct { get; } = matchedDistinct;
        public double Score { get; set; }
    }

    /// <summary>
    /// The tokens of one word: how many, and the query-term index of each one that matches the query.
    /// </summary>
    private sealed class WordMatch(int count, int[] queryIdx)
    {
        public int Count { get; } = count;
        public int[] QueryIdx { get; } = queryIdx;
    }

    private static (List<ScopedMatch> Hits, bool Weak) ScoreScopedDirect(
        string query,
        IReadOnlyList<MemoryRecord> candidates,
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

        var qLookup = m > 6 ? new Dictionary<string, int>(m, StringComparer.Ordinal) : null;
        if (qLookup is not null)
        {
            for (var i = 0; i < m; i++) qLookup[qStems[i]] = i;
        }

        var qLower = opts.Exact ? query.Trim().ToLowerInvariant() : "";
        var qRawWords = opts.Exact && m > 1
            ? TextAnalyzer.Words(query, mode).Select(static w => w.ToLowerInvariant())
                .Distinct(StringComparer.Ordinal).ToArray()
            : [];

        var df = new int[m];
        long sumLen0 = 0, sumLen1 = 0, sumLen2 = 0;
        var matched = new List<ScopedMatch>(Math.Min(candidates.Count, 128));

        var scratchTf0 = new int[m];
        var scratchTf1 = new int[m];
        var scratchTf2 = new int[m];
        var matchedFlag = new bool[m];

        // The same tokens as TextAnalyzer.Tokens(text, normalize: true) (words, then identifier parts, then the joined
        // form), but each distinct word is split, stemmed and matched against the query once per call, and words are
        // looked up as spans: a scope repeats a small vocabulary, so most words cost one hash lookup, no allocation.
        Dictionary<string, WordMatch>? wordCache = null;
        Dictionary<string, WordMatch>.AlternateLookup<ReadOnlySpan<char>> wordLookup = default;

        int FindQueryStem(string norm)
        {
            if (qLookup is not null)
            {
                return qLookup.TryGetValue(norm, out var found) ? found : -1;
            }

            for (var k = 0; k < m; k++)
            {
                if (string.Equals(qStems[k], norm, StringComparison.Ordinal)) return k;
            }

            return -1;
        }

        WordMatch AnalyzeWord(string word)
        {
            var parts = TextAnalyzer.Parts(word);
            var queryIdx = new List<int>(2);
            var count = 0;
            foreach (var part in parts)
            {
                var lower = TextAnalyzer.Lower(part, mode);
                if (TextAnalyzer.IsStopWord(lower)) continue;
                count++;
                var qi = FindQueryStem(TextAnalyzer.Stem(lower, mode));
                if (qi >= 0) queryIdx.Add(qi);
            }

            if (parts.Count > 1)
            {
                count++;
                var qi = FindQueryStem(TextAnalyzer.Stem(TextAnalyzer.Norm(word, mode), mode));
                if (qi >= 0) queryIdx.Add(qi);
            }

            return new WordMatch(count, queryIdx.ToArray());
        }

        void CountField(string text, int[] dest, ref int totalLen)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (opts.Normalize)
            {
                if (wordCache is null)
                {
                    wordCache = new Dictionary<string, WordMatch>(256, StringComparer.Ordinal);
                    wordLookup = wordCache.GetAlternateLookup<ReadOnlySpan<char>>();
                }

                // Text with letters the script rules act on (Greek and beyond: CJK, Georgian) takes the analyzer's own
                // word scan; Latin and Cyrillic text keeps the span fast path below, which gives the same words.
                if (mode != AnalyzerMode.None && text.AsSpan().ContainsAnyExceptInRange('\0', 'ͯ'))
                {
                    foreach (var w in TextAnalyzer.Words(text, mode))
                    {
                        if (!wordCache.TryGetValue(w, out var wmScript))
                        {
                            wmScript = AnalyzeWord(w);
                            wordCache[w] = wmScript;
                        }

                        totalLen += wmScript.Count;
                        foreach (var qi in wmScript.QueryIdx)
                        {
                            dest[qi]++;
                            matchedFlag[qi] = true;
                        }
                    }

                    return;
                }

                // Word boundaries exactly as TextAnalyzer.Words.
                var start = -1;
                for (var i = 0; i <= text.Length; i++)
                {
                    var c = i < text.Length ? text[i] : ' ';
                    var inner = c is '.' or '_' or '#' or '-' && start >= 0 && i + 1 < text.Length &&
                                char.IsLetterOrDigit(text[i + 1]);
                    if (char.IsLetterOrDigit(c) || inner)
                    {
                        if (start < 0) start = i;
                        continue;
                    }

                    if (start >= 0)
                    {
                        var span = text.AsSpan(start, i - start);
                        if (!wordLookup.TryGetValue(span, out var wm))
                        {
                            wm = AnalyzeWord(span.ToString());
                            wordLookup[span] = wm;
                        }

                        totalLen += wm.Count;
                        foreach (var qi in wm.QueryIdx)
                        {
                            dest[qi]++;
                            matchedFlag[qi] = true;
                        }

                        start = -1;
                    }
                }

                return;
            }

            var toks = TextAnalyzer.Tokens(text, opts.Normalize, mode);
            totalLen += toks.Count;
            foreach (var (_, norm) in toks)
            {
                var qi = -1;
                if (qLookup is not null)
                {
                    if (!qLookup.TryGetValue(norm, out qi)) continue;
                }
                else
                {
                    for (var k = 0; k < m; k++)
                    {
                        if (string.Equals(qStems[k], norm, StringComparison.Ordinal))
                        {
                            qi = k;
                            break;
                        }
                    }

                    if (qi < 0) continue;
                }

                dest[qi]++;
                matchedFlag[qi] = true;
            }
        }

        foreach (var rec in candidates)
        {
            Array.Clear(scratchTf0);
            Array.Clear(scratchTf1);
            Array.Clear(scratchTf2);
            Array.Clear(matchedFlag);

            int l0 = 0, l1 = 0, l2 = 0;
            if (opts.Fields)
            {
                CountField(rec.Text, scratchTf0, ref l0);
                CountField(rec.Scope, scratchTf1, ref l1);
                foreach (var e in rec.Entities) CountField(e, scratchTf1, ref l1);
                CountField(rec.Kind, scratchTf1, ref l1);
                foreach (var t in rec.Tags) CountField(t, scratchTf1, ref l1);
                CountField(rec.Why, scratchTf2, ref l2);
            }
            else
            {
                CountField(rec.Text, scratchTf0, ref l0);
                CountField(rec.Scope, scratchTf0, ref l0);
                foreach (var e in rec.Entities) CountField(e, scratchTf0, ref l0);
                CountField(rec.Kind, scratchTf0, ref l0);
                foreach (var t in rec.Tags) CountField(t, scratchTf0, ref l0);
                CountField(rec.Why, scratchTf0, ref l0);
            }

            sumLen0 += l0;
            sumLen1 += l1;
            sumLen2 += l2;

            var distinctHit = 0;
            for (var qi = 0; qi < m; qi++)
            {
                if (matchedFlag[qi])
                {
                    df[qi]++;
                    distinctHit++;
                }
            }

            if (distinctHit == 0) continue;

            double exactBonus = 0;
            if (opts.Exact && qLower.Length > 0)
            {
                if (rec.Text.Contains(qLower, StringComparison.OrdinalIgnoreCase) ||
                    rec.Why.Contains(qLower, StringComparison.OrdinalIgnoreCase) ||
                    rec.Scope.Contains(qLower, StringComparison.OrdinalIgnoreCase))
                {
                    exactBonus += opts.ExactQuery;
                }

                if (qRawWords.Length > 0)
                {
                    var exactWordsHit = 0;
                    foreach (var w in qRawWords)
                    {
                        if (rec.Text.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                            rec.Scope.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                            rec.Entities.Any(e => e.Equals(w, StringComparison.OrdinalIgnoreCase)))
                        {
                            exactWordsHit++;
                        }
                    }

                    exactBonus += exactWordsHit * opts.ExactWord;
                }
            }

            matched.Add(new ScopedMatch(
                rec, (int[])scratchTf0.Clone(), (int[])scratchTf1.Clone(), (int[])scratchTf2.Clone(), l0, l1, l2,
                exactBonus, distinctHit));
        }

        return FinishScopedScores(matched, candidates.Count, df, sumLen0, sumLen1, sumLen2, m, candidateTop, opts);
    }

    /// <summary>One candidate's BM25F score (the one formula both scoped scorers use).</summary>
    private static double ScopedScore(
        double exactBonus,
        ReadOnlySpan<int> tf0,
        ReadOnlySpan<int> tf1,
        ReadOnlySpan<int> tf2,
        int len0,
        int len1,
        int len2,
        double avg0,
        double avg1,
        double avg2,
        double[] idf,
        SearchOptions opts)
    {
        var k1 = opts.K1;
        var score = exactBonus;
        for (var qi = 0; qi < idf.Length; qi++)
        {
            double normTf = 0;
            if (tf0[qi] > 0) normTf += opts.TitleWeight * tf0[qi] / (1.0 - opts.TitleB + opts.TitleB * (len0 / avg0));
            if (tf1[qi] > 0) normTf += opts.KeysWeight * tf1[qi] / (1.0 - opts.KeysB + opts.KeysB * (len1 / avg1));
            if (tf2[qi] > 0) normTf += opts.BodyWeight * tf2[qi] / (1.0 - opts.BodyB + opts.BodyB * (len2 / avg2));
            if (normTf > 0)
            {
                score += idf[qi] * ((normTf * (k1 + 1.0)) / (normTf + k1));
            }
        }

        return score;
    }

    /// <summary>The BM25F scores of the matched candidates and the top of them (shared by both scoped
    /// scorers).</summary>
    private static (List<ScopedMatch> Hits, bool Weak) FinishScopedScores(
        List<ScopedMatch> matched,
        int candidateCount,
        int[] df,
        long sumLen0,
        long sumLen1,
        long sumLen2,
        int m,
        int candidateTop,
        SearchOptions opts)
    {
        if (matched.Count == 0) return ([], true);

        double n = candidateCount;
        var avg0 = Math.Max(1.0, sumLen0 / n);
        var avg1 = Math.Max(1.0, sumLen1 / n);
        var avg2 = Math.Max(1.0, sumLen2 / n);
        var idf = new double[m];
        for (var qi = 0; qi < m; qi++)
        {
            idf[qi] = Math.Log(1.0 + (n - df[qi] + 0.5) / (df[qi] + 0.5));
        }

        foreach (var c in matched)
        {
            c.Score = ScopedScore(
                c.ExactBonus, c.Tf0, c.Tf1, c.Tf2, c.Len0, c.Len1, c.Len2, avg0, avg1, avg2, idf, opts);
        }

        // Same items and order as OrderByDescending(Score).ThenBy(Seq).Take(candidateTop).
        var topHits = TopSorted(matched, candidateTop, static (a, b) =>
        {
            var c = b.Score.CompareTo(a.Score);
            return c != 0 ? c : a.Rec.Seq.CompareTo(b.Rec.Seq);
        });

        var topCov = topHits[0].MatchedDistinct / (double)m;
        var weak = topHits[0].Score < opts.WeakScore && topCov < opts.WeakCoverage;
        return (topHits, weak);
    }

    private bool ComputeWeak(string query, List<MemoryHit> hits, SearchResult sr) =>
        ComputeWeakFromLexicalFlag(query, hits, sr.Weak);

    private static double ComputeLexicalCoverage(string query, MemoryRecord rec, AnalyzerMode mode)
    {
        // Recall-path only (ComputeWeakFromLexicalFlag), never nested inside the add-time scans, so the shared
        // per-thread term scratch is free here; same terms, same set contents, same coverage ratio as before.
        IReadOnlyList<string> qTerms = TextAnalyzer.Terms(query, true, mode);
        if (qTerms.Count == 0)
        {
            var fb = new List<string>();
            foreach (var w in TextAnalyzer.Words(query, mode))
            {
                var nw = TextAnalyzer.Norm(w, mode);
                if (nw.Length > 0) fb.Add(nw);
            }

            qTerms = fb;
        }

        if (qTerms.Count == 0) return 0.0;

        var docTerms = ClearedTermScratch();
        foreach (var t in TextAnalyzer.Terms(rec.Text, true, mode)) docTerms.Add(t);
        foreach (var t in TextAnalyzer.Terms(rec.Why, true, mode)) docTerms.Add(t);
        foreach (var t in TextAnalyzer.Terms(rec.Scope, true, mode)) docTerms.Add(t);
        foreach (var e in rec.Entities)
        {
            foreach (var t in TextAnalyzer.Terms(e, true, mode)) docTerms.Add(t);
        }

        var matched = 0;
        for (var i = 0; i < qTerms.Count; i++)
        {
            if (docTerms.Contains(qTerms[i])) matched++;
        }

        return matched / (double)qTerms.Count;
    }

    private static string BuildEmbeddableText(MemoryRecord r)
    {
        var sb = new StringBuilder(r.Text.Length + 64);
        sb.Append(r.Text);
        if (r.Scope.Length > 0) sb.Append(' ').Append(r.Scope);
        foreach (var e in r.Entities) sb.Append(' ').Append(e);
        if (r.Why.Length > 0) sb.Append(' ').Append(r.Why);
        return sb.ToString();
    }

    private static double DotFloat(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var n = Math.Min(a.Length, b.Length);
        var i = 0;
        var vLen = Vector<float>.Count;
        double sum = 0;

        if (Vector.IsHardwareAccelerated && n >= vLen)
        {
            var acc = Vector<float>.Zero;
            for (; i <= n - vLen; i += vLen)
            {
                var va = new Vector<float>(a.Slice(i, vLen));
                var vb = new Vector<float>(b.Slice(i, vLen));
                acc += va * vb;
            }

            sum = Vector.Sum(acc);
        }

        for (; i < n; i++)
        {
            sum += a[i] * b[i];
        }

        return sum;
    }

    /// <summary>
    /// Query expansion along entity links, for a query that names no known entity: the entities of the best hits seed
    /// the graph's activation, and the records it reaches that the direct pass did not find join the list, scored below
    /// the best direct hit by <see cref="MemoryOptions.ExpansionWeight"/>. Records already found keep their score.
    /// </summary>
    private void ExpandAlongEntities(
        List<(MemoryRecord Record, double Score, string Snippet)> scored,
        DateTime at,
        string? scope,
        string? kind,
        int maxSeq)
    {
        EnsureGraphBuilt();
        if (_graph.EntityCount == 0) return;

        var seeds = scored
            .OrderByDescending(static s => s.Score)
            .Take(Math.Max(1, _options.ExpansionSeeds))
            .Select(static s => s.Record.Seq)
            .ToList();
        var anchor = scored.Max(static s => s.Score);
        var activation = _graph.SpreadActivation(
            [],
            seeds,
            seq => _liveBySeq.TryGetValue(seq, out var rec) && IsLiveAt(rec, at) && MatchesScopeKind(rec, scope, kind)
                ? rec
                : null,
            trapIntent: false);
        if (activation.Count == 0) return;

        var have = new HashSet<int>(scored.Select(static s => s.Record.Seq));
        var maxGraph = Math.Max(1e-9, activation.Values.Max());
        var added = 0;
        foreach (var (seq, raw) in activation.OrderByDescending(static kv => kv.Value)
                     .ThenByDescending(static kv => kv.Key))
        {
            if (added >= _options.ExpansionMax) break;
            if (have.Contains(seq) || !_liveBySeq.TryGetValue(seq, out var rec)) continue;
            var recency = 1.0 + 0.02 * ((double)rec.Seq / maxSeq);
            var conf = 0.96 + 0.04 * (Math.Clamp(rec.Confidence, 0, 100) / 100.0);
            scored.Add((rec, anchor * _options.ExpansionWeight * (raw / maxGraph) * recency * conf, rec.Text));
            added++;
        }
    }
}
