using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

internal static partial class Xlsx
{
    /// Part name for a workbook-level sibling: the relationship of the given
    /// type when present, else the conventional name next to the workbook part.
    internal static string SiblingPartName(Relationships rels, string basePart, string rel, string conventional)
    {
        if (rels.FirstOfType(rel) is { } r && SheetParser.TryResolve(basePart, r.Target) is { } path) return path;
        int slash = basePart.LastIndexOf('/');
        return slash >= 0 ? $"{basePart[..slash]}/{conventional}" : conventional;
    }

    private static XmlElement? SiblingPart(
        Package.Package pkg, Relationships rels, string basePart, string rel, string conventional) =>
        pkg.OptionalXmlPart(SiblingPartName(rels, basePart, rel, conventional));

    private static List<string> SharedStrings(XmlElement root)
    {
        var outp = new List<string>();
        if (root.Find(Ns.Sml, "sst") is not { } sst) return outp;
        foreach (var si in sst.FindAll(Ns.Sml, "si")) outp.Add(Text.CleanText(RichText(si)));
        return outp;
    }

    /// Text of an `si` or `is`: a single `t`, or rich-text `r` runs
    /// concatenated. Phonetic guides (`rPh`) are not content.
    private static string RichText(XmlElement item)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var child in item.ChildElems())
        {
            if (child.Is(Ns.Sml, "t")) sb.Append(child.Text());
            else if (child.Is(Ns.Sml, "r") && child.Find(Ns.Sml, "t") is { } t) sb.Append(t.Text());
        }
        return sb.ToString();
    }

    /// xl/styles.xml reduced to the ordered cellXfs list, each entry's
    /// numFmtId resolved to a parsed format (null means General).
    internal sealed class Styles
    {
        private readonly List<NumberFormat?> _xfs;

        private Styles(List<NumberFormat?> xfs) => _xfs = xfs;

        public static Styles Read(XmlElement? root)
        {
            if (root is null) return new Styles([]);
            var custom = new Dictionary<uint, string>();
            foreach (var fmts in root.Descendants(Ns.Sml, "numFmts"))
            {
                foreach (var nf in fmts.FindAll(Ns.Sml, "numFmt"))
                {
                    if (ParseU32(nf.AttrUnqualified("numFmtId")) is { } id &&
                        nf.AttrUnqualified("formatCode") is { } code)
                    {
                        custom[id] = code;
                    }
                }
            }
            var cache = new Dictionary<uint, NumberFormat?>();
            var xfs = new List<NumberFormat?>();
            if (root.FirstDescendant(Ns.Sml, "cellXfs") is { } cellXfs)
            {
                foreach (var xf in cellXfs.FindAll(Ns.Sml, "xf"))
                {
                    uint id = ParseU32(xf.AttrUnqualified("numFmtId")) ?? 0;
                    if (!cache.TryGetValue(id, out var fmt)) cache[id] = fmt = ResolveFormat(id, custom);
                    xfs.Add(fmt);
                }
            }
            return new Styles(xfs);
        }

        public NumberFormat? ForCellIndex(ulong? idx)
        {
            ulong i = idx ?? 0;
            return i < (ulong)_xfs.Count ? _xfs[(int)i] : null;
        }

        public NumberFormat? ForCell(string? s)
        {
            ulong i = ParseIndex(s) ?? 0;
            return i < (ulong)_xfs.Count ? _xfs[(int)i] : null;
        }
    }

    /// A numFmtId's format: the file's own numFmt entries first, then the
    /// built-in table. Unknown ids and unsupported codes fall back to General.
    internal static NumberFormat? ResolveFormat(uint id, Dictionary<uint, string> custom)
    {
        string? code = custom.GetValueOrDefault(id) ?? NumberFormat.BuiltinCode(id);
        if (code is null)
        {
            if (id != 0) Log.Debug($"numFmtId {id} has no resolvable code, rendering as General");
            return null;
        }
        if (NumberFormat.Parse(code) is { } f) return f;
        Log.Debug($"unsupported number format {PathResolver.DebugQuote(code)}, rendering as General");
        return null;
    }

    /// One worksheet, parsed but not yet filtered or gridded.
    internal sealed class SheetContent
    {
        public Dictionary<(uint Row, uint Col), string> Cells = [];
        public Dictionary<(uint Row, uint Col), List<Checkbox>> Checkboxes = [];
        public List<CellComment> Comments = [];
        public List<CellLink> Links = [];
        public HashSet<uint> HiddenRows = [];
        public List<(uint Min, uint Max)> HiddenCols = [];
        public List<(uint R1, uint C1, uint R2, uint C2)> Merges = [];
    }
}
