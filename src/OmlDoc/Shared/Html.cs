using System.Globalization;
using System.Text;
using OmlDoc.Model;
using OmlDoc.Package.Xml;

namespace OmlDoc.Shared;

/// Host-supplied resolution of links, images and anchors (port of HtmlCtx).
public interface IHtmlCtx
{
    LinkTarget? ResolveLink(string href);

    ImageSource? ResolveImage(string src);

    string AnchorId(string raw);
}

/// Tri-state emphasis plus the CSS `display: none` flag.
public readonly record struct StyleProps(StyleDelta Delta, bool? Hidden)
{
    public StyleProps Merge(StyleProps over) => new(Delta.Merge(over.Delta), over.Hidden ?? Hidden);

    public bool IsDefault => Delta == default && Hidden is null;
}

/// The CSS subset EPUB chapters need: single tag/class selectors, four
/// properties, and the `!important` tier.
public sealed class Stylesheet
{
    internal const uint InlinePriority = 100_000;
    internal const uint ImportantPriority = 1_000_000;

    private sealed record Rule(string? Tag, string? Class, uint Priority, StyleProps Props);

    private readonly List<Rule> _rules = [];

    public void Add(string css)
    {
        foreach (var chunk in StripCssComments(css).Split('}'))
        {
            int brace = chunk.IndexOf('{');
            if (brace < 0)
            {
                continue;
            }
            var decls = ParseDeclarations(chunk[(brace + 1)..]);
            if (decls.Normal.IsDefault && decls.Important.IsDefault)
            {
                continue;
            }
            foreach (var selector in chunk[..brace].Split(','))
            {
                string s = selector.Trim();
                if (s.Length == 0 || s.Contains(' ') || s.Contains(':') || s.Contains('['))
                {
                    continue;
                }
                string? tag;
                string? cls;
                int dot = s.IndexOf('.');
                if (dot >= 0)
                {
                    string t = s[..dot];
                    tag = t.Length == 0 ? null : t.ToLowerAscii();
                    cls = s[(dot + 1)..];
                }
                else
                {
                    tag = s.ToLowerAscii();
                    cls = null;
                }
                uint specificity = (cls is null ? 0u : 10u) + (tag is null ? 0u : 1u);
                if (!decls.Normal.IsDefault)
                {
                    _rules.Add(new Rule(tag, cls, specificity, decls.Normal));
                }
                if (!decls.Important.IsDefault)
                {
                    _rules.Add(new Rule(tag, cls, ImportantPriority + specificity, decls.Important));
                }
            }
        }
    }

    internal List<(uint Priority, StyleProps Props)> MatchingRules(string tag, IReadOnlyList<string> classes)
    {
        var matches = new List<(uint, StyleProps)>();
        foreach (var rule in _rules)
        {
            if ((rule.Tag is null || rule.Tag == tag) && (rule.Class is null || classes.Contains(rule.Class)))
            {
                matches.Add((rule.Priority, rule.Props));
            }
        }
        return matches;
    }

    internal static string StripCssComments(string css)
    {
        var output = new StringBuilder();
        string rest = css;
        while (true)
        {
            int start = rest.IndexOf("/*", StringComparison.Ordinal);
            if (start < 0)
            {
                break;
            }
            output.Append(rest[..start]);
            int end = rest.IndexOf("*/", start, StringComparison.Ordinal);
            if (end < 0)
            {
                return output.ToString();
            }
            rest = rest[(end + 2)..];
        }
        output.Append(rest);
        return output.ToString();
    }

    internal static (StyleProps Normal, StyleProps Important) ParseDeclarations(string body)
    {
        StyleDelta normal = default;
        StyleDelta important = default;
        bool? normalHidden = null;
        bool? importantHidden = null;
        foreach (var decl in body.Split(';'))
        {
            int colon = decl.IndexOf(':');
            if (colon < 0)
            {
                continue;
            }
            string name = decl[..colon].Trim().ToLowerAscii();
            string value = decl[(colon + 1)..].Trim().ToLowerAscii();
            bool isImportant = false;
            int bang = value.IndexOf('!');
            if (bang >= 0)
            {
                if (value[(bang + 1)..].Trim() == "important")
                {
                    isImportant = true;
                }
                value = value[..bang].TrimEnd();
            }
            StyleDelta delta = isImportant ? important : normal;
            bool? hidden = isImportant ? importantHidden : normalHidden;
            switch (name)
            {
                case "font-weight":
                    delta = delta with
                    {
                        Bold = value is "bold" or "bolder"
                            || (uint.TryParse(
                                    value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var weight)
                                && weight >= 600),
                    };
                    break;
                case "font-style":
                    delta = delta with { Italic = value is "italic" or "oblique" };
                    break;
                case "text-decoration" or "text-decoration-line":
                    if (value.Contains("line-through"))
                    {
                        delta = delta with { Strike = true };
                    }
                    else if (value == "none")
                    {
                        delta = delta with { Strike = false };
                    }
                    break;
                case "display":
                    hidden = value == "none";
                    break;
            }
            if (isImportant)
            {
                important = delta;
                importantHidden = hidden;
            }
            else
            {
                normal = delta;
                normalHidden = hidden;
            }
        }
        return (new StyleProps(normal, normalHidden), new StyleProps(important, importantHidden));
    }
}

/// XHTML body → blocks, with the CSS cascade applied to inline styling.
public static partial class Html
{
    public static List<Block> ToBlocks(XmlElement body, Stylesheet css, IHtmlCtx ctx)
    {
        var builder = new Builder(css, ctx);
        builder.WalkChildren(body, default);
        return builder.Finish();
    }

    private static bool KeepsParagraph(IReadOnlyList<Inline> inlines) =>
        !Inline.AreEmpty(inlines) || inlines.Any(i => i is Inline.Anchor);

    /// Whether the next text run starts at a space boundary, looking back
    /// through anchors and into non-empty link content.
    private static bool AtSpaceBoundary(IReadOnlyList<Inline> inlines, bool start)
    {
        for (int i = inlines.Count - 1; i >= 0; i--)
        {
            switch (inlines[i])
            {
                case Inline.Anchor:
                    continue;
                case Inline.Text text:
                    if (text.Value.Length == 0)
                    {
                        continue;
                    }
                    return char.IsWhiteSpace(text.Value[^1]);
                case Inline.LineBreak:
                    return true;
                case Inline.Link link:
                    if (Inline.AreEmpty(link.Content))
                    {
                        continue;
                    }
                    return AtSpaceBoundary(link.Content, false);
                case Inline.Image or Inline.NoteRef or Inline.Math or Inline.Checkbox:
                    return false;
            }
        }
        return start;
    }

    private static StyleDelta MergeInlineTag(XmlElement elem, StyleDelta delta) => elem.Local switch
    {
        "b" or "strong" => delta with { Bold = true },
        "i" or "em" or "cite" or "dfn" or "var" => delta with { Italic = true },
        "s" or "del" or "strike" => delta with { Strike = true },
        "code" or "kbd" or "samp" or "tt" => delta with { Code = true },
        _ => delta,
    };

    private static bool IsContainerTag(string name) => name is
        "div" or "section" or "article" or "aside" or "main" or "nav" or "header" or "footer"
        or "figure" or "figcaption" or "center" or "details" or "summary" or "li" or "dl"
        or "dt" or "dd" or "body";

    private static bool IsBlockTag(string name) => IsContainerTag(name) || name is
        "p" or "ul" or "ol" or "table" or "blockquote" or "pre" or "hr"
        or "h1" or "h2" or "h3" or "h4" or "h5" or "h6";

    private static bool HasBlockChildren(XmlElement elem) => elem.ChildElems().Any(e => IsBlockTag(e.Local));

    private static string BlockText(Block block) => block switch
    {
        Block.Paragraph p => Inline.ToPlainText(p.Inlines),
        Block.Heading h => Inline.ToPlainText(h.Content),
        Block.ListBlock l => string.Join(" ", l.List.Items.SelectMany(it => it.Blocks.Select(BlockText))),
        Block.BlockQuote q => string.Join(" ", q.Blocks.Select(BlockText)),
        Block.CodeBlock c => c.Text,
        Block.Math m => m.Tex,
        Block.TableBlock t => string.Join(" ", t.Table.Grid.SelectMany(row => row
            .OfType<CellSlot.Origin>()
            .Select(o => string.Join(" ", o.Cell.Blocks.Select(BlockText))))),
        _ => "",
    };

    private static long SaturatingAdd(long a, long b)
    {
        long sum = a + b;
        if (b > 0 && sum < a)
        {
            return long.MaxValue;
        }
        return b < 0 && sum > a ? long.MinValue : sum;
    }
}
