using System.Text;

namespace OmlDoc.Package.Xml;

/// Namespace-aware XML parser producing a synthetic root element. Honors BOMs
/// and encoding declarations, enforces depth/node caps, repairs unclosed or
/// mismatched tags (logged, never silent), normalizes OOXML Strict URIs, and
/// resolves mc:Choice/@Requires prefixes in their lexical scope.
public static class XmlParser
{
    static XmlParser() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// ISO/IEC 29500 Strict URIs are the Transitional ones re-rooted under
    /// http://purl.oclc.org/ooxml/ with the 2006 segment dropped.
    public static string? NormalizeOoxmlUri(string uri)
    {
        const string prefix = "http://purl.oclc.org/ooxml/";
        if (!uri.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = uri[prefix.Length..];
        int slash = rest.IndexOf('/');
        if (slash < 0) return null;
        return $"http://schemas.openxmlformats.org/{rest[..slash]}/2006/{rest[(slash + 1)..]}";
    }

    public static XmlElement ParseXml(byte[] bytes)
    {
        string text = Transcode(bytes);
        var root = new XmlElement();
        var stack = new List<XmlElement>();
        var scopes = new List<Scope>();
        int nodes = 0;
        bool recovered = false;
        int i = 0;

        void BumpNodes()
        {
            nodes++;
            if (nodes > Limits.MaxXmlNodes)
                throw ConvertException.ResourceLimit("max_xml_nodes", $"part exceeds {Limits.MaxXmlNodes} xml nodes");
        }

        void Attach(XmlNode node)
        {
            var parent = stack.Count > 0 ? stack[^1] : root;
            parent.Children.Add(node);
        }

        void PushText(string s)
        {
            var parent = stack.Count > 0 ? stack[^1] : root;
            if (parent.Children.Count > 0 && parent.Children[^1] is XmlText prev) prev.Value += s;
            else parent.Children.Add(new XmlText(s));
        }

        bool At(string marker) =>
            i + marker.Length <= text.Length &&
            string.CompareOrdinal(text, i, marker, 0, marker.Length) == 0;

        while (i < text.Length)
        {
            char c = text[i];
            if (c != '<')
            {
                i = ReadText(text, i, BumpNodes, PushText);
                continue;
            }
            if (At("<!--"))
            {
                int end = text.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 3;
                continue;
            }
            if (At("<?"))
            {
                int end = text.IndexOf("?>", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
                continue;
            }
            if (At("<![CDATA["))
            {
                int start = i + 9;
                int end = text.IndexOf("]]>", start, StringComparison.Ordinal);
                string content = end < 0 ? text[start..] : text[start..end];
                BumpNodes();
                PushText(content);
                i = end < 0 ? text.Length : end + 3;
                continue;
            }
            if (At("<!"))
            {
                i = SkipDeclaration(text, i);
                continue;
            }
            if (At("</"))
            {
                int j = i + 2;
                int nameStart = j;
                while (j < text.Length && !char.IsWhiteSpace(text[j]) && text[j] != '>') j++;
                string name = text[nameStart..j];
                while (j < text.Length && text[j] != '>') j++;
                i = j < text.Length ? j + 1 : text.Length;
                string local = LocalName(name);
                if (stack.Count > 0)
                {
                    var closed = stack[^1];
                    stack.RemoveAt(stack.Count - 1);
                    scopes.RemoveAt(scopes.Count - 1);
                    if (closed.Local != local) recovered = true;
                    Attach(closed);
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
            while (k < text.Length && !char.IsWhiteSpace(text[k]) && text[k] != '>' && text[k] != '/') k++;
            string tagName = text[tagNameStart..k];
            if (tagName.Length == 0)
            {
                // Stray '<' with no name: treat as text.
                BumpNodes();
                PushText("<");
                i++;
                continue;
            }
            var rawAttrs = new List<(string Name, string? Value)>();
            bool selfClosing = false;
            while (k < text.Length)
            {
                while (k < text.Length && char.IsWhiteSpace(text[k])) k++;
                if (k >= text.Length) break;
                if (text[k] == '>') { k++; break; }
                if (text[k] == '/')
                {
                    selfClosing = true;
                    k++;
                    while (k < text.Length && text[k] != '>') k++;
                    if (k < text.Length) k++;
                    break;
                }
                int attrStart = k;
                while (k < text.Length && !char.IsWhiteSpace(text[k]) && text[k] != '=' && text[k] != '>' && text[k] != '/') k++;
                string attrName = text[attrStart..k];
                while (k < text.Length && char.IsWhiteSpace(text[k])) k++;
                string? attrValue = null;
                if (k < text.Length && text[k] == '=')
                {
                    k++;
                    while (k < text.Length && char.IsWhiteSpace(text[k])) k++;
                    if (k < text.Length && (text[k] == '"' || text[k] == '\''))
                    {
                        char quote = text[k];
                        k++;
                        int valStart = k;
                        while (k < text.Length && text[k] != quote) k++;
                        attrValue = text[valStart..k];
                        if (k < text.Length) k++;
                    }
                    else
                    {
                        int valStart = k;
                        while (k < text.Length && !char.IsWhiteSpace(text[k]) && text[k] != '>' && text[k] != '/') k++;
                        attrValue = text[valStart..k];
                    }
                }
                if (attrName.Length != 0) rawAttrs.Add((attrName, attrValue));
            }
            i = k;

            if (!selfClosing && stack.Count >= Limits.MaxXmlDepth)
                throw ConvertException.ResourceLimit("max_xml_depth", $"element nesting exceeds {Limits.MaxXmlDepth}");

            var scope = new Scope(scopes.Count > 0 ? scopes[^1] : null);
            foreach (var (name, value) in rawAttrs)
            {
                string? uri = value is { Length: > 0 } ? NormalizeOoxmlUri(value) ?? value : null;
                if (name == "xmlns") scope.Default = uri;
                else if (name.StartsWith("xmlns:", StringComparison.Ordinal))
                {
                    string prefix = name[6..];
                    if (prefix.Length != 0) scope.Set(prefix, uri);
                }
            }
            scopes.Add(scope);

            BumpNodes();
            var elem = new XmlElement
            {
                Ns = ResolveName(tagName, scope, isAttr: false),
                Local = LocalName(tagName),
            };
            foreach (var (name, value) in rawAttrs)
            {
                if (name == "xmlns" || name.StartsWith("xmlns:", StringComparison.Ordinal)) continue;
                if (value is null)
                {
                    Log.Debug($"dropping undecodable attribute: {name} has no value");
                    continue;
                }
                elem.Attrs.Add(new XmlAttr(
                    ResolveName(name, scope, isAttr: true),
                    LocalName(name),
                    NormalizeAttrValue(value)));
            }
            if (elem.Local == "Choice" && elem.Ns == Ns.Mc)
            {
                var requires = elem.Attrs.Find(a => a.Local == "Requires");
                if (requires is not null)
                {
                    var resolved = new List<string>();
                    foreach (var prefix in requires.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string? uri = prefix == "xml" ? Ns.Xml : scope.Lookup(prefix);
                        resolved.Add(uri is null ? prefix : NormalizeOoxmlUri(uri) ?? uri);
                    }
                    requires.Value = string.Join(" ", resolved);
                }
            }
            if (selfClosing)
            {
                scopes.RemoveAt(scopes.Count - 1);
                Attach(elem);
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
                Attach(elem);
            }
        }
        if (recovered) Log.Warn("recovered malformed xml (unclosed or mismatched elements)");
        return root;
    }

    /// Read a text run up to the next '<', resolving entity references.
    /// Returns the index just past the run.
    private static int ReadText(string text, int start, Action bumpNodes, Action<string> pushText)
    {
        int i = start;
        int segStart = start;
        var sb = new StringBuilder();
        bool any = false;

        void FlushSegment(int end)
        {
            if (end > segStart)
            {
                bumpNodes();
                sb.Append(text.AsSpan(segStart, end - segStart));
                any = true;
            }
        }

        while (i < text.Length && text[i] != '<')
        {
            if (text[i] == '&')
            {
                int limit = text.IndexOf('<', i + 1);
                int searchEnd = limit < 0 ? text.Length : limit;
                int semi = text.IndexOf(';', i + 1, searchEnd - (i + 1));
                if (semi > 0 && IsEntityName(text, i + 1, semi))
                {
                    string name = text[(i + 1)..semi];
                    FlushSegment(i);
                    bumpNodes();
                    sb.Append(ResolveEntity(name) ?? $"&{name};");
                    any = true;
                    i = semi + 1;
                    segStart = i;
                    continue;
                }
            }
            i++;
        }
        FlushSegment(i);
        if (any) pushText(sb.ToString());
        return i;
    }

    private static bool IsEntityName(string text, int start, int end)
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
    private static string NormalizeAttrValue(string raw)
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
                    int semi = raw.IndexOf(';', i + 1);
                    if (semi > 0 && IsEntityName(raw, i + 1, semi))
                    {
                        string name = raw[(i + 1)..semi];
                        string? resolved = ResolveEntity(name);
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

    private static string? ResolveEntity(string name)
    {
        if (name.StartsWith('#'))
        {
            string num = name[1..];
            uint code;
            if (num.StartsWith('x') || num.StartsWith('X'))
            {
                if (!uint.TryParse(num[1..], System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out code)) return null;
            }
            else if (!uint.TryParse(num, System.Globalization.NumberStyles.Integer,
                         System.Globalization.CultureInfo.InvariantCulture, out code))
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

    private static string LocalName(string name)
    {
        int colon = name.IndexOf(':');
        return colon < 0 ? name : name[(colon + 1)..];
    }

    private static string? ResolveName(string name, Scope scope, bool isAttr)
    {
        int colon = name.IndexOf(':');
        if (colon < 0) return isAttr ? null : scope.Default;
        string prefix = name[..colon];
        if (prefix == "xml") return Ns.Xml;
        if (prefix == "xmlns") return "http://www.w3.org/2000/xmlns/";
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
            string head = new UTF8Encoding(false, true).GetString(bytes, 0, headLen);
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
        // WHATWG labels that .NET resolves differently or not at all.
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
        private readonly Scope? _parent;
        private Dictionary<string, string?>? _prefixes;
        public string? Default;

        public Scope(Scope? parent)
        {
            _parent = parent;
            Default = parent?.Default;
        }

        public void Set(string prefix, string? uri)
        {
            _prefixes ??= [];
            _prefixes[prefix] = uri;
        }

        public string? Lookup(string prefix)
        {
            var s = this;
            while (s is not null)
            {
                if (s._prefixes is not null && s._prefixes.TryGetValue(prefix, out var uri))
                    return uri;
                s = s._parent;
            }
            return null;
        }
    }
}
