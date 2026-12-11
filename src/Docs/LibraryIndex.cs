using System.Text.Json;
using OmlSearch.Index;
using OmlSearch.Models;

namespace OmlCli.Docs;

// The saved search index of the library (library\index.oml2, an OML2 segment of OmlSearch): the sections of every
// fetched file and their term postings, memory-mapped on open, so `oml doc --search --library` neither reads 2,600
// files nor tokenizes them again, and a warm open costs about a millisecond. The segment's signature holds the format,
// the oml version and each source's commit and fetch time: any change makes it stale, and the next search builds it
// again. The notes of the build (files skipped, limits reached) are saved next to it (index.oml2.notes.json). A cache
// only: a missing, stale or damaged file is rebuilt, and a failed save is ignored.
static class LibraryIndex
{
    const int Format = 4; // 4: OML2 segment plus notes file (3 and earlier: oml's own index.bin, deleted on the next fetch)
    // hybrid: the gated search's words-and-meaning index, in index-hybrid.oml2 (the words-only index.oml2 stays).
    static string FileOf(bool hybrid) => Path.Combine(Library.Root, hybrid ? "index-hybrid.oml2" : "index.oml2");
    static string File => FileOf(false);
    static string NotesFile => File + ".notes.json";

    static string Key(List<string> folders, SearchOptions options, bool hybrid) =>
        $"{Format}|{typeof(LibraryIndex).Assembly.GetName().Version}|{(hybrid ? SemanticModel.KeyPartOf(options.Embedder) : SemanticModel.KeyPart)}|" +
        string.Join(
            "|",
            folders.Select(
                f =>
                    Path.GetFileName(f) + "@" + Convert.ToHexString(
                        System.Security.Cryptography.SHA256.HashData(
                            System.IO.File.ReadAllBytes(Path.Combine(f, "source.json"))))[..16]));

    // The index of the fetched sources: the saved one when its key matches, else a new one (saved for the next search).
    public static SegmentSearchIndex Get(
        List<string> folders,
        List<string> notes,
        SearchOptions options,
        Func<List<string>, List<string>, List<SearchDocument>> read,
        bool hybrid = false)
    {
        var key = Key(folders, options, hybrid);
        var file = FileOf(hybrid);
        var notesFile = file + ".notes.json";
        try
        {
            var saved =
                JsonSerializer.Deserialize<string[]>(System.IO.File.ReadAllText(notesFile))
                ?? throw new InvalidDataException("no notes");
            var index = SegmentSearchIndex.OpenFile(file, options, key);
            notes.AddRange(saved);
            return index;
        }
        catch (Exception) { } // broad on purpose: a missing, stale or damaged file can fail in any reader; the index is then built again
        var built = new List<string>();
        var docs = read(folders, built);
        notes.AddRange(built);
        try
        {
            Directory.CreateDirectory(Library.Root);
            ParallelSegmentBuilder.BuildToFile(docs, file, options, key);
            System.IO.File.WriteAllText(notesFile, JsonSerializer.Serialize(built.ToArray()));
            return SegmentSearchIndex.OpenFile(file, options, key);
        }
        catch (Exception) { } // broad on purpose: a cache that cannot be saved only costs speed
        return SegmentSearchIndex.Build(docs, options);
    }

    // A fetch replaced a source: the next search must not use the old index, even when source.json looks the same.
    public static void Delete()
    {
        foreach (var f in new[]
        {
            File,
            NotesFile,
            FileOf(true),
            FileOf(true) + ".notes.json",
            Path.Combine(Library.Root, "index.bin")
        })
            BestEffort.DeleteFile(f);
    }
}
