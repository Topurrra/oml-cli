using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Project;
using OmlCli.Shared.Search;
using OmlCli.Shared.Terminal;
#if !OML_READONLY
using OmlCli.Skills;
#endif
using OmlCli.Specs;
using OmlSearch.Adapters.OutSystems;
using OmlSearch.Index;
using OmlSearch.Models;

namespace OmlCli.Docs;

// `oml doc --search` and `oml spec --search`: one ranked search over everything the CLI knows without Service Studio.
// The corpus is built in memory from the embedded files: every `oml doc` topic split into sections (and table rows),
// every warnings.md row, the spec reference sections and its key index, and every recipe's header and keys.
// Each hit says how to open the whole answer: an `oml doc`, `oml spec` or `oml doc warning` command, or a recipe path.
static partial class DocSearch
{
    const string Usage =
        "Usage: oml doc --search \"<words>\" [--top N] [--explain] [--in <folder of .md files and documents> | --library]";
    const int DefaultTop = 3, MaxTop = 20;

    static List<SearchDoc>? corpus;
    static SegmentSearchIndex? index, fresh;
    // The entries of the docs themselves. The glossary entries (an everyday word that finds the concept's section) are
    // not in it: the engine adds them from its OutSystems domain pack when it builds an index (GlossaryDocs), as
    // documents of the same ids ("glossary:<concept>"); GlossaryEntries() lists them for --search-list.
    internal static List<SearchDoc> Corpus => corpus ??= Build();
    // Index is the saved one when there is one (SearchCache); its entries are not the Corpus objects, so
    // --search-verify, which must test the build itself, uses Fresh.
    internal static SegmentSearchIndex Index => index ??=
        SearchCache.Get(() => SearchDoc.All(Corpus), SearchCache.Options);
    static SegmentSearchIndex Fresh => fresh ??= SegmentSearchIndex.Build(SearchDoc.All(Corpus), SearchCache.Options);

    // The words of the docs (and the glossary entries): the typo fixes of --search-terms and the merges of
    // --search-stems.
    static SearchVocabulary? vocabulary;
    static SearchVocabulary Vocabulary => vocabulary ??=
        new SearchVocabulary(Corpus.Select(d => d.ToDocument()).Concat(GlossaryEntries()));

    // The glossary entries the engine adds to an index of the Corpus (the same documents it searches).
    static IReadOnlyList<SearchDocument> GlossaryEntries() =>
        OmlDomainPack.Instance.BuildGlossaryDocuments(
            Corpus.GroupBy(d => d.Id).ToDictionary(g => g.Key, g => g.First().ToDocument(), StringComparer.Ordinal));

    static int Fail(string message) { Console.Error.WriteLine(message); return 2; }

    // args: the words of the query (one or several arguments), --top N, --in <folder>. specOnly: `oml spec --search`.
    public static int Run(string[] args, bool specOnly)
    {
        var words = new List<string>();
        var top = DefaultTop;
        string? folder = null;
        var library = false;
        var explain = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--top")
            {
                if (i + 1 >= args.Length
                    || !int.TryParse(args[++i], System.Globalization.CultureInfo.InvariantCulture, out top) || top < 1
                    || top > MaxTop) return Fail($"--top takes a number from 1 to {MaxTop}. {Usage}");
            }
            else if (args[i] == "--explain") explain = true;
            else if (args[i] == "--library" && !specOnly) library = true;
            else if (args[i] == "--in" && !specOnly)
            {
                if (i + 1 >= args.Length) return Fail(Usage);
                folder = args[++i];
            }
            else if (args[i].StartsWith("--", StringComparison.Ordinal))
                return Fail(CliUsage.UnknownOption("doc", args[i]));
            else words.Add(args[i]);
        }
        var query = string.Join(" ", words).Trim();
        if (query.Length == 0) return Fail(specOnly ? "Usage: oml spec --search \"<words>\" [--top N]" : Usage);
        SegmentSearchIndex searched;
        var notes = new List<string>();
        if (library && folder is not null) return Fail($"--in and --library do not go together. {Usage}");
        if (library)
        {
            // docs.library off: refused here too, whichever route called (ProjectConfig.Gate).
            if (ProjectConfig.Refuse(["doc", "--search", "--library"]) is { } refused) return refused;
            var folders = Library.Folders();
            if (folders.Count == 0)
                return Fail("No library yet. Run 'oml doc library fetch' first (it downloads the OutSystems 11 docs).");
            try { searched = LibraryIndex(folders, notes); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException
                or System.Security.SecurityException)
            { return Fail($"Cannot read the library at {Library.Root}: {e.Message}"); }
        }
        else if (folder is null) searched = Index;
        else
        {
            if (!Directory.Exists(folder)) return Fail($"Folder not found: {Path.GetFullPath(folder)}");
            try
            {
                searched =
                    SegmentSearchIndex.Build(
                        SearchDoc.All(Folder(folder, notes, MaxFiles, MaxBytes, "file")), SearchCache.Options);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException
                or System.Security.SecurityException)
            { return Fail($"Cannot read {folder}: {e.Message}"); }
        }
        Func<SearchDocument, bool>? only = specOnly ? d => d.Kind is "spec" or "key" : null;
        var found = searched.Ask(query, top, only);
        var hits = found.Hits.ToList();
        // Weak is judged on this index's own hits; a strong company match makes the answer not weak.
        var weak = hits.Count > 0 && found.Weak;
        // search.semantic: gated. The words-only search above came first; only when it is weak (the engine's Weak; no
        // hit at all stays "No match": the model would always find something) is the search repeated by words and
        // meaning, and that result is the answer. The answer stays weak: the words-only search was weak, and the
        // measure (tests/search-check.ps1, gated) shows the hybrid result's own weak flag hides unanswerable questions
        // (blind4 4 of 4 flagged by words, 3 of 4 by the hybrid flag), so the stricter of the two holds.
        if (hits.Count > 0 && found.Weak && SemanticModel.GatedEmbedder is { } meaning)
        {
            try
            {
                hits = SecondIndex(library, folder, meaning).Ask(query, top, only).Hits.ToList();
                weak = hits.Count > 0;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException
                or System.Security.SecurityException or InvalidOperationException)
            { notes.Add($"Semantic search (gated) could not run ({e.Message}); the words-only result stands."); }
        }
#if !OML_READONLY
        if (!specOnly && !library && folder is null && WithCompany(query, top, hits) is { } merged)
            (hits, weak) = (merged.Hits, weak && !merged.Strong);
        if (!specOnly && !library && folder is null) hits = FrontendSkills.WithBest(query, hits);
#endif
        // docs.folders: the user's notes folders are searched too; each hit then says its source ("oml" or the folder's
        // name).
        List<DocNotes.Note>? noteHits = null;
        if (!specOnly && !library && folder is null && DocNotes.Folders(notes) is { Count: > 0 } noteFolders)
        {
            var (found2, noteWeak) = DocNotes.Search(noteFolders, query, top, notes);
            noteHits = found2;
            if (noteHits.Count > 0) weak = weak && noteWeak;
        }
        var hitsNode = HitsNode(hits, noteHits, top);
        if (SemanticModel.Note is { } modelNote) notes.Add(modelNote);
        var answer = Answer(query, hitsNode, notes, weak, specOnly, plainDocs: !library && folder is null);
        // Explain the actual visible result, including merged company and folder hits.
        if (explain && hitsNode.FirstOrDefault() is JsonObject first)
        {
            var title = first["title"]?.ToString() ?? "";
            var snippet = first["snippet"]?.ToString() ?? "";
            var visibleTerms = SearchText.Terms(query).Distinct(StringComparer.OrdinalIgnoreCase).Take(64).ToArray();
            JsonArray Matches(string text)
            {
                var terms = SearchText.Terms(text).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return new JsonArray(visibleTerms.Where(terms.Contains).Select(w => (JsonNode)JsonValue.Create(w)!).ToArray());
            }
            answer["explanation"] = new JsonObject
            {
                ["titleMatches"] = Matches(title), ["snippetMatches"] = Matches(snippet),
                ["weak"] = weak, ["scope"] = "Visible words in the first hit. Ranking also uses indexed fields and expansions."
            };
        }
        TerminalOutput.PrintNode(answer);
        return 0;
    }

    // The index of words and meaning for the same source the words-only search used.
    static SegmentSearchIndex SecondIndex(bool library, string? folder, OmlSearch.Semantic.ITextEmbedder meaning) =>
        library ? LibraryIndex(Library.Folders(), [], meaning)
        : folder is null
            ? SearchCache.Get(
                () => SearchDoc.All(Corpus), SearchCache.Options with { Embedder = meaning }, hybrid: true)
        : SegmentSearchIndex.Build(
            SearchDoc.All(Folder(folder, [], MaxFiles, MaxBytes, "file")),
            SearchCache.Options with { Embedder = meaning });

    // Without folders: the hits exactly as before. With them: DocNotes.Merge (every hit has a source).
    static JsonArray HitsNode(List<SearchHit> hits, List<DocNotes.Note>? noteHits, int top) =>
        noteHits is null
            ? new JsonArray(hits.Select(h => (JsonNode)new JsonObject
            {
                ["kind"] = h.Document.Kind,
                ["title"] = h.Document.Title,
                ["open"] = h.Document.Open,
                ["snippet"] = h.Snippet,
                ["score"] = h.Score,
            }).ToArray())
            : DocNotes.Merge(hits, noteHits, top);

    static JsonObject Answer(
        string query, JsonArray hitsNode, List<string> notes, bool weak, bool specOnly, bool plainDocs)
    {
        var result = new JsonObject { ["query"] = query, ["hits"] = hitsNode };
        if (notes.Count > 0)
            result["notes"] = new JsonArray(notes.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
        if (hitsNode.Count == 0)
            result["hint"] =
                specOnly ? "No match. 'oml spec' lists every key."
                : "No match. 'oml doc' lists the topics; 'oml spec' lists the spec keys.";
        else if (weak)
        {
            result["weak"] = true;
            result["hint"] =
                "Weak match: rephrase with OutSystems terms (entity, screen, aggregate, ...) or open the top hits; the docs may not cover this."
                + (plainDocs ? " A platform question (Service Center, servers, errors)? Add --library." : "");
        }
        return result;
    }

#if !OML_READONLY
    // Skills (oml skills) override OutSystems best practices, so their hits come first: all of them when the
    // company match is not weak, else only a company hit that scores at least as high as the best oml hit.
    static (List<SearchHit> Hits, bool Strong)? WithCompany(string query, int top, List<SearchHit> hits)
    {
        var skills = CompanySkills.Installed();
        if (skills.Count == 0) return null;
        var docs =
            skills.SelectMany(
                s =>
                    Markdown(
                        CompanySkills.Text(s.Value),
                        s.Key,
                        CompanySkills.Kind,
                        slug => slug is null ? $"oml doc {s.Key}" : $"oml doc {s.Key}#{slug}",
                        rows: true)).ToList();
        using var company = SegmentSearchIndex.Build(SearchDoc.All(docs), SearchCache.Options);
        var result = company.Ask(query, top);
        var found = result.Hits.ToList();
        var strong = found.Count > 0 && !result.Weak;
        if (!strong) found = found.Take(1).Where(h => hits.Count == 0 || h.Score >= hits[0].Score).ToList();
        return (found.Concat(hits).Take(top).ToList(), strong);
    }
#endif

    static List<SearchDoc> Build()
    {
        var docs = new List<SearchDoc>();
        foreach (var topic in DocCommand.Topics())
            docs.AddRange(
                Markdown(
                    DocCommand.Text(topic),
                    topic,
                    "doc",
                    slug => slug is null ? $"oml doc {topic}" : $"oml doc {topic}#{slug}",
                rows: topic != "warnings", numbered: topic == "rules"));
        foreach (var row in WarningTable.Rows)
        {
            var name = row.Ids.FirstOrDefault() ?? row.Title;
            docs.Add(new SearchDoc
            {
                Id = "warn:" + (row.Ids.FirstOrDefault() ?? SearchText.Norm(row.Title)),
                Kind = "warning",
                Title = row.Ids.Length > 0 ? $"{row.Title} ({string.Join(", ", row.Ids)})" : row.Title,
                Open = row.Ids.Length > 0 ? $"oml doc warning {name}" : $"oml doc warning \"{row.Title}\"",
                Keys = string.Join(" ", row.Ids) + "\n" + row.Section,
                Names = row.Ids,
                Body = $"{Plain(row.Cause)} Fix: {Plain(row.Fix)}",
                Parent = "warnings#" + SpecDocs.Slug(row.Section), // a row ranked above its warnings.md section hides the section
            });
        }
#if !OML_READONLY
        docs.AddRange(Spec());
        docs.AddRange(Recipes());
        docs.AddRange(Commands());
#endif
        // Ids are unique: the benchmark and the verification name hits by id.
        foreach (var group in docs.GroupBy(d => d.Id).Where(g => g.Count() > 1))
        {
            var n = 1;
            foreach (var d in group.Skip(1)) d.Id += "~" + ++n;
        }
        return docs;
    }

    // The library's saved index (LibraryIndex.cs), built from the fetched files when it is missing or stale.
    // meaning: the gated search's second step, the index of words and meaning (its own file).
    internal static SegmentSearchIndex LibraryIndex(
        List<string> folders, List<string> notes, OmlSearch.Semantic.ITextEmbedder? meaning = null) =>
        OmlCli.Docs.LibraryIndex.Get(
            folders,
            notes,
            meaning is null ? LibraryOptions : LibraryOptions with { Embedder = meaning },
            (fs, ns) => SearchDoc.All(fs.SelectMany(f => Folder(f, ns, LibraryFiles, LibraryBytes, "library"))),
            hybrid: meaning is not null);

    // Concept links count more here than in oml's own docs: the library is large and written in OutSystems words, so a
    // question in everyday words needs them (chosen on a tune set and checked on two others).
    static SearchOptions LibraryOptions => new()
    {
        ConceptWeight = 0.5,
        DomainPack = OmlDomainPack.Instance,
        Embedder = SemanticModel.Embedder,
        Fusion = SemanticModel.Fusion,
        ParseOperators = false
    };

    // How far --in and --library read (not what they return): about 0.08 s per MB of text, so 64 MB is about 5 s.
    const int MaxFiles = 10000, LibraryFiles = 10000;
    const long MaxBytes = 64 * 1024 * 1024, LibraryBytes = 64 * 1024 * 1024;

    // --in: the .md files of a folder (and its subfolders), read now and never stored. A hit opens the file's path.
    // Links and junctions (a loop), hidden and system entries and folders it may not read are skipped; at most 10,000
    // files and 64 MB are read, and a file with a NUL byte is not text. Each limit hit or file skipped adds a note.
    // Documents (DocRead.Extensions: .docx, .xlsx, .pptx, ...) are searched as their Markdown, converted once into the
    // doc cache (DocRead.Cached); the limits count that Markdown. A hit opens `oml doc read "<path>"`. A document that
    // does not convert (a scanned PDF: needsOcr; damaged, encrypted, too large) is skipped with a note "<path>:
    // <code>".
    // --library: the same reader over each fetched source; a hit opens the file's full path (the library is outside the
    // project), and the kind is "library".
    internal static List<SearchDoc> Folder(string folder, List<string> notes, int maxFiles, long maxBytes, string kind)
    {
        var root = Path.GetFullPath(folder);
        var docs = new List<SearchDoc>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
        };
        long bytes = 0;
        var count = 0;
        var binary = new List<string>();
        var documents = kind == "file";
        var files = documents
            ? Directory.EnumerateFiles(root, "*", options)
                .Where(
                    f =>
                        Path.GetExtension(f) is var e
                        && (e.Equals(".md", StringComparison.OrdinalIgnoreCase) || DocRead.Extensions.Contains(e)))
            : Directory.EnumerateFiles(root, "*.md", options);
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            var relative =
                kind == "library" ? file.Replace('\\', '/')
                : Path.GetRelativePath(Directory.GetCurrentDirectory(), file).Replace('\\', '/');
            var document = documents && !Path.GetExtension(file).Equals(".md", StringComparison.OrdinalIgnoreCase);
            string text;
            long size;
            if (document)
            {
                if (count == maxFiles) { Stopped(); break; }
                try { text = DocRead.Cached(file); }
                catch (OmlDoc.ConvertException e) { notes.Add($"{relative}: {e.Code}"); continue; }
                size = System.Text.Encoding.UTF8.GetByteCount(text);
                if (bytes + size > maxBytes) { Stopped(); break; }
            }
            else
            {
                size = new FileInfo(file).Length;
                if (count == maxFiles || bytes + size > maxBytes) { Stopped(); break; }
                text = File.ReadAllText(file);
            }
            count++;
            bytes += size;
            if (!document && text.Contains('\0')) { binary.Add(relative); continue; }
            var open = document ? $"oml doc read \"{relative}\"" : null;
            docs.AddRange(
                Markdown(
                    text,
                    relative,
                    kind,
                    slug => open ?? (slug is null ? relative : $"{relative}#{slug}"),
                    rows: true));
        }
        void Stopped() =>
            notes.Add(
                $"Stopped at {count} files and {bytes / 1024} KB: at most {maxFiles} files and {maxBytes / 1024 / 1024} MB are read. Search a smaller folder.");
        if (binary.Count > 0)
            notes.Add($"Skipped {binary.Count} binary .md file(s): {string.Join(", ", binary)}");
        return docs;
    }
}
