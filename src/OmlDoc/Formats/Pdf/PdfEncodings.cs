using System.Globalization;
using System.Text;

namespace OmlDoc.Formats.Pdf;

/// Standard PDF single-byte encodings (WinAnsi, MacRoman, Standard, PDFDoc)
/// and Adobe Glyph List (AGL) mapping for /Differences arrays.
internal static class PdfEncodings
{
    public static readonly string[] WinAnsi = BuildWinAnsi();
    public static readonly string[] MacRoman = BuildMacRoman();
    public static readonly string[] Standard = BuildStandard();
    public static readonly string[] PdfDoc = BuildPdfDoc();

    private static readonly Dictionary<string, string> Agl = BuildAgl();

    public static string? LookupGlyph(string name)
    {
        if (Agl.TryGetValue(name, out var s)) return s;
        if (name.Length == 1) return name;

        // uniXXXX (possibly concatenated 4-hex code units like uni00410042)
        if (name.StartsWith("uni", StringComparison.Ordinal) && name.Length >= 7 && (name.Length - 3) % 4 == 0)
        {
            var sb = new StringBuilder((name.Length - 3) / 4);
            bool ok = true;
            for (int i = 3; i < name.Length; i += 4)
            {
                if (int.TryParse(name.AsSpan(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int u))
                    sb.Append((char)u);
                else { ok = false; break; }
            }
            if (ok) return sb.ToString();
        }

        // uXXXX / uXXXXX / uXXXXXX
        if (name.Length is >= 5 and <= 7 && name[0] == 'u' &&
            int.TryParse(name.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int cp) &&
            cp is > 0 and <= 0x10FFFF && !(cp is >= 0xD800 and <= 0xDFFF))
        {
            return char.ConvertFromUtf32(cp);
        }

        return null;
    }

    private static string[] BuildWinAnsi()
    {
        var enc = CodePagesEncodingOrLatin1(1252);
        var table = new string[256];
        Span<byte> buf = stackalloc byte[1];
        for (int i = 0; i < 256; i++)
        {
            if (i < 0x20 || i == 0x7F) { table[i] = ""; continue; }
            buf[0] = (byte)i;
            table[i] = enc.GetString(buf);
        }
        return table;
    }

    private static string[] BuildMacRoman()
    {
        var table = new string[256];
        for (int i = 0; i < 256; i++)
            table[i] = i is >= 0x20 and <= 0x7E ? ((char)i).ToString() : "";

        string[] high =
        [
            "\u00C4", "\u00C5", "\u00C7", "\u00C9", "\u00D1", "\u00D6", "\u00DC", "\u00E1",
            "\u00E0", "\u00E2", "\u00E4", "\u00E3", "\u00E5", "\u00E7", "\u00E9", "\u00E8",
            "\u00EA", "\u00EB", "\u00ED", "\u00EC", "\u00EE", "\u00EF", "\u00F1", "\u00F3",
            "\u00F2", "\u00F4", "\u00F6", "\u00F5", "\u00FA", "\u00F9", "\u00FB", "\u00FC",
            "\u2020", "\u00B0", "\u00A2", "\u00A3", "\u00A7", "\u2022", "\u00B6", "\u00DF",
            "\u00AE", "\u00A9", "\u2122", "\u00B4", "\u00A8", "\u2260", "\u00C6", "\u00D8",
            "\u221E", "\u00B1", "\u2264", "\u2265", "\u00A5", "\u00B5", "\u2202", "\u2211",
            "\u220F", "\u03C0", "\u222B", "\u00AA", "\u00BA", "\u2126", "\u00E6", "\u00F8",
            "\u00BF", "\u00A1", "\u00AC", "\u221A", "\u0192", "\u2248", "\u2206", "\u00AB",
            "\u00BB", "\u2026", "\u00A0", "\u00C0", "\u00C3", "\u00D5", "\u0152", "\u0153",
            "\u2013", "\u2014", "\u201C", "\u201D", "\u2018", "\u2019", "\u00F7", "\u25CA",
            "\u00FF", "\u0178", "\u2044", "\u20AC", "\u2039", "\u203A", "\uFB01", "\uFB02",
            "\u2021", "\u00B7", "\u201A", "\u201E", "\u2030", "\u00C2", "\u00CA", "\u00C1",
            "\u00CB", "\u00C8", "\u00CD", "\u00CE", "\u00CF", "\u00CC", "\u00D3", "\u00D4",
            "\uF8FF", "\u00D2", "\u00DA", "\u00DB", "\u00D9", "\u0131", "\u02C6", "\u02DC",
            "\u00AF", "\u02D8", "\u02D9", "\u02DA", "\u00B8", "\u02DD", "\u02DB", "\u02C7",
        ];
        for (int i = 0; i < 128; i++) table[128 + i] = high[i];
        return table;
    }

    private static string[] BuildStandard()
    {
        var table = new string[256];
        for (int i = 0; i < 256; i++)
            table[i] = i is >= 0x20 and <= 0x7E ? ((char)i).ToString() : "";
        table[0x27] = "\u2019"; // quoteright
        table[0x60] = "\u2018"; // quoteleft
        table[0xA1] = "\u00A1";
        table[0xA2] = "\u00A2";
        table[0xA3] = "\u00A3";
        table[0xA4] = "\u2044";
        table[0xA5] = "\u00A5";
        table[0xA6] = "\u0192";
        table[0xA7] = "\u00A7";
        table[0xA8] = "\u00A4";
        table[0xA9] = "'";
        table[0xAA] = "\u201C";
        table[0xAB] = "\u00AB";
        table[0xAC] = "\u2039";
        table[0xAD] = "\u203A";
        table[0xAE] = "fi";
        table[0xAF] = "fl";
        table[0xB1] = "\u2013";
        table[0xB2] = "\u2020";
        table[0xB3] = "\u2021";
        table[0xB4] = "\u00B7";
        table[0xB6] = "\u00B6";
        table[0xB7] = "\u2022";
        table[0xB8] = "\u201A";
        table[0xB9] = "\u201E";
        table[0xBA] = "\u201D";
        table[0xBB] = "\u00BB";
        table[0xBC] = "\u2026";
        table[0xBD] = "\u2030";
        table[0xBF] = "\u00BF";
        table[0xC1] = "`";
        table[0xC2] = "\u00B4";
        table[0xC3] = "\u02C6";
        table[0xC4] = "\u02DC";
        table[0xC5] = "\u00AF";
        table[0xC6] = "\u02D8";
        table[0xC7] = "\u02D9";
        table[0xC8] = "\u00A8";
        table[0xCA] = "\u02DA";
        table[0xCB] = "\u00B8";
        table[0xCD] = "\u02DD";
        table[0xCE] = "\u02DB";
        table[0xCF] = "\u02C7";
        table[0xD0] = "\u2014";
        table[0xE1] = "\u00C6";
        table[0xE3] = "\u00AA";
        table[0xE8] = "\u0141";
        table[0xE9] = "\u00D8";
        table[0xEA] = "\u0152";
        table[0xEB] = "\u00BA";
        table[0xF1] = "\u00E6";
        table[0xF5] = "\u0131";
        table[0xF8] = "\u0142";
        table[0xF9] = "\u00F8";
        table[0xFA] = "\u0153";
        table[0xFB] = "\u00DF";
        return table;
    }

    private static string[] BuildPdfDoc()
    {
        var table = (string[])WinAnsi.Clone();
        table[0x18] = "\u02D8";
        table[0x19] = "\u02C7";
        table[0x1A] = "\u02C6";
        table[0x1B] = "\u02D9";
        table[0x1C] = "\u02DD";
        table[0x1D] = "\u02DB";
        table[0x1E] = "\u02DA";
        table[0x1F] = "\u02DC";
        table[0x7F] = "";
        table[0x80] = "\u2022";
        table[0x81] = "\u2020";
        table[0x82] = "\u2021";
        table[0x83] = "\u2026";
        table[0x84] = "\u2014";
        table[0x85] = "\u2013";
        table[0x86] = "\u0192";
        table[0x87] = "\u2044";
        table[0x88] = "\u2039";
        table[0x89] = "\u203A";
        table[0x8A] = "\u2212";
        table[0x8B] = "\u2030";
        table[0x8C] = "\u201E";
        table[0x8D] = "\u201C";
        table[0x8E] = "\u201D";
        table[0x8F] = "\u2018";
        table[0x90] = "\u2019";
        table[0x91] = "\u201A";
        table[0x92] = "\u2122";
        table[0x93] = "fi";
        table[0x94] = "fl";
        table[0x95] = "\u0141";
        table[0x96] = "\u0152";
        table[0x97] = "\u0160";
        table[0x98] = "\u0178";
        table[0x99] = "\u017D";
        table[0x9A] = "\u0131";
        table[0x9B] = "\u0142";
        table[0x9C] = "\u0153";
        table[0x9D] = "\u0161";
        table[0x9E] = "\u017E";
        table[0xA0] = "\u20AC";
        return table;
    }

    private static Encoding CodePagesEncodingOrLatin1(int cp)
    {
        Shared.CodePages.EnsureRegistered();
        try { return Encoding.GetEncoding(cp); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { return Encoding.Latin1; }
    }

    private static Dictionary<string, string> BuildAgl() => new(StringComparer.Ordinal)
    {
        ["space"] = " ",
        ["nonbreakingspace"] = "\u00A0",
        ["nbspace"] = "\u00A0",
        ["exclam"] = "!",
        ["quotedbl"] = "\"",
        ["numbersign"] = "#",
        ["dollar"] = "$",
        ["percent"] = "%",
        ["ampersand"] = "&",
        ["quotesingle"] = "'",
        ["parenleft"] = "(",
        ["parenright"] = ")",
        ["asterisk"] = "*",
        ["plus"] = "+",
        ["comma"] = ",",
        ["hyphen"] = "-",
        ["period"] = ".",
        ["slash"] = "/",
        ["zero"] = "0",
        ["one"] = "1",
        ["two"] = "2",
        ["three"] = "3",
        ["four"] = "4",
        ["five"] = "5",
        ["six"] = "6",
        ["seven"] = "7",
        ["eight"] = "8",
        ["nine"] = "9",
        ["colon"] = ":",
        ["semicolon"] = ";",
        ["less"] = "<",
        ["equal"] = "=",
        ["greater"] = ">",
        ["question"] = "?",
        ["at"] = "@",
        ["bracketleft"] = "[",
        ["backslash"] = "\\",
        ["bracketright"] = "]",
        ["asciicircum"] = "^",
        ["underscore"] = "_",
        ["grave"] = "`",
        ["braceleft"] = "{",
        ["bar"] = "|",
        ["braceright"] = "}",
        ["asciitilde"] = "~",
        ["endash"] = "\u2013",
        ["emdash"] = "\u2014",
        ["minus"] = "-",
        ["sfthyphen"] = "\u00AD",
        ["quoteleft"] = "'",
        ["quoteright"] = "'",
        ["quotedblleft"] = "\"",
        ["quotedblright"] = "\"",
        ["quotesinglbase"] = "\u201A",
        ["quotedblbase"] = "\u201E",
        ["guilsinglleft"] = "\u2039",
        ["guilsinglright"] = "\u203A",
        ["guillemotleft"] = "\u00AB",
        ["guillemotright"] = "\u00BB",
        ["bullet"] = "\u2022",
        ["periodcentered"] = "\u00B7",
        ["ellipsis"] = "\u2026",
        ["dagger"] = "\u2020",
        ["daggerdbl"] = "\u2021",
        ["section"] = "\u00A7",
        ["paragraph"] = "\u00B6",
        ["copyright"] = "\u00A9",
        ["registered"] = "\u00AE",
        ["trademark"] = "\u2122",
        ["degree"] = "\u00B0",
        ["plusminus"] = "\u00B1",
        ["multiply"] = "\u00D7",
        ["divide"] = "\u00F7",
        ["fraction"] = "/",
        ["Euro"] = "\u20AC",
        ["sterling"] = "\u00A3",
        ["yen"] = "\u00A5",
        ["cent"] = "\u00A2",
        ["currency"] = "\u00A4",
        ["florin"] = "\u0192",
        ["perthousand"] = "\u2030",
        ["exclamdown"] = "\u00A1",
        ["questiondown"] = "\u00BF",
        ["fi"] = "fi",
        ["fl"] = "fl",
        ["ff"] = "ff",
        ["ffi"] = "ffi",
        ["ffl"] = "ffl",
        ["AE"] = "\u00C6",
        ["ae"] = "\u00E6",
        ["OE"] = "\u0152",
        ["oe"] = "\u0153",
        ["Oslash"] = "\u00D8",
        ["oslash"] = "\u00F8",
        ["Lslash"] = "\u0141",
        ["lslash"] = "\u0142",
        ["germandbls"] = "\u00DF",
        ["dotlessi"] = "\u0131",
        ["Agrave"] = "\u00C0",
        ["Aacute"] = "\u00C1",
        ["Acircumflex"] = "\u00C2",
        ["Atilde"] = "\u00C3",
        ["Adieresis"] = "\u00C4",
        ["Aring"] = "\u00C5",
        ["Ccedilla"] = "\u00C7",
        ["Egrave"] = "\u00C8",
        ["Eacute"] = "\u00C9",
        ["Ecircumflex"] = "\u00CA",
        ["Edieresis"] = "\u00CB",
        ["Igrave"] = "\u00CC",
        ["Iacute"] = "\u00CD",
        ["Icircumflex"] = "\u00CE",
        ["Idieresis"] = "\u00CF",
        ["Ntilde"] = "\u00D1",
        ["Ograve"] = "\u00D2",
        ["Oacute"] = "\u00D3",
        ["Ocircumflex"] = "\u00D4",
        ["Otilde"] = "\u00D5",
        ["Odieresis"] = "\u00D6",
        ["Ugrave"] = "\u00D9",
        ["Uacute"] = "\u00DA",
        ["Ucircumflex"] = "\u00DB",
        ["Udieresis"] = "\u00DC",
        ["Yacute"] = "\u00DD",
        ["Ydieresis"] = "\u0178",
        ["agrave"] = "\u00E0",
        ["aacute"] = "\u00E1",
        ["acircumflex"] = "\u00E2",
        ["atilde"] = "\u00E3",
        ["adieresis"] = "\u00E4",
        ["aring"] = "\u00E5",
        ["ccedilla"] = "\u00E7",
        ["egrave"] = "\u00E8",
        ["eacute"] = "\u00E9",
        ["ecircumflex"] = "\u00EA",
        ["edieresis"] = "\u00EB",
        ["igrave"] = "\u00EC",
        ["iacute"] = "\u00ED",
        ["icircumflex"] = "\u00EE",
        ["idieresis"] = "\u00EF",
        ["ntilde"] = "\u00F1",
        ["ograve"] = "\u00F2",
        ["oacute"] = "\u00F3",
        ["ocircumflex"] = "\u00F4",
        ["otilde"] = "\u00F5",
        ["odieresis"] = "\u00F6",
        ["ugrave"] = "\u00F9",
        ["uacute"] = "\u00FA",
        ["ucircumflex"] = "\u00FB",
        ["udieresis"] = "\u00FC",
        ["yacute"] = "\u00FD",
        ["ydieresis"] = "\u00FF",
        ["Scaron"] = "\u0160",
        ["scaron"] = "\u0161",
        ["Zcaron"] = "\u017D",
        ["zcaron"] = "\u017E",
        ["alpha"] = "\u03B1",
        ["beta"] = "\u03B2",
        ["gamma"] = "\u03B3",
        ["delta"] = "\u03B4",
        ["epsilon"] = "\u03B5",
        ["mu"] = "\u00B5",
        ["pi"] = "\u03C0",
        ["Sigma"] = "\u03A3",
        ["Omega"] = "\u2126",
        ["approxequal"] = "\u2248",
        ["notequal"] = "\u2260",
        ["lessequal"] = "\u2264",
        ["greaterequal"] = "\u2265",
        ["infinity"] = "\u221E",
        ["integral"] = "\u222B",
        ["summation"] = "\u2211",
        ["product"] = "\u220F",
        ["radical"] = "\u221A",
        ["partialdiff"] = "\u2202",
        ["logicalnot"] = "\u00AC",
        [".notdef"] = "",
    };
}
