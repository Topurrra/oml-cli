using OmlDoc.Model;

namespace OmlDoc.Formats.Pdf;

/// Block provenance (page + bounding box), computed only when ConvertOptions.Provenance is on.
///
/// Box convention: every text run contributes [X, Y - 0.25 * size, EndX, Y + 0.75 * size] where Y is the run's
/// baseline and size its effective font size (fonts give no reliable ascent/descent here, so a fixed
/// 1 em box with the baseline 25% from the bottom is used). A block's box is the union of its runs' boxes
/// (ruled tables: the ruled region). Coordinates are PDF user space (points, y up) of the unrotated page,
/// shifted so that the origin is the bottom-left of the CropBox (MediaBox when there is none). A page /Rotate
/// does not change them: the content stream's own coordinates are reported, not the displayed ones.
/// Runs of pages with mixed text directions are rewritten into a virtual frame by NormalizeDirections; each run
/// carries its original user-space box (PdfTextRun.Box, an index into PdfPageExtract.Boxes) through that rewrite,
/// so boxes stay true.
/// Paragraphs and lists are flushed at every page break, so a block never spans pages here.
internal static partial class PdfLayout
{
    private struct BBox
    {
        public int Page;
        public double X0, Y0, X1, Y1;
        public bool Has;

        public void Add(double x0, double y0, double x1, double y1)
        {
            if (!Has) { X0 = x0; Y0 = y0; X1 = x1; Y1 = y1; Has = true; return; }
            if (x0 < X0) X0 = x0;
            if (y0 < Y0) Y0 = y0;
            if (x1 > X1) X1 = x1;
            if (y1 > Y1) Y1 = y1;
        }

        public void Add(in BBox o)
        {
            if (!o.Has) return;
            if (!Has) Page = o.Page;
            Add(o.X0, o.Y0, o.X1, o.Y1);
        }
    }

    /// Box of one visual line (already shifted by the page origin).
    private static BBox LineBox(VisualLine line, PdfPageExtract page, int pageNo)
    {
        var (ox, oy, _, _) = PageFrame(page);
        var b = new BBox { Page = pageNo };
        if (line.Table is not null)
        {
            b.Add(
                line.MinX - ox, Math.Min(line.TableY0, line.Y) - oy, line.MaxX - ox,
                Math.Max(line.TableY0, line.Y) - oy);
            return b;
        }
        foreach (var r in line.Runs)
        {
            if (string.IsNullOrWhiteSpace(r.Text)) continue;
            // Orig is the run's box before NormalizeDirections rewrote it into a virtual frame.
            if (r.Box > 0 && page.Boxes is { } bx && bx[r.Box - 1] is var o)
            {
                b.Add(o[0] - ox, o[1] - oy, o[2] - ox, o[3] - oy);
                continue;
            }
            b.Add(r.X - ox, r.Y - r.FontSize * 0.25 - oy, Math.Max(r.EndX, r.X) - ox, r.Y + r.FontSize * 0.75 - oy);
        }
        if (!b.Has)
            b.Add(
                line.MinX - ox, line.BaseY - line.BaseFontSize * 0.25 - oy, line.MaxX - ox,
                line.BaseY + line.BaseFontSize * 0.75 - oy);
        return b;
    }

    /// Index (1-based, 0 = none) of the union of two side-table boxes; appends to the table.
    private static int UnionBoxes(List<double[]>? boxes, int a, int b)
    {
        if (boxes is null || a == 0) return b;
        if (b == 0) return a;
        double[] x = boxes[a - 1], y = boxes[b - 1];
        boxes.Add([Math.Min(x[0], y[0]), Math.Min(x[1], y[1]), Math.Max(x[2], y[2]), Math.Max(x[3], y[3])]);
        return boxes.Count;
    }

    /// Origin offset and size of the page's crop box (media box when absent; Letter when neither is known).
    private static (double Ox, double Oy, double W, double H) PageFrame(PdfPageExtract page)
    {
        var box = page.CropBox ?? page.MediaBox;
        if (box is not { Length: 4 }) return (0, 0, 612, 792);
        double x0 = Math.Min(box[0], box[2]), x1 = Math.Max(box[0], box[2]);
        double y0 = Math.Min(box[1], box[3]), y1 = Math.Max(box[1], box[3]);
        return (x0, y0, x1 - x0, y1 - y0);
    }

    private static Provenance MakeSource(in BBox b, int index)
    {
        float x0 = (float)b.X0, y0 = (float)b.Y0, x1 = (float)b.X1, y1 = (float)b.Y1;
        if (x1 <= x0) x1 = x0 + 0.01f;
        if (y1 <= y0) y1 = y0 + 0.01f;
        return new Provenance { Page = b.Page, Bbox = [x0, y0, x1, y1], Index = index };
    }

    /// Paragraph blocks inside a list block, nested lists included: one per ListEntry that built it.
    private static int CountListParagraphs(Block block)
    {
        if (block is Block.Paragraph) return 1;
        if (block is not Block.ListBlock lb) return 0;
        int n = 0;
        foreach (var item in lb.List.Items)
        {
            foreach (var b in item.Blocks) n += CountListParagraphs(b);
        }
        return n;
    }
}
