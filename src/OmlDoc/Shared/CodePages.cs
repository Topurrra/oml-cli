using System.Text;

namespace OmlDoc.Shared;

/// Legacy code pages, decoded with U+FFFD for invalid sequences the way the
/// WHATWG encoding standard does. RTF charsets, DOC language ids and the BIFF
/// CODEPAGE record all resolve through here.
internal static class CodePages
{
    private static readonly Dictionary<int, Encoding> Cache = [];

    static CodePages()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        foreach (int cp in new[] { 874, 932, 936, 949, 950, 1250, 1251, 1252, 1253, 1254, 1255, 1256, 1257, 1258 })
            Cache[cp] = Encoding.GetEncoding(cp, EncoderFallback.ReplacementFallback, new DecoderReplacementFallback("�"));
    }

    public static Encoding Get(int codepage) =>
        Cache.TryGetValue(codepage, out var enc)
            ? enc
            : Encoding.GetEncoding(codepage, EncoderFallback.ReplacementFallback, new DecoderReplacementFallback("�"));

    /// The code pages a legacy document may name; anything else is 1252.
    public static Encoding CodepageEncoding(int cp) => cp switch
    {
        932 or 936 or 949 or 950 or 874 or 1250 or 1251 or 1253 or 1254 or 1255 or 1256 or 1257 or 1258 => Get(cp),
        _ => Get(1252),
    };
}
