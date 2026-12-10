using System.Text;
using OmlDoc.Model;

namespace OmlDoc.Formats.Rtf;

internal sealed partial class RtfParser
{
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
}
