using OmlMemory.Contradiction;

namespace OmlMemory.Engine;

/// <summary>
/// Distinct words (claim tokens or search terms) numbered 0, 1, 2 ..., so that the add-time scans compare a new text
/// with each record by array reads instead of string-set lookups: the new text's words are stamped in
/// <see cref="Marks"/>, and a record's words (its ids) are counted by reading the stamp. A table belongs to one engine
/// and is used only under the engine's write lock (the add path); a record's ids carry the table's
/// <see cref="Generation"/>, so they are made again after the table starts over. The arrays are fields (not properties)
/// and are replaced when the table grows: read them again after anything that can intern.
/// </summary>
internal sealed class TokenIdTable(bool claimTokens)
{
    /// <summary>
    /// The table starts over (ids are given out again) when it holds this many words at the start of a scan.
    /// </summary>
    internal int ResetAt = 100_000;

    private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
    private int _stamp;

    /// <summary>
    /// The stamp (scan number) each id was last marked with. Stamps start at 1, so a fresh array reads as unmarked.
    /// </summary>
    internal int[] Marks = new int[256];

    /// <summary>
    /// Per id: <see cref="LexicalContradictionDetector.TokenFunction"/> and
    /// <see cref="LexicalContradictionDetector.TokenPolarity"/> (claim tokens only).
    /// </summary>
    internal byte[] Flags = claimTokens ? new byte[256] : [];

    /// <summary>
    /// Per id: the antonym pair sides the word is, bit i of A = word A of pair i (claim tokens only).
    /// </summary>
    internal ulong[] SideA = claimTokens ? new ulong[256] : [];

    internal ulong[] SideB = claimTokens ? new ulong[256] : [];

    public int Generation { get; private set; } = 1;

    /// <summary>How often the table started over (tests).</summary>
    public int Resets { get; private set; }

    public int Count => _ids.Count;

    /// <summary>Starts the table over if it is full. Call before a scan, never during one.</summary>
    public void ResetIfFull()
    {
        if (_ids.Count < ResetAt) return;
        Resets++;
        _fresh = true;
        _ids.Clear();
        Generation++;
        Marks = new int[256];
        if (claimTokens)
        {
            Flags = new byte[256];
            SideA = new ulong[256];
            SideB = new ulong[256];
        }

        _stamp = 0;
    }

    private bool _fresh;

    /// <summary>
    /// Called after a scan. After the first scan of a new start (which numbered again the records it needed, so the
    /// table holds words that are in use), if those fill more than half of the limit, the limit grows to twice their
    /// number. A store whose live records hold more distinct words than the limit (50k notes with numbers in them)
    /// otherwise started over on every scan, and every scan numbered all its records again.
    /// </summary>
    public void KeepHeadroom()
    {
        if (!_fresh) return;
        _fresh = false;
        if (_ids.Count > ResetAt / 2) ResetAt = _ids.Count * 2;
    }

    /// <summary>A new scan number: the ids marked from now on are the new text's.</summary>
    public int NextStamp()
    {
        if (_stamp == int.MaxValue)
        {
            Array.Clear(Marks);
            _stamp = 0;
        }

        return ++_stamp;
    }

    public int Intern(string word)
    {
        if (_ids.TryGetValue(word, out var id)) return id;
        id = _ids.Count;
        _ids.Add(word, id);
        if (id >= Marks.Length)
        {
            var n = Marks.Length * 2;
            Array.Resize(ref Marks, n);
            if (claimTokens)
            {
                Array.Resize(ref Flags, n);
                Array.Resize(ref SideA, n);
                Array.Resize(ref SideB, n);
            }
        }

        if (claimTokens)
        {
            Flags[id] = LexicalContradictionDetector.TokenInfo(word, out var a, out var b);
            SideA[id] = a;
            SideB[id] = b;
        }

        return id;
    }

    /// <summary>The ids of distinct words (in the order given).</summary>
    public int[] Intern(string[] words)
    {
        var ids = new int[words.Length];
        for (var i = 0; i < words.Length; i++) ids[i] = Intern(words[i]);
        return ids;
    }
}
