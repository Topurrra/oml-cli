namespace OmlDoc.Model;

/// One span of inline content.
public abstract record Inline
{
    public sealed record Text(string Value, Style Style) : Inline;
    public sealed record Link(IReadOnlyList<Inline> Content, LinkTarget Target) : Inline;
    public sealed record Image(string Alt, ImageSource Source) : Inline;
    public sealed record Anchor(string Id) : Inline;
    public sealed record NoteRef(string Id) : Inline;
    public sealed record LineBreak() : Inline;
    public sealed record Math(string Tex) : Inline;
    public sealed record Checkbox(bool Checked) : Inline;

    /// Unstyled text.
    public static Inline Plain(string text) => new Text(text, Style.Plain);

    /// The Markdown task-list token for a checkbox state.
    public static string CheckboxText(bool isChecked) => isChecked ? "[x]" : "[ ]";

    /// Flatten inlines to text, dropping styling/links but keeping link text,
    /// image alt text, and formula source. Line breaks become newlines; anchors
    /// and note references contribute nothing.
    public static string ToPlainText(IReadOnlyList<Inline> inlines)
    {
        var sb = new System.Text.StringBuilder();
        Collect(inlines, sb);
        return sb.ToString();
    }

    private static void Collect(IReadOnlyList<Inline> inlines, System.Text.StringBuilder sb)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case Text t: sb.Append(t.Value); break;
                case Link l: Collect(l.Content, sb); break;
                case Image i: sb.Append(i.Alt); break;
                case Math m: sb.Append(m.Tex); break;
                case Checkbox c: sb.Append(CheckboxText(c.Checked)); break;
                case LineBreak: sb.Append('\n'); break;
                case Anchor or NoteRef: break;
            }
        }
    }

    /// True when nothing here would render as visible content. An image, note
    /// reference, or checkbox always counts as content.
    public static bool AreEmpty(IReadOnlyList<Inline> inlines)
    {
        foreach (var i in inlines)
        {
            switch (i)
            {
                case Text t:
                    if (t.Value.Trim().Length != 0) return false;
                    break;
                case Link l:
                    if (!(l.Target.IsEmpty && AreEmpty(l.Content))) return false;
                    break;
                case Image or NoteRef or Checkbox:
                    return false;
                case Math m:
                    if (m.Tex.Trim().Length != 0) return false;
                    break;
                case Anchor or LineBreak:
                    break;
            }
        }
        return true;
    }
}
