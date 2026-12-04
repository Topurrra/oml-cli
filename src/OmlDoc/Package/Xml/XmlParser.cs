using System.Buffers;
using System.Globalization;
using System.Text;

namespace OmlDoc.Package.Xml;

/// Namespace-aware XML parser producing a synthetic root element. Honors BOMs
/// and encoding declarations, enforces depth/node caps, repairs unclosed or
/// mismatched tags (logged, never silent), normalizes OOXML Strict URIs, and
/// resolves mc:Choice/@Requires prefixes in their lexical scope.
public static class XmlParser
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly SearchValues<char> TagStopChars = SearchValues.Create(" \t\r\n>/");
    private static readonly SearchValues<char> AttrNameStopChars = SearchValues.Create(" \t\r\n=>/");
    private static readonly SearchValues<char> AttrValStopChars = SearchValues.Create(" \t\r\n>/");
    private static readonly SearchValues<char> AttrSpecialChars = SearchValues.Create("\t\n\r&");
    private const string OoxmlStrictPrefix = "http://purl.oclc.org/ooxml/";

    /// ISO/IEC 29500 Strict URIs are the Transitional ones re-rooted under
    /// http://purl.oclc.org/ooxml/ with the 2006 segment dropped.
    public static string? NormalizeOoxmlUri(string uri)
    {
        if (!uri.StartsWith(OoxmlStrictPrefix, StringComparison.Ordinal)) return null;
        var rest = uri.AsSpan(OoxmlStrictPrefix.Length);
        int slash = rest.IndexOf('/');
        if (slash < 0) return null;
        return string.Concat("http://schemas.openxmlformats.org/", rest[..slash], "/2006/", rest[(slash + 1)..]);
    }

    private static string? NormalizeOoxmlUriSpan(ReadOnlySpan<char> uri)
    {
        if (!uri.StartsWith(OoxmlStrictPrefix, StringComparison.Ordinal)) return null;
        var rest = uri[OoxmlStrictPrefix.Length..];
        int slash = rest.IndexOf('/');
        if (slash < 0) return null;
        return string.Concat("http://schemas.openxmlformats.org/", rest[..slash], "/2006/", rest[(slash + 1)..]);
    }

    private readonly record struct RawAttrSpan(int NameStart, int NameLen, int ValStart, int ValLen, bool HasVal);

    public static XmlElement ParseXml(byte[] bytes)
    {
        string text = Transcode(bytes);
        ReadOnlySpan<char> span = text.AsSpan();
        var root = new XmlElement();
        var stack = new List<XmlElement>(32);
        var scopes = new List<Scope>(32);
        var rawAttrs = new List<RawAttrSpan>(8);

        var namePool = new Dictionary<string, string>(64, StringComparer.Ordinal);
        var nameLookup = namePool.GetAlternateLookup<ReadOnlySpan<char>>();
        var smallAttrPool = new Dictionary<string, string>(64, StringComparer.Ordinal);
        var smallAttrLookup = smallAttrPool.GetAlternateLookup<ReadOnlySpan<char>>();

        string InternName(ReadOnlySpan<char> s)
        {
            if (s.IsEmpty) return "";
            if (!nameLookup.TryGetValue(s, out string? existing))
            {
                existing = s.ToString();
                namePool[existing] = existing;
            }
            return existing;
        }

        string InternAttrVal(ReadOnlySpan<char> s, string attrLocal)
        {
            if (s.IsEmpty) return "";
            if (s.Length <= 16 && (attrLocal is "t" or "s" or "type" or "val" || smallAttrPool.Count < 512))
            {
                if (!smallAttrLookup.TryGetValue(s, out string? existing))
                {
                    existing = s.ToString();
                    if (smallAttrPool.Count < 1024) smallAttrPool[existing] = existing;
                }
                return existing;
            }
            return s.ToString();
        }

        int nodes = 0;
        bool recovered = false;
        int i = 0;
        int n = text.Length;

        while (i < n)
        {
            char c = text[i];
            if (c != '<')
            {
                i = ReadTextFast(text, span, i, ref nodes, out string textVal);
                if (textVal.Length > 0)
                {
                    var parent = stack.Count > 0 ? stack[^1] : root;
                    if (parent.Children.Count > 0 && parent.Children[^1] is XmlText prev) prev.Value += textVal;
                    else parent.Children.Add(new XmlText(textVal));
                }
                continue;
            }

            ReadOnlySpan<char> rem = span[i..];
            if (rem.StartsWith("<!--", StringComparison.Ordinal))
            {
                int relEnd = rem[4..].IndexOf("-->", StringComparison.Ordinal);
                i = relEnd < 0 ? n : i + 4 + relEnd + 3;
                continue;
            }
            if (rem.StartsWith("<?", StringComparison.Ordinal))
            {
                int relEnd = rem[2..].IndexOf("?>", StringComparison.Ordinal);
                i = relEnd < 0 ? n : i + 2 + relEnd + 2;
                continue;
            }
            if (rem.StartsWith("<![CDATA[", StringComparison.Ordinal))
            {
                int start = i + 9;
                int relEnd = span[start..].IndexOf("]]>", StringComparison.Ordinal);
                string content = relEnd < 0 ? text[start..] : text.Substring(start, relEnd);
                BumpNodes(ref nodes);
                var parent = stack.Count > 0 ? stack[^1] : root;
                if (parent.Children.Count > 0 && parent.Children[^1] is XmlText prev) prev.Value += content;
                else parent.Children.Add(new XmlText(content));
                i = relEnd < 0 ? n : start + relEnd + 3;
                continue;
            }
            if (rem.StartsWith("<!", StringComparison.Ordinal))
            {
                i = SkipDeclaration(text, i);
                continue;
            }
            if (rem.StartsWith("</", StringComparison.Ordinal))
            {
                int j = i + 2;
                int nameStart = j;
                while (j < n && !char.IsWhiteSpace(text[j]) && text[j] != '>') j++;
                ReadOnlySpan<char> closeName = span.Slice(nameStart, j - nameStart);
                while (j < n && text[j] != '>') j++;
                i = j < n ? j + 1 : n;
                int colon = closeName.IndexOf(':');
                ReadOnlySpan<char> localSpan = colon < 0 ? closeName : closeName[(colon + 1)..];
                if (stack.Count > 0)
                {
                    var closed = stack[^1];
                    stack.RemoveAt(stack.Count - 1);
                    scopes.RemoveAt(scopes.Count - 1);
                    if (!localSpan.Equals(closed.Local.AsSpan(), StringComparison.Ordinal)) recovered = true;
                    var parent = stack.Count > 0 ? stack[^1] : root;
                    parent.Children.Add(closed);
                }
                else
                {
                    recovered = true;
                }
                continue;
            }

            // Start or empty tag.
            int k = i + 1;
            int tagNameStart = k;
            int relTagStop = k < n ? span[k..].IndexOfAny(TagStopChars) : -1;
            k = relTagStop < 0 ? n : k + relTagStop;
            if (k < n && char.IsWhiteSpace(span[k]) && span[k] is not (' ' or '\t' or '\r' or '\n'))
            {
                // Unicode whitespace fallback edge case
            }
            else if (k < n && !char.IsWhiteSpace(span[k]) && span[k] != '>' && span[k] != '/')
            {
                while (k < n && !char.IsWhiteSpace(text[k]) && text[k] != '>' && text[k] != '/') k++;
            }
            int tagNameLen = k - tagNameStart;
            if (tagNameLen == 0)
            {
                BumpNodes(ref nodes);
                var parent = stack.Count > 0 ? stack[^1] : root;
                if (parent.Children.Count > 0 && parent.Children[^1] is XmlText prev) prev.Value += "<";
                else parent.Children.Add(new XmlText("<"));
                i++;
                continue;
            }
            ReadOnlySpan<char> tagSpan = span.Slice(tagNameStart, tagNameLen);

            rawAttrs.Clear();
            bool selfClosing = false;
            bool hasXmlns = false;
            while (k < n)
            {
                while (k < n && char.IsWhiteSpace(text[k])) k++;
                if (k >= n) break;
                if (text[k] == '>') { k++; break; }
                if (text[k] == '/')
                {
                    selfClosing = true;
                    k++;
                    while (k < n && text[k] != '>') k++;
                    if (k < n) k++;
                    break;
                }
                int attrStart = k;
                int relAttrStop = span[k..].IndexOfAny(AttrNameStopChars);
                k = relAttrStop < 0 ? n : k + relAttrStop;
                while (k < n && !char.IsWhiteSpace(text[k]) && text[k] != '=' && text[k] != '>' && text[k] != '/') k++;
                int attrLen = k - attrStart;

                while (k < n && char.IsWhiteSpace(text[k])) k++;
                int valStart = 0, valLen = 0;
                bool hasVal = false;
                if (k < n && text[k] == '=')
                {
                    hasVal = true;
                    k++;
                    while (k < n && char.IsWhiteSpace(text[k])) k++;
                    if (k < n && (text[k] == '"' || text[k] == '\''))
                    {
                        char quote = text[k];
                        k++;
                        valStart = k;
                        int relQuote = k < n ? span[k..].IndexOf(quote) : -1;
                        k = relQuote < 0 ? n : k + relQuote;
                        valLen = k - valStart;
                        if (k < n) k++;
                    }
                    else
                    {
                        valStart = k;
                        int relValStop = k < n ? span[k..].IndexOfAny(AttrValStopChars) : -1;
                        k = relValStop < 0 ? n : k + relValStop;
                        while (k < n && !char.IsWhiteSpace(text[k]) && text[k] != '>' && text[k] != '/') k++;
                        valLen = k - valStart;
                    }
                }
                if (attrLen != 0)
                {
                    ReadOnlySpan<char> aName = span.Slice(attrStart, attrLen);
                    if (aName.Equals("xmlns", StringComparison.Ordinal) || aName.StartsWith("xmlns:", StringComparison.Ordinal))
                        hasXmlns = true;
                    rawAttrs.Add(new RawAttrSpan(attrStart, attrLen, valStart, valLen, hasVal));
                }
            }
            i = k;

            if (!selfClosing && stack.Count >= Limits.MaxXmlDepth)
                throw ConvertException.ResourceLimit("max_xml_depth", $"element nesting exceeds {Limits.MaxXmlDepth}");

            Scope? parentScope = scopes.Count > 0 ? scopes[^1] : null;
            Scope? scope;
            if (hasXmlns)
            {
                scope = new Scope(parentScope);
                for (int aIdx = 0; aIdx < rawAttrs.Count; aIdx++)
                {
                    var ra = rawAttrs[aIdx];
                    ReadOnlySpan<char> aName = span.Slice(ra.NameStart, ra.NameLen);
                    bool isDefault = aName.Equals("xmlns", StringComparison.Ordinal);
                    bool isPrefixed = !isDefault && aName.StartsWith("xmlns:", StringComparison.Ordinal);
                    if (!isDefault && !isPrefixed) continue;

                    string? uri = null;
                    if (ra.HasVal && ra.ValLen > 0)
                    {
                        ReadOnlySpan<char> vSpan = span.Slice(ra.ValStart, ra.ValLen);
                        string? normUri = NormalizeOoxmlUriSpan(vSpan);
                        uri = normUri ?? InternName(vSpan);
                    }
                    if (isDefault) scope.Default = uri;
                    else if (aName.Length > 6) scope.Set(InternName(aName[6..]), uri);
                }
            }
            else
            {
                scope = parentScope;
            }
            if (scope is not null) scopes.Add(scope);
            else scopes.Add(Scope.Empty);

            Scope activeScope = scopes[^1];
            BumpNodes(ref nodes);

            int tagColon = tagSpan.IndexOf(':');
            string? elemNs = tagColon < 0
                ? activeScope.Default
                : ResolvePrefix(tagSpan[..tagColon], activeScope);
            string elemLocal = InternName(tagColon < 0 ? tagSpan : tagSpan[(tagColon + 1)..]);

            int realAttrCount = rawAttrs.Count;
            var elem = new XmlElement
            {
                Ns = elemNs,
                Local = elemLocal,
                Attrs = realAttrCount > 0 ? new List<XmlAttr>(realAttrCount) : [],
            };

            for (int aIdx = 0; aIdx < realAttrCount; aIdx++)
            {
                var ra = rawAttrs[aIdx];
                ReadOnlySpan<char> aName = span.Slice(ra.NameStart, ra.NameLen);
                if (aName.Equals("xmlns", StringComparison.Ordinal) || aName.StartsWith("xmlns:", StringComparison.Ordinal))
                    continue;
                if (!ra.HasVal)
                {
                    Log.Debug($"dropping undecodable attribute: {aName.ToString()} has no value");
                    continue;
                }

                int aColon = aName.IndexOf(':');
                string? aNs = aColon < 0 ? null : ResolvePrefix(aName[..aColon], activeScope);
                string aLocal = InternName(aColon < 0 ? aName : aName[(aColon + 1)..]);
                ReadOnlySpan<char> vSpan = span.Slice(ra.ValStart, ra.ValLen);
                string aVal = vSpan.IndexOfAny(AttrSpecialChars) < 0
                    ? InternAttrVal(vSpan, aLocal)
                    : NormalizeAttrValue(vSpan);
                elem.Attrs.Add(new XmlAttr(aNs, aLocal, aVal));
            }

            if (elemLocal == "Choice" && elemNs == Ns.Mc)
            {
                var requires = elem.Attrs.Find(static a => a.Local == "Requires");
                if (requires is not null)
                {
                    var resolved = new List<string>();
                    foreach (var prefix in requires.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string? uri = prefix == "xml" ? Ns.Xml : activeScope.Lookup(prefix.AsSpan());
                        resolved.Add(uri is null ? prefix : NormalizeOoxmlUri(uri) ?? uri);
                    }
                    requires.Value = string.Join(" ", resolved);
                }
            }

            if (selfClosing)
            {
                scopes.RemoveAt(scopes.Count - 1);
                var parent = stack.Count > 0 ? stack[^1] : root;
                parent.Children.Add(elem);
            }
            else
            {
                stack.Add(elem);
            }
        }

        if (stack.Count > 0)
        {
            recovered = true;
            while (stack.Count > 0)
            {
                var elem = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                scopes.RemoveAt(scopes.Count - 1);
                var parent = stack.Count > 0 ? stack[^1] : root;
                parent.Children.Add(elem);
            }
        }
        if (recovered) Log.Warn("recovered malformed xml (unclosed or mismatched elements)");
        return root;
    }

    private static void BumpNodes(ref int nodes)
    {
        nodes++;
        if (nodes > Limits.MaxXmlNodes)
            throw ConvertException.ResourceLimit("max_xml_nodes", $"part exceeds {Limits.MaxXmlNodes} xml nodes");
    }

    /// Read a text run up to the next '<', resolving entity references.
    /// Returns the index just past the run.
    private static int ReadTextFast(string text, ReadOnlySpan<char> span, int start, ref int nodes, out string result)
    {
        ReadOnlySpan<char> tail = span[start..];
        int relLt = tail.IndexOf('<');
        int len = relLt < 0 ? tail.Length : relLt;
        ReadOnlySpan<char> runSpan = tail[..len];
        int relAmp = runSpan.IndexOf('&');
        if (relAmp < 0)
        {
            if (len == 0)
            {
                result = "";
                return start;
            }
            BumpNodes(ref nodes);
            result = text.Substring(start, len);
            return start + len;
        }

        int end = start + len;
        var sb = new StringBuilder(len);
        int segStart = start;
        bool any = false;
        int i = start + relAmp;

        while (i < end)
        {
            if (span[i] == '&')
            {
                int relSemi = span.Slice(i + 1, end - (i + 1)).IndexOf(';');
                int semi = relSemi < 0 ? -1 : i + 1 + relSemi;
                if (semi > 0 && IsEntityName(span, i + 1, semi))
                {
                    if (i > segStart)
                    {
                        BumpNodes(ref nodes);
                        sb.Append(span.Slice(segStart, i - segStart));
                        any = true;
                    }
                    ReadOnlySpan<char> entName = span.Slice(i + 1, semi - (i + 1));
                    BumpNodes(ref nodes);
                    if (ResolveEntity(entName) is { } resolved)
                    {
                        sb.Append(resolved);
                    }
                    else
                    {
                        sb.Append('&').Append(entName).Append(';');
                    }
                    any = true;
                    i = semi + 1;
                    segStart = i;
                    continue;
                }
            }
            i++;
        }
        if (end > segStart)
        {
            BumpNodes(ref nodes);
            sb.Append(span.Slice(segStart, end - segStart));
            any = true;
        }
        result = any ? sb.ToString() : "";
        return end;
    }

    private static bool IsEntityName(ReadOnlySpan<char> text, int start, int end)
    {
        if (end == start) return false;
        for (int i = start; i < end; i++)
        {
            char c = text[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c == '#')) return false;
        }
        return true;
    }

    /// XML 1.0 attribute-value normalization: literal tab/newline/CR become
    /// spaces (CRLF is one); character references keep their original value.
    private static string NormalizeAttrValue(ReadOnlySpan<char> raw)
    {
        var sb = new StringBuilder(raw.Length);
        int i = 0;
        while (i < raw.Length)
        {
            char c = raw[i];
            switch (c)
            {
                case '\t':
                case '\n':
                    sb.Append(' ');
                    i++;
                    break;
                case '\r':
                    sb.Append(' ');
                    i++;
                    if (i < raw.Length && raw[i] == '\n') i++;
                    break;
                case '&':
                {
                    int relSemi = raw[(i + 1)..].IndexOf(';');
                    int semi = relSemi < 0 ? -1 : i + 1 + relSemi;
                    if (semi > 0 && IsEntityName(raw, i + 1, semi))
                    {
                        string? resolved = ResolveEntity(raw.Slice(i + 1, semi - (i + 1)));
                        if (resolved is not null)
                        {
                            sb.Append(resolved);
                            i = semi + 1;
                            break;
                        }
                    }
                    sb.Append(c);
                    i++;
                    break;
                }
                default:
                    sb.Append(c);
                    i++;
                    break;
            }
        }
        return sb.ToString();
    }

    private static string? ResolveEntity(ReadOnlySpan<char> name)
    {
        if (!name.IsEmpty && name[0] == '#')
        {
            ReadOnlySpan<char> num = name[1..];
            uint code;
            if (!num.IsEmpty && (num[0] == 'x' || num[0] == 'X'))
            {
                if (!uint.TryParse(num[1..], NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out code)) return null;
            }
            else if (!uint.TryParse(num, NumberStyles.Integer,
                         CultureInfo.InvariantCulture, out code))
            {
                return null;
            }
            if (code > 0x10FFFF || (code >= 0xD800 && code <= 0xDFFF)) return null;
            return char.ConvertFromUtf32((int)code);
        }
        return name switch
        {
            "amp" => "&",
            "lt" => "<",
            "gt" => ">",
            "apos" => "'",
            "quot" => "\"",
            "nbsp" => "\u00a0",
            "shy" => "\u00ad",
            "mdash" => "\u2014",
            "ndash" => "\u2013",
            "lsquo" => "\u2018",
            "rsquo" => "\u2019",
            "ldquo" => "\u201c",
            "rdquo" => "\u201d",
            "hellip" => "\u2026",
            "copy" => "\u00a9",
            "reg" => "\u00ae",
            "trade" => "\u2122",
            "deg" => "\u00b0",
            "middot" => "\u00b7",
            "bull" => "\u2022",
            "sect" => "\u00a7",
            "para" => "\u00b6",
            "laquo" => "\u00ab",
            "raquo" => "\u00bb",
            "times" => "\u00d7",
            "divide" => "\u00f7",
            "plusmn" => "\u00b1",
            "frac12" => "\u00bd",
            "frac14" => "\u00bc",
            "eacute" => "\u00e9",
            "egrave" => "\u00e8",
            "agrave" => "\u00e0",
            "ccedil" => "\u00e7",
            "uuml" => "\u00fc",
            "ouml" => "\u00f6",
            "auml" => "\u00e4",
            "szlig" => "\u00df",
            "aring" => "\u00e5",
            "oslash" => "\u00f8",
            "aelig" => "\u00e6",
            "euro" => "\u20ac",
            "pound" => "\u00a3",
            "yen" => "\u00a5",
            "cent" => "\u00a2",
            _ => null,
        };
    }

    private static string? ResolvePrefix(ReadOnlySpan<char> prefix, Scope scope)
    {
        if (prefix.Equals("xml", StringComparison.Ordinal)) return Ns.Xml;
        if (prefix.Equals("xmlns", StringComparison.Ordinal)) return "http://www.w3.org/2000/xmlns/";
        return scope.Lookup(prefix);
    }

    /// Skip a <!DOCTYPE ...> (or other <! declaration), honoring an internal
    /// subset in brackets and quoted strings within it.
    private static int SkipDeclaration(string text, int start)
    {
        int i = start + 2;
        int depth = 0;
        char quote = '\0';
        while (i < text.Length)
        {
            char c = text[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
            }
            else if (c == '"' || c == '\'')
            {
                if (depth > 0) quote = c;
            }
            else if (c == '[') depth++;
            else if (c == ']') depth--;
            else if (c == '>' && depth <= 0) return i + 1;
            i++;
        }
        return text.Length;
    }

    /// Transcode to a .NET string based on BOM or encoding declaration.
    private static string Transcode(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        int headLen = Math.Min(bytes.Length, 200);
        string? label = null;
        try
        {
            string head = StrictUtf8.GetString(bytes, 0, headLen);
            label = DeclaredEncoding(head);
        }
        catch (DecoderFallbackException)
        {
        }
        if (label is not null)
        {
            var enc = LookupEncoding(label);
            if (enc is not null && enc != Encoding.UTF8)
                return enc.GetString(bytes);
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private static string? DeclaredEncoding(string head)
    {
        int idx = head.IndexOf("encoding", StringComparison.Ordinal);
        if (idx < 0) return null;
        var rest = head[(idx + "encoding".Length)..].TrimStart();
        if (rest.Length == 0 || rest[0] != '=') return null;
        rest = rest[1..].TrimStart();
        if (rest.Length == 0 || (rest[0] != '"' && rest[0] != '\'')) return null;
        char quote = rest[0];
        rest = rest[1..];
        int end = rest.IndexOf(quote);
        return end < 0 ? null : rest[..end];
    }

    private static Encoding? LookupEncoding(string label)
    {
        string normalized = label.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "latin1":
            case "l1":
            case "iso-8859-1":
            case "iso8859-1":
            case "iso_8859-1":
            case "cp819":
            case "ibm819":
            case "ascii":
            case "us-ascii":
            case "ansi_x3.4-1968":
                Shared.CodePages.EnsureRegistered();
                return Encoding.GetEncoding("windows-1252");
            case "utf-16":
            case "utf-16le":
            case "unicode":
            case "ucs-2":
                return Encoding.Unicode;
            case "utf-16be":
                return Encoding.BigEndianUnicode;
        }
        try
        {
            Shared.CodePages.EnsureRegistered();
            return Encoding.GetEncoding(normalized);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// Lexical namespace scope: prefix bindings plus the default namespace.
    private sealed class Scope
    {
        public static readonly Scope Empty = new(null);

        private readonly Scope? _parent;
        private Dictionary<string, string?>? _prefixes;
        private Dictionary<string, string?>.AlternateLookup<ReadOnlySpan<char>> _prefixLookup;
        public string? Default;

        public Scope(Scope? parent)
        {
            _parent = parent;
            Default = parent?.Default;
        }

        public void Set(string prefix, string? uri)
        {
            if (_prefixes is null)
            {
                _prefixes = new Dictionary<string, string?>(StringComparer.Ordinal);
                _prefixLookup = _prefixes.GetAlternateLookup<ReadOnlySpan<char>>();
            }
            _prefixes[prefix] = uri;
        }

        public string? Lookup(ReadOnlySpan<char> prefix)
        {
            var s = this;
            while (s is not null)
            {
                if (s._prefixes is not null && s._prefixLookup.TryGetValue(prefix, out var uri))
                    return uri;
                s = s._parent;
            }
            return null;
        }
    }
}
