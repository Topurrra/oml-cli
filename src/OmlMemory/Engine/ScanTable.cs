using OmlMemory.Models;

namespace OmlMemory.Engine;

/// <summary>
/// The live records as parallel arrays (one row each), made for the add-time clash and similar scans: a row holds what
/// those scans read of a record (scope, kind, validity window, its claim-token ids and search-term ids as slices of two
/// shared pools, the antonym side masks), so a scan is a loop over arrays with no lookups, locks or allocations.
/// The engine makes it the first time a scan covers many records, then keeps it current: a record added after that is
/// queued in <see cref="Pending"/> (the scan turns the queue into rows), a record that stops being live is marked dead.
/// Rows are in arrival order, which is not the engine's enumeration order, so a scan that finds more than one clash
/// hands over to the ordered scan. Used only under the engine's write lock.
/// </summary>
internal sealed class ScanTable(int claimGeneration, int termGeneration)
{
    internal const byte Live = 1;

    /// <summary>The record can be a clash (it is not a log or an answer).</summary>
    internal const byte ClashKind = 2;

    /// <summary>The record can be a similar record (it is not a log).</summary>
    internal const byte SimilarKind = 4;

    private readonly Dictionary<int, int> _rowOfSeq = [];

    /// <summary>
    /// The token-id table generations the ids in this table belong to (a table of an older generation is dropped).
    /// </summary>
    internal readonly int ClaimGeneration = claimGeneration;

    internal readonly int TermGeneration = termGeneration;

    internal int Count;
    internal int Dead;

    /// <summary>When the table was last used (the engine's counter): the least recently used table goes
    /// first.</summary>
    internal long LastUse;
    internal bool AnyWindow;

    /// <summary>Some row is not where its record is in the live map's enumeration.</summary>
    internal bool Unordered;

    /// <summary>Live records that arrived after the table was made and are not rows yet.</summary>
    internal readonly List<MemoryRecord> Pending = [];

    internal MemoryRecord[] Rec = new MemoryRecord[256];
    internal int[] Seq = new int[256];
    internal byte[] Flags = new byte[256];
    internal long[] From = new long[256];
    internal long[] Until = new long[256];
    internal int[] ClaimOff = new int[256];
    internal int[] ClaimLen = new int[256];
    internal int[] Core = new int[256];
    internal ulong[] SideA = new ulong[256];
    internal ulong[] SideB = new ulong[256];
    internal int[] TermOff = new int[256];
    internal int[] TermLen = new int[256];

    /// <summary>0 = not made yet, 1 = no negation, 2 = negation (made when a scan first needs it).</summary>
    internal byte[] Negation = new byte[256];

    internal int[] ClaimPool = new int[4096];
    internal int ClaimPoolLen;
    internal int[] TermPool = new int[4096];
    internal int TermPoolLen;

    // Indexes that let a scan visit only the rows that can pass (same decisions as visiting every row):
    // - NegRows / SideARows / SideBRows: the rows with a negation, and with each antonym side bit. A text without a
    //   negation can clash only with a row that has one or that crosses one of its antonym pairs.
    // - Prefix postings for the similar test (Jaccard share >= 3/5): each row is listed under the first
    //   b - ceil(3b/5) + 1 of its b term ids in a fixed order (TermRank, then id). Two sets with share >= 3/5 have a
    //   common term within both such prefixes (the prefix filter), so the rows listed under the new text's own prefix
    //   are all the rows that can be similar. The order is the term frequencies when the index was made (a term first
    //   seen later ranks 0); any fixed order is exact, a rare-first one keeps the lists short.
    internal RowList NegRows;
    internal readonly RowList[] SideARows = new RowList[64];
    internal readonly RowList[] SideBRows = new RowList[64];
    internal readonly Dictionary<int, RowList> Post = [];
    internal int[] TermRank = [];
    internal bool PostReady;

    /// <summary>Per row: the visit stamp of the current scan (a row reached through several lists is tested
    /// once).</summary>
    internal int[] Seen = new int[256];
    private int _seenStamp;

    internal int NextSeenStamp()
    {
        if (_seenStamp == int.MaxValue)
        {
            Array.Clear(Seen);
            _seenStamp = 0;
        }

        return ++_seenStamp;
    }

    /// <summary>The rank of a term id in the prefix order (0 for ids past the ranked ones).</summary>
    internal int Rank(int id) => id < TermRank.Length ? TermRank[id] : 0;

    /// <summary>A growable list of row numbers (ascending: rows are listed as they are made).</summary>
    internal struct RowList
    {
        public int[]? Items;
        public int Count;

        public void Add(int row)
        {
            Items ??= new int[4];
            if (Count == Items.Length) Array.Resize(ref Items, Count * 2);
            Items[Count++] = row;
        }
    }

    /// <summary>Starts a row for the record and returns its index; the caller fills the id slices.</summary>
    internal int AddRow(MemoryRecord r, byte kindFlags)
    {
        var i = Count;
        if (i == Rec.Length)
        {
            var n = i * 2;
            Array.Resize(ref Rec, n);
            Array.Resize(ref Seq, n);
            Array.Resize(ref Flags, n);
            Array.Resize(ref From, n);
            Array.Resize(ref Until, n);
            Array.Resize(ref ClaimOff, n);
            Array.Resize(ref ClaimLen, n);
            Array.Resize(ref Core, n);
            Array.Resize(ref SideA, n);
            Array.Resize(ref SideB, n);
            Array.Resize(ref TermOff, n);
            Array.Resize(ref TermLen, n);
            Array.Resize(ref Negation, n);
            Array.Resize(ref Seen, n);
        }

        // A record that is already a row (a replay writes the same sequence number again) is replaced.
        if (_rowOfSeq.TryGetValue(r.Seq, out var old))
        {
            Kill(old);
            Unordered = true; // the live map keeps the old record's place, the row goes last
        }

        _rowOfSeq[r.Seq] = i;
        Rec[i] = r;
        Seq[i] = r.Seq;
        Flags[i] = (byte)(Live | kindFlags);
        From[i] = r.ValidFrom is { } f ? f.Ticks : long.MinValue;
        Until[i] = r.ValidUntil is { } u ? u.Ticks : long.MaxValue;
        if (r.ValidFrom is not null || r.ValidUntil is not null) AnyWindow = true;
        Negation[i] = 0;
        Count = i + 1;
        return i;
    }

    internal int[] ClaimPoolFor(int extra)
    {
        if (ClaimPoolLen + extra > ClaimPool.Length)
            Array.Resize(ref ClaimPool, Math.Max(ClaimPool.Length * 2, ClaimPoolLen + extra));
        return ClaimPool;
    }

    internal int[] TermPoolFor(int extra)
    {
        if (TermPoolLen + extra > TermPool.Length)
            Array.Resize(ref TermPool, Math.Max(TermPool.Length * 2, TermPoolLen + extra));
        return TermPool;
    }

    private void Kill(int row)
    {
        if ((Flags[row] & Live) == 0) return;
        Flags[row] = 0;
        Rec[row] = null!;
        Dead++;
    }

    /// <summary>
    /// The record is no longer live. True if the table now has so many dead rows that it should be made again.
    /// </summary>
    internal bool Remove(int seq)
    {
        if (_rowOfSeq.Remove(seq, out var row)) Kill(row);
        return Dead > 256 && Dead > Count / 2;
    }
}
