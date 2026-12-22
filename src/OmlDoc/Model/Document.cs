namespace OmlDoc.Model;

/// Where the source document places a note.
public enum NoteKind
{
    Footnote,
    Endnote,
    Comment,
}

/// Extracted document-level metadata.
public sealed class DocumentMetadata
{
    public string? Title { get; set; }
    public string? Author { get; set; }
    public string? Subject { get; set; }
    public string? Created { get; set; }
    public string? Modified { get; set; }

    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Title) &&
        string.IsNullOrWhiteSpace(Author) &&
        string.IsNullOrWhiteSpace(Subject) &&
        string.IsNullOrWhiteSpace(Created) &&
        string.IsNullOrWhiteSpace(Modified);
}

/// Footnote, endnote, or comment body, referenced from text by Inline.NoteRef.
public sealed class Note
{
    public string Id { get; set; } = "";
    public NoteKind Kind { get; set; }
    public List<Block> Blocks { get; set; } = [];
}

/// One-based page and optional bounds in PDF points.
public sealed record ExtractionWarning(int Page, string Code, float[]? Bbox = null, bool Incomplete = false);

/// A parsed document: its body, metadata, headers/footers, notices, notes, and embedded assets.
public sealed class Document
{
    public int? PageCount { get; internal set; }
    public List<ExtractionWarning> ExtractionWarnings { get; } = [];
    public DocumentMetadata? Metadata { get; set; }
    public List<Block> Blocks { get; set; } = [];
    public List<Block> HeadersAndFooters { get; set; } = [];
    public List<string> Notices { get; set; } = [];
    public List<Note> Notes { get; set; } = [];
    public List<Asset> Assets { get; set; } = [];
}
