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
        IDocumentExtractor? extractor = null)
    {
        var root = Path.GetFullPath(folder);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"Folder not found: {root}");
        }

        var files = new List<string>();
        EnumerateFiles(root, files, maxFiles, extractor);
        files.Sort(StringComparer.OrdinalIgnoreCase);

        var docs = new List<SearchDocument>();
        long totalBytes = 0;

        foreach (var file in files)
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length == 0 || info.Length > 10 * 1024 * 1024)
            {
                continue;
            }

            if (totalBytes + info.Length > maxBytes)
            {
                break;
            }

            totalBytes += info.Length;
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            var ext = Path.GetExtension(file);

            if (extractor is not null && extractor.CanHandle(ext))
            {
                docs.AddRange(extractor.Extract(file, rel));
                continue;
            }

            var text = File.ReadAllText(file, Encoding.UTF8);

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

        return docs;
    }

    private static void EnumerateFiles(string dir, List<string> acc, int maxFiles, IDocumentExtractor? extractor)
    {
        if (acc.Count >= maxFiles)
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var ext = Path.GetExtension(file);
            if (SupportedExtensions.Contains(ext) || (extractor is not null && extractor.CanHandle(ext)))
            {
                acc.Add(file);
                if (acc.Count >= maxFiles)
                {
                    return;
                }
            }
        }

        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            var name = Path.GetFileName(sub);
            if (!IgnoredDirectories.Contains(name))
            {
                EnumerateFiles(sub, acc, maxFiles, extractor);
                if (acc.Count >= maxFiles)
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
    /// Flat <c>key: value</c> lines between a leading <c>---</c> and the next <c>---</c> (at most 64 lines). The keys become
    /// document metadata (lower-cased, first one wins, surrounding quotes removed); the text itself stays in the body.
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
            if (key.Length == 0 || value.Length == 0 || key.Any(static c => !(char.IsLetterOrDigit(c) || c is '_' or '-' or '.')))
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
