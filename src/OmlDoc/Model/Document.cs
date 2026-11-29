namespace OmlDoc.Model;

/// Where the source document places a note.
public enum NoteKind
{
    Footnote,
    Endnote,
}

/// Footnote or endnote body, referenced from text by Inline.NoteRef.
public sealed class Note
{
    public string Id { get; set; } = "";
    public NoteKind Kind { get; set; }
    public List<Block> Blocks { get; set; } = [];
}

/// A parsed document: its body, its notes, and the bytes of everything it embedded.
public sealed class Document
{
    public List<Block> Blocks { get; set; } = [];
    public List<Note> Notes { get; set; } = [];
    public List<Asset> Assets { get; set; } = [];
}
