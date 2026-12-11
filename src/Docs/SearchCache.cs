using OmlCli.Shared.Search;
using OmlSearch.Adapters.OutSystems;
using OmlSearch.Index;
using OmlSearch.Models;

namespace OmlCli.Docs;

// The saved index of oml's own docs (search-index.oml2 next to the usage log): `oml doc --search` and `oml spec
// --search` are run many times per task, and building the corpus and its index from the embedded files cost most of
// each call. The file is an OML2 segment of the user's OmlSearch, memory-mapped on open (no parsing, under a
// millisecond). Its signature is the format and the assembly's module version id, which changes with every build and so
// with the embedded docs; company skills are not in it, because they never enter this index (WithCompany ranks them
// from the installed files on every search). It is always on, in %LOCALAPPDATA%\oml-cli. A cache only: whatever goes
// wrong with the file means "build as before", nothing is thrown, and the save is a temp file moved over the old one,
// so parallel runs are safe.
static class SearchCache
{
    const int Format = 2; // 2: OML2 segment (1: oml's own binary index, search-index.bin, no longer read)

    // The options of oml's docs: the OutSystems domain pack (synonyms, concept links, glossary entries as documents,
    // kind ranks). Hybrid search: the bundled Model2Vec model is the Embedder when search.semantic allows it and the
    // file loads (SemanticModel), else none: the old lexical search, exactly. No network either way.
    internal static SearchOptions Options => new()
    {
        DomainPack = OmlDomainPack.Instance,
        Embedder = SemanticModel.Embedder,
        Fusion = SemanticModel.Fusion,
        ParseOperators = false
    };

    static string? File => Locations.SearchCache;

    // The saved file of another index of this cache (the notes of docs.folders: DocNotes), next to the docs one, or
    // null when the cache is off. Same naming as Get's part and hybrid.
    internal static string? PartFile(string part, bool hybrid) =>
        File is { } f ? f + "." + part + (hybrid ? ".hybrid" : "") : null;

    // hybrid: the words-and-meaning index of the gated search (options.Embedder is the model): its own file next to the
    // words-only one, so a gated search that is weak twice reads it again instead of embedding the docs, and the two
    // never replace each other. part: another index of oml's own embedded files (FrontendSkills: "frontend") in its own
    // file next to the docs one (search-index.oml2.frontend), same signature rules; null is the docs index.
    public static SegmentSearchIndex Get(
        Func<List<SearchDocument>> build, SearchOptions options, bool hybrid = false, string? part = null)
    {
        var file = File;
        if (file is not null && part is not null) file += "." + part;
        if (file is not null && hybrid) file += ".hybrid";
        if (file is null) return SegmentSearchIndex.Build(build(), options);
        var key =
            $"{Format}|{typeof(SearchCache).Module.ModuleVersionId}|{(hybrid ? SemanticModel.KeyPartOf(options.Embedder) : SemanticModel.KeyPart)}";
        try { return SegmentSearchIndex.OpenFile(file, options, key); }
        catch (Exception) { } // broad on purpose: a missing, locked or damaged file can fail in any reader; the index is then built again
        var docs = build();
        try
        {
            ParallelSegmentBuilder.BuildToFile(docs, file, options, key);
            return SegmentSearchIndex.OpenFile(file, options, key);
        }
        catch (Exception) { } // broad on purpose: a cache that cannot be saved only costs speed; the index lives in memory for this run
        return SegmentSearchIndex.Build(docs, options);
    }
}
