using System.Text;

namespace OmlDoc.Formats.Pdf;

internal sealed partial class PdfContentInterpreter
{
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
        var (text, widthEm, charEndsEm, incomplete) = _gs.Font.DecodeAndMeasureWithCharEnds(bytes, charEm, wordEm);
        var combined = _tm.Multiply(_gs.Ctm);
        double effFontSize = Math.Abs(_gs.FontSize) * Math.Sqrt(combined.A * combined.A + combined.B * combined.B);
        if (effFontSize <= 0.1) effFontSize = Math.Abs(_gs.FontSize);

        var (x0, y0) = combined.Transform(0, _gs.Rise);
        double dxScale = _gs.FontSize * _gs.HorizScale;
        double dxText = widthEm * dxScale;
        var (x1, y1) = combined.Transform(dxText, _gs.Rise);

        if (incomplete) RecordGap(x0, y0, x1, y1, effFontSize, DirOf(combined));
        _tm = new Matrix2D(1, 0, 0, 1, dxText, 0).Multiply(_tm);

        if (text.Length > 0)
        {
            byte dir = DirOf(combined);
            if (dir != 0)
            {
                _output.Runs.Add(new PdfTextRun(
                    x0, y0, Math.Max(x0, x1), effFontSize,
                    _gs.Font.Bold, _gs.Font.Italic, _struckTag, text, _gs.Font.SpaceWidthEm, null, dir, y1,
                    OrigBox(x0, y0, x1, y1, effFontSize, dir)));
                return;
            }
            double[]? charXs = null;
            if (charEndsEm is { Count: > 0 } && charEndsEm.Count == text.Length)
            {
                charXs = new double[text.Length + 1];
                charXs[0] = x0;
                for (int ci = 0; ci < charEndsEm.Count; ci++)
                {
                    var (cx, _) = combined.Transform(charEndsEm[ci] * dxScale, _gs.Rise);
                    charXs[ci + 1] = cx;
                }
            }

            _output.Runs.Add(new PdfTextRun(
                x0, y0, Math.Max(x0, x1), effFontSize,
                _gs.Font.Bold, _gs.Font.Italic, _struckTag, text, _gs.Font.SpaceWidthEm, charXs, 0, 0,
                OrigBox(x0, y0, x1, y1, effFontSize, 0)));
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

        // Instance fields (the interpreter is per-page, pages extract in parallel): reused across TJ
        // operators instead of a fresh StringBuilder + List per operator.
        var runSb = _runSb;
        var charBoundaries = _charBounds;
        runSb.Clear();
        charBoundaries.Clear();
        double? runX0 = null;
        double runY0 = 0;
        double runLastX = 0;
        double runLastY = 0;
        byte dir = DirOf(combined);

        void Flush()
        {
            if (runSb.Length > 0 && runX0 is { } rx0)
            {
                double[]? charXs = dir == 0 && charBoundaries.Count == runSb.Length + 1
                    ? charBoundaries.ToArray()
                    : null;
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
                var (text, widthEm, charEndsEm, incomplete) = _gs.Font.DecodeAndMeasureWithCharEnds(item.BytesVal, charEm, wordEm);
                var c = _tm.Multiply(_gs.Ctm);
                var (x0, y0) = c.Transform(0, _gs.Rise);
                double dxScale = _gs.FontSize * _gs.HorizScale;
                double dxText = widthEm * dxScale;
                var (x1, y1) = c.Transform(dxText, _gs.Rise);
                if (incomplete) RecordGap(x0, y0, x1, y1, effFontSize, dir);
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

                    if (charEndsEm is { Count: > 0 } && charEndsEm.Count == text.Length)
                    {
                        for (int ci = 0; ci < charEndsEm.Count; ci++)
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
}
