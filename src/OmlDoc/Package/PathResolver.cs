using System.Text;

namespace OmlDoc.Package;

/// A resolved package target: normalized archive path plus optional fragment.
internal readonly record struct Target(string Path, string? Fragment);

/// Package target resolution per OPC/EPUB URI semantics. Fragment and query
/// split off first; each path segment is percent-decoded after segmentation.
/// A segment whose decoded form would introduce structure is rejected.
internal static class PathResolver
{
    public static Target Resolve(string basePart, string reference)
    {
        string? fragment = null;
        int hash = reference.IndexOf('#');
        if (hash >= 0)
        {
            fragment = DecodeComponent(reference[(hash + 1)..]);
            reference = reference[..hash];
        }
        int query = reference.IndexOf('?');
        if (query >= 0) reference = reference[..query];
        if (reference.Length == 0) return new Target(basePart, fragment);

        var segments = new List<string>();
        if (!reference.StartsWith('/'))
        {
            int slash = basePart.LastIndexOf('/');
            if (slash >= 0)
            {
                foreach (var s in basePart[..slash].Split('/'))
                    if (s.Length != 0) segments.Add(s);
            }
        }
        foreach (var raw in reference.Split('/'))
        {
            if (raw is "" or ".") continue;
            if (raw == "..")
            {
                // Dot segments clamp at the package root (OPC behavior).
                if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
                continue;
            }
            string decoded = DecodeComponent(raw);
            if (decoded.Contains('/') || decoded.Contains('\\'))
                throw ConvertException.Malformed(
                    $"percent-encoded separator in package reference segment {DebugQuote(raw)}");
            if (decoded is "." or "..")
                throw ConvertException.Malformed(
                    $"percent-encoded traversal in package reference segment {DebugQuote(raw)}");
            segments.Add(decoded);
        }
        return new Target(string.Join("/", segments), fragment);
    }

    public static string DecodeFragment(string fragment) => DecodeComponent(fragment);

    /// Percent-decode one URI component. Infallible: a '%' not followed by
    /// two hex digits passes through literally; non-UTF-8 bytes degrade lossily.
    private static string DecodeComponent(string component)
    {
        var bytes = Encoding.UTF8.GetBytes(component);
        var outBytes = new List<byte>(bytes.Length);
        int i = 0;
        while (i < bytes.Length)
        {
            if (bytes[i] == (byte)'%' && i + 2 < bytes.Length
                && IsHex(bytes[i + 1]) && IsHex(bytes[i + 2]))
            {
                outBytes.Add((byte)((HexVal(bytes[i + 1]) << 4) | HexVal(bytes[i + 2])));
                i += 3;
                continue;
            }
            outBytes.Add(bytes[i]);
            i++;
        }
        return Encoding.UTF8.GetString(outBytes.ToArray());
    }

    private static bool IsHex(byte b) =>
        b is (>= (byte)'0' and <= (byte)'9') or (>= (byte)'a' and <= (byte)'f') or (>= (byte)'A' and <= (byte)'F');

    private static int HexVal(byte b) => b <= (byte)'9' ? b - '0' : (char.ToLowerInvariant((char)b) - 'a' + 10);

    /// Rust {:?} formatting for &str, so error messages match byte-for-byte.
    internal static string DebugQuote(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                default:
                    if (c < 0x20 || c == 0x7f)
                        sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"\\u{{{(int)c:x}}}");
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}
