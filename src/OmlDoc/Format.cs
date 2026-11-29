using OmlDoc.Formats;

namespace OmlDoc;

/// Input format. Selects the parser; container variants that share a parser
/// (docm, xlsm, ...) map onto these via detection or extension.
public enum Format
{
    Doc,
    Docx,
    Odt,
    Pdf,
    Ppt,
    Pptx,
    Rtf,
    Epub,
    Excel,
    Ods,
    Odp,
    Csv,
}

public static class FormatInfo
{
    /// Detect the format from the content itself. Plain-text formats (CSV)
    /// carry no signature and return null; so does anything unrecognized.
    public static Format? FromBytes(byte[] bytes) => Detect.FromBytes(bytes);

    /// The format a bare extension names (no leading dot), case-insensitively.
    public static Format? FromExtension(string ext) => ext.ToLowerAscii() switch
    {
        "doc" => Format.Doc,
        "docx" or "docm" => Format.Docx,
        "odt" => Format.Odt,
        "pdf" => Format.Pdf,
        "pptx" or "pptm" or "ppsx" or "ppsm" => Format.Pptx,
        "ppt" or "pps" or "pot" => Format.Ppt,
        "rtf" => Format.Rtf,
        "epub" => Format.Epub,
        "xlsx" or "xlsm" or "xlsb" or "xls" => Format.Excel,
        "ods" => Format.Ods,
        "odp" => Format.Odp,
        "csv" => Format.Csv,
        _ => null,
    };

    /// The format a path's extension names; null when absent/unrecognized.
    public static Format? FromPath(string path)
    {
        var ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) return null;
        return FromExtension(ext[1..]);
    }

    private static string ToLowerAscii(this string s)
    {
        var chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (chars[i] is >= 'A' and <= 'Z') chars[i] = (char)(chars[i] + 32);
        }
        return new string(chars);
    }
}
