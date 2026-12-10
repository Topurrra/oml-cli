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
                            || (uint.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var weight)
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
public static class Html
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

    private sealed class Builder
    {
        public readonly List<Block> Blocks = [];
        public List<Inline> Inlines = [];
        public bool StartBoundary = true;
        private readonly Stylesheet _css;
        private readonly IHtmlCtx _ctx;

        public Builder(Stylesheet css, IHtmlCtx ctx)
        {
            _css = css;
            _ctx = ctx;
        }

        public void FlushParagraph()
        {
            if (Inlines.Count > 0)
            {
                var inlines = Inlines;
                Inlines = [];
                if (KeepsParagraph(inlines))
                {
                    Blocks.Add(new Block.Paragraph(inlines));
                }
            }
            StartBoundary = true;
        }

        public List<Block> Finish()
        {
            FlushParagraph();
            return Blocks;
        }

        public List<Block> SubBlocks(XmlElement elem, StyleDelta delta) => SubBlocksAt(elem, delta, true);

        public List<Block> SubBlocksAt(XmlElement elem, StyleDelta delta, bool startBoundary)
        {
            var builder = new Builder(_css, _ctx) { StartBoundary = startBoundary };
            builder.WalkChildren(elem, delta);
            return builder.Finish();
        }

        public StyleProps ElementProps(XmlElement elem)
        {
            List<string> classes = elem.AttrAny("class") is { } classAttr
                ? classAttr.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList()
                : [];
            var entries = _css.MatchingRules(elem.Local, classes);
            if (elem.AttrAny("style") is { } style)
            {
                var decls = Stylesheet.ParseDeclarations(style);
                entries.Add((Stylesheet.InlinePriority, decls.Normal));
                entries.Add((Stylesheet.ImportantPriority + Stylesheet.InlinePriority, decls.Important));
            }
            var props = new StyleProps();
            foreach (var (_, entry) in entries.OrderBy(e => e.Priority))
            {
                props = props.Merge(entry);
            }
            return props;
        }

        public void PushAnchor(XmlElement elem)
        {
            if (elem.AttrAny("id") is { Length: > 0 } id)
            {
                Inlines.Add(new Inline.Anchor(_ctx.AnchorId(id)));
            }
            if (elem.Local == "a" && elem.AttrAny("name") is { Length: > 0 } name)
            {
                Inlines.Add(new Inline.Anchor(_ctx.AnchorId(name)));
            }
        }

        public void WalkChildren(XmlElement elem, StyleDelta delta)
        {
            foreach (var node in elem.Children)
            {
                switch (node)
                {
                    case XmlText text:
                        PushText(text.Value, delta);
                        break;
                    case XmlElement child:
                        WalkElem(child, delta);
                        break;
                }
            }
        }

        public void PushText(string text, StyleDelta delta)
        {
            string collapsed = Text.CollapseWs(Text.CleanText(text));
            if (collapsed.Length == 0)
            {
                return;
            }
            if (AtSpaceBoundary(Inlines, StartBoundary))
            {
                collapsed = collapsed.TrimStart(' ');
            }
            if (collapsed.Length == 0)
            {
                return;
            }
            Inlines.Add(new Inline.Text(collapsed, delta.Resolve()));
        }

        public void WalkElem(XmlElement elem, StyleDelta delta)
        {
            var props = ElementProps(elem);
            if (props.Hidden == true)
            {
                return;
            }
            delta = MergeInlineTag(elem, delta).Merge(props.Delta);
            switch (elem.Local)
            {
                case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                {
                    FlushParagraph();
                    byte level = byte.TryParse(elem.Local[1..], System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : (byte)1;
                    var content = InlineChildren(elem, delta);
                    Delta.RebaseEmphasis(content, delta.Resolve());
                    string? anchor = elem.AttrAny("id") is { } id ? _ctx.AnchorId(id) : null;
                    if (!Inline.AreEmpty(content))
                    {
                        Blocks.Add(new Block.Heading(level, anchor, content));
                    }
                    else
                    {
                        var kept = new List<Inline>();
                        if (anchor is not null)
                        {
                            kept.Add(new Inline.Anchor(anchor));
                        }
                        kept.AddRange(content.Where(i => i is Inline.Anchor));
                        if (kept.Count > 0)
                        {
                            Blocks.Add(new Block.Paragraph(kept));
                        }
                    }
                    break;
                }
                case "p":
                {
                    FlushParagraph();
                    PushAnchor(elem);
                    var content = Inlines;
                    Inlines = [];
                    content.AddRange(InlineChildren(elem, delta));
                    if (KeepsParagraph(content))
                    {
                        Blocks.Add(new Block.Paragraph(content));
                    }
                    break;
                }
                case "ul" or "ol":
                    FlushParagraph();
                    Blocks.AddRange(ParseList(elem, delta));
                    break;
                case "table":
                {
                    FlushParagraph();
                    if (elem.ChildElems().FirstOrDefault(e => e.Local == "caption") is { } caption)
                    {
                        var content = InlineChildren(caption, delta);
                        if (KeepsParagraph(content))
                        {
                            Blocks.Add(new Block.Paragraph(content));
                        }
                    }
                    if (ParseTable(elem, delta) is { } table)
                    {
                        Blocks.Add(table);
                    }
                    break;
                }
                case "blockquote":
                {
                    FlushParagraph();
                    var inner = SubBlocks(elem, delta);
                    if (inner.Count > 0)
                    {
                        Blocks.Add(new Block.BlockQuote(inner));
                    }
                    break;
                }
                case "pre":
                {
                    FlushParagraph();
                    string text = elem.Text();
                    if (text.Trim().Length > 0)
                    {
                        Blocks.Add(new Block.CodeBlock(null, text));
                    }
                    break;
                }
                case "hr":
                    FlushParagraph();
                    Blocks.Add(new Block.Rule());
                    break;
                case "math":
                {
                    string tex = MathMl.ToTex(elem);
                    if (tex.Length == 0)
                    {
                        break;
                    }
                    if (MathMl.IsDisplay(elem))
                    {
                        FlushParagraph();
                        Blocks.Add(new Block.Math(tex));
                    }
                    else
                    {
                        Inlines.Add(new Inline.Math(tex));
                    }
                    break;
                }
                case var name when IsContainerTag(name):
                    PushAnchor(elem);
                    if (HasBlockChildren(elem))
                    {
                        FlushParagraph();
                        WalkChildren(elem, delta);
                        FlushParagraph();
                    }
                    else
                    {
                        WalkChildren(elem, delta);
                    }
                    break;
                case "script" or "style" or "head" or "template" or "noscript":
                    break;
                default:
                    WalkInline(elem, delta);
                    break;
            }
        }

        public void WalkInline(XmlElement elem, StyleDelta delta)
        {
            PushAnchor(elem);
            switch (elem.Local)
            {
                case "br":
                    Inlines.Add(new Inline.LineBreak());
                    break;
                case "img" or "image":
                {
                    string alt = Text.CleanText(elem.AttrAny("alt") ?? "");
                    string src = elem.AttrAny("src") ?? elem.AttrAny("href") ?? "";
                    var source = _ctx.ResolveImage(src);
                    if (source is not null || alt.Trim().Length > 0)
                    {
                        Inlines.Add(new Inline.Image(alt, source ?? new ImageSource.Unavailable()));
                    }
                    break;
                }
                case "a":
                {
                    var target = elem.AttrAny("href") is { } href ? _ctx.ResolveLink(href) : null;
                    var content = InlineChildrenAt(elem, delta, AtSpaceBoundary(Inlines, StartBoundary));
                    if (target is not null)
                    {
                        Inlines.Add(new Inline.Link(content, target));
                    }
                    else
                    {
                        Inlines.AddRange(content);
                    }
                    break;
                }
                default:
                    WalkChildren(elem, delta);
                    break;
            }
        }

        public List<Inline> InlineChildren(XmlElement elem, StyleDelta delta) => InlineChildrenAt(elem, delta, true);

        public List<Inline> InlineChildrenAt(XmlElement elem, StyleDelta delta, bool startBoundary)
        {
            var blocks = SubBlocksAt(elem, delta, startBoundary);
            if (blocks.Count == 1 && blocks[0] is Block.Paragraph only)
            {
                return [.. only.Inlines];
            }
            var output = new List<Inline>();
            for (int i = 0; i < blocks.Count; i++)
            {
                if (i > 0)
                {
                    output.Add(new Inline.LineBreak());
                }
                switch (blocks[i])
                {
                    case Block.Paragraph p:
                        output.AddRange(p.Inlines);
                        break;
                    case Block.Heading h:
                        output.AddRange(h.Content);
                        break;
                    case var other:
                        output.Add(Inline.Plain(Text.CollapseWs(BlockText(other))));
                        break;
                }
            }
            return output;
        }

        public List<Block> ParseList(XmlElement elem, StyleDelta delta)
        {
            bool ordered = elem.Local == "ol";
            var items = elem.ChildElems().Where(e => e.Local == "li").ToList();
            if (items.Count == 0)
            {
                return [];
            }
            if (!ordered)
            {
                var bullets = items
                    .Select(li => new ListItem { Blocks = SubBlocks(li, delta) })
                    .ToList();
                return [new Block.ListBlock(new Model.List { Marker = MarkerKind.Bullet, Start = 1, Items = bullets })];
            }
            var marker = elem.AttrAny("type") switch
            {
                "a" => MarkerKind.LowerAlpha,
                "A" => MarkerKind.UpperAlpha,
                "i" => MarkerKind.LowerRoman,
                "I" => MarkerKind.UpperRoman,
                _ => MarkerKind.Decimal,
            };
            bool reversed = elem.AttrAny("reversed") is not null;
            long start = elem.AttrAny("start") is { } startAttr
                && long.TryParse(startAttr, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedStart)
                    ? parsedStart
                    : reversed ? items.Count : 1;
            var numbers = new List<long>();
            long next = start;
            foreach (var li in items)
            {
                if (li.AttrAny("value") is { } valueAttr
                    && long.TryParse(valueAttr, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
                {
                    next = value;
                }
                numbers.Add(next);
                next = SaturatingAdd(next, reversed ? -1 : 1);
            }
            if (numbers.Any(n => n < 1))
            {
                var labeled = items
                    .Zip(numbers, (li, n) => new ListItem { Blocks = SubBlocks(li, delta), MarkerLabel = $"{n}." })
                    .ToList();
                return [new Block.ListBlock(new Model.List { Marker = marker, Start = 1, Items = labeled })];
            }
            var output = new List<Block>();
            Model.List? current = null;
            long lastNumber = 0;
            for (int i = 0; i < items.Count; i++)
            {
                long number = numbers[i];
                var item = new ListItem { Blocks = SubBlocks(items[i], delta) };
                bool contiguous = current is not null && lastNumber < long.MaxValue && lastNumber + 1 == number;
                if (!contiguous)
                {
                    if (current is not null)
                    {
                        output.Add(new Block.ListBlock(current));
                    }
                    current = new Model.List { Marker = marker, Start = (ulong)number, Items = [] };
                }
                current!.Items.Add(item);
                lastNumber = number;
            }
            if (current is not null)
            {
                output.Add(new Block.ListBlock(current));
            }
            return output;
        }

        public Block? ParseTable(XmlElement elem, StyleDelta delta)
        {
            var rowElems = new List<(XmlElement Tr, bool InHead, int Group)>();
            int group = 0;
            bool inImplicitGroup = false;
            foreach (var child in elem.ChildElems())
            {
                switch (child.Local)
                {
                    case "thead" or "tbody" or "tfoot":
                        if (inImplicitGroup)
                        {
                            inImplicitGroup = false;
                            group++;
                        }
                        bool inHead = child.Local == "thead";
                        foreach (var tr in child.ChildElems().Where(e => e.Local == "tr"))
                        {
                            rowElems.Add((tr, inHead, group));
                        }
                        group++;
                        break;
                    case "tr":
                        inImplicitGroup = true;
                        rowElems.Add((child, false, group));
                        break;
                }
            }
            if (rowElems.Count == 0)
            {
                return null;
            }
            var groupEnd = new Dictionary<int, int>();
            for (int i = 0; i < rowElems.Count; i++)
            {
                groupEnd[rowElems[i].Group] = i;
            }
            var builder = new GridBuilder();
            int headerRows = 0;
            for (int i = 0; i < rowElems.Count; i++)
            {
                var (tr, inHead, grp) = rowElems[i];
                builder.NextRow();
                bool allTh = true;
                bool anyCell = false;
                foreach (var cell in tr.ChildElems())
                {
                    if (cell.Local is not ("td" or "th"))
                    {
                        continue;
                    }
                    anyCell = true;
                    if (cell.Local != "th")
                    {
                        allTh = false;
                    }
                    uint colSpan = ParseSpan(cell.AttrAny("colspan"), 1);
                    colSpan = Math.Clamp(colSpan, 1u, 1000u);
                    uint rowSpan = ParseSpan(cell.AttrAny("rowspan"), 1) switch
                    {
                        0 => (uint)(groupEnd[grp] - i + 1),
                        var n => Math.Clamp(n, 1u, 65534u),
                    };
                    builder.Place(Cell.Spanning(SubBlocks(cell, delta), colSpan, rowSpan));
                }
                if (i == headerRows && (inHead || (allTh && anyCell)))
                {
                    headerRows++;
                }
            }
            var table = builder.Finish(TableKind.Data);
            if (table.Grid.Count == 0)
            {
                return null;
            }
            table.HeaderRows = Header.ResolveHeaderRows(table, headerRows);
            return new Block.TableBlock(table);
        }

        private static uint ParseSpan(string? raw, uint fallback) =>
            raw is not null && uint.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)
                ? n
                : fallback;
    }
}
