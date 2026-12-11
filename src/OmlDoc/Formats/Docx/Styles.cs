using OmlDoc.Model;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Docx;

/// Per-property parity of `true` toggle specifications in a style chain.
/// Bold/italic/strike are toggle properties (ECMA-376 17.7.3): a `true`
/// specification flips the inherited value and a `false` one leaves it
/// unchanged, so the layers contribute a parity XORed over docDefaults.
public readonly record struct Toggles(bool Bold, bool Italic, bool Strike)
{
    public Toggles Xor(Toggles other) =>
        new(Bold ^ other.Bold, Italic ^ other.Italic, Strike ^ other.Strike);

    public Style ApplyOver(Style baseStyle) =>
        new(baseStyle.Bold ^ Bold, baseStyle.Italic ^ Italic, baseStyle.Strike ^ Strike, baseStyle.Code);
}

/// A heading specification found along a style chain. A null Level is the
/// explicit off value (outlineLvl 9), which stops inheritance.
public sealed record HeadingSpec(byte? Level);

public sealed class Styles
{
    private readonly StyleChains<XmlElement> _chains = new();

    /// docDefaults as absolute values (the base the toggles flip over).
    public Style DocDefaults { get; }

    private Styles(StyleChains<XmlElement> chains, Style docDefaults)
    {
        _chains = chains;
        DocDefaults = docDefaults;
    }

    public static Styles ParseOpt(XmlElement? root) => root is null ? new Styles(new(), Style.Plain) : Parse(root);

    public static Styles Parse(XmlElement root)
    {
        var chains = new StyleChains<XmlElement>();
        foreach (var style in root.FindAll(Ns.W, "style"))
        {
            if (style.Attr(Ns.W, "styleId") is { } id)
                chains.Insert(id, style, style.Find(Ns.W, "basedOn")?.Attr(Ns.W, "val"));
        }
        var docDefaults = root.Find(Ns.W, "docDefaults")?.Find(Ns.W, "rPrDefault")?.Find(Ns.W, "rPr") is { } rpr
            ? RprDelta(rpr).Resolve()
            : Style.Plain;
        return new Styles(chains, docDefaults);
    }

    /// The parity of `true` toggle specifications along a style's basedOn chain.
    public Toggles RunToggles(string id)
    {
        var parity = new Toggles();
        _chains.Walk<object>(id, style =>
        {
            if (style.Find(Ns.W, "rPr") is { } rpr)
            {
                parity = parity.Xor(new Toggles(
                    OnOff(rpr, "b") == true,
                    OnOff(rpr, "i") == true,
                    OnOff(rpr, "strike") == true || OnOff(rpr, "dstrike") == true));
            }
            return null;
        });
        return parity;
    }

    /// Heading level a paragraph style resolves to, from its name
    /// (`heading N`, `Title`) or an outlineLvl, inherited through basedOn.
    public HeadingSpec? HeadingLevel(string id) =>
        _chains.Walk<HeadingSpec>(id, style =>
        {
            var name = (style.Find(Ns.W, "name")?.Attr(Ns.W, "val") ?? "").ToLowerAscii();
            if (name.StartsWith("heading ", StringComparison.Ordinal) &&
                byte.TryParse(
                    name["heading ".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture, out var level))
            {
                return new HeadingSpec(level);
            }
            if (name == "title") return new HeadingSpec(1);
            if (style.Find(Ns.W, "pPr")?.Find(Ns.W, "outlineLvl")?.Attr(Ns.W, "val") is not { } raw ||
                !byte.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var outline))
            {
                return null;
            }
            return new HeadingSpec(outline < 9 ? (byte)(outline + 1) : null);
        });

    /// The block container a paragraph style names, inherited through basedOn.
    public BlockStyle? BlockStyleFor(string id) =>
        _chains.Walk<BlockStyle?>(id, style =>
            style.Find(Ns.W, "name")?.Attr(Ns.W, "val") is { } name ? BlockStyles.FromStyleName(name) : null);

    /// The numId a paragraph style contributes, inherited through basedOn. An
    /// ilvl inside a style's numPr is ignored per ECMA-376 17.3.1.19.
    public ulong? StyleNumPr(string id) =>
        _chains.Walk<ulong?>(id, style =>
            style.Find(Ns.W, "pPr")?.Find(Ns.W, "numPr")?.Find(Ns.W, "numId")?.Attr(Ns.W, "val") is { } v &&
            ulong.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var numId)
                ? numId
                : null);

    /// The numbering level a paragraph style binds to: the first style along
    /// the basedOn chain that one of the instance's abstract levels references.
    public int? StyleNumberingLevel(string id, Instance instance) =>
        _chains.Walk<int?>(id, style =>
            style.Attr(Ns.W, "styleId") is { } styleId ? instance.StyleLevel(styleId) : null);

    /// The numId referenced by a numbering style's own numPr, without inheritance.
    public ulong? DirectNumId(string id) =>
        _chains.Definition(id)?.Find(Ns.W, "pPr")?.Find(Ns.W, "numPr")?.Find(Ns.W, "numId")
            ?.Attr(Ns.W, "val") is { } v &&
        ulong.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var numId)
            ? numId
            : null;

    /// A w:rPr element as a tri-state delta - used only for direct run
    /// formatting, where specifications are absolute on/off.
    public static StyleDelta RprDelta(XmlElement rpr)
    {
        bool? s = OnOff(rpr, "strike"), d = OnOff(rpr, "dstrike");
        return new StyleDelta(
            OnOff(rpr, "b"),
            OnOff(rpr, "i"),
            s is not null || d is not null ? (s ?? false) || (d ?? false) : null);
    }

    /// ST_OnOff: 1/true/on (or no value) are true; 0/false/off are false; an
    /// absent element is unspecified.
    public static bool? OnOff(XmlElement parent, string name)
    {
        var elem = parent.Find(Ns.W, name);
        if (elem is null) return null;
        return elem.Attr(Ns.W, "val") is not ("0" or "false" or "off" or "none");
    }
}
