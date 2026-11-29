using OmlDoc.Model;

namespace OmlDoc.Shared;

/// Tri-state style delta used during cascade resolution. A property is
/// either explicitly on, explicitly off, or unset (inherit); only after the
/// full cascade is a delta collapsed into the model's resolved Style.
public readonly record struct StyleDelta(bool? Bold = null, bool? Italic = null, bool? Strike = null, bool? Code = null)
{
    /// Overlay child on this: an explicit child value (on or off) wins;
    /// unset inherits.
    public StyleDelta Merge(StyleDelta child) => new(
        child.Bold ?? Bold,
        child.Italic ?? Italic,
        child.Strike ?? Strike,
        child.Code ?? Code);

    public Style Apply(Style baseStyle) => new(
        Bold ?? baseStyle.Bold,
        Italic ?? baseStyle.Italic,
        Strike ?? baseStyle.Strike,
        Code ?? baseStyle.Code);

    public Style Resolve() => Apply(Style.Plain);
}

public static class Delta
{
    /// Drop from every run the emphasis baseStyle already carries. A heading
    /// style defines its own typography, so its runs should carry only what
    /// they add beyond it.
    public static void RebaseEmphasis(IList<Inline> inlines, Style baseStyle)
    {
        if (baseStyle == Style.Plain) return;
        for (int i = 0; i < inlines.Count; i++)
        {
            switch (inlines[i])
            {
                case Inline.Text t:
                    inlines[i] = t with
                    {
                        Style = new Style(
                            t.Style.Bold && !baseStyle.Bold,
                            t.Style.Italic && !baseStyle.Italic,
                            t.Style.Strike && !baseStyle.Strike,
                            t.Style.Code),
                    };
                    break;
                case Inline.Link l:
                    var content = l.Content.ToList();
                    RebaseEmphasis(content, baseStyle);
                    inlines[i] = l with { Content = content };
                    break;
            }
        }
    }
}
