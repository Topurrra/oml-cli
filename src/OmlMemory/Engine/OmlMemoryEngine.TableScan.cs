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

    /// <summary>
    /// Rows kept in all tables together (about 150 bytes a row): twice the live records, at least 64k. Every scope's
    /// table
    /// fits, and so does the table of every record, so adds that go round the scopes of a store do not make tables
    /// again
    /// (each made again cost about 3 microseconds a record: 20 ms for a scope of 6k, on every switch when there were
    /// more
    /// scopes than the four tables kept). When a new table does not fit, the tables used least recently go.
    /// </summary>
    private int TableRowBudget =>
        (int)Math.Min(int.MaxValue, Math.Max(TableRowFloor, (long)TableRowFactor * _liveBySeq.Count));

    /// <summary>The least row budget (tests lower it, with <see cref="TableRowFactor"/>, to make tables go and come
    /// back).</summary>
    internal int TableRowFloor = 65_536;

    /// <summary>Rows kept per live record.</summary>
    internal int TableRowFactor = 2;

    /// <summary>Tables made so far (tests).</summary>
    internal int TablesMade;

    /// <summary>Tables kept at once (one per scope that was scanned, "" being every record); the least recently used
    /// goes first.</summary>
    private const int TableMaxCount = 64;

    private long _tableUse;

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
        var budget = TableRowBudget;
        var need = ScanCandidates(scope);
        if (need > budget)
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
            MakeRoomForTable(need, budget);
            t = new ScanTable(_claimIds.Generation, _termIds.Generation);
            var records = scope.Length == 0 ? _liveBySeq.Values : EnumerateLiveInScopeAndGlobal(scope);
            foreach (var r in records) AppendRow(t, r);
            BuildPrefixIndex(t);
            TablesMade++;
            // A scoped table's rows are the scope's, then the global ones: not the order of the live map.
            t.Unordered = scope.Length > 0;
            _scanTables[scope] = t;
            _claimIds.KeepHeadroom();
            _termIds.KeepHeadroom();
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

        t.LastUse = ++_tableUse;
        return t;
    }

    /// <summary>Drops tables of an older word numbering, then the least recently used ones, until a table of <paramref
    /// name="rows"/> rows fits.</summary>
    private void MakeRoomForTable(int rows, int budget)
    {
        List<string>? stale = null;
        long total = 0;
        foreach (var (scope, t) in _scanTables)
        {
            if (t.ClaimGeneration != _claimIds.Generation || t.TermGeneration != _termIds.Generation) (stale ??= [])
                .Add(scope);
            else total += t.Count + t.Pending.Count;
        }

        if (stale is not null)
        {
            foreach (var scope in stale) _scanTables.Remove(scope);
        }

        while (_scanTables.Count > 0 && (_scanTables.Count >= TableMaxCount || total + rows > budget))
        {
            string? oldest = null;
            ScanTable? oldestTable = null;
            foreach (var (scope, t) in _scanTables)
            {
                if (oldestTable is null || t.LastUse < oldestTable.LastUse)
                {
                    oldest = scope;
                    oldestTable = t;
                }
            }

            total -= oldestTable!.Count + oldestTable.Pending.Count;
            EvictTable(oldest!);
        }
    }

    private void AppendRow(ScanTable t, MemoryRecord r)
    {
        // Not kept in the analysis cache: the row holds what the scans need, and a table of a big scope would push out
        // the analyses that recalls use.
        var an = AnalysisNoKeep(r);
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

        var negation = LexicalContradictionDetector.TextHasNegation(r.Text);
        t.Negation[row] = negation ? (byte)2 : (byte)1;
        if (negation) t.NegRows.Add(row);
        for (var bits = a; bits != 0; bits &= bits - 1) t.SideARows[System.Numerics.BitOperations.TrailingZeroCount(
            bits)].Add(row);
        for (var bits = b; bits != 0; bits &= bits - 1) t.SideBRows[System.Numerics.BitOperations.TrailingZeroCount(
            bits)].Add(row);

        var tpool = t.TermPoolFor(terms.Length);
        var toff = t.TermPoolLen;
        foreach (var term in terms)
        {
            tpool[t.TermPoolLen++] = _termIds.Intern(term);
        }

        t.TermOff[row] = toff;
        t.TermLen[row] = terms.Length;
        if (t.PostReady) IndexPrefix(t, row);
    }

    /// <summary>The share the similar test asks for, as a fraction: share >= 3/5 exactly when 5 * shared >= 3 * union
    /// (see SimilarFromTable).</summary>
    private const int ShareNum = 3, ShareDen = 5;

    /// <summary>How many of a set's <paramref name="n"/> terms, first in the prefix order, must hold a common term with
    /// any set it is similar to.</summary>
    internal static int SimilarPrefix(int n) => n - (ShareNum * n + ShareDen - 1) / ShareDen + 1;

    /// <summary>Ranks the terms by how many rows hold them now (fixed from here on) and lists every row under its
    /// prefix.</summary>
    private void BuildPrefixIndex(ScanTable t)
    {
        var rank = new int[_termIds.Count];
        for (var k = 0; k < t.TermPoolLen; k++) rank[t.TermPool[k]]++;
        t.TermRank = rank;
        t.PostReady = true;
        for (var row = 0; row < t.Count; row++)
        {
            if ((t.Flags[row] & ScanTable.Live) != 0) IndexPrefix(t, row);
        }
    }

    private static void IndexPrefix(ScanTable t, int row)
    {
        var len = t.TermLen[row];
        if (len < 3) return; // never similar
        Span<long> keys = len <= 256 ? stackalloc long[len] : new long[len];
        PrefixKeys(t, t.TermPool.AsSpan(t.TermOff[row], len), keys);
        var p = SimilarPrefix(len);
        for (var k = 0; k < p; k++)
        {
            ref var list = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(
                t.Post, (int)keys[k], out _);
            list.Add(row);
        }
    }

    /// <summary>The ids as sort keys in the prefix order (rank, then id), sorted.</summary>
    private static void PrefixKeys(ScanTable t, ReadOnlySpan<int> ids, Span<long> keys)
    {
        for (var k = 0; k < ids.Length; k++) keys[k] = ((long)t.Rank(ids[k]) << 32) | (uint)ids[k];
        keys.Sort();
    }

    // Reused candidate buffer (the scans run under the write lock only).
    private int[] _rowBuffer = new int[256];

    /// <summary>The rows with a negation or with an antonym side opposite to one of the new text's, ascending, each
    /// once.</summary>
    private int[] ClashCandidates(ScanTable t, ulong mineA, ulong mineB, out int n)
    {
        var seen = t.NextSeenStamp();
        var count = 0;
        Gather(t, ref t.NegRows, seen, ref count);
        for (var bits = mineA; bits != 0; bits &= bits - 1) Gather(
            t, ref t.SideBRows[System.Numerics.BitOperations.TrailingZeroCount(bits)], seen, ref count);
        for (var bits = mineB; bits != 0; bits &= bits - 1) Gather(
            t, ref t.SideARows[System.Numerics.BitOperations.TrailingZeroCount(bits)], seen, ref count);
        Array.Sort(_rowBuffer, 0, count);
        n = count;
        return _rowBuffer;
    }

    /// <summary>Appends the rows of <paramref name="list"/> not yet seen in this scan to the row buffer.</summary>
    private void Gather(ScanTable t, ref ScanTable.RowList list, int seen, ref int count)
    {
        var items = list.Items;
        var buf = _rowBuffer;
        for (var k = 0; k < list.Count; k++)
        {
            var row = items![k];
            if (t.Seen[row] == seen) continue;
            t.Seen[row] = seen;
            if (count == buf.Length)
            {
                Array.Resize(ref buf, buf.Length * 2);
                _rowBuffer = buf;
            }

            buf[count++] = row;
        }
    }

    /// <summary>
    /// The live records whose numbers are in <paramref name="seqs"/>, in the order EnumerateLiveInScopeAndGlobal(scope)
    /// (or the live map, for "") gives them, at most <paramref name="max"/>.
    /// </summary>
    private List<MemoryRecord> FirstInEnumerationOrder(string scope, List<int> seqs, int max)
    {
        var want = new HashSet<int>(seqs);
        var result = new List<MemoryRecord>(Math.Min(max, want.Count));
        if (scope.Length == 0)
        {
            foreach (var r in _liveBySeq.Values)
            {
                if (!want.Contains(r.Seq)) continue;
                result.Add(r);
                if (result.Count == max || result.Count == want.Count) break;
            }

            return result;
        }

        if (_liveByScope.TryGetValue(scope, out var sSet) && Pick(sSet)) return result;
        if (_liveByScope.TryGetValue("", out var gSet)) Pick(gSet);
        return result;

        bool Pick(HashSet<int> set)
        {
            foreach (var seq in set)
            {
                if (!want.Contains(seq) || !_liveBySeq.TryGetValue(seq, out var r)) continue;
                result.Add(r);
                if (result.Count == max || result.Count == want.Count) return true;
            }

            return false;
        }
    }
}
