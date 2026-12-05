using System.Text.Json;
using System.Text.Json.Serialization;
using OmlDoc.Model;
using OmlDoc.Render.Chunking;
using OmlDoc.Render.Markdown;

namespace OmlDoc.Render.Json;

/// UTF-16 offset to UTF-8 byte offset for one string (built once, O(1) lookups).
internal sealed class Utf8Offsets
{
    private readonly int[] _bytes;

    public Utf8Offsets(string s)
    {
        _bytes = new int[s.Length + 1];
        int b = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            _bytes[i] = b;
            if (c < 0x80) b += 1;
            else if (c < 0x800) b += 2;
            else if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                // 4 bytes for the pair: charge them to the high surrogate, the low one maps to the same spot.
                b += 4;
                _bytes[++i] = b;
                continue;
            }
            else b += 3;
        }
        _bytes[s.Length] = b;
    }

    public int Byte(int charOffset) => _bytes[charOffset];
}

internal sealed record JsonChunkDto(
    string Type,
    int Index,
    List<string> HeadingPath,
    string Text,
    int Tokens,
    JsonSpanDto Span,
    List<int>? Pages = null,
    bool? Oversize = null,
    List<JsonSourceDto?>? Sources = null);

internal sealed record JsonChunkDocDto(
    string SchemaVersion,
    string ParserVersion,
    int MaxTokens,
    string TokenEstimate,
    List<JsonChunkDto> Chunks);

/// One NDJSON line per Markdown piece. Type is the block type (heading, paragraph, list, table, quote,
/// code, rule, math) or frontMatter, headersFooters, note, notice.
internal sealed record JsonLineDto(
    int Seq,
    string Type,
    byte? Level,
    string Text,
    JsonSpanDto Span,
    JsonSourceDto? Source = null);

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JsonChunkDocDto))]
internal partial class OmlDocChunkJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JsonChunkDto))]
[JsonSerializable(typeof(JsonLineDto))]
internal partial class OmlDocNdjsonContext : JsonSerializerContext;

/// Chunked JSON and NDJSON output built on a RenderMap.
public static class StructuredOutput
{
    public const string TokenEstimate = "ascii=1/4, cjk=1, other=1/2 token per UTF-16 char, rounded up";

    /// {"schemaVersion","parserVersion","maxTokens","tokenEstimate","chunks":[...]} with provenance per chunk.
    public static string ChunksJson(RenderMap map, int maxTokens)
    {
        var offsets = new Utf8Offsets(map.Markdown);
        var chunks = Chunker.Split(map, maxTokens);
        var dto = new JsonChunkDocDto(JsonRenderer.SchemaVersion, Converter.ParserVersion, maxTokens, TokenEstimate,
            chunks.ConvertAll(c => ChunkDto(c, offsets)));
        return JsonSerializer.Serialize(dto, OmlDocChunkJsonContext.Default.JsonChunkDocDto) + "\n";
    }

    /// One JSON object per line, written as produced and flushed whenever the page or part changes
    /// (and at the end). Without chunkTokens: one line per Markdown piece. With it: one line per chunk.
    public static void WriteNdjson(RenderMap map, int? chunkTokens, TextWriter w)
    {
        var offsets = new Utf8Offsets(map.Markdown);
        if (chunkTokens is int max)
        {
            string? lastKey = null;
            foreach (var c in Chunker.Split(map, max))
            {
                w.Write(JsonSerializer.Serialize(ChunkDto(c, offsets), OmlDocNdjsonContext.Default.JsonChunkDto));
                w.Write('\n');
                string? key = KeyOf(c.Sources.Count > 0 ? c.Sources[^1] : null);
                if (key != lastKey) w.Flush();
                lastKey = key;
            }
        }
        else
        {
            string? lastKey = null;
            int seq = 0;
            foreach (var p in map.Pieces)
            {
                string key = KeyOf(p.Block?.Source) ?? "";
                if (seq > 0 && key != lastKey) w.Flush();
                lastKey = key;
                var dto = new JsonLineDto(seq++, TypeName(p), (p.Block as Block.Heading)?.Level, map.TextOf(p),
                    JsonRenderer.SpanDto(p.Start, p.End, offsets), JsonRenderer.SourceDto(p.Block?.Source));
                w.Write(JsonSerializer.Serialize(dto, OmlDocNdjsonContext.Default.JsonLineDto));
                w.Write('\n');
            }
        }
        w.Flush();
    }

    private static string? KeyOf(Provenance? s) => s is null ? null : s.Part + "|" + s.Page;

    private static JsonChunkDto ChunkDto(Chunk c, Utf8Offsets offsets)
    {
        List<int>? pages = null;
        foreach (var s in c.Sources)
        {
            if (s is { Page: > 0 } && (pages is null || !pages.Contains(s.Page))) (pages ??= []).Add(s.Page);
        }
        pages?.Sort();
        var sources = c.Sources.Count > 0 && c.Sources.Any(s => s is not null)
            ? c.Sources.Select(s => JsonRenderer.SourceDto(s)).ToList()
            : null;
        return new JsonChunkDto("chunk", c.Index, [.. c.HeadingPath], c.Text, c.Tokens,
            JsonRenderer.SpanDto(c.Start, c.End, offsets), pages, c.Oversize ? true : null, sources);
    }

    private static string TypeName(RenderPiece p) => p.Block switch
    {
        Block.Heading => "heading",
        Block.Paragraph => "paragraph",
        Block.ListBlock => "list",
        Block.TableBlock => "table",
        Block.BlockQuote => "quote",
        Block.CodeBlock => "code",
        Block.Rule => "rule",
        Block.Math => "math",
        _ => p.Kind,
    };
}
