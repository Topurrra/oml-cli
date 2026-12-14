using OmlMemory.Contradiction;
using OmlMemory.Models;

namespace OmlMemory.Engine;

// The add-time scans over a ScanTable (see there): same records and same decisions as the id scans and the string
// scans, without a lookup, lock or allocation per record. Used only under the write lock.
public sealed partial class OmlMemoryEngine
{

    /// <summary>
    /// The clashes among the table's records, or null if the table is not used here. The first three in the engine's
    /// enumeration order, as <see cref="ScanClashesById"/> finds them (the same rule): when the rows are not in that
    /// order
    /// and more than one record clashes, the clashing records are put in that order afterwards.
    /// </summary>
    private List<MemoryRecord>? ClashesFromTable(
        string scope,
        LexicalContradictionDetector.PreparedText mine,
        int supersedes,
        DateTime? validFrom,
        DateTime? validUntil,
        DateTime now)
    {
        var t = TableFor(scope);
        if (t is null) return null;

        var claim = _claimIds;
        var stamp = claim.NextStamp();
        var mineCount = mine.TokenSet.Count;
        ulong mineA = 0, mineB = 0;
        var mineCore = 0;
        foreach (var tok in mine.TokenSet)
        {
            var id = claim.Intern(tok);
            claim.Marks[id] = stamp;
            mineA |= claim.SideA[id];
            mineB |= claim.SideB[id];
            if ((claim.Flags[id] & LexicalContradictionDetector.TokenPolarity) == 0) mineCore++;
        }

        var mineNegation = mine.Negation;
        var marks = claim.Marks;
        var flags = claim.Flags;
        var pool = t.ClaimPool;
        var nowTicks = now.Ticks;
        var vf = validFrom is { } f ? f.Ticks : long.MinValue;
        var vu = validUntil is { } u ? u.Ticks : long.MaxValue;
        const double subjectOverlap = LexicalContradictionDetector.SubjectOverlap;
        var rowFlags = t.Flags;
        var rowSeq = t.Seq;
        var rowFrom = t.From;
        var rowUntil = t.Until;
        var claimLen = t.ClaimLen;
        var claimOff = t.ClaimOff;
        var rowSideA = t.SideA;
        var rowSideB = t.SideB;
        var rowCore = t.Core;
        var count = t.Count;
        var found = -1;
        List<int>? more = null;
        // The rows of a scan of every record are in the engine's enumeration order (the live map's order is the order
        // its
        // records were added as long as none was ever removed from it), so the first three clashes are the answer. Any
        // other scan hands over to the ordered scan when a second record clashes.
        var inOrder = !_liveRemoved && !t.Unordered;
        List<MemoryRecord>? clashes = null;

        // A new text without a negation can clash only with a row that has one or that crosses one of its antonym pairs
        // (the test below): those rows come from the table's lists, in row order. A text with a negation is tested
        // against every row.
        int[]? cand = null;
        var visits = count;
        if (!mineNegation)
        {
            cand = ClashCandidates(t, mineA, mineB, out visits);
        }

        for (var ci = 0; ci < visits; ci++)
        {
            var i = cand is null ? ci : cand[ci];
            if ((rowFlags[i] & (ScanTable.Live | ScanTable.ClashKind)) != (
                ScanTable.Live | ScanTable.ClashKind)) continue;
            if (rowSeq[i] == supersedes) continue;
            var from = rowFrom[i];
            var until = rowUntil[i];
            if (from > nowTicks || nowTicks >= until) continue;
            // WindowsOverlap: neither window ends before the other starts (an open end is a limit no date reaches).
            if (vu <= from || until <= vf) continue;

            var len = claimLen[i];
            if (len > LexicalContradictionDetector.MaxClaimTokens) continue;

            // A pair with no crossed antonym words is a clash only with a negation on exactly one side: tested first,
            // on
            // what the row holds, so most rows are passed over without counting shared words (the same decisions, the
            // conditions are all required ones, only their order changed).
            var crossed = ((mineA & rowSideB[i]) | (mineB & rowSideA[i])) != 0;
            if (!crossed && mineNegation == (t.Negation[i] == 2)) continue;

            var off = claimOff[i];
            var end = off + len;
            int inter = 0, shared = 0, coreShared = 0;
            for (var k = off; k < end; k++)
            {
                var id = pool[k];
                if (marks[id] != stamp) continue;
                inter++;
                var fl = flags[id];
                if ((fl & LexicalContradictionDetector.TokenFunction) == 0) shared++;
                if ((fl & LexicalContradictionDetector.TokenPolarity) == 0) coreShared++;
            }

            var overlap = mineCount == 0 || len == 0 ? 0 : inter / (double)(mineCount + len - inter);
            if (overlap < subjectOverlap && inter < 2) continue;

            var sameSubject = overlap >= subjectOverlap && shared >= 1;
            if (!sameSubject && shared < 2) continue;
            if (!crossed && !sameSubject) continue;

            if (!LexicalContradictionDetector.SameClaimCoreCounts(
                    mineCount, len, mineCore, rowCore[i], coreShared)) continue;

            if (!inOrder)
            {
                if (found >= 0) (more ??= []).Add(t.Seq[i]);
                else found = i;
                continue;
            }

            clashes ??= new List<MemoryRecord>(3);
            clashes.Add(t.Rec[i]);
            if (clashes.Count == 3) break;
        }

        if (inOrder) return clashes ?? [];
        if (found < 0) return [];
        if (more is null) return [t.Rec[found]];

        // More than one record clashes: the answer is the first three in the engine's enumeration order, which the rows
        // are not in. The seq sets are walked in that order and only the clashing records are picked (the ordered scan
        // used to run here instead, analysing every record of the scope again once the analysis cache had moved on).
        more.Add(t.Seq[found]);
        return FirstInEnumerationOrder(scope, more, 3);
    }

    /// <summary>The similar loop of <c>FindSimilar</c> over the table; null if the table is not used here.</summary>
    private List<(MemoryRecord Record, double Share)>? SimilarFromTable(
        string scope,
        HashSet<string> mine,
        int supersedes,
        HashSet<int>? clashSeqs,
        DateTime now)
    {
        var t = TableFor(scope);
        if (t is null) return null;

        var terms = _termIds;
        var stamp = terms.NextStamp();
        var mineCount = mine.Count;
        Span<long> keys = mineCount <= 256 ? stackalloc long[mineCount] : new long[mineCount];
        var at = 0;
        foreach (var tok in mine)
        {
            var id = terms.Intern(tok);
            terms.Marks[id] = stamp;
            keys[at++] = ((long)t.Rank(id) << 32) | (uint)id;
        }

        // The rows that can reach the share: those listed under a term of the new text's prefix (see ScanTable). The
        // share needs 5 * shared >= 3 * union, the same test as the double comparison below for these integers.
        int[]? cand = null;
        var visits = t.Count;
        if (t.PostReady && mineCount >= 3)
        {
            keys.Sort();
            var seen = t.NextSeenStamp();
            var found = 0;
            var p = SimilarPrefix(mineCount);
            for (var k = 0; k < p; k++)
            {
                if (t.Post.TryGetValue((int)keys[k], out var list)) Gather(t, ref list, seen, ref found);
            }

            cand = _rowBuffer;
            visits = found;
        }

        var marks = terms.Marks;
        var pool = t.TermPool;
        var nowTicks = now.Ticks;
        var similar = new List<(MemoryRecord Record, double Share)>();
        for (var ci = 0; ci < visits; ci++)
        {
            var i = cand is null ? ci : cand[ci];
            if ((t.Flags[i] & (ScanTable.Live | ScanTable.SimilarKind)) != (
                ScanTable.Live | ScanTable.SimilarKind)) continue;
            var seq = t.Seq[i];
            if (seq == supersedes) continue;
            if (clashSeqs is not null && clashSeqs.Contains(seq)) continue;
            if (t.From[i] > nowTicks || nowTicks >= t.Until[i]) continue;

            var len = t.TermLen[i];
            if (len < 3) continue;
            var (lo, hi) = len < mineCount ? (len, mineCount) : (mineCount, len);
            if (lo / (double)hi < SimilarShare) continue;
            var inter = 0;
            var end = t.TermOff[i] + len;
            for (var k = t.TermOff[i]; k < end; k++)
            {
                if (marks[pool[k]] == stamp) inter++;
            }

            var share = inter / (double)(len + mineCount - inter);
            if (share >= SimilarShare)
            {
                similar.Add((t.Rec[i], share));
            }
        }

        return similar;
    }
}
