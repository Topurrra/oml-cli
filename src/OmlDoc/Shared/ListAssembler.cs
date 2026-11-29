using OmlDoc.Model;

namespace OmlDoc.Shared;

/// Identity of a resolved list at one level: which list instance the entry
/// belongs to and what marker its level uses.
public readonly record struct ListKey(ulong Instance, MarkerKind Marker);

/// One flat, fully resolved list paragraph (plus any blocks attached to the
/// same item, like text-box content anchored in it).
public sealed class ListEntry
{
    public int Level { get; set; }
    public ListKey Key { get; set; }

    /// Effective item number at this entry (ignored for bullets).
    public ulong Number { get; set; }

    /// Literal marker text when the source number text is not reproducible
    /// from the marker kind and number alone (composite number text).
    public string? Label { get; set; }

    public List<Block> Blocks { get; set; } = [];
}

/// Nested-list assembly with numbering identity. Assembly splits runs
/// whenever the identity or marker kind changes at a level, or an ordered
/// sequence is non-contiguous (a restart), so the renderer's start + index
/// numbering reproduces the source exactly.
public static class ListAssembler
{
    /// Pop the accumulated run of list paragraphs into list blocks; one
    /// block per identity segment.
    public static void FlushList(List<Block> blocks, List<ListEntry> run)
    {
        if (run.Count == 0) return;
        var entries = run.ToList();
        run.Clear();
        blocks.AddRange(BuildLists(entries));
    }

    /// Fold a flat run into nested lists, splitting at identity/marker
    /// changes and ordered-sequence discontinuities.
    public static List<Block> BuildLists(List<ListEntry> entries)
    {
        if (entries.Count == 0) return [];
        int minLvl = entries.Min(e => e.Level);
        var output = new List<Block>();
        List? current = null;
        ListKey curKey = default;
        ulong lastNumber = 0;

        void FlushCurrent()
        {
            if (current is { Items.Count: > 0 }) output.Add(new Block.ListBlock(current));
            current = null;
        }

        int idx = 0;
        while (idx < entries.Count)
        {
            if (entries[idx].Level <= minLvl)
            {
                var entry = entries[idx++];
                bool split = current is null
                    || curKey != entry.Key
                    || (entry.Key.Marker.Ordered() && (lastNumber == ulong.MaxValue || entry.Number != lastNumber + 1));
                if (split)
                {
                    FlushCurrent();
                    current = new List
                    {
                        Marker = entry.Key.Marker,
                        Start = entry.Key.Marker.Ordered() ? entry.Number : 1,
                    };
                    curKey = entry.Key;
                }
                current!.Items.Add(new ListItem { Blocks = entry.Blocks, MarkerLabel = entry.Label });
                lastNumber = entry.Number;
            }
            else
            {
                var sub = new List<ListEntry>();
                while (idx < entries.Count && entries[idx].Level > minLvl) sub.Add(entries[idx++]);
                var sublists = BuildLists(sub);
                if (sublists.Count == 0) continue;
                if (current is null)
                {
                    // Sub-level content with no parent item yet: host it in
                    // an anonymous item so nesting is preserved.
                    curKey = new ListKey(ulong.MaxValue, MarkerKind.Bullet);
                    current = new List { Marker = MarkerKind.Bullet, Start = 1 };
                    lastNumber = 0;
                }
                if (current.Items.Count == 0) current.Items.Add(new ListItem());
                current.Items[^1].Blocks.AddRange(sublists);
            }
        }
        FlushCurrent();
        return output;
    }
}
