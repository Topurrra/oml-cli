using System.Globalization;
using System.Net;
using System.Text;
using OmlDoc.Model;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.HtmlDoc;

/// Pure managed, forgiving HTML5/XHTML document parser built on Shared.Html.
internal static class HtmlFormatParser
{
    private const int MaxDomDepth = 128;

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input",
        "link", "meta", "param", "source", "track", "wbr",
    };

    private static readonly HashSet<string> RawTextTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "textarea", "title",
    };

    private static readonly HashSet<string> DropSubtrees = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "noscript", "template", "iframe", "svg",
    };

    public static Document Parse(byte[] bytes, ConvertOptions? options = null)
    {
        string html = Csv.CsvParser.Decode(bytes);
        return ParseHtmlString(html, options);
    }

    internal static Document ParseHtmlString(string html, ConvertOptions? options = null)
    {
        _ = options;
        var root = ParseToXmlTree(html, out var meta, out var css);
        var body = FindFirstLocal(root, "body") ?? StripHeadElements(root);
        var blocks = Shared.Html.ToBlocks(body, css, new DefaultHtmlCtx());
        return new Document
        {
            Metadata = meta,
            Blocks = blocks,
        };
    }

    private static XmlElement StripHeadElements(XmlElement root)
    {
        var clone = new XmlElement { Local = "body" };
        foreach (var child in root.Children)
        {
            if (child is XmlElement e
                && (e.Local == "head" || e.Local == "title" || e.Local == "meta" || e.Local == "link"
                    || e.Local == "style"))
                continue;
            if (child is XmlElement htmlEl && htmlEl.Local == "html")
            {
                foreach (var sub in htmlEl.Children)
                {
                    if (sub is XmlElement se && (se.Local == "head" || se.Local == "style")) continue;
                    clone.Children.Add(sub);
                }
                continue;
            }
            clone.Children.Add(child);
        }
        return clone;
    }

    private static XmlElement? FindFirstLocal(XmlElement root, string local)
    {
        foreach (var e in root.DescendantElems())
        {
            if (e.Local == local) return e;
        }
        return null;
    }

    private static XmlElement ParseToXmlTree(string html, out DocumentMetadata? meta, out Stylesheet css)
    {
        css = new Stylesheet();
        string? title = null;
        string? author = null;
        string? subject = null;

        var root = new XmlElement { Local = "root" };
        var stack = new List<XmlElement>(32) { root };
        int pos = 0;
        int len = html.Length;

        while (pos < len)
        {
            int lt = html.IndexOf('<', pos);
            if (lt < 0)
            {
                AppendText(stack[^1], DecodeEntities(html.AsSpan(pos)));
                break;
            }
            if (lt > pos)
            {
                AppendText(stack[^1], DecodeEntities(html.AsSpan(pos, lt - pos)));
            }

            if (lt + 1 >= len) break;

            // HTML comment: <!-- ... -->
            if (html.AsSpan(lt).StartsWith("<!--", StringComparison.Ordinal))
            {
                int end = html.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                pos = end < 0 ? len : end + 3;
                continue;
            }

            // DOCTYPE, CDATA, processing instructions: <!...> or <?...>
            char afterLt = html[lt + 1];
            if (afterLt == '!' || afterLt == '?')
            {
                int gt = html.IndexOf('>', lt + 2);
                pos = gt < 0 ? len : gt + 1;
                continue;
            }

            // Closing tag: </tag>
            if (afterLt == '/')
            {
                int p = lt + 2;
                while (p < len && char.IsWhiteSpace(html[p])) p++;
                int nameStart = p;
                while (p < len && IsTagNameChar(html[p])) p++;
                string closeName = html[nameStart..p].ToLowerInvariant();
                int gt = html.IndexOf('>', p);
                pos = gt < 0 ? len : gt + 1;
                PopToTag(stack, closeName);
                continue;
            }

            if (!IsTagStartChar(afterLt))
            {
                AppendText(stack[^1], "<");
                pos = lt + 1;
                continue;
            }

            // Opening tag: <tag attr="val" ...>
            int tPos = lt + 1;
            int tNameStart = tPos;
            while (tPos < len && IsTagNameChar(html[tPos])) tPos++;
            string tagName = html[tNameStart..tPos].ToLowerInvariant();
            var attrs = ParseAttributes(html, ref tPos, out bool selfClosing);
            pos = tPos;

            if (tagName == "meta")
            {
                string? mName = GetAttr(attrs, "name") ?? GetAttr(attrs, "property");
                string? mContent = GetAttr(attrs, "content");
                if (!string.IsNullOrWhiteSpace(mName) && !string.IsNullOrWhiteSpace(mContent))
                {
                    if (mName.Equals("author", StringComparison.OrdinalIgnoreCase))
                        author ??= mContent;
                    else if (mName.Equals("subject", StringComparison.OrdinalIgnoreCase) ||
                             mName.Equals("description", StringComparison.OrdinalIgnoreCase))
                        subject ??= mContent;
                    else if (mName.Equals("og:title", StringComparison.OrdinalIgnoreCase))
                        title ??= mContent;
                }
            }

            if (!selfClosing && RawTextTags.Contains(tagName))
            {
                string rawBody = ReadUntilCloseTag(html, ref pos, tagName);
                if (tagName == "style")
                {
                    css.Add(rawBody);
                }
                else if (tagName == "title")
                {
                    string t = DecodeEntities(rawBody.AsSpan()).Trim();
                    if (t.Length > 0) title ??= t;
                }
                continue;
            }

            if (DropSubtrees.Contains(tagName))
            {
                if (!selfClosing) ReadUntilCloseTag(html, ref pos, tagName);
                continue;
            }

            ApplyImplicitClosures(stack, tagName);

            var elem = new XmlElement { Local = tagName, Attrs = attrs };
            stack[^1].Children.Add(elem);

            if (!selfClosing && !VoidTags.Contains(tagName) && stack.Count < MaxDomDepth)
            {
                stack.Add(elem);
            }
        }

        meta = Metadata.FromFields(title, author, subject, null, null);
        return root;
    }

    private static string ReadUntilCloseTag(string html, ref int pos, string tagName)
    {
        int start = pos;
        int len = html.Length;
        while (pos < len)
        {
            int idx = html.IndexOf("</", pos, StringComparison.Ordinal);
            if (idx < 0)
            {
                pos = len;
                return html[start..len];
            }
            int p = idx + 2;
            while (p < len && char.IsWhiteSpace(html[p])) p++;
            int ns = p;
            while (p < len && IsTagNameChar(html[p])) p++;
            if (html.AsSpan(ns, p - ns).Equals(tagName, StringComparison.OrdinalIgnoreCase))
            {
                int gt = html.IndexOf('>', p);
                pos = gt < 0 ? len : gt + 1;
                return html[start..idx];
            }
            pos = idx + 2;
        }
        return html[start..len];
    }

    private static List<XmlAttr> ParseAttributes(string html, ref int pos, out bool selfClosing)
    {
        var attrs = new List<XmlAttr>();
        int len = html.Length;
        selfClosing = false;

        while (pos < len)
        {
            while (pos < len && char.IsWhiteSpace(html[pos])) pos++;
            if (pos >= len) break;
            char c = html[pos];
            if (c == '>')
            {
                pos++;
                break;
            }
            if (c == '/')
            {
                selfClosing = true;
                pos++;
                if (pos < len && html[pos] == '>')
                {
                    pos++;
                    break;
                }
                continue;
            }

            int nStart = pos;
            while (pos < len && !char.IsWhiteSpace(html[pos]) && html[pos] != '=' && html[pos] != '>'
                && html[pos] != '/')
                pos++;
            if (pos == nStart)
            {
                pos++;
                continue;
            }
            string name = html[nStart..pos].ToLowerInvariant();
            string val = "";

            while (pos < len && char.IsWhiteSpace(html[pos])) pos++;
            if (pos < len && html[pos] == '=')
            {
                pos++;
                while (pos < len && char.IsWhiteSpace(html[pos])) pos++;
                if (pos < len && (html[pos] == '"' || html[pos] == '\''))
                {
                    char quote = html[pos++];
                    int vStart = pos;
                    int qEnd = html.IndexOf(quote, pos);
                    if (qEnd < 0)
                    {
                        val = DecodeEntities(html.AsSpan(vStart));
                        pos = len;
                    }
                    else
                    {
                        val = DecodeEntities(html.AsSpan(vStart, qEnd - vStart));
                        pos = qEnd + 1;
                    }
                }
                else
                {
                    int vStart = pos;
                    while (pos < len && !char.IsWhiteSpace(html[pos]) && html[pos] != '>')
                        pos++;
                    val = DecodeEntities(html.AsSpan(vStart, pos - vStart));
                }
            }
            attrs.Add(new XmlAttr(null, name, val));
        }

        return attrs;
    }

    private static void ApplyImplicitClosures(List<XmlElement> stack, string opening)
    {
        switch (opening)
        {
            case "p" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "ul" or "ol" or "dl"
                or "table" or "blockquote" or "pre" or "div" or "section" or "article"
                or "header" or "footer" or "nav" or "aside" or "main" or "hr":
                PopIfImmediateAny(stack, "p", "h1", "h2", "h3", "h4", "h5", "h6");
                break;
            case "li":
                PopIfImmediateAny(stack, "p");
                PopIfNearestWithin(stack, "li", "ul", "ol");
                break;
            case "dt" or "dd":
                PopIfImmediateAny(stack, "p");
                PopIfNearestWithin(stack, "dt", "dl");
                PopIfNearestWithin(stack, "dd", "dl");
                break;
            case "td" or "th":
                PopIfNearestWithin(stack, "td", "tr", "table");
                PopIfNearestWithin(stack, "th", "tr", "table");
                break;
            case "tr":
                PopIfNearestWithin(stack, "td", "table");
                PopIfNearestWithin(stack, "th", "table");
                PopIfNearestWithin(stack, "tr", "table");
                break;
            case "thead" or "tbody" or "tfoot":
                PopIfNearestWithin(stack, "td", "table");
                PopIfNearestWithin(stack, "th", "table");
                PopIfNearestWithin(stack, "tr", "table");
                PopIfNearestWithin(stack, "thead", "table");
                PopIfNearestWithin(stack, "tbody", "table");
                PopIfNearestWithin(stack, "tfoot", "table");
                break;
        }
    }

    private static void PopIfImmediateAny(List<XmlElement> stack, params string[] targets)
    {
        while (stack.Count > 1)
        {
            string top = stack[^1].Local;
            bool match = false;
            foreach (string t in targets)
            {
                if (top == t) { match = true; break; }
            }
            if (!match) break;
            stack.RemoveAt(stack.Count - 1);
        }
    }

    private static void PopIfNearestWithin(List<XmlElement> stack, string target, params string[] barriers)
    {
        for (int i = stack.Count - 1; i >= 1; i--)
        {
            string l = stack[i].Local;
            if (l == target)
            {
                stack.RemoveRange(i, stack.Count - i);
                return;
            }
            foreach (string b in barriers)
                if (l == b) return;
        }
    }

    private static void PopToTag(List<XmlElement> stack, string target)
    {
        for (int i = stack.Count - 1; i >= 1; i--)
        {
            if (stack[i].Local == target)
            {
                stack.RemoveRange(i, stack.Count - i);
                return;
            }
        }
    }

    private static void AppendText(XmlElement parent, string text)
    {
        if (text.Length == 0) return;
        if (parent.Children.Count > 0 && parent.Children[^1] is XmlText prev)
        {
            prev.Value += text;
        }
        else
        {
            parent.Children.Add(new XmlText(text));
        }
    }

    private static string? GetAttr(List<XmlAttr> attrs, string local)
    {
        foreach (var a in attrs)
            if (a.Local == local) return a.Value;
        return null;
    }

    private static bool IsTagStartChar(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');

    private static bool IsTagNameChar(char c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_' or ':';

    internal static string DecodeEntities(ReadOnlySpan<char> input)
    {
        if (input.IndexOf('&') < 0) return input.ToString();
        var sb = new StringBuilder(input.Length);
        int i = 0;
        while (i < input.Length)
        {
            int amp = input[i..].IndexOf('&');
            if (amp < 0)
            {
                sb.Append(input[i..]);
                break;
            }
            sb.Append(input.Slice(i, amp));
            int semi = input[(i + amp)..].IndexOf(';');
            if (semi is <= 1 or > 16)
            {
                sb.Append('&');
                i += amp + 1;
                continue;
            }
            ReadOnlySpan<char> ent = input.Slice(i + amp + 1, semi - 1);
            if (TryDecodeEntity(ent, out string decoded))
            {
                sb.Append(decoded);
                i += amp + semi + 1;
            }
            else
            {
                sb.Append('&');
                i += amp + 1;
            }
        }
        return sb.ToString();
    }

    private static bool TryDecodeEntity(ReadOnlySpan<char> ent, out string decoded)
    {
        if (ent.Length >= 2 && ent[0] == '#')
        {
            uint cp;
            bool ok = ent[1] is 'x' or 'X'
                ? uint.TryParse(ent[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out cp)
                : uint.TryParse(ent[1..], NumberStyles.None, CultureInfo.InvariantCulture, out cp);
            if (ok && cp > 0 && cp <= 0x10FFFF && !(cp is >= 0xD800 and <= 0xDFFF))
            {
                decoded = char.ConvertFromUtf32((int)cp);
                return true;
            }
            decoded = "";
            return false;
        }

        decoded = ent.ToString() switch
        {
            "amp" or "AMP" => "&",
            "lt" or "LT" => "<",
            "gt" or "GT" => ">",
            "quot" or "QUOT" => "\"",
            "apos" => "'",
            "nbsp" => "\u00A0",
            "ndash" => "\u2013",
            "mdash" => "\u2014",
            "lsquo" => "\u2018",
            "rsquo" => "\u2019",
            "ldquo" => "\u201C",
            "rdquo" => "\u201D",
            "bull" => "\u2022",
            "hellip" => "\u2026",
            "copy" => "\u00A9",
            "reg" => "\u00AE",
            "trade" => "\u2122",
            "times" => "\u00D7",
            "divide" => "\u00F7",
            "plusmn" => "\u00B1",
            _ => "",
        };
        if (decoded.Length > 0) return true;
        string raw = WebUtility.HtmlDecode($"&{ent};");
        if (raw.Length == 1 || (raw.Length > 0 && raw[0] != '&'))
        {
            decoded = raw;
            return true;
        }
        decoded = "";
        return false;
    }

    private sealed class DefaultHtmlCtx : IHtmlCtx
    {
        public LinkTarget? ResolveLink(string href)
        {
            if (string.IsNullOrWhiteSpace(href)) return null;
            string t = href.Trim();
            if (t.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)) return null;
            if (t.StartsWith('#'))
            {
                string anchor = t[1..].Trim();
                return anchor.Length == 0 ? null : new LinkTarget.Anchor(anchor);
            }
            return Uris.IsAbsoluteUri(t) ? new LinkTarget.External(t) : new LinkTarget.Relative(t);
        }

        public ImageSource? ResolveImage(string src)
        {
            if (string.IsNullOrWhiteSpace(src)) return null;
            return new ImageSource.External(src.Trim());
        }

        public string AnchorId(string raw) => raw.Trim();
    }
}
