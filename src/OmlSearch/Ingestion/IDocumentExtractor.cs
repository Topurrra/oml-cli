using OmlSearch.Models;

namespace OmlSearch.Ingestion;

/// <summary>
/// Domain-neutral hook for extracting searchable documents from file formats the built-in scanner
/// does not parse natively (for example Office/PDF via an external converter). Implementations live
/// outside the core so the engine stays free of format-specific and vendor dependencies.
/// </summary>
public interface IDocumentExtractor
{
    /// <summary>
    /// Returns true when this extractor can handle the given file extension (including the leading dot).
    /// </summary>
    bool CanHandle(string extension);

    /// <summary>
    /// Extracts zero or more searchable documents from a file, given its absolute and folder-relative paths.
    /// </summary>
    IReadOnlyList<SearchDocument> Extract(string filePath, string relativePath);
}
