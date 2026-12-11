using OmlMemory.Contradiction;
using OmlMemory.Models;

namespace OmlMemory.Engine;

// The add-time scans over a ScanTable (see there): same records and same decisions as the id scans and the string
// scans, without a lookup, lock or allocation per record. Used only under the write lock.
public sealed partial class OmlMemoryEngine
{
    /// <summary>Test switch: false never uses the table (the id scans are the reference).</summary>
    internal bool TableScans = true;

    /// <summary>
    /// Fewer candidate records than this and the string scans are as cheap as setting up word ids (own scopes, small
    /// stores).
    /// </summary>
    internal int ScanMinCandidates = 64;

    /// <summary>
    /// How many adds into a scope that scan at least <see cref="ScanMinCandidates"/> records take the string scans
    /// before the word-id scans start for that scope, and before its table does. Setting up costs more than one
    /// string scan (the words of every record are numbered: about 1.3 microseconds a record; the table is built on
    /// top: about 3), so a process that adds once or twice into a scope (a command-line add, a round of adds over
    /// many scopes) pays for nothing; the ids pay for themselves within a few adds and the table within about ten.
    /// </summary>
    internal int IdsAfterScans = 2;

    internal int TableAfterScans = 12;

    // Big adds seen per scope name (the scope of the add; "" is the shared scope). Bounded: it starts over past 256
    // scopes.
    private readonly Dictionary<string, int> _scopeScans = new(StringComparer.OrdinalIgnoreCase);

    private void NoteBigScan(string scope)
    {
        if (_scopeScans.Count >= 256 && !_scopeScans.ContainsKey(scope)) _scopeScans.Clear();
        _scopeScans[scope] = _scopeScans.GetValueOrDefault(scope) + 1;
    }

    /// <summary>
    /// A table goes (evicted, too many dead rows, too many queued records): the scope earns it again before it is made
    /// again.
    /// </summary>
    private void EvictTable(string scope)
    {
        _scanTables.Remove(scope);
        if (_scopeScans.TryGetValue(scope, out var n) && n > IdsAfterScans) _scopeScans[scope] = IdsAfterScans;
    }

    /// <summary>
    /// The candidate records of a whole-scope scan: the scope's and the global ones, or every live record.
    /// </summary>
    private int ScanCandidates(string scope) =>
        scope.Length == 0
            ? _liveBySeq.Count
            : _liveCountByScope.GetValueOrDefault(scope) + _liveCountByScope.GetValueOrDefault("");

    /// <summary>
    /// 0: string scans, 1: word-id scans over the candidates, 2: word-id scans over the scope's table.
    /// </summary>
    private int ScanTier(string scope)
    {
        if (!IdScans || ScanCandidates(scope) < ScanMinCandidates) return 0;
        var seen = _scopeScans.GetValueOrDefault(scope);
        if (seen < IdsAfterScans) return 0;
        return TableScans && seen >= TableAfterScans ? 2 : 1;
    }

    /// <summary>With more candidate records than this the table is not made (about 150 bytes a record).</summary>
    private const int TableMaxRecords = 20_000;

    /// <summary>
    /// Tables kept at once (one per scope that was scanned, "" being every record); the oldest goes when a new one is
    /// made.
    /// </summary>
    private const int TableMaxCount = 4;

    /// <summary>
    /// Records queued for a table that no scan has turned into rows; past this the table is dropped (a scan makes it
    /// again).
    /// </summary>
    private const int TableMaxPending = 8192;

    // The tables by scope name: the rows of the table of scope S are the live records of S and the global ones, the
    // rows of the table of "" are all live records.
    private readonly Dictionary<string, ScanTable> _scanTables = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A record was removed from the live map at some time (its enumeration order is then no longer the order records
    /// were added in).
    /// </summary>
    private bool _liveRemoved;

    /// <summary>A record became live (a new one, or a replay of a known sequence number).</summary>
    private void NoteLive(MemoryRecord r)
    {
        if (_scanTables.Count == 0) return;
        List<string>? over = null;
        foreach (var (scope, t) in _scanTables)
        {
            if (scope.Length > 0 && r.Scope.Length > 0 &&
                !string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)) continue;
            t.Pending.Add(r);
            if (t.Pending.Count > TableMaxPending) (over ??= []).Add(scope);
        }

        if (over is not null)
        {
            foreach (var scope in over) EvictTable(scope);
        }
    }

    /// <summary>A record stopped being live.</summary>
    private void NoteNotLive(int seq)
    {
        _liveRemoved = true;
        if (_scanTables.Count == 0) return;
        List<string>? worn = null;
        foreach (var (scope, t) in _scanTables)
        {
            if (t.Remove(seq)) (worn ??= []).Add(scope);
        }

        if (worn is not null)
        {
            foreach (var scope in worn) EvictTable(scope);
        }
    }

    /// <summary>
    /// Records came into the live set by another way (a hydration): the tables are made again when next needed.
    /// </summary>
    private void DropScanTable()
    {
        _scanTables.Clear();
        _scopeScans.Clear();
    }

    private ScanTable? TableFor(string scope)
    {
        if (ScanCandidates(scope) > TableMaxRecords)
        {
            EvictTable(scope);
            return null;
        }

        _claimIds.ResetIfFull();
        _termIds.ResetIfFull();
        if (_scanTables.TryGetValue(scope, out var t) &&
            (t.ClaimGeneration != _claimIds.Generation || t.TermGeneration != _termIds.Generation))
        {
            _scanTables.Remove(scope);
            t = null;
        }

        if (t is null)
        {
            if (_scanTables.Count >= TableMaxCount) EvictTable(_scanTables.Keys.First());
            t = new ScanTable(_claimIds.Generation, _termIds.Generation);
            var records = scope.Length == 0 ? _liveBySeq.Values : EnumerateLiveInScopeAndGlobal(scope);
            foreach (var r in records) AppendRow(t, r);
            // A scoped table's rows are the scope's, then the global ones: not the order of the live map.
            t.Unordered = scope.Length > 0;
            _scanTables[scope] = t;
        }
        else if (t.Pending.Count > 0)
        {
            foreach (var r in t.Pending)
            {
                // Still the live record of that number (it may have been replaced since it was queued).
                if (_liveBySeq.TryGetValue(r.Seq, out var cur) && ReferenceEquals(cur, r)) AppendRow(t, r);
            }

            t.Pending.Clear();
        }

        return t;
    }

    private void AppendRow(ScanTable t, MemoryRecord r)
    {
        var an = Analysis(r);
        var claimTokens = an.ClaimTokens;
        var terms = an.Terms;
        var kind = (byte)(
            (r.Kind is not (MemoryKinds.Log or MemoryKinds.Answer) ? ScanTable.ClashKind : 0) |
            (r.Kind != MemoryKinds.Log ? ScanTable.SimilarKind : 0));
        var row = t.AddRow(r, kind);

        var pool = t.ClaimPoolFor(claimTokens.Length);
        var off = t.ClaimPoolLen;
        ulong a = 0, b = 0;
        var core = 0;
        foreach (var tok in claimTokens)
        {
            var id = _claimIds.Intern(tok);
            pool[t.ClaimPoolLen++] = id;
            a |= _claimIds.SideA[id];
            b |= _claimIds.SideB[id];
            if ((_claimIds.Flags[id] & LexicalContradictionDetector.TokenPolarity) == 0) core++;
        }

        t.ClaimOff[row] = off;
        t.ClaimLen[row] = claimTokens.Length;
        t.Core[row] = core;
        t.SideA[row] = a;
        t.SideB[row] = b;

        var tpool = t.TermPoolFor(terms.Length);
        var toff = t.TermPoolLen;
        foreach (var term in terms)
        {
            tpool[t.TermPoolLen++] = _termIds.Intern(term);
        }

        t.TermOff[row] = toff;
        t.TermLen[row] = terms.Length;
    }

    /// <summary>
    /// The clashes among the table's records, or null if the table is not used here or more than one record clashes
    /// (the order of the first three is the enumeration order, which the table does not have: the ordered scan
    /// answers).
    /// The same rule as <see cref="ScanClashesById"/>.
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
        // The rows of a scan of every record are in the engine's enumeration order (the live map's order is the order
        // its records were added as long as none was ever removed from it), so the first three clashes are the answer.
        // Any other scan hands over to the ordered scan when a second record clashes.
        var inOrder = !_liveRemoved && !t.Unordered;
        List<MemoryRecord>? clashes = null;
        for (var i = 0; i < count; i++)
        {
            if ((rowFlags[i] & (ScanTable.Live | ScanTable.ClashKind)) !=
                (ScanTable.Live | ScanTable.ClashKind)) continue;
            if (rowSeq[i] == supersedes) continue;
            var from = rowFrom[i];
            var until = rowUntil[i];
            if (from > nowTicks || nowTicks >= until) continue;
            // WindowsOverlap: neither window ends before the other starts (an open end is a limit no date reaches).
            if (vu <= from || until <= vf) continue;

            var len = claimLen[i];
            if (len > LexicalContradictionDetector.MaxClaimTokens) continue;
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

            var crossed = ((mineA & rowSideB[i]) | (mineB & rowSideA[i])) != 0;
            if (!crossed)
            {
                if (!sameSubject) continue;
                var neg = t.Negation[i];
                if (neg == 0)
                {
                    neg = LexicalContradictionDetector.TextHasNegation(t.Rec[i].Text) ? (byte)2 : (byte)1;
                    t.Negation[i] = neg;
                }

                if (mineNegation == (neg == 2)) continue;
            }

            if (!LexicalContradictionDetector.SameClaimCoreCounts(
                    mineCount, len, mineCore, rowCore[i], coreShared)) continue;

            if (!inOrder)
            {
                if (found >= 0) return null;
                found = i;
                continue;
            }

            clashes ??= new List<MemoryRecord>(3);
            clashes.Add(t.Rec[i]);
            if (clashes.Count == 3) break;
        }

        if (inOrder) return clashes ?? [];
        return found < 0 ? [] : [t.Rec[found]];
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
        foreach (var tok in mine)
        {
            var id = terms.Intern(tok);
            terms.Marks[id] = stamp;
        }

        var marks = terms.Marks;
        var pool = t.TermPool;
        var nowTicks = now.Ticks;
        var mineCount = mine.Count;
        var similar = new List<(MemoryRecord Record, double Share)>();
        for (var i = 0; i < t.Count; i++)
        {
            if ((t.Flags[i] & (ScanTable.Live | ScanTable.SimilarKind)) !=
                (ScanTable.Live | ScanTable.SimilarKind)) continue;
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
