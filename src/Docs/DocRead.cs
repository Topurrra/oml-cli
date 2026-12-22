using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OmlCli.Shared.Terminal;
using OmlDoc;

namespace OmlCli.Docs;

// `oml doc read <file>`: a document (Word, Excel, PowerPoint, OpenDocument, RTF, EPUB, PDF, HTML, email, CSV, text) as
// GitHub-Flavored Markdown, through OmlDoc (src/OmlDoc). Runs in the launcher: no Service
// Studio. Also the converter of `oml doc --search --in`, which keeps each converted file in a cache named by the hash
// of its bytes (Cached).
static class DocRead
{
    internal const string Usage =
        "Usage: oml doc read <file> [--lines FIRST:LAST] [--out <file.md> [--force]] [--assets <folder>] [--format <fmt>] [--anydoc-compat] [--hidden] [--formulas] [--no-front-matter]   (the whole document as Markdown (--full is accepted and does nothing): docx, doc, xlsx, xls, xlsb, pptx, ppt, odt, ods, odp, rtf, epub, pdf, html, eml, msg, csv, tsv, md, txt)";

    // The extensions `oml doc --search --in` converts (besides .md, which it reads as text). A scanned PDF has no text
    // layer: it gets a note ("<path>: needsOcr") instead of being left out without a word.
    internal static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".docm", ".dotx", ".dotm", ".doc",
        ".xlsx", ".xlsm", ".xlsb", ".xls", ".xltx", ".xltm",
        ".pptx", ".pptm", ".ppsx", ".ppsm", ".potx", ".potm", ".ppt", ".pps", ".pot",
        ".odt", ".ott", ".ods", ".ots", ".odp", ".otp",
        ".rtf", ".epub", ".csv", ".tsv", ".html", ".htm", ".eml", ".msg", ".pdf", ".txt",
    };

    static int Fail(string message) { Console.Error.WriteLine(message); return 2; }

    public static int Run(string[] args)
    {
        if (args is ["--help" or "-h"]) { Console.WriteLine(Usage); return 0; }
        string? file = null, output = null, assets = null;
        Format? format = null;
        bool force = false, compat = false, hidden = false, formulas = false, noFront = false;
        int first = 0, last = 0;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--lines":
                    if (++i >= args.Length || args[i].Split(':') is not [var start, var end] ||
                        !int.TryParse(start, out first) || !int.TryParse(end, out last) || first < 1 || last < first)
                        return Fail("--lines needs a one-based inclusive range, for example --lines 1:40.");
                    break;
                case "--out" or "--assets" or "--format":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        return Fail($"{args[i]} needs a value. {Usage}");
                    var value = args[++i];
                    if (args[i - 1] == "--out") output = value;
                    else if (args[i - 1] == "--assets") assets = value;
                    else if (ParseFormat(value) is { } named) format = named;
                    else
                        return Fail(
                            $"Unknown format '{value}'. Formats: {string.Join(", ", Enum.GetNames<Format>().Select(n => n.ToLowerInvariant()))}, or a file extension such as xlsx. {Usage}");
                    break;
                case "--full": break;   // accepted: the Markdown always prints whole
                case "--force": force = true; break;
                case "--anydoc-compat": compat = true; break;
                case "--hidden": hidden = true; break;
                case "--formulas": formulas = true; break;
                case "--no-front-matter": noFront = true; break;
                case "--help" or "-h": Console.WriteLine(Usage); return 0;
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal))
                        return Fail(CliUsage.UnknownOption("doc read", args[i]));
                    if (file is not null) return Fail($"One file at a time. {Usage}");
                    file = args[i];
                    break;
            }
        }
        if (file is null) return Fail(Usage);
        if (first > 0 && (assets is not null || output is not null)) return Fail("--lines cannot be combined with --out or --assets.");
        if (force && output is null && assets is null) return Fail($"--force goes with --out or --assets. {Usage}");
        if (output is not null && !force && (File.Exists(output) || Directory.Exists(output)))
            return Fail(
                $"Output already exists: {Path.GetFullPath(output)}. Use a new output path, delete that file first, or add --force.");

        try
        {
            var bytes = ReadBytes(file);
            var resolved = format ?? FormatInfo.FromBytes(bytes) ?? FormatInfo.FromPath(file)
                ?? throw ConvertException.Unsupported($"unrecognized file content and extension: {file}");
            var options = (compat ? ConvertOptions.AnydocCompat : ConvertOptions.Default) with
            {
                IncludeHidden = hidden || (!compat && ConvertOptions.Default.IncludeHidden),
                IncludeFormulas = formulas,
                IncludeFrontMatter = !noFront && !compat,
                Charts = false,
            };
            var formatName = resolved.ToString().ToLowerInvariant();

            // Images and embedded objects live on the document model, not in the Markdown: one pass gives both.
            int? assetCount = null;
            Rendered rendered;
            if (assets is not null)
            {
                var conversion = Converter.Convert(bytes, resolved, options);
                rendered = FromModel(conversion);
                var written = WriteAssets(conversion.Document, Path.GetFileNameWithoutExtension(file), assets, force);
                if (written is null) return 2;
                assetCount = written;
            }
            else rendered = Render(file, bytes, resolved, options);

            var markdown = rendered.Text;
            if (first > 0)
            {
                var range = Lines(markdown, first, last);
                if (range is null) return Fail("The requested first line is beyond the document.");
                markdown = range;
            }
            var report = Report(file, output, formatName, markdown, assetCount);
            if (first > 0) report["firstLine"] = first;
            if (rendered.Pages is int pages) report["pages"] = pages;
            if (rendered.Warnings.Length > 0)
                report["warnings"] = new JsonArray(rendered.Warnings.Select(w => (JsonNode)new JsonObject
                {
                    ["page"] = w.Page, ["code"] = w.Code, ["incomplete"] = w.Incomplete,
                    ["bbox"] = w.Bbox is null ? null : new JsonArray(w.Bbox.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray())
                }).ToArray());
            TerminalOutput.PrintNode(report);
            return 0;
        }
        catch (ConvertException e)
        {
            TerminalOutput.PrintNode(new JsonObject { ["error"] = e.Message, ["code"] = e.Code });
            return 1;
        }
    }

    // Writes the Markdown to --out when given; the answer then names the file instead of holding the text.
    sealed record Rendered(string Text, int? Pages, OmlDoc.Model.ExtractionWarning[] Warnings);
    sealed record Entry(string Path, string Hash, Format Format, ConvertOptions Options, Rendered Value);
    static Entry? recent;

    static Rendered FromModel(ConversionResult result) =>
        new(result.Markdown, result.Document.PageCount, [.. result.Document.ExtractionWarnings]);

    // A single immutable entry per process. Always read the file under current permissions.
    // A time stamp or file size alone cannot identify edits made by another application.
    static Rendered Render(string file, byte[] bytes, Format format, ConvertOptions options)
    {
        var path = Path.GetFullPath(file);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (Volatile.Read(ref recent) is { } hit && hit.Path == path && hit.Format == format &&
            hit.Options == options && hit.Hash == hash) return hit.Value;
        var value = format == Format.Pdf ? FromModel(Converter.Convert(bytes, format, options))
            : new Rendered(Converter.ToMarkdownBytes(bytes, format, options), null, []);
        if (value.Text.Length <= 2_000_000 && value.Warnings.Length <= 1024)
            Volatile.Write(ref recent, new Entry(path, hash, format, options, value));
        return value;
    }

    static string? Lines(string text, int first, int last)
    {
        int start = 0, offset = 0, line = 1;
        while (offset < text.Length)
        {
            if (line == first) start = offset;
            int end = text.AsSpan(offset).IndexOfAny('\r', '\n');
            if (end < 0) return line >= first ? text[start..] : null;
            offset += end + 1;
            if (text[offset - 1] == '\r' && offset < text.Length && text[offset] == '\n') offset++;
            if (line++ == last) return text[start..offset];
        }
        return line > first ? text[start..] : null;
    }

    static JsonObject Report(string file, string? output, string formatName, string markdown, int? assetCount)
    {
        JsonObject result;
        if (output is not null)
        {
            var target = Path.GetFullPath(output);
            Io(() =>
            {
                if (Path.GetDirectoryName(target) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
                File.WriteAllText(target, markdown, new UTF8Encoding(false));
            });
            result = new JsonObject { ["written"] = target, ["format"] = formatName, ["chars"] = markdown.Length };
        }
        else
        {
            result = new JsonObject
            {
                ["file"] = file,
                ["format"] = formatName,
                ["chars"] = markdown.Length,
                ["markdown"] = markdown
            };
        }
        if (assetCount is { } count) result["assets"] = count;
        return result;
    }

    // A Format enum name (case-insensitive: docx, excel, ...) or a bare file extension (xlsx, docm, ...).
    static Format? ParseFormat(string value)
    {
        var bare = value.TrimStart('.');
        if (FormatInfo.FromExtension(bare) is { } byExtension) return byExtension;
        return Enum.TryParse<Format>(bare, ignoreCase: true, out var named) && Enum.IsDefined(named)
            && !bare.All(char.IsDigit) ? named : null;
    }

    // The assets of a document as <file stem>-<id>.<ext>: an image keeps its subtype (png, jpeg), anything else is
    // .bin. Null (and nothing written) when a file is there already and --force is not given.
    static int? WriteAssets(OmlDoc.Model.Document document, string stem, string folder, bool force)
    {
        var files = document.Assets.Select(asset =>
        {
            var slash = asset.MediaType.IndexOf('/');
            var kind = slash >= 0 ? asset.MediaType[..slash] : "";
            var subtype = slash >= 0 ? asset.MediaType[(slash + 1)..] : "";
            var extension = kind == "image" ? string.Concat(subtype.Where(char.IsAsciiLetterOrDigit)) : "bin";
            if (extension.Length == 0) extension = "bin";
            return (Path: Path.Combine(Path.GetFullPath(folder), $"{stem}-{asset.Id.Value}.{extension}"), asset.Bytes);
        }).ToList();
        if (!force && files.FirstOrDefault(f => File.Exists(f.Path)).Path is { } taken)
        {
            Console.Error.WriteLine(
                $"Output already exists: {taken}. Use a new --assets folder, delete that file first, or add --force.");
            return null;
        }
        Io(() =>
        {
            Directory.CreateDirectory(folder);
            foreach (var (path, bytes) in files) File.WriteAllBytes(path, bytes);
        });
        return files.Count;
    }

    static byte[] ReadBytes(string path)
    {
        byte[] bytes = [];
        Io(() => bytes = File.ReadAllBytes(path));
        return bytes;
    }

    // A file error as omldoc reports one: code io.
    static void Io(Action action)
    {
        try { action(); }
        catch (IOException e) { throw ConvertException.Io(e.Message); }
        catch (UnauthorizedAccessException e) { throw ConvertException.Io(e.Message); }
    }

    // The cache of `oml doc --search --in`: %LOCALAPPDATA%\oml-cli\doc-cache\<parser version>-<parser build>-<sha256 of
    // the bytes>.md Content-addressed, so a changed file is converted again and a
    // moved one is not. The parser build (the OmlDoc assembly's module id, which a deterministic build changes only
    // when the parser's code changes) is in the name too, because the parser's output can change without its version
    // (OmlDoc 05f2aba changed PDF output and still says 3.0.0): a changed parser never reads an older parser's
    // Markdown.
    static readonly string ParserBuild = typeof(Converter).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..8];
    internal static string CacheFolder => Locations.DocCache;

    // The Markdown of a document file, from the cache when it was converted before. Throws ConvertException (io for a
    // file it cannot read). A cache that cannot be written is only slower: the conversion is still returned.
    internal static string Cached(string file)
    {
        var bytes = ReadBytes(file);
        var cache =
            Path.Combine(
                CacheFolder,
                Converter.ParserVersion + "-" + ParserBuild + "-" + Convert.ToHexStringLower(
                    SHA256.HashData(bytes)) + ".md");
        try { if (File.Exists(cache)) return File.ReadAllText(cache, Encoding.UTF8); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // an unreadable cache entry is converted again
        var format = FormatInfo.FromBytes(bytes) ?? FormatInfo.FromPath(file)
            ?? throw ConvertException.Unsupported($"unrecognized file content and extension: {file}");
        var markdown = Converter.ToMarkdownBytes(bytes, format, ConvertOptions.Default with { Charts = false });
        var temp = cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(CacheFolder);
            File.WriteAllText(temp, markdown, new UTF8Encoding(false));
            File.Move(temp, cache, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // see the comment above: the conversion is still returned
        finally { BestEffort.DeleteFile(temp); }
        return markdown;
    }
}
