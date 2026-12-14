using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Qa.Engines;

// The locator forms of oml browser beside the old ones (a widget Name, "text:<label>", "css:<selector>", "Name#N"),
// which QaScript's locate still answers exactly as before. A new locator is a chain of steps, each narrowing the
// matches of the one before; it is written as a string or as a JSON object, and both compile to the same list of steps
// the page resolves (src/Qa/E2e/locate.js, over e2e's reader):
//
//   role:button[name="Save"]          role:checkbox[name=/agree/i][checked]      role:heading[level=2]
//   label:Email   placeholder:Search  testid:submit   shown:Welcome   display:ana@x.com   xpath://li[2]   css:.card
// frame:#pay >> role:button[name=Pay] css:.row >> has-text:Ana >> role:button >> nth:1 first last visible
//
// A text value: "quoted" is the whole text (whitespace folded), /re/flags is a regular expression, bare is a
// case-insensitive substring. testid is always the whole text. role takes [name=...], [checked] [disabled] [selected]
// [expanded] [pressed] (each also =true or =false) and [level=N]. Segments join with " >> ": the next one searches
// inside what the one before found. As a JSON object: {"role": "button", "name": "Save", "exact": true, "checked":
// true, "level": 2, "label": ..., "placeholder": ..., "testid": ..., "attr": "data-qa", "shown": ..., "display": ...,
// "css": ..., "xpath": ..., "frame": "#pay", "in": <a locator>, "hasText": ..., "hasNotText": ..., "visible": true,
// "nth": 0 | "first" | "last"}; a text is a string or {"regex": "...", "flags": "i"}.
static class QaLocator
{
    static readonly string[] Words =
        ["role", "label", "placeholder", "testid", "shown", "text", "display", "css", "xpath", "frame", "has-text",
            "has-not-text", "has", "has-not", "and", "or", "nth", "first", "last", "visible"];
    static readonly string[] Starts =
        ["role", "label", "placeholder", "testid", "shown", "display", "xpath", "frame", "has", "has-not", "and", "or"];
    static readonly string[] States = ["checked", "disabled", "selected", "expanded", "pressed"];
    static readonly Regex Delimiter = new(@"\s>>\s");

    public const string Grammar =
        "role:button[name=\"Save\"], role:checkbox[name=/agree/i][checked], label:Email, placeholder:Search, testid:submit, shown:Welcome, xpath://li[2], css:.card >> has-text:Ana >> role:button >> nth:1, css:.row >> has:(role:button) >> or:(css:.alt), frame:#pay >> role:button[name=Pay]";

    // True when the target is a locator of the new kind. A widget Name, "text:<label>", "css:<selector>" and "Name#N"
    // are not.
    public static bool IsNew(string target)
    {
        var t = target.TrimStart();
        if (t.StartsWith('{')) return true;
        var first = Regex.Match(t, @"^([a-z-]+)(\[[^\]]*\])*:");
        if (!first.Success) return false;
        var word = first.Groups[1].Value;
        if (Starts.Contains(word)) return true;
        // css: and text: alone are the old forms; a chain of known steps after them is the new one.
        if (word is "css" or "text") return Delimiter.IsMatch(t)
            && Delimiter.Split(t).Skip(1)
            .All(p => Regex.IsMatch(p.TrimStart(), @"^(" + string.Join("|", Words) + @")(\[[^\]]*\])*(:|$)"));
        return false;
    }

    // The steps for the page and the attribute that holds the test id. Throws QaUsage with the grammar when the text is
    // not one.
    public static (JsonArray Steps, string TestIdAttribute) Compile(string target, int? nth = null)
    {
        var steps = target.TrimStart().StartsWith('{') ? FromJson(JsonElement.Parse(target), target) : FromText(target);
        if (nth is { } n) steps.Add(new JsonObject { ["k"] = "nth", ["n"] = n, ["src"] = "nth:" + n });
        var attr = "data-testid";
        foreach (var s in steps.OfType<JsonObject>())
            if (s["k"]!.GetValue<string>() == "testid" && s["attr"] is { } a) attr = a.GetValue<string>();
        return (steps, attr);
    }

    static QaUsage Bad(string target, string why) => new($"locator {RunnerQuote(target)}: {why}. Forms: {Grammar}.");
    static string RunnerQuote(string s) => JsonSerializer.Serialize(s);

    static JsonArray FromText(string text)
    {
        var steps = new JsonArray();
        int pos = 0;
        while (true)
        {
            SkipSpace(text, ref pos);
            steps.Add(Segment(text, ref pos));
            SkipSpace(text, ref pos);
            if (pos >= text.Length) break;
            if (!(text[pos..].StartsWith(">>", StringComparison.Ordinal)))
                throw Bad(text, $"unexpected text at \"{text[pos..]}\"");
            pos += 2;
        }
        return steps;
    }

    static void SkipSpace(string s, ref int pos) { while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++; }

    static JsonObject Segment(string s, ref int pos)
    {
        var begin = pos;
        var m = Regex.Match(s[pos..], @"^[a-z-]+");
        if (!m.Success) throw Bad(s, $"a step starts with a word such as role: or label:, not at \"{s[pos..]}\"");
        var word = m.Value;
        if (!Words.Contains(word)) throw Bad(s, $"unknown step \"{word}\"");
        pos += word.Length;
        var options = new List<(string Key, JsonNode? Value, bool HasValue)>();
        Brackets(s, ref pos, options);
        var step = new JsonObject();
        if (word is "first" or "last" or "visible")
        {
            if (pos < s.Length && s[pos] == ':') throw Bad(s, $"{word} takes no value");
            step["k"] = word == "visible" ? "visible" : "nth";
            if (word != "visible") step["n"] = word;
        }
        else
        {
            if (pos >= s.Length || s[pos] != ':') throw Bad(s, $"{word} needs a value: {word}:<value>");
            pos++;
            switch (word)
            {
                case "role":
                {
                    var role = Regex.Match(s[pos..], @"^[A-Za-z][A-Za-z-]*");
                    if (!role.Success) throw Bad(s, "role: needs a role such as button, checkbox or heading");
                    pos += role.Length;
                    Brackets(s, ref pos, options);
                    step["k"] = "role";
                    step["role"] = role.Value.ToLowerInvariant();
                    break;
                }
                case "css" or "xpath" or "frame":
                    step["k"] = word;
                    step["v"] = Raw(s, ref pos);
                    if (step["v"]!.GetValue<string>().Length == 0) throw Bad(s, $"{word}: needs a value");
                    break;
                case "has" or "has-not" or "and" or "or":
                {
                    if (pos >= s.Length || s[pos] != '(')
                        throw Bad(s,
                            $"{word}: takes a locator in parentheses, such as {word}:(role:button[name=Save])");
                    var inner = Balanced(s, ref pos);
                    step["k"] = word == "has-not" ? "hasNot" : word;
                    step["steps"] = Nested(s, inner, word);
                    break;
                }
                case "nth":
                {
                    var n = Regex.Match(s[pos..], @"^(\d+|first|last)");
                    if (!n.Success) throw Bad(s, "nth: needs a number (from 0), first or last");
                    pos += n.Length;
                    step["k"] = "nth";
                    step["n"] = int.TryParse(n.Value, CultureInfo.InvariantCulture, out var i) ? JsonValue.Create(i)
                        : JsonValue.Create(n.Value);
                    break;
                }
                default:
                {
                    step["k"] = word switch
                    {
                        "shown" or "text" => "text",
                        "has-text" => "hasText",
                        "has-not-text" => "hasNotText",
                        _ => word
                    };
                    step["v"] = Pattern(s, ref pos, word == "testid", out var _);
                    break;
                }
            }
        }
        // Options: name and the states for role, attr for testid.
        foreach (var (key, value, has) in options)
        {
            var kind = step["k"]!.GetValue<string>();
            if (kind == "role" && key == "name") step["name"] = value;
            else if (kind == "role" && States.Contains(key)) step[key] = has ? value : JsonValue.Create(true);
            else if (kind == "role" && key == "level") step["level"] = value is JsonValue lv
                && lv.TryGetValue<string>(out var ls) && int.TryParse(ls, CultureInfo.InvariantCulture, out var level)
                ? level : throw Bad(s, "[level=N] takes a number");
            else if (kind == "testid" && key == "attr") step["attr"] = value is JsonValue av
                && av.TryGetValue<string>(out var attr) ? attr : throw Bad(s, "[attr=...] takes an attribute name");
            else throw Bad(s, kind == "role"
                ? $"unknown option [{key}] for role (name, {string.Join(", ", States)}, level)"
                : $"{kind} takes no option [{key}]" + (kind == "testid" ? " except [attr=...]" : ""));
        }
        foreach (var key in States)
            if (step[key] is JsonValue v && v.TryGetValue<string>(out var sv))
                step[key] = sv switch
                {
                    "true" => true,
                    "false" => false,
                    _ => throw Bad(s, $"[{key}] is true or false, not {sv}")
                };
        step["src"] = s[begin..pos].Trim();
        return step;
    }

    // The text inside the parentheses that start at pos (quotes and nested parentheses respected); pos moves past the
    // closing one.
    static string Balanced(string s, ref int pos)
    {
        int depth = 0, i = pos;
        char quote = '\0';
        for (; i < s.Length; i++)
        {
            var c = s[i];
            if (quote != '\0') { if (c == '\\') i++; else if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c == '(') depth++;
            else if (c == ')' && --depth == 0) break;
        }
        if (i >= s.Length) throw Bad(s, "a ( is not closed");
        var inner = s[(pos + 1)..i].Trim();
        pos = i + 1;
        return inner;
    }

    // The steps of a locator inside has, has-not, and or or. A frame cannot be entered from there: it would leave the
    // document.
    static JsonArray Nested(string whole, string inner, string word)
    {
        if (inner.Length == 0) throw Bad(whole, $"{word}: the parentheses are empty");
        var steps = Compile(inner).Steps;
        if (steps.OfType<JsonObject>().Any(x => x["k"]!.GetValue<string>() == "frame"))
            throw Bad(whole, $"{word}: a frame step cannot be inside the parentheses");
        return steps;
    }

    // [a=b][c] ... after a word or a role. The value is "quoted" (whole text), /regex/flags or bare up to the closing
    // bracket.
    static void Brackets(string s, ref int pos, List<(string, JsonNode?, bool)> options)
    {
        while (pos < s.Length && s[pos] == '[')
        {
            pos++;
            var key = Regex.Match(s[pos..], @"^[A-Za-z-]+");
            if (!key.Success) throw Bad(s, "an option is [name=...] or [checked]");
            pos += key.Length;
            if (pos < s.Length && s[pos] == '=')
            {
                pos++;
                JsonNode? value;
                if (pos < s.Length && (s[pos] == '"' || s[pos] == '/')) value = Pattern(s, ref pos, false, out _);
                else
                {
                    var end = s.IndexOf(']', pos);
                    if (end < 0) throw Bad(s, "a [ is not closed");
                    var bare = s[pos..end];
                    pos = end;
                    // A bare name is a substring; true/false and numbers stay text for the option that reads them.
                    value = key.Value == "name" ? new JsonObject { ["s"] = bare, ["exact"] = false }
                        : JsonValue.Create(bare);
                }
                options.Add((key.Value, value, true));
            }
            else options.Add((key.Value, null, false));
            if (pos >= s.Length || s[pos] != ']') throw Bad(s, "a [ is not closed");
            pos++;
        }
    }

    // A text pattern: "quoted" is whole text, /regex/flags a regular expression, bare a substring (or whole text when
    // exactBare).
    static JsonObject Pattern(string s, ref int pos, bool exactBare, out bool quoted)
    {
        quoted = false;
        SkipSpace(s, ref pos);
        if (pos < s.Length && s[pos] == '"')
        {
            var sb = new StringBuilder();
            int i = pos + 1;
            for (; i < s.Length && s[i] != '"'; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length) i++;
                sb.Append(s[i]);
            }
            if (i >= s.Length) throw Bad(s, "a quote is not closed");
            pos = i + 1;
            quoted = true;
            return new JsonObject { ["s"] = sb.ToString(), ["exact"] = true };
        }
        if (pos < s.Length && s[pos] == '/')
        {
            int i = pos + 1;
            for (; i < s.Length && s[i] != '/'; i++) if (s[i] == '\\') i++;
            if (i >= s.Length) throw Bad(s, "a regular expression is not closed with /");
            var source = s[(pos + 1)..i];
            var flags = Regex.Match(s[(i + 1)..], @"^[dgimsuvy]*").Value;
            pos = i + 1 + flags.Length;
            if (source.Length == 0) throw Bad(s, "an empty regular expression");
            return new JsonObject { ["rx"] = source, ["flags"] = flags };
        }
        var text = Raw(s, ref pos);
        if (text.Length == 0) throw Bad(s, "a value is empty");
        return new JsonObject { ["s"] = text, ["exact"] = exactBare };
    }

    // Raw text up to " >> " or the end, outside quotes and brackets: a css or xpath selector, or a bare text.
    static string Raw(string s, ref int pos)
    {
        int depth = 0, i = pos;
        char quote = '\0';
        for (; i < s.Length; i++)
        {
            var c = s[i];
            if (quote != '\0') { if (c == '\\') i++; else if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c is '[' or '(') depth++;
            else if (c is ']' or ')') depth--;
            else if (depth <= 0 && char.IsWhiteSpace(c) && s.AsSpan(i).StartsWith(" >> ")) break;
        }
        var raw = s[pos..i].Trim();
        pos = i;
        return raw;
    }

    static JsonArray FromJson(JsonElement o, string whole)
    {
        if (o.ValueKind != JsonValueKind.Object)
            throw Bad(whole, "a locator object is {\"role\": \"button\", \"name\": \"Save\"}");
        var steps = new JsonArray();
        var known = new HashSet<string> { "role", "name", "exact", "label", "placeholder", "testid", "attr", "shown",
            "text", "display", "css", "xpath", "frame", "in", "hasText", "hasNotText", "has-text", "has-not-text",
            "has", "hasNot", "has-not", "and", "or", "visible", "nth", "first", "last", "level", "checked", "disabled",
            "selected", "expanded", "pressed" };
        foreach (var p in o.EnumerateObject())
            if (!known.Contains(p.Name))
                throw Bad(whole, $"unknown key \"{p.Name}\" (keys: {string.Join(", ", known)})");
        var exact = o.TryGetProperty("exact", out var ex) && ex.ValueKind == JsonValueKind.True;
        if (o.TryGetProperty("in", out var scope))
            foreach (var s in scope.ValueKind == JsonValueKind.String ? Compile(scope.GetString()!).Steps
                : Compile(scope.GetRawText()).Steps) steps.Add(s!.DeepClone());
        if (o.TryGetProperty("frame", out var fr))
            steps.Add(new JsonObject { ["k"] = "frame", ["v"] = fr.GetString(), ["src"] = "frame:" + fr.GetString() });
        var kinds = QueryKinds.Where(k => o.TryGetProperty(k, out _)).ToList();
        if (kinds.Count != 1)
            throw Bad(whole, kinds.Count == 0
                ? "no query: give one of role, label, placeholder, testid, shown, display, css or xpath"
                : $"one query only ({string.Join(" and ", kinds)} given); chain them with \"in\"");
        var kind = kinds[0];
        var step = new JsonObject();
        switch (kind)
        {
            case "role":
                step["k"] = "role";
                step["role"] = o.GetProperty("role").GetString()?.ToLowerInvariant();
                if (o.TryGetProperty("name", out var name)) step["name"] = JsonPattern(name, exact, whole);
                foreach (var st in States)
                    if (o.TryGetProperty(st, out var sv))
                        step[st] = sv.ValueKind is JsonValueKind.True or JsonValueKind.False ? sv.GetBoolean()
                        : throw Bad(whole, $"\"{st}\" is true or false");
                if (o.TryGetProperty("level", out var lv)) step["level"] = lv.TryGetInt32(out var l) ? l
                    : throw Bad(whole, "\"level\" is a number");
                break;
            case "css" or "xpath":
                step["k"] = kind;
                step["v"] = o.GetProperty(kind).GetString();
                break;
            default:
                step["k"] = kind == "shown" ? "text" : kind;
                step["v"] = JsonPattern(o.GetProperty(kind), exact || kind == "testid", whole);
                if (kind == "testid" && o.TryGetProperty("attr", out var attr)) step["attr"] = attr.GetString();
                break;
        }
        step["src"] = Render(o, kind);
        steps.Add(step);
        foreach (var key in new[] { "hasText", "has-text", "hasNotText", "has-not-text" })
            if (o.TryGetProperty(key, out var h))
                steps.Add(new JsonObject
                {
                    ["k"] = key.Contains("Not") || key.Contains("not") ? "hasNotText"
                    : "hasText",
                    ["v"] = JsonPattern(h, exact, whole),
                    ["src"] = key + ":" + h.GetRawText()
                });
        foreach (var (key, kind2) in new[] { ("has", "has"), ("hasNot", "hasNot"), ("has-not", "hasNot"),
            ("and", "and"), ("or", "or") })
            if (o.TryGetProperty(key, out var sub))
            {
                var text = sub.ValueKind == JsonValueKind.String ? sub.GetString()! : sub.GetRawText();
                steps.Add(new JsonObject
                {
                    ["k"] = kind2,
                    ["steps"] = Nested(whole, text, key),
                    ["src"] = key + ":("
                    + text + ")"
                });
            }
        if (o.TryGetProperty("visible", out var vis) && vis.ValueKind == JsonValueKind.True)
            steps.Add(new JsonObject { ["k"] = "visible", ["src"] = "visible" });
        if (o.TryGetProperty("nth", out var nth))
            steps.Add(new JsonObject
            {
                ["k"] = "nth",
                ["n"] = nth.ValueKind == JsonValueKind.Number ? nth.GetInt32()
                : nth.GetString() is "first" or "last" ? nth.GetString()
                : throw Bad(whole, "\"nth\" is a number, \"first\" or \"last\""),
                ["src"] = "nth:" + nth
            });
        else if (o.TryGetProperty("first", out var f) && f.ValueKind == JsonValueKind.True)
            steps.Add(new JsonObject { ["k"] = "nth", ["n"] = "first", ["src"] = "first" });
        else if (o.TryGetProperty("last", out var la) && la.ValueKind == JsonValueKind.True)
            steps.Add(new JsonObject { ["k"] = "nth", ["n"] = "last", ["src"] = "last" });
        return steps;
    }

    static readonly string[] QueryKinds =
        ["role", "label", "placeholder", "testid", "shown", "text", "display", "css", "xpath"];

    static JsonObject JsonPattern(JsonElement v, bool exact, string whole) => v.ValueKind switch
    {
        JsonValueKind.String => new JsonObject { ["s"] = v.GetString(), ["exact"] = exact },
        JsonValueKind.Object when v.TryGetProperty("regex", out var rx) =>
            new JsonObject
            {
                ["rx"] = rx.GetString(),
                ["flags"] = v.TryGetProperty("flags", out var fl) ? fl.GetString()
                : ""
            },
        _ => throw Bad(whole, "a text is a string or {\"regex\": \"...\", \"flags\": \"i\"}"),
    };

    static string Render(JsonElement o, string kind) => kind + "=" + o.GetProperty(kind).GetRawText()
        + (kind == "role" && o.TryGetProperty("name", out var n) ? " name=" + n.GetRawText() : "");
}
