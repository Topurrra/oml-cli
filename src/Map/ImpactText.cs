using System.Globalization;
using System.Text.Json.Nodes;

namespace OmlCli.Map;

// The impact report's words (Map/impact-text.json): one table for the report and its page. A text is a whole sentence
// with {0}, {1} places; .one/.many follow a number. Names are put in as they are. The report is in English.
static class ImpactText
{
    static readonly Lazy<Dictionary<string, string>> table = new(() =>
    {
        using var stream = typeof(ImpactText).Assembly.GetManifestResourceStream("OmlCli.impact.text.json")
            ?? throw new InvalidOperationException("The impact report's texts are missing from oml.");
        var doc = JsonNode.Parse(stream)!.AsObject();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, node) in doc)
            if (key != "//" && node is JsonValue v && v.TryGetValue<string>(out var text)) map[key] = text;
        return map;
    });

    internal static string T(string key, params object?[] args)
    {
        if (!table.Value.TryGetValue(key, out var template))
            throw new InvalidOperationException($"The impact report has no text '{key}'.");
        return args.Length == 0 ? template : string.Format(CultureInfo.InvariantCulture, template, args);
    }

    // key.one or key.many by the number, which is {0}; the rest are {1}, {2}.
    internal static string N(string key, int n, params object?[] rest) =>
        T(key + (n == 1 ? ".one" : ".many"), [n, .. rest]);

    internal static bool Has(string key) => table.Value.ContainsKey(key);

    // A, B and C.
    internal static string List(IEnumerable<string> items)
    {
        var list = items.ToList();
        var and = T("list.and");
        return list.Count switch
        {
            0 => "",
            1 => list[0],
            _ => string.Join(", ", list.Take(list.Count - 1)) + and
            + list[^1]
        };
    }

    // 3 December 2026, 14:05, in this computer's time.
    internal static string Date(DateTimeOffset when)
    {
        var local = when.ToLocalTime();
        return T("date", local.Day, T("month." + local.Month), local.Year,
            local.ToString("HH:mm", CultureInfo.InvariantCulture));
    }

    // A date oml or the platform wrote (ISO); the text as it is when it is not one.
    internal static string Date(string? text) =>
        string.IsNullOrWhiteSpace(text) ? T("unknown")
        : DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            ? Date(d) : text;

    // Every text, for the page.
    internal static JsonObject All()
    {
        var o = new JsonObject();
        foreach (var (key, text) in table.Value) o[key] = text;
        return o;
    }
}
