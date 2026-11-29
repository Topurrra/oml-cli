using System.Text;

namespace OmlDoc.Package.Xml;

/// A DOM node: an element or a text run.
public abstract class XmlNode;

public sealed class XmlText(string value) : XmlNode
{
    public string Value = value;
}

public sealed class XmlAttr(string? ns, string local, string value)
{
    public string? Ns = ns;
    public string Local = local;
    public string Value = value;
}

/// An element with its resolved namespace URI (null when unqualified).
public sealed class XmlElement : XmlNode
{
    public string? Ns;
    public string Local = "";
    public List<XmlAttr> Attrs = [];
    public List<XmlNode> Children = [];

    public bool Is(string ns, string local) => Local == local && Ns == ns;

    /// Same-vocabulary lookup: the qualified attribute wins, an explicitly
    /// unqualified one with the same local name is accepted as leniency.
    /// Cross-vocabulary lookups (r:id, xml:id) must use AttrQualified.
    public string? Attr(string ns, string local) =>
        AttrQualified(ns, local) ?? AttrUnqualified(local);

    public string? AttrQualified(string ns, string local)
    {
        foreach (var a in Attrs)
            if (a.Local == local && a.Ns == ns) return a.Value;
        return null;
    }

    public string? AttrUnqualified(string local)
    {
        foreach (var a in Attrs)
            if (a.Local == local && a.Ns is null) return a.Value;
        return null;
    }

    public string? AttrAny(string local)
    {
        foreach (var a in Attrs)
            if (a.Local == local) return a.Value;
        return null;
    }

    public IEnumerable<XmlElement> ChildElems()
    {
        foreach (var n in Children)
            if (n is XmlElement e) yield return e;
    }

    public XmlElement? Find(string ns, string local)
    {
        foreach (var e in ChildElems())
            if (e.Is(ns, local)) return e;
        return null;
    }

    public IEnumerable<XmlElement> FindAll(string ns, string local)
    {
        foreach (var e in ChildElems())
            if (e.Is(ns, local)) yield return e;
    }

    /// All descendant nodes, depth-first in document order, iteratively.
    public IEnumerable<XmlNode> DescendantNodes()
    {
        var stack = new Stack<XmlNode>();
        for (int i = Children.Count - 1; i >= 0; i--) stack.Push(Children[i]);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is XmlElement e)
                for (int i = e.Children.Count - 1; i >= 0; i--) stack.Push(e.Children[i]);
            yield return node;
        }
    }

    public IEnumerable<XmlElement> DescendantElems()
    {
        foreach (var n in DescendantNodes())
            if (n is XmlElement e) yield return e;
    }

    public XmlElement? FirstDescendant(string ns, string local)
    {
        foreach (var e in DescendantElems())
            if (e.Is(ns, local)) return e;
        return null;
    }

    public IEnumerable<XmlElement> Descendants(string ns, string local)
    {
        foreach (var e in DescendantElems())
            if (e.Is(ns, local)) yield return e;
    }

    public IEnumerable<XmlElement> DescendantsAny(string local)
    {
        foreach (var e in DescendantElems())
            if (e.Local == local) yield return e;
    }

    /// Concatenated text of all descendant text nodes.
    public string Text()
    {
        var sb = new StringBuilder();
        foreach (var n in DescendantNodes())
            if (n is XmlText t) sb.Append(t.Value);
        return sb.ToString();
    }
}
