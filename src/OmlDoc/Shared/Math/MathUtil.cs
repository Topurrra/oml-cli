using OmlDoc.Model;

namespace OmlDoc.Shared;

public static class MathUtil
{
    /// The equations of a paragraph that holds nothing else, for formats
    /// whose math paragraphs arrive as inline content: such a paragraph is
    /// displayed math, one block per equation. Null when the paragraph holds
    /// anything besides math, line breaks and blank text.
    public static List<string>? MathLines(IReadOnlyList<Inline> inlines)
    {
        var lines = new List<string>();
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case Inline.Math m: lines.Add(m.Tex); break;
                case Inline.LineBreak: break;
                case Inline.Text t when t.Value.Trim().Length == 0: break;
                default: return null;
            }
        }
        return lines.Count > 0 ? lines : null;
    }
}
