using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OmlCli.Shared.Checks;

// How serious a finding is: high, medium or low. One type for check, review, architecture and afk, so a misspelled level
// cannot compile into a comparison and an unknown one is refused where it enters (a rules file, a reviewer's answer),
// not weighted as the default somewhere later. The text form is the lowercase word, in the JSON, the reports and the
// messages.
[JsonConverter(typeof(SeverityJson))]
readonly struct Severity : IEquatable<Severity>
{
    readonly byte rank;

    Severity(byte rank) => this.rank = rank;

    public static readonly Severity High = new(0);
    public static readonly Severity Medium = new(1);
    public static readonly Severity Low = new(2);

    // Most serious first.
    public static readonly Severity[] All = [High, Medium, Low];

    // 0 for high, 1 for medium, 2 for low: sort ascending to put the serious findings first.
    public int Rank => rank;

    public string Text => rank switch { 0 => "high", 1 => "medium", _ => "low" };

    // The rank of the severity written in a finding read back from JSON; -1 for anything else, which sorts first.
    public static int RankOf(string? text) => TryParse(text, out var severity) ? severity.Rank : -1;

    // Only the exact lowercase words. A caller that accepts other casing lowercases the text first.
    public static bool TryParse([NotNullWhen(true)] string? text, out Severity severity)
    {
        severity = text switch { "high" => High, "medium" => Medium, "low" => Low, _ => default };
        return text is "high" or "medium" or "low";
    }

    // For the catalog tables and the finding builders, which write the level as a literal: a typo throws when the
    // table is first built, so every test run finds it.
    public static implicit operator Severity(string text) =>
        TryParse(text, out var severity) ? severity : throw new ArgumentException($"Not a severity: '{text}'.", nameof(text));

    public bool Equals(Severity other) => rank == other.rank;
    public override bool Equals(object? obj) => obj is Severity other && Equals(other);
    public override int GetHashCode() => rank;
    public override string ToString() => Text;
    public static bool operator ==(Severity left, Severity right) => left.Equals(right);
    public static bool operator !=(Severity left, Severity right) => !left.Equals(right);
}

sealed class SeverityJson : JsonConverter<Severity>
{
    public override Severity Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Severity.TryParse(reader.GetString(), out var severity) ? severity : throw new JsonException("Not a severity.");

    public override void Write(Utf8JsonWriter writer, Severity value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Text);
}
