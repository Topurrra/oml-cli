using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Project;
using OmlCli.Shared.Search;
using OmlCli.Specs;
using OmlSearch.Index;
using OmlSearch.Models;

namespace OmlCli.Docs;

// docs.folders: folders of the user's notes (an Obsidian vault) that oml reads and never writes. They are searched with
// the same reader as `oml doc --search --in` (DocSearch.Folder), so oml doc --search without --in, oml memory recall
// and oml map brief find them, and `oml doc open` prints a note, or one section of it, following [[wikilinks]] and
// #heading anchors. Nothing is written into the folders. The index is kept in oml's own cache (see Search); converted
// documents use the doc cache (DocRead.Cached).
static class DocNotes
{
    internal sealed record Source(string Label, string Path);
    // A note hit: where it is from, its title, the command that opens it, a snippet and its score.
    internal sealed record Note(string Source, string Kind, string Title, string Open, string Snippet, double Score);

    const int MaxFiles = 10000;
    const long MaxBytes = 64 * 1024 * 1024;

    // The configured folders that exist. A missing one adds a warning with the one fix to `warnings`. Empty (and no
    // work done beyond reading the config) when docs.folders is not set.
    internal static List<Source> Folders(List<string> warnings, string? start = null)
    {
        // No project, no work: nothing is parsed.
        if (!Mentioned(start)) return [];
        var values = ProjectConfig.Load(start);
        var configured = values.Paths("docs.folders");
        if (configured.Length == 0) return [];
        var root = ProjectConfig.RootOf(start) ?? Environment.CurrentDirectory;
        var found = new List<Source>();
        foreach (var entry in configured)
        {
            string full;
            try { full = Path.GetFullPath(Path.IsPathRooted(entry) ? entry : Path.Combine(root, entry)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                warnings.Add(
                    $"docs.folders: '{entry}' is not a folder path. Fix: oml config set docs.folders <existing folder> (\"\" clears the list).");
                continue;
            }
            if (!Directory.Exists(full))
            {
                warnings.Add(
                    $"docs.folders: folder not found: {full}. Fix: create it, or run: oml config set docs.folders <existing folder> (\"\" clears the list).");
                continue;
            }
            found.Add(
                new Source(
                    System.IO.Path.GetFileName(full.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : full, full));
        }
        return found;
    }

    // True when there is a project file to read (a file made by oml holds every setting, so the word "folders" says
    // nothing any more).
    static bool Mentioned(string? start) => ProjectConfig.RootOf(start) is not null;

    // The ranked hits of the folders for a question, best first, and whether the best is weak. Read errors become
    // notes. The index is saved in oml's own cache (SearchCache.PartFile: search-index.oml2.notes-<folders>), never
    // inside a folder. Its key holds the format, the build, the model, the working directory (hit paths are relative to
    // it) and a stamp of every wanted file (path, size, write time: one directory walk, no file is read), so an added,
    // removed or changed note makes the next call build it again. Gated semantic search (search.semantic): when the
    // words-only result of the notes is weak, they are searched again by words and meaning, in the index of words and
    // meaning (its own file); with search.semantic on, the one index holds the vectors already.
    internal static (List<Note> Hits, bool Weak) Search(List<Source> folders, string query, int top, List<string> notes)
    {
        var readable = new List<Source>();
        var stamp = new StringBuilder();
        foreach (var f in folders)
        {
            try { Stamp(f.Path, stamp); readable.Add(f); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException
                or System.Security.SecurityException)
            { notes.Add($"docs.folders: cannot read {f.Path}: {e.Message}"); }
        }
        if (readable.Count == 0) return ([], false);
        var stampHash = Hex(stamp.ToString());
        var cwd = Directory.GetCurrentDirectory();
        // A hit's id starts with its file's path relative to the working directory: the folder with the longest such
        // prefix owns it.
        var prefixes =
            readable.Select(
                f =>
                    (
                        f.Label,
                        Prefix: Path.GetRelativePath(cwd, Path.GetFullPath(f.Path)).Replace('\\', '/') is var r
                            && r == "." ? "" : r.TrimEnd('/') + "/"))
            .OrderByDescending(p => p.Prefix.Length).ToList();
        string? OwnerOf(string id) =>
            prefixes.FirstOrDefault(
                p => id.StartsWith(p.Prefix, StringComparison.OrdinalIgnoreCase)) is { Label: not null } p ? p.Label
                    : null;
        var name = "notes-" + Hex(string.Join("|", readable.Select(f => f.Path)))[..16];
        var read = new Lazy<(List<SearchDoc> Docs, List<string> Notes)>(() =>
        {
            var built = new List<string>();
            var docs = new List<SearchDoc>();
            foreach (var f in readable)
            {
                try { docs.AddRange(DocSearch.Folder(f.Path, built, MaxFiles, MaxBytes, "file")); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException
                    or System.Security.SecurityException)
                { built.Add($"docs.folders: cannot read {f.Path}: {e.Message}"); }
            }
            return (docs, built);
        });
        List<Note> Hits(SearchResult result) => result.Hits.Where(h => OwnerOf(h.Document.Id) is not null)
            .Select(
                h =>
                    new Note(
                        OwnerOf(h.Document.Id)!,
                        h.Document.Kind,
                        h.Document.Title,
                        OpenCommand(h.Document.Open),
                        h.Snippet,
                        h.Score)).ToList();

        var options = SearchCache.Options;
        using var index = Saved(name, cwd + "|" + stampHash, options, read, notes);
        if (index is null) return ([], false);
        var result = index.Ask(query, top);
        var hits = Hits(result);
        var weak = hits.Count > 0 && result.Weak;
        if (weak && options.Embedder is null && SemanticModel.GatedEmbedder is { } meaning)
        {
            try
            {
                using var second = Saved(name, cwd + "|" + stampHash, options with { Embedder = meaning }, read, []);
                if (second is not null)
                {
                    hits = Hits(second.Ask(query, top));
                    weak = hits.Count > 0; // as the docs: the answer stays weak
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException
                or System.Security.SecurityException or InvalidOperationException)
            {
                notes.Add(
                    $"Semantic search (gated) of the notes could not run ({e.Message}); the words-only result stands.");
            }
        }
        return (hits, weak);
    }

    const int Format = 1;

    static string Hex(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // The saved index when its key matches (and the notes of the build beside it), else a new one saved for the next
    // call. Null when there is nothing to search. A cache only: any problem with the file means "build as before", a
    // failed save is ignored.
    static SegmentSearchIndex? Saved(
        string name,
        string stamp,
        SearchOptions options,
        Lazy<(List<SearchDoc> Docs, List<string> Notes)> read,
        List<string> notes)
    {
        var file = SearchCache.PartFile(name, options.Embedder is not null);
        var key =
            $"{Format}|{typeof(DocNotes).Module.ModuleVersionId}|{SemanticModel.KeyPartOf(options.Embedder)}|{stamp}";
        if (file is not null)
        {
            try
            {
                var saved =
                    JsonSerializer.Deserialize<string[]>(File.ReadAllText(file + ".json"))
                    ?? throw new InvalidDataException("no notes");
                var opened = SegmentSearchIndex.OpenFile(file, options, key);
                notes.AddRange(saved);
                return opened;
            }
            catch (Exception) { } // broad on purpose: a missing, stale or damaged file can fail in any reader; the index is then built again
        }
        var (docs, built) = read.Value;
        notes.AddRange(built);
        if (docs.Count == 0) return null;
        var all = SearchDoc.All(docs);
        if (file is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file + ".json", JsonSerializer.Serialize(built.ToArray()));
                ParallelSegmentBuilder.BuildToFile(all, file, options, key);
                return SegmentSearchIndex.OpenFile(file, options, key);
            }
            catch (Exception) { } // broad on purpose: a cache that cannot be saved only costs speed; the index lives in memory for this call
        }
        return SegmentSearchIndex.Build(all, options);
    }

    // Adds the files DocSearch.Folder would read (the same skips) with size and write time, in path order. Reads no
    // file.
    static void Stamp(string folder, StringBuilder into)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
        };
        var files = new FileSystemEnumerable<(string Path, long Size, long Ticks)>(Path.GetFullPath(folder),
            (ref FileSystemEntry e) => (e.ToFullPath(), e.Length, e.LastWriteTimeUtc.UtcTicks), options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) =>
                !e.IsDirectory && Path.GetExtension(e.FileName.ToString()) is var x
                && (x.Equals(".md", StringComparison.OrdinalIgnoreCase) || DocRead.Extensions.Contains(x)),
        };
        into.Append(Path.GetFullPath(folder)).Append('\n');
        foreach (var f in files.OrderBy(f => f.Path, StringComparer.Ordinal))
            into.Append(f.Path).Append('|').Append(f.Size).Append('|').Append(f.Ticks).Append('\n');
    }

    // A note's hit opens with `oml doc open`; a document (docx, pdf) already has its own `oml doc read` command.
    static string OpenCommand(string open) =>
        open.StartsWith("oml ", StringComparison.Ordinal) ? open : $"oml doc open \"{open}\"";

    // oml's own hits and the notes' hits as one list of at most `top` by score (each with its source: "oml" or the
    // folder's name), but the best hit of each source stays in: a question about the notes is not drowned by oml's
    // docs, nor the other way round.
    internal static JsonArray Merge(List<SearchHit> own, List<Note> notes, int top)
    {
        var rows =
            own.Select(h => new Note("oml", h.Document.Kind, h.Document.Title, h.Document.Open, h.Snippet, h.Score))
                .ToList();
        if (notes.Count == 0) return new JsonArray(rows.Select(r => (JsonNode)NodeOf(r)).ToArray());
        var all = rows.Concat(notes).OrderByDescending(r => r.Score).Take(top).ToList();
        if (top >= 2 && rows.Count > 0 && !all.Any(r => r.Source == "oml")) all[^1] = rows[0];
        if (top >= 2 && !all.Any(r => r.Source != "oml")) all[^1] = notes[0];
        return new JsonArray(all.OrderByDescending(r => r.Score).Select(r => (JsonNode)NodeOf(r)).ToArray());
    }

    internal static JsonObject NodeOf(Note n) => new()
    {
        ["source"] = n.Source,
        ["kind"] = n.Kind,
        ["title"] = n.Title,
        ["open"] = n.Open,
        ["snippet"] = n.Snippet,
        ["score"] = n.Score
    };

    // The top `count` note hits for `query` as a JSON array, or null when no folder is set or nothing matches. Warnings
    // and read problems go to `warnings`. Used by oml memory recall and oml map brief.
    internal static JsonArray? Top(string query, int count, List<string> warnings, string? start = null)
    {
        var folders = Folders(warnings, start);
        if (folders.Count == 0 || query.Trim().Length == 0) return null;
        var (hits, _) = Search(folders, query, count, warnings);
        return hits.Count == 0 ? null : new JsonArray(hits.Take(count).Select(h => (JsonNode)NodeOf(h)).ToArray());
    }


    const string OpenUsage =
        "Usage: oml doc open \"<note path | [[Note name]] | [[Note#Heading]] | path#heading>\"   (a note of docs.folders, whole or one section; its [[links]] are listed with the command that opens each)";

    static int Fail(string message) { Console.Error.WriteLine(message); return 2; }

    public static int Open(string[] args)
    {
        if (args is ["--help" or "-h"]) { Console.WriteLine(OpenUsage); return 0; }
        if (args.Length == 0) return Fail(OpenUsage);
        var warnings = new List<string>();
        var folders = Folders(warnings);
        foreach (var w in warnings) Console.Error.WriteLine("oml: " + w);
        if (folders.Count == 0)
            return Fail(
                warnings.Count > 0 ? "No folder of docs.folders can be read."
                    : "No notes folder is set. Fix: oml config set docs.folders <folder of notes>");
        var target = string.Join(" ", args).Trim();
        if (target.StartsWith("[[", StringComparison.Ordinal) && target.EndsWith("]]", StringComparison.Ordinal))
            target = target[2..^2];
        var bar = target.IndexOf('|');
        if (bar >= 0) target = target[..bar]; // [[Note|alias]]
        var hash = target.IndexOf('#');
        var name = (hash < 0 ? target : target[..hash]).Trim();
        var anchors =
            hash < 0 ? []
            : target[(hash + 1)..].Split('#', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(a => !a.StartsWith('^')).ToArray();
        if (name.Length == 0) return Fail("Name the note: [[Note#Heading]], or the path of a hit. " + OpenUsage);
        var file = Resolve(folders, name, out var problem);
        if (file is null) return Fail(problem!);
        string text;
        try { text = File.ReadAllText(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Fail($"Cannot read {file}: {e.Message}");
        }
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var from = 0;
        var to = lines.Length;
        foreach (var anchor in anchors)
        {
            var heads = Headings(lines, from, to);
            var q = SpecDocs.Norm(anchor);
            var slug = anchor.ToLowerInvariant();
            var match = heads.Where(h => SpecDocs.Norm(h.Title) == q || SpecDocs.Slug(h.Title) == slug).ToList();
            if (match.Count == 0 && q.Length >= 3)
                match =
                    heads.Where(
                        h =>
                            SpecDocs.Slug(h.Title).StartsWith(slug, StringComparison.Ordinal)
                            || SpecDocs.Norm(h.Title).StartsWith(q, StringComparison.Ordinal)).ToList();
            if (match.Count == 0)
                return Fail(
                    $"No heading '{anchor}' in {Display(file)}. Headings: {(heads.Count == 0 ? "(none)" : string.Join(", ", heads.Select(h => h.Title)))}.");
            var start = match[0];
            var after = heads.FirstOrDefault(h => h.Index > start.Index && h.Level <= start.Level);
            (from, to) = (start.Index, after.Index > start.Index ? after.Index : to);
        }
        var shown = string.Join("\n", lines[from..to]).TrimEnd();
        Console.WriteLine(shown);
        var links = Links(shown);
        if (links.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Links:");
            foreach (var link in links)
                Console.WriteLine(
                    Resolve(folders, LinkName(link), out _) is null ? $"  [[{link}]]  (no such note in docs.folders)"
                        : $"  [[{link}]]  oml doc open \"[[{link}]]\"");
        }
        return 0;
    }

    static string Display(string file) => Path.GetRelativePath(Environment.CurrentDirectory, file).Replace('\\', '/');

    // The note's file: an existing path inside a configured folder, else a wikilink name (a file name without .md, or
    // folders/Name as Obsidian writes it, any case). Only .md files inside the folders open: oml doc open is not a file
    // reader. Null with the reason.
    static string? Resolve(List<Source> folders, string name, out string? problem)
    {
        problem = null;
        var withoutExt = name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? name[..^3] : name;
        string? candidate = null;
        try
        {
            candidate = Path.GetFullPath(name);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException
            or PathTooLongException)
        { } // not a path: it may still be a wikilink name
        if (candidate is not null && candidate.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            && File.Exists(candidate))
        {
            if (!folders.Any(f => Inside(f.Path, candidate)))
            {
                problem =
                    $"{name} is not a note of docs.folders ({string.Join(", ", folders.Select(f => f.Path))}). oml doc open opens only the .md notes there.";
                return null;
            }
            return candidate;
        }
        var wanted = withoutExt.Replace('\\', '/').Trim('/');
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
        };
        var matches = new List<string>();
        var names = new List<string>();
        foreach (var f in folders)
            foreach (var file in Directory.EnumerateFiles(f.Path, "*.md", options))
            {
                var relative = Path.GetRelativePath(f.Path, file).Replace('\\', '/');
                var key = relative[..^3];
                names.Add(Path.GetFileNameWithoutExtension(file));
                if (key.Equals(wanted, StringComparison.OrdinalIgnoreCase)
                    || key.EndsWith("/" + wanted, StringComparison.OrdinalIgnoreCase)) matches.Add(file);
            }
        if (matches.Count > 0) return matches.OrderBy(m => m.Length).ThenBy(m => m, StringComparer.Ordinal).First();
        var close =
            names.Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(
                    n =>
                        (
                            n,
                            d: SpecDocs.Norm(n).Contains(SpecDocs.Norm(wanted)) ? 0
                                : SpecDocs.Distance(SpecDocs.Norm(n), SpecDocs.Norm(wanted))))
            .OrderBy(x => x.d).ThenBy(x => x.n.Length).Take(3).Select(x => x.n).ToList();
        problem =
            $"No note '{name}' in docs.folders. Closest: {(close.Count == 0 ? "(no notes)" : string.Join(", ", close))}. oml doc --search \"<words>\" finds a note.";
        return null;
    }

    static bool Inside(string folder, string file)
    {
        var relative = Path.GetRelativePath(folder, file);
        return !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    // Every heading of level 1 to 6 in lines[from..to] (a note's title is often a level 1).
    static List<(int Index, int Level, string Title)> Headings(string[] lines, int from, int to)
    {
        var list = new List<(int, int, string)>();
        var fence = false;
        for (var i = from; i < to; i++)
        {
            if (lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal)) fence = !fence;
            if (!fence && Regex.Match(lines[i], @"^(#{1,6}) (.+?)\s*$") is { Success: true } m)
                list.Add((i, m.Groups[1].Length, m.Groups[2].Value));
        }
        return list;
    }

    // The [[targets]] of a text, with their #heading, in order, once each.
    static List<string> Links(string text)
    {
        var list = new List<string>();
        var fence = false;
        foreach (var line in text.Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal)) { fence = !fence; continue; }
            if (fence) continue;
            foreach (Match m in Regex.Matches(line, @"(?<!!)\[\[([^\[\]|]+)(?:\|[^\[\]]*)?\]\]"))
                if (m.Groups[1].Value.Trim() is { Length: > 0 } link && !link.StartsWith('#')
                    && !list.Contains(link, StringComparer.OrdinalIgnoreCase)) list.Add(link);
        }
        return list;
    }

    static string LinkName(string link) => link.Contains('#') ? link[..link.IndexOf('#')].Trim() : link;
}
