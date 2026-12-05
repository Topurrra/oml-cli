using System.Text;

namespace OmlDoc.Formats.Pdf;

internal readonly record struct PdfTextRun(
    double X,
    double Y,
    double EndX,
    double FontSize,
    bool Bold,
    bool Italic,
    bool Struck,
    string Text,
    double SpaceEm,
    double[]? CharXs = null,
    byte Dir = 0,
    double EndY = 0,
    // Provenance only: 1-based index into PdfPageExtract.Boxes (the run's user-space box before any direction
    // rewrite in PdfLayout); 0 = none. An int sits in the struct's existing padding, so the size is unchanged.
    int Box = 0);

internal readonly record struct PdfLinkBox(
    double X0,
    double Y0,
    double X1,
    double Y1,
    string Url);

/// An axis-aligned ruling line in page space: horizontal when Y0 == Y1, vertical when X0 == X1.
internal readonly record struct PdfRule(double X0, double Y0, double X1, double Y1)
{
    public bool Horizontal => Y1 - Y0 < X1 - X0;
}

internal sealed class PdfPageExtract
{
    public readonly List<PdfTextRun> Runs = [];
    public readonly List<PdfLinkBox> Links = [];
    public readonly List<PdfRule> Rules = [];
    public bool HasImages;
    /// Page MediaBox [x0 y0 x1 y1], when the page tree gives one.
    public double[]? MediaBox;
    /// Page CropBox (inherited through /Parent), read only when provenance is requested; null otherwise.
    public double[]? CropBox;
    /// Provenance only (null otherwise): original run boxes [x0, y0, x1, y1], indexed by PdfTextRun.Box - 1.
    public List<double[]>? Boxes;
    /// Filled paths with curves: many of them on a page with almost no text means the text was drawn as outlines.
    public int CurvedFills;
}

/// PDF content-stream interpreter supporting graphics/text matrices, nested Form
/// XObjects, font/ToUnicode decoding, inline/XObject image presence detection,
/// strike lines, and link annotations.
internal sealed class PdfContentInterpreter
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
            if (dy <= 1.0 && dx >= 3) rules.Add(new PdfRule(Math.Min(x0, x1), (y0 + y1) * 0.5, Math.Max(x0, x1), (y0 + y1) * 0.5));
            else if (dx <= 1.0 && dy >= 3) rules.Add(new PdfRule((x0 + x1) * 0.5, Math.Min(y0, y1), (x0 + x1) * 0.5, Math.Max(y0, y1)));
        }
    }

    private PdfContentInterpreter(PdfDocument doc) => _doc = doc;

    private bool _prov;

    /// Box of a run in user space (convention: 1 em tall, baseline 25% from the bottom, in the writing direction's frame).
    private int OrigBox(double x0, double y0, double x1, double y1, double fs, byte dir)
    {
        if (!_prov) return 0;
        double[] box = dir switch
        {
            1 => [x0 - 0.75 * fs, Math.Min(y0, y1), x0 + 0.25 * fs, Math.Max(y0, y1)],
            3 => [x0 - 0.25 * fs, Math.Min(y0, y1), x0 + 0.75 * fs, Math.Max(y0, y1)],
            2 => [Math.Min(x0, x1), y0 - 0.75 * fs, Math.Max(x0, x1), y0 + 0.25 * fs],
            _ => [x0, y0 - 0.25 * fs, Math.Max(x0, x1), y0 + 0.75 * fs],
        };
        var list = _output.Boxes ??= [];
        list.Add(box);
        return list.Count;
    }

    /// Reads /CropBox of a page, walking up /Parent for an inherited value. Used only for provenance.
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
        if (provenance) interp._output.CropBox = ReadCropBox(doc, page.PageDict);
        interp.CollectLinkAnnotations(page.PageDict);

        byte[] combined = ConcatContents(doc, page.PageDict);
        if (combined.Length > 0)
            interp.ExecuteStream(combined, page.InheritedResources, page.PageDict.DictGet("Resources"), formDepth: 0);

        if (interp._strikes.Count > 0 && interp._output.Runs.Count > 0)
            interp.ApplyStrikeLines();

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
            _output.Links.Add(new PdfLinkBox(Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1), url));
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
            if (contents.ArrayVal.Count == 1 && doc.Resolve(contents.ArrayVal[0]) is { Kind: PdfKind.Stream, StreamVal: { } s0 })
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

    private void ExecuteStream(
        byte[] streamBytes, List<PdfObj> inheritedRes, PdfObj? ownResRef, int formDepth)
    {
        if (formDepth > 16) return;
        var resolvedOwn = _doc.Resolve(ownResRef);
        var resChain = resolvedOwn is { Kind: PdfKind.Dict }
            ? [.. inheritedRes, resolvedOwn]
            : inheritedRes;

        var lexer = new PdfLexer(streamBytes, 0);
        var args = new List<ContentTok>(16);

        while (lexer.NextContentToken(out var tok))
        {
            if (tok.Kind != ContentTokKind.Op)
            {
                if (args.Count < 128) args.Add(tok);
                continue;
            }

            string op = tok.StrVal;
            switch (op)
            {
                case "q":
                    if (_gStack.Count < 64) _gStack.Push(_gs);
                    break;
                case "Q":
                    if (_gStack.Count > 0) _gs = _gStack.Pop();
                    break;
                case "cm":
                    if (args.Count >= 6)
                    {
                        var m = new Matrix2D(N(args, 0), N(args, 1), N(args, 2), N(args, 3), N(args, 4), N(args, 5));
                        _gs.Ctm = m.Multiply(_gs.Ctm);
                    }
                    break;
                case "BT":
                    _inText = true;
                    _tm = Matrix2D.Identity;
                    _tlm = Matrix2D.Identity;
                    break;
                case "ET":
                    _inText = false;
                    break;
                case "Tf":
                    if (args.Count >= 2)
                    {
                        string fontName = args[^2].StrVal;
                        double sz = N(args, args.Count - 1);
                        _gs.Font = LookupFont(resChain, fontName);
                        _gs.FontSize = sz != 0 ? sz : 12.0;
                    }
                    break;
                case "Tc":
                    if (args.Count >= 1) _gs.CharSpace = N(args, 0);
                    break;
                case "Tw":
                    if (args.Count >= 1) _gs.WordSpace = N(args, 0);
                    break;
                case "Tz":
                    if (args.Count >= 1) _gs.HorizScale = N(args, 0) * 0.01;
                    break;
                case "TL":
                    if (args.Count >= 1) _gs.Leading = N(args, 0);
                    break;
                case "Ts":
                    if (args.Count >= 1) _gs.Rise = N(args, 0);
                    break;
                case "Td":
                    if (_inText && args.Count >= 2)
                    {
                        _tlm = new Matrix2D(1, 0, 0, 1, N(args, 0), N(args, 1)).Multiply(_tlm);
                        _tm = _tlm;
                    }
                    break;
                case "TD":
                    if (_inText && args.Count >= 2)
                    {
                        double ty = N(args, 1);
                        _gs.Leading = -ty;
                        _tlm = new Matrix2D(1, 0, 0, 1, N(args, 0), ty).Multiply(_tlm);
                        _tm = _tlm;
                    }
                    break;
                case "Tm":
                    if (_inText && args.Count >= 6)
                    {
                        _tlm = new Matrix2D(N(args, 0), N(args, 1), N(args, 2), N(args, 3), N(args, 4), N(args, 5));
                        _tm = _tlm;
                    }
                    break;
                case "T*":
                    if (_inText)
                    {
                        _tlm = new Matrix2D(1, 0, 0, 1, 0, -_gs.Leading).Multiply(_tlm);
                        _tm = _tlm;
                    }
                    break;
                case "Tj":
                    if (_inText && args.Count >= 1 && args[0].Kind == ContentTokKind.Bytes)
                        ShowString(args[0].BytesVal);
                    break;
                case "'":
                    if (_inText && args.Count >= 1 && args[0].Kind == ContentTokKind.Bytes)
                    {
                        _tlm = new Matrix2D(1, 0, 0, 1, 0, -_gs.Leading).Multiply(_tlm);
                        _tm = _tlm;
                        ShowString(args[0].BytesVal);
                    }
                    break;
                case "\"":
                    if (_inText && args.Count >= 3 && args[2].Kind == ContentTokKind.Bytes)
                    {
                        _gs.WordSpace = N(args, 0);
                        _gs.CharSpace = N(args, 1);
                        _tlm = new Matrix2D(1, 0, 0, 1, 0, -_gs.Leading).Multiply(_tlm);
                        _tm = _tlm;
                        ShowString(args[2].BytesVal);
                    }
                    break;
                case "TJ":
                    if (_inText && args.Count >= 1 && args[0].Kind == ContentTokKind.Array)
                        ShowArray(args[0].ArrayVal);
                    break;
                case "BMC":
                {
                    _bdcStruckStack.Push(_struckTag);
                    if (args.Count >= 1 && args[0].Kind == ContentTokKind.Name && args[0].StrVal == "Struck")
                        _struckTag = true;
                    break;
                }
                case "BDC":
                {
                    _bdcStruckStack.Push(_struckTag);
                    if (args.Count >= 1 && args[0].Kind == ContentTokKind.Name && args[0].StrVal == "Struck")
                        _struckTag = true;
                    break;
                }
                case "EMC":
                    if (_bdcStruckStack.Count > 0) _struckTag = _bdcStruckStack.Pop();
                    break;
                case "m":
                    if (args.Count >= 2)
                    {
                        _curX = N(args, 0); _curY = N(args, 1);
                        _startX = _curX; _startY = _curY;
                    }
                    break;
                case "l":
                    if (args.Count >= 2)
                    {
                        double nx = N(args, 0), ny = N(args, 1);
                        var (tx0, ty0) = _gs.Ctm.Transform(_curX, _curY);
                        var (tx1, ty1) = _gs.Ctm.Transform(nx, ny);
                        _pendingSegments.Add((tx0, ty0, tx1, ty1));
                        _pathEdges.Add((tx0, ty0, tx1, ty1));
                        _curX = nx; _curY = ny;
                    }
                    break;
                case "c":
                    if (args.Count >= 6) { _curX = N(args, 4); _curY = N(args, 5); _pathCurved = true; }
                    break;
                case "v" or "y":
                    if (args.Count >= 4) { _curX = N(args, 2); _curY = N(args, 3); _pathCurved = true; }
                    break;
                case "h":
                    ClosePathEdge();
                    break;
                case "re":
                    if (args.Count >= 4)
                    {
                        double rx = N(args, 0), ry = N(args, 1), rw = N(args, 2), rh = N(args, 3);
                        var (ax, ay) = _gs.Ctm.Transform(rx, ry);
                        var (bx, by) = _gs.Ctm.Transform(rx + rw, ry + rh);
                        _pathRects.Add((Math.Min(ax, bx), Math.Min(ay, by), Math.Max(ax, bx), Math.Max(ay, by)));
                        _curX = _startX = rx; _curY = _startY = ry;
                    }
                    break;
                case "S" or "s" or "B" or "b" or "B*" or "b*":
                    if (op is "S" or "s" or "B" or "b")
                    {
                        foreach (var (sx0, sy0, sx1, sy1) in _pendingSegments)
                        {
                            if (Math.Abs(sy1 - sy0) <= 1.2 && Math.Abs(sx1 - sx0) >= 2.0)
                                _strikes.Add(new StrikeLine(Math.Min(sx0, sx1), Math.Max(sx0, sx1), (sy0 + sy1) * 0.5));
                        }
                    }
                    if (op is "s" or "b" or "b*") ClosePathEdge();
                    EmitRules(stroked: true);
                    _pendingSegments.Clear();
                    break;
                case "f" or "F" or "f*":
                    if (_pathCurved) _output.CurvedFills++;
                    EmitRules(stroked: false);
                    _pendingSegments.Clear();
                    break;
                case "n":
                    ClearPath();
                    _pendingSegments.Clear();
                    break;
                case "BI":
                    _output.HasImages = true;
                    SkipInlineImage(ref lexer, streamBytes);
                    break;
                case "Do":
                    if (args.Count >= 1 && args[0].Kind == ContentTokKind.Name)
                        InvokeXObject(resChain, args[0].StrVal, formDepth);
                    break;
            }
            args.Clear();
        }
    }

    private void ShowString(byte[] bytes)
    {
        double charEm = _gs.FontSize != 0 ? _gs.CharSpace / _gs.FontSize : 0;
        double wordEm = _gs.FontSize != 0 ? _gs.WordSpace / _gs.FontSize : 0;
        var (text, widthEm, charEndsEm) = _gs.Font.DecodeAndMeasureWithCharEnds(bytes, charEm, wordEm, trackChars: true);

        var combined = _tm.Multiply(_gs.Ctm);
        double effFontSize = Math.Abs(_gs.FontSize) * Math.Sqrt(combined.A * combined.A + combined.B * combined.B);
        if (effFontSize <= 0.1) effFontSize = Math.Abs(_gs.FontSize);

        var (x0, y0) = combined.Transform(0, _gs.Rise);
        double dxScale = _gs.FontSize * _gs.HorizScale;
        double dxText = widthEm * dxScale;
        var (x1, y1) = combined.Transform(dxText, _gs.Rise);

        _tm = new Matrix2D(1, 0, 0, 1, dxText, 0).Multiply(_tm);

        if (text.Length > 0)
        {
            byte dir = DirOf(combined);
            if (dir != 0)
            {
                _output.Runs.Add(new PdfTextRun(
                    x0, y0, Math.Max(x0, x1), effFontSize,
                    _gs.Font.Bold, _gs.Font.Italic, _struckTag, text, _gs.Font.SpaceWidthEm, null, dir, y1, OrigBox(x0, y0, x1, y1, effFontSize, dir)));
                return;
            }
            double[]? charXs = null;
            if (charEndsEm is { Length: > 0 } && charEndsEm.Length == text.Length)
            {
                charXs = new double[text.Length + 1];
                charXs[0] = x0;
                for (int ci = 0; ci < charEndsEm.Length; ci++)
                {
                    var (cx, _) = combined.Transform(charEndsEm[ci] * dxScale, _gs.Rise);
                    charXs[ci + 1] = cx;
                }
            }

            _output.Runs.Add(new PdfTextRun(
                x0, y0, Math.Max(x0, x1), effFontSize,
                _gs.Font.Bold, _gs.Font.Italic, _struckTag, text, _gs.Font.SpaceWidthEm, charXs, 0, 0, OrigBox(x0, y0, x1, y1, effFontSize, 0)));
        }
    }

    /// Writing direction of text under a matrix: 0 left to right, 1 bottom to top (90 degrees counter-clockwise),
    /// 2 upside down, 3 top to bottom.
    private static byte DirOf(Matrix2D m)
    {
        if (Math.Abs(m.B) <= Math.Abs(m.A) * 0.2) return m.A >= 0 ? (byte)0 : (byte)2;
        return m.B > 0 ? (byte)1 : (byte)3;
    }

    private void ShowArray(List<ContentTok> arr)
    {
        double charEm = _gs.FontSize != 0 ? _gs.CharSpace / _gs.FontSize : 0;
        double wordEm = _gs.FontSize != 0 ? _gs.WordSpace / _gs.FontSize : 0;
        var combined = _tm.Multiply(_gs.Ctm);
        double effFontSize = Math.Abs(_gs.FontSize) * Math.Sqrt(combined.A * combined.A + combined.B * combined.B);
        if (effFontSize <= 0.1) effFontSize = Math.Abs(_gs.FontSize);

        var runSb = new StringBuilder();
        var charBoundaries = new List<double>();
        double? runX0 = null;
        double runY0 = 0;
        double runLastX = 0;
        double runLastY = 0;
        byte dir = DirOf(combined);

        void Flush()
        {
            if (runSb.Length > 0 && runX0 is { } rx0)
            {
                double[]? charXs = dir == 0 && charBoundaries.Count == runSb.Length + 1 ? charBoundaries.ToArray() : null;
                _output.Runs.Add(new PdfTextRun(
                    rx0, runY0, Math.Max(rx0, runLastX), effFontSize,
                    _gs.Font.Bold, _gs.Font.Italic, _struckTag, runSb.ToString(), _gs.Font.SpaceWidthEm, charXs,
                    dir, dir == 0 ? 0 : runLastY, OrigBox(rx0, runY0, runLastX, runLastY, effFontSize, dir)));
                runSb.Clear();
                charBoundaries.Clear();
                runX0 = null;
            }
        }

        for (int i = 0; i < arr.Count; i++)
        {
            var item = arr[i];
            if (item.Kind == ContentTokKind.Bytes)
            {
                var (text, widthEm, charEndsEm) = _gs.Font.DecodeAndMeasureWithCharEnds(item.BytesVal, charEm, wordEm, trackChars: true);
                var c = _tm.Multiply(_gs.Ctm);
                var (x0, y0) = c.Transform(0, _gs.Rise);
                double dxScale = _gs.FontSize * _gs.HorizScale;
                double dxText = widthEm * dxScale;
                var (x1, y1) = c.Transform(dxText, _gs.Rise);
                _tm = new Matrix2D(1, 0, 0, 1, dxText, 0).Multiply(_tm);

                if (text.Length > 0)
                {
                    if (runX0 is null)
                    {
                        runX0 = x0;
                        runY0 = y0;
                        charBoundaries.Add(x0);
                    }
                    else if (charBoundaries.Count == runSb.Length + 1)
                    {
                        // Small kerning gap belongs before first glyph of next chunk
                    }

                    if (charEndsEm is { Length: > 0 } && charEndsEm.Length == text.Length)
                    {
                        for (int ci = 0; ci < charEndsEm.Length; ci++)
                        {
                            var (cx, _) = c.Transform(charEndsEm[ci] * dxScale, _gs.Rise);
                            charBoundaries.Add(cx);
                        }
                    }

                    runSb.Append(text);
                    runLastX = x1;
                    runLastY = y1;
                }
            }
            else if (item.Kind == ContentTokKind.Number)
            {
                // Kerning adjustment in thousandths of em; large negative shift acts as word space.
                double shiftText = -(item.NumVal * 0.001) * _gs.FontSize * _gs.HorizScale;
                _tm = new Matrix2D(1, 0, 0, 1, shiftText, 0).Multiply(_tm);
                if (item.NumVal <= -180 && runSb.Length > 0)
                {
                    Flush();
                }
            }
        }
        Flush();
    }

    private void ApplyStrikeLines()
    {
        // A strike line lies on text: most of its length is covered by runs it crosses at strike height.
        // Chart grid lines and table rules that merely pass through a short label are not strikes.
        _strikes.RemoveAll(s =>
        {
            double len = s.X1 - s.X0;
            double covered = 0;
            foreach (var r in _output.Runs)
            {
                if (r.Dir != 0 || s.Y < r.Y || s.Y > r.Y + r.FontSize * 0.75) continue;
                double ov = Math.Min(s.X1, r.EndX) - Math.Max(s.X0, r.X);
                if (ov > 0) covered += ov;
            }
            return covered < len * 0.8;
        });
        if (_strikes.Count == 0) return;

        var updated = new List<PdfTextRun>(_output.Runs.Count + 8);
        for (int i = 0; i < _output.Runs.Count; i++)
        {
            var r = _output.Runs[i];
            if (r.Struck || string.IsNullOrWhiteSpace(r.Text))
            {
                updated.Add(r);
                continue;
            }

            double loY = r.Y;
            double hiY = r.Y + r.FontSize * 0.75;

            if (r.CharXs is { } cxs && cxs.Length == r.Text.Length + 1)
            {
                bool[] mask = new bool[r.Text.Length];
                bool any = false;
                for (int ci = 0; ci < r.Text.Length; ci++)
                {
                    double c0 = cxs[ci];
                    double c1 = cxs[ci + 1];
                    double mid = (c0 + c1) * 0.5;
                    foreach (var s in _strikes)
                    {
                        if (s.Y >= loY && s.Y <= hiY && mid >= s.X0 - 0.1 && mid <= s.X1 + 0.1)
                        {
                            mask[ci] = true;
                            any = true;
                            break;
                        }
                    }
                }

                if (!any)
                {
                    updated.Add(r);
                    continue;
                }

                // Keep surrogate pairs inseparable
                for (int ci = 0; ci + 1 < r.Text.Length; ci++)
                {
                    if (char.IsHighSurrogate(r.Text[ci]))
                    {
                        bool combinedFlag = mask[ci] || mask[ci + 1];
                        mask[ci] = combinedFlag;
                        mask[ci + 1] = combinedFlag;
                        ci++;
                    }
                }

                int start = 0;
                while (start < r.Text.Length)
                {
                    bool st = mask[start];
                    int end = start + 1;
                    while (end < r.Text.Length && mask[end] == st) end++;
                    var subXs = cxs[start..(end + 1)];
                    updated.Add(r with
                    {
                        X = subXs[0],
                        EndX = subXs[^1],
                        Struck = st,
                        Text = r.Text[start..end],
                        CharXs = subXs,
                    });
                    start = end;
                }
                continue;
            }

            bool hit = false;
            foreach (var s in _strikes)
            {
                if (s.Y >= loY && s.Y <= hiY)
                {
                    double overlap = Math.Min(s.X1, r.EndX) - Math.Max(s.X0, r.X);
                    double minNeed = Math.Min((r.EndX - r.X) * 0.4, 2.0);
                    if (overlap > Math.Max(0.25, minNeed))
                    {
                        hit = true;
                        break;
                    }
                }
            }
            updated.Add(hit ? r with { Struck = true } : r);
        }

        _output.Runs.Clear();
        _output.Runs.AddRange(updated);
    }

    private void InvokeXObject(List<PdfObj> resChain, string name, int formDepth)
    {
        var xobj = LookupResourceEntry(resChain, "XObject", name);
        if (xobj is null) return;
        string? subtype = _doc.Resolve(xobj.DictGet("Subtype"))?.AsName();
        if (subtype == "Image")
        {
            _output.HasImages = true;
            return;
        }
        if (subtype == "Form" && xobj.StreamVal is { } stm)
        {
            var saved = _gs;
            if (_doc.Resolve(xobj.DictGet("Matrix")) is { Kind: PdfKind.Array } ma && ma.ArrayVal.Count >= 6)
            {
                var fm = new Matrix2D(
                    _doc.Resolve(ma.ArrayVal[0])?.AsDouble() ?? 1,
                    _doc.Resolve(ma.ArrayVal[1])?.AsDouble() ?? 0,
                    _doc.Resolve(ma.ArrayVal[2])?.AsDouble() ?? 0,
                    _doc.Resolve(ma.ArrayVal[3])?.AsDouble() ?? 1,
                    _doc.Resolve(ma.ArrayVal[4])?.AsDouble() ?? 0,
                    _doc.Resolve(ma.ArrayVal[5])?.AsDouble() ?? 0);
                _gs.Ctm = fm.Multiply(_gs.Ctm);
            }
            var formBytes = _doc.ReadStreamBytes(stm);
            ExecuteStream(formBytes, resChain, xobj.DictGet("Resources"), formDepth + 1);
            _gs = saved;
        }
    }

    private PdfFont LookupFont(List<PdfObj> resChain, string name)
    {
        var fontRef = LookupResourceEntryRef(resChain, "Font", name);
        return fontRef is null ? PdfFont.Default : PdfFont.Resolve(fontRef, _doc);
    }

    private PdfObj? LookupResourceEntry(List<PdfObj> resChain, string subDictName, string key) =>
        _doc.Resolve(LookupResourceEntryRef(resChain, subDictName, key));

    private PdfObj? LookupResourceEntryRef(List<PdfObj> resChain, string subDictName, string key)
    {
        for (int i = resChain.Count - 1; i >= 0; i--)
        {
            var sub = _doc.Resolve(resChain[i].DictGet(subDictName));
            if (sub is { Kind: PdfKind.Dict } && sub.DictGet(key) is { } found)
                return found;
        }
        return null;
    }

    private static double N(List<ContentTok> args, int idx) =>
        idx >= 0 && idx < args.Count ? args[idx].NumVal : 0.0;

    private static void SkipInlineImage(ref PdfLexer lexer, byte[] data)
    {
        // Skip inline dict entries up to ID keyword, then scan for whitespace + EI + delimiter/ws.
        while (lexer.Pos < data.Length)
        {
            string kw = lexer.ReadBareKeyword();
            if (kw == "ID") break;
            if (kw.Length == 0) lexer.Pos++;
        }
        if (lexer.Pos < data.Length) lexer.Pos++;
        while (lexer.Pos + 2 < data.Length)
        {
            if (PdfLexer.IsWs(data[lexer.Pos]) &&
                data[lexer.Pos + 1] == (byte)'E' &&
                data[lexer.Pos + 2] == (byte)'I' &&
                (lexer.Pos + 3 >= data.Length || PdfLexer.IsWs(data[lexer.Pos + 3]) || PdfLexer.IsDelimiter(data[lexer.Pos + 3])))
            {
                lexer.Pos += 3;
                return;
            }
            lexer.Pos++;
        }
        lexer.Pos = data.Length;
    }
}
