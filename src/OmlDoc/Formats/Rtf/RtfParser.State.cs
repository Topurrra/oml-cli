using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using OmlDoc.Model;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Rtf;

internal sealed partial class RtfParser
{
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
}
