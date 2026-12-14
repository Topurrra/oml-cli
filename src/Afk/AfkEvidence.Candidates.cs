using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using OmlCli.Shared.Checks;

namespace OmlCli.Afk;

static partial class AfkEvidence
{
    static JsonArray Candidates(List<Item> items, HashSet<string> touchedModules, JsonArray traps)
    {
        var groups = items.GroupBy(i => (i.Module.ToLowerInvariant(), i.Source, i.Group)).ToList();
        var built = new List<(double Score, JsonObject Candidate, string Module, string Title)>();
        foreach (var g in groups)
        {
            var list = g.OrderByDescending(i => i.Weight).ToList();
            var first = list[0];
            var weights = list.Select(i => i.Weight).ToList();
            var score = weights[0] + Math.Min(weights.Skip(1).Sum() * 0.25, 20);
            var isTouched = first.Module.Length > 0 && touchedModules.Contains(first.Module);
            if (isTouched) score += 10;
            var elements = list.Select(i => i.Where).Where(w => w.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            var matching = traps.OfType<JsonObject>()
                .Where(t => first.Module.Length > 0
                    && string.Equals(S(t["module"]), first.Module, StringComparison.OrdinalIgnoreCase)
                && ((t["elements"] as JsonArray ?? []).Count == 0
                    || (t["elements"] as JsonArray)!.Any(e =>
                        elements.Any(w => w.EndsWith(S(e), StringComparison.OrdinalIgnoreCase)
                            || w.Contains("/" + S(e), StringComparison.OrdinalIgnoreCase))))).ToList();
            if (matching.Count > 0) score += 8;
            var title = first.Source switch
            {
                "check" => $"{first.Title} ({list.Count} {(list.Count == 1 ? "place" : "places")})",
                "validate" => $"{first.Title}",
                _ => first.Title + (list.Count > 1 ? $" ({list.Count})" : ""),
            };
            var candidate = new JsonObject
            {
                ["key"] = $"{first.Module.ToLowerInvariant()}|{first.Source}|{first.Group}",
                ["score"] = Math.Round(score, 1),
                ["module"] = first.Module,
                ["area"] = first.Module.Length > 0 ? first.Module : first.Where,
                ["kind"] = first.Kind,
                ["title"] = title,
                ["person"] = People.GetValueOrDefault(first.Kind, People["fix"]),
                ["sources"] =
                    new JsonArray(list.Select(i => i.Source).Distinct().Order(StringComparer.Ordinal)
                        .Select(s => (JsonNode?)s).ToArray()),
                ["touchedThisSession"] = isTouched,
                ["elements"] = new JsonArray(elements.Select(e => (JsonNode?)e).ToArray()),
                ["evidence"] = new JsonArray(list.Select(i => (JsonNode?)new JsonObject
                {
                    ["source"] = i.Source,
                    ["severity"] = i.Severity.Text,
                    ["where"] = i.Where,
                    ["detail"] = i.Detail,
                    ["fix"] = i.Fix,
                    ["ref"] = i.Ref,
                    ["aiMentor"] = i.AiMentor,
                }).ToArray()),
            };
            if (matching.Count > 0)
                candidate["traps"] = new JsonArray(matching.Select(t => (JsonNode?)t["id"]?.DeepClone()).ToArray());
            built.Add((score, candidate, first.Module, title));
        }
        var ranked = built.OrderByDescending(b => b.Score).ThenBy(b => b.Module, StringComparer.OrdinalIgnoreCase)
            .ThenBy(b => b.Title, StringComparer.Ordinal).ToList();
        var result = new JsonArray();
        for (var n = 0; n < ranked.Count; n++)
        {
            var c = ranked[n].Candidate;
            var withId = new JsonObject { ["id"] = "c" + (n + 1), ["rank"] = n + 1 };
            foreach (var (k, v) in c.ToList()) { c.Remove(k); withId[k] = v; }
            result.Add(withId);
        }
        return result;
    }

    static JsonArray Coverage(JsonArray candidates, out string? warning)
    {
        warning = null;
        var all = candidates.OfType<JsonObject>().ToList();
        var areas = all.GroupBy(c => S(c["area"])).OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
                (JsonNode?)new JsonObject
                {
                    ["area"] = g.Key,
                    ["candidates"] = g.Count(),
                    ["inTopTen"] = g.Count(c => c["rank"]!.GetValue<int>() <= 10)
                }).ToArray();
        var top = all.Where(c => c["rank"]!.GetValue<int>() <= 10).ToList();
        if (top.Count >= 5 && top.GroupBy(c => S(c["area"])).OrderByDescending(g => g.Count()).First() is { } big
            && big.Count() * 10 >= top.Count * 7)
            warning =
                $"{big.Count()} of the top {top.Count} candidates are in {big.Key}: the evidence is clustered. Read other areas before choosing (more screens in oml browser page and sweep, other modules).";
        return new JsonArray(areas);
    }

    internal static string CandidateText(JsonObject candidate)
    {
        var evidence = (candidate["evidence"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var sources = string.Join(", ", (candidate["sources"] as JsonArray ?? []).Select(s => S(s)));
        // Every detail, never "(+N more)": the idea's evidence is what a reader of ideas.json and the report has.
        return $"{sources}: {S(candidate["title"])}"
            + string.Concat(evidence.Select(e => S(e["detail"]).Trim()).Where(d => d.Length > 0).Select(d => "; " + d));
    }

    static JsonArray Next(JsonObject doc, string date)
    {
        var next = new JsonArray();
        var n = (doc["candidates"] as JsonArray)!.Count;
        next.Add(
            $"The candidates are evidence, not ideas. Write at least fifteen ideas into .afk/{date}/notes.md (at least three that change what the app does), each with its person, evidence, size and risk; cut any whose person you cannot name.");
        next.Add(
            $"Keep each idea: oml afk idea <id> --title \"...\" --from <candidate id> --person \"...\" --kind fix|polish|a11y|perf|copy|layout|empty-state|feature --size small|medium --risk \"...\""
            + (n == 0 ? "   (no candidate: write the idea by hand with --title and --evidence)" : ""));
        next.Add(
            $"Build the best few from the source: oml apply <Module>.oml <idea>.json .afk/{date}/<Module>.<n>-<idea>.oml, then oml afk idea <id> --status built --module <Module>.oml --staged <that file> --sees \"what a user now sees\"");
        next.Add(
            "Then oml afk verify (review, check --diff and test scenarios for every built idea), oml afk idea combined --module ... --staged ... for the all-together copy, oml afk note for what you could not look at, and oml afk report.");
        if ((doc["sources"] as JsonArray)!.OfType<JsonObject>()
            .Any(s => S(s["name"]) == "browser" && S(s["status"]) == "missing"))
            next.Add(
                $"No browser evidence yet: save oml browser page and sweep results (read only) into .afk/{date}/browser/ and run oml afk plan again; ideas about slow calls, accessibility and layout come from there.");
        if ((doc["sources"] as JsonArray)!.OfType<JsonObject>()
            .Any(s => S(s["name"]) == "map" && S(s["status"]) == "missing"))
            next.Add("No map: oml map build <project> --in <folder> gives the map's notices and who uses what.");
        return next;
    }

    // The first notes of a run: what to write down as the work goes.
    internal static string NotesStart(JsonObject doc)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"# afk {S(doc["date"])}\n\nStarted {S(doc["startedAt"])}. Window: {S(doc["window"]!["basis"])} (from {S(doc["window"]!["since"])}).\n\n");
        sb.Append("## Evidence (oml afk plan)\n\n");
        foreach (var s in (doc["sources"] as JsonArray)!.OfType<JsonObject>())
            sb.Append(CultureInfo.InvariantCulture,
                $"- {S(s["name"])}: {S(s["status"])}{(S(s["note"]).Length > 0 ? " - " + S(s["note"]) : "")}\n");
        sb.Append("\n## Candidates\n\n");
        foreach (var c in (doc["candidates"] as JsonArray)!.OfType<JsonObject>())
            sb.Append(CultureInfo.InvariantCulture,
                $"- {S(c["id"])} (score {S(c["score"])}) {S(c["area"])}: {S(c["title"])}\n");
        sb.Append(
            "\n## Ideas (at least fifteen; person, evidence, size, risk)\n\n\n## Decisions made for the user\n\n");
        return sb.ToString();
    }

    // review, check --diff and test scenarios for one built idea. Reads the staged copy; writes the review file and the
    // scenarios folder next to it, inside the run folder.
    internal static JsonObject VerifyOne(string root, JsonObject idea)
    {
        var row = new JsonObject { ["at"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) };
        var errors = new JsonArray();
        var notes = new JsonArray();
        var source = AfkCommand.Abs(root, S(idea["module"]));
        var staged = AfkCommand.Abs(root, S(idea["staged"]));
        if (!File.Exists(source)) errors.Add($"The source module {S(idea["module"])} is gone.");
        if (!File.Exists(staged)) errors.Add($"The staged file {S(idea["staged"])} is gone.");
        if (errors.Count > 0) { row["errors"] = errors; row["ok"] = false; return row; }
        var stem = staged[..^Path.GetExtension(staged).Length];
        var reviewFile = stem + ".review.md";
        var scenarios = stem + ".scenarios";

        // The project's rules, as plan passes them to check: a finding is judged by the same rules both times.
        var rulesFile = Path.Combine(root, "oml-rules.json");
        string[] withRules = File.Exists(rulesFile) ? ["--rules", rulesFile] : [];
        var review = Oml(root, ["review", source, staged, "--md", reviewFile, .. withRules]);
        row["reviewCode"] = review.Code;
        if (review.Json is JsonObject rj)
        {
            if (rj["risks"] is JsonArray risks)
                row["risks"] = new JsonArray(risks.Select(r => (JsonNode?)S(r)).ToArray());
            if (rj["summary"] is not null) row["reviewSummary"] = rj["summary"]!.DeepClone();
        }
        if (File.Exists(reviewFile)) row["reviewFile"] = AfkCommand.Rel(root, reviewFile);
        else errors.Add("review wrote no file: " + review.Message);

        var diff = Oml(root, ["check", "--diff", source, staged, .. withRules]);
        if (diff.Json is JsonObject dj && dj["summary"] is JsonObject ds)
        {
            row["introduced"] = ds["introduced"]?.DeepClone();
            row["fixed"] = ds["fixed"]?.DeepClone();
            // The findings sit in each rule's entry (rules[].introducedFindings), by rule; flat, each keeps its rule,
            // title and detail.
            var intro = (CheckShape.Flat(dj)["rules"] as JsonArray ?? []).OfType<JsonObject>()
                .SelectMany(r => r["introducedFindings"] as JsonArray ?? []).Select(f => f?.DeepClone()).ToArray();
            if (intro.Length > 0) row["introducedFindings"] = new JsonArray(intro);
            // A module that could not be checked is not a module without new findings (exit 2, `skipped`).
            if (diff.Code == 2 || dj["skipped"] is JsonArray { Count: > 0 })
                errors.Add("check --diff could not check everything: "
                    + string.Join("; ",
                        (dj["skipped"] as JsonArray ?? []).Select(x => S(x is JsonObject so ? so["reason"] : x))));
        }
        else errors.Add("check --diff: " + diff.Message);

        var test = Oml(root, "test", "scenarios", source, staged, "--out", scenarios);
        row["scenariosCode"] = test.Code;
        if (Directory.Exists(scenarios) && Directory.EnumerateFileSystemEntries(scenarios).Any())
            row["scenariosFolder"] = AfkCommand.Rel(root, scenarios);
        else notes.Add("test scenarios wrote no files"
            + (test.Code == 0 ? " (nothing in the change needed one)" : ": " + test.Message));

        if (errors.Count > 0) row["errors"] = errors;
        if (notes.Count > 0) row["notes"] = notes;
        row["ok"] = errors.Count == 0 && review.Code == 0 && (row["introduced"]?.GetValue<int>() ?? 1) == 0;
        return row;
    }
}
