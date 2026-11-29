using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Doc;

/// Sprm (single property modifier) walking and application, per MS-DOC:
/// character toggles resolve against the style-chain base (0 = off, 1 = on,
/// 0x80 = the style's value, 0x81 = the style's value inverted).
internal static class Sprm
{
    private static int OperandLen(ushort sprm, byte[] rest)
    {
        switch (sprm >> 13)
        {
            case 0 or 1: return 1;
            case 2 or 4 or 5: return 2;
            case 3: return 4;
            case 7: return 3;
        }
        // Size class 6 is variable; sprmTDefTable prefixes a u16 byte count.
        if (sprm == 0xD608) return Binary.GetU16(rest, 0) is { } cb ? cb + 1 : 0;
        return rest.Length > 0 ? rest[0] + 1 : 0;
    }

    public static void WalkSprms(byte[] grpprl, Action<ushort, byte[]> f)
    {
        int pos = 0;
        while (pos + 2 <= grpprl.Length)
        {
            ushort sprm = BitConverter.ToUInt16(grpprl, pos);
            pos += 2;
            byte[] rest = grpprl[pos..];
            int len = OperandLen(sprm, rest);
            if (len > rest.Length) break;
            f(sprm, rest[..len]);
            pos += len;
        }
    }

    /// Resolve a toggle operand against the style-chain base value.
    private static bool? Toggle(byte[] operand, bool baseValue)
    {
        if (operand.Length == 0) return null;
        return operand[0] switch
        {
            0 => (bool?)false,
            1 => true,
            0x80 => baseValue,
            0x81 => !baseValue,
            _ => null,
        };
    }

    /// The `sprmCIstd` character-style reference in a CHPX, if any.
    public static ushort? ChpxIstd(byte[] grpprl)
    {
        ushort? istd = null;
        WalkSprms(grpprl, (sprm, operand) =>
        {
            if (sprm == 0x4A30) istd = Binary.GetU16(operand, 0);
        });
        return istd;
    }

    /// The `sprmCPicLocation` Data-stream offset in a CHPX, if any: where an
    /// inline picture's PICF + OfficeArt data begins.
    public static uint? ChpxPicLocation(byte[] grpprl)
    {
        uint? location = null;
        WalkSprms(grpprl, (sprm, operand) =>
        {
            if (sprm == 0x6A03) location = Binary.GetU32(operand, 0);
        });
        return location;
    }

    /// Apply a CHPX grpprl over `current`, resolving toggle operands against
    /// the style chain's value (`styleBase`), per the published algorithm.
    public static Style ApplyChpx(byte[] grpprl, Style current, Style styleBase)
    {
        var style = current;
        WalkSprms(grpprl, (sprm, operand) =>
        {
            switch (sprm)
            {
                // sprmCFBold / sprmCFItalic / sprmCFStrike are toggles.
                case 0x0835:
                {
                    if (Toggle(operand, styleBase.Bold) is { } v) style = style with { Bold = v };
                    break;
                }
                case 0x0836:
                {
                    if (Toggle(operand, styleBase.Italic) is { } v) style = style with { Italic = v };
                    break;
                }
                case 0x0837:
                {
                    if (Toggle(operand, styleBase.Strike) is { } v) style = style with { Strike = v };
                    break;
                }
            }
        });
        return style;
    }

    /// A CHPX grpprl interpreted as a character-style *definition* layer: the
    /// parent's value is the base for its toggles.
    public static Style ApplyStyleChpx(byte[] grpprl, Style parent) => ApplyChpx(grpprl, parent, parent);

    private static int SatAdd(int a, int b)
    {
        long sum = (long)a + b;
        return sum > int.MaxValue ? int.MaxValue : sum < int.MinValue ? int.MinValue : (int)sum;
    }

    public static void ApplyPapSprms(byte[] grpprl, byte[] data, PapDelta delta)
    {
        WalkSprms(grpprl, (sprm, operand) =>
        {
            switch (sprm)
            {
                // sprmPFInTable / sprmPFTtp
                case 0x2416:
                {
                    delta.InTable = operand.Length > 0 && operand[0] != 0;
                    break;
                }
                case 0x2417:
                {
                    delta.Ttp = operand.Length > 0 && operand[0] != 0;
                    break;
                }
                // sprmPHugePapx: the real grpprl lives length-prefixed in Data.
                case 0x6646:
                {
                    if (Binary.GetU32(operand, 0) is { } raw)
                    {
                        long off = raw;
                        if (off <= data.Length - 2
                            && Binary.GetU16(data, (int)off) is { } cb
                            && cb <= data.Length - off - 2)
                        {
                            int start = (int)off + 2;
                            ApplyPapSprms(data[start..(start + cb)], [], delta);
                        }
                    }
                    break;
                }
                // sprmPOutLvl
                case 0x2640:
                {
                    if (operand.Length > 0)
                    {
                        byte v = operand[0];
                        delta.Outline = new OutlineSpec(v < 9 ? (byte)(v + 1) : null);
                    }
                    break;
                }
                // sprmPIlvl / sprmPIlfo
                case 0x260A:
                {
                    delta.Ilvl = operand.Length > 0 ? operand[0] : null;
                    break;
                }
                case 0x460B:
                {
                    delta.Ilfo = Binary.GetU16(operand, 0);
                    break;
                }
                // sprmPItap / sprmPDtap: table nesting depth.
                case 0x6649:
                {
                    delta.Itap = Binary.GetU32(operand, 0) is { } v ? unchecked((int)v) : null;
                    break;
                }
                case 0x664A:
                {
                    if (Binary.GetU32(operand, 0) is { } d)
                        delta.Itap = SatAdd(delta.Itap ?? 0, unchecked((int)d));
                    break;
                }
                // sprmPFInnerTableCell / sprmPFInnerTtp
                case 0x244B:
                {
                    delta.InnerCell = operand.Length > 0 && operand[0] != 0;
                    break;
                }
                case 0x244C:
                {
                    delta.InnerTtp = operand.Length > 0 && operand[0] != 0;
                    break;
                }
                // sprmTDefTable: the row's cell boundaries and TC80 merge flags.
                case 0xD608:
                {
                    if (ParseTdefTable(operand) is { } tap)
                    {
                        tap.Header = delta.Tap?.Header ?? false;
                        delta.Tap = tap;
                    }
                    break;
                }
                // sprmTTableHeader
                case 0x3404:
                {
                    bool on = operand.Length > 0 && operand[0] != 0;
                    if (delta.Tap is { } existing) existing.Header = on;
                    else if (on) delta.Tap = new Tap { Header = true };
                    break;
                }
                // sprmTVertMerge: per-cell vertical merge state.
                case 0xD62B:
                {
                    if (operand.Length > 2 && delta.Tap is { } tap)
                    {
                        int itc = operand[1];
                        if (itc < tap.Cells.Count)
                        {
                            // VerticalMergeFlag: 1 = continuation, 3 = restart.
                            byte flag = operand[2];
                            tap.Cells[itc] = tap.Cells[itc] with
                            {
                                VertCont = flag == 0x01,
                                VertRestart = flag == 0x03,
                            };
                        }
                    }
                    break;
                }
            }
        });
    }

    /// Parse a `TDefTableOperand`: cb, NumberOfColumns, `rgdxaCenter`
    /// boundaries, then TC80 records (which may be fewer than the columns).
    internal static Tap? ParseTdefTable(byte[] operand)
    {
        const int Tc80Size = 20;
        if (operand.Length < 3) return null;
        int columns = operand[2];
        if (columns > 63) return null;
        var boundaries = new List<short>(columns + 1);
        for (int i = 0; i <= columns; i++)
        {
            if (Binary.GetU16(operand, 3 + i * 2) is not { } b) return null;
            boundaries.Add(unchecked((short)b));
        }
        var cells = new List<TapCell>(columns);
        for (int i = 0; i < columns; i++) cells.Add(default);
        int tcBase = 3 + (columns + 1) * 2;
        for (int i = 0; i < columns; i++)
        {
            if (Binary.GetU16(operand, tcBase + i * Tc80Size) is not { } tcgrf)
                break; // fewer TC80s than columns: defaults apply
            // TCGRF: horzMerge (bits 0-1), textFlow (2-4), vertMerge (5-6).
            int horz = tcgrf & 0x3;
            int vert = (tcgrf >> 5) & 0x3;
            cells[i] = new TapCell(horz >= 2, horz == 1, vert == 3, vert == 1);
        }
        return new Tap { Boundaries = boundaries, Cells = cells };
    }
}

/// A row's table properties from `sprmTDefTable` and its companion table
/// sprms in the row-end PAPX (TAPX).
internal sealed class Tap
{
    /// Cell boundary positions in twips (`rgdxaCenter`), one more entry
    /// than the cell count.
    public List<short> Boundaries = [];
    public List<TapCell> Cells = [];
    /// `sprmTTableHeader`: the row repeats as a header row.
    public bool Header;

    public Tap Clone() => new() { Boundaries = [.. Boundaries], Cells = [.. Cells], Header = Header };
}

/// Merge flags of one cell (TC80 `tcgrf` / `sprmTVertMerge`).
internal readonly record struct TapCell(bool HorzFirst, bool HorzCont, bool VertRestart, bool VertCont);

/// `sprmPOutLvl` distinguishes "no outline level" from "not stated at all",
/// so the outer nullable is presence and the inner one is body text.
internal readonly record struct OutlineSpec(byte? Level);

/// Paragraph properties a PAPX (or style PAPX) contributes.
internal sealed class PapDelta
{
    public bool? InTable;
    public bool? Ttp;
    public OutlineSpec? Outline;
    public ushort? Ilfo;
    public byte? Ilvl;
    /// `sprmPItap` table depth (1 = a regular table).
    public int? Itap;
    /// `sprmPFInnerTableCell` / `sprmPFInnerTtp`: nested-table cell/row
    /// terminators.
    public bool? InnerCell;
    public bool? InnerTtp;
    /// Row properties, present on TTP marks.
    public Tap? Tap;

    public PapDelta Merge(PapDelta over) => new()
    {
        InTable = over.InTable ?? InTable,
        Ttp = over.Ttp ?? Ttp,
        Outline = over.Outline ?? Outline,
        Ilfo = over.Ilfo ?? Ilfo,
        Ilvl = over.Ilvl ?? Ilvl,
        Itap = over.Itap ?? Itap,
        InnerCell = over.InnerCell ?? InnerCell,
        InnerTtp = over.InnerTtp ?? InnerTtp,
        Tap = over.Tap ?? Tap,
    };

    public PapDelta Clone() => new()
    {
        InTable = InTable,
        Ttp = Ttp,
        Outline = Outline,
        Ilfo = Ilfo,
        Ilvl = Ilvl,
        Itap = Itap,
        InnerCell = InnerCell,
        InnerTtp = InnerTtp,
        Tap = Tap?.Clone(),
    };
}
