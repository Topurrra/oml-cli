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
        var attrs = Attrs;
        for (int i = 0; i < attrs.Count; i++)
        {
            var a = attrs[i];
            if (a.Local == local && a.Ns == ns) return a.Value;
        }
        return null;
    }

    public string? AttrUnqualified(string local)
    {
        var attrs = Attrs;
        for (int i = 0; i < attrs.Count; i++)
        {
            var a = attrs[i];
            if (a.Local == local && a.Ns is null) return a.Value;
        }
        return null;
    }

    public string? AttrAny(string local)
    {
        var attrs = Attrs;
        for (int i = 0; i < attrs.Count; i++)
        {
            var a = attrs[i];
            if (a.Local == local) return a.Value;
        }
        return null;
    }

    public IEnumerable<XmlElement> ChildElems()
    {
        foreach (var n in Children)
            if (n is XmlElement e) yield return e;
    }

    public XmlElement? Find(string ns, string local)
    {
        var children = Children;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is XmlElement e && e.Local == local && e.Ns == ns) return e;
        }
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
        var children = Children;
        if (children.Count == 0) return "";
        if (children.Count == 1)
        {
            if (children[0] is XmlText singleText) return singleText.Value;
            if (children[0] is XmlElement singleElem) return singleElem.Text();
            return "";
        }

        bool allText = true;
        int totalLen = 0;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is XmlText xt) totalLen += xt.Value.Length;
            else { allText = false; break; }
        }
        if (allText)
        {
            var sbFlat = new StringBuilder(totalLen);
            for (int i = 0; i < children.Count; i++) sbFlat.Append(((XmlText)children[i]).Value);
            return sbFlat.ToString();
        }

        var sb = new StringBuilder();
        var stack = new Stack<XmlNode>();
        for (int i = children.Count - 1; i >= 0; i--) stack.Push(children[i]);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is XmlText t) sb.Append(t.Value);
            else if (node is XmlElement e)
            {
                var ec = e.Children;
                for (int i = ec.Count - 1; i >= 0; i--) stack.Push(ec[i]);
            }
        }
        return sb.ToString();
    }
}
