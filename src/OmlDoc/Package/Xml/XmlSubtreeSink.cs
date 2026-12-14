namespace OmlDoc.Package.Xml;

/// Receives subtrees that <see cref="XmlParser.ParseXml(byte[], XmlSubtreeSink?)"/> hands off
/// instead of keeping. `open` lists the open ancestors, outermost first; their children that
/// already closed are present. The list belongs to the parser: read it, never keep or change it.
public abstract class XmlSubtreeSink
{
    /// Asked for each element that opens outside a handed-off subtree.
    public abstract bool Detach(List<XmlElement> open, XmlElement elem);

    /// The handed-off element, complete, once it closes.
    public abstract void Closed(List<XmlElement> open, XmlElement elem);
}
