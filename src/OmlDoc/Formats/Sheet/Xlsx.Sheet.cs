using System.Globalization;
using System.Text;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

internal static partial class Xlsx
{
    private static SheetContent ReadSheet(
        XmlElement worksheet, List<string> shared, Styles styles, bool date1904, bool includeFormulas = false)
    {
        var outp = new SheetContent();
        foreach (var cols in worksheet.FindAll(Ns.Sml, "cols"))
        {
            foreach (var col in cols.FindAll(Ns.Sml, "col"))
            {
                if (!BoolAttr(col.AttrUnqualified("hidden"))) continue;
                uint? min = Bound(col, "min"), max = Bound(col, "max");
                if (min is { } lo && max is { } hi && lo <= hi)
                {
                    outp.HiddenCols.Add((lo, Math.Min(hi, MaxCols - 1)));
                }
            }
        }
        uint nextRow = 0;
        foreach (var sd in worksheet.FindAll(Ns.Sml, "sheetData"))
        {
            foreach (var row in sd.FindAll(Ns.Sml, "row"))
            {
                uint r = Bound(row, "r") ?? nextRow;
                if (r >= MaxRows) continue;
                nextRow = r + 1;
                if (BoolAttr(row.AttrUnqualified("hidden"))) outp.HiddenRows.Add(r);
                uint nextCol = 0;
                foreach (var c in row.FindAll(Ns.Sml, "c"))
                {
                    uint cr, cc;
                    if (c.AttrUnqualified("r") is { } reference)
                    {
                        if (ParseRef(reference) is not { } rc) continue;
                        (cr, cc) = rc;
                    }
                    else
                    {
                        (cr, cc) = (r, nextCol);
                    }
                    nextCol = cc + 1;
                    if (cr >= MaxRows || cc >= MaxCols) continue;
                    string text = CellText(c, shared, styles, date1904, includeFormulas);
                    if (text.Length != 0) outp.Cells[(cr, cc)] = text;
                }
            }
        }
        foreach (var mc in worksheet.FindAll(Ns.Sml, "mergeCells"))
        {
            foreach (var merge in mc.FindAll(Ns.Sml, "mergeCell"))
            {
                if (merge.AttrUnqualified("ref") is not { } reference || ParseRegion(reference) is not { } region)
                {
                    Log.Debug("skipping unparseable merge reference");
                    continue;
                }
                if (region.R1 != region.R2 || region.C1 != region.C2) outp.Merges.Add(region);
            }
        }
        return outp;
    }

    /// The sheet's `hyperlinks` block, read without parsing the sheet data: the element is cut out of the part
    /// bytes and parsed under the worksheet root's start tag (which carries the namespace declarations).
    private static List<CellLink> ReadLinks(Package.Package pkg, string sheetPart, byte[]? xml)
    {
        if (xml is null) return [];
        var span = xml.AsSpan();
        int from = 0, open = -1, nameAt = -1;
        while (open < 0)
        {
            int hit = span[from..].IndexOf("hyperlinks"u8);
            if (hit < 0) return [];
            hit += from;
            from = hit + 10;
            int lt = hit - 1;
            while (lt >= 0 && span[lt] != '<' && span[lt] != '>' && span[lt] != ' ') lt--;
            if (lt < 0 || span[lt] != '<' || from >= span.Length
                || span[from] is not ((byte)'>' or (byte)' ' or (byte)'/')) continue;
            open = lt;
            nameAt = hit;
        }
        // Root start tag: the first element that is not a declaration or comment.
        int root = 0;
        while (true)
        {
            int lt = span[root..].IndexOf((byte)'<');
            if (lt < 0) return [];
            root += lt;
            if (root + 1 < span.Length && span[root + 1] is (byte)'?' or (byte)'!') { root++; continue; }
            break;
        }
        int rootEnd = span[root..].IndexOf((byte)'>');
        if (rootEnd < 0 || root + rootEnd >= open) return [];
        rootEnd += root;
        if (span[rootEnd - 1] == '/') return [];
        int nameEnd = root + 1;
        while (nameEnd < rootEnd && span[nameEnd] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            nameEnd++;
        var rootName = span[(root + 1)..nameEnd];
        string prefix = Encoding.UTF8.GetString(span[(open + 1)..nameAt]);
        var closeTag = Encoding.UTF8.GetBytes($"</{prefix}hyperlinks>");
        int close = span[open..].IndexOf(closeTag);
        if (close < 0) return [];
        close += open + closeTag.Length;
        var wrapped = new List<byte>(rootEnd - root + 1 + close - open + rootName.Length + 3);
        wrapped.AddRange(span[root..(rootEnd + 1)].ToArray());
        wrapped.AddRange(span[open..close].ToArray());
        wrapped.AddRange("</"u8.ToArray());
        wrapped.AddRange(rootName.ToArray());
        wrapped.Add((byte)'>');

        var links = new List<CellLink>();
        try
        {
            var tree = XmlParser.ParseXml(wrapped.ToArray());
            var block = tree.Find(Ns.Sml, "worksheet")?.Find(Ns.Sml, "hyperlinks");
            if (block is null) return [];
            string relsPart = Relationships.RelsPartFor(sheetPart);
            var rels = pkg.HasPart(relsPart) ? Relationships.ReadRels(pkg, relsPart) : null;
            foreach (var h in block.FindAll(Ns.Sml, "hyperlink"))
            {
                if (h.AttrUnqualified("ref") is not { } reference || ParseRegion(reference) is not { } region) continue;
                LinkTarget? target = null;
                if (h.AttrQualified(Ns.R, "id") is { } rid && rels?.Get(rid) is { } rel)
                {
                    target = Fields.ClassifyRelTarget(rel.Mode == TargetMode.External, rel.Target);
                    if (h.AttrUnqualified("location") is { Length: > 0 } frag && target is LinkTarget.External ext
                        && !ext.Url.Contains('#'))
                        target = new LinkTarget.External($"{ext.Url}#{frag}");
                }
                else if (h.AttrUnqualified("location") is { Length: > 0 } location)
                {
                    // "Sheet2!A1" or "'My Sheet'!A1": the target is the sheet (its heading); a defined name has no
                    // target here.
                    int bang = location.LastIndexOf('!');
                    if (bang > 0)
                    {
                        string sheetName = location[..bang];
                        if (sheetName.Length > 1 && sheetName[0] == '\'' && sheetName[^1] == '\'')
                            sheetName = sheetName[1..^1].Replace("''", "'");
                        target = new LinkTarget.Anchor(sheetName);
                    }
                }
                if (target is null or { IsEmpty: true }) continue;
                links.Add(new CellLink(region.R1, region.C1, region.R2, region.C2, target));
            }
        }
        catch (ConvertException e) when (!e.IsFatal)
        {
            Log.Warn($"skipping hyperlinks of {sheetPart}: {e.Message}");
            return [];
        }
        return links;
    }

    private static List<CellComment> ReadCommentsForSheet(Package.Package pkg, string sheetPart)
    {
        string relsPart = Relationships.RelsPartFor(sheetPart);
        if (!pkg.HasPart(relsPart)) return [];
        var rels = Relationships.ReadRels(pkg, relsPart);
        string? commentTarget = null;
        foreach (var (_, rel) in rels.Iter())
        {
            if (rel.RelType == CommentsRel && rel.Mode == TargetMode.Internal)
            {
                commentTarget = rel.Target;
                break;
            }
        }
        if (commentTarget is null) return [];
        string commentPart;
        try { commentPart = PathResolver.Resolve(sheetPart, commentTarget).Path; }
        catch (ConvertException) { return []; }

        var root = pkg.OptionalXmlPart(commentPart);
        if (root is null) return [];

        var authors = new List<string>();
        if (root.FirstDescendant(Ns.Sml, "authors") is { } authorsEl)
        {
            foreach (var a in authorsEl.FindAll(Ns.Sml, "author"))
                authors.Add(Text.CleanText(a.Text()).Trim());
        }

        var result = new List<CellComment>();
        if (root.FirstDescendant(Ns.Sml, "commentList") is { } listEl)
        {
            foreach (var cm in listEl.FindAll(Ns.Sml, "comment"))
            {
                string cellRef = cm.AttrUnqualified("ref") ?? "";
                if (ParseRef(cellRef) is not { } rc) continue;
                int authorIdx = int.TryParse(
                    cm.AttrUnqualified("authorId"), NumberStyles.None, CultureInfo.InvariantCulture, out int ai)
                    ? ai : -1;
                string author = authorIdx >= 0 && authorIdx < authors.Count ? authors[authorIdx] : "";
                string text = cm.Find(Ns.Sml, "text") is { } textEl ? Text.CleanText(RichText(textEl)).Trim() : "";
                if (text.Length == 0) continue;
                result.Add(new CellComment(rc.Row, rc.Col, cellRef, author, text));
            }
        }
        return result;
    }

    private static List<List<Block>> ReadHeaderFooterSections(XmlElement worksheet)
    {
        var sections = new List<List<Block>>();
        foreach (var hf in worksheet.FindAll(Ns.Sml, "headerFooter"))
        {
            foreach (var child in hf.ChildElems())
            {
                string raw = child.Text();
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string cleaned = CleanHeaderFooterText(raw);
                if (cleaned.Length == 0) continue;
                sections.Add([new Block.Paragraph([Inline.Plain(cleaned)])]);
            }
        }
        return sections;
    }

    private static string CleanHeaderFooterText(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            if (ch != '&')
            {
                sb.Append(ch);
                continue;
            }
            if (i + 1 >= raw.Length) break;
            char next = raw[i + 1];
            if (next == '&')
            {
                sb.Append('&');
                i++;
                continue;
            }
            if (next == '"')
            {
                int close = raw.IndexOf('"', i + 2);
                i = close >= 0 ? close : i + 1;
                continue;
            }
            if (next is 'K' or 'k' && i + 7 < raw.Length)
            {
                i += 7;
                continue;
            }
            if (next is >= '0' and <= '9')
            {
                i++;
                while (i + 1 < raw.Length && raw[i + 1] is >= '0' and <= '9') i++;
                continue;
            }
            if (next is 'L' or 'C' or 'R')
            {
                if (sb.Length > 0 && sb[^1] is not (' ' or '\n')) sb.Append(' ');
                i++;
                continue;
            }
            if (next is 'B' or 'I' or 'U' or 'S' or 'E' or 'X' or 'Y' or 'O' or 'H')
            {
                i++;
                continue;
            }
            if (next is 'P' or 'N' or 'D' or 'T' or 'G' or 'F' or 'A' or 'Z')
            {
                if (next == 'P') sb.Append("[page]");
                else if (next == 'N') sb.Append("[pages]");
                else if (next == 'D') sb.Append("[date]");
                else if (next == 'T') sb.Append("[time]");
                else if (next == 'F') sb.Append("[file]");
                else if (next == 'A') sb.Append("[sheet]");
                i++;
                continue;
            }
        }
        return Text.CleanText(sb.ToString()).Trim();
    }

    private static uint? Bound(XmlElement e, string name)
    {
        uint? v = ParseU32(e.AttrUnqualified(name));
        return v is { } n && n > 0 ? n - 1 : null;
    }
}
