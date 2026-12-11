using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace OmlCli.Afk;

// `oml afk report` and `oml afk show`: one model of a run (the ideas the skill kept, what verify found, the evidence of
// the plan, whether anything gated ran in the window) and the single HTML file made from it, in the seven parts the
// person reads first, in this order. The install commands are text for the person to run after their yes; nothing here
// runs one.
static class AfkReport
{
    static string S(JsonNode? n) => n is null ? "" : n is JsonValue v && v.TryGetValue<string>(out var s) ? s
        : n.ToJsonString();
    static IEnumerable<JsonObject> Objects(JsonNode? n) => (n as JsonArray ?? []).OfType<JsonObject>();

    static readonly string[] UiKinds = ["polish", "a11y", "layout", "copy", "empty-state", "feature", "combined"];

    static JsonObject FileInfoOf(string root, JsonNode? rel)
    {
        if (rel is null) return new JsonObject { ["path"] = null, ["exists"] = false };
        var full = AfkCommand.Abs(root, S(rel));
        return new JsonObject
        {
            ["path"] = S(rel),
            ["full"] = full,
            ["exists"] = File.Exists(full)
            || Directory.Exists(full)
        };
    }

    // One introduced finding, whole: rule, severity, where, title and the detail when there is one.
    static string Finding(JsonObject f)
    {
        var where = string.Join(" / ", new[] { S(f["module"]), S(f["element"]) }.Where(x => x.Length > 0));
        var head = string.Join(" ",
            new[] { S(f["rule"]).Length > 0 ? "[" + S(f["rule"]) + "]" : "", S(f["severity"]), where.Length > 0 ? "("
                + where + ")" : "" }.Where(x => x.Length > 0));
        return head + (head.Length > 0 ? ": " : "") + S(f["title"])
            + (S(f["detail"]).Length > 0 ? " - " + S(f["detail"]) : "");
    }

    const long PreviewEmbedLimit = 1_500_000;

    static string Quote(string p) => "\"" + p + "\"";

    internal static JsonObject Model(string root, string folder)
    {
        var date = Path.GetFileName(folder);
        var evidence = AfkCommand.Load(Path.Combine(folder, "evidence.json"));
        var data = AfkCommand.IdeasOf(folder);
        var ideas = Objects(data["ideas"]).ToList();
        var startedAt =
            DateTime.TryParse(S(evidence?["startedAt"]), CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
            ? t : Directory.GetCreationTimeUtc(folder);

        var regular = ideas.Where(i => S(i["id"]) != "combined").Select(i => Enrich(root, i)).ToList();
        var combined = ideas.FirstOrDefault(i => S(i["id"]) == "combined") is { } c ? Enrich(root, c) : null;
        var built = regular.Where(i => S(i["status"]) is "built" or "shrunk").ToList();
        var dropped = regular.Where(i => S(i["status"]) == "dropped").ToList();
        var left = regular.Where(i => S(i["status"]) is "not-built" or "candidate").ToList();

        var gated = AfkEvidence.GatedSince(startedAt);
        var safety = SafetySection(gated);

        var notes = Objects(data["notes"]).ToList();
        var notLooked = NotLookedAt(evidence, notes);
        var verified = VerifiedSection(built, notes);

        var keep = built.Concat(combined is null ? [] : [combined]).ToList();
        var decisions = new JsonArray();
        foreach (var i in keep)
            decisions.Add(
                new JsonObject
                {
                    ["id"] = i["id"]!.DeepClone(),
                    ["title"] = i["title"]?.DeepClone(),
                    ["decision"] = i["decision"]?.DeepClone(),
                    ["reason"] = i["reason"]?.DeepClone(),
                    ["installCommand"] = i["installCommand"]?.DeepClone()
                });
        foreach (var n in notes.Where(n => S(n["section"]) == "decision"))
            decisions.Add(new JsonObject { ["decision"] = S(n["text"]) });

        var problems = new JsonArray();
        foreach (var i in keep) foreach (var m in i["incomplete"] as JsonArray ?? [])
            problems.Add($"{S(i["id"])}: {S(m)}");
        if (gated is { Count: > 0 }) problems.Add(safety["text"]!.GetValue<string>());
        if (built.Count > 1 && combined is null)
            problems.Add(
                "There is no combined staged file (oml afk idea combined --module ... --staged ...): the person cannot take all kept ideas at once.");

        var claimed = regular.Select(i => S(i["from"])).Where(f => f.Length > 0).ToHashSet(StringComparer.Ordinal);
        var summary = AfkCommand.Counts((JsonArray)data["ideas"]!);
        summary["candidatesLeftUnclaimed"] = Objects(evidence?["candidates"])
            .Count(cn => !claimed.Contains(S(cn["id"])));

        return new JsonObject
        {
            ["date"] = date,
            ["project"] = root,
            ["startedAt"] = startedAt.ToString("o", CultureInfo.InvariantCulture),
            ["summary"] = summary,
            ["where"] = new JsonObject
            {
                ["folder"] = AfkCommand.Rel(root, folder),
                ["notes"] = AfkCommand.Rel(root, Path.Combine(folder, "notes.md")),
                ["evidence"] = AfkCommand.Rel(root, Path.Combine(folder, "evidence.json")),
                ["ideas"] = AfkCommand.Rel(root, Path.Combine(folder, "ideas.json")),
                ["report"] = AfkCommand.Rel(root, Path.Combine(folder, "report.html")),
                ["stagedFiles"] =
                    new JsonArray(Directory.GetFiles(folder, "*.oml").Order(StringComparer.OrdinalIgnoreCase)
                        .Select(f => (JsonNode?)AfkCommand.Rel(root, f)).ToArray()),
            },
            ["built"] = new JsonArray(built.ToArray<JsonNode?>()),
            ["combined"] = combined,
            ["dropped"] = new JsonArray(dropped.ToArray<JsonNode?>()),
            ["verified"] = verified,
            ["notLookedAt"] = notLooked,
            ["decisions"] = decisions,
            ["notBuilt"] = new JsonArray(left.ToArray<JsonNode?>()),
            ["candidates"] = new JsonArray(Objects(evidence?["candidates"]).Select(cn => (JsonNode?)new JsonObject
            {
                ["id"] = cn["id"]?.DeepClone(),
                ["rank"] = cn["rank"]?.DeepClone(),
                ["score"] = cn["score"]?.DeepClone(),
                ["area"] = cn["area"]?.DeepClone(),
                ["kind"] = cn["kind"]?.DeepClone(),
                ["title"] = cn["title"]?.DeepClone(),
                ["idea"] = regular.FirstOrDefault(i => S(i["from"]) == S(cn["id"]))?["id"]?.DeepClone(),
            }).ToArray()),
            ["clusterWarning"] = evidence?["clusterWarning"]?.DeepClone(),
            ["safety"] = safety,
            ["problems"] = problems,
        };
    }

    static JsonObject Enrich(string root, JsonObject idea)
    {
        var e = (JsonObject)idea.DeepClone();
        var kind = S(idea["kind"]);
        foreach (var field in new[] { "staged", "review", "preview", "scenarios" })
            e[field] = FileInfoOf(root, idea[field]);
        if (idea["staged"] is not null && idea["module"] is not null)
            e["installCommand"] =
                $"oml install {Quote(AfkCommand.Abs(root, S(idea["staged"])))} {Quote(AfkCommand.Abs(root, S(idea["module"])))}";
        if (e["preview"] is JsonObject pv && pv["exists"]!.GetValue<bool>() && pv["full"] is { } pf
            && File.Exists(S(pf)) && new FileInfo(S(pf)).Length > PreviewEmbedLimit)
            pv["note"] =
                $"not embedded in report.html: {new FileInfo(S(pf)).Length:N0} bytes is over the {PreviewEmbedLimit:N0} byte limit for one-file reports; open {S(pf)}";
        e["visual"] = idea["visual"] is { } v ? v.DeepClone() : UiKinds.Contains(kind) ? "pending visual check" : null;
        var missing = new List<string>();
        if (idea["staged"] is not null)
        {
            if (!e["staged"]!["exists"]!.GetValue<bool>()) missing.Add("the staged file is missing on disk");
            if (idea["review"] is null && idea["verify"] is null) missing.Add("no review file: run oml afk verify");
            if (idea["verify"] is JsonObject vf)
            {
                if ((vf["introduced"]?.GetValue<int>() ?? 0) > 0)
                    missing.Add($"oml check --diff found {vf["introduced"]} new finding(s)");
                foreach (var f in Objects(vf["introducedFindings"])) missing.Add("new finding: " + Finding(f));
                foreach (var err in vf["errors"] as JsonArray ?? []) missing.Add(S(err));
            }
            if (idea["scenarios"] is null && idea["verify"] is null)
                missing.Add("no test scenarios: run oml afk verify");
            if (UiKinds.Contains(kind) && idea["preview"] is null && S(idea["id"]) != "combined")
                missing.Add("no preview screenshot (oml browser try --screenshot)");
            if (idea["sees"] is null && S(idea["id"]) != "combined") missing.Add("no 'what a user sees' (--sees)");
        }
        e["incomplete"] = new JsonArray(missing.Select(m => (JsonNode?)m).ToArray());
        return e;
    }

    // Safety: a gated command in the window of the run.
    static JsonObject SafetySection(JsonArray? gated) => new()
    {
        ["usageLog"] = gated is not null,
        ["gatedCommands"] = gated ?? new JsonArray(),
        ["clean"] = gated is not null && gated.Count == 0,
        ["text"] = gated is null
            ? "Not checked: there is no usage log (usage.log is off), so a gated command could not be looked for."
            : gated.Count == 0
                ? "Nothing was installed, published or pulled: the usage log has no gated command since the run began."
            : $"{gated.Count} gated command(s) ran since the run began (listed). The afk rules forbid them: look at each before you go on.",
    };

    static JsonArray NotLookedAt(JsonObject? evidence, List<JsonObject> notes)
    {
        var notLooked = new JsonArray();
        foreach (var s in Objects(evidence?["sources"]).Where(s => S(s["status"]) != "ok" || S(s["note"]).Length > 0))
            notLooked.Add($"{S(s["name"])}: {S(s["status"])}{(S(s["note"]).Length > 0 ? " - " + S(s["note"]) : "")}");
        foreach (var m in Objects(evidence?["modules"]).Where(m => m["platform"] is not null))
            notLooked.Add($"{S(m["name"])}: {S(m["note"])}");
        foreach (var n in notes.Where(n => S(n["section"]) == "not-looked")) notLooked.Add(S(n["text"]));
        if (evidence is null)
            notLooked.Add("evidence: oml afk plan was not run for this folder, so the report has the ideas only.");
        return notLooked;
    }

    static JsonObject VerifiedSection(List<JsonObject> built, List<JsonObject> notes) => new()
    {
        ["previewed"] =
            new JsonArray(built.Where(i => i["preview"]!["exists"]!.GetValue<bool>()).Select(i => (JsonNode?)S(i["id"]))
                .ToArray()),
        ["reviewed"] =
            new JsonArray(
                built.Where(i => i["verify"]?["reviewCode"]?.GetValue<int>() == 0
                    && i["review"]!["exists"]!.GetValue<bool>()).Select(i => (JsonNode?)S(i["id"])).ToArray()),
        ["checkedNoNewFindings"] =
            new JsonArray(built.Where(i => i["verify"]?["introduced"]?.GetValue<int>() == 0)
                .Select(i => (JsonNode?)S(i["id"])).ToArray()),
        ["scenarios"] =
            new JsonArray(built.Where(i => i["scenarios"]!["exists"]!.GetValue<bool>())
                .Select(i => (JsonNode?)S(i["id"])).ToArray()),
        ["pendingVisualCheck"] =
            new JsonArray(built.Where(i => S(i["visual"]).Contains("pending")).Select(i => (JsonNode?)S(i["id"]))
                .ToArray()),
        ["notVerified"] =
            new JsonArray(built.Where(i => i["verify"] is null).Select(i => (JsonNode?)S(i["id"])).ToArray()),
        ["notes"] = new JsonArray(notes.Where(n => S(n["section"]) == "verified").Select(n => (JsonNode?)S(n["text"]))
            .ToArray()),
    };

    static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

    const string Css = """
        :root{color-scheme:light dark;--bg:#fafafa;--card:#fff;--sunken:#f4f4f4;--line:#e3e3e3;--text:#171717;--muted:#5e5e5e;--accent:#b42420;--accent-soft:#fdf0ef;--ok:#166534;--ok-bg:#ecf8ef;--warn:#8a5300;--warn-bg:#fdf6e6;--fail:#b42318;--fail-bg:#fdeeec;--skip:#5e5e5e;--skip-bg:#f2f2f2}
        @media (prefers-color-scheme:dark){:root{--bg:#0a0a0a;--card:#171717;--sunken:#0f0f0f;--line:#262626;--text:#ededed;--muted:#a3a3a3;--accent:#ff7974;--accent-soft:#2a1514;--ok:#6ee7a0;--ok-bg:#12241a;--warn:#f5c060;--warn-bg:#2a2010;--fail:#ff8a80;--fail-bg:#2c1614;--skip:#a3a3a3;--skip-bg:#1f1f1f}}
        *{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--text);font:15px/1.6 -apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif}
        main{max-width:960px;margin:0 auto;padding:28px 16px 60px}h1{font-size:26px;letter-spacing:-.02em;margin:0 0 4px}h2{font-size:18px;letter-spacing:-.02em;margin:34px 0 10px}h3{font-size:15px;margin:0}
        p{margin:0 0 10px}.eyebrow{font:600 11px/1.5 ui-monospace,Consolas,monospace;letter-spacing:.1em;text-transform:uppercase;color:var(--accent);margin:0 0 6px}.muted{color:var(--muted)}.small{font-size:13px}
        code{font:.88em ui-monospace,"Cascadia Code",Consolas,monospace;background:var(--sunken);border:1px solid var(--line);border-radius:5px;padding:1px 5px;overflow-wrap:anywhere}
        pre{margin:6px 0 0;padding:10px 12px;background:var(--sunken);border:1px solid var(--line);border-radius:8px;white-space:pre-wrap;overflow-wrap:anywhere;font:13px/1.6 ui-monospace,Consolas,monospace}
        .tiles{display:flex;flex-wrap:wrap;gap:10px;margin:16px 0}.tile{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:10px 16px;min-width:110px}.tile b{display:block;font-size:24px;line-height:1.2}
        .card{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:14px 16px;margin:0 0 12px}.card .row{display:flex;gap:8px;flex-wrap:wrap;align-items:center;margin-bottom:6px}
        .badge{display:inline-flex;font-size:12px;font-weight:600;padding:2px 9px;border-radius:999px;background:var(--skip-bg);color:var(--skip)}.ok{background:var(--ok-bg);color:var(--ok)}.warn{background:var(--warn-bg);color:var(--warn)}.fail{background:var(--fail-bg);color:var(--fail)}.accent{background:var(--accent-soft);color:var(--accent)}
        dl{margin:8px 0 0;display:grid;grid-template-columns:max-content 1fr;gap:3px 14px}dt{color:var(--muted);font-size:13px}dd{margin:0;overflow-wrap:anywhere}
        img{max-width:100%;border:1px solid var(--line);border-radius:8px;margin-top:8px}ul{margin:4px 0 10px;padding-left:20px}a{color:var(--accent)}
        .banner{border-radius:12px;padding:10px 14px;margin:14px 0}.banner.ok{background:var(--ok-bg);color:var(--ok)}.banner.fail{background:var(--fail-bg);color:var(--fail)}.banner.warn{background:var(--warn-bg);color:var(--warn)}
        @media (max-width:560px){dl{grid-template-columns:1fr}}
        """;

    static string Badge(string text, string? cls = null) =>
        $"<span class=\"badge{(cls is null ? "" : " " + cls)}\">{E(text)}</span>";

    static string Row(string label, string? html) => string.IsNullOrEmpty(html) ? ""
        : $"<dt>{E(label)}</dt><dd>{html}</dd>";

    static string FileLink(JsonNode? file)
    {
        if (file is not JsonObject f || f["path"] is null) return "";
        var text = $"<code>{E(S(f["path"]))}</code>";
        return f["exists"]!.GetValue<bool>() && f["full"] is { } full
            ? $"<a href=\"{E(new Uri(S(full)).AbsoluteUri)}\">{text}</a>" : text + " " + Badge("missing", "fail");
    }

    static string Preview(JsonNode? file)
    {
        if (file is not JsonObject f || !f["exists"]!.GetValue<bool>() || f["full"] is null) return "";
        var path = S(f["full"]);
        if (!File.Exists(path)) return "";
        var size = new FileInfo(path).Length;
        if (size > PreviewEmbedLimit)
            return string.Create(CultureInfo.InvariantCulture,
                $"<p class=\"small muted\">Preview not embedded: the image is {size:N0} bytes and the report embeds images up to {PreviewEmbedLimit:N0} bytes to stay one file. Open it at <code>{E(S(f["path"]))}</code> (<a href=\"{E(new Uri(path).AbsoluteUri)}\">{E(path)}</a>).</p>");
        var type = string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase) ? "image/png"
            : "image/jpeg";
        return $"<img alt=\"Preview of the change\" src=\"data:{type};base64,{Convert.ToBase64String(File.ReadAllBytes(path))}\">";
    }

    static string Items(JsonNode? n) => n is JsonArray a && a.Count > 0 ? "<ul>"
        + string.Join("", a.Select(x => $"<li>{E(S(x))}</li>")) + "</ul>" : "";

    static string IdeaCard(JsonObject i, bool built)
    {
        var sb = new StringBuilder("<div class=\"card\"><div class=\"row\">");
        sb.Append(CultureInfo.InvariantCulture, $"<h3>{E(S(i["title"]))}</h3>");
        sb.Append(Badge(S(i["id"]))).Append(Badge(S(i["kind"]), "accent"));
        if (S(i["size"]).Length > 0) sb.Append(Badge(S(i["size"])));
        if (S(i["status"]) == "shrunk") sb.Append(Badge("shrunk", "warn"));
        if (built && S(i["visual"]).Length > 0) sb.Append(Badge(S(i["visual"]), "warn"));
        if (built && i["verify"]?["ok"] is { } ok)
            sb.Append(ok.GetValue<bool>() ? Badge("verified", "ok") : Badge("verify found problems", "fail"));
        sb.Append("</div><dl>");
        sb.Append(Row("A user sees", E(S(i["sees"]))));
        sb.Append(Row("Who gains", E(S(i["person"]))));
        sb.Append(Row("Evidence", E(S(i["evidence"]))));
        sb.Append(Row("Risk", E(S(i["risk"]))));
        sb.Append(Row(S(i["status"]) is "dropped" or "not-built" ? "Why not" : "Why this size", E(S(i["reason"]))));
        if (built)
        {
            sb.Append(Row("Module", E(S(i["module"]))));
            sb.Append(Row("Staged file", FileLink(i["staged"])));
            sb.Append(Row("Review", FileLink(i["review"])));
            sb.Append(Row("Test scenarios", FileLink(i["scenarios"])));
            sb.Append(Row("Review risks", Items(i["verify"]?["risks"])));
            sb.Append(Row("Not complete", Items(i["incomplete"])));
        }
        sb.Append("</dl>");
        if (built) sb.Append(Preview(i["preview"]));
        return sb.Append("</div>").ToString();
    }

    internal static string Html(JsonObject m, string root, string folder)
    {
        var summary = (JsonObject)m["summary"]!;
        var safety = (JsonObject)m["safety"]!;
        var sb = new StringBuilder();
        sb.Append(
            "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.Append(CultureInfo.InvariantCulture,
            $"<title>afk {E(S(m["date"]))}</title><style>{Css}</style></head><body><main>");
        sb.Append(CultureInfo.InvariantCulture,
            $"<p class=\"eyebrow\">oml afk</p><h1>End of session: {E(S(m["date"]))}</h1><p class=\"muted small\">{E(root)}</p>");
        sb.Append(CultureInfo.InvariantCulture,
            $"<div class=\"banner {(safety["clean"]!.GetValue<bool>() ? "ok" : safety["usageLog"]!.GetValue<bool>() ? "fail" : "warn")}\">{E(S(safety["text"]))}</div>");
        sb.Append("<div class=\"tiles\">");
        foreach (var (label, key) in new[] { ("Built", "built"), ("Shrunk", "shrunk"), ("Dropped", "dropped"),
            ("Not built", "notBuilt") })
            sb.Append(CultureInfo.InvariantCulture, $"<div class=\"tile\"><b>{summary[key]}</b>{label}</div>");
        sb.Append("</div>");
        var problems = m["problems"] as JsonArray ?? [];
        if (problems.Count > 0)
            sb.Append("<div class=\"banner warn\"><b>Before you rely on this</b><ul>"
                + string.Join("", problems.Select(p => $"<li>{E(S(p))}</li>")) + "</ul></div>");

        // 1. Where things are
        var where = (JsonObject)m["where"]!;
        sb.Append("<h2>1. Where things are</h2><dl>");
        sb.Append(Row("Run folder", $"<code>{E(S(where["folder"]))}</code>"));
        sb.Append(Row("Notes", $"<code>{E(S(where["notes"]))}</code>"));
        sb.Append(Row("Evidence", $"<code>{E(S(where["evidence"]))}</code>"));
        sb.Append(Row("Ideas", $"<code>{E(S(where["ideas"]))}</code>"));
        var staged = (where["stagedFiles"] as JsonArray ?? []).Select(f => $"<li><code>{E(S(f))}</code></li>").ToList();
        sb.Append(Row("Staged files", staged.Count > 0 ? "<ul>" + string.Join("", staged) + "</ul>" : "none"));
        if (m["combined"] is JsonObject combined)
            sb.Append(Row("All kept ideas together", FileLink(combined["staged"])));
        sb.Append("</dl>");

        // 2. Built
        var built = (m["built"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        sb.Append(CultureInfo.InvariantCulture, $"<h2>2. What was built ({built.Count})</h2>");
        foreach (var i in built) sb.Append(IdeaCard(i, true));
        if (built.Count == 0) sb.Append("<p class=\"muted\">No idea was built into a staged copy.</p>");

        // 3. Dropped
        var dropped = (m["dropped"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        sb.Append(CultureInfo.InvariantCulture, $"<h2>3. What was dropped ({dropped.Count})</h2>");
        foreach (var i in dropped) sb.Append(IdeaCard(i, false));
        if (dropped.Count == 0) sb.Append("<p class=\"muted\">Nothing was built and then dropped.</p>");

        // 4. Verified
        var v = (JsonObject)m["verified"]!;
        string Ids(string key) => (v[key] as JsonArray ?? []).Count == 0 ? "none"
            : string.Join(", ", (v[key] as JsonArray)!.Select(x => S(x)));
        sb.Append("<h2>4. What was verified</h2><dl>");
        sb.Append(Row("Previewed in the browser", E(Ids("previewed"))));
        sb.Append(Row("Reviewed (oml review)", E(Ids("reviewed"))));
        sb.Append(Row("No new finding (check --diff)", E(Ids("checkedNoNewFindings"))));
        sb.Append(Row("Test scenarios written", E(Ids("scenarios"))));
        sb.Append(Row("Pending visual check", E(Ids("pendingVisualCheck"))));
        sb.Append(Row("Not verified at all", E(Ids("notVerified"))));
        foreach (var n in v["notes"] as JsonArray ?? []) sb.Append(Row("Note", E(S(n))));
        sb.Append(
            "</dl><p class=\"muted small\">A staged copy cannot render: nothing is installed, so no change was seen running. The scenarios are what to test after you install.</p>");

        // 5. Not looked at
        var not = m["notLookedAt"] as JsonArray ?? [];
        sb.Append("<h2>5. What was not looked at</h2>");
        sb.Append(not.Count == 0 ? "<p class=\"muted\">Every evidence source was read.</p>" : "<ul>"
            + string.Join("", not.Select(x => $"<li>{E(S(x))}</li>")) + "</ul>");

        // 6. Decisions
        var decisions = (m["decisions"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        sb.Append(
            "<h2>6. Decisions for you</h2><p class=\"small muted\">Run an install only after your yes. oml afk never runs one.</p>");
        foreach (var d in decisions)
        {
            sb.Append("<div class=\"card\">");
            if (S(d["title"]).Length > 0) sb.Append(CultureInfo.InvariantCulture, $"<h3>{E(S(d["title"]))}</h3>");
            if (S(d["decision"]).Length > 0) sb.Append(CultureInfo.InvariantCulture, $"<p>{E(S(d["decision"]))}</p>");
            if (S(d["installCommand"]).Length > 0)
                sb.Append(CultureInfo.InvariantCulture, $"<pre>{E(S(d["installCommand"]))}</pre>");
            sb.Append("</div>");
        }
        if (decisions.Count == 0) sb.Append("<p class=\"muted\">Nothing to decide: nothing was built.</p>");

        // 7. Not built
        var left = (m["notBuilt"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        sb.Append(CultureInfo.InvariantCulture, $"<h2>7. Ideas not built ({left.Count})</h2>");
        foreach (var i in left) sb.Append(IdeaCard(i, false));
        if (left.Count == 0) sb.Append("<p class=\"muted\">No idea is waiting.</p>");
        if ((summary["candidatesLeftUnclaimed"]?.GetValue<int>() ?? 0) > 0)
            sb.Append(CultureInfo.InvariantCulture,
                $"<p class=\"muted small\">{summary["candidatesLeftUnclaimed"]} ranked evidence item(s) did not become an idea: <code>{E(S(where["evidence"]))}</code> lists them.</p>");
        return sb.Append("</main></body></html>\n").ToString();
    }
}
