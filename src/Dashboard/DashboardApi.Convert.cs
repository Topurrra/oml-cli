using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Result = OmlCli.Cli.InProcessCommand.Result;

namespace OmlCli;

static partial class Dashboard
{
    static readonly string[] FontTypes = [".ttf", ".otf", ".woff", ".woff2"];
    static readonly string[] ImageTypes = [".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico", ".svg"];

    static async Task<Reply> ConvertFonts(JsonObject body)
    {
        var (folder, names) = SaveUploads(body, FontTypes);
        try
        {
            var output = Path.Combine(folder, "out");
            var r = await Oml("font", "batch", Path.Combine(folder, "in"), "--out", output);
            return Converted(r, folder, output, names, $"oml font woff2 {Quote(names[0])}", "fonts-woff2.zip");
        }
        finally { BestEffort.DeleteFolder(folder); }
    }

    static async Task<Reply> ConvertImages(JsonObject body)
    {
        // Every option is checked here with the CLI's ranges, so a wrong value gets a clear 400, never a silent
        // default. An unknown format is refused: silently ignoring it once returned a PNG for "ico".
        var to = Str(body, "to") is { Length: > 0 } t
            ? t is "png" or "jpeg" or "webp" or "svg" or "ico" ? t
                : throw new BadInput($"{Field("to")} must be png, jpeg, webp, svg or ico, not '{t}'.")
            : null;
        var options = new List<(string key, string option, string value)>();
        if (to is not null) options.Add(("to", "--to", to));
        void Option(string key, string? value, bool allowed, string refusal)
        {
            if (value is null) return;
            if (!allowed) throw new BadInput($"{Field(key)} {refusal}.");
            options.Add((key, ImageFields[key].option, value));
        }
        const string notIco = "does not apply to ICO: the icon sizes set the frames";
        Option("maxWidth", Whole(body, "maxWidth", 1, 100000), to != "ico", notIco);
        Option("maxHeight", Whole(body, "maxHeight", 1, 100000), to != "ico", notIco);
        Option(
            "quality", Whole(body, "quality", 1, 100), to is null or "jpeg" or "webp", "applies to JPEG and WebP only");
        Option("sizes", Sizes(body), to == "ico", "needs the ICO format");
        var mode = Str(body, "mode");
        if (!Empty(body, "mode") && mode is not ("trace" or "embed"))
            throw new BadInput($"{Field("mode")} must be trace or embed.");
        Option("mode", mode, to == "svg", "needs the SVG format");
        var trace = to == "svg" && mode != "embed";
        const string traceOnly = "only applies to tracing: the SVG format with mode trace";
        Option("colors", Whole(body, "colors", 1, 32), trace, traceOnly);
        Option("tolerance", Number(body, "tolerance", 0.1, 5), trace, traceOnly);
        Option("minArea", Number(body, "minArea", 0, 1_000_000), trace, traceOnly);
        Option("alphaThreshold", Whole(body, "alphaThreshold", 1, 255), trace, traceOnly);
        Option("transparentBg", OptionFlag(body, "transparentBg"), trace, traceOnly);
        Option("precision", Whole(body, "precision", 0, 10), to == "svg", "needs the SVG format");
        Option("removeIds", OptionFlag(body, "removeIds"), to == "svg", "needs the SVG format");
        Option("aggressive", OptionFlag(body, "aggressive"), to == "svg", "needs the SVG format");
        Option("stripTitle", OptionFlag(body, "stripTitle"), to == "svg", "needs the SVG format");
        // The CLI cannot keep ICO, GIF or BMP as they are; ask for a format instead of a per-file error that names a
        // CLI option.
        if (to is null && body["files"] is JsonArray uploads &&
            uploads.Any(
                f =>
                    Path.GetExtension(f?["name"]?.GetValue<string>() ?? "")
                        .ToLowerInvariant() is ".ico" or ".gif" or ".bmp"))
            throw new BadInput(
                "ICO, GIF and BMP files need a target format. Pick PNG, WebP, JPEG, SVG or ICO under Format.");
        var (folder, names) = SaveUploads(body, ImageTypes);
        try
        {
            // Only what some file of this request uses: tracing options need a PNG or JPEG, the SVG-only optimizer
            // options need an SVG. So the run and the shown command hold only what applies (the CLI refuses tracing
            // options for an SVG file).
            var svgs = names.Count(n => Path.GetExtension(n).Equals(".svg", StringComparison.OrdinalIgnoreCase));
            var applied =
                options.Where(
                    o =>
                        !(svgs == names.Count && TraceKeys.Contains(o.key))
                        && !(svgs == 0 && SvgInputKeys.Contains(o.key)))
                .SelectMany(o => o.value.Length == 0 ? [o.option] : new[] { o.option, o.value }).ToList();
            var output = Path.Combine(folder, "out");
            var r = await Oml([.. new[] { "image", "batch", Path.Combine(folder, "in") }, .. applied, "--out", output]);
            // One file: the command a person types for it. Several: the batch form, with the folders named in words.
            var shown = names.Count == 1 ? CliText(new[] { "image", names[0] }.Concat(applied))
                : "oml image batch <folder with these files> " + (applied.Count > 0 ? CliText(applied)[4..] + " " : "")
                    + "--out <output folder>";
            return Converted(r, folder, output, names, shown, "images-optimized.zip");
        }
        finally { BestEffort.DeleteFolder(folder); }
    }

    // Each image field of the page: its label there and its CLI option. Errors name both: "Colours (--colors) must
    // ...".
    static readonly Dictionary<string, (string label, string option)> ImageFields = new()
    {
        ["to"] = ("Format", "--to"),
        ["maxWidth"] = ("Max width", "--max-width"),
        ["maxHeight"] = ("Max height", "--max-height"),
        ["quality"] = ("Quality", "--quality"),
        ["sizes"] = ("Icon sizes", "--sizes"),
        ["mode"] = ("Mode", "--mode"),
        ["colors"] = ("Colours", "--colors"),
        ["tolerance"] = ("Smoothness", "--tolerance"),
        ["minArea"] = ("Remove specks under", "--min-area"),
        ["alphaThreshold"] = ("Alpha threshold", "--alpha-threshold"),
        ["transparentBg"] = ("Transparent background", "--transparent-bg"),
        ["precision"] = ("Decimals", "--precision"),
        ["removeIds"] = ("Remove unused ids", "--remove-ids"),
        ["aggressive"] = ("Smallest result", "--aggressive"),
        ["stripTitle"] = ("Remove the title and description", "--strip-title"),
    };
    static readonly string[] TraceKeys = ["mode", "colors", "tolerance", "minArea", "alphaThreshold", "transparentBg"];
    static readonly string[] SvgInputKeys = ["removeIds", "aggressive", "stripTitle"];
    static string Field(string key) => ImageFields.TryGetValue(key, out var f) ? $"{f.label} ({f.option})" : key;

    // Checked option values, as command-line text. Absent, null or "" gives null (the CLI default).
    static bool Empty(JsonObject body, string name) =>
        body[name] is null || body[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length == 0;

    static string? Whole(JsonObject body, string name, int min, int max)
    {
        if (Empty(body, name)) return null;
        if (body[name] is JsonValue v && v.TryGetValue<double>(out var n) && n == Math.Floor(n) && n >= min && n <= max)
            return ((int)n).ToString(CultureInfo.InvariantCulture);
        throw new BadInput($"{Field(name)} must be a whole number from {min} to {max}.");
    }

    static string? Number(JsonObject body, string name, double min, double max)
    {
        if (Empty(body, name)) return null;
        if (body[name] is JsonValue v && v.TryGetValue<double>(out var n) && n >= min && n <= max)
            return n.ToString("0.###", CultureInfo.InvariantCulture);
        throw new BadInput(
            $"{Field(name)} must be a number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}.");
    }

    // true gives the bare option (""); false or absent gives nothing.
    static string? OptionFlag(JsonObject body, string name) => body[name] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<bool>(out var b) => b ? "" : null,
        _ => throw new BadInput($"{Field(name)} must be true or false."),
    };

    // ICO frame sizes: whole numbers 1-256, no repeats, as the CLI checks them.
    static string? Sizes(JsonObject body)
    {
        if (body["sizes"] is null) return null;
        if (body["sizes"] is not JsonArray list || list.Count is 0 or > 16)
            throw new BadInput($"{Field("sizes")} must be a list of 1 to 16 sizes, such as [16, 32, 48].");
        var sizes = new List<int>();
        foreach (var item in list)
        {
            if (item is not JsonValue v || !v.TryGetValue<double>(out var n) || n != Math.Floor(n) || n is < 1 or > 256)
                throw new BadInput($"{Field("sizes")}: each size must be a whole number from 1 to 256.");
            if (sizes.Contains((int)n)) throw new BadInput($"{Field("sizes")}: {n} is listed twice.");
            sizes.Add((int)n);
        }
        return string.Join(",", sizes.Order());
    }

    static string Quote(string name) => CliText([name])[4..];

    // One row per uploaded file with sizes and the converted bytes, plus a zip when there is more than one result.
    static Reply Converted(Result r, string folder, string output, List<string> names, string cli, string zipName)
    {
        var rows = new JsonArray();
        var made = new List<(string name, byte[] data)>();
        var results = (r.Output as JsonObject)?["results"] as JsonArray ?? [];
        foreach (var item in results.OfType<JsonObject>())
        {
            var input = item["input"]?.GetValue<string>() ?? "";
            var row = new JsonObject
            {
                ["name"] = Path.GetFileName(input),
                ["inputBytes"] = item["inputBytes"]?.DeepClone()
            };
            if (item["error"] is { } error) row["error"] = Scrub(error, folder)?.ToString();
            else if (item["status"]?.GetValue<string>() is { } status) row["note"] = status;
            else if (item["output"]?.GetValue<string>() is { } file && File.Exists(file)
                && Path.GetFullPath(file).StartsWith(output, StringComparison.OrdinalIgnoreCase))
            {
                var data = File.ReadAllBytes(file);
                row["output"] = Path.GetFileName(file);
                row["outputBytes"] = data.Length;
                foreach (var extra in new[] { "inputFormat", "outputFormat", "before", "after" })
                    if (item[extra] is { } value) row[extra] = value.DeepClone();
                if (item["details"] is { } details) row["details"] = Scrub(details, folder); // mode, colours, sizes, kept and the reason
                row["data"] = Convert.ToBase64String(data);
                made.Add((Path.GetFileName(file), data));
            }
            rows.Add(row);
        }
        if (results.Count == 0 && r.Output is JsonObject o && o["error"] is { } failure)
            rows.Add(
                new JsonObject { ["name"] = string.Join(", ", names), ["error"] = Scrub(failure, folder)?.ToString() });
        var extraFields = new JsonObject { ["files"] = rows };
        if (made.Count > 1)
        {
            var zipFile = Path.Combine(NewWorkFolder("zips"), zipName); // a file, not memory: /download keeps only its path
            using (var zip = ZipFile.Open(zipFile, ZipArchiveMode.Create))
                foreach (var (name, data) in made)
                {
                    using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open(); // already compressed formats
                    entry.Write(data);
                }
            extraFields["zipDownload"] = AddDownload(zipName, "application/zip", zipFile);
        }
        return Wrap(r with { Output = null, Cli = cli }, extraFields);
    }

    // Uploaded files go to a fresh temporary folder (in\<name>) that the caller deletes after the response is built.
    static (string folder, List<string> names) SaveUploads(JsonObject body, string[] allowed)
    {
        if (body["files"] is not JsonArray files || files.Count == 0) throw new BadInput("Drop at least one file.");
        if (files.Count > 200) throw new BadInput("Send at most 200 files at once.");
        var folder = Directory.CreateTempSubdirectory("oml-dashboard-").FullName;
        var names = new List<string>();
        try
        {
            var input = Directory.CreateDirectory(Path.Combine(folder, "in")).FullName;
            foreach (var file in files.OfType<JsonObject>())
            {
                var name = Str(file, "name") ?? "";
                if (name != Path.GetFileName(name) || name.Length == 0 || name.Length > 150
                    || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.StartsWith('.')
                    || name.StartsWith('-'))
                    throw new BadInput($"Not a usable file name: '{Str(file, "name")}'.");
                if (!allowed.Contains(Path.GetExtension(name).ToLowerInvariant()))
                    throw new BadInput($"{name}: use {string.Join(", ", allowed)} files here.");
                if (names.Contains(name, StringComparer.OrdinalIgnoreCase))
                    throw new BadInput($"{name} was sent twice.");
                byte[] data;
                try { data = Convert.FromBase64String(Str(file, "data") ?? ""); }
                catch (FormatException) { throw new BadInput($"{name}: the file data did not arrive correctly."); }
                if (data.Length == 0) throw new BadInput($"{name} is empty.");
                if (!LooksLike(Path.GetExtension(name).ToLowerInvariant(), data))
                    throw new BadInput(
                        $"{name}: the content is not a {Path.GetExtension(name).TrimStart('.').ToUpperInvariant()} file. Was it renamed?");
                File.WriteAllBytes(Path.Combine(input, name), data);
                names.Add(name);
            }
            return (folder, names);
        }
        catch { BestEffort.DeleteFolder(folder); throw; }
    }

    // The first bytes of a font or an image must match its extension: a renamed file never reaches a converter.
    // Modules and packages (.oml, .oap) are checked by the commands that read them.
    internal static bool LooksLike(string extension, byte[] data)
    {
        bool Starts(params byte[] sig) => data.Length >= sig.Length && data.AsSpan(0, sig.Length).SequenceEqual(sig);
        bool Ascii(string sig, int at = 0) =>
            data.Length >= at + sig.Length && System.Text.Encoding.ASCII.GetString(data, at, sig.Length) == sig;
        return extension switch
        {
            ".ttf" => Starts(0, 1, 0, 0) || Ascii("true") || Ascii("OTTO"),
            ".otf" => Ascii("OTTO") || Starts(0, 1, 0, 0),
            ".woff" => Ascii("wOFF"),
            ".woff2" => Ascii("wOF2"),
            ".png" => Starts(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A),
            ".jpg" or ".jpeg" => Starts(0xFF, 0xD8, 0xFF),
            ".gif" => Ascii("GIF87a") || Ascii("GIF89a"),
            ".bmp" => Ascii("BM"),
            ".webp" => Ascii("RIFF") && Ascii("WEBP", 8),
            ".ico" => Starts(0, 0, 1, 0),
            ".svg" => System.Text.Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 4096))
                .Contains("<svg", StringComparison.OrdinalIgnoreCase),
            _ => true,
        };
    }

    // Temporary folder names mean nothing to a person and should not reach the page.
    static JsonNode? Scrub(JsonNode? node, string folder) =>
        node is null ? null
            : JsonNode.Parse(
                node.ToJsonString().Replace(JsonEncodedText.Encode(folder + Path.DirectorySeparatorChar).ToString(), "")
            .Replace(JsonEncodedText.Encode(folder).ToString(), ""));
}
