using System.Globalization;
using System.Text;
using OmlDoc.Model;

namespace OmlDoc.Render.Markdown;

/// A normalized inline run. Text.Value is mutable so adjacent runs can merge.
internal abstract class Norm
{
    public sealed class Text(string value, Style style) : Norm
    {
        public string Value = value;
        public Style Style = style;
    }

    public sealed class Link(IReadOnlyList<Inline> content, LinkTarget target) : Norm
    {
        public IReadOnlyList<Inline> Content = content;
        public LinkTarget Target = target;
    }

    public sealed class Image(string alt, ImageSource source) : Norm
    {
        public string Alt = alt;
        public ImageSource Source = source;
    }

    public sealed class Anchor(string id) : Norm { public string Id = id; }
    public sealed class NoteRef(string id) : Norm { public string Id = id; }
    public sealed class LineBreak : Norm;
    public sealed class Math(string tex) : Norm { public string Tex = tex; }
    public sealed class Checkbox(bool isChecked) : Norm { public bool Checked = isChecked; }
}

/// Inline run normalization and rendering (port of render/markdown/inline.rs).
internal static class InlineRenderer
{
    /// Single-pass normalization: drop empty runs, strip styling from
    /// whitespace-only runs, merge adjacent same-style runs, and re-join styled
    /// runs split only by whitespace. Untargeted anchors drop out.
    public static List<Norm> Normalize(IReadOnlyList<Inline> inlines, Ctx rc)
    {
        var outRuns = new List<Norm>();
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case Inline.Text t:
                {
                    if (t.Value.Length == 0) continue;
                    Style style = t.Value.Trim().Length == 0 ? Style.Plain : t.Style;
                    if (outRuns.Count > 0 && outRuns[^1] is Norm.Text prev && prev.Style == style)
                    {
                        prev.Value += t.Value;
                        continue;
                    }
                    if (style != Style.Plain && !style.Code && outRuns.Count >= 2
                        && outRuns[^1] is Norm.Text ws && ws.Style == Style.Plain && ws.Value.Trim().Length == 0
                        && outRuns[^2] is Norm.Text prev2 && prev2.Style == style)
                    {
                        outRuns.RemoveAt(outRuns.Count - 1);
                        var p = (Norm.Text)outRuns[^1];
                        p.Value += ws.Value + t.Value;
                        continue;
                    }
                    outRuns.Add(new Norm.Text(t.Value, style));
                    break;
                }
                case Inline.Link l:
                    if (l.Target.IsEmpty)
                    {
                        if (!Inline.AreEmpty(l.Content)) outRuns.AddRange(Normalize(l.Content, rc));
                        continue;
                    }
                    outRuns.Add(new Norm.Link(l.Content, l.Target));
                    break;
                case Inline.Image i:
                    outRuns.Add(new Norm.Image(i.Alt, i.Source));
                    break;
                case Inline.Anchor a:
                    if (rc.Anchors.HtmlId(a.Id) is null) continue;
                    outRuns.Add(new Norm.Anchor(a.Id));
                    break;
                case Inline.NoteRef n:
                    outRuns.Add(new Norm.NoteRef(n.Id));
                    break;
                case Inline.LineBreak:
                    outRuns.Add(new Norm.LineBreak());
                    break;
                case Inline.Math m:
                    if (m.Tex.Trim().Length == 0) continue;
                    outRuns.Add(new Norm.Math(m.Tex.Trim()));
                    break;
                case Inline.Checkbox c:
                    outRuns.Add(new Norm.Checkbox(c.Checked));
                    break;
            }
        }
        return outRuns;
    }

    public static string RenderInlines(IReadOnlyList<Inline> inlines, InlineContext ctx, Ctx rc) =>
        RenderInlinesMode(inlines, ctx, false, rc);

    public static void AppendInlines(IReadOnlyList<Inline> inlines, InlineContext ctx, Ctx rc, StringBuilder sb) =>
        AppendInlinesMode(inlines, ctx, false, rc, sb);

    private static string RenderInlinesMode(IReadOnlyList<Inline> inlines, InlineContext ctx, bool inLabel, Ctx rc)
    {
        if (inlines.Count == 0) return "";
        if (inlines.Count == 1 && inlines[0] is Inline.Text t)
        {
            if (t.Value.Length == 0) return "";
            if (t.Style == Style.Plain || t.Value.AsSpan().Trim().IsEmpty)
            {
                return Escaper.EscapeText(t.Value, ctx, new EscapeOpts { AtLineStart = false, InLabel = inLabel });
            }
        }
        var sb = new StringBuilder();
        AppendInlinesMode(inlines, ctx, inLabel, rc, sb);
        return sb.ToString();
    }

    private static void AppendInlinesMode(
        IReadOnlyList<Inline> inlines, InlineContext ctx, bool inLabel, Ctx rc, StringBuilder sb)
    {
        if (inlines.Count == 0) return;
        if (inlines.Count == 1 && inlines[0] is Inline.Text single)
        {
            if (single.Value.Length == 0) return;
            if (single.Style == Style.Plain || single.Value.AsSpan().Trim().IsEmpty)
            {
                bool atLineStart = sb.Length == 0 || sb[^1] == '\n';
                Escaper.AppendEscapedText(
                    single.Value.AsSpan(), ctx, new EscapeOpts { AtLineStart = atLineStart, InLabel = inLabel }, sb);
                return;
            }
        }
        var runs = Normalize(inlines, rc);
        var suffix = DelimsAhead(runs, rc);
        for (int idx = 0; idx < runs.Count; idx++)
        {
            var run = runs[idx];
            switch (run)
            {
                case Norm.Text t:
                {
                    Norm? next = idx + 1 < runs.Count ? runs[idx + 1] : null;
                    bool nextActive = next is Norm.Link or Norm.Image or Norm.NoteRef or Norm.Math
                        || (next is Norm.Text nt && nt.Style != Style.Plain);
                    bool nextNonspace = next is Norm.Anchor or Norm.Checkbox
                        || (next is Norm.LineBreak && ctx != InlineContext.Heading);
                    var opts = new EscapeOpts
                    {
                        TrailingActive = nextActive,
                        TrailingNonspace = nextNonspace,
                        TrailingDelims = suffix[idx + 1],
                        InLabel = inLabel,
                    };
                    RenderTextRun(t.Value, t.Style, ctx, opts, sb);
                    break;
                }
                case Norm.NoteRef n:
                    if (rc.Nums.TryGetValue(n.Id, out int num)) sb.Append(CultureInfo.InvariantCulture, $"[^{num}]");
                    break;
                case Norm.Link l:
                    RenderLink(l.Content, l.Target, ctx, rc, sb);
                    break;
                case Norm.Image i:
                    RenderImage(i.Alt, i.Source, ctx, inLabel, sb);
                    break;
                case Norm.Anchor a:
                    if (rc.Anchors.HtmlId(a.Id) is string htmlId)
                        sb.Append(CultureInfo.InvariantCulture, $"<a id=\"{htmlId}\"></a>");
                    break;
                case Norm.LineBreak:
                    sb.Append(ctx switch
                    {
                        InlineContext.Block => "\\\n",
                        InlineContext.Heading => " ",
                        InlineContext.TableCell => "\n",
                        _ => "",
                    });
                    break;
                case Norm.Math m:
                    PushMathSpan(m.Tex, ctx, sb);
                    break;
                case Norm.Checkbox c:
                    sb.Append(Inline.CheckboxText(c.Checked));
                    if (idx + 1 < runs.Count && !StartsWithSpace(runs[idx + 1])) sb.Append(' ');
                    break;
            }
        }
    }

    private static void RenderLink(
        IReadOnlyList<Inline> content, LinkTarget target, InlineContext ctx, Ctx rc, StringBuilder sb)
    {
        string label = RenderInlinesMode(content, ctx, true, rc);
        string url;
        switch (target)
        {
            case LinkTarget.External e:
                url = e.Url;
                break;
            case LinkTarget.Relative r:
                url = r.Path;
                break;
            case LinkTarget.Anchor a:
            {
                string? fragment = rc.Anchors.Fragment(a.Id);
                if (fragment is null)
                {
                    Log.Debug($"unresolved internal link target: {a.Id}");
                    sb.Append(RenderInlinesMode(content, ctx, false, rc));
                    return;
                }
                url = "#" + fragment;
                break;
            }
            default:
                url = "";
                break;
        }
        if (label.Trim().Length == 0)
        {
            if (target is LinkTarget.Anchor) return;
            sb.Append(CultureInfo.InvariantCulture, $"[{Escaper.EscapeUrlAsText(url, ctx)}]({Escaper.FormatUrl(url)})");
        }
        else
        {
            sb.Append(CultureInfo.InvariantCulture, $"[{label}]({Escaper.FormatUrl(url)})");
        }
    }

    private static void RenderImage(string alt, ImageSource source, InlineContext ctx, bool inLabel, StringBuilder sb)
    {
        switch (source)
        {
            case ImageSource.External e:
            {
                string a = Escaper.EscapeText(alt.Trim(), ctx, new EscapeOpts { InLabel = true });
                sb.Append(CultureInfo.InvariantCulture, $"![{a}]({Escaper.FormatUrl(e.Url)})");
                break;
            }
            case ImageSource.Asset or ImageSource.Unavailable:
                if (alt.Trim().Length != 0)
                    sb.Append(Escaper.EscapeText(alt.Trim(), ctx, new EscapeOpts { InLabel = inLabel }));
                break;
        }
    }

    /// Delimiters each suffix of runs emits, indexed by where the suffix starts.
    private static Delims[] DelimsAhead(List<Norm> runs, Ctx rc)
    {
        var suffix = new Delims[runs.Count + 1];
        for (int idx = runs.Count - 1; idx >= 0; idx--)
        {
            var d = suffix[idx + 1];
            d.Union(DelimsOf(runs[idx], rc));
            suffix[idx] = d;
        }
        return suffix;
    }

    private static Delims DelimsOf(Norm run, Ctx rc)
    {
        var d = new Delims();
        switch (run)
        {
            case Norm.Text t when t.Style.Code:
                d.Insert('`');
                break;
            case Norm.Text t when t.Style == Style.Plain:
                d.InsertClosers(t.Value);
                break;
            case Norm.Text t:
                if (t.Style.Bold || t.Style.Italic) d.Insert('*');
                if (t.Style.Strike) d.Insert('~');
                if (t.Value.Contains('`')) d.Insert('`');
                if (t.Value.Contains(']')) d.Insert(']');
                if (t.Value.Contains('$')) d.InsertClosers(ReplaceNonDollarNonSpace(t.Value));
                break;
            case Norm.Link l:
                if (l.Target is LinkTarget.Anchor a && rc.Anchors.Fragment(a.Id) is null)
                {
                    foreach (var r in Normalize(l.Content, rc)) d.Union(DelimsOf(r, rc));
                }
                else if (EmitsBacktick(l.Content) || TargetHasBacktick(l.Target))
                {
                    d.Insert('`');
                }
                break;
            case Norm.Image i:
                switch (i.Source)
                {
                    case ImageSource.External when i.Alt.Contains('`'):
                        d.Insert('`');
                        break;
                    case ImageSource.External:
                        break;
                    case ImageSource.Asset or ImageSource.Unavailable:
                        d.InsertClosers(i.Alt);
                        break;
                }
                break;
        }
        return d;
    }

    private static string ReplaceNonDollarNonSpace(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) sb.Append(c == '$' || char.IsWhiteSpace(c) ? c : 'x');
        return sb.ToString();
    }

    private static bool StartsWithSpace(Norm run) => run switch
    {
        Norm.Text t => t.Value.Length > 0 && char.IsWhiteSpace(t.Value[0]),
        Norm.LineBreak => true,
        _ => false,
    };

    private static bool TargetHasBacktick(LinkTarget target) => target switch
    {
        LinkTarget.External or LinkTarget.Relative => target.Value.Contains('`'),
        _ => false,
    };

    private static bool EmitsBacktick(IReadOnlyList<Inline> inlines)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case Inline.Text t:
                    if (t.Value.Contains('`') || (t.Style.Code && t.Value.Trim().Length != 0)) return true;
                    break;
                case Inline.Link l:
                    if (EmitsBacktick(l.Content) || TargetHasBacktick(l.Target)) return true;
                    break;
                case Inline.Image i:
                    if (i.Alt.Contains('`')) return true;
                    break;
            }
        }
        return false;
    }

    /// Emit a styled run, moving edge whitespace outside the delimiters.
    private static void RenderTextRun(string text, Style style, InlineContext ctx, EscapeOpts opts, StringBuilder sb)
    {
        if (style == Style.Plain)
        {
            bool atLineStart = sb.Length == 0 || sb[^1] == '\n';
            Escaper.AppendEscapedText(text.AsSpan(), ctx, opts with { AtLineStart = atLineStart }, sb);
            return;
        }
        ReadOnlySpan<char> span = text.AsSpan();
        int coreStart = span.Length - span.TrimStart().Length;
        int coreEnd = span.TrimEnd().Length;
        ReadOnlySpan<char> lead = span[..coreStart];
        ReadOnlySpan<char> core = span[coreStart..coreEnd];
        ReadOnlySpan<char> trail = span[coreEnd..];
        if (!lead.IsEmpty) sb.Append(lead);
        if (!core.IsEmpty)
        {
            if (style.Code)
            {
                PushCodeSpan(core.ToString(), ctx, sb);
            }
            else
            {
                Span<char> open = stackalloc char[5];
                int openLen = 0;
                if (style.Strike) { open[openLen++] = '~'; open[openLen++] = '~'; }
                if (style.Bold) { open[openLen++] = '*'; open[openLen++] = '*'; }
                if (style.Italic) { open[openLen++] = '*'; }
                sb.Append(open[..openLen]);
                Escaper.AppendEscapedText(core, ctx, new EscapeOpts { Styled = true, InLabel = opts.InLabel }, sb);
                for (int k = openLen - 1; k >= 0; k--) sb.Append(open[k]);
            }
        }
        if (!trail.IsEmpty) sb.Append(trail);
    }

    /// GFM inline math: $ hugging both ends of the source.
    public static void PushMathSpan(string tex, InlineContext ctx, StringBuilder sb)
    {
        var source = new StringBuilder(tex.Length);
        int backslashes = 0;
        foreach (char c in tex.Trim())
        {
            if (c == '\n') source.Append(' ');
            else if (c == '$' && backslashes % 2 == 0) source.Append("\\$");
            else source.Append(c);
            backslashes = c == '\\' ? backslashes + 1 : 0;
        }
        string src = source.ToString();
        if (ctx == InlineContext.TableCell)
        {
            var escaped = new StringBuilder(src.Length);
            int bs = 0;
            foreach (char c in src)
            {
                if (c == '|' && bs % 2 == 0) escaped.Append('\\');
                escaped.Append(c);
                bs = c == '\\' ? bs + 1 : 0;
            }
            src = escaped.ToString();
        }
        sb.Append('$').Append(src).Append('$');
    }

    public static void PushCodeSpan(string text, InlineContext ctx, StringBuilder sb)
    {
        text = text.Replace('\n', ' ');
        string fence = Escaper.BacktickFence(text, 1);
        string pad = text.StartsWith('`') || text.EndsWith('`') ? " " : "";
        if (ctx == InlineContext.TableCell) text = Escaper.EscapeCellCodeSpan(text);
        sb.Append(fence).Append(pad).Append(text).Append(pad).Append(fence);
    }
}
