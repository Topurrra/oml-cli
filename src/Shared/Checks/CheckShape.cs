using System.Text.Json.Nodes;

namespace OmlCli.Shared.Checks;

// The two shapes of `oml check` output. By rule (the default): what every finding of a rule repeats (category, title,
// the rule's explanation, fix and AI Mentor name) is printed once per rule that has findings, under `rules`; each
// finding keeps its own facts. Flat (--flat): every finding carries everything. Both hold the same information; Flat()
// turns the first into the second, field by field (tests/check-check.ps1 asserts it on real output):
//   finding.category, title, fix  = rules[rule].category, title, fix
//   finding.aiMentorName          = finding.aiMentorName when present, else rules[rule].aiMentorName
//   finding.detail                = finding.detail when present, else finding.note + " " + rules[rule].detail when
//                                   there is a note, else rules[rule].detail
// `check --diff` has the same rule per entry of its `rules` list: the entry's title and detail, each finding's note.
// No model types: the launcher compiles this file too (the human view, afk, map and watch read check output with it).
static class CheckShape
{
    public const string CheckRead =
        "A finding's category, title, fix and aiMentorName are in rules[finding.rule] (a finding's own aiMentorName wins). Its detail: its own detail when it has one, else its note + \" \" + rules[rule].detail, else rules[rule].detail. --flat prints every field in every finding.";
    public const string DiffRead =
        "Each rules entry holds its rule's title and detail once. A finding's detail: its own detail when it has one, else its note + \" \" + the entry's detail, else the entry's detail. --flat prints title and detail in every finding.";

    static string Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    // What a finding keeps of its flat detail: its note (the detail is the note, a space and the rule's text), nothing
    // (the detail is the rule's text), or the detail whole (module graph rules, or any other text).
    static void Own(JsonObject flat, JsonObject own, CheckCatalog.Rule rule)
    {
        if (!rule.SeveralModules && rule.Detail.Length > 0 && flat["detail"] is JsonValue v
            && v.TryGetValue<string>(out var detail))
        {
            if (detail == rule.Detail) return;
            if (detail.EndsWith(" " + rule.Detail, StringComparison.Ordinal))
            {
                own["note"] = detail[..^(rule.Detail.Length + 1)];
                return;
            }
        }
        own["detail"] = flat["detail"]?.DeepClone();
    }

    static JsonNode? Detail(JsonObject f, JsonObject rule) =>
        f.ContainsKey("detail") ? f["detail"]?.DeepClone()
        : f["note"] is { } note ? JsonValue.Create(note.GetValue<string>() + " " + Text(rule, "detail"))
        : rule["detail"]?.DeepClone();

    // A check document (flat) in place: findings by rule, the `rules` legend and the `read` line.
    public static void ByRule(JsonObject document)
    {
        var legend = new JsonObject();
        var shaped = new JsonArray();
        foreach (var f in (document["findings"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var id = Text(f, "rule");
            var rule = CheckCatalog.All.Single(x => x.Id == id);
            if (!legend.ContainsKey(id))
            {
                var entry = new JsonObject { ["category"] = rule.Category, ["title"] = rule.Title };
                if (!rule.SeveralModules && rule.Detail.Length > 0) entry["detail"] = rule.Detail;
                entry["fix"] = rule.Fix;
                entry["aiMentorName"] = rule.AiMentorName;
                legend[id] = entry;
            }
            var own = new JsonObject();
            foreach (var (key, value) in f)
                if (key is not ("category" or "title" or "fix" or "detail" or "aiMentorName"))
                    own[key] = value?.DeepClone();
            Own(f, own, rule);
            if (f["aiMentorName"] is not JsonValue mentor || !mentor.TryGetValue<string>(out var name)
                || name != rule.AiMentorName) own["aiMentorName"] = f["aiMentorName"]?.DeepClone();
            shaped.Add(own);
        }
        document["findings"] = shaped;
        if (shaped.Count > 0) document["read"] = CheckRead;
        document["rules"] = legend;
    }

    // A `check --diff` document (flat) in place: each rules entry gets its rule's title and detail; its findings keep
    // severity, module, element and their note (or their whole detail).
    public static void DiffByRule(JsonObject document)
    {
        if (document["rules"] is not JsonArray rules) return;
        var any = false;
        for (var i = 0; i < rules.Count; i++)
        {
            var entry = rules[i]!.AsObject();
            var rule = CheckCatalog.All.Single(x => x.Id == Text(entry, "rule"));
            var shaped = new JsonObject { ["rule"] = rule.Id, ["title"] = rule.Title };
            if (!rule.SeveralModules && rule.Detail.Length > 0) shaped["detail"] = rule.Detail;
            foreach (var (key, value) in entry)
            {
                if (key == "rule") continue;
                if (key is not ("fixedFindings" or "introducedFindings"))
                {
                    shaped[key] = value?.DeepClone();
                    continue;
                }
                var list = new JsonArray();
                foreach (var f in (value as JsonArray ?? []).OfType<JsonObject>())
                {
                    var own = new JsonObject();
                    foreach (var (k, v) in f)
                        if (k is not ("rule" or "title" or "detail")) own[k] = v?.DeepClone();
                    Own(f, own, rule);
                    list.Add(own);
                    any = true;
                }
                shaped[key] = list;
            }
            rules[i] = shaped;
        }
        if (any) document["read"] = DiffRead;
    }

    // Either shape in, the flat shape out (a copy). A document that is flat already comes back as a copy.
    public static JsonObject Flat(JsonObject document)
    {
        var copy = document.DeepClone().AsObject();
        if (copy["rules"] is JsonObject legend && copy["findings"] is JsonArray findings)
        {
            var flat = new JsonArray();
            foreach (var f in findings.OfType<JsonObject>())
            {
                var rule = legend[Text(f, "rule")] as JsonObject ?? new JsonObject();
                var g = new JsonObject
                {
                    ["rule"] = f["rule"]?.DeepClone(),
                    ["severity"] = f["severity"]?.DeepClone(),
                    ["category"] = rule["category"]?.DeepClone(),
                    ["title"] = rule["title"]?.DeepClone(),
                    ["module"] = f["module"]?.DeepClone(),
                    ["element"] = f["element"]?.DeepClone(),
                    ["detail"] = Detail(f, rule),
                    ["fix"] = rule["fix"]?.DeepClone(),
                    ["aiMentorName"] =
                        (f.ContainsKey("aiMentorName") ? f["aiMentorName"] : rule["aiMentorName"])?.DeepClone()
                };
                foreach (var (key, value) in f)
                    if (!g.ContainsKey(key) && key != "note") g[key] = value?.DeepClone();
                flat.Add(g);
            }
            copy["findings"] = flat;
            copy.Remove("rules");
            copy.Remove("read");
        }
        else if (copy["rules"] is JsonArray entries && entries.OfType<JsonObject>().Any(e => e.ContainsKey("title")))
        {
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i] is not JsonObject entry) continue;
                var g = new JsonObject();
                foreach (var (key, value) in entry)
                {
                    if (key is "title" or "detail") continue;
                    if (key is not ("fixedFindings" or "introducedFindings") || value is not JsonArray list)
                    {
                        g[key] = value?.DeepClone();
                        continue;
                    }
                    var flat = new JsonArray();
                    foreach (var f in list.OfType<JsonObject>())
                    {
                        var h = new JsonObject
                        {
                            ["rule"] = entry["rule"]?.DeepClone(),
                            ["severity"] = f["severity"]?.DeepClone(),
                            ["module"] = f["module"]?.DeepClone(),
                            ["element"] = f["element"]?.DeepClone(),
                            ["title"] = entry["title"]?.DeepClone(),
                            ["detail"] = Detail(f, entry)
                        };
                        foreach (var (k, v) in f)
                            if (!h.ContainsKey(k) && k != "note") h[k] = v?.DeepClone();
                        flat.Add(h);
                    }
                    g[key] = flat;
                }
                entries[i] = g;
            }
            copy.Remove("read");
        }
        return copy;
    }

    // The findings of a check document in either shape, flat.
    public static List<JsonObject> Findings(JsonObject document) =>
        (Flat(document)["findings"] as JsonArray ?? []).OfType<JsonObject>().ToList();
}
