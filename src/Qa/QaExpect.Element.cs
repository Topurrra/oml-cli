using System.Text.Json;
using System.Text.RegularExpressions;

namespace OmlCli.Qa;

// One check of an expect object after "not" and "soft" are unfolded: the key, its value, whether it is inverted,
// whether a failure is kept for the end of the run instead of failing the step.
readonly record struct QaCheck(string Key, JsonElement Value, bool Negated, bool Soft);

// The expect checks that read one element (after e2e's locator matchers: toBeEnabled, toBeChecked, toHaveAttribute,
// ...), and "not" and "soft". Each polls like every expect until the step's timeout, and says what it expected and what
// it saw:
//
//   {"enabled": <target>}  {"disabled": <t>}  {"editable": <t>}  {"selected": <t>}  {"expanded": <t>}  {"focused": <t>}
// {"attached": <t>} {"detached": <t>} {"empty": <t>} <t> is a target, a locator object, or a list of them {"checked":
// <t>} or {"checked": {"target": <t>, "is": true | false | "mixed"}} {"inViewport": <t>} or {"inViewport": {"target":
// <t>, "ratio": 0.5}} (any part of its box in the window; inView is the old, whole box) {"attribute": {"target": <t>,
// "name": "aria-live", "value": "polite" | "matches": "^pol"}} (no value: the attribute is there) {"accessibleName":
// {"target": <t>, "equals" | "contains" | "matches": ...}} {"accessibleDescription": {...}} {"role": {"target": <t>,
// "is": "button"}} {"not": {<any of the above, url, screen, count, or text with a target>}} every check inside must NOT
// hold {"soft": {<any checks>}} a failure is kept, the run goes on, and the report ends with one failure listing them
// all
//
// A target that matches several elements fails at once (strict, as e2e's matchers); one that matches none is waited
// for, except by attached, detached and inViewport, for which "no element" is an answer. A check that cannot judge the
// element (editable on a heading) keeps waiting, negated or not. A secure (password) field's value, attributes and
// emptiness are refused, not read.
static partial class QaExpect
{
    static readonly string[] ElementKeys =
        ["enabled", "disabled", "editable", "checked", "selected", "expanded", "focused", "attached", "detached",
            "inViewport", "empty", "attribute", "accessibleName", "accessibleDescription", "role"];
    static readonly string[] Invertible = ["url", "screen", "count", "text"];

    // The checks of an expect object, "not" and "soft" unfolded (they nest).
    public static List<QaCheck> Flatten(JsonElement expect, bool negated = false, bool soft = false)
    {
        var list = new List<QaCheck>();
        foreach (var p in expect.EnumerateObject())
        {
            if (!Keys.Contains(p.Name))
                throw new QaUsage($"expect: unknown key {p.Name}. Known: {string.Join(", ", Keys)}.");
            if (p.Name is "not" or "soft")
            {
                if (p.Value.ValueKind != JsonValueKind.Object)
                    throw new QaUsage(
                        $"expect: \"{p.Name}\" holds an object of checks, such as {{\"{p.Name}\": {{\"enabled\": \"role:button[name=Save]\"}}}}.");
                list.AddRange(Flatten(p.Value, negated ^ (p.Name == "not"), soft || p.Name == "soft"));
                continue;
            }
            if (negated && !ElementKeys.Contains(p.Name) && !Invertible.Contains(p.Name))
                throw new QaUsage(
                    $"expect: \"not\" takes {string.Join(", ", ElementKeys.Concat(Invertible))}; {p.Name} is none of them. (noText is the text that must be absent; hidden is visible's opposite.)");
            if (negated && p.Name == "text" && p.Value.ValueKind != JsonValueKind.Object)
                throw new QaUsage(
                    "expect: under \"not\", text needs a target ({\"target\": ..., \"equals\": ...}); for a text that must be absent use noText.");
            list.Add(new QaCheck(p.Name, p.Value, negated, soft));
        }
        return list;
    }

    public static Task<string?> Evaluate(IQaEngine b, QaCheck c, int seq) => c.Negated ? Inverse(b, c.Key, c.Value, seq)
        : Check(b, c.Key, c.Value, seq);

    static async Task<string?> Inverse(IQaEngine b, string key, JsonElement v, int seq)
    {
        if (ElementKeys.Contains(key)) return await Element(b, key, v, negated: true);
        if (key == "text") return await ElementTextNot(b, v);
        return await Check(b, key, v, seq) is null ? $"expected not {key} {v.GetRawText()}, but it holds" : null;
    }

    // not: {text: {target, equals...}}: the element must be there (a missing one is waited for, as e2e does) and its
    // text must not match.
    static async Task<string?> ElementTextNot(IQaEngine b, JsonElement v)
    {
        var target =
            TargetText(v.TryGetProperty("target", out var t) ? t
                : throw new QaUsage(
                    "expect text: an object needs a \"target\", such as {\"target\": \"role:heading\", \"equals\": \"Welcome\"}."));
        var at = await b.Helper("locate", target, null, false);
        if (Broken(at, target) is { } broken) throw new QaFailure(broken);
        if (at.TryGetProperty("how", out var how) && how.GetString() == "e2e"
            && (at.TryGetProperty("error", out _) || at.GetProperty("found").GetInt32() != 1
                || at.TryGetProperty("ambiguous", out _))) return QaE2e.Explain(target, at);
        if (at.GetProperty("found").GetInt32() == 0) return $"no element {target}";
        if (at.TryGetProperty("ambiguous", out _)) return $"{target} matches several elements";
        await RefuseSecret(b, target, "text");
        var norm = Regex.Replace((await b.Helper("textOfLast")).GetString() ?? "", @"\s+", " ").Trim();
        return TextProblem(target, norm, v) is null
            ? $"{target} shows {QaRunner.Quote(norm)}, which is what it should not show ({v.GetRawText()})" : null;
    }

    // What one read of an element said: whether the check holds (null: it cannot be judged yet), what it wanted, what
    // it saw.
    sealed record Reading(bool? Holds, string Expected, string Observed);

    static async Task<string?> Element(IQaEngine b, string key, JsonElement v, bool negated)
    {
        if (b is not CdpEngine cdp)
            throw new QaUsage(
                $"expect {key}: needs the DevTools engine (it reads the element's states); this run uses UI Automation. Run with --engine cdp.");
        foreach (var (target, options) in Targets(key, v))
        {
            var r = await Read(cdp, key, target, options);
            if (r.Holds is null) return $"{target}: {r.Observed}";
            if (r.Holds == !negated) continue;
            return $"{target}: expected {(negated ? "not " : "")}{r.Expected}, observed {r.Observed}";
        }
        return null;
    }

    static readonly Dictionary<string, string[]> Options = new()
    {
        ["checked"] = ["is"],
        ["inViewport"] = ["ratio"],
        ["attribute"] = ["name", "value", "matches"],
        ["accessibleName"] = ["equals", "contains", "matches"],
        ["accessibleDescription"] = ["equals", "contains", "matches"],
        ["role"] = ["is"],
    };

    static readonly string[] Needs = ["attribute", "accessibleName", "accessibleDescription", "role"];

    // The targets a check names, each with the object that holds its options (default when the value was just a
    // target).
    static List<(string Target, JsonElement Options)> Targets(string key, JsonElement v)
    {
        var allowed = Options.GetValueOrDefault(key) ?? [];
        var example = key switch
        {
            "attribute" => "{\"target\": \"role:status\", \"name\": \"aria-live\", \"value\": \"polite\"}",
            "accessibleName" or "accessibleDescription" => "{\"target\": \"role:button\", \"contains\": \"Save\"}",
            "role" => "{\"target\": \"css:#menu\", \"is\": \"navigation\"}",
            _ => "\"role:button[name=Save]\"",
        };
        var list = new List<(string, JsonElement)>();
        void Add(JsonElement t)
        {
            if (t.ValueKind == JsonValueKind.String)
            {
                if (Needs.Contains(key)) throw new QaUsage($"expect {key}: give an object such as {example}.");
                list.Add((t.GetString()!, default));
            }
            else if (t.ValueKind == JsonValueKind.Object && t.TryGetProperty("target", out var inner))
            {
                var bad = t.EnumerateObject().Select(p => p.Name)
                    .FirstOrDefault(n => n != "target" && !allowed.Contains(n));
                if (bad is not null)
                    throw new QaUsage(
                        $"expect {key}: unknown option {bad}{(allowed.Length > 0 ? ". Options: " + string.Join(", ", allowed) : "; it takes a target only")}. For example {example}.");
                list.Add((TargetText(inner), t));
            }
            else if (t.ValueKind == JsonValueKind.Object && !Needs.Contains(key)) list.Add((t.GetRawText(), default));
            // a locator object
            else throw new QaUsage($"expect {key}: give a target such as {example}.");
        }
        if (v.ValueKind == JsonValueKind.Array && !Needs.Contains(key) && key is not ("checked" or "inViewport"))
        {
            foreach (var t in v.EnumerateArray()) Add(t);
        }
        else Add(v);
        if (list.Count == 0) throw new QaUsage($"expect {key}: give a target such as {example}.");
        return list;
    }

    static async Task<Reading> Read(CdpEngine b, string key, string target, JsonElement o)
    {
        var (at, f) = await LocateFacts(b, key, target, o);
        var found = at.GetProperty("found").GetInt32();
        if (found == 0 || at.TryGetProperty("error", out _)) return NotFound(key, at);
        if (key == "attached") return new(true, "attached", "attached");
        if (key == "detached") return new(false, "detached", "attached");
        if (f.ValueKind != JsonValueKind.Object) return new(null, "", "the element went away while it was read");
        return FromFacts(key, target, o, f);
    }

    static async Task<(JsonElement At, JsonElement Facts)> LocateFacts(CdpEngine b, string key, string target,
        JsonElement o)
    {
        JsonElement at, f = default;
        await b.Helper("still", true);   // reading an element must not scroll the page (inViewport)
        try
        {
            at = await b.Helper("locate", target, null, false);
            if (Broken(at, target) is { } broken) throw new QaFailure(broken);
            if (at.TryGetProperty("how", out var how) && how.GetString() == "e2e"
                && at.TryGetProperty("ambiguous", out _)) throw new QaFailure(QaE2e.Explain(target, at));
            if (at.TryGetProperty("ambiguous", out _))
                throw new QaFailure(
                    $"{target}: {at.GetProperty("found")} elements match, and a check needs exactly one. Narrow the target (a name, #N, nth:N, first, last).");
            if (at.GetProperty("found").GetInt32() > 0 && !at.TryGetProperty("error", out _))
                f = await b.Facts(key == "attribute" ? o.GetProperty("name").GetString() : null);
        }
        finally
        {
            try { await b.Helper("still", false); }
            catch (Exception x)
            when (x is not QaUsage)
            { /* cleanup after a possibly dead browser: the check's own result is reported */ }
        }
        return (at, f);
    }

    static Reading NotFound(string key, JsonElement at)
    {
        var counts = at.TryGetProperty("counts", out var c) && c.GetString() is { Length: > 0 } s
            ? $" (matches by step: {s})" : "";
        switch (key)
        {
            case "attached": return new(false, "attached", "no element");
            case "detached": return new(true, "detached", "no element");
            case "inViewport": return new(false, "inside the viewport", "no element");
        }
        return new(null, "", (at.TryGetProperty("error", out var er) ? er.GetString() : "no element matches") + counts);
    }

    static Reading FromFacts(string key, string target, JsonElement o, JsonElement f)
    {
        bool Flag(string name) => f.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.True;
        string? Str(string name) => f.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.String
            ? x.GetString() : null;
        if (Flag("secure") && key is "attribute" or "empty")
            throw new QaFailure(
                $"{target}: reading the {(key == "attribute" ? "attributes" : "emptiness")} of a secure (password) field is refused; oml never reads one. Its accessible name can be checked.");
        string States()
        {
            var on = new List<string>();
            if (Flag("disabled")) on.Add("disabled");
            if (Str("checked") is { } ch && ch != "false") on.Add(ch == "mixed" ? "mixed" : "checked");
            foreach (var s in new[] { "selected", "expanded", "focused" }) if (Flag(s)) on.Add(s);
            return on.Count == 0 ? "default states" : "states: " + string.Join(", ", on);
        }
        switch (key)
        {
            case "enabled": return new(!Flag("disabled"), "enabled", States());
            case "disabled": return new(Flag("disabled"), "disabled", States());
            case "selected": return new(Flag("selected"), "selected", States());
            case "expanded": return new(Flag("expanded"), "expanded", States());
            case "focused": return new(Flag("focused"), "focused", States());
            case "checked":
            {
                var want = o.ValueKind == JsonValueKind.Object && o.TryGetProperty("is", out var i) ? i
                    : JsonSerializer.SerializeToElement(true);
                var wanted = want.ValueKind == JsonValueKind.String && want.GetString() == "mixed" ? "mixed"
                    : want.ValueKind switch
                    {
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        _ => throw new QaUsage("expect checked: \"is\" is true, false or \"mixed\"."),
                    };
                var now = Str("checked");
                return new(now == wanted, wanted switch { "true" => "checked", "false" => "unchecked", _ => "mixed" },
                    now switch
                    {
                        "true" => "checked",
                        "false" => "unchecked",
                        "mixed" => "mixed",
                        _ => "not a checkbox, radio button or switch"
                    });
            }
            case "editable":
            {
                if (!f.TryGetProperty("readonly", out var ro)
                    || ro.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return new(null, "",
                    $"{Str("role") ?? "this element"} has no read-only state (it is not a form control)");
                var state = Flag("disabled") ? "disabled" : ro.GetBoolean() ? "read-only" : "editable";
                return new(state == "editable", "editable", state);
            }
            case "empty":
            {
                if (!f.TryGetProperty("empty", out var em)
                    || em.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return new(null, "",
                    "no empty state (it is not a form control)");
                return new(em.GetBoolean(), "empty", em.GetBoolean() ? "empty" : "not empty");
            }
            case "inViewport":
            {
                var share = f.GetProperty("viewport").GetProperty("share").GetDouble();
                var any = f.GetProperty("viewport").GetProperty("any").GetBoolean();
                double? ratio = o.ValueKind == JsonValueKind.Object && o.TryGetProperty("ratio", out var r)
                    ? (r.ValueKind == JsonValueKind.Number && r.GetDouble() is >= 0 and <= 1 ? r.GetDouble()
                        : throw new QaUsage("expect inViewport: \"ratio\" is a number from 0 to 1.")) : null;
                var holds = any && (ratio is null or 0 || share > ratio.Value - 1e-9);
                return new(holds, ratio is null or 0 ? "inside the viewport"
                    : $"at least {ratio} of its box inside the viewport", !any ? "outside the viewport"
                    : $"{Math.Round(share, 3)} of its box inside the viewport");
            }
            case "role":
            {
                var want = o.TryGetProperty("is", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString()!
                    : throw new QaUsage("expect role: give {\"target\": ..., \"is\": \"button\"}.");
                var now = Str("role");
                return new(string.Equals(now, want, StringComparison.OrdinalIgnoreCase), $"role {QaRunner.Quote(want)}",
                    now is null ? "no role" : $"role {QaRunner.Quote(now)}");
            }
            case "attribute":
            {
                var name = o.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()!
                    : throw new QaUsage(
                        "expect attribute: give {\"target\": ..., \"name\": \"aria-live\", \"value\": \"polite\"} (value or matches optional).");
                var now = f.TryGetProperty("attribute", out var a) && a.ValueKind == JsonValueKind.String
                    ? a.GetString() : null;
                if (now is null) return new(false, Described(name, o), $"attribute {QaRunner.Quote(name)} absent");
                var problem = o.TryGetProperty("value", out var val) || o.TryGetProperty("matches", out _)
                    ? Condition(key, Fold(now), o.TryGetProperty("value", out val)
                        ? JsonSerializer.SerializeToElement(new { equals = val.ToString() }) : o) : null;
                return new(problem is null, Described(name, o),
                    $"attribute {QaRunner.Quote(name)} {QaRunner.Quote(now)}");
            }
            case "accessibleName":
            case "accessibleDescription":
            {
                var label = key == "accessibleName" ? "accessible name" : "accessible description";
                if (!(o.TryGetProperty("equals", out _) || o.TryGetProperty("contains", out _)
                    || o.TryGetProperty("matches", out _)))
                    throw new QaUsage(
                        $"expect {key}: give equals, contains or matches, such as {{\"target\": ..., \"contains\": \"Save\"}}.");
                var now = Fold(Str(key == "accessibleName" ? "name" : "description") ?? "");
                return new(Condition(key, now, o) is null, label + " " + Wanted(o), $"{label} {QaRunner.Quote(now)}");
            }
        }
        throw new QaUsage($"expect: unknown key {key}.");
    }

    static string Fold(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    static string Described(string name, JsonElement o) =>
        o.TryGetProperty("value", out var v) ? $"attribute {QaRunner.Quote(name)} {QaRunner.Quote(v.ToString())}"
            : o.TryGetProperty("matches", out var m) ? $"attribute {QaRunner.Quote(name)} matching {m.GetString()}"
            : $"attribute {QaRunner.Quote(name)}";

    static string Wanted(JsonElement o) =>
        string.Join(" and ",
            new[] { ("equals", ""), ("contains", "containing "),
                ("matches", "matching ") }.Where(p => o.TryGetProperty(p.Item1, out _)).Select(p => p.Item2
                + (p.Item1 == "matches" ? o.GetProperty("matches").GetString()
                    : QaRunner.Quote(o.GetProperty(p.Item1).ToString()))));

    // equals (whole text, whitespace folded), contains (any case) and matches (a regular expression): null when all
    // given hold.
    static string? Condition(string key, string actual, JsonElement o)
    {
        if (o.TryGetProperty("equals", out var eq) && actual != Fold(eq.ToString())) return "equals";
        if (o.TryGetProperty("contains", out var co)
            && !actual.Contains(Fold(co.ToString()), StringComparison.OrdinalIgnoreCase)) return "contains";
        if (o.TryGetProperty("matches", out var ma))
        {
            try { if (!Regex.IsMatch(actual, ma.GetString() ?? "")) return "matches"; }
            catch (ArgumentException) { throw new QaUsage($"expect {key}: {ma} is not a valid regular expression."); }
        }
        return null;
    }
}
