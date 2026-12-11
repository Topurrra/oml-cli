using System.Globalization;
using OmlDoc.Model;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Pptx;

internal static partial class PptxParser
{
    private static void ParseShapes(XmlElement parent, SlideCtx ctx, List<Block> blocks, List<int>? shapeStarts = null)
    {
        foreach (var child in parent.ChildElems())
        {
            shapeStarts?.Add(blocks.Count);
            if (child.Is(Ns.Mc, "AlternateContent"))
            {
                if (Mc.AlternateBranch(child, SupportedNs) is { } branch)
                    ParseShapes(branch, ctx, blocks);
                continue;
            }
            if (child.Ns != Ns.P) continue;
            if (ctx.OmitHidden && child.Local is "sp" or "cxnSp" or "grpSp" or "graphicFrame" or "pic"
                && IsHiddenShape(child))
            {
                Interlocked.Increment(ref ctx.HiddenShapes[0]);
                continue;
            }
            switch (child.Local)
            {
                // Connector shapes carry the same p:txBody as plain shapes.
                case "sp" or "cxnSp":
                    ParseShape(child, ctx, blocks);
                    break;
                case "grpSp":
                    ParseShapes(child, ctx, blocks);
                    break;
                case "graphicFrame":
                    ParseGraphicFrame(child, ctx, blocks);
                    break;
                case "pic":
                {
                    string descr = child.FirstDescendant(Ns.P, "cNvPr")?.Attr(Ns.P, "descr") is { } d
                        ? Text.CleanText(d)
                        : "";
                    var rid = child.FirstDescendant(Ns.A, "blip") is { } blip
                        ? blip.AttrQualified(Ns.R, "embed") ?? blip.AttrQualified(Ns.R, "link")
                        : null;
                    // External-mode targets (r:link) become external image
                    // sources; embedded targets are retained as assets.
                    var source = rid is null
                        ? null
                        : Assets.RelImageSource(ctx.Pkg, ctx.Rels, ctx.BasePart, ctx.Assets, rid);
                    if (source is not null || descr.Trim().Length != 0)
                    {
                        blocks.Add(new Block.Paragraph([
                            new Inline.Image(descr, source ?? new ImageSource.Unavailable()),
                        ]));
                    }
                    break;
                }
            }
        }
    }

    private static void ParseShape(XmlElement sp, SlideCtx ctx, List<Block> blocks)
    {
        var ph = sp.FirstDescendant(Ns.P, "ph") is { } p
            ? new PhInfo { PhType = p.Attr(Ns.P, "type") ?? "body", Idx = p.Attr(Ns.P, "idx") }
            : null;
        if (ph is not null && ph.PhType is "sldNum" or "dt" or "ftr") return;
        if (sp.Find(Ns.P, "txBody") is not { } tx) return;
        // Titles get heading semantics but keep their shape-order position.
        if (ph is not null && Cascade.TitleClassOf(ph.PhType) == TitleClass.Title)
            PushTitleHeading(tx, ctx, ph, blocks);
        else
            ParseTextBody(tx, ctx, ph, blocks);
    }

    /// Collapse a title placeholder's paragraphs into one slide heading. Runs
    /// resolve through the full cascade like body text.
    private static void PushTitleHeading(XmlElement tx, SlideCtx ctx, PhInfo? ph, List<Block> blocks)
    {
        var shapeStyles = Cascade.ParseLevelStyles(tx.Find(Ns.A, "lstStyle"));
        var inlines = new List<Inline>();
        foreach (var p in tx.FindAll(Ns.A, "p"))
        {
            var ppr = p.Find(Ns.A, "pPr");
            int lvl = ParseLevel(ppr?.Attr(Ns.A, "lvl"));
            var props = ctx.BaseProps(ph, shapeStyles, lvl);
            if (ppr is not null) props = props.Merge(Cascade.ParagraphProps(ppr));
            var baseStyle = props.Delta.Resolve();
            var para = ParseParaInlines(p, ctx, baseStyle);
            if (Inline.AreEmpty(para)) continue;
            Delta.RebaseEmphasis(para, baseStyle);
            if (inlines.Count != 0) inlines.Add(new Inline.LineBreak());
            inlines.AddRange(para);
        }
        if (!Inline.AreEmpty(inlines))
        {
            string anchor = Inline.ToPlainText(inlines);
            blocks.Add(new Block.Heading(2, anchor, inlines));
        }
    }

    private static void ParseTextBody(XmlElement tx, SlideCtx ctx, PhInfo? ph, List<Block> blocks)
    {
        var shapeStyles = Cascade.ParseLevelStyles(tx.Find(Ns.A, "lstStyle"));
        ulong instance = ++ctx.InstanceCounter.Value;
        var counters = new ulong[Cascade.Levels];
        var started = new bool[Cascade.Levels];
        var listRun = new List<ListEntry>();

        foreach (var p in tx.FindAll(Ns.A, "p"))
        {
            var ppr = p.Find(Ns.A, "pPr");
            int lvl = ParseLevel(ppr?.Attr(Ns.A, "lvl"));
            var props = ctx.BaseProps(ph, shapeStyles, lvl);
            if (ppr is not null) props = props.Merge(Cascade.ParagraphProps(ppr));
            var baseStyle = props.Delta.Resolve();
            var inlines = ParseParaInlines(p, ctx, baseStyle);
            if (Inline.AreEmpty(inlines))
            {
                ListAssembler.FlushList(blocks, listRun);
                continue;
            }
            switch (props.Bullet)
            {
                case Bullet.AutoNum auto:
                {
                    int lvlIdx = Math.Min(lvl, Cascade.Levels - 1);
                    ulong number;
                    if (started[lvlIdx])
                    {
                        number = counters[lvlIdx] == ulong.MaxValue ? ulong.MaxValue : counters[lvlIdx] + 1;
                    }
                    else
                    {
                        started[lvlIdx] = true;
                        number = auto.Start;
                    }
                    counters[lvlIdx] = number;
                    for (int deeper = lvlIdx + 1; deeper < Cascade.Levels; deeper++)
                        started[deeper] = false;
                    listRun.Add(new ListEntry
                    {
                        Level = lvl,
                        Key = new ListKey(instance, auto.Marker),
                        Number = number,
                        Label = auto.Wrap.Label(auto.Marker, number),
                        Blocks = [new Block.Paragraph(inlines)],
                    });
                    break;
                }
                case Bullet.CharBullet:
                    listRun.Add(new ListEntry
                    {
                        Level = lvl,
                        Key = new ListKey(instance, MarkerKind.Bullet),
                        Number = 0,
                        Label = null,
                        Blocks = [new Block.Paragraph(inlines)],
                    });
                    break;
                default:
                    ListAssembler.FlushList(blocks, listRun);
                    if (MathUtil.MathLines(inlines) is { } lines)
                        blocks.AddRange(lines.Select(t => (Block)new Block.Math(t)));
                    else
                        blocks.Add(new Block.Paragraph(inlines));
                    break;
            }
        }
        ListAssembler.FlushList(blocks, listRun);
    }

    private static List<Inline> ParseParaInlines(XmlElement p, SlideCtx ctx, Style baseStyle)
    {
        var outp = new List<Inline>();
        AddParaInlines(p, ctx, baseStyle, outp);
        return outp;
    }

    private static void AddParaInlines(XmlElement p, SlideCtx ctx, Style baseStyle, List<Inline> outp)
    {
        foreach (var child in p.ChildElems())
        {
            // PowerPoint stores equations as a14:m inside mc:AlternateContent/Choice (the Fallback is a picture).
            if (child.Is(Ns.Mc, "AlternateContent"))
            {
                if (Mc.AlternateBranch(child, SupportedNs) is { } branch)
                    AddParaInlines(branch, ctx, baseStyle, outp);
                continue;
            }
            if (child.Is(Ns.A14, "m"))
            {
                var para = child.Find(Ns.M, "oMathPara") ?? child;
                var texs = Omml.OmathParaToTex(para);
                for (int i = 0; i < texs.Count; i++)
                {
                    if (i > 0) outp.Add(new Inline.LineBreak());
                    outp.Add(new Inline.Math(texs[i]));
                }
                continue;
            }
            if (child.Ns != Ns.A) continue;
            switch (child.Local)
            {
                case "r" or "fld":
                {
                    var rpr = child.Find(Ns.A, "rPr");
                    string text = Text.CleanText(child.Find(Ns.A, "t")?.Text() ?? "");
                    if (text.Length == 0) continue;
                    var style = rpr is null ? baseStyle : Cascade.RprDelta(rpr).Apply(baseStyle);
                    Inline inline = new Inline.Text(text, style);
                    var target = rpr?.Find(Ns.A, "hlinkClick")?.AttrQualified(Ns.R, "id") is { } rid &&
                                 ctx.Rels.Get(rid) is { } rel
                        ? ctx.LinkTarget(rel)
                        : null;
                    outp.Add(target is null ? inline : new Inline.Link([inline], target));
                    break;
                }
                case "br":
                    outp.Add(new Inline.LineBreak());
                    break;
            }
        }
    }

    private static void ParseGraphicFrame(XmlElement frame, SlideCtx ctx, List<Block> blocks)
    {
        if (frame.FirstDescendant(Ns.A, "tbl") is { } tbl)
        {
            ParseTable(tbl, ctx, blocks);
            return;
        }
        // Embedded OLE objects: retain identity, media type, and payload.
        if (frame.FirstDescendant(Ns.P, "oleObj") is { } ole)
        {
            string progId = ole.Attr(Ns.P, "progId") ?? "object";
            string name = (ole.Attr(Ns.P, "name") ?? "").Trim();
            string alt = name.Length == 0 ? $"Embedded object: {progId}" : name;
            ImageSource? source = null;
            if (ole.AttrQualified(Ns.R, "id") is { } rid && ctx.RelPart(rid) is { } target)
                source = new ImageSource.Asset(
                    ctx.Assets.Add("application/vnd.ms-ole-object", target.Path, target.Bytes));
            blocks.Add(new Block.Paragraph([new Inline.Image(alt, source ?? new ImageSource.Unavailable())]));
            return;
        }
        if (frame.FirstDescendant(Ns.Chart, "chart") is { } chartRef &&
            chartRef.AttrQualified(Ns.R, "id") is { } chartRid &&
            ctx.RelPart(chartRid) is { } chartPart)
        {
            try
            {
                var chartRoot = XmlParser.ParseXml(chartPart.Bytes);
                blocks.AddRange(ctx.Charts ? ChartExtractor.Blocks(chartRoot) : DrawingML.ChartBlocks(chartRoot));
            }
            catch (ConvertException e) when (!e.IsFatal)
            {
                Log.Warn($"skipping corrupt chart part {chartPart.Path}: {e.Message}");
            }
            return;
        }
        if (frame.FirstDescendant(Ns.Dgm, "relIds") is { } relIds &&
            relIds.AttrQualified(Ns.R, "dm") is { } dmRid &&
            ctx.RelPart(dmRid) is { } dgmPart)
        {
            try
            {
                blocks.AddRange(DrawingML.DiagramBlocks(XmlParser.ParseXml(dgmPart.Bytes)));
            }
            catch (ConvertException e) when (!e.IsFatal)
            {
                Log.Warn($"skipping corrupt diagram part {dgmPart.Path}: {e.Message}");
            }
        }
    }

    /// DrawingML slide table: origins carry gridSpan/rowSpan; merged
    /// continuation cells (hMerge/vMerge) consume covered positions.
    private static void ParseTable(XmlElement tbl, SlideCtx ctx, List<Block> blocks)
    {
        int headerRows = tbl.Find(Ns.A, "tblPr")?.Attr(Ns.A, "firstRow") is "1" or "true" ? 1 : 0;
        var builder = new GridBuilder();
        foreach (var tr in tbl.FindAll(Ns.A, "tr"))
        {
            builder.NextRow();
            foreach (var tc in tr.FindAll(Ns.A, "tc"))
            {
                bool merged = tc.Attr(Ns.A, "hMerge") is "1" or "true" ||
                              tc.Attr(Ns.A, "vMerge") is "1" or "true";
                if (merged)
                {
                    builder.Covered();
                    continue;
                }
                uint colSpan = Math.Max(ParseU32(tc.Attr(Ns.A, "gridSpan")), 1u);
                uint rowSpan = Math.Max(ParseU32(tc.Attr(Ns.A, "rowSpan")), 1u);
                var cellBlocks = new List<Block>();
                if (tc.Find(Ns.A, "txBody") is { } tx)
                    ParseTextBody(tx, ctx, null, cellBlocks);
                builder.Place(Cell.Spanning(cellBlocks, colSpan, rowSpan));
            }
        }
        var table = builder.Finish(TableKind.Data);
        if (table.Grid.Count == 0) return;
        table.HeaderRows = Header.ResolveHeaderRows(table, headerRows);
        blocks.Add(new Block.TableBlock(table));
    }

    private static int ParseLevel(string? v)
    {
        if (v is null) return 0;
        var s = v.StartsWith('+') ? v[1..] : v;
        return ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? (int)Math.Min(n, int.MaxValue)
            : 0;
    }

    private static uint ParseU32(string? v)
    {
        if (v is null) return 1;
        var s = v.StartsWith('+') ? v[1..] : v;
        return uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 1;
    }
}
