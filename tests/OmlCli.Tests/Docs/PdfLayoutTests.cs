using System.Text;
using OmlDoc;
using OmlDoc.Model;

namespace OmlCli.Tests.Docs;

public class PdfLayoutTests
{
    private static string Text(int x, int y, string text, int size = 12) =>
        $"BT /F1 {size} Tf {x} {y} Td ({text}) Tj ET\n";

    private static string Table(int top, string[] items, string header = "Units", bool ruled = true)
    {
        var s = new StringBuilder();
        if (ruled)
        {
            foreach (int x in new[] { 50, 250, 400, 560 }) s.Append($"{x} {top} m {x} {top - 72} l S\n");
            for (int y = top; y >= top - 72; y -= 24) s.Append($"50 {y} m 560 {y} l S\n");
        }
        s.Append(Text(59, top - 16, "Item")).Append(Text(259, top - 16, header)).Append(Text(409, top - 16, "Price"));
        for (int i = 0; i < items.Length; i++)
        {
            int y = top - 40 - i * 24;
            s.Append(Text(59, y, items[i])).Append(Text(259, y, $"{12 + i}")).Append(Text(409, y, $"{40 + i}"));
        }
        return s.ToString();
    }

    [Fact]
    public void ShortColumnsReadDownBeforeAcross()
    {
        string[] left = ["North teams sent their orders.", "They checked the order lines.", "They closed the first ledger."];
        string[] right = ["South teams ran their report.", "They confirmed the amounts.", "They filed the second ledger."];
        string stream = "";
        for (int i = 0; i < 3; i++)
            stream += Text(50, 650 - i * 15, left[i]) + Text(330, 650 - i * 15, right[i]);
        var pdf = Streams(stream);
        var (_, markdown) = Converter.Convert(pdf, Format.Pdf, null);
        Assert.Equal(string.Join(' ', left) + "\n\n" + string.Join(' ', right), markdown.Trim());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void JoinedTableKeepsBothSourceRegionsAndOffsets(bool ruled)
    {
        string margin = Text(50, 762, "Weekly inventory", 16);
        byte[] pdf = Streams(margin + Table(125, ["Pens", "Paper"], ruled: ruled),
            margin + Table(720, ["Books", "Tubs"], ruled: ruled));
        var opts = new ConvertOptions { Provenance = true };
        var (doc, markdown) = Converter.Convert(pdf, Format.Pdf, opts);
        Assert.Equal("| Item | Units | Price |\n| --- | --- | --- |\n| Pens | 12 | 40 |\n| Paper | 13 | 41 |\n" +
            "| Books | 12 | 40 |\n| Tubs | 13 | 41 |", markdown.Trim());
        Assert.Equal(2, doc.Blocks.Count);
        var first = Assert.IsType<Block.TableBlock>(doc.Blocks[0]);
        var second = Assert.IsType<Block.TableBlock>(doc.Blocks[1]);
        Assert.False(first.ContinuesPrevious);
        Assert.True(second.ContinuesPrevious);
    }

    [Fact]
    public void BlankPageRetainsPhysicalNumber()
    {
        var result = Converter.Convert(Streams(Text(50, 610, "Order status"), ""), Format.Pdf, null);
        Assert.Equal(2, result.Document.PageCount);
        var warning = Assert.Single(result.Document.ExtractionWarnings);
        Assert.Equal(2, warning.Page);
        Assert.Equal("blank-page", warning.Code);
    }

    [Fact]
    public void ScannedPageStillRequestsRecognition()
    {
        var pdf = Build([Text(50, 610, "Order"), "q 612 0 0 792 0 0 cm /Scan Do Q\n"], true);
        var error = Assert.Throws<ConvertException>(() => Converter.Convert(pdf, Format.Pdf, null));
        Assert.Equal("needsOcr", error.Code);
    }

    private static byte[] Streams(params string[] pages) => Build(pages, scan: false);


    private static byte[] Build(string[] pages, bool scan)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        };
        if (scan)
        {
            objects.Add("<< /Type /XObject /Subtype /Image /Width 100 /Height 100 /BitsPerComponent 8 " +
                        "/ColorSpace /DeviceGray /Length 10000 >>\nstream\n" + new string('x', 10000) + "\nendstream");
        }
        var image = scan ? "/XObject << /Scan 4 0 R >> " : "";
        var kids = new List<string>();
        foreach (var stream in pages)
        {
            objects.Add($"<< /Length {Encoding.ASCII.GetByteCount(stream)} >>\nstream\n{stream}endstream");
            int contentId = objects.Count;
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << {image}/Font << /F1 3 0 R >> >> /Contents {contentId} 0 R >>");
            kids.Add($"{objects.Count} 0 R");
        }
        objects[1] = $"<< /Type /Pages /Kids [{string.Join(' ', kids)}] /Count {kids.Count} >>";

        var sb = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
            sb.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }
        int xref = Encoding.ASCII.GetByteCount(sb.ToString());
        sb.Append("xref\n0 ").Append(objects.Count + 1).Append("\n0000000000 65535 f \n");
        foreach (int o in offsets) sb.Append(o.ToString("D10")).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size ").Append(objects.Count + 1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}
