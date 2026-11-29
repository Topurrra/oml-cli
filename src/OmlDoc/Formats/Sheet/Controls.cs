// Form control checkboxes: drawing objects floating over the grid, each
// anchored to a cell. The OOXML containers keep them in the worksheet's
// legacy VML drawing part; a checkbox lands in the cell its anchor starts in.

using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

internal readonly record struct Checkbox(bool Checked, string Caption);

internal static class Controls
{
    private const string VmlDrawingRel =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/vmlDrawing";

    /// A cell's inlines: its own text, then each checkbox with its caption.
    public static List<Inline> CellInlines(string? text, List<Checkbox> boxes)
    {
        var outp = new List<Inline>();
        if (text is not null) outp.Add(Inline.Plain(text));
        foreach (var b in boxes)
        {
            if (outp.Count != 0) outp.Add(Inline.Plain(" "));
            outp.Add(new Inline.Checkbox(b.Checked));
            if (b.Caption.Length != 0) outp.Add(Inline.Plain(" " + b.Caption));
        }
        return outp;
    }

    /// The checkboxes in a worksheet part's VML drawings.
    public static Dictionary<(uint, uint), List<Checkbox>> ReadVmlCheckboxes(Package.Package pkg, string sheetPart)
    {
        var rels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(sheetPart));
        var outp = new Dictionary<(uint, uint), List<Checkbox>>();
        var targets = new List<string>();
        foreach (var (_, r) in rels.Iter())
        {
            if (r.RelType != VmlDrawingRel || r.Mode != TargetMode.Internal) continue;
            if (SheetParser.TryResolve(sheetPart, r.Target) is { } path) targets.Add(path);
        }
        targets.Sort(StringComparer.Ordinal);
        string? prev = null;
        foreach (string target in targets)
        {
            if (target == prev) continue;
            prev = target;
            if (pkg.OptionalXmlPart(target) is { } root) VmlCheckboxes(root, outp);
        }
        return outp;
    }

    private static void VmlCheckboxes(XmlElement root, Dictionary<(uint, uint), List<Checkbox>> outp)
    {
        foreach (var shape in root.Descendants(Ns.Vml, "shape"))
        {
            var data = shape.Find(Ns.XVml, "ClientData");
            if (data is null || data.AttrUnqualified("ObjectType") != "Checkbox") continue;
            if (shape.AttrUnqualified("style") is { } style &&
                style.Replace(" ", "").Contains("visibility:hidden")) continue;
            var anchor = data.Find(Ns.XVml, "Anchor");
            if (anchor is null || AnchorCell(anchor.Text()) is not { } at)
            {
                Log.Debug("skipping a checkbox with no readable anchor");
                continue;
            }
            // Absent means unchecked; 2 is the mixed state, which has no token.
            bool checkedState;
            if (data.Find(Ns.XVml, "Checked") is { } c)
            {
                switch (c.Text().Trim())
                {
                    case "0": checkedState = false; break;
                    case "1": checkedState = true; break;
                    default: continue;
                }
            }
            else checkedState = false;
            string caption = shape.Find(Ns.Vml, "textbox") is { } t
                ? Text.CollapseWs(Text.CleanText(t.Text())).Trim()
                : "";
            if (!outp.TryGetValue(at, out var list)) outp[at] = list = [];
            list.Add(new Checkbox(checkedState, caption));
        }
    }

    /// The (row, col) an x:Anchor starts in:
    /// LeftColumn, LeftOffset, TopRow, TopOffset, ...
    private static (uint, uint)? AnchorCell(string anchor)
    {
        string[] parts = anchor.Split(',');
        if (parts.Length < 3) return null;
        if (ParseU32(parts[0]) is not { } col) return null;
        if (ParseU32(parts[1]) is null) return null;
        if (ParseU32(parts[2]) is not { } row) return null;
        return (row, col);
    }

    private static uint? ParseU32(string s) =>
        uint.TryParse(s.Trim(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out uint v)
            ? v
            : null;
}
