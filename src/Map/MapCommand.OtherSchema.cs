using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Map;

// oml doctor's map line, beside the map queries' own Root and MapSchema, so both agree on which files are older.
static partial class MapCommand
{
    internal sealed record OtherMap(string Project, int Old, int Files, string Schemas, string Current);

    // One rule for the map queries (Load) and doctor: a file is older when map build stored another schema in it. Map
    // build has always written one, so a file without it was not written by oml and is not called older (map build
    // reads it again).
    internal static bool OtherSchemaThan(string schema) => schema.Length > 0 && schema != MapSchema;

    // The map named by <folder>/.oml/map.json when some of its input files were read with a schema other than this
    // oml's. Null without such a map, or when it cannot be read.
    internal static OtherMap? OtherSchema(string folder)
    {
        try
        {
            var here = Path.Combine(folder, ".oml", "map.json");
            if (!File.Exists(here)) return null;
            var project = S(JsonNode.Parse(File.ReadAllText(here))?["project"]);
            var sources = Path.Combine(Root, project, "sources");
            if (project.Length == 0 || !Directory.Exists(sources)) return null;
            var schemas = Directory.EnumerateFiles(sources, "*.json").Select(SchemaOf).ToList();
            var old = schemas.Where(OtherSchemaThan).ToList();
            return old.Count == 0 ? null
                : new OtherMap(project, old.Count, schemas.Count,
                    string.Join(", ", old.Distinct().Order(StringComparer.Ordinal)), MapSchema);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    // The top-level "schema" string of a sources/*.json file, "" when it has none. Read as a stream that stops at it:
    // map build writes it first, and doctor must not parse files of several MB on every run.
    static string SchemaOf(string file)
    {
        using var stream = File.OpenRead(file);
        var buffer = new byte[16 * 1024];
        var length = 0;
        var first = true;
        var state = new JsonReaderState();
        var next = false; // the token after the top-level "schema" name is its value
        while (true)
        {
            var read = stream.Read(buffer, length, buffer.Length - length);
            length += read;
            var skip = 0;
            if (first && length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF) skip = 3;
            // a UTF-8 byte order mark
            first = false;
            var reader = new Utf8JsonReader(buffer.AsSpan(skip, length - skip), read == 0, state);
            while (reader.Read())
            {
                if (next) return reader.TokenType == JsonTokenType.String ? reader.GetString() ?? "" : "";
                if (reader.CurrentDepth == 0 && reader.TokenType != JsonTokenType.StartObject) return "";
                next = reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName
                    && reader.ValueTextEquals("schema"u8);
            }
            if (read == 0) return "";
            state = reader.CurrentState;
            var used = skip + (int)reader.BytesConsumed;
            Buffer.BlockCopy(buffer, used, buffer, 0, length - used);
            length -= used;
            if (length == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2); // one token longer than the
            // buffer
        }
    }
}
