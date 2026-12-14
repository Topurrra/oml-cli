using System.Text;
using System.Text.Json;
using OmlCodeMode.Errors;

namespace OmlCodeMode.Runtime;

/// <summary>
/// Builds the typed program arguments (the guest's <c>args</c> dict) from the command-line sources, with oml's syntax:
/// <c>--args-file FILE</c> and <c>--args-json JSON</c> (a JSON object each, applied in that order), then every
/// <c>--arg NAME=VALUE</c> (VALUE is read as JSON when it is valid JSON, as text otherwise), <c>--arg-text
/// NAME=VALUE</c> (always text) and <c>--arg-json NAME=JSON</c> (must be JSON) in command-line order. A later source
/// wins for a name. </summary>
public static class ProgramArgs
{
    public const string KindAuto = "arg";
    public const string KindText = "text";
    public const string KindJson = "json";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>Compact JSON object for the run, or null when there are no arguments.</summary>
    public static string? Combine(string? argsFile, string? argsJson, IEnumerable<(string Kind, string Item)> items) =>
        Combine(argsFile, argsJson, items, out _);

    /// <summary>
    /// As <see cref="Combine(string?, string?, IEnumerable{ValueTuple{string, string}})"/>, and also gives, for each
    /// name that <c>--arg</c> read as a number, true, false or null, the text as it was typed (compact JSON object name
    /// to text; null when there is none). A later source for the same name drops its entry. Pass it as
    /// <see cref="Models.ExecuteOptions.ArgsTextJson"/> so a number remembers its text (oml's ArgInt and ArgFloat).
    /// </summary>
    public static string? Combine(
        string? argsFile, string? argsJson, IEnumerable<(string Kind, string Item)> items, out string? typedTextJson)
    {
        var names = new List<string>();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var typed = new List<(string Name, string Text)>();

        void Set(string name, string rawJson)
        {
            if (!values.ContainsKey(name))
                names.Add(name);
            values[name] = rawJson;
        }

        void MergeObject(string label, string text)
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(text);
            }
            catch (JsonException ex)
            {
                throw CodemodeException.UsageError(
                    $"{label} is not valid JSON: {ex.Message}", "Pass an object, for example {\"app\": \"web\"}.");
            }

            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw CodemodeException.UsageError(
                        $"{label} must be a JSON object", "For example {\"app\": \"web\"}.");
                foreach (var p in doc.RootElement.EnumerateObject())
                    Set(p.Name, p.Value.GetRawText());
            }
        }

        if (argsFile is not null)
        {
            string text;
            try
            {
                text = File.ReadAllText(argsFile, Utf8NoBom);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException)
            {
                throw CodemodeException.UsageError($"cannot read --args-file {argsFile}: {ex.Message}");
            }

            MergeObject("--args-file", text);
        }

        if (argsJson is not null)
            MergeObject("--args-json", argsJson);

        foreach (var (kind, item) in items)
        {
            var option = kind switch { KindText => "--arg-text", KindJson => "--arg-json", _ => "--arg" };
            var eq = item.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                throw CodemodeException.UsageError(
                    $"{option} takes NAME={(kind == KindJson ? "JSON" : "VALUE")}, got '{item}'",
                    "--arg NAME=VALUE reads VALUE as JSON when it is valid JSON (3, true, [1, 2]) and as text otherwise; --arg-text NAME=VALUE always gives the text; --arg-json NAME=JSON always reads JSON.");
            }

            var name = item[..eq];
            var text = item[(eq + 1)..];
            typed.RemoveAll(t => t.Name == name);
            if (kind == KindText)
            {
                Set(name, QuoteString(text));
                continue;
            }

            if (TryParseJson(text, out var raw))
            {
                Set(name, raw);
                // A number remembers how it was typed; true, false and null get a note from the guest (a bool cannot be
                // subclassed).
                if (kind == KindAuto && (raw is "null" or "true" or "false" || IsNumber(raw)))
                    typed.Add((name, text));
            }
            else if (kind == KindJson)
            {
                throw CodemodeException.UsageError(
                    $"--arg-json {name}: the value is not valid JSON.",
                    $"Write a JSON value, such as --arg-json {name}=40, {name}=true or {name}=[1,2]. For text, pass it with --arg-text {name}=VALUE, which gives the text as it is.");
            }
            else
            {
                Set(name, QuoteString(text));
            }
        }

        typedTextJson = typed.Count == 0 ? null : WriteTyped(typed);
        if (names.Count == 0)
            return null;

        var sb = new StringBuilder("{");
        for (var i = 0; i < names.Count; i++)
        {
            if (i > 0)
                sb.Append(',');
            sb.Append(QuoteString(names[i])).Append(':').Append(values[names[i]]);
        }

        // Values keep the spacing they were typed with; write the whole object back compactly.
        using var doc = JsonDocument.Parse(sb.Append('}').ToString());
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            doc.RootElement.WriteTo(w);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static bool IsNumber(string rawJson) =>
        rawJson.Length > 0 && (rawJson[0] == '-' || char.IsAsciiDigit(rawJson[0]));

    private static string WriteTyped(List<(string Name, string Text)> typed)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            foreach (var (name, text) in typed)
                w.WriteString(name, text);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static bool TryParseJson(string text, out string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            raw = doc.RootElement.GetRawText();
            return true;
        }
        catch (JsonException)
        {
            raw = "";
            return false;
        }
    }

    private static string QuoteString(string s) => JsonSerializer.Serialize(s, ArgsJsonContext.Default.String);
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class ArgsJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
