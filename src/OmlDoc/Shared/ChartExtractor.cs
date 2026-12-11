using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Package.Xml;

namespace OmlDoc.Shared;

/// Opt-in (ConvertOptions.Charts) extraction of OOXML chart parts: a bold title
/// plus Markdown tables built only from the cached values in the chart XML
/// (c:numCache / c:strCache / c:multiLvlStrCache / literals), never from c:f
/// references. Cached points are aligned by c:pt idx, so gaps stay gaps.
internal static class ChartExtractor
{
    private const int MaxRows = 100_000;

    private sealed record Pts(Dictionary<int, string> Map, int Count)
    {
        public static readonly Pts Empty = new([], 0);
    }

    private sealed record Ser(
        string Name, Pts? Cat, Pts? Val, Pts? X, Pts? Y, Pts? Size, bool Secondary, bool IsXy, bool IsBubble);

    /// Blocks for every chart in the worksheet's drawing parts, in drawing order.
    public static List<Block> SheetBlocks(Package.Package pkg, string sheetPart)
    {
        var blocks = new List<Block>();
        string relsPart = Relationships.RelsPartFor(sheetPart);
        if (!pkg.HasPart(relsPart)) return blocks;
        var rels = Relationships.ReadRels(pkg, relsPart);
        foreach (var (_, rel) in rels.Iter())
        {
            if (rel.Mode != TargetMode.Internal
                || !rel.RelType.EndsWith("/relationships/drawing", StringComparison.Ordinal)) continue;
            string drawingPart;
            try { drawingPart = PathResolver.Resolve(sheetPart, rel.Target).Path; }
            catch (ConvertException) { continue; } // a relationship target outside the package: nothing to read
            XmlElement? drawing;
            try { drawing = pkg.OptionalXmlPart(drawingPart); }
            catch (ConvertException e) when (!e.IsFatal)
            {
                Log.Warn($"skipping corrupt part {drawingPart}: {e.Message}");
                continue;
            }
            if (drawing is null) continue;
            var drawingRels = Relationships.ReadRels(pkg, Relationships.RelsPartFor(drawingPart));
            foreach (var chartRef in drawing.Descendants(Ns.Chart, "chart"))
            {
                if (chartRef.AttrQualified(Ns.R, "id") is not { } rid ||
                    Relationships.RelTargetBytes(pkg, drawingRels, drawingPart, rid) is not { } part) continue;
                try { blocks.AddRange(Blocks(XmlParser.ParseXml(part.Bytes))); }
                catch (ConvertException e) when (!e.IsFatal)
                {
                    Log.Warn($"skipping corrupt chart part {part.Path}: {e.Message}");
                }
            }
        }
        return blocks;
    }

    /// A chart part as blocks: bold title paragraph, then one or more tables.
    public static List<Block> Blocks(XmlElement root)
    {
        var blocks = new List<Block>();
        var chart = root.Is(Ns.Chart, "chartSpace")
            ? root.Find(Ns.Chart, "chart")
            : root.FirstDescendant(Ns.Chart, "chart");
        var plotArea = chart?.Find(Ns.Chart, "plotArea") ?? root.FirstDescendant(Ns.Chart, "plotArea");
        if (plotArea is null) return blocks;

        var series = ReadSeries(plotArea);

        string? title = null;
        bool autoTitle = false;
        if (chart?.Find(Ns.Chart, "title") is { } t)
        {
            title = TitleText(t);
            autoTitle = title is null;
        }
        else if (chart is not null
            && chart.Find(Ns.Chart, "autoTitleDeleted")?.AttrUnqualified("val") is not ("1" or "true"))
        {
            autoTitle = true;
        }
        // Excel's automatic title for a one-series chart is the series name.
        if (title is null && autoTitle && series.Count == 1 && series[0].Name.Length > 0) title = series[0].Name;
        if (!string.IsNullOrWhiteSpace(title))
            blocks.Add(new Block.Paragraph([new Inline.Text(title, new Style(true, false, false, false))]));

        var cats = series.Where(s => !s.IsXy).ToList();
        var xys = series.Where(s => s.IsXy).ToList();
        if (cats.Count > 0)
        {
            string catTitle = AxisTitle(plotArea, "catAx") ?? AxisTitle(plotArea, "dateAx") ?? "";
            if (CategoryTable(cats, catTitle) is { } table) blocks.Add(new Block.TableBlock(table));
        }
        if (xys.Count > 0)
        {
            string xTitle = AxisTitle(plotArea, "valAx") ?? "";
            foreach (var table in XyTables(xys, xTitle)) blocks.Add(new Block.TableBlock(table));
        }
        return blocks;
    }

    private static List<Ser> ReadSeries(XmlElement plotArea)
    {
        var result = new List<Ser>();
        HashSet<string>? primaryAxes = null;
        int n = 0;
        foreach (var group in plotArea.ChildElems())
        {
            if (group.Ns != Ns.Chart || !group.Local.EndsWith("Chart", StringComparison.Ordinal)) continue;
            var sers = group.FindAll(Ns.Chart, "ser").ToList();
            if (sers.Count == 0) continue;
            var axes = group.FindAll(Ns.Chart, "axId").Select(a => a.AttrUnqualified("val") ?? "").ToHashSet();
            bool secondary = false;
            if (primaryAxes is null) primaryAxes = axes;
            else if (axes.Count > 0 && !axes.Overlaps(primaryAxes)) secondary = true;
            bool xy = group.Local is "scatterChart" or "bubbleChart";
            bool bubble = group.Local == "bubbleChart";
            foreach (var ser in sers)
            {
                n++;
                string name = SeriesName(ser);
                if (name.Length == 0) name = $"Series {n}";
                if (secondary) name += " (secondary axis)";
                result.Add(xy
                    ? new Ser(name, null, null, ReadPts(ser.Find(Ns.Chart, "xVal")),
                        ReadPts(ser.Find(Ns.Chart, "yVal")),
                        bubble ? ReadPts(ser.Find(Ns.Chart, "bubbleSize")) : null, secondary, true, bubble)
                    : new Ser(name, ReadPts(ser.Find(Ns.Chart, "cat")), ReadPts(ser.Find(Ns.Chart, "val")),
                        null, null, null, secondary, false, false));
            }
        }
        return result;
    }

    private static string SeriesName(XmlElement ser)
    {
        var tx = ser.Find(Ns.Chart, "tx");
        if (tx is null) return "";
        if (tx.FirstDescendant(Ns.Chart, "strCache") is { } cache)
        {
            foreach (var pt in cache.FindAll(Ns.Chart, "pt"))
                if (pt.Find(Ns.Chart, "v") is { } v) return Text.CleanText(v.Text());
            return "";
        }
        return tx.Find(Ns.Chart, "v") is { } lit ? Text.CleanText(lit.Text()) : "";
    }

    private static string? TitleText(XmlElement title)
    {
        var tx = title.Find(Ns.Chart, "tx");
        if (tx is null) return null;
        if (tx.Find(Ns.Chart, "rich") is { } rich)
        {
            string s = Text.CleanText(DrawingML.DrawingText(rich));
            return s.Trim().Length == 0 ? null : s;
        }
        if (tx.FirstDescendant(Ns.Chart, "strCache") is { } cache)
        {
            foreach (var pt in cache.FindAll(Ns.Chart, "pt"))
                if (pt.Find(Ns.Chart, "v") is { } v)
                {
                    string s = Text.CleanText(v.Text());
                    return s.Trim().Length == 0 ? null : s;
                }
        }
        return null;
    }

    private static string? AxisTitle(XmlElement plotArea, string axis) =>
        plotArea.FindAll(Ns.Chart, axis).Select(a => a.Find(Ns.Chart, "title"))
            .FirstOrDefault(t => t is not null) is { } t
            ? TitleText(t)
            : null;

    /// Cached points of a data reference or literal, keyed by c:pt idx. A
    /// multi-level category cache is flattened to "outer / inner" labels.
    private static Pts ReadPts(XmlElement? holder)
    {
        if (holder is null) return Pts.Empty;
        if (holder.FirstDescendant(Ns.Chart, "multiLvlStrCache") is { } multi) return ReadMultiLevel(multi);
        var cache = holder.FirstDescendant(Ns.Chart, "numCache") ?? holder.FirstDescendant(Ns.Chart, "strCache")
            ?? holder.FirstDescendant(Ns.Chart, "numLit") ?? holder.FirstDescendant(Ns.Chart, "strLit");
        return cache is null ? Pts.Empty : ReadLevel(cache);
    }

    private static Pts ReadLevel(XmlElement cache)
    {
        var map = new Dictionary<int, string>();
        int max = -1;
        foreach (var pt in cache.FindAll(Ns.Chart, "pt"))
        {
            if (!int.TryParse(pt.AttrUnqualified("idx"), System.Globalization.CultureInfo.InvariantCulture, out int idx)
                || idx < 0 || idx >= MaxRows) continue;
            if (pt.Find(Ns.Chart, "v") is not { } v) continue;
            map.TryAdd(idx, Text.CleanText(v.Text()));
            if (idx > max) max = idx;
        }
        int count = cache.Find(Ns.Chart, "ptCount")?.AttrUnqualified("val") is { } pc
            && int.TryParse(pc, System.Globalization.CultureInfo.InvariantCulture, out int c)
            ? Math.Min(c, MaxRows)
            : 0;
        return new Pts(map, Math.Max(count, max + 1));
    }

    private static Pts ReadMultiLevel(XmlElement cache)
    {
        // c:lvl elements run innermost first; an outer label covers every
        // inner point from its idx up to the next outer label.
        var levels = cache.FindAll(Ns.Chart, "lvl").Select(ReadLevel).ToList();
        int count = Math.Max(
            cache.Find(Ns.Chart, "ptCount")?.AttrUnqualified("val") is { } pc
                && int.TryParse(pc, System.Globalization.CultureInfo.InvariantCulture, out int c)
                ? Math.Min(c, MaxRows)
                : 0,
            levels.Count == 0 ? 0 : levels.Max(l => l.Count));
        var map = new Dictionary<int, string>();
        for (int i = 0; i < count; i++)
        {
            var parts = new List<string>();
            for (int l = levels.Count - 1; l >= 0; l--)
            {
                string? label = null;
                if (l == 0) levels[0].Map.TryGetValue(i, out label);
                else
                    for (int j = i; j >= 0; j--)
                        if (levels[l].Map.TryGetValue(j, out label)) break;
                if (!string.IsNullOrEmpty(label)) parts.Add(label);
            }
            if (parts.Count > 0) map[i] = string.Join(" / ", parts);
        }
        return new Pts(map, count);
    }

    private static Cell C(string s) => Cell.FromInlines([Inline.Plain(s)]);

    private static string At(Pts? p, int i) => p is not null && p.Map.TryGetValue(i, out var s) ? s : "";

    private static Table? CategoryTable(List<Ser> series, string catTitle)
    {
        int rows = 0;
        foreach (var s in series) rows = Math.Max(rows, Math.Max(s.Cat?.Count ?? 0, s.Val?.Count ?? 0));
        if (rows == 0) return null;
        var header = new List<Cell> { C(catTitle) };
        header.AddRange(series.Select(s => C(s.Name)));
        var grid = new List<List<Cell>> { header };
        for (int i = 0; i < rows; i++)
        {
            string label = "";
            foreach (var s in series)
            {
                label = At(s.Cat, i);
                if (label.Length > 0) break;
            }
            if (label.Length == 0 && series.All(s => s.Cat is null || s.Cat.Count == 0))
                label = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var row = new List<Cell> { C(label) };
            row.AddRange(series.Select(s => C(At(s.Val, i))));
            grid.Add(row);
        }
        return Table.FromRows(grid, 1, TableKind.Data);
    }

    private static IEnumerable<Table> XyTables(List<Ser> series, string xTitle)
    {
        if (xTitle.Length == 0) xTitle = "X";
        bool shared = series.Count > 1 && series.All(s => !s.IsBubble) &&
            series.All(s => SameXs(series[0].X!, s.X!));
        if (shared)
        {
            int rows = series.Max(s => Math.Max(s.X!.Count, s.Y!.Count));
            var grid = new List<List<Cell>> { new[] { C(xTitle) }.Concat(series.Select(s => C(s.Name))).ToList() };
            for (int i = 0; i < rows; i++)
                grid.Add(new[] { C(At(series[0].X, i)) }.Concat(series.Select(s => C(At(s.Y, i)))).ToList());
            yield return Table.FromRows(grid, 1, TableKind.Data);
            yield break;
        }
        foreach (var s in series)
        {
            int rows = Math.Max(s.X!.Count, Math.Max(s.Y!.Count, s.Size?.Count ?? 0));
            if (rows == 0) continue;
            var head = new List<Cell> { C(xTitle), C(s.Name) };
            if (s.IsBubble) head.Add(C("Size"));
            var grid = new List<List<Cell>> { head };
            for (int i = 0; i < rows; i++)
            {
                var row = new List<Cell> { C(At(s.X, i)), C(At(s.Y, i)) };
                if (s.IsBubble) row.Add(C(At(s.Size, i)));
                grid.Add(row);
            }
            yield return Table.FromRows(grid, 1, TableKind.Data);
        }
    }

    private static bool SameXs(Pts a, Pts b)
    {
        if (a.Count != b.Count || a.Map.Count != b.Map.Count) return false;
        foreach (var (k, v) in a.Map)
            if (!b.Map.TryGetValue(k, out var o) || o != v) return false;
        return true;
    }
}
