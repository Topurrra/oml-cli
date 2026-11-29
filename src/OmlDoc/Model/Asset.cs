namespace OmlDoc.Model;

/// Index into Document.Assets.
public readonly record struct AssetId(int Value);

/// An embedded binary asset (image, object payload). Bytes are always retained
/// so the document stays self-contained; total retained bytes are capped at
/// parse time by the fixed max_asset_total_bytes limit.
public sealed class Asset
{
    public AssetId Id { get; set; }
    public string MediaType { get; set; } = "";
    public string OriginPart { get; set; } = "";
    public byte[] Bytes { get; set; } = [];
}
