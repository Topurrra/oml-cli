using System.Globalization;
using System.Text.Json.Nodes;

namespace OmlCli;

// The modules oml published and when, in published.json in oml studio's data folder (Locations.StudioHome). Linked into
// OmlCli.Core as well (see the Core csproj): the publish writes it (Studio.PublishOneGuarded, single and batch), and oml
// studio reads it (StudioBridge.Client.Find). oml studio keeps the environment's lists for cacheSeconds (config.json, 300
// by default) and cannot see a publish made through Service Studio's own server, so a list it kept can predate the
// publish: while a publish is younger than that, every read goes to the server again (refresh: true).
static class StudioPublishRecord
{
    internal const int DefaultCacheSeconds = 300;
    // Older entries are dropped when the record is written: they can no longer be younger than any cache.
    const int KeepSeconds = 24 * 3600;

    static string FilePath => Path.Combine(Locations.StudioHome, "published.json");

    // After a publish that succeeded. A record that cannot be written never fails the publish.
    public static void Note(string module, DateTime utc)
    {
        try
        {
            var record = Read() ?? new JsonObject();
            var updated = With(record, module, utc);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, updated.ToJsonString());
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // The modules oml published less than cacheSeconds ago (oldest first), read from the record; empty when none or unreadable.
    public static string[] Recent(DateTime now, int cacheSeconds) => Recent(Read(), now, cacheSeconds);

    static JsonObject? Read()
    {
        try { return File.Exists(FilePath) ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    // Pure, for the self-test: the record with this module's publish time, entries older than a day dropped.
    internal static JsonObject With(JsonObject record, string module, DateTime utc)
    {
        var o = new JsonObject();
        foreach (var (name, when) in Entries(record).Where(e => e.name != module && (utc - e.when).TotalSeconds < KeepSeconds))
            o[name] = when.ToString("o", CultureInfo.InvariantCulture);
        o[module] = utc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
        return o;
    }

    // Pure: the modules published in the last cacheSeconds (none when nothing is kept: cacheSeconds 0 or less). A time
    // ahead of now (a clock moved back) counts as recent.
    internal static string[] Recent(JsonObject? record, DateTime now, int cacheSeconds) =>
        cacheSeconds <= 0 || record is null ? []
        : Entries(record).Where(e => (now - e.when).TotalSeconds < cacheSeconds).OrderBy(e => e.when).Select(e => e.name).ToArray();

    static IEnumerable<(string name, DateTime when)> Entries(JsonObject record)
    {
        foreach (var (name, value) in record)
            if (value is JsonValue v && v.TryGetValue<string>(out var text)
                && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var when))
                yield return (name, when);
    }
}
