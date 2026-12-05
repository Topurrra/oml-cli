using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using OmlDoc.Model;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Rtf;

/// RTF frontend: a position-explicit lexer feeding a state machine, with the
/// font/style/list tables parsed into typed definitions up front. Numbering
/// comes from the list tables - never guessed from label text. Page
/// headers/footers are excluded (fixed policy).
internal sealed class RtfParser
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

    private enum Capture
    {
        None,
        ListText,
        FieldInstr,
        Bookmark,
        Pict,
        Math,
        HeaderFooter,
        InfoTitle,
        InfoAuthor,
        InfoSubject,
    }

    private struct CharState
    {
        public Style TextStyle;
        public int? Font;
        public uint UcSkip;
        public bool InTable;
        public int Itap;
        public int Ilvl;
        public int? Ls;
        public MarkerKind? LegacyList;
        public byte? Outline;
        public BlockStyle? Block;
        public Style StyleBase;
        public bool Suppress;
        /// `\v`: hidden text.
        public bool Hidden;
        public bool InInfo;
        public Capture Capture;
        public NoteKind? Note;

        public CharState()
        {
            TextStyle = Style.Plain;
            UcSkip = 1;
            Itap = 1;
            StyleBase = Style.Plain;
        }
    }

    private sealed class FieldFrame
    {
        public int Depth;
        public string Instr = "";
        public int Start;
    }

    private sealed class NoteFrame
    {
        public int Depth;
        public int Start;
        public NoteKind Kind;
    }

    /// Per-instance numbering counters with restart-on-shallower semantics.
    private sealed class Counters
    {
        private sealed class Instance
        {
            public readonly ulong[] Values = new ulong[RtfTables.ListLevels];
            public readonly bool[] Started = new bool[RtfTables.ListLevels];
        }

        private readonly Dictionary<int, Instance> _state = [];

        private Instance At(int ls)
        {
            if (!_state.TryGetValue(ls, out var inst))
            {
                inst = new Instance();
                _state[ls] = inst;
            }
            return inst;
        }

        public ulong Next(int ls, int level, ulong start)
        {
            level = Math.Min(level, RtfTables.ListLevels - 1);
            var inst = At(ls);
            ulong value = inst.Started[level]
                ? (inst.Values[level] == ulong.MaxValue ? ulong.MaxValue : inst.Values[level] + 1)
                : start;
            inst.Values[level] = value;
            inst.Started[level] = true;
            ClearDeeper(inst, level);
            return value;
        }

        /// Advance a table-defined list level and render its composite label
        /// against the live counter values.
        public (ulong Number, string? Label) NextLabeled(int ls, int level, ListLevelDef[] levels)
        {
            level = Math.Min(level, RtfTables.ListLevels - 1);
            var def = levels[level];
            ulong value = Next(ls, level, def.Start);
            var inst = At(ls);
            string? label = null;
            if (def.Marker is { } marker)
            {
                label = Numbering.CompositeLabel(
                    def.Pattern,
                    marker,
                    value,
                    l => levels[Math.Min(l, RtfTables.ListLevels - 1)].Marker ?? MarkerKind.Decimal,
                    l =>
                    {
                        int i = Math.Min(l, RtfTables.ListLevels - 1);
                        return inst.Started[i] ? inst.Values[i] : levels[i].Start;
                    });
            }
            return (value, label);
        }

        /// Pin a counter to a number taken from the source (legacy \pn labels).
        public void Seed(int ls, int level, ulong value)
        {
            level = Math.Min(level, RtfTables.ListLevels - 1);
            var inst = At(ls);
            inst.Values[level] = value;
            inst.Started[level] = true;
            ClearDeeper(inst, level);
        }

        private static void ClearDeeper(Instance inst, int level)
        {
            for (int i = level + 1; i < inst.Started.Length; i++) inst.Started[i] = false;
        }
    }

    /// Byte-level text decoding: pending code-page bytes, \uN fallback skips,
    /// and surrogate pairing.
    private sealed class TextDecoder(Encoding defaultEncoding)
    {
        private readonly List<byte> _pending = [];
        private uint _skip;
        private ushort? _surrogate;

        public List<byte> Pending => _pending;
        public bool HasSkip => _skip > 0;

        public void Byte(byte b)
        {
            if (_skip > 0) _skip--;
            else _pending.Add(b);
        }

        public bool SkipChar()
        {
            if (_skip == 0) return false;
            _skip--;
            return true;
        }

        public string? TakePending(Encoding? encoding)
        {
            if (_pending.Count == 0) return null;
            string decoded = (encoding ?? defaultEncoding).GetString(CollectionsMarshal.AsSpan(_pending));
            _pending.Clear();
            return decoded;
        }

        /// \uN: the completed scalar (surrogate pairs are held and combined),
        /// arming the uc_skip-length fallback skip.
        public string? Unicode(int? param, uint ucSkip)
        {
            // A new \u ends the previous one's fallback range.
            _skip = 0;
            if (param is not { } n) return null;
            uint code = n < 0 ? unchecked((uint)(n + 65536)) : (uint)n;
            ushort unit = unchecked((ushort)code);
            ushort? held = _surrogate;
            _surrogate = null;
            string? output;
            if (held is null && unit is >= 0xD800 and <= 0xDBFF)
            {
                _surrogate = unit;
                output = null;
            }
            else if (held is { } high && unit is >= 0xDC00 and <= 0xDFFF)
            {
                uint combined = 0x10000 + (((uint)high - 0xD800) << 10) + ((uint)unit - 0xDC00);
                output = Scalar(combined);
            }
            else
            {
                output = Scalar(code);
            }
            _skip = ucSkip;
            return output;
        }

        private static string? Scalar(uint code) =>
            code <= 0x10FFFF && code is < 0xD800 or > 0xDFFF
                ? char.ConvertFromUtf32((int)code)
                : null;
    }

    /// An accumulating \pict destination: the payload arrives as ASCII hex
    /// characters (or one \binN run), typed by a format control word.
    private sealed class PictState
    {
        /// Group depth of the \pict destination itself: payload bytes live at
        /// this depth only (subgroups like \*\picprop carry properties).
        public int Depth;
        public readonly List<byte> Hex = [];
        public byte[]? Binary;
        public (string Media, string Extension)? Format;

        public byte[] Payload()
        {
            if (Binary is { } binary) return binary;
            var output = new List<byte>(Hex.Count / 2);
            int high = -1;
            foreach (byte b in Hex)
            {
                int digit = Lexer.HexDigit(b);
                if (digit < 0) continue;
                if (high >= 0)
                {
                    output.Add((byte)((high << 4) | digit));
                    high = -1;
                }
                else
                {
                    high = digit;
                }
            }
            return [.. output];
        }
    }

    /// An accumulating \mmath zone. Its groups mirror OMML elements, each
    /// named by its first control word (\mf is m:f), so they are built into
    /// the same element tree the OOXML readers hand the converter.
    private sealed class MathState
    {
        public int Depth { get; }
        private readonly List<(int Depth, XmlElement Elem)> _open;

        public MathState(int depth)
        {
            Depth = depth;
            _open = [(depth, MathElem("zone"))];
        }

        public void OpenGroup(int depth) => _open.Add((depth, MathElem("")));

        /// Attach the groups opened deeper than depth to their parents. A
        /// group that named no element is transparent.
        public void CloseGroups(int depth)
        {
            while (_open.Count > 1 && _open[^1].Depth > depth)
            {
                var elem = _open[^1].Elem;
                _open.RemoveAt(_open.Count - 1);
                var parent = _open[^1].Elem;
                if (elem.Local.Length == 0) parent.Children.AddRange(elem.Children);
                else parent.Children.Add(elem);
            }
        }

        /// A math control word inside a group: the first names the group, a
        /// later one is a property of it, its parameter the value.
        public void Word(string name, int? param)
        {
            var elem = _open[^1].Elem;
            if (elem.Local.Length == 0)
            {
                elem.Local = name;
                return;
            }
            var prop = MathElem(name);
            if (param is { } n) prop.Children.Add(new XmlText(n.ToString(CultureInfo.InvariantCulture)));
            elem.Children.Add(prop);
        }

        public void PushText(string text) => _open[^1].Elem.Children.Add(new XmlText(text));

        /// The zone's equations, and whether they are a math paragraph
        /// (\moMathPara), which displays on its own line.
        public (List<string> Lines, bool Display) Finish()
        {
            CloseGroups(0);
            var zone = _open[0].Elem;
            return zone.Find(Ns.M, "oMathPara") is { } para
                ? (Omml.OmathParaToTex(para), true)
                : (Omml.OmathParaToTex(zone), false);
        }

        private static XmlElement MathElem(string local) => new() { Ns = Ns.M, Local = local };
    }

    /// Field, note, bookmark, and list-label destination state: frames open at
    /// a group depth and close when the group stack unwinds past it.
    private sealed class Destinations
    {
        public readonly List<FieldFrame> Fields = [];
        public readonly List<NoteFrame> NoteFrames = [];
        public readonly List<Note> Notes = [];
        public string Bookmark = "";
        public string? ListText;
        public PictState? Pict;
        public MathState? Math;
        public bool MathDisplay;
        public int HeaderFooterDepth = -1;
        public StringBuilder? HeaderFooterSb;
        public readonly List<IReadOnlyList<Block>> HeaderFooterSections = [];
        public readonly StringBuilder TitleSb = new();
        public readonly StringBuilder AuthorSb = new();
        public readonly StringBuilder SubjectSb = new();

        public void CloseHeaderFooter(int depth)
        {
            if (HeaderFooterDepth < 0 || depth >= HeaderFooterDepth) return;
            if (HeaderFooterSb is { } sb)
            {
                string raw = sb.ToString();
                var blocks = new List<Block>();
                foreach (string line in raw.Split('\n'))
                {
                    string cleaned = Text.CleanText(line).Trim();
                    if (cleaned.Length > 0) blocks.Add(new Block.Paragraph([Inline.Plain(cleaned)]));
                }
                if (blocks.Count > 0) HeaderFooterSections.Add(blocks);
            }
            HeaderFooterDepth = -1;
            HeaderFooterSb = null;
        }

        public void CloseFields(int depth, List<Inline> inlines)
        {
            while (Fields.Count > 0 && Fields[^1].Depth > depth)
            {
                var frame = Fields[^1];
                Fields.RemoveAt(Fields.Count - 1);
                int start = System.Math.Min(frame.Start, inlines.Count);
                var content = inlines.GetRange(start, inlines.Count - start);
                inlines.RemoveRange(start, inlines.Count - start);
                inlines.AddRange(Shared.Fields.FieldResult(frame.Instr, content));
            }
        }

        public void CloseNotes(int depth, List<Inline> inlines)
        {
            while (NoteFrames.Count > 0 && NoteFrames[^1].Depth > depth)
            {
                var frame = NoteFrames[^1];
                NoteFrames.RemoveAt(NoteFrames.Count - 1);
                int start = System.Math.Min(frame.Start, inlines.Count);
                var content = inlines.GetRange(start, inlines.Count - start);
                inlines.RemoveRange(start, inlines.Count - start);
                if (!Inline.AreEmpty(content))
                {
                    string id = "rtf" + Notes.Count.ToString(CultureInfo.InvariantCulture);
                    Notes.Add(new Note
                    {
                        Id = id,
                        Kind = frame.Kind,
                        Blocks = [new Block.Paragraph(content)],
                    });
                    inlines.Add(new Inline.NoteRef(id));
                }
            }
        }

        public void CloseBookmark(bool stillCapturing, List<Inline> inlines)
        {
            if (stillCapturing || Bookmark.Length == 0) return;
            string name = Bookmark.Trim();
            Bookmark = "";
            if (name.Length > 0) inlines.Add(new Inline.Anchor(name));
        }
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
                if (_state.Capture is Capture.HeaderFooter or Capture.InfoTitle or Capture.InfoAuthor or Capture.InfoSubject)
                    _state.Capture = Capture.None;
                break;
            case (byte)'\\':
            case (byte)'{':
            case (byte)'}': PushChar((char)b); break;
        }
    }

    /// Dispatch a control word to its subsystem handler; unhandled words that
    /// name a suppressed destination silence their group.
    private void ControlWord(string word, int? param)
    {
        if (word == "info")
        {
            FlushPending();
            _state.InInfo = true;
            _state.Suppress = true;
            _state.Capture = Capture.None;
            return;
        }
        if (_state.InInfo && word is "title" or "author" or "subject")
        {
            FlushPending();
            _state.Capture = word switch
            {
                "title" => Capture.InfoTitle,
                "author" => Capture.InfoAuthor,
                _ => Capture.InfoSubject,
            };
            _state.Suppress = true;
            return;
        }
        if (_options.IncludeHeadersAndFooters &&
            !_state.Suppress &&
            _state.Capture == Capture.None &&
            word is "header" or "headerl" or "headerr" or "headerf" or "footer" or "footerl" or "footerr" or "footerf")
        {
            FlushPending();
            _state.Capture = Capture.HeaderFooter;
            _state.Suppress = true;
            _dest.HeaderFooterDepth = _stack.Count;
            _dest.HeaderFooterSb = new StringBuilder();
            return;
        }
        if (MathControl(word, param)) return;
        if (TextControl(word, param)) return;
        if (TableControl(word, param)) return;
        if (ListControl(word, param)) return;
        if (ObjectControl(word)) return;
        if (SuppressedDestinations.Contains(word))
        {
            FlushPending();
            _state.Suppress = true;
            _state.Capture = Capture.None;
        }
    }

    /// Character- and paragraph-level controls: text encoding, styling,
    /// paragraph and line breaks, and special characters.
    private bool TextControl(string word, int? param)
    {
        bool on = param != 0;
        switch (word)
        {
            case "u":
                if (AcceptsText())
                {
                    FlushPending();
                    if (_decoder.Unicode(param, _state.UcSkip) is { } scalar) PushText(scalar);
                }
                break;
            case "uc":
                _state.UcSkip = (uint)Math.Max(param ?? 1, 0);
                break;
            case "f":
                FlushPending();
                _state.Font = param;
                break;
            case "b":
                FlushPending();
                _state.TextStyle = _state.TextStyle with { Bold = on };
                break;
            case "i":
                FlushPending();
                _state.TextStyle = _state.TextStyle with { Italic = on };
                break;
            case "strike" or "striked":
                FlushPending();
                _state.TextStyle = _state.TextStyle with { Strike = on };
                break;
            case "v":
                FlushPending();
                _state.Hidden = on;
                break;
            case "plain":
                FlushPending();
                _state.TextStyle = Style.Plain;
                _state.Hidden = false;
                break;
            case "s":
            {
                // Paragraph style: outline level for headings plus its
                // formatting delta as the new base.
                if (param is { } id && _prelude.Styles.TryGetValue(id, out var def))
                {
                    FlushPending();
                    _state.Outline = def.Outline;
                    _state.Block = def.Block;
                    _state.TextStyle = def.Delta.Apply(_state.TextStyle);
                    _state.StyleBase = _state.TextStyle;
                }
                break;
            }
            case "par" or "sect":
                FlushPending();
                if (_state.Capture == Capture.HeaderFooter) _dest.HeaderFooterSb?.Append('\n');
                else if (_state.Note is not null) _inlines.Add(new Inline.LineBreak());
                else if (!_state.Suppress) EndParagraph();
                break;
            case "pard":
                FlushPending();
                _state.InTable = false;
                _state.Itap = 1;
                _state.Ilvl = 0;
                _state.Ls = null;
                _state.LegacyList = null;
                _state.Outline = null;
                _state.Block = null;
                _state.StyleBase = Style.Plain;
                break;
            // \page and \column break the flow without ending the paragraph;
            // the page they start is unrepresentable, the word boundary is not.
            case "line" or "lbr" or "page" or "column":
                FlushPending();
                if (!_state.Suppress) _inlines.Add(new Inline.LineBreak());
                break;
            case "tab": PushChar(' '); break;
            case "emdash": PushChar('\u2014'); break;
            case "endash": PushChar('\u2013'); break;
            case "lquote": PushChar('\u2018'); break;
            case "rquote": PushChar('\u2019'); break;
            case "ldblquote": PushChar('\u201c'); break;
            case "rdblquote": PushChar('\u201d'); break;
            case "bullet": PushChar('\u2022'); break;
            case "enspace" or "emspace" or "qmspace": PushChar(' '); break;
            default: return false;
        }
        return true;
    }

    /// Table controls, delegated to the per-depth TableState.
    private bool TableControl(string word, int? param)
    {
        switch (word)
        {
            case "intbl":
                _state.InTable = true;
                break;
            case "itap":
                _state.Itap = Math.Clamp(param ?? 1, 0, 8);
                if (_state.Itap > 1) _state.InTable = true;
                break;
            case "trowd":
                if (TableActive()) _table.BeginRow(Math.Max(_state.Itap, 1));
                break;
            case "trhdr":
                if (TableActive()) _table.MarkHeaderRow(Math.Max(_state.Itap, 1));
                break;
            case "clmgf": PendingCellProp(p => p.MergeFirst = true); break;
            case "clmrg": PendingCellProp(p => p.MergeCont = true); break;
            case "clvmgf": PendingCellProp(p => p.VmergeFirst = true); break;
            case "clvmrg": PendingCellProp(p => p.VmergeCont = true); break;
            case "cellx":
                if (TableActive()) _table.DeclareCell(Math.Max(_state.Itap, 1), param ?? 0);
                break;
            case "cell":
                FlushPending();
                if (TableActive()) EndCell(1);
                break;
            case "nestcell":
                FlushPending();
                if (TableActive()) EndCell(Math.Max(_state.Itap, 2));
                break;
            case "row":
                FlushPending();
                if (TableActive()) EndRow(1);
                break;
            case "nestrow":
                FlushPending();
                if (TableActive()) EndRow(Math.Max(_state.Itap, 2));
                break;
            // Nested row properties arrive in a {\*\nesttableprops ...}
            // destination; its \trowd/\cellx/\nestrow must still act.
            case "nesttableprops":
                _state.Suppress = false;
                break;
            default: return false;
        }
        return true;
    }

    /// List and outline controls.
    private bool ListControl(string word, int? param)
    {
        switch (word)
        {
            case "outlinelevel":
                if (param is { } n && n is >= 0 and < 9) _state.Outline = (byte)(n + 1);
                break;
            case "ilvl":
                _state.Ilvl = Math.Clamp(param ?? 0, 0, 8);
                break;
            case "ls":
                _state.Ls = param;
                break;
            case "listtext" or "pntext":
                FlushPending();
                _state.Capture = Capture.ListText;
                _dest.ListText ??= "";
                break;
            case "pnlvlblt":
                _state.LegacyList = MarkerKind.Bullet;
                break;
            case "pnlvlbody" or "pndec":
                _state.LegacyList = MarkerKind.Decimal;
                break;
            default: return false;
        }
        return true;
    }

    /// Field, footnote, and bookmark controls.
    private bool ObjectControl(string word)
    {
        switch (word)
        {
            case "field":
                FlushPending();
                if (!_state.Suppress)
                {
                    _dest.Fields.Add(new FieldFrame
                    {
                        Depth = _stack.Count,
                        Instr = "",
                        Start = _inlines.Count,
                    });
                }
                break;
            case "fldinst":
                FlushPending();
                if (_dest.Fields.Count > 0) _state.Capture = Capture.FieldInstr;
                _state.Suppress = true;
                break;
            case "fldrslt":
                FlushPending();
                _state.Capture = Capture.None;
                break;
            case "footnote":
                FlushPending();
                _state.Note = NoteKind.Footnote;
                _state.Suppress = false;
                _state.Capture = Capture.None;
                _dest.NoteFrames.Add(new NoteFrame
                {
                    Depth = _stack.Count,
                    Start = _inlines.Count,
                    Kind = NoteKind.Footnote,
                });
                break;
            case "ftnalt":
                // Marks the enclosing \footnote as an endnote.
                if (_dest.NoteFrames.Count > 0) _dest.NoteFrames[^1].Kind = NoteKind.Endnote;
                break;
            case "chftn":
                break;
            case "bkmkstart":
                FlushPending();
                _state.Capture = Capture.Bookmark;
                _state.Suppress = false;
                break;
            // {\*\shppict {\pict ...}} wraps the preferred picture; the
            // \nonshppict fallback duplicate stays suppressed.
            case "shppict":
                _state.Suppress = false;
                break;
            // \shpinst itself is suppressed (shape properties), but its
            // \shptxt destination holds the shape's real text.
            case "shptxt":
                _state.Suppress = false;
                break;
            // Likewise \object is suppressed, but \result is the object's
            // displayable rendering.
            case "result":
                _state.Suppress = false;
                break;
            case "pict":
                // A pict inside a suppressed destination (the nonshppict
                // fallback, excluded headers) is not extracted.
                if (!_state.Suppress)
                {
                    FlushPending();
                    _state.Capture = Capture.Pict;
                    _dest.Pict = new PictState { Depth = _stack.Count };
                }
                break;
            case "pngblip": SetPictFormat(("image/png", "png")); break;
            case "jpegblip": SetPictFormat(("image/jpeg", "jpg")); break;
            case "emfblip": SetPictFormat(("image/emf", "emf")); break;
            case "wmetafile": SetPictFormat(("image/wmf", "wmf")); break;
            case "macpict" or "dibitmap" or "wbitmap": SetPictFormat(null); break;
            default: return false;
        }
        return true;
    }

    /// Math zone controls: \mmath opens a zone, and inside one every math
    /// control word names the group it starts or sets a property on it.
    private bool MathControl(string word, int? param)
    {
        if (_dest.Math is null)
        {
            if (word != "mmath") return false;
            if (!_state.Suppress)
            {
                FlushPending();
                _state.Capture = Capture.Math;
                _dest.Math = new MathState(_stack.Count);
            }
            return true;
        }
        if (_state.Capture != Capture.Math) return false;
        if (word == "mmathPict")
        {
            FlushPending();
            _state.Capture = Capture.None;
            _state.Suppress = true;
            return true;
        }
        if (word.Length > 1 && word[0] == 'm' && OmmlNames.Contains(word[1..]))
        {
            FlushPending();
            _dest.Math?.Word(word[1..], param);
            return true;
        }
        return false;
    }

    private void FinishMath()
    {
        if (_dest.Math is not { } math) return;
        _dest.Math = null;
        var (lines, display) = math.Finish();
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0) _inlines.Add(new Inline.LineBreak());
            _inlines.Add(new Inline.Math(lines[i]));
        }
        if (display) _dest.MathDisplay = true;
    }

    private void SetPictFormat((string Media, string Extension)? format)
    {
        if (_state.Capture == Capture.Pict && _dest.Pict is { } pict) pict.Format = format;
    }

    /// Finalize a closed \pict destination: retain the payload as an asset and
    /// emit its inline reference. Unsupported formats degrade with a log.
    private void FinishPict()
    {
        if (_dest.Pict is not { } pict) return;
        _dest.Pict = null;
        if (pict.Format is not { } format)
        {
            Log.Debug("skipping picture in an unsupported format");
            return;
        }
        var bytes = pict.Payload();
        if (bytes.Length == 0) return;
        string part = $"pict/{_assets.Assets.Count}.{format.Extension}";
        var id = _assets.Add(format.Media, part, bytes);
        _inlines.Add(new Inline.Image("", new ImageSource.Asset(id)));
    }

    /// Table controls act outside suppressed groups and note bodies.
    private bool TableActive() => !_state.Suppress && _state.Note is null;

    private void PendingCellProp(Action<CellProp> apply)
    {
        if (TableActive()) apply(_table.PendingProp(Math.Max(_state.Itap, 1)));
    }

    private void PushChar(char c)
    {
        if (!AcceptsText()) return;
        if (_decoder.SkipChar()) return;
        FlushPending();
        PushText(c.ToString());
    }

    private void FlushPending()
    {
        Encoding? encoding = _state.Font is { } f && _prelude.Fonts.TryGetValue(f, out var enc)
            ? enc
            : null;
        if (_decoder.TakePending(encoding) is { } text) PushText(text);
    }

    private void PushText(string text)
    {
        text = Text.CleanText(text);
        if (text.Length == 0) return;
        switch (_state.Capture)
        {
            case Capture.ListText:
                if (_dest.ListText is not null) _dest.ListText += text;
                break;
            case Capture.FieldInstr:
                if (_dest.Fields.Count > 0) _dest.Fields[^1].Instr += text;
                break;
            case Capture.Bookmark:
                _dest.Bookmark += text;
                break;
            // Picture payload bytes are collected raw in the token loop.
            case Capture.Pict:
                break;
            case Capture.Math:
                _dest.Math?.PushText(text);
                break;
            case Capture.HeaderFooter:
                _dest.HeaderFooterSb?.Append(text);
                break;
            case Capture.InfoTitle:
                _dest.TitleSb.Append(text);
                break;
            case Capture.InfoAuthor:
                _dest.AuthorSb.Append(text);
                break;
            case Capture.InfoSubject:
                _dest.SubjectSb.Append(text);
                break;
            case Capture.None:
                if (_state.Hidden && !_options.IncludeHidden && _options.EmitHiddenNotice)
                {
                    // Hidden text is left out like hidden sheets and slides; one count per hidden run.
                    if (!_state.Suppress && !_inHiddenRun) _hiddenRuns++;
                    _inHiddenRun = true;
                    break;
                }
                _inHiddenRun = false;
                if (!_state.Suppress) _inlines.Add(new Inline.Text(text, _state.TextStyle));
                break;
        }
    }

    /// Flush the finished top-level table, if any, into the block stream.
    private void FlushTopTable()
    {
        if (_table.TakeTable(1) is { } block)
        {
            FlushRuns();
            _blocks.Add(block);
        }
    }

    private void EndParagraph()
    {
        var inlines = _inlines;
        _inlines = [];
        string? listtext = _dest.ListText;
        _dest.ListText = null;
        bool mathDisplay = _dest.MathDisplay;
        _dest.MathDisplay = false;

        if (_state.InTable)
        {
            _table.PushCellParagraph(Math.Max(_state.Itap, 1), _state.Block, inlines);
            return;
        }
        FlushTopTable();

        // A styled container absorbs its blank paragraphs: they are the blank
        // lines of a code block.
        if (_state.Block is { } style)
        {
            ListAssembler.FlushList(_blocks, _listRun);
            _styled.Push(style, inlines, _blocks);
            return;
        }
        if (Inline.AreEmpty(inlines))
        {
            FlushRuns();
            return;
        }
        // Numbering identity comes from the list tables; the captured label
        // text only seeds legacy Word-95 numbering. Numbered headings advance
        // the sequence and keep their number visible.
        var entry = ResolveListEntry(listtext);
        if (_state.Outline is { } level)
        {
            FlushRuns();
            Delta.RebaseEmphasis(inlines, _state.StyleBase);
            if (entry is { } heading && heading.Key.Marker.Ordered())
            {
                string text = (heading.Label ?? heading.Key.Marker.Label(heading.Number)) + " ";
                inlines.Insert(0, new Inline.Text(text, Style.Plain));
            }
            _blocks.Add(new Block.Heading(level, null, inlines));
            return;
        }
        if (entry is { } item)
        {
            _listRun.Add(new ListEntry
            {
                Level = item.Level,
                Key = item.Key,
                Number = item.Number,
                Label = item.Label,
                Blocks = [new Block.Paragraph(inlines)],
            });
            return;
        }
        FlushRuns();
        if (mathDisplay && MathUtil.MathLines(inlines) is { } lines)
        {
            foreach (string line in lines) _blocks.Add(new Block.Math(line));
        }
        else
        {
            _blocks.Add(new Block.Paragraph(inlines));
        }
    }

    /// A captured \listtext as a literal marker label: trimmed, non-empty.
    private static string? TrimmedLabel(string? listtext)
    {
        if (listtext is null) return null;
        string trimmed = listtext.Trim();
        return trimmed.Length > 0 ? trimmed : null;
    }

    private (ListKey Key, int Level, ulong Number, string? Label)? ResolveListEntry(string? listtext)
    {
        if (_state.Ls is { } ls)
        {
            int level = _state.Ilvl;
            if (_prelude.Lists.TryGetValue(ls, out var list))
            {
                var def = list.Levels[Math.Min(level, RtfTables.ListLevels - 1)];
                if (def.Marker is not { } marker) return null;
                ulong number = 0;
                string? label = null;
                if (marker.Ordered()) (number, label) = _counters.NextLabeled(ls, level, list.Levels);
                return (new ListKey(unchecked((ulong)(long)ls), marker), level, number, label);
            }
            // No table definition behind the \ls: the captured \listtext is
            // the only surviving evidence of the real marker.
            return (new ListKey(unchecked((ulong)(long)ls), MarkerKind.Bullet), level, 0,
                TrimmedLabel(listtext));
        }
        if (_state.LegacyList is { } legacy)
        {
            ulong number = 0;
            if (legacy.Ordered())
            {
                // Legacy \pn numbering: the label text carries the number,
                // clamped so a crafted label cannot overflow the counter.
                ulong? parsed = null;
                if (listtext is { } t)
                {
                    int end = 0;
                    while (end < t.Length && t[end] is >= '0' and <= '9') end++;
                    if (end > 0
                        && ulong.TryParse(t[..end], NumberStyles.None, CultureInfo.InvariantCulture, out ulong n))
                    {
                        parsed = Math.Min(n, (ulong)uint.MaxValue);
                    }
                }
                if (parsed is { } seeded)
                {
                    _counters.Seed(int.MaxValue, _state.Ilvl, seeded);
                    number = seeded;
                }
                else
                {
                    number = _counters.Next(int.MaxValue, _state.Ilvl, 1);
                }
            }
            return (new ListKey(ulong.MaxValue, legacy), _state.Ilvl, number, null);
        }
        // A bare \listtext with no list state still marks a list paragraph
        // (some producers omit \ls); its text is the literal marker.
        if (listtext is { } bare && bare.Trim().Length > 0)
        {
            return (new ListKey(ulong.MaxValue - 1, MarkerKind.Bullet), _state.Ilvl, 0,
                TrimmedLabel(listtext));
        }
        return null;
    }

    private void EndCell(int depth)
    {
        var inlines = _inlines;
        _inlines = [];
        _dest.ListText = null;
        _table.EndCell(depth, _state.Block, inlines);
    }

    private void EndRow(int depth)
    {
        if (_table.HasPendingCell(depth) || !Inline.AreEmpty(_inlines)) EndCell(depth);
        _table.EndRow(depth);
    }

    /// Close every open block run before something else is emitted.
    private void FlushRuns()
    {
        _styled.Flush(_blocks);
        ListAssembler.FlushList(_blocks, _listRun);
    }

    private Document Finish()
    {
        for (int depth = _table.Depth(); depth >= 1; depth--)
        {
            if (_table.HasPartialRow(depth)) EndRow(depth);
        }
        // Collapse any dangling nested tables outward, then flush.
        _table.CollapseNested();
        FlushTopTable();
        FlushRuns();
        var meta = Metadata.FromFields(
            _dest.TitleSb.Length > 0 ? _dest.TitleSb.ToString() : null,
            _dest.AuthorSb.Length > 0 ? _dest.AuthorSb.ToString() : null,
            _dest.SubjectSb.Length > 0 ? _dest.SubjectSb.ToString() : null,
            null,
            null);
        var hf = _options.IncludeHeadersAndFooters && _dest.HeaderFooterSections.Count > 0
            ? HeadersFooters.Deduplicate(_dest.HeaderFooterSections, _options)
            : [];
        var doc = new Document
        {
            Metadata = meta,
            Blocks = _blocks,
            HeadersAndFooters = hf,
            Notes = _dest.Notes,
            Assets = _assets.Assets,
        };
        if (_hiddenRuns > 0) doc.Notices.Add($"{_hiddenRuns} hidden text run(s) omitted; pass --hidden to include.");
        return doc;
    }
}
