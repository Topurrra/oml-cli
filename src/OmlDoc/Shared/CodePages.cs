using System.Collections.Concurrent;
using System.Text;

namespace OmlDoc.Shared;

/// Legacy code pages, decoded with U+FFFD for invalid sequences the way the
/// WHATWG encoding standard does. RTF charsets, DOC language ids and the BIFF
/// CODEPAGE record all resolve through here.
internal static class CodePages
{
    private static readonly ConcurrentDictionary<int, Encoding> Cache = new();
    private static readonly Lock RegisterLock = new();
    private static volatile bool _registered;
    private static Encoding? _win1252;

    public static void EnsureRegistered()
    {
        if (_registered) return;
        lock (RegisterLock)
        {
            if (_registered) return;
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            _registered = true;
        }
    }

    public static Encoding Win1252 => _win1252 ??= Get(1252);

    public static Encoding Get(int codepage) =>
        Cache.GetOrAdd(codepage, static cp =>
        {
            EnsureRegistered();
            return Encoding.GetEncoding(
                cp, EncoderFallback.ReplacementFallback, new DecoderReplacementFallback("\uFFFD"));
        });

    /// The code pages a legacy document may name; anything else is 1252.
    public static Encoding CodepageEncoding(int cp) => cp switch
    {
        932 or 936 or 949 or 950 or 874 or 1250 or 1251 or 1253 or 1254 or 1255 or 1256 or 1257 or 1258 => Get(cp),
        _ => Get(1252),
    };
}
