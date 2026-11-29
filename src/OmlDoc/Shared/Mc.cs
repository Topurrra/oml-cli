using OmlDoc.Package.Xml;

namespace OmlDoc.Shared;

/// OOXML markup-compatibility (mc:AlternateContent) branch selection.
public static class Mc
{
    /// The first mc:Choice whose Requires namespaces are all supported,
    /// else the mc:Fallback.
    public static XmlElement? AlternateBranch(XmlElement alt, IReadOnlyList<string> supported)
    {
        foreach (var choice in alt.FindAll(Ns.Mc, "Choice"))
        {
            if (ChoiceSupported(choice, supported)) return choice;
        }
        return alt.Find(Ns.Mc, "Fallback");
    }

    private static bool ChoiceSupported(XmlElement choice, IReadOnlyList<string> supported)
    {
        // Requires prefixes were resolved to namespace URIs at parse time,
        // in the element's own lexical scope; an unresolved prefix stays
        // literal and matches nothing.
        if (choice.Attr(Ns.Mc, "Requires") is not { } requires) return true;
        foreach (var uri in requires.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!supported.Contains(uri)) return false;
        }
        return true;
    }
}
