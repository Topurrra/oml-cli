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
    Tsv,
    Html,
    Eml,
    Msg,
    Markdown,
    Text,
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
        "docx" or "docm" or "dotx" or "dotm" => Format.Docx,
        "odt" or "ott" => Format.Odt,
        "pdf" => Format.Pdf,
        "pptx" or "pptm" or "ppsx" or "ppsm" or "potx" or "potm" => Format.Pptx,
        "ppt" or "pps" or "pot" => Format.Ppt,
        "rtf" => Format.Rtf,
        "epub" => Format.Epub,
        "xlsx" or "xlsm" or "xlsb" or "xls" or "xltx" or "xltm" => Format.Excel,
        "ods" or "ots" => Format.Ods,
        "odp" or "otp" => Format.Odp,
        "csv" => Format.Csv,
        "tsv" => Format.Tsv,
        "html" or "htm" => Format.Html,
        "eml" => Format.Eml,
        "msg" => Format.Msg,
        "md" or "markdown" => Format.Markdown,
        "txt" => Format.Text,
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
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] is >= 'A' and <= 'Z')
            {
                return string.Create(s.Length, s, static (dst, src) =>
                {
                    for (int j = 0; j < src.Length; j++)
                    {
                        char c = src[j];
                        dst[j] = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
                    }
                });
            }
        }
        return s;
    }
}
