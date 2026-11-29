namespace OmlDoc.Package;

/// Fixed safety limits, applied identically to every conversion. Crossing one
/// returns a resourceLimit error, always. Deliberately not configurable.
public static class Limits
{
    public const ulong MaxEntryBytes = 128 * 1024 * 1024;
    public const ulong MaxTotalBytes = 512 * 1024 * 1024;
    public const int MaxEntryCount = 100_000;
    public const int MaxXmlDepth = 256;
    public const int MaxXmlNodes = 2_000_000;
    public const ulong MaxGridSlots = 4_000_000;
    public const ulong MaxExpansion = 4_000_000;
    public const ulong MaxExpansionTextBytes = 64 * 1024 * 1024;
    public const int MaxAssetTotalBytes = 128 * 1024 * 1024;
    public const int MaxRecordDepth = 64;
    public const ulong MaxRecords = 16_000_000;
}
