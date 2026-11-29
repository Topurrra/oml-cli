using OmlDoc.Package.Xml;

namespace OmlDoc.Package;

/// Well-known OPC relationship types (Transitional form).
public static class RelType
{
    public const string OfficeDocument =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument";
    public const string Styles =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles";
    public const string Numbering =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/numbering";
    public const string Footnotes =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/footnotes";
    public const string Endnotes =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/endnotes";
}

public enum TargetMode
{
    Internal,
    External,
}

public sealed record Relationship(string Target, string RelType, TargetMode Mode);

/// OPC relationship parts, typed. An absent or corrupt rels part yields an
/// empty map; resource-limit errors always propagate.
public sealed class Relationships
{
    private readonly Dictionary<string, Relationship> _map;

    internal Relationships(Dictionary<string, Relationship> map) => _map = map;

    public Relationship? Get(string id) => _map.GetValueOrDefault(id);

    /// Internal-mode target for an id, the common case for parts.
    public string? InternalTarget(string id) =>
        Get(id) is { Mode: TargetMode.Internal } r ? r.Target : null;

    public IEnumerable<KeyValuePair<string, Relationship>> Iter() => _map;

    /// The internal-mode relationship of a given type, lowest id first so
    /// the pick is deterministic when a producer emits duplicates.
    public Relationship? FirstOfType(string relType)
    {
        Relationship? best = null;
        string? bestId = null;
        foreach (var (id, r) in _map)
        {
            if (r.RelType != relType || r.Mode != TargetMode.Internal) continue;
            if (bestId is null || string.CompareOrdinal(id, bestId) < 0)
            {
                best = r;
                bestId = id;
            }
        }
        return best;
    }

    public static Relationships ReadRels(Package pkg, string part)
    {
        var map = new Dictionary<string, Relationship>();
        var root = pkg.OptionalXmlPart(part);
        if (root is null) return new Relationships(map);
        foreach (var rel in root.Descendants(Ns.PkgRels, "Relationship"))
        {
            if (rel.AttrAny("Id") is not { } id || rel.AttrAny("Target") is not { } target) continue;
            var mode = rel.AttrAny("TargetMode") is { } m && m.Equals("external", StringComparison.OrdinalIgnoreCase)
                ? TargetMode.External
                : TargetMode.Internal;
            var type = rel.AttrAny("Type") ?? "";
            type = XmlParser.NormalizeOoxmlUri(type) ?? type;
            map[id] = new Relationship(target, type, mode);
        }
        return new Relationships(map);
    }

    /// Load an internal relationship target's bytes, resolved against the
    /// part the relationship appears in. Unknown ids, external targets, and
    /// unresolvable or unreadable targets degrade (log + null); fatal
    /// resource-limit errors always propagate.
    public static (string Path, byte[] Bytes)? RelTargetBytes(
        Package pkg, Relationships rels, string basePart, string relId)
    {
        var rel = rels.Get(relId);
        if (rel is null || rel.Mode != TargetMode.Internal) return null;
        Target target;
        try
        {
            target = PathResolver.Resolve(basePart, rel.Target);
        }
        catch (ConvertException e)
        {
            Log.Warn($"skipping unresolvable relationship target \"{rel.Target}\": {e.Message}");
            return null;
        }
        var bytes = pkg.OptionalPart(target.Path);
        if (bytes is null)
        {
            Log.Warn($"relationship target {target.Path} is missing");
            return null;
        }
        return (target.Path, bytes);
    }

    /// Conventional rels part name (word/document.xml -> word/_rels/document.xml.rels).
    public static string RelsPartFor(string part)
    {
        int slash = part.LastIndexOf('/');
        return slash >= 0
            ? $"{part[..slash]}/_rels/{part[(slash + 1)..]}.rels"
            : $"_rels/{part}.rels";
    }
}
