using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OmlDoc;

namespace OmlCli;

// `oml doc read <file>`: a document (Word, Excel, PowerPoint, OpenDocument, RTF, EPUB, CSV) as GitHub-Flavored Markdown,
// through the vendored omldoc (src/OmlDoc, never edited). Runs in the launcher: no Service Studio. Also the converter of
// `oml doc --search --in`, which keeps each converted file in a cache named by the hash of its bytes (Cached).
static class DocRead
{
    internal const string Usage = "Usage: oml doc read <file> [--out <file.md> [--force]] [--assets <folder>] [--format <fmt>] [--full]   (a document as Markdown: docx, doc, xlsx, xls, xlsb, pptx, odt, ods, odp, rtf, epub, csv; PDF and .ppt are not supported)";

    // Agents read the printed Markdown: past this many characters it is cut, unless --full or --out.
    const int MaxChars = 60_000;

    // The extensions `oml doc --search --in` converts (besides .md). PDF and .ppt are listed so that they get a note
    // ("<path>: unsupported") instead of being left out without a word.
    internal static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".docm", ".doc", ".xlsx", ".xlsm", ".xls", ".xlsb", ".odt", ".ods", ".odp", ".rtf", ".epub", ".csv", ".pptx", ".pdf", ".ppt",
    };

    static int Fail(string message) { Console.Error.WriteLine(message); return 2; }

    public static int Run(string[] args)
    {
        if (args is ["--help" or "-h"]) { Console.WriteLine(Usage); return 0; }
        string? file = null, output = null, assets = null;
        Format? format = null;
        bool full = false, force = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out" or "--assets" or "--format":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith("--")) return Fail($"{args[i]} needs a value. {Usage}");
                    var value = args[++i];
                    if (args[i - 1] == "--out") output = value;
                    else if (args[i - 1] == "--assets") assets = value;
                    else if (ParseFormat(value) is { } named) format = named;
                    else return Fail($"Unknown format '{value}'. Formats: {string.Join(", ", Enum.GetNames<Format>().Select(n => n.ToLowerInvariant()))}, or a file extension such as xlsx. {Usage}");
                    break;
                case "--full": full = true; break;
                case "--force": force = true; break;
                case "--help" or "-h": Console.WriteLine(Usage); return 0;
                default:
                    if (args[i].StartsWith("--")) return Fail($"Unknown option {args[i]}. {Usage}");
                    if (file is not null) return Fail($"One file at a time. {Usage}");
                    file = args[i];
                    break;
            }
        }
        if (file is null) return Fail(Usage);
        if (force && output is null && assets is null) return Fail($"--force goes with --out or --assets. {Usage}");
        if (output is not null && !force && (File.Exists(output) || Directory.Exists(output)))
            return Fail($"Output already exists: {Path.GetFullPath(output)}. Use a new output path, delete that file first, or add --force.");

        try
        {
            var bytes = ReadBytes(file);
            var resolved = format ?? FormatInfo.FromBytes(bytes) ?? FormatInfo.FromPath(file)
                ?? throw ConvertException.Unsupported($"unrecognized file content and extension: {file}");
            var markdown = Converter.ToMarkdownBytes(bytes, resolved);
            var formatName = resolved.ToString().ToLowerInvariant();

            // Images and embedded objects live on the document model, not in the Markdown: a second parse writes them.
            int? assetCount = null;
            if (assets is not null)
            {
                var written = WriteAssets(Converter.ToDocument(bytes, resolved), Path.GetFileNameWithoutExtension(file), assets, force);
                if (written is null) return 2;
                assetCount = written;
            }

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
                result = new JsonObject();
                var shown = markdown;
                if (!full && markdown.Length > MaxChars)
                {
                    shown = Cut(markdown, MaxChars);
                    result["truncated"] = new JsonObject
                    {
                        ["chars"] = markdown.Length,
                        ["hint"] = $"Cut at {shown.Length} of {markdown.Length} characters. Write it whole with --out <file.md>, or print it whole with --full.",
                    };
                }
                result["file"] = file;
                result["format"] = formatName;
                result["chars"] = markdown.Length;
                result["markdown"] = shown;
            }
            if (assetCount is { } count) result["assets"] = count;
            TerminalOutput.PrintNode(result);
            return 0;
        }
        catch (ConvertException e)
        {
            TerminalOutput.PrintNode(new JsonObject { ["error"] = e.Message, ["code"] = e.Code });
            return 1;
        }
    }

    // A Format enum name (case-insensitive: docx, excel, ...) or a bare file extension (xlsx, docm, ...).
    static Format? ParseFormat(string value)
    {
        var bare = value.TrimStart('.');
        if (FormatInfo.FromExtension(bare) is { } byExtension) return byExtension;
        return Enum.TryParse<Format>(bare, ignoreCase: true, out var named) && Enum.IsDefined(named) && !bare.All(char.IsDigit) ? named : null;
    }

    // At a line end when one is near, never inside a surrogate pair.
    static string Cut(string text, int max)
    {
        var end = text.LastIndexOf('\n', max - 1);
        if (end < max * 9 / 10) end = max;
        if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end];
    }

    // The assets of a document as <file stem>-<id>.<ext>: an image keeps its subtype (png, jpeg), anything else is .bin.
    // Null (and nothing written) when a file is there already and --force is not given.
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
            Console.Error.WriteLine($"Output already exists: {taken}. Use a new --assets folder, delete that file first, or add --force.");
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

    // The cache of `oml doc --search --in`: %LOCALAPPDATA%\oml-cli\doc-cache\<sha256 of the bytes>.md (OML_DOC_CACHE
    // overrides the folder, for tests). Content-addressed, so a changed file is converted again and a moved one is not.
    internal static string CacheFolder => Environment.GetEnvironmentVariable("OML_DOC_CACHE") is { Length: > 0 } folder
        ? Path.GetFullPath(folder)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "oml-cli", "doc-cache");

    // The Markdown of a document file, from the cache when it was converted before. Throws ConvertException (io for a
    // file it cannot read). A cache that cannot be written is only slower: the conversion is still returned.
    internal static string Cached(string file)
    {
        var bytes = ReadBytes(file);
        var cache = Path.Combine(CacheFolder, Convert.ToHexStringLower(SHA256.HashData(bytes)) + ".md");
        try { if (File.Exists(cache)) return File.ReadAllText(cache, Encoding.UTF8); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var format = FormatInfo.FromBytes(bytes) ?? FormatInfo.FromPath(file)
            ?? throw ConvertException.Unsupported($"unrecognized file content and extension: {file}");
        var markdown = Converter.ToMarkdownBytes(bytes, format);
        var temp = cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(CacheFolder);
            File.WriteAllText(temp, markdown, new UTF8Encoding(false));
            File.Move(temp, cache, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        finally { try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        return markdown;
    }
}
