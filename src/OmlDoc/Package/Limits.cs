namespace OmlDoc.Package;

/// Fixed safety limits, applied identically to every conversion. Crossing one
/// returns a resourceLimit error, always. Deliberately not configurable.
public static class Limits
{
    public const ulong MaxEntryBytes = 128 * 1024 * 1024;
    public const ulong MaxTotalBytes = 512 * 1024 * 1024;
    public const int MaxEntryCount = 100_000;
    public const int MaxXmlDepth = 256;
    /// Elements per part for the tree parser, which keeps every node in memory
    /// (measured about 250 bytes per node: 2,000,000 nodes is about 0.5 GB).
    public const int MaxXmlNodes = 2_000_000;
    /// Elements per part for the forward-only sheet readers (xlsx, ods), which
    /// keep no nodes. Derived from the part size cap: the smallest element,
    /// "&lt;a/&gt;", is 4 bytes and real data at least 8, so a part of at most
    /// MaxEntryBytes holds at most MaxEntryBytes / 8 genuine elements and a denser
    /// part (a node bomb) is refused.
    public const int MaxStreamNodes = (int)(MaxEntryBytes / 8);
    public const ulong MaxGridSlots = 4_000_000;
    /// A sheet whose extent covers more grid positions than this must hold a value in at least one position of
    /// every MinGridFill. A few stray far-away cells otherwise turn a 4 KB file into millions of empty table cells
    /// (measured: 700 MB peak for Markdown, under MaxGridSlots).
    public const ulong MaxSparseGridSlots = 250_000;
    public const ulong MinGridFill = 16;
    public const ulong MaxExpansion = 4_000_000;
    public const ulong MaxExpansionTextBytes = 64 * 1024 * 1024;
    public const int MaxAssetTotalBytes = 128 * 1024 * 1024;
    public const int MaxRecordDepth = 64;
    public const ulong MaxRecords = 16_000_000;
}
