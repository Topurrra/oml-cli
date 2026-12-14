using System.IO.Compression;
using System.Text;
using OmlDoc;

namespace OmlCli.Tests.Docs;

// A sheet whose used range is huge and almost empty is refused with a stable resourceLimit error that says how to fix
// the file; a normal sheet and a dense large one convert as before. The workbooks are built here, never downloaded.
public class SparseSheetTests
{
    const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    const string Pkg = "http://schemas.openxmlformats.org/package/2006/relationships";
    const string Ct = "http://schemas.openxmlformats.org/package/2006/content-types";
    const string Sheet = "application/vnd.openxmlformats-officedocument.spreadsheetml";

    // One worksheet from its <row> elements and an optional trailing element (a merge). Cells are plain numbers.
    static byte[] Workbook(string rows, string after = "")
    {
        var parts = new (string Name, string Body)[]
        {
            ("[Content_Types].xml",
                $"<Types xmlns=\"{Ct}\">"
                + "<Default Extension=\"rels\" "
                + "ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>"
                + "<Default Extension=\"xml\" ContentType=\"application/xml\"/>"
                + $"<Override PartName=\"/xl/workbook.xml\" ContentType=\"{Sheet}.sheet.main+xml\"/>"
                + $"<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"{Sheet}.worksheet+xml\"/></Types>"),
            ("_rels/.rels",
                $"<Relationships xmlns=\"{Pkg}\"><Relationship Id=\"rId1\" Type=\"{Rel}/officeDocument\" "
                + "Target=\"xl/workbook.xml\"/></Relationships>"),
            ("xl/workbook.xml",
                $"<workbook xmlns=\"{Main}\" xmlns:r=\"{Rel}\">"
                + "<sheets><sheet name=\"Data\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels",
                $"<Relationships xmlns=\"{Pkg}\"><Relationship Id=\"rId1\" Type=\"{Rel}/worksheet\" "
                + "Target=\"worksheets/sheet1.xml\"/></Relationships>"),
            ("xl/worksheets/sheet1.xml",
                $"<worksheet xmlns=\"{Main}\"><sheetData>{rows}</sheetData>{after}</worksheet>"),
        };
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, body) in parts)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + body);
            }
        }
        return ms.ToArray();
    }

    static string Convert(byte[] xlsx) => Converter.ToMarkdownBytes(xlsx, Format.Excel, ConvertOptions.Default);

    // Two cells, one at A1 and one far away: a range of about a million cells holding two values.
    const string Stray =
        "<row r=\"1\"><c r=\"A1\"><v>1</v></c></row><row r=\"1000\"><c r=\"ALL1000\"><v>2</v></c></row>";

    static void AssertRefused(byte[] xlsx)
    {
        var e = Assert.Throws<ConvertException>(() => Convert(xlsx));
        Assert.Equal("resourceLimit", e.Code);
        Assert.Equal("max_sparse_grid", e.Limit);
        Assert.Contains("only 2 hold a value", e.Message);
        Assert.Contains("Open the file in Excel, delete the empty rows and columns", e.Message);
    }

    [Fact]
    public void Almost_empty_sheet_with_a_huge_range_is_refused()
    {
        AssertRefused(Workbook(Stray));
    }

    // A merge sends the sheet down the general reader instead of the fast one: the same refusal.
    [Fact]
    public void Almost_empty_sheet_is_refused_by_the_general_reader_too()
    {
        AssertRefused(Workbook(Stray, "<mergeCells count=\"1\"><mergeCell ref=\"B1:C1\"/></mergeCells>"));
    }

    [Fact]
    public void Normal_sheet_converts()
    {
        var rows = "<row r=\"1\"><c r=\"A1\"><v>1</v></c><c r=\"B1\"><v>2</v></c></row>"
            + "<row r=\"2\"><c r=\"A2\"><v>3</v></c><c r=\"B2\"><v>4</v></c></row>";
        var markdown = Convert(Workbook(rows));
        Assert.Contains("| 3 | 4 |", markdown);
    }

    // 520 x 500 = 260,000 positions, over the 250,000 limit, but every one holds a value: not refused.
    [Fact]
    public void Dense_large_sheet_over_the_size_limit_is_not_refused()
    {
        var rows = new StringBuilder();
        for (var r = 1; r <= 520; r++)
        {
            rows.Append($"<row r=\"{r}\">");
            for (var c = 1; c <= 500; c++) rows.Append($"<c r=\"{Column(c)}{r}\"><v>{c}</v></c>");
            rows.Append("</row>");
        }
        var markdown = Convert(Workbook(rows.ToString()));
        Assert.Contains("| 1 | 2 | 3 |", markdown);
    }

    static string Column(int n)
    {
        var name = "";
        for (; n > 0; n = (n - 1) / 26) name = (char)('A' + (n - 1) % 26) + name;
        return name;
    }
}
