using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Doc;

internal static partial class DocParser
{
    private sealed class Assembler
    {
        private readonly TextStream _text;
        private readonly Runs _chpx;
        private readonly Runs _papx;
        private readonly Stylesheet _stylesheet;
        private readonly Lists _lists;
        private readonly List<byte[]> _prcs;
        private readonly List<Piece> _pieces;
        private readonly Dictionary<int, string> _noteRefs;
        private readonly Counters _counters = new();
        /// The Data stream, for `sprmCPicLocation` picture payloads.
        private readonly byte[] _data;
        public readonly AssetSink Assets = new();

        public Assembler(
            TextStream text,
            Runs chpx,
            Runs papx,
            Stylesheet stylesheet,
            Lists lists,
            List<byte[]> prcs,
            List<Piece> pieces,
            Dictionary<int, string> noteRefs,
            byte[] data)
        {
            _text = text;
            _chpx = chpx;
            _papx = papx;
            _stylesheet = stylesheet;
            _lists = lists;
            _prcs = prcs;
            _pieces = pieces;
            _noteRefs = noteRefs;
            _data = data;
        }

        public List<Block> BuildBlocks(int lo, int hi)
        {
            var blocks = new List<Block>();
            var listRun = new List<ListEntry>();
            var styled = new StyledRun();
            var cellBlocks = new List<Block>();
            var cellStyled = new StyledRun();
            var row = new List<List<Block>>();
            var tableRows = new List<DocRow>();
            var para = new ParaBuilder();

            int i = lo;
            int end = Math.Min(hi, _text.Chars.Count);
            while (i < end)
            {
                var c = _text.Chars[i];
                uint fc = _text.Fcs[i];
                if (_noteRefs.TryGetValue(i, out var noteId))
                {
                    para.PushInline(new Inline.NoteRef(noteId));
                    i++;
                    continue;
                }
                switch (c.Value)
                {
                    case 0x0D or 0x07 or 0x0C or 0x0E:
                    {
                        var pap = ResolvePap(fc, i);
                        var inlines = para.Finish();
                        para = new ParaBuilder();
                        bool isCellMark = c.Value == 0x07;
                        if ((pap.Effective.InTable ?? false) || isCellMark)
                        {
                            // A table is a hard boundary for top-level list and
                            // styled runs, even while its rows are accumulated.
                            styled.Flush(blocks);
                            ListAssembler.FlushList(blocks, listRun);
                            // Nested-table content (table depth > 1, inner
                            // cell/row terminators) flattens into the outer
                            // cell as paragraphs.
                            bool inner = (pap.Effective.Itap ?? 1) > 1
                                || (pap.Effective.InnerCell ?? false)
                                || (pap.Effective.InnerTtp ?? false);
                            if (inner)
                            {
                                EmitCellParagraph(pap, inlines, cellBlocks, cellStyled);
                            }
                            else if (isCellMark && (pap.Effective.Ttp ?? false))
                            {
                                cellStyled.Flush(cellBlocks);
                                // Row end: the TTP mark's PAPX carries the TAP
                                // (boundaries, merge flags, header row).
                                if (row.Count > 0)
                                {
                                    tableRows.Add(new DocRow { Cells = row, Tap = pap.Effective.Tap?.Clone() });
                                    row = [];
                                }
                            }
                            else if (isCellMark)
                            {
                                EmitCellParagraph(pap, inlines, cellBlocks, cellStyled);
                                cellStyled.Flush(cellBlocks);
                                row.Add(cellBlocks);
                                cellBlocks = [];
                            }
                            else
                            {
                                EmitCellParagraph(pap, inlines, cellBlocks, cellStyled);
                            }
                        }
                        else
                        {
                            FlushTable(blocks, tableRows, ref row, ref cellBlocks);
                            EmitParagraph(pap, inlines, blocks, listRun, styled);
                        }
                        break;
                    }
                    case 0x0B:
                        para.PushInline(new Inline.LineBreak());
                        break;
                    case 0x13:
                        para.FieldBegin();
                        break;
                    case 0x14:
                        para.FieldSeparate();
                        break;
                    case 0x15:
                        para.FieldEnd();
                        break;
                    case 0x09:
                        para.PushChar(new Rune(' '), CharStyle(fc, i));
                        break;
                    case 0x1E:
                        para.PushChar(new Rune('-'), CharStyle(fc, i));
                        break;
                    // Inline picture special character: extract the payload
                    // pointed at by sprmCPicLocation.
                    case 0x01:
                        if (PictureAt(fc) is { } image) para.PushInline(image);
                        break;
                    default:
                        if (!Rune.IsControl(c)) para.PushChar(c, CharStyle(fc, i));
                        break;
                }
                i++;
            }
            var tail = para.Finish();
            cellStyled.Flush(cellBlocks);
            FlushTable(blocks, tableRows, ref row, ref cellBlocks);
            if (!Inline.AreEmpty(tail))
            {
                styled.Flush(blocks);
                ListAssembler.FlushList(blocks, listRun);
                blocks.Add(new Block.Paragraph(tail));
            }
            styled.Flush(blocks);
            ListAssembler.FlushList(blocks, listRun);
            return blocks;
        }

        /// Effective character style in specification order: paragraph/character
        /// style chain -> CHPX (toggles vs the style base) -> piece Prm.
        private Style CharStyle(uint fc, int charIndex)
        {
            ushort paraIstd = _papx.Lookup(fc)?.Istd ?? 0;
            byte[] chpx = _chpx.Lookup(fc)?.Chpx ?? [];
            ushort istd = Sprm.ChpxIstd(chpx) ?? paraIstd;
            var baseStyle = _stylesheet.Get(istd).Chp;
            var style = Sprm.ApplyChpx(chpx, baseStyle, baseStyle);
            if (PiecePrm(charIndex) is { } piecePrc) style = Sprm.ApplyChpx(piecePrc, style, baseStyle);
            return style;
        }

        private byte[]? PiecePrm(int charIndex)
        {
            if (charIndex >= _text.PieceOf.Count) return null;
            int pieceIdx = (int)_text.PieceOf[charIndex];
            if (pieceIdx >= _pieces.Count) return null;
            if (_pieces[pieceIdx].PrmPrc is not { } prcIdx) return null;
            return prcIdx < _prcs.Count ? _prcs[prcIdx] : null;
        }

        /// Paragraph properties in specification order: style chain -> PAPX ->
        /// piece Prm.
        private EffectivePap ResolvePap(uint fc, int charIndex)
        {
            ushort istd;
            PapDelta papxDelta;
            if (_papx.Lookup(fc) is { } p)
            {
                istd = p.Istd;
                papxDelta = p.Pap.Clone();
            }
            else
            {
                istd = 0;
                papxDelta = new PapDelta();
            }
            var effective = _stylesheet.Get(istd).Pap.Clone().Merge(papxDelta);
            if (PiecePrm(charIndex) is { } prm)
            {
                var prmDelta = new PapDelta();
                Sprm.ApplyPapSprms(prm, [], prmDelta);
                effective = effective.Merge(prmDelta);
            }
            return new EffectivePap { Istd = istd, Effective = effective };
        }

        private void EmitParagraph(
            EffectivePap pap,
            List<Inline> inlines,
            List<Block> blocks,
            List<ListEntry> listRun,
            StyledRun styled)
        {
            var style = _stylesheet.Get(pap.Istd);
            // A styled container absorbs its blank paragraphs: they are the
            // blank lines of a code block.
            if (style.Block is { } blockStyle)
            {
                ListAssembler.FlushList(blocks, listRun);
                styled.Push(blockStyle, inlines, blocks);
                return;
            }
            if (Inline.AreEmpty(inlines))
            {
                styled.Flush(blocks);
                ListAssembler.FlushList(blocks, listRun);
                return;
            }
            byte? heading = style.Heading ?? pap.Effective.Outline?.Level;
            if (heading is { } level)
            {
                styled.Flush(blocks);
                ListAssembler.FlushList(blocks, listRun);
                var content = inlines;
                Delta.RebaseEmphasis(content, style.Chp);
                // A numbered heading advances its sequence and keeps its number
                // visible - headings have no native numbering in the output.
                if (HeadingLabel(pap) is { } label)
                {
                    content.Insert(0, new Inline.Text(label, Style.Plain));
                }
                blocks.Add(new Block.Heading(level, null, content));
                return;
            }
            // ilfo 0xF801 marks a paragraph whose list numbering is suppressed.
            ushort ilfo = pap.Effective.Ilfo ?? 0;
            if (ilfo != 0 && ilfo != 0xF801)
            {
                int ilvl = pap.Effective.Ilvl ?? 0;
                var list = _lists.Get(ilfo) ?? ListDef.Unknown(ilfo);
                var def = list.Levels[Math.Min(ilvl, Lists.Levels - 1)];
                if (def.Marker is { } marker)
                {
                    var (number, label) = marker.Ordered() ? _counters.Next(ilfo, list, ilvl) : (0ul, (string?)null);
                    styled.Flush(blocks);
                    listRun.Add(new ListEntry
                    {
                        Level = ilvl,
                        Key = new ListKey(list.Lsid, marker),
                        Number = number,
                        Label = label,
                        Blocks = [new Block.Paragraph(inlines)],
                    });
                    return;
                }
                // Marker "none": numbering suppressed, plain paragraph.
            }
            styled.Flush(blocks);
            ListAssembler.FlushList(blocks, listRun);
            blocks.Add(new Block.Paragraph(inlines));
        }

        /// Emit one paragraph into the current table cell. Styled runs are
        /// scoped to the cell and are flushed before ordinary cell content.
        private void EmitCellParagraph(EffectivePap pap, List<Inline> inlines, List<Block> blocks, StyledRun styled)
        {
            if (_stylesheet.Get(pap.Istd).Block is { } blockStyle)
            {
                styled.Push(blockStyle, inlines, blocks);
            }
            else
            {
                styled.Flush(blocks);
                if (!Inline.AreEmpty(inlines)) blocks.Add(new Block.Paragraph(inlines));
            }
        }

        /// Extract the inline picture whose PICF + OfficeArt data the character's
        /// CHPX points at (`sprmCPicLocation`), retaining it as an asset.
        /// Unsupported or unreachable payloads degrade with a log.
        private Inline.Image? PictureAt(uint fc)
        {
            if (_chpx.Lookup(fc) is not { } props) return null;
            if (Sprm.ChpxPicLocation(props.Chpx) is not { } offset32) return null;
            long offset = offset32;
            if (offset > _data.Length - 6) return null;
            if (Binary.GetU32(_data, (int)offset) is not { } lcb32) return null;
            long lcb = lcb32;
            int cbHeader = Binary.GetU16(_data, (int)offset + 4) ?? 0;
            if (lcb > _data.Length - offset)
            {
                Log.Debug("picture data out of bounds in the Data stream");
                return null;
            }
            byte[] picf = _data[(int)offset..(int)(offset + lcb)];
            byte[] art = picf[Math.Min(cbHeader, picf.Length)..];
            if (OfficeArt.FirstBlip(art, (int)Package.Limits.MaxEntryBytes) is not { } blip)
            {
                Log.Debug("skipping picture with no supported blip payload");
                return null;
            }
            string part = $"data/pic{offset}.{blip.Extension}";
            var id = Assets.Add(blip.MediaType, part, blip.Bytes);
            return new Inline.Image("", new ImageSource.Asset(id));
        }

        /// The visible number label of a numbered heading paragraph, with its
        /// trailing separator; advances the list sequence.
        private string? HeadingLabel(EffectivePap pap)
        {
            ushort ilfo = pap.Effective.Ilfo ?? 0;
            if (ilfo == 0 || ilfo == 0xF801) return null;
            int ilvl = pap.Effective.Ilvl ?? 0;
            if (_lists.Get(ilfo) is not { } list) return null;
            var def = list.Levels[Math.Min(ilvl, Lists.Levels - 1)];
            if (def.Marker is not { } marker || !marker.Ordered()) return null;
            var (number, label) = _counters.Next(ilfo, list, ilvl);
            return $"{label ?? marker.Label(number)} ";
        }

        private static void FlushTable(
            List<Block> blocks,
            List<DocRow> tableRows,
            ref List<List<Block>> row,
            ref List<Block> cellBlocks)
        {
            if (cellBlocks.Count > 0)
            {
                row.Add(cellBlocks);
                cellBlocks = [];
            }
            if (row.Count > 0)
            {
                tableRows.Add(new DocRow { Cells = row, Tap = null });
                row = [];
            }
            if (tableRows.Count == 0) return;
            var rows = tableRows.Select(r => r.IntoGridRow()).ToList();
            tableRows.Clear();
            if (Grid.BuildEdgeTable(rows) is { } block) blocks.Add(block);
        }
    }

    /// One accumulated table row: cell contents plus the TAP from the row-end
    /// mark (absent for rows without `sprmTDefTable`).
    private sealed class DocRow
    {
        public List<List<Block>> Cells = [];
        public Tap? Tap;

        public GridRow IntoGridRow()
        {
            bool header = Tap?.Header ?? false;
            var tap = Tap ?? new Tap();
            var cells = new List<(List<Block> Blocks, CellProp Prop)>();
            for (int k = 0; k < Cells.Count; k++)
            {
                var tc = k < tap.Cells.Count ? tap.Cells[k] : default(TapCell);
                // Without a TAP boundary, a synthetic index-based edge keeps
                // the flat column behavior.
                long right = k + 1 < tap.Boundaries.Count ? tap.Boundaries[k + 1] : (k + 1L) * 1000;
                cells.Add((Cells[k], new CellProp
                {
                    MergeFirst = tc.HorzFirst,
                    MergeCont = tc.HorzCont,
                    VmergeFirst = tc.VertRestart,
                    VmergeCont = tc.VertCont,
                    Right = right,
                }));
            }
            return new GridRow { Cells = cells, Header = header };
        }
    }
}
