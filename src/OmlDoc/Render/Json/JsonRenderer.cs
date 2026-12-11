using System.Text.Json;
using System.Text.Json.Serialization;
using OmlDoc.Model;
using OmlDoc.Render.Markdown;

namespace OmlDoc.Render.Json;

internal sealed record JsonMetadataDto(
    string? Title,
    string? Author,
    string? Subject,
    string? Created,
    string? Modified);

internal sealed record JsonInlineDto(
    string Type,
    string? Text = null,
    bool? Bold = null,
    bool? Italic = null,
    bool? Strike = null,
    bool? Code = null,
    string? TargetKind = null,
    string? Target = null,
    List<JsonInlineDto>? Content = null,
    string? Alt = null,
    string? ImageKind = null,
    int? AssetId = null,
    string? Id = null,
    string? Tex = null,
    bool? Checked = null);

internal sealed record JsonCellDto(
    uint ColSpan,
    uint RowSpan,
    List<JsonBlockDto> Blocks);

internal sealed record JsonListItemDto(
    string? MarkerLabel,
    List<JsonBlockDto> Blocks);

internal sealed record JsonListDto(
    string Marker,
    ulong Start,
    List<JsonListItemDto> Items);

internal sealed record JsonBlockDto(
    string Type,
    byte? Level = null,
    string? Anchor = null,
    List<JsonInlineDto>? Inlines = null,
    JsonListDto? List = null,
    string? TableKind = null,
    int? HeaderRows = null,
    List<List<JsonCellDto>>? Rows = null,
    List<JsonBlockDto>? Blocks = null,
    string? Lang = null,
    string? Text = null,
    string? Tex = null,
    JsonSourceDto? Source = null,
    JsonSpanDto? Span = null);

/// Provenance (only with --provenance). Bbox is [x0, y0, x1, y1] in PDF user space points, origin bottom-left.
internal sealed record JsonSourceDto(
    string? Part = null,
    int? Page = null,
    float[]? Bbox = null,
    string? Range = null,
    int? Index = null);

/// Position of a block in the Markdown output: UTF-16 offsets (End exclusive) and the same in UTF-8 bytes.
internal sealed record JsonSpanDto(int Start, int End, int ByteStart, int ByteEnd);

internal sealed record JsonNoteDto(
    string Id,
    string Kind,
    List<JsonBlockDto> Blocks);

internal sealed record JsonAssetDto(
    int Id,
    string MediaType,
    string OriginPart,
    int ByteLength);

internal sealed record JsonDocumentDto(
    string SchemaVersion,
    string ParserVersion,
    JsonMetadataDto? Metadata,
    List<JsonBlockDto> Blocks,
    List<JsonBlockDto>? HeadersAndFooters,
    List<string>? Notices,
    List<JsonNoteDto>? Notes,
    List<JsonAssetDto>? Assets);

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JsonDocumentDto))]
internal partial class OmlDocJsonContext : JsonSerializerContext;

/// NativeAOT-safe structured JSON renderer for the Document model.
public static class JsonRenderer
{
    public const string SchemaVersion = "1.0";

    public static string Render(Document doc)
    {
        var dto = ToDto(doc);
        return JsonSerializer.Serialize(dto, OmlDocJsonContext.Default.JsonDocumentDto) + "\n";
    }

    /// Like Render, with `source` (provenance) and `span` (offsets into the Markdown of the map) on every
    /// top-level body block. All other fields are as in Render.
    public static string Render(Document doc, RenderMap map)
    {
        var dto = ToDto(doc);
        var offsets = new Utf8Offsets(map.Markdown);
        var byBlock = new Dictionary<Block, RenderPiece>(ReferenceEqualityComparer.Instance);
        foreach (var p in map.Pieces) if (p.Block is { } b) byBlock[b] = p;
        for (int i = 0; i < doc.Blocks.Count && i < dto.Blocks.Count; i++)
        {
            var src = SourceDto(doc.Blocks[i].Source);
            JsonSpanDto? span = byBlock.TryGetValue(doc.Blocks[i], out var piece)
                ? SpanDto(piece.Start, piece.End, offsets)
                : null;
            if (src is not null || span is not null) dto.Blocks[i] = dto.Blocks[i] with { Source = src, Span = span };
        }
        return JsonSerializer.Serialize(dto, OmlDocJsonContext.Default.JsonDocumentDto) + "\n";
    }

    internal static JsonSpanDto SpanDto(int start, int end, Utf8Offsets offsets) =>
        new(start, end, offsets.Byte(start), offsets.Byte(end));

    internal static JsonSourceDto? SourceDto(Provenance? p) =>
        p is null
            ? null
            : new JsonSourceDto(p.Part, p.Page > 0 ? p.Page : null, p.Bbox, p.Range, p.Index >= 0 ? p.Index : null);

    private static JsonDocumentDto ToDto(Document doc)
    {
        JsonMetadataDto? meta = doc.Metadata is { IsEmpty: false } m
            ? new JsonMetadataDto(m.Title, m.Author, m.Subject, m.Created, m.Modified)
            : null;

        var blocks = MapBlocks(doc.Blocks);
        List<JsonBlockDto>? hf = doc.HeadersAndFooters.Count > 0 ? MapBlocks(doc.HeadersAndFooters) : null;
        List<string>? notices = doc.Notices.Count > 0 ? [.. doc.Notices] : null;
        List<JsonNoteDto>? notes = doc.Notes.Count > 0
            ? doc.Notes
                .Select(n => new JsonNoteDto(n.Id, n.Kind.ToString().ToLowerInvariant(), MapBlocks(n.Blocks)))
                .ToList()
            : null;
        List<JsonAssetDto>? assets = doc.Assets.Count > 0
            ? doc.Assets.Select(a => new JsonAssetDto(a.Id.Value, a.MediaType, a.OriginPart, a.Bytes.Length)).ToList()
            : null;

        return new JsonDocumentDto(
            SchemaVersion,
            Converter.ParserVersion,
            meta,
            blocks,
            hf,
            notices,
            notes,
            assets);
    }

    private static List<JsonBlockDto> MapBlocks(IReadOnlyList<Block> blocks)
    {
        var output = new List<JsonBlockDto>(blocks.Count);
        foreach (var b in blocks)
        {
            switch (b)
            {
                case Block.Heading h:
                    output.Add(new JsonBlockDto(
                        "heading", Level: h.Level, Anchor: h.Anchor, Inlines: MapInlines(h.Content)));
                    break;
                case Block.Paragraph p:
                    output.Add(new JsonBlockDto("paragraph", Inlines: MapInlines(p.Inlines)));
                    break;
                case Block.ListBlock lb:
                    output.Add(new JsonBlockDto("list", List: new JsonListDto(
                        lb.List.Marker.ToString(),
                        lb.List.Start,
                        lb.List.Items
                            .Select(it => new JsonListItemDto(it.MarkerLabel, MapBlocks(it.Blocks)))
                            .ToList())));
                    break;
                case Block.TableBlock tb:
                {
                    var rows = new List<List<JsonCellDto>>(tb.Table.Grid.Count);
                    foreach (var row in tb.Table.Grid)
                    {
                        var rList = new List<JsonCellDto>();
                        foreach (var slot in row)
                        {
                            if (slot is CellSlot.Origin o)
                                rList.Add(new JsonCellDto(o.Cell.ColSpan, o.Cell.RowSpan, MapBlocks(o.Cell.Blocks)));
                        }
                        rows.Add(rList);
                    }
                    output.Add(new JsonBlockDto(
                        "table",
                        TableKind: tb.Table.Kind.ToString().ToLowerInvariant(),
                        HeaderRows: tb.Table.HeaderRows,
                        Rows: rows));
                    break;
                }
                case Block.BlockQuote bq:
                    output.Add(new JsonBlockDto("quote", Blocks: MapBlocks(bq.Blocks)));
                    break;
                case Block.CodeBlock cb:
                    output.Add(new JsonBlockDto("code", Lang: cb.Lang, Text: cb.Text));
                    break;
                case Block.Rule:
                    output.Add(new JsonBlockDto("rule"));
                    break;
                case Block.Math m:
                    output.Add(new JsonBlockDto("math", Tex: m.Tex));
                    break;
            }
        }
        return output;
    }

    private static List<JsonInlineDto> MapInlines(IReadOnlyList<Inline> inlines)
    {
        var output = new List<JsonInlineDto>(inlines.Count);
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case Inline.Text t:
                    output.Add(new JsonInlineDto(
                        "text",
                        Text: t.Value,
                        Bold: t.Style.Bold ? true : null,
                        Italic: t.Style.Italic ? true : null,
                        Strike: t.Style.Strike ? true : null,
                        Code: t.Style.Code ? true : null));
                    break;
                case Inline.Link l:
                {
                    string tKind = l.Target switch
                    {
                        LinkTarget.External => "external",
                        LinkTarget.Relative => "relative",
                        LinkTarget.Anchor => "anchor",
                        _ => "unknown",
                    };
                    output.Add(new JsonInlineDto(
                        "link", TargetKind: tKind, Target: l.Target.Value, Content: MapInlines(l.Content)));
                    break;
                }
                case Inline.Image img:
                {
                    string ik = img.Source switch
                    {
                        ImageSource.External => "external",
                        ImageSource.Asset => "asset",
                        _ => "unavailable",
                    };
                    string? url = img.Source is ImageSource.External ext ? ext.Url : null;
                    int? aid = img.Source is ImageSource.Asset a ? a.Id.Value : null;
                    output.Add(new JsonInlineDto("image", Alt: img.Alt, ImageKind: ik, Target: url, AssetId: aid));
                    break;
                }
                case Inline.Anchor a:
                    output.Add(new JsonInlineDto("anchor", Id: a.Id));
                    break;
                case Inline.NoteRef nr:
                    output.Add(new JsonInlineDto("noteRef", Id: nr.Id));
                    break;
                case Inline.LineBreak:
                    output.Add(new JsonInlineDto("lineBreak"));
                    break;
                case Inline.Math m:
                    output.Add(new JsonInlineDto("math", Tex: m.Tex));
                    break;
                case Inline.Checkbox cb:
                    output.Add(new JsonInlineDto("checkbox", Checked: cb.Checked));
                    break;
            }
        }
        return output;
    }
}
