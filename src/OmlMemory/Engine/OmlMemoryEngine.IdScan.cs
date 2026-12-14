using OmlMemory.Contradiction;
using OmlMemory.Models;

namespace OmlMemory.Engine;

// The add-time scans of a whole scope (clash check, similar check) on interned word ids. The string path compares a new
// text with every record through string-set lookups (about one microsecond a record); here the new text's words are
// stamped in an array once and a record's words are counted by array reads. Same records, same order, same decisions as
// the string path (the tests add the same random texts through both and compare). Used only under the write lock.
public sealed partial class OmlMemoryEngine
{
    /// <summary>Test switch: false takes the string scans (the reference the id scans must agree with).</summary>
    internal bool IdScans = true;

    private readonly TokenIdTable _claimIds = new(claimTokens: true);
    private readonly TokenIdTable _termIds = new(claimTokens: false);

    internal TokenIdTable ClaimTokenIds => _claimIds;

    internal TokenIdTable TermTokenIds => _termIds;

    /// <summary>What a record's analysis holds in ids (made on first use by an add-time scan).</summary>
    private sealed class RecordIds
    {
        public int ClaimGen;
        public int[] Claim = [];
        public ulong SideA;
        public ulong SideB;
        public int Core;
        public int NegationKnown;
        public bool Negation;

        public int TermGen;
        public int[] Terms = [];
    }

    private static RecordIds ClaimIdsOf(RecordAnalysis an, TokenIdTable table)
    {
        var ids = an.Ids ??= new RecordIds();
        if (ids.ClaimGen == table.Generation) return ids;

        var claim = table.Intern(an.ClaimTokens);
        ulong a = 0, b = 0;
        var core = 0;
        foreach (var id in claim)
        {
            a |= table.SideA[id];
            b |= table.SideB[id];
            if ((table.Flags[id] & LexicalContradictionDetector.TokenPolarity) == 0) core++;
        }

        ids.Claim = claim;
        ids.SideA = a;
        ids.SideB = b;
        ids.Core = core;
        ids.ClaimGen = table.Generation;
        return ids;
    }

    private static bool NegationOf(RecordIds ids, string text)
    {
        if (ids.NegationKnown == 0)
        {
            ids.Negation = LexicalContradictionDetector.TextHasNegation(text);
            ids.NegationKnown = 1;
        }

        return ids.Negation;
    }

    /// <summary>
    /// <c>FindClashes</c> over a whole scope with the built-in detector: the first three records (in the order of
    /// <paramref name="candidates"/>) for which <c>Classify(mine, record)</c> is Contradiction. The rule is
    /// Classify's, read from counts: a pair is only compared if it shares two tokens or a subject share, and says
    /// Contradiction if (an antonym pair is crossed, or the texts are one subject with a negation on exactly one
    /// side) and, for longer texts, what is left without the polarity words is nearly the same.
    /// </summary>
    private List<MemoryRecord> ScanClashesById(
        IEnumerable<MemoryRecord> candidates,
        LexicalContradictionDetector.PreparedText mine,
        IContradictionDetector detector,
        DateTime? validFrom,
        DateTime? validUntil)
    {
        var table = _claimIds;
        table.ResetIfFull();
        var stamp = table.NextStamp();
        var mineCount = mine.TokenSet.Count;
        ulong mineA = 0, mineB = 0;
        var mineCore = 0;
        foreach (var t in mine.TokenSet)
        {
            var id = table.Intern(t);
            table.Marks[id] = stamp;
            mineA |= table.SideA[id];
            mineB |= table.SideB[id];
            if ((table.Flags[id] & LexicalContradictionDetector.TokenPolarity) == 0) mineCore++;
        }

        var mineNegation = mine.Negation;
        var clashes = new List<MemoryRecord>(3);
        foreach (var r in candidates)
        {
            if (!detector.WindowsOverlap(validFrom, validUntil, r.ValidFrom, r.ValidUntil))
            {
                continue;
            }

            var an = Analysis(r);
            var rec = ClaimIdsOf(an, table);
            var ids = rec.Claim;
            if (ids.Length > LexicalContradictionDetector.MaxClaimTokens) continue;

            // Without crossed antonym words only a negation on exactly one side can make a clash: tested before the
            // count (the same decisions, see ClashesFromTable).
            var crossed = ((mineA & rec.SideB) | (mineB & rec.SideA)) != 0;
            if (!crossed && mineNegation == NegationOf(rec, r.Text)) continue;

            // Read after the record's ids were made: making them can grow (replace) the arrays.
            var marks = table.Marks;
            var flags = table.Flags;
            int inter = 0, shared = 0, core = 0, coreShared = 0;
            foreach (var id in ids)
            {
                var f = flags[id];
                var hit = marks[id] == stamp;
                if (hit)
                {
                    inter++;
                    if ((f & LexicalContradictionDetector.TokenFunction) == 0) shared++;
                }

                if ((f & LexicalContradictionDetector.TokenPolarity) == 0)
                {
                    core++;
                    if (hit) coreShared++;
                }
            }

            var overlap = mineCount == 0 || ids.Length == 0 ? 0 : inter / (double)(mineCount + ids.Length - inter);
            if (overlap < LexicalContradictionDetector.SubjectOverlap && inter < 2) continue;

            var sameSubject = overlap >= LexicalContradictionDetector.SubjectOverlap && shared >= 1;
            if (!sameSubject && shared < 2) continue;

            if (!crossed && !sameSubject) continue;

            if (!LexicalContradictionDetector.SameClaimCoreCounts(
                    mineCount, ids.Length, mineCore, core, coreShared)) continue;

            clashes.Add(r);
            if (clashes.Count == 3) break;
        }

        table.KeepHeadroom();
        return clashes;
    }

    /// <summary>
    /// The similar-record loop of <c>FindSimilar</c> over a whole scope, on term ids: every record in
    /// <paramref name="pool"/> whose Jaccard share of distinct terms with <paramref name="mine"/> reaches the
    /// threshold, with that share (the pool's order is kept).
    /// </summary>
    private List<(MemoryRecord Record, double Share)> ScanSimilarById(
        IEnumerable<MemoryRecord> pool,
        HashSet<string> mine)
    {
        var table = _termIds;
        table.ResetIfFull();
        var stamp = table.NextStamp();
        foreach (var t in mine)
        {
            var id = table.Intern(t);
            // not table.Marks[table.Intern(t)]: the array is read before Intern can replace it
            table.Marks[id] = stamp;
        }

        var similar = new List<(MemoryRecord Record, double Share)>();
        foreach (var r in pool)
        {
            var an = Analysis(r);
            var rec = an.Ids ??= new RecordIds();
            if (rec.TermGen != table.Generation)
            {
                rec.Terms = table.Intern(an.Terms);
                rec.TermGen = table.Generation;
            }

            var ids = rec.Terms;
            if (ids.Length < 3) continue;
            var (lo, hi) = ids.Length < mine.Count ? (ids.Length, mine.Count) : (mine.Count, ids.Length);
            if (lo / (double)hi < SimilarShare) continue;
            var marks = table.Marks;
            var inter = 0;
            foreach (var id in ids)
            {
                if (marks[id] == stamp) inter++;
            }

            var share = inter / (double)(ids.Length + mine.Count - inter);
            if (share >= SimilarShare)
            {
                similar.Add((r, share));
            }
        }

        table.KeepHeadroom();
        return similar;
    }
}
