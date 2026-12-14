// Excel spreadsheets. SpreadsheetML (xlsx, xlsm) is read as XML, xlsb as binary
// records in an OPC package and xls as a BIFF stream in an OLE container. All of
// them share the number format engine and grid assembly.

using System.Globalization;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Sheet;

internal static class SheetParser
{
    private static readonly byte[] OleMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    public static string ToMarkdown(byte[] bytes, Package.Package? existingZip = null, ConvertOptions? options = null)
    {
        var opts = options ?? ConvertOptions.Default;
        if (bytes.AsSpan().StartsWith(OleMagic))
        {
            existingZip?.Dispose();
            if (Package.Package.ProbeOle(bytes) is { Code: "encrypted" } e) throw e;
            return Render.Markdown.MarkdownRenderer.Render(Xls.Parse(bytes, opts), opts);
        }

        Package.Package pkg;
        if (existingZip is not null)
        {
            pkg = existingZip;
        }
        else
        {
            try
            {
                pkg = Package.Package.Open(bytes);
            }
            catch (ConvertException e) when (e.Code == "malformed")
            {
                throw NotAWorkbook();
            }
        }
        using (pkg)
        {
            if (MainPart(pkg) is not { } wbPart) throw NotAWorkbook();
            return Classify(pkg, wbPart) switch
            {
                Container.Xml => Xlsx.ToMarkdown(pkg, wbPart, opts),
                Container.Bin => Render.Markdown.MarkdownRenderer.Render(Xlsb.Parse(pkg, wbPart, opts), opts),
                _ => throw NotAWorkbook(),
            };
        }
    }

    public static Document Parse(
        byte[] bytes, Package.Package? existingZip = null, ConvertOptions? options = null, BlockSink? sink = null)
    {
        var opts = options ?? ConvertOptions.Default;
        if (bytes.AsSpan().StartsWith(OleMagic))
        {
            existingZip?.Dispose();
            // An encrypted OOXML package is an OLE container carrying no BIFF
            // workbook stream, so it has to be named before the reader looks
            // for one.
            if (Package.Package.ProbeOle(bytes) is { Code: "encrypted" } e) throw e;
            return Xls.Parse(bytes, opts);
        }
        // Failing to open as a ZIP means not a workbook; a resource limit
        // tripped by a valid archive still propagates.
        Package.Package pkg;
        if (existingZip is not null)
        {
            pkg = existingZip;
        }
        else
        {
            try
            {
                pkg = Package.Package.Open(bytes);
            }
            catch (ConvertException e) when (e.Code == "malformed")
            {
                throw NotAWorkbook();
            }
        }
        using (pkg)
        {
            if (MainPart(pkg) is not { } wbPart) throw NotAWorkbook();
            return Classify(pkg, wbPart) switch
            {
                Container.Xml => Xlsx.Parse(pkg, wbPart, opts, sink),
                Container.Bin => Xlsb.Parse(pkg, wbPart, opts),
                _ => throw NotAWorkbook(),
            };
        }
    }

    private static ConvertException NotAWorkbook() =>
        ConvertException.Malformed("not a readable workbook container");

    private enum Container { Xml, Bin }

    /// The package's main part: the root relationship names it wherever it
    /// lives, so it decides ahead of the conventional locations, which a
    /// package may also contain as leftovers.
    private static string? MainPart(Package.Package pkg)
    {
        if (Relationships.ReadRels(pkg, "_rels/.rels").FirstOfType(RelType.OfficeDocument) is { } rel &&
            TryResolve("", rel.Target) is { } path)
            return path;
        foreach (string name in (string[])["xl/workbook.xml", "xl/workbook.bin"])
            if (pkg.HasPart(name)) return name;
        return null;
    }

    /// The container a main part belongs to, from its own bytes rather than
    /// its name: a SpreadsheetML workbook is XML, an xlsb one is a record
    /// stream.
    private static Container? Classify(Package.Package pkg, string part)
    {
        if (pkg.Part(part) is not { } bytes) return null;
        ReadOnlySpan<byte> body = bytes;
        if (body.StartsWith((byte[])[0xEF, 0xBB, 0xBF])) body = body[3..];
        // A UTF-16 part opens on its byte order mark rather than the tag.
        foreach (byte b in body)
        {
            if (b is 0x20 or 0x09 or 0x0A or 0x0D or 0x0C) continue;
            return b is (byte)'<' or 0xFF or 0xFE ? Container.Xml : Container.Bin;
        }
        return body.Length > 0 ? Container.Bin : null;
    }

    /// Package path resolution that degrades instead of throwing, for the
    /// call sites where an unresolvable reference just skips an item.
    internal static string? TryResolve(string basePart, string reference)
    {
        try
        {
            return PathResolver.Resolve(basePart, reference).Path;
        }
        catch (ConvertException e) when (!e.IsFatal)
        {
            return null;
        }
    }

    /// Float formatting at the 15 significant decimal digits a spreadsheet
    /// stores and displays. Shortest round-trip formatting past that surfaces
    /// the binary representation (3554.7000000000003); 15 digits still keeps
    /// small values like 0.0000004 exact.
    /// Decode an RK value, the packed number both binary containers use. Bit 0
    /// asks for a hundredth of the result; bit 1 selects an integer over the
    /// high 30 bits of a double.
    internal static double RkNumber(uint rk)
    {
        double value = (rk & 0x02) != 0
            ? (int)rk >> 2
            : BitConverter.Int64BitsToDouble((long)((ulong)(rk & 0xFFFF_FFFCu) << 32));
        return (rk & 0x01) != 0 ? value / 100.0 : value;
    }

    /// The literal an error code displays as, shared by both binary containers.
    internal static string? ErrorLiteral(byte code) => code switch
    {
        0x00 => "#NULL!",
        0x07 => "#DIV/0!",
        0x0F => "#VALUE!",
        0x17 => "#REF!",
        0x1D => "#NAME?",
        0x24 => "#NUM!",
        0x2A => "#N/A",
        0x2B => "#GETTING_DATA",
        _ => null,
    };

    internal static string FormatFloat(double f)
    {
        if (double.IsNaN(f)) return "NaN";
        if (double.IsPositiveInfinity(f)) return "inf";
        if (double.IsNegativeInfinity(f)) return "-inf";
        Span<char> buf = stackalloc char[32];
        double rounded = f.TryFormat(buf, out int written, "E14", CultureInfo.InvariantCulture) &&
            double.TryParse(buf[..written], NumberStyles.Float, CultureInfo.InvariantCulture, out double r)
            ? r
            : f;
        return Floats.Display(rounded);
    }

    /// Render a time-of-day serial (a fraction of a day) as hh:mm:ss.
    internal static string FormatTimeOfDay(double days)
    {
        ulong total = Saturate(days) % 86400;
        return $"{total / 3600:D2}:{total % 3600 / 60:D2}:{total % 60:D2}";
    }

    /// Render an Excel duration (stored in days) as [h]:mm:ss.
    internal static string FormatDurationDays(double days)
    {
        string sign = days < 0.0 ? "-" : "";
        ulong total = Saturate(days);
        return $"{sign}{total / 3600}:{total % 3600 / 60:D2}:{total % 60:D2}";
    }

    private static ulong Saturate(double days)
    {
        double secs = Math.Round(Math.Abs(days) * 86400.0, MidpointRounding.AwayFromZero);
        return secs >= 18446744073709551616.0 ? ulong.MaxValue : (ulong)secs;
    }
}
