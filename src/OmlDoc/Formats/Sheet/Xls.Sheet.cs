using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

internal static partial class Xls
{
    private sealed record Shape(uint Row, uint Col, bool Hidden);

    /// The last anchored shape in an MSODRAWING group, with its group-shape
    /// hidden flag. Containers are walked into, not skipped over.
    private static Shape? LastShape(byte[] data)
    {
        const ushort SpContainer = 0xF004;
        const ushort Opt = 0xF00B;
        const ushort ClientAnchor = 0xF010;
        const ushort PidGroupShape = 0x03BF;
        const uint FHidden = 0x0000_0002;
        const uint FUseHidden = 0x0002_0000;

        (uint Row, uint Col)? anchor = null;
        bool hidden = false;
        int off = 0;
        while (OfficeArt.RecordAt(data, off, data.Length) is { } rec)
        {
            if ((rec.VerInst & 0x000F) == 0x000F)
            {
                if (rec.RecType == SpContainer)
                {
                    anchor = null;
                    hidden = false;
                }
                off += 8;
                continue;
            }
            switch (rec.RecType)
            {
                case ClientAnchor:
                    if (Binary.GetU16(rec.Body, 2) is ushort col &&
                        Binary.GetU16(rec.Body, 6) is ushort row)
                    {
                        anchor = (row, col);
                    }
                    break;
                case Opt:
                    for (int i = 0; i < (rec.VerInst >> 4); i++)
                    {
                        if (Binary.GetU16(rec.Body, i * 6) is not ushort pid) break;
                        if (Binary.GetU32(rec.Body, i * 6 + 2) is not uint op) break;
                        if ((pid & 0x3FFF) == PidGroupShape && (op & FUseHidden) != 0)
                        {
                            hidden = (op & FHidden) != 0;
                        }
                    }
                    break;
            }
            off += 8 + rec.Body.Length;
        }
        return anchor is { } a ? new Shape(a.Row, a.Col, hidden) : null;
    }

    /// An OBJ record's form-control subrecords: a checkbox object type plus its
    /// checked state. State 2 (mixed) has no token.
    private static bool? ObjCheckbox(byte[] body)
    {
        const ushort FtEnd = 0x0000;
        const ushort FtCmo = 0x0015;
        const ushort FtCblsData = 0x0012;
        const ushort OtCheckbox = 0x000B;

        int off = 0;
        bool isCheckbox = false;
        ushort? state = null;
        while (Binary.GetU16(body, off) is ushort ft && Binary.GetU16(body, off + 2) is ushort cb)
        {
            if (ft == FtEnd) break;
            if (off + 4 > body.Length - cb) return null;
            byte[] data = body[(off + 4)..(off + 4 + cb)];
            if (ft == FtCmo) isCheckbox = Binary.GetU16(data, 0) == OtCheckbox;
            else if (ft == FtCblsData) state = Binary.GetU16(data, 0);
            off += 4 + cb;
        }
        if (state is not ushort s) return null;
        return (isCheckbox, s) switch
        {
            (true, 0) => (bool?)false,
            (true, 1) => true,
            _ => null,
        };
    }

    /// A TXO's text lives in its CONTINUEs; the first 16 bytes are the header.
    private static string? TxoText(List<byte[]> segs)
    {
        if (segs.Count == 0) return null;
        if (Binary.GetU16(segs[0], 10) is not ushort cch) return null;
        int remaining = cch;
        var units = new List<ushort>();
        for (int i = 1; i < segs.Count; i++)
        {
            if (remaining == 0) break;
            byte[] seg = segs[i];
            if (seg.Length == 0) return null;
            byte flags = seg[0];
            byte[] chars = seg[1..];
            if ((flags & 0x01) != 0)
            {
                int take = Math.Min(chars.Length / 2, remaining);
                units.AddRange(Binary.Utf16leUnits(chars[..(take * 2)]));
                remaining -= take;
            }
            else
            {
                int take = Math.Min(chars.Length, remaining);
                for (int j = 0; j < take; j++) units.Add(chars[j]);
                remaining -= take;
            }
        }
        return Utf16String(units);
    }

    private static Xlsx.SheetContent? ReadSheet(
        byte[] data, Globals globals, int offset, ref ulong records)
    {
        if (RecordAt(data, offset) is not { } first) return null;
        if (first.Type != Bof || Binary.GetU16(first.Body, 2) != WorksheetSubstream) return null;
        var outp = new Xlsx.SheetContent();
        int depth = 1;
        (uint Row, uint Col, ushort Ixfe)? pending = null;
        Shape? shape = null;
        (uint Row, uint Col)? lastCheckbox = null;
        int pos = first.Next;
        while (NextRecord(data, pos, ref records) is { } rec)
        {
            pos = rec.Next;
            byte[] body = rec.Body;
            if (rec.Type == Bof)
            {
                depth++;
                continue;
            }
            if (rec.Type == EofRec)
            {
                if (depth == 1) break;
                depth--;
                continue;
            }
            if (depth > 1) continue;
            switch (rec.Type)
            {
                case RowRec:
                {
                    if (body.Length > 12 && (body[12] & 0x20) != 0 &&
                        Binary.GetU16(body, 0) is ushort hiddenRow)
                    {
                        outp.HiddenRows.Add(hiddenRow);
                    }
                    break;
                }
                case ColInfo:
                {
                    if (Binary.GetU16(body, 0) is ushort firstCol &&
                        Binary.GetU16(body, 2) is ushort lastCol &&
                        Binary.GetU16(body, 8) is ushort colFlags &&
                        (colFlags & 0x01) != 0 && firstCol <= lastCol)
                    {
                        outp.HiddenCols.Add((firstCol, Math.Min(lastCol, MaxCols - 1)));
                    }
                    break;
                }
                case MergedCells:
                {
                    int count = Math.Min(Binary.GetU16(body, 0) ?? 0, Math.Max(body.Length - 2, 0) / 8);
                    for (int i = 0; i < count; i++)
                    {
                        int at = 2 + i * 8;
                        if (Binary.GetU16(body, at) is not ushort r1) break;
                        if (Binary.GetU16(body, at + 2) is not ushort r2) break;
                        if (Binary.GetU16(body, at + 4) is not ushort c1) break;
                        if (Binary.GetU16(body, at + 6) is not ushort c2) break;
                        uint rowLo = Math.Min(r1, r2), rowHi = Math.Max(r1, r2);
                        uint colLo = Math.Min(c1, c2), colHi = Math.Max(c1, c2);
                        if (colLo >= MaxCols || (rowLo == rowHi && colLo == colHi)) continue;
                        outp.Merges.Add((rowLo, colLo, rowHi, Math.Min(colHi, MaxCols - 1)));
                    }
                    break;
                }
                case LabelSst:
                {
                    if (CellRef(body) is { } ls && Binary.GetU32(body, 6) is uint isst)
                    {
                        if (isst < (uint)globals.Sst.Count)
                        {
                            Put(outp, ls.Row, ls.Col,
                                Xlsx.FormatAsText(globals.FormatAt(ls.Ixfe), globals.Sst[(int)isst]));
                        }
                        else
                        {
                            Log.Debug($"shared string index {isst} out of range");
                        }
                    }
                    break;
                }
                case LabelRec:
                case Rstring:
                {
                    var (segs, after) = Continued(data, body, pos, ref records);
                    pos = after;
                    if (CellRef(body) is { } c && StringReader(segs, 6) is { } r &&
                        globals.ReadString(r, false) is { } text)
                    {
                        Put(outp, c.Row, c.Col,
                            Xlsx.FormatAsText(globals.FormatAt(c.Ixfe), Text.CleanText(text)));
                    }
                    break;
                }
                case NumberRec:
                {
                    if (CellRef(body) is { } c && GetF64(body, 6) is double n)
                    {
                        Put(outp, c.Row, c.Col,
                            Xlsx.RenderNumber(globals.FormatAt(c.Ixfe), n, globals.Date1904));
                    }
                    break;
                }
                case Rk:
                {
                    if (CellRef(body) is { } c && Binary.GetU32(body, 6) is uint rk)
                    {
                        Put(outp, c.Row, c.Col,
                            Xlsx.RenderNumber(globals.FormatAt(c.Ixfe), SheetParser.RkNumber(rk), globals.Date1904));
                    }
                    break;
                }
                case MulRk:
                {
                    if (Binary.GetU16(body, 0) is ushort mrow &&
                        Binary.GetU16(body, 2) is ushort colFirst)
                    {
                        for (int i = 0; i < Math.Max(body.Length - 6, 0) / 6; i++)
                        {
                            if (Binary.GetU16(body, 4 + i * 6) is not ushort ixfe) break;
                            if (Binary.GetU32(body, 6 + i * 6) is not uint rk) break;
                            uint col = (uint)colFirst + (uint)i;
                            if (col >= MaxCols) break;
                            Put(outp, mrow, col,
                                Xlsx.RenderNumber(globals.FormatAt(ixfe), SheetParser.RkNumber(rk), globals.Date1904));
                        }
                    }
                    break;
                }
                case BoolErr:
                {
                    if (CellRef(body) is { } c && body.Length > 7)
                    {
                        byte value = body[6], isErr = body[7];
                        string? text = (isErr, value) switch
                        {
                            (0, 0) => "FALSE",
                            (0, _) => "TRUE",
                            (1, var code) => SheetParser.ErrorLiteral(code),
                            _ => null,
                        };
                        if (text is not null) Put(outp, c.Row, c.Col, text);
                    }
                    break;
                }
                case Formula:
                {
                    if (CellRef(body) is { } c && body.Length >= 14)
                    {
                        // 0xFFFF in the last two value bytes marks a non-numeric
                        // cached result; a string result arrives in a later STRING.
                        if (body[12] == 0xFF && body[13] == 0xFF)
                        {
                            switch (body[6])
                            {
                                case 0x00:
                                    pending = (c.Row, c.Col, c.Ixfe);
                                    break;
                                case 0x01:
                                    Put(outp, c.Row, c.Col, body[8] == 0 ? "FALSE" : "TRUE");
                                    break;
                                case 0x02:
                                    if (SheetParser.ErrorLiteral(body[8]) is { } err)
                                    {
                                        Put(outp, c.Row, c.Col, err);
                                    }
                                    break;
                            }
                        }
                        else if (GetF64(body, 6) is double n)
                        {
                            Put(outp, c.Row, c.Col,
                                Xlsx.RenderNumber(globals.FormatAt(c.Ixfe), n, globals.Date1904));
                        }
                    }
                    break;
                }
                case Msodrawing when globals.Biff8:
                {
                    var (segs, after) = Continued(data, body, pos, ref records);
                    pos = after;
                    shape = LastShape(segs.Count == 1 ? body : Concat(segs));
                    lastCheckbox = null;
                    break;
                }
                case ObjRec when globals.Biff8:
                {
                    lastCheckbox = null;
                    if (ObjCheckbox(body) is bool checkedState)
                    {
                        Shape? taken = shape;
                        shape = null;
                        if (taken is { Hidden: false } s && s.Col < MaxCols)
                        {
                            var at = (s.Row, s.Col);
                            if (!outp.Checkboxes.TryGetValue(at, out List<Checkbox>? boxes))
                            {
                                boxes = [];
                                outp.Checkboxes[at] = boxes;
                            }
                            boxes.Add(new Checkbox(checkedState, ""));
                            lastCheckbox = at;
                        }
                    }
                    break;
                }
                case Txo:
                {
                    var (segs, after) = Continued(data, body, pos, ref records);
                    pos = after;
                    if (lastCheckbox is { } at)
                    {
                        lastCheckbox = null;
                        if (TxoText(segs) is { } caption &&
                            outp.Checkboxes.TryGetValue(at, out List<Checkbox>? boxes) && boxes.Count > 0)
                        {
                            boxes[^1] = boxes[^1] with { Caption = Text.CleanText(caption) };
                        }
                    }
                    break;
                }
                case StringRec:
                {
                    var (segs, after) = Continued(data, body, pos, ref records);
                    pos = after;
                    if (pending is { } p)
                    {
                        pending = null;
                        if (StringReader(segs, 0) is { } r && globals.ReadString(r, false) is { } text)
                        {
                            Put(outp, p.Row, p.Col,
                                Xlsx.FormatAsText(globals.FormatAt(p.Ixfe), Text.CleanText(text)));
                        }
                    }
                    break;
                }
            }
        }
        return outp;
    }
}
