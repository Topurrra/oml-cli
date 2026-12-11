namespace OmlSearch.Index;

/// <summary>
/// The id filters of one search on one segment (the store's tombstone mask and
/// <see cref="Models.SearchScope.IdFilter"/>),
/// asked per document. Without a memo it decodes the id and calls the filter, as before. With a memo (the filters carry
/// keys that promise the same answers) each answer is kept as two bits per document and reused by later searches with
/// equal keys, so a repeated search tests a bit instead of decoding a string.
/// </summary>
internal sealed class IdGate
{
    private readonly Func<string, bool> _filter;
    private readonly IdMemo? _memo;

    private readonly string[]? _ids;

    /// <param name="ids">
    /// Decoded ids of every document of the segment (the lazy cache for unkeyed filters), or null.
    /// </param>
    public IdGate(Func<string, bool> filter, IdMemo? memo, string[]? ids = null)
    {
        _filter = filter;
        _memo = memo;
        _ids = ids;
    }

    /// <summary>The combined filter on the id string (for paths that do not use the gate).</summary>
    public Func<string, bool> Filter => _filter;

    public bool Accepts(SegmentSearchIndex seg, ReadOnlySpan<byte> span, int docId)
    {
        if (_memo is not { } m)
        {
            return _filter(_ids is { } ids ? ids[docId] : seg.DecodeDocIdInternal(span, docId));
        }

        var w = docId >> 6;
        var bit = 1UL << (docId & 63);
        if ((Volatile.Read(ref m.Known[w]) & bit) != 0)
        {
            return (Volatile.Read(ref m.Accepted[w]) & bit) != 0;
        }

        var ok = _filter(seg.DecodeDocIdInternal(span, docId));
        if (ok)
        {
            Interlocked.Or(ref m.Accepted[w], bit);
        }

        // Known is set after Accepted (both are full fences), so a reader that sees the known bit sees the answer.
        Interlocked.Or(ref m.Known[w], bit);
        return ok;
    }
}

/// <summary>Remembered answers of an id filter for one segment, valid for one key.</summary>
internal sealed class IdMemo
{
    public IdMemo(IdMemoKey key, int docCount)
    {
        Key = key;
        var words = (docCount + 63) >> 6;
        Known = new ulong[words];
        Accepted = new ulong[words];
    }

    public IdMemoKey Key { get; }

    public ulong[] Known { get; }

    public ulong[] Accepted { get; }
}

/// <summary>
/// What a memo is valid for: the store's tombstone version (or -1 without a mask) and the caller's key.
/// </summary>
internal readonly record struct IdMemoKey(long MaskVersion, object? ScopeKey);
