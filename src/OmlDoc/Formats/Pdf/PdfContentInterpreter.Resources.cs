namespace OmlDoc.Formats.Pdf;

internal sealed partial class PdfContentInterpreter
{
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
                (lexer.Pos + 3 >= data.Length || PdfLexer.IsWs(data[lexer.Pos + 3])
                    || PdfLexer.IsDelimiter(data[lexer.Pos + 3])))
            {
                lexer.Pos += 3;
                return;
            }
            lexer.Pos++;
        }
        lexer.Pos = data.Length;
    }
}
