using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Qa.Cache;

// "$unique:<name>" in a browser script (after e2e's unique()): a value that is new on every run, such as a todo called
// $unique:todo or an email $unique:mail@example.test. It is read as <name>-<six random letters and digits>
// (todo-k3x9a2), the same everywhere in one run, new in the next run (and in a --retries attempt). It stands in any
// text of the script except an agent step's instruction, which stays as written so the recording's key does not change
// from run to run; the agent is told the value the run uses ("uniques" in its JSON).
//
// A recording never keeps the value: where it appeared in an action's text or target, in an end anchor or in the route,
// the file holds {{unique:<name>}}, and a replay fills in this run's value. That is how a step that creates
// "todo-k3x9a2" replays a month later as "todo-8m2q7z" and its end anchors still hold. Only the spelling as given is
// templated (not a slug or an encoded form of it).
static class QaUnique
{
    static readonly Regex Use = new(@"\$unique:([A-Za-z][A-Za-z0-9_]*)");
    static readonly Regex Slot = new(@"\{\{unique:([A-Za-z][A-Za-z0-9_]*)\}\}");
    static readonly Dictionary<string, string> Values = [];
    static readonly object Gate = new();

    // A new run (or attempt) reads new values.
    public static void NewRun() { lock (Gate) Values.Clear(); }

    public static string Value(string name)
    {
        lock (Gate)
        {
            if (!Values.TryGetValue(name, out var v))
            {
                const string Letters = "abcdefghijklmnopqrstuvwxyz0123456789";
                v = name + "-"
                    + string.Concat(Enumerable.Range(0, 6)
                        .Select(_ => Letters[RandomNumberGenerator.GetInt32(Letters.Length)]));
                Values[name] = v;
            }
            return v;
        }
    }

    // The values this run has read so far, as {name: value}; null when none.
    public static JsonObject? Used()
    {
        lock (Gate) return Values.Count == 0 ? null
            : new JsonObject(Values.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value))));
    }

    public static string Expand(string s) => s.Contains("$unique:", StringComparison.Ordinal)
        ? Use.Replace(s, m => Value(m.Groups[1].Value)) : s;
    public static string Fill(string s) => s.Contains("{{unique:", StringComparison.Ordinal)
        ? Slot.Replace(s, m => Value(m.Groups[1].Value)) : s;

    // The text with the values of the map (a recording's "uniques": {name: value}) replaced by their slots; longest
    // value first.
    public static string Template(string s, JsonObject? map)
    {
        if (map is null) return s;
        foreach (var (name, value) in map.Where(p => p.Value is JsonValue)
            .Select(p => (p.Key, p.Value!.GetValue<string>())).OrderByDescending(p => p.Item2.Length))
            if (value.Length > 0) s = s.Replace(value, "{{unique:" + name + "}}", StringComparison.Ordinal);
        return s;
    }
    public static string TemplateCurrent(string s) => Template(s, Used());

    // A deep copy with every string passed through f.
    public static JsonNode? Map(JsonNode? node, Func<string, string> f) => node switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => JsonValue.Create(f(s)),
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Map(p.Value, f)))),
        JsonArray a => new JsonArray([.. a.Select(x => Map(x, f))]),
        _ => node.DeepClone(),
    };

    // The script's steps with $unique:<name> read, except in the "act" instruction of an agent step.
    public static JsonElement Expand(JsonElement steps)
    {
        if (!steps.GetRawText().Contains("$unique:", StringComparison.Ordinal)) return steps;
        JsonNode? Walk(JsonNode? n) => n switch
        {
            JsonObject o =>
                new JsonObject(
                    o.Select(p => KeyValuePair.Create(p.Key, p.Key == "act" ? p.Value?.DeepClone() : Walk(p.Value)))),
            JsonArray a => new JsonArray([.. a.Select(Walk)]),
            JsonValue v when v.TryGetValue<string>(out var s) => JsonValue.Create(Expand(s)),
            _ => n?.DeepClone(),
        };
        return JsonSerializer.SerializeToElement(Walk(JsonNode.Parse(steps.GetRawText())));
    }
}
