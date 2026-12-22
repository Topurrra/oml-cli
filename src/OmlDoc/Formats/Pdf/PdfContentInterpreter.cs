using System.Text;

namespace OmlDoc.Formats.Pdf;

/// PDF content-stream interpreter supporting graphics/text matrices, nested Form
/// XObjects, font/ToUnicode decoding, inline/XObject image presence detection,
/// strike lines, and link annotations.
internal sealed partial class PdfContentInterpreter
{
    private readonly record struct Matrix2D(double A, double B, double C, double D, double E, double F)
    {
        public static readonly Matrix2D Identity = new(1, 0, 0, 1, 0, 0);

        public Matrix2D Multiply(Matrix2D m) => new(
            A * m.A + B * m.C,
            A * m.B + B * m.D,
            C * m.A + D * m.C,
            C * m.B + D * m.D,
            E * m.A + F * m.C + m.E,
            E * m.B + F * m.D + m.F);

        public (double X, double Y) Transform(double x, double y) =>
            (A * x + C * y + E, B * x + D * y + F);
    }

    private struct GState
    {
        public Matrix2D Ctm;
        public PdfFont Font;
        public double FontSize;
        public double CharSpace;
        public double WordSpace;
        public double HorizScale;
        public double Leading;
        public double Rise;
    }

    private readonly record struct StrikeLine(double X0, double X1, double Y);

    private readonly PdfDocument _doc;
    private readonly PdfPageExtract _output = new();
    private readonly List<StrikeLine> _strikes = [];
    private readonly StringBuilder _runSb = new();
    private readonly List<double> _charBounds = [];

    private GState _gs = new()
    {
        Ctm = Matrix2D.Identity,
        Font = PdfFont.Default,
        FontSize = 12,
        HorizScale = 1.0,
    };
    private readonly Stack<GState> _gStack = new(16);
    private Matrix2D _tm = Matrix2D.Identity;
    private Matrix2D _tlm = Matrix2D.Identity;
    private bool _inText;
    private bool _struckTag;
    private readonly Stack<bool> _bdcStruckStack = new(8);

    private double _curX, _curY;
    private double _startX, _startY;
    private readonly List<(double X0, double Y0, double X1, double Y1)> _pendingSegments = [];
    private readonly List<(double X0, double Y0, double X1, double Y1)> _pathEdges = [];
    private readonly List<(double X0, double Y0, double X1, double Y1)> _pathRects = [];
    private bool _pathCurved;
    private const int MaxRulesPerPage = 20000;

    private void ClosePathEdge()
    {
        if (_curX != _startX || _curY != _startY)
        {
            var (tx0, ty0) = _gs.Ctm.Transform(_curX, _curY);
            var (tx1, ty1) = _gs.Ctm.Transform(_startX, _startY);
            _pathEdges.Add((tx0, ty0, tx1, ty1));
        }
        _curX = _startX;
        _curY = _startY;
    }

    private void ClearPath()
    {
        _pathEdges.Clear();
        _pathRects.Clear();
        _pathCurved = false;
    }

    /// Records the straight axis-aligned pieces of the current path as ruling lines (table borders):
    /// stroked lines and rectangle edges, and filled rectangles or polygons thin enough to be drawn lines.
    private void EmitRules(bool stroked)
    {
        var rules = _output.Rules;
        if (rules.Count >= MaxRulesPerPage) { ClearPath(); return; }
        if (stroked)
        {
            foreach (var (x0, y0, x1, y1) in _pathEdges) AddRule(x0, y0, x1, y1);
            foreach (var (x0, y0, x1, y1) in _pathRects)
            {
                AddRule(x0, y0, x1, y0);
                AddRule(x0, y1, x1, y1);
                AddRule(x0, y0, x0, y1);
                AddRule(x1, y0, x1, y1);
            }
        }
        else
        {
            foreach (var (x0, y0, x1, y1) in _pathRects) AddThin(x0, y0, x1, y1);
            if (!_pathCurved && _pathEdges.Count is >= 2 and <= 6)
            {
                double bx0 = double.MaxValue, by0 = double.MaxValue, bx1 = double.MinValue, by1 = double.MinValue;
                foreach (var (x0, y0, x1, y1) in _pathEdges)
                {
                    bx0 = Math.Min(bx0, Math.Min(x0, x1)); bx1 = Math.Max(bx1, Math.Max(x0, x1));
                    by0 = Math.Min(by0, Math.Min(y0, y1)); by1 = Math.Max(by1, Math.Max(y0, y1));
                }
                AddThin(bx0, by0, bx1, by1);
            }
        }
        ClearPath();

        void AddThin(double x0, double y0, double x1, double y1)
        {
            double w = x1 - x0, h = y1 - y0;
            if (h <= 2.5 && w >= 3) AddRule(x0, (y0 + y1) * 0.5, x1, (y0 + y1) * 0.5);
            else if (w <= 2.5 && h >= 3) AddRule((x0 + x1) * 0.5, y0, (x0 + x1) * 0.5, y1);
        }

        void AddRule(double x0, double y0, double x1, double y1)
        {
            if (rules.Count >= MaxRulesPerPage) return;
            double dx = Math.Abs(x1 - x0), dy = Math.Abs(y1 - y0);
            if (dy <= 1.0 && dx >= 3)
                rules.Add(new PdfRule(Math.Min(x0, x1), (y0 + y1) * 0.5, Math.Max(x0, x1), (y0 + y1) * 0.5));
            else if (dx <= 1.0 && dy >= 3)
                rules.Add(new PdfRule((x0 + x1) * 0.5, Math.Min(y0, y1), (x0 + x1) * 0.5, Math.Max(y0, y1)));
        }
    }

    private PdfContentInterpreter(PdfDocument doc) => _doc = doc;

    private bool _prov;

    /// Box of a run in user space (convention: 1 em tall, baseline 25% from the bottom, in the writing direction's
    /// frame).
    private int OrigBox(double x0, double y0, double x1, double y1, double fs, byte dir)
    {
        if (!_prov) return 0;
        var list = _output.Boxes ??= [];
        list.Add(RunBox(x0, y0, x1, y1, fs, dir));
        return list.Count;
    }

    private static double[] RunBox(double x0, double y0, double x1, double y1, double fs, byte dir) =>
        dir switch
        {
            1 => [x0 - 0.75 * fs, Math.Min(y0, y1), x0 + 0.25 * fs, Math.Max(y0, y1)],
            3 => [x0 - 0.25 * fs, Math.Min(y0, y1), x0 + 0.75 * fs, Math.Max(y0, y1)],
            2 => [Math.Min(x0, x1), y0 - 0.75 * fs, Math.Max(x0, x1), y0 + 0.25 * fs],
            _ => [x0, y0 - 0.25 * fs, Math.Max(x0, x1), y0 + 0.75 * fs],
        };

    private void RecordGap(double x0, double y0, double x1, double y1, double fs, byte dir)
    {
        var box = RunBox(x0, y0, x1, y1, fs, dir);
        if (_output.IncompleteText is not { } prior) _output.IncompleteText = box;
        else
        {
            prior[0] = Math.Min(prior[0], box[0]);
            prior[1] = Math.Min(prior[1], box[1]);
            prior[2] = Math.Max(prior[2], box[2]);
            prior[3] = Math.Max(prior[3], box[3]);
        }
    }

    /// Reads /CropBox of a page, walking up /Parent for an inherited value.
    private static double[]? ReadCropBox(PdfDocument doc, PdfObj pageDict)
    {
        PdfObj? node = pageDict;
        for (int depth = 0; depth < 64 && node is not null; depth++)
        {
            if (doc.Resolve(node.DictGet("CropBox")) is { Kind: PdfKind.Array } arr && arr.ArrayVal.Count >= 4)
            {
                var vals = new double[4];
                for (int i = 0; i < 4; i++)
                {
                    var n = doc.Resolve(arr.ArrayVal[i])?.AsDouble();
                    if (n is null) return null;
                    vals[i] = n.Value;
                }
                return vals;
            }
            node = doc.Resolve(node.DictGet("Parent"));
        }
        return null;
    }

    public static PdfPageExtract ExtractPage(PdfDocument doc, PdfPageNode page, bool provenance = false)
    {
        var interp = new PdfContentInterpreter(doc);
        interp._output.MediaBox = page.MediaBox;
        interp._prov = provenance;
        interp.CollectLinkAnnotations(page.PageDict);

        byte[] combined = ConcatContents(doc, page.PageDict);
        if (combined.Length > 0)
            interp.ExecuteStream(combined, page.InheritedResources, page.PageDict.DictGet("Resources"), formDepth: 0);

        if (interp._strikes.Count > 0 && interp._output.Runs.Count > 0)
            interp.ApplyStrikeLines();

        if (provenance || interp._output.HasImages || interp._output.IncompleteText is not null)
            interp._output.CropBox = ReadCropBox(doc, page.PageDict);
        return interp._output;
    }

    private void CollectLinkAnnotations(PdfObj pageDict)
    {
        var annots = _doc.Resolve(pageDict.DictGet("Annots"));
        if (annots is null || annots.Kind != PdfKind.Array) return;
        foreach (var aRef in annots.ArrayVal)
        {
            var a = _doc.Resolve(aRef);
            if (a is null) continue;
            if (_doc.Resolve(a.DictGet("Subtype"))?.AsName() != "Link") continue;
            var rect = _doc.Resolve(a.DictGet("Rect"));
            if (rect is null || rect.Kind != PdfKind.Array || rect.ArrayVal.Count < 4) continue;
            var action = _doc.Resolve(a.DictGet("A"));
            var uriObj = _doc.Resolve(action?.DictGet("URI"));
            if (uriObj is not { Kind: PdfKind.Bytes }) continue;
            string url = DecodePdfTextString(uriObj.BytesVal);
            if (url.Length == 0) continue;

            double x0 = _doc.Resolve(rect.ArrayVal[0])?.AsDouble() ?? 0;
            double y0 = _doc.Resolve(rect.ArrayVal[1])?.AsDouble() ?? 0;
            double x1 = _doc.Resolve(rect.ArrayVal[2])?.AsDouble() ?? 0;
            double y1 = _doc.Resolve(rect.ArrayVal[3])?.AsDouble() ?? 0;
            _output.Links.Add(
                new PdfLinkBox(Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1), url));
        }
    }

    internal static string DecodePdfTextString(byte[] b)
    {
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(b, 2, (b.Length - 2) & ~1);
        return Encoding.UTF8.GetString(b);
    }

    private static byte[] ConcatContents(PdfDocument doc, PdfObj pageDict)
    {
        var contents = doc.Resolve(pageDict.DictGet("Contents"));
        if (contents is null || contents.Kind == PdfKind.Null) return [];
        if (contents.Kind == PdfKind.Stream && contents.StreamVal is { } stm)
            return doc.ReadStreamBytes(stm);
        if (contents.Kind == PdfKind.Array)
        {
            if (contents.ArrayVal.Count == 1
                && doc.Resolve(contents.ArrayVal[0]) is { Kind: PdfKind.Stream, StreamVal: { } s0 })
                return doc.ReadStreamBytes(s0);

            using var ms = new MemoryStream();
            foreach (var item in contents.ArrayVal)
            {
                if (doc.Resolve(item) is { Kind: PdfKind.Stream, StreamVal: { } s })
                {
                    var part = doc.ReadStreamBytes(s);
                    ms.Write(part);
                    ms.WriteByte((byte)'\n');
                }
            }
            return ms.ToArray();
        }
        return [];
    }
}
