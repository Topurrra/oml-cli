using System.Text;
using System.Text.RegularExpressions;
using OmlSearch.Models;

namespace OmlSearch.Ingestion;

/// <summary>
/// Safe standalone folder scanner that extracts searchable sections from text, Markdown, and source files.
/// </summary>
public static partial class FolderScanner
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".txt", ".cs", ".json", ".xml", ".yaml", ".yml", ".ps1", ".py", ".ts", ".js",
    };

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", "bin", "obj", "node_modules", "TestResults", "publish",
    };

    [GeneratedRegex(@"^(#{1,6})\s+(.+?)\s*$")]
    private static partial Regex HeadingRegex();

    public static List<SearchDocument> ScanFolder(
        string folder,
        int maxFiles = 50_000,
        long maxBytes = 256L * 1024 * 1024,
        IDocumentExtractor? extractor = null) =>
        ScanFolder(folder, maxFiles, maxBytes, extractor, skipped: null);

    /// <summary>
    /// Like the other overload; with <paramref name="skipped"/> set, a file or folder that cannot be read (locked by
    /// another process, no permission, vanished) is left out and reported there as "relative/path: reason" instead of
    /// ending the scan with an exception.
    /// </summary>
    public static List<SearchDocument> ScanFolder(
        string folder,
        int maxFiles,
        long maxBytes,
        IDocumentExtractor? extractor,
        ICollection<string>? skipped) =>
        EnumerateDocuments(folder, maxFiles, maxBytes, extractor, skipped, null).ToList();

    /// <summary>
    /// Like the other overload; <paramref name="report"/> receives what was read and what a limit left out.
    /// </summary>
    public static List<SearchDocument> ScanFolder(
        string folder,
        int maxFiles,
        long maxBytes,
        IDocumentExtractor? extractor,
        ICollection<string>? skipped,
        FolderScanReport? report) =>
        EnumerateDocuments(folder, maxFiles, maxBytes, extractor, skipped, report).ToList();

    /// <inheritdoc
    ///     cref="EnumerateDocuments(string, int, long, IDocumentExtractor?, ICollection{string}?, FolderScanReport?)"/>
    public static IEnumerable<SearchDocument> EnumerateDocuments(
        string folder,
        int maxFiles,
        long maxBytes,
        IDocumentExtractor? extractor,
        ICollection<string>? skipped) =>
        EnumerateDocuments(folder, maxFiles, maxBytes, extractor, skipped, null);

    /// <summary>
    /// The documents <see cref="ScanFolder(string, int, long, IDocumentExtractor?, ICollection{string}?)"/> returns,
    /// read one file at a time while the caller enumerates, so a very large folder need not be held in memory.
    /// The folder is checked
    /// at once (a missing one throws here, not at the first document); the files are listed up front, their content is
    /// read lazily. <paramref name="skipped"/> fills as files are reached. With <paramref name="report"/> set,
    /// the counters of files and bytes read fill as the caller enumerates, and a file or byte limit that stops the scan
    /// is recorded
    /// there with how much was left out (the file-count part at once, the byte part when the enumeration ends).
    /// </summary>
    public static IEnumerable<SearchDocument> EnumerateDocuments(
        string folder,
        int maxFiles,
        long maxBytes,
        IDocumentExtractor? extractor,
        ICollection<string>? skipped,
        FolderScanReport? report)
    {
        var root = Path.GetFullPath(folder);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"Folder not found: {root}");
        }

        var files = new List<string>();
        EnumerateFiles(root, root, files, maxFiles, extractor, skipped, report);
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return ReadDocuments(root, files, maxBytes, extractor, skipped, report);
    }

    private static IEnumerable<SearchDocument> ReadDocuments(
        string root,
        List<string> files,
        long maxBytes,
        IDocumentExtractor? extractor,
        ICollection<string>? skipped,
        FolderScanReport? report)
    {
        var fileDocs = new List<SearchDocument>();
        long totalBytes = 0;

        for (var fi = 0; fi < files.Count; fi++)
        {
            var file = files[fi];
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            fileDocs.Clear();
            bool more;
            var before = totalBytes;
            try
            {
                more = AddFile(file, rel, extractor, maxBytes, ref totalBytes, fileDocs);
                if (report is not null && totalBytes != before)
                {
                    report.AddRead(totalBytes - before);
                }
            }
            catch (Exception ex) when (skipped is not null && ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add($"{rel}: {ex.Message}");
                continue;
            }

            foreach (var doc in fileDocs)
            {
                yield return doc;
            }

            if (!more)
            {
                if (report is not null)
                {
                    // The file that did not fit and every file after it are left out.
                    report.SizeLimitHit = true;
                    for (var j = fi; j < files.Count; j++)
                    {
                        var length = ReadableLength(files[j]);
                        if (length > 0)
                        {
                            report.FilesLeftOut++;
                            report.BytesLeftOut += length;
                        }
                    }
                }

                yield break;
            }
        }
    }

    /// <summary>Size of a file the scan would have read (0 when it is empty, over 10 MB, gone or unreadable).</summary>
    private static long ReadableLength(string file)
    {
        try
        {
            var info = new FileInfo(file);
            return info.Exists && info.Length <= 10 * 1024 * 1024 ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Adds the documents of one file; false when the byte budget is used up (stop scanning).</summary>
    private static bool AddFile(
        string file, string rel, IDocumentExtractor? extractor, long maxBytes, ref long totalBytes,
        List<SearchDocument> docs)
    {
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length == 0 || info.Length > 10 * 1024 * 1024)
            {
                return true;
            }

            if (totalBytes + info.Length > maxBytes)
            {
                return false;
            }

            var ext = Path.GetExtension(file);

            if (extractor is not null && extractor.CanHandle(ext))
            {
                totalBytes += info.Length;
                docs.AddRange(extractor.Extract(file, rel));
                return true;
            }

            var text = File.ReadAllText(file, Encoding.UTF8);
            totalBytes += info.Length;

            if (file.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase))
            {
                docs.AddRange(ParseMarkdown(text, rel));
            }
            else
            {
                var name = Path.GetFileName(file);
                docs.Add(new SearchDocument
                {
                    Id = rel,
                    Kind = "file",
                    Title = name,
                    Open = rel,
                    Keys = rel,
                    Body = text,
                    Names = [name, Path.GetFileNameWithoutExtension(file)],
                    TimestampUtc = info.LastWriteTimeUtc,
                });
            }
        }

        return true;
    }

    private static void EnumerateFiles(
        string root, string dir, List<string> acc, int maxFiles, IDocumentExtractor? extractor,
        ICollection<string>? skipped, FolderScanReport? report)
    {
        // Without a report the walk ends at the limit, as always; with one it goes on to count what is left out.
        if (acc.Count >= maxFiles && report is null)
        {
            return;
        }

        string[] files, subs;
        try
        {
            files = Directory.GetFiles(dir);
            subs = Directory.GetDirectories(dir);
        }
        catch (Exception ex) when (skipped is not null && ex is IOException or UnauthorizedAccessException)
        {
            skipped.Add($"{Path.GetRelativePath(root, dir).Replace('\\', '/')}/: {ex.Message}");
            return;
        }

        foreach (var file in files)
        {
            var ext = Path.GetExtension(file);
            if (SupportedExtensions.Contains(ext) || (extractor is not null && extractor.CanHandle(ext)))
            {
                if (acc.Count >= maxFiles)
                {
                    // Only reached with a report: this file is left out.
                    report!.FileLimitHit = true;
                    var length = ReadableLength(file);
                    if (length > 0)
                    {
                        report.FilesLeftOut++;
                        report.BytesLeftOut += length;
                    }

                    continue;
                }

                acc.Add(file);
                if (acc.Count >= maxFiles && report is null)
                {
                    return;
                }
            }
        }

        foreach (var sub in subs)
        {
            var name = Path.GetFileName(sub);
            if (!IgnoredDirectories.Contains(name))
            {
                EnumerateFiles(root, sub, acc, maxFiles, extractor, skipped, report);
                if (acc.Count >= maxFiles && report is null)
                {
                    return;
                }
            }
        }
    }

    public static List<SearchDocument> ParseMarkdown(string text, string relativePath)
    {
        var docs = new List<SearchDocument>();
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var frontMatter = ParseFrontMatter(lines);
        var fence = false;
        var topTitle = Path.GetFileNameWithoutExtension(relativePath);
        string? currentTitle = null;
        string currentId = relativePath;
        var body = new List<string>();

        void Flush()
        {
            if (currentTitle is null && body.Count == 0)
            {
                return;
            }

            docs.Add(new SearchDocument
            {
                Id = currentId,
                Kind = "doc",
                Title = currentTitle ?? topTitle,
                Open = currentId,
                Keys = topTitle + " " + relativePath,
                Body = string.Join('\n', body).Trim(),
                Names = currentTitle is null ? [topTitle] : [currentTitle],
                Metadata = frontMatter,
            });
            body.Clear();
        }

        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                fence = !fence;
            }

            var match = fence ? Match.Empty : HeadingRegex().Match(line);
            if (match.Success)
            {
                Flush();
                var title = match.Groups[2].Value.Trim();
                if (match.Groups[1].Length == 1 && docs.Count == 0 && currentTitle is null)
                {
                    topTitle = title;
                    currentId = relativePath;
                }
                else
                {
                    currentId = $"{relativePath}#{Slug(title)}";
                }

                currentTitle = title;
                continue;
            }

            body.Add(line);
        }

        Flush();
        return docs;
    }

    /// <summary>
    /// Flat <c>key: value</c> lines between a leading <c>---</c> and the next <c>---</c> (at most 64 lines). The keys
    /// become document metadata (lower-cased, first one wins, surrounding quotes removed);
    /// the text itself stays in the body.
    /// No closing line or no pairs: empty.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ParseFrontMatter(string[] lines)
    {
        if (lines.Length < 3 || lines[0].Trim() != "---")
        {
            return SearchDocument.EmptyMetadata;
        }

        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        var last = Math.Min(lines.Length - 1, 64);
        for (var j = 1; j <= last; j++)
        {
            var line = lines[j].Trim();
            if (line is "---" or "...")
            {
                return meta.Count == 0 ? SearchDocument.EmptyMetadata : meta;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0 || line[0] == '#')
            {
                continue;
            }

            var key = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim().Trim('"', '\'');
            if (key.Length == 0 || value.Length == 0
                || key.Any(static c => !(char.IsLetterOrDigit(c) || c is '_' or '-' or '.')))
            {
                continue;
            }

            meta.TryAdd(key, value);
        }

        return SearchDocument.EmptyMetadata; // no closing delimiter within the window
    }

    public static string Slug(string heading)
    {
        var sb = new StringBuilder(heading.Length);
        var lastDash = false;
        foreach (var c in heading)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
                lastDash = false;
            }
            else if ((char.IsWhiteSpace(c) || c is '-' or '_') && !lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
        }

        return sb.ToString().TrimEnd('-');
    }
}
