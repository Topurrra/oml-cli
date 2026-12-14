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
    /// <summary>
    /// Which cursors (by <see cref="TermCursor.Order"/>) are proximity terms, or null when a proximity term this
    /// segment holds has no cursor: then a document with one cursor term could still get the bonus. The proximity bonus
    /// needs
    /// two proximity terms in the document, so a document that can hold at most one of them is bounded without it.
    /// </summary>
    private bool[]? ProximityCursors(ReadOnlySpan<byte> span, TermCursor[] cursors, List<string> primaryTerms)
    {
        if (cursors.Length == 0) return null;
        var flags = new bool[cursors.Length];
        foreach (var t in primaryTerms)
        {
            var tid = LookupTermId(span, t);
            if (tid < 0) continue;
            var found = false;
            foreach (var c in cursors)
            {
                if (c.TermId != tid) continue;
                if ((uint)c.Order >= (uint)flags.Length) return null;
                flags[c.Order] = true;
                found = true;
            }

            if (!found)
            {
                var meta = ReadTermMeta(span, tid);
                if (meta.Df > 0 && meta.BlockCount > 0) return null;
            }
        }

        return flags;
    }

    private static List<string> CollectRequiredPhraseTerms(ReadOnlySpan<byte> span, ParsedQuery parsed)
    {
        // Note: phrase terms are already part of PositiveText, so Weights already contains them.
        return [];
    }

    private void CollectPhraseDocs(ReadOnlySpan<byte> span, string phrase, HashSet<int> dest)
    {
        var phraseTerms = PhrasePrimaryTerms(phrase);
        if (phraseTerms.Length == 0) return;

        if (phraseTerms.Length == 1)
        {
            var tid = LookupTermId(span, phraseTerms[0]);
            if (tid >= 0) CollectAllDocsForTerm(span, tid, dest);
            return;
        }

        var tids = new int[phraseTerms.Length];
        for (var i = 0; i < phraseTerms.Length; i++)
        {
            tids[i] = LookupTermId(span, phraseTerms[i]);
            if (tids[i] < 0) return;
        }

        var cursors = new TermCursor[tids.Length];
        for (var i = 0; i < tids.Length; i++)
        {
            var m = ReadTermMeta(span, tids[i]);
            cursors[i] = new TermCursor(span, _header, tids[i], 1.0, 1.0, m);
        }

        try
        {
            var doc = 0;
            while (doc < _header.DocCount)
            {
                var maxDoc = -1;
                var allSame = true;
                for (var i = 0; i < cursors.Length; i++)
                {
                    cursors[i].AdvanceTo(doc);
                    if (cursors[i].CurrentDocId == int.MaxValue) return;
                    if (cursors[i].CurrentDocId > maxDoc) maxDoc = cursors[i].CurrentDocId;
                    if (i > 0 && cursors[i].CurrentDocId != cursors[0].CurrentDocId) allSame = false;
                }

                if (!allSame)
                {
                    doc = maxDoc;
                    continue;
                }

                if (CheckPhraseAlignedAtCursors(cursors))
                {
                    dest.Add(cursors[0].CurrentDocId);
                }

                doc = cursors[0].CurrentDocId + 1;
            }
        }
        finally
        {
            foreach (var c in cursors) c.Dispose();
        }
    }

    private bool MatchesAllPositivePhrases(ReadOnlySpan<byte> span, int docId, List<string> phrases)
    {
        foreach (var phrase in phrases)
        {
            var terms = PhrasePrimaryTerms(phrase);
            if (terms.Length == 0) continue;

            if (terms.Length == 1)
            {
                var tid = LookupTermId(span, terms[0]);
                if (tid < 0 || !TermContainsDoc(span, tid, docId)) return false;
                continue;
            }

            var cursors = new TermCursor[terms.Length];
            var valid = true;
            try
            {
                for (var i = 0; i < terms.Length; i++)
                {
                    var tid = LookupTermId(span, terms[i]);
                    if (tid < 0) { valid = false; break; }
                    cursors[i] = new TermCursor(span, _header, tid, 1.0, 1.0, ReadTermMeta(span, tid));
                    cursors[i].AdvanceTo(docId);
                    if (cursors[i].CurrentDocId != docId) { valid = false; break; }
                }

                if (!valid || !CheckPhraseAlignedAtCursors(cursors)) return false;
            }
            finally
            {
                foreach (var c in cursors) c?.Dispose();
            }
        }

        return true;
    }

    private string[] PhrasePrimaryTerms(string phrase)
    {
        if (!_options.Normalize)
        {
            // Without normalisation the index holds the lower-cased words themselves at consecutive positions (no
            // stems, no stop words dropped), so a phrase or +word must be looked up the same way.
            return TextAnalyzer.Terms(phrase, normalize: false, Mode).ToArray();
        }

        var list = new List<string>();
        var mode = Mode;
        foreach (var word in TextAnalyzer.Words(phrase, mode))
        {
            foreach (var part in TextAnalyzer.Parts(word))
            {
                var lower = TextAnalyzer.Lower(part, mode);
                if (!TextAnalyzer.IsStopWord(lower))
                {
                    list.Add(TextAnalyzer.Stem(lower, mode));
                }
            }
        }

        return list.ToArray();
    }

    private static bool CheckPhraseAlignedAtCursors(TermCursor[] cursors)
    {
        var p0 = cursors[0].CurrentPositions();
        if (p0.Length == 0) return false;

        foreach (var startPos in p0)
        {
            var matched = true;
            for (var k = 1; k < cursors.Length; k++)
            {
                if (!ContainsPos(cursors[k].CurrentPositions(), startPos + k))
                {
                    matched = false;
                    break;
                }
            }

            if (matched) return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsPos(ReadOnlySpan<int> positions, int target)
    {
        for (var i = 0; i < positions.Length; i++)
        {
            if (positions[i] == target) return true;
            if (positions[i] > target) return false;
        }

        return false;
    }

    /// <summary>
    /// Adds the proximity bonus to the top candidates. With <paramref name="skipRank"/> &gt; 0, a tier-0 candidate
    /// whose score plus the largest bonus stays below the skipRank-th best tier-0 score is left unboosted (it cannot
    /// reach
    /// that rank); returns that score when it skipped any, so the caller shows nothing below it, else NaN.
    /// </summary>
    private double ApplyProximityBoost(
        ReadOnlySpan<byte> span,
        List<CandidateDoc> candidates,
        List<string> primaryTerms,
        int top,
        int skipRank = 0,
        GlobalSearchStats? globalStats = null,
        SharedTopK? shared = null)
    {
        if (primaryTerms.Count < 2 || candidates.Count == 0) return double.NaN;

        // At most the first 8 query terms count. Under global statistics those are the first 8 terms the whole store
        // has (not this segment), so a segment scores a document as one segment holding all of them would.
        var tidList = new List<int>(8);
        var present = 0;
        foreach (var t in primaryTerms)
        {
            if (globalStats is not null)
            {
                if (globalStats.GlobalDf.GetValueOrDefault(t) <= 0) continue;
                present++;
            }

            var id = LookupTermId(span, t);
            if (id >= 0 && !tidList.Contains(id))
            {
                tidList.Add(id);
                if (globalStats is null && tidList.Count == 8) break;
            }

            if (globalStats is not null && present == 8) break;
        }

        if (tidList.Count < 2) return double.NaN;

        // Sort top candidates descending to only load positions for at most top 40
        candidates.Sort(static (a, b) =>
        {
            var cmp = b.Tier.CompareTo(a.Tier);
            if (cmp != 0) return cmp;
            cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.DocId.CompareTo(b.DocId);
        });

        var limit = Math.Min(Math.Max(128, top * 8), candidates.Count);
        var cursors = new TermCursor[tidList.Count];
        for (var i = 0; i < tidList.Count; i++)
        {
            cursors[i] = new TermCursor(span, _header, tidList[i], 1.0, 1.0, ReadTermMeta(span, tidList[i]));
        }

        var skipped = false;
        try
        {
            // Visit the top `limit` candidates in strictly ascending DocId order so each TermCursor
            // makes a single monotonic forward pass without needing resets or skipping resets on continue.
            var skipBelow = double.NegativeInfinity;
            if (skipRank > 0)
            {
                var seen = 0;
                for (var i = 0; i < candidates.Count; i++)
                {
                    if (candidates[i].Tier == 0 && ++seen == skipRank)
                    {
                        skipBelow = candidates[i].Score;
                        break;
                    }
                }

                // The k-th best score of all sources is never below this segment's own.
                if (shared is not null && shared.Kth > skipBelow)
                {
                    skipBelow = shared.Kth;
                }
            }

            var evalList = new List<int>(limit);
            for (var i = 0; i < limit; i++)
            {
                var c = candidates[i];
                if (c.Tier == 0 && c.Score + _options.ProximityWeight < skipBelow)
                {
                    skipped = true;
                    continue;
                }

                evalList.Add(i);
            }

            var evalOrder = evalList.ToArray();
            Array.Sort(evalOrder, (a, b) => candidates[a].DocId.CompareTo(candidates[b].DocId));

            // Cursors holding the candidate with at least one position; their position spans stay valid until they
            // move.
            Span<int> withPos = stackalloc int[cursors.Length];
            foreach (var ci in evalOrder)
            {
                var docId = candidates[ci].DocId;
                var termCount = 0;

                for (var ti = 0; ti < cursors.Length; ti++)
                {
                    cursors[ti].AdvanceTo(docId);
                    if (cursors[ti].CurrentDocId == docId && cursors[ti].CurrentPositions().Length > 0)
                    {
                        withPos[termCount++] = ti;
                    }
                }

                if (termCount < 2) continue;

                // Count pairs of distinct query terms occurring within distance <= 2 in the same field
                var closePairs = 0;
                for (var a = 0; a < termCount - 1; a++)
                {
                    for (var b = a + 1; b < termCount; b++)
                    {
                        if (HasClosePair(
                            cursors[withPos[a]].CurrentPositions(),
                            cursors[withPos[b]].CurrentPositions(),
                            maxDist: 2))
                        {
                            closePairs++;
                        }
                    }
                }

                if (closePairs > 0)
                {
                    var totalPairs = termCount * (termCount - 1) / 2.0;
                    var bonus = _options.ProximityWeight * (closePairs / totalPairs);
                    var old = candidates[ci];
                    candidates[ci] = new CandidateDoc(old.DocId, old.Tier, old.Score + bonus);
                }
            }

            return skipped ? skipBelow : double.NaN;
        }
        finally
        {
            foreach (var c in cursors) c.Dispose();
        }
    }

    private static bool HasClosePair(ReadOnlySpan<int> pa, ReadOnlySpan<int> pb, int maxDist)
    {
        int i = 0, j = 0;
        while (i < pa.Length && j < pb.Length)
        {
            var diff = Math.Abs(pa[i] - pb[j]);
            if (diff <= maxDist) return true;
            if (pa[i] < pb[j]) i++;
            else j++;
        }

        return false;
    }
}
