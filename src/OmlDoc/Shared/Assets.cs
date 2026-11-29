using OmlDoc.Model;
using OmlDoc.Package;

namespace OmlDoc.Shared;

/// Embedded-asset accumulation with the fixed retained-bytes cap.
public sealed class AssetSink
{
    public List<Asset> Assets { get; } = [];

    // Origin part -> retained asset, so repeated references to the same
    // part share one asset instead of duplicating its bytes (and falsely
    // accumulating against the cap).
    private readonly Dictionary<string, AssetId> _byPart = new(StringComparer.Ordinal);

    internal long Total;

    /// Retain an asset's bytes (copied only when the part is not already
    /// retained). Crossing the retained-bytes cap is a hard error.
    public AssetId Add(string mediaType, string originPart, byte[] bytes)
    {
        if (_byPart.TryGetValue(originPart, out var existing)) return existing;
        Total += bytes.Length;
        if (Total > Limits.MaxAssetTotalBytes)
        {
            throw ConvertException.ResourceLimit(
                "max_asset_total_bytes", "embedded assets exceed the retained-bytes cap");
        }
        var id = new AssetId(Assets.Count);
        _byPart[originPart] = id;
        Assets.Add(new Asset { Id = id, MediaType = mediaType, OriginPart = originPart, Bytes = bytes });
        return id;
    }
}

public static class Assets
{
    /// Resolve an image relationship to its source. External-mode
    /// relationships carry the image's URL directly; internal-mode targets
    /// load from the package and are retained as assets. Failures degrade
    /// to null per the unified policy; fatal errors propagate.
    public static ImageSource? RelImageSource(
        Package.Package pkg, Relationships rels, string basePart, AssetSink assets, string relId)
    {
        var rel = rels.Get(relId);
        if (rel is null) return null;
        if (rel.Mode == TargetMode.External)
            return rel.Target.Length > 0 ? new ImageSource.External(rel.Target) : null;
        if (Relationships.RelTargetBytes(pkg, rels, basePart, relId) is not { } target) return null;
        var media = MediaTypeFor(target.Path);
        var id = assets.Add(media, target.Path, target.Bytes);
        return new ImageSource.Asset(id);
    }

    /// MIME type from a part path's extension.
    public static string MediaTypeFor(string part)
    {
        int dot = part.LastIndexOf('.');
        var ext = dot >= 0 ? part[(dot + 1)..].ToLowerAscii() : "";
        return ext switch
        {
            "png" => "image/png",
            "jpg" or "jpeg" => "image/jpeg",
            "gif" => "image/gif",
            "bmp" => "image/bmp",
            "tif" or "tiff" => "image/tiff",
            "svg" => "image/svg+xml",
            "emf" => "image/emf",
            "wmf" => "image/wmf",
            "webp" => "image/webp",
            _ => "application/octet-stream",
        };
    }
}
