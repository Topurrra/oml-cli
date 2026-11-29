using OmlDoc.Model;

namespace OmlDoc.Shared;

/// One piece of a level's number text: literal characters, or the current
/// number of a (zero-based) level.
public abstract record NumberText
{
    public sealed record Literal(string Text) : NumberText;
    public sealed record Level(byte Index) : NumberText;
}

/// A level's resolved number pattern.
public sealed record NumberPattern
{
    /// Empty = no pattern known; the marker kind's default label applies.
    public IReadOnlyList<NumberText> Text { get; init; } = [];

    /// Legal numbering (w:isLgl, LVLF fLegal): referenced levels render as
    /// decimal regardless of their own format.
    public bool Legal { get; init; }
}

/// Shared list-number pattern IR. Every frontend resolves its native syntax
/// onto this one form; rendering returns null when the pattern reproduces
/// the default label so native Markdown numbering is used when faithful.
public static class Numbering
{
    /// Parse WordprocessingML-style percent patterns (%1-%9 level
    /// references, everything else literal) into pattern tokens.
    public static List<NumberText> ParsePercentPattern(string text)
    {
        var output = new List<NumberText>();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '%' && i + 1 < text.Length && text[i + 1] is >= '1' and <= '9')
            {
                output.Add(new NumberText.Level((byte)(text[i + 1] - '1')));
                i++;
                continue;
            }
            if (output.Count > 0 && output[^1] is NumberText.Literal lit)
                output[^1] = new NumberText.Literal(lit.Text + c);
            else
                output.Add(new NumberText.Literal(c.ToString()));
        }
        return output;
    }

    /// Render a pattern against the current sequence values. levelMarker and
    /// levelValue supply each referenced level's marker kind and current
    /// ordinal. Null when the result matches the default label produced from
    /// the own level's marker and value.
    public static string? CompositeLabel(
        NumberPattern pattern,
        MarkerKind ownMarker,
        ulong ownValue,
        Func<int, MarkerKind> levelMarker,
        Func<int, ulong> levelValue)
    {
        if (pattern.Text.Count == 0) return null;
        var sb = new System.Text.StringBuilder();
        foreach (var piece in pattern.Text)
        {
            switch (piece)
            {
                case NumberText.Literal lit:
                    sb.Append(lit.Text);
                    break;
                case NumberText.Level l:
                    var kind = pattern.Legal ? MarkerKind.Decimal : levelMarker(l.Index);
                    sb.Append(kind.Ordinal(levelValue(l.Index)));
                    break;
            }
        }
        var rendered = sb.ToString();
        return rendered == ownMarker.Label(ownValue) ? null : rendered;
    }
}
