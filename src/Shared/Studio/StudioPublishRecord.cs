using System.Globalization;
using System.Text.Json.Nodes;

namespace OmlCli.Shared.Studio;

// The modules oml published and when, in published.json in oml studio's data folder (Locations.StudioHome).
// The publish writes it (Studio.PublishOneGuarded, single and batch);
// oml studio reads it (StudioBridge.Client.Find). oml studio keeps the environment's lists for minutes
// and cannot see a publish made through Service Studio's own server, so a list it kept can predate the publish: oml
// studio drops what it fetched before the newest publish (forgetKept), and what it fetched since stays kept.
static class StudioPublishRecord
{
    // Older entries are dropped when the record is written, and not read: no kept list lives that long.
    const int KeepSeconds = 24 * 3600;
    // A time ahead of the clock (the clock was moved back): up to this, it counts as now; further ahead, it is ignored
    // and dropped at the next write (it would make every read fresh until it passed).
    const int AheadSeconds = 60;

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
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // a record that cannot be written never fails the publish; oml studio then keeps a list a little longer
    }

    // The time of the newest publish or deploy in the record, null when none or unreadable.
    public static DateTime? Newest(DateTime now) => Newest(Read(), now);

    static JsonObject? Read()
    {
        try { return File.Exists(FilePath) ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    // Pure, for the self-test: the record with this module's publish time; entries older than a day, or ahead of the
    // clock by more than a minute, dropped.
    internal static JsonObject With(JsonObject record, string module, DateTime utc)
    {
        var o = new JsonObject();
        foreach (var (name, when) in Entries(record).Where(e => e.name != module && Valid(e.when, utc)))
            o[name] = when.ToString("o", CultureInfo.InvariantCulture);
        o[module] = utc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
        return o;
    }

    // Pure: the newest valid time in the record (a time up to a minute ahead of now counts as now), null when none.
    internal static DateTime? Newest(JsonObject? record, DateTime now) =>
        record is null ? null
            : Entries(record).Where(e => Valid(e.when, now)).Select(e => (DateTime?)(e.when > now ? now : e.when))
                .Max();

    static bool Valid(DateTime when, DateTime now) =>
        (now - when).TotalSeconds < KeepSeconds && (when - now).TotalSeconds <= AheadSeconds;

    static IEnumerable<(string name, DateTime when)> Entries(JsonObject record)
    {
        foreach (var (name, value) in record)
            if (value is JsonValue v && v.TryGetValue<string>(out var text)
                && DateTime.TryParse(
                    text,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var when))
                yield return (name, when);
    }
}
