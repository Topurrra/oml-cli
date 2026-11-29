namespace OmlDoc.Shared;

/// URI classification shared across frontends (EPUB hrefs, ODF hrefs and
/// image references, Word field targets).
public static class Uris
{
    /// True when s starts with an RFC 3986 scheme followed by ':'
    /// (scheme = ALPHA *( ALPHA / DIGIT / "+" / "-" / "." )). One-character
    /// schemes are valid.
    internal static bool HasScheme(string s)
    {
        int colon = s.IndexOf(':');
        if (colon < 0) return false;
        if (colon == 0 || !Str.IsAsciiAlphabetic(s[0])) return false;
        for (int i = 1; i < colon; i++)
        {
            char c = s[i];
            if (!Str.IsAsciiAlphanumeric(c) && c is not ('+' or '-' or '.')) return false;
        }
        return true;
    }

    /// True for Windows drive-letter paths (C:\..., C:/...). They parse as
    /// a one-letter scheme under RFC 3986, but in documents they are local
    /// file paths (legacy Word HYPERLINK fields), never URIs.
    internal static bool IsDrivePath(string s) =>
        s.Length >= 3 && Str.IsAsciiAlphabetic(s[0]) && s[1] == ':' && s[2] is '\\' or '/';

    /// True when s should be treated as an absolute URI with a scheme rather
    /// than a relative/package reference.
    public static bool IsAbsoluteUri(string s) => HasScheme(s) && !IsDrivePath(s);
}
