using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Rtf;

/// RTF frontend: a position-explicit lexer feeding a state machine, with the
/// font/style/list tables parsed into typed definitions up front. Numbering
/// comes from the list tables - never guessed from label text. Page
/// headers/footers are excluded (fixed policy).
internal sealed partial class RtfParser
{
    public static Document Parse(byte[] bytes, ConvertOptions? options = null)
    {
        if (!bytes.AsSpan().StartsWith("{\\rtf"u8))
        {
            throw ConvertException.Malformed("not an RTF file");
        }
        // The code page must be known before the font table decodes.
        var scan = Lexer.CollectPrelude(bytes);
        var defaultEncoding = RtfTables.CodepageEncoding(scan.Codepage);
        var prelude = RtfTables.ParsePrelude(scan, defaultEncoding);
        var parser = new RtfParser(bytes, prelude, defaultEncoding, options ?? ConvertOptions.Default);
        parser.Run();
        return parser.Finish();
    }

    /// Every OMML element name, as its RTF control word without the m prefix.
    private static readonly HashSet<string> OmmlNames = new(StringComparer.Ordinal)
    {
        "acc", "accPr", "aln", "alnScr", "argPr", "argSz", "bar", "barPr", "baseJc", "begChr",
        "borderBox", "borderBoxPr", "box", "boxPr", "brk", "brkBin", "brkBinSub", "cGp", "cGpRule",
        "chr", "count", "cSp", "ctrlPr", "d", "defJc", "deg", "degHide", "den", "diff", "dispDef",
        "dPr", "e", "endChr", "eqArr", "eqArrPr", "f", "fName", "fPr", "func", "funcPr", "groupChr",
        "groupChrPr", "grow", "hideBot", "hideLeft", "hideRight", "hideTop", "interSp", "intLim",
        "intraSp", "jc", "lim", "limLoc", "limLow", "limLowPr", "limUpp", "limUppPr", "lit",
        "lMargin", "m", "mathFont", "mathPr", "maxDist", "mc", "mcJc", "mcPr", "mcs", "mPr", "mr",
        "nary", "naryLim", "naryPr", "noBreak", "nor", "num", "objDist", "oMath", "oMathPara",
        "oMathParaPr", "opEmu", "phant", "phantPr", "plcHide", "pos", "postSp", "preSp", "r",
        "rad", "radPr", "rMargin", "rPr", "rSp", "rSpRule", "scr", "sepChr", "show", "shp",
        "smallFrac", "sPre", "sPrePr", "sSub", "sSubPr", "sSubSup", "sSubSupPr", "sSup", "sSupPr",
        "strikeBLTR", "strikeH", "strikeTLBR", "strikeV", "sty", "sub", "subHide", "sup", "supHide",
        "t", "transp", "type", "vertJc", "wrapIndent", "wrapRight", "zeroAsc", "zeroDesc", "zeroWid",
    };

    /// Destinations whose content is excluded: headers/footers by fixed policy,
    /// metadata and binary destinations because they carry no document text.
    private static readonly HashSet<string> SuppressedDestinations = new(StringComparer.Ordinal)
    {
        "fonttbl", "colortbl", "stylesheet", "info", "object", "header", "footer", "headerl",
        "headerr", "headerf", "footerl", "footerr", "footerf", "ftnsep", "ftnsepc", "aftnsep",
        "aftnsepc", "xmlnstbl", "themedata", "colorschememapping", "datastore", "latentstyles",
        "listtable", "listoverridetable", "rsidtbl", "generator", "filetbl", "revtbl", "datafield",
        "bkmkend", "annotation", "atnid", "atnauthor", "template", "defchp", "defpap", "panose",
        "falt", "objdata", "blipuid", "nonshppict", "wgrffmtfilter", "pgdsctbl", "docvar", "sp",
        "sn", "sv", "shpinst", "background", "userprops", "operator", "author", "title", "subject",
        "keywords", "doccomm", "creatim", "revtim", "printim",
    };

    private readonly Lexer _lexer;
    private readonly List<CharState> _stack = [];
    private CharState _state = new();
    private readonly Prelude _prelude;
    private readonly TextDecoder _decoder;
    private readonly ConvertOptions _options;
    private bool _recovered;
    private int _hiddenRuns;
    private bool _inHiddenRun;

    private List<Inline> _inlines = [];
    private readonly List<Block> _blocks = [];
    private readonly List<ListEntry> _listRun = [];
    private readonly StyledRun _styled = new();
    private readonly Counters _counters = new();
    private readonly TableState _table = new();
    private readonly Destinations _dest = new();
    private readonly AssetSink _assets = new();

    private RtfParser(byte[] bytes, Prelude prelude, Encoding defaultEncoding, ConvertOptions options)
    {
        _lexer = new Lexer(bytes);
        _prelude = prelude;
        _decoder = new TextDecoder(defaultEncoding);
        _options = options;
    }

    private void Run()
    {
        var bytes = _lexer.Bytes;
        while (_lexer.NextFast(out var tok))
        {
            switch (tok.Kind)
            {
                case RtfTokKind.Open:
                    FlushPending();
                    _stack.Add(_state);
                    if (_state.Capture == Capture.Math && _dest.Math is { } opened)
                    {
                        opened.OpenGroup(_stack.Count);
                    }
                    break;
                case RtfTokKind.Close:
                {
                    FlushPending();
                    if (_stack.Count > 0)
                    {
                        _state = _stack[^1];
                        _stack.RemoveAt(_stack.Count - 1);
                    }
                    else
                    {
                        _recovered = true;
                    }
                    int depth = _stack.Count;
                    _dest.CloseFields(depth, _inlines);
                    _dest.CloseNotes(depth, _inlines);
                    _dest.CloseBookmark(_state.Capture == Capture.Bookmark, _inlines);
                    _dest.CloseHeaderFooter(depth);
                    // The pict destination finishes when the stack unwinds
                    // past its own group (inner property groups close first).
                    if (_dest.Pict is { } pict && _stack.Count < pict.Depth) FinishPict();
                    if (_dest.Math is { } math)
                    {
                        if (_stack.Count < math.Depth) FinishMath();
                        else math.CloseGroups(_stack.Count);
                    }
                    break;
                }
                case RtfTokKind.Word:
                    ControlWord(tok.WordName, tok.HasParam ? tok.Param : null);
                    break;
                case RtfTokKind.Symbol:
                    ControlSymbol(tok.ByteVal);
                    break;
                case RtfTokKind.Hex:
                    TextByte(tok.ByteVal);
                    break;
                case RtfTokKind.RawByte:
                    if (_state.Capture == Capture.Pict)
                    {
                        if (_dest.Pict is { } pict2 && _stack.Count == pict2.Depth) pict2.Hex.Add(tok.ByteVal);
                    }
                    else if (AcceptsText())
                    {
                        _decoder.Byte(tok.ByteVal);
                        if (!_decoder.HasSkip) _lexer.CopyRawRun(_decoder.Pending);
                    }
                    break;
                case RtfTokKind.Bin:
                    if (_state.Capture == Capture.Pict
                        && _dest.Pict is { } target
                        && _stack.Count == target.Depth)
                    {
                        target.Binary = bytes.AsSpan(tok.BinStart, tok.BinLen).ToArray();
                    }
                    else
                    {
                        Log.Debug($"skipping {tok.BinLen} bytes of embedded binary data");
                    }
                    break;
            }
        }
        if (_stack.Count > 0) _recovered = true;
        if (_recovered) Log.Warn("recovered unbalanced rtf groups");
        FlushPending();
        FinishMath();
        EndParagraph();
    }

    private void TextByte(byte b)
    {
        if (_state.Capture == Capture.Pict)
        {
            if (_dest.Pict is { } pict && _stack.Count == pict.Depth) pict.Hex.Add(b);
        }
        else if (AcceptsText())
        {
            _decoder.Byte(b);
        }
    }

    private bool AcceptsText() => _state.Capture != Capture.None || !_state.Suppress;

    private void ControlSymbol(byte b)
    {
        switch (b)
        {
            case (byte)'~': PushChar('\u00a0'); break;
            case (byte)'-': break;
            case (byte)'_': PushChar('-'); break;
            case (byte)'*':
                _state.Suppress = true;
                if (_state.Capture is Capture.HeaderFooter or Capture.InfoTitle or Capture.InfoAuthor
                    or Capture.InfoSubject)
                    _state.Capture = Capture.None;
                break;
            case (byte)'\\':
            case (byte)'{':
            case (byte)'}': PushChar((char)b); break;
        }
    }
}
