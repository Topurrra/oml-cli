using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Core.Authoring;
using OmlCli.Core.Checks;
using OmlCli.Core.Commands;
using OmlCli.Shared.Checks;
using OmlCli.Shared.Terminal;
using OutSystems.Model;
using Item = OmlCli.Core.Reviews.ReviewModel.Item;
using Snapshot = OmlCli.Core.Reviews.ReviewModel.Snapshot;

namespace OmlCli.Core.Reviews;

// `oml review <before.oml> <after.oml>`: what changed between two versions of one module, in plain words, with the
// production-rule risks of the change and the `oml check` findings that are new. It only reads: the inputs are never
// changed, and every output is a new file.
static partial class Review
{
    // The parts the two copies could not read, each distinct part once, and the warning that counts them as listed (a
    // part that fails in both copies is one part: it was counted twice, "2 parts" over a list of 1).
    internal static (Unreadable.Item[]? Parts, string? Warning) UnreadableParts(
        IEnumerable<Unreadable.Item> before, IEnumerable<Unreadable.Item> after)
    {
        var parts = Unreadable.Cap(before.Concat(after).ToList());
        return (parts, parts is not { Length: > 0 } ? null : parts.Length == 1
            ? "1 part of the modules could not be read; it is not compared. It is listed in \"unreadable\"."
            : $"{parts.Length} parts of the modules could not be read; they are not compared. They are listed in \"unreadable\".");
    }

    public const string NotCovered = "Logic bugs are not covered; 0 findings does not mean the code is correct.";

    // Texts: changed lines of long text and code, for --md and --out only.
    internal sealed record Change(
        string Area, string Kind, string Name, string What, List<string> Details, List<Text>? Texts = null);

    // The areas a report groups changes by, in report order.
    internal static readonly (string id, string title)[] Areas =
    {
        ("data", "Data model"), ("logic", "Logic"), ("ui", "Screens and UI"), ("integrations", "Integrations"),
        ("security", "Roles and access"), ("settings", "Settings, timers and processes"), (
            "references", "References"), ("other", "Other"),
    };

    // Rule numbers of skill/rules.md with a short name for reports.
    internal static readonly Dictionary<int, string> RuleNames = new()
    {
        [ReviewRowExclusion.Rule] = ReviewRowExclusion.RuleName, // not a production rule: a static-analysis risk, listed first
        [1] = "production data",
        [2] = "entity data stays",
        [3] = "deletes need a yes",
        [4] = "breaks public consumers",
        [5] = "data-risk settings need a yes",
        [6] = "data-changing SQL needs a yes",
        [7] = "security stays",
    };

    sealed record Request(
        string Before,
        string After,
        string? Md,
        string? Html,
        string? Notes,
        string? Rules,
        bool MdOverwritten = false,
        string? Prepare = null,
        string? Import = null,
        bool Prove = false);

    public static int Run(List<string> args)
    {
        var request = Parse(args);
        // A blind logic review by a reviewer agent: the packet out, the reviewer's findings back in (ReviewPacket.cs).
        if (request.Prepare is { } folder) return ReviewPacket.Prepare(request.Before, request.After, folder);
        if (request.Import is { } import)
        {
            var findings = ReviewPacket.ReadFindings(import);
            ReviewPacket.Imported? imported = null;
            var review =
                Build(
                    request.Before,
                    request.After,
                    request.Rules,
                    (before, after, a, b) => imported = ReviewPacket.Validate(before, after, a, b, findings));
            TerminalOutput.PrintNode(ReviewPacket.Output(review, imported!, import));
            return 0;
        }
        var document = Build(request.Before, request.After, request.Rules, prove: request.Prove);
        try
        {
            if (request.Md is { } md) Check.Write(md, ReviewReport.Markdown(document), request.MdOverwritten);
            if (request.Html is { } html) Check.Write(html, ReviewReport.Html(document));
            if (request.Notes is { } notes) Check.Write(notes, ReviewReport.Notes(document));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new CliError(e.Message, 2); }
        var output = Compact(document);
        foreach (var (key, path) in new[] { ("md", request.Md), ("html", request.Html), ("notes", request.Notes) })
            if (path is not null) output[key] = path;
        if (request.MdOverwritten) output["overwritten"] = request.Md;
        if (Timings.Enabled) output["timings"] = Timings.Report();
        TerminalOutput.PrintNode(output);
        return 0;
    }

    // An earlier review report: an existing .md file whose first line is the report header ("# Review: <module>").
    static bool IsReviewFile(string path)
    {
        if (!File.Exists(path) || !Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            using var reader = new StreamReader(path);
            return reader.ReadLine()?.StartsWith("# Review: ", StringComparison.Ordinal) == true;
        }
        catch (IOException) { return false; }
    }

    static Request Parse(List<string> args)
    {
        var files = new List<string>();
        var options = new Dictionary<string, string>();
        var prove = false;
        for (var i = 1; i < args.Count; i++)
        {
            if (args[i] == "--prove") { prove = true; continue; }
            if (args[i] is "--md" or "--out" or "--notes" or "--rules" or "--prepare" or "--import"
                && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                if (!options.TryAdd(args[i], args[++i])) throw new CliError($"Duplicate option {args[i - 1]}.", 2);
            }
            else if (!args[i].StartsWith("--", StringComparison.Ordinal)) files.Add(args[i]);
            else
                throw new CliError(
                    "review accepts <before.oml> <after.oml>, --md <file.md>, --out <file.html>, --notes <file.md>, --rules <oml-rules.json>, --prove, --prepare <folder> and --import <findings.json>.",
                    2);
        }
        if (files.Count != 2) throw new CliError("review needs two module files: <before.oml> <after.oml>.", 2);
        foreach (var f in files)
        {
            if (!Model.IsModulePath(f)) throw new CliError($"Not an .oml module file: {f}", 2);
            if (!File.Exists(f)) throw new CliError($"File not found: {Path.GetFullPath(f)}", 2);
        }
        if (options.ContainsKey("--prepare") && options.Count > 1)
            throw new CliError(
                "--prepare writes only the review packet: use it without --md, --out, --notes, --rules and --import.",
                2);
        if (options.ContainsKey("--import") && options.Keys.Any(k => k is not ("--import" or "--rules")))
            throw new CliError(
                "--import takes only --rules: oml review <before.oml> <after.oml> --import <findings.json> [--rules <oml-rules.json>].",
                2);
        if (options.TryGetValue("--prepare", out var prepare))
            return new(
                Path.GetFullPath(files[0]),
                Path.GetFullPath(files[1]),
                null,
                null,
                null,
                null,
                Prepare: PacketFolder(prepare));
        if (options.TryGetValue("--import", out var import) && !File.Exists(import))
            throw new CliError($"Findings file not found: {Path.GetFullPath(import)}", 2);
        var overwritten = false;
        string? Output(string key)
        {
            if (!options.TryGetValue(key, out var value)) return null;
            var full = Path.GetFullPath(value);
            // --md may replace an earlier review file: an existing .md file only, never a staged .oml or another
            // output.
            if (key == "--md" && IsReviewFile(full)) { overwritten = true; return full; }
            try { CheckInput.NewOutput(full); } catch (CheckInputError e) { throw new CliError(e.Message, 2); }
            return full;
        }
        var outputs = new[] { Output("--md"), Output("--out"), Output("--notes") };
        if (outputs.OfType<string>().GroupBy(p => p, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            throw new CliError("--md, --out and --notes need different paths.", 2);
        var rules = options.TryGetValue("--rules", out var r) ? Path.GetFullPath(r) : null;
        if (rules is not null && !File.Exists(rules)) throw new CliError($"Rules file not found: {rules}", 2);
        return new(
            Path.GetFullPath(files[0]),
            Path.GetFullPath(files[1]),
            outputs[0],
            outputs[1],
            outputs[2],
            rules,
            overwritten,
            Import: import is null ? null : Path.GetFullPath(import),
            Prove: prove);
    }

    // The packet folder: new, empty, or an earlier packet (only its two files), so a second run replaces it.
    static string PacketFolder(string value)
    {
        var full = Path.GetFullPath(value);
        if (File.Exists(full))
            throw new CliError($"--prepare needs a folder, and {full} is a file. Use a new folder path.", 2);
        if (Directory.Exists(full))
        {
            var extra = Directory.EnumerateFileSystemEntries(full).Select(Path.GetFileName)
                .Where(n => n is not (ReviewPacket.InstructionsFile or ReviewPacket.ChangesFile))
                    .Order(StringComparer.Ordinal).FirstOrDefault();
            if (extra is not null)
                throw new CliError($"Packet folder {full} holds other files ({extra}). Use a new or empty folder.", 2);
        }
        else if (Path.GetDirectoryName(full) is not { } parent || !Directory.Exists(parent))
            throw new CliError($"Output folder does not exist: {Path.GetDirectoryName(full)}", 2);
        return full;
    }

    // The whole report. The self-test and the CLI both use it.
    // with: more work on the two open modules and their snapshots (--import), before the rules run.
    internal static JsonObject Build(
        string beforePath,
        string afterPath,
        string? rulesPath,
        Action<IESpace, IESpace, Snapshot, Snapshot>? with = null,
        bool prove = false)
    {
        var watch = Stopwatch.StartNew();
        CheckInput.Settings settings;
        try { settings = CheckInput.ReadSettings(rulesPath); }
        catch (CheckInputError e) { throw new CliError(e.Message, 2); }
        using var beforeOpen = Model.Borrow(beforePath, "loadBefore");
        using var afterOpen = Model.Borrow(afterPath, "loadAfter");
        var (before, after) = (beforeOpen.Module, afterOpen.Module);
        var a = Timings.Measure("readBefore", () => ReviewModel.Read(before));
        var b = Timings.Measure("readAfter", () => ReviewModel.Read(after));
        if (a.Key != b.Key)
            throw new CliError(
                $"The two files are different modules ({a.Module} and {b.Module}): review compares two versions of one module.",
                2);
        with?.Invoke(before, after, a, b);
        var kinds = new Dictionary<string, int>(); // Compare counts each changed property by name, for the summary.
        var changes = Timings.Measure("compare", () => Compare(a, b, kinds));
        var risks =
            Timings.Measure(
                "risks",
                () => ProductionRules.ForReview(before).Risks(after).Concat(ReviewRowExclusion.Risks(before, after))
            .OrderBy(r => r.Info).ThenBy(r => r.Rule).ThenBy(r => r.Element, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Text, StringComparer.Ordinal).ToList());
        var skipped = new List<string>();
        var (fresh, resolved) = NewFindings(before, after, settings, skipped);
        var warnings = new List<string>();
        var (unreadable, unreadableWarning) = UnreadableParts(a.Unreadable, b.Unreadable);
        if (unreadableWarning is not null) warnings.Add(unreadableWarning);
        var proofs = prove ? RunActionProofs(beforePath, afterPath, changes) : new JsonArray();
        var gate = ComputeGate(risks, fresh, proofs);
        var doc = new JsonObject
        {
            ["schema"] = 1,
            ["module"] = b.Module,
            ["before"] = beforePath,
            ["after"] = afterPath,
            ["generatedAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["omlVersion"] = typeof(Cli).Assembly.GetName().Version?.ToString(3),
            ["gate"] = gate,
            ["summary"] = Summary(changes, risks, kinds, fresh.Count, resolved),
            ["risks"] = new JsonArray(risks.Select(r => (JsonNode?)Risk(r)).ToArray()),
            ["changes"] = new JsonArray(changes.Select(c => (JsonNode?)new JsonObject
            {
                ["area"] = c.Area,
                ["kind"] = c.Kind,
                ["name"] = c.Name,
                ["change"] = c.What,
                ["details"] = new JsonArray(c.Details.Select(d => (JsonNode?)d).ToArray()),
                ["texts"] =
                    new JsonArray(
                        (c.Texts ?? []).Select(
                            t => (JsonNode?)new JsonObject
                            {
                                ["subject"] = t.Subject,
                                ["lines"] = new JsonArray(t.Lines.Select(l => (JsonNode?)l).ToArray())
                            }).ToArray()),
            }).ToArray()),
            ["newFindings"] = new JsonArray(fresh.Select(f => (JsonNode?)new JsonObject
            {
                ["rule"] = f["rule"]!.DeepClone(),
                ["severity"] = f["severity"]!.DeepClone(),
                ["category"] = f["category"]!.DeepClone(),
                ["title"] = f["title"]!.DeepClone(),
                ["element"] = f["element"]!.DeepClone(),
                ["detail"] = f["detail"]?.DeepClone(),
                ["fix"] = f["fix"]?.DeepClone(),
            }).ToArray()),
            ["skipped"] = new JsonArray(skipped.Select(s => (JsonNode?)s).ToArray()),
            ["unreadable"] =
                new JsonArray(
                    (unreadable ?? []).Select(
                        u => (JsonNode?)new JsonObject { ["part"] = u.part, ["reason"] = u.reason }).ToArray()),
            ["warnings"] = new JsonArray(warnings.Select(s => (JsonNode?)s).ToArray()),
            ["note"] = NotCovered,
            ["elapsedSeconds"] = Math.Round(watch.Elapsed.TotalSeconds, 3),
        };
        if (prove) doc["proofs"] = proofs;
        return doc;
    }

    static JsonArray RunActionProofs(string beforePath, string afterPath, List<Change> changes)
    {
        var arr = new JsonArray();
        var targets = changes
            .Where(c => c.Area == "logic" && c.Kind == "ServerAction" && c.What == "changed")
            .Select(c => c.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(25)
            .ToList();
        if (targets.Count == 0) return arr;

        var self = Environment.ProcessPath;
        if (string.IsNullOrEmpty(self) || !File.Exists(self))
        {
            arr.Add(new JsonObject
            {
                ["action"] = "(all)",
                ["status"] = "tool-error",
                ["message"] = "Could not locate current oml executable for --prove.",
            });
            return arr;
        }

        foreach (var action in targets)
        {
            try
            {
                var psi = new ProcessStartInfo(self)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                foreach (var arg in new[] { "prove", "diff", beforePath, afterPath, action, "--json" })
                    psi.ArgumentList.Add(arg);
                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    arr.Add(new JsonObject { ["action"] = action, ["status"] = "tool-error", ["message"] = "Failed to start oml prove." });
                    continue;
                }
                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();
                if (!proc.WaitForExit(60_000))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    arr.Add(new JsonObject { ["action"] = action, ["status"] = "inconclusive", ["message"] = "Timed out after 60s." });
                    continue;
                }
                var stdout = outTask.GetAwaiter().GetResult();
                var parsed = JsonNode.Parse(string.IsNullOrWhiteSpace(stdout) ? "{}" : stdout) as JsonObject;
                arr.Add(new JsonObject
                {
                    ["action"] = action,
                    ["status"] = parsed?["status"]?.GetValue<string>() ?? (proc.ExitCode == 0 ? "equivalent" : "inconclusive"),
                    ["message"] = parsed?["message"]?.GetValue<string>() ?? errTask.GetAwaiter().GetResult().Trim(),
                    ["auditSha256"] = parsed?["auditSha256"]?.DeepClone(),
                    ["witness"] = parsed?["witness"]?.DeepClone(),
                });
            }
            catch (Exception ex)
            {
                arr.Add(new JsonObject { ["action"] = action, ["status"] = "inconclusive", ["message"] = ex.Message });
            }
        }
        return arr;
    }

    internal static JsonObject ComputeGate(
        List<ProductionRules.Risk> risks, List<JsonObject> newFindings, JsonArray proofs)
    {
        var reasons = new List<string>();
        var status = "pass";
        void Escalate(string level, string reason)
        {
            reasons.Add(reason);
            if (level == "block" || status == "pass" && level == "warn") status = level;
        }
        var ruleRisks = risks.Count(r => !r.Info);
        if (ruleRisks > 0) Escalate("block", $"{ruleRisks} production-rule risk(s).");
        var highNew = newFindings.Count(f => Check.Text(f, "severity") == "high");
        if (highNew > 0) Escalate("block", $"{highNew} new high-severity finding(s).");
        var changedProofs = proofs.OfType<JsonObject>().Count(p => p["status"]?.GetValue<string>() == "changed");
        if (changedProofs > 0) Escalate("block", $"{changedProofs} server action(s) proved to change behavior.");

        var medNew = newFindings.Count(f => Check.Text(f, "severity") == "medium");
        if (medNew > 0) Escalate("warn", $"{medNew} new medium-severity finding(s).");
        var blockedProofs = proofs.OfType<JsonObject>()
            .Count(p => p["status"]?.GetValue<string>() is "unsupported" or "inconclusive");
        if (blockedProofs > 0) Escalate("warn", $"{blockedProofs} server action proof(s) blocked or inconclusive.");

        return new JsonObject
        {
            ["status"] = status,
            ["reasons"] = new JsonArray(reasons.Select(r => (JsonNode?)r).ToArray()),
        };
    }

    // The `oml check` findings of the after module that the before module does not have, and how many of the before
    // module's are gone.
    static (List<JsonObject> fresh, int resolved) NewFindings(
        IESpace before, IESpace after, CheckInput.Settings settings, List<string> skipped)
    {
        List<JsonObject> Findings(IESpace module, string label)
        {
            var result =
                CheckRules.Run(
                    module, rule => settings.Rules[rule].Enabled, (rule, key) => settings.Rules[rule].Options[key]);
            foreach (var (rule, reason) in result.Failures) skipped.Add(
                $"Rule {rule} failed on the {label} module: {reason}");
            return Check.Findings(result.Hits.Concat(CheckRules.Duplicates(result.Flows)), settings, out _);
        }
        var (old, now) = Timings.Measure("check", () => (Findings(before, "before"), Findings(after, "after")));
        // Matched by rule and element, as `oml check --baseline` does; the module name is the same module.
        string Key(JsonObject f) => CheckInput.Key(Check.Text(f, "rule"), "", Check.Text(f, "element"));
        var known = old.GroupBy(Key).ToDictionary(g => g.Key, g => g.Count());
        var fresh = new List<JsonObject>();
        foreach (var f in now)
            if (known.GetValueOrDefault(Key(f)) > 0) known[Key(f)]--;
            else fresh.Add(f);
        return (fresh, known.Values.Sum());
    }

    static JsonObject Summary(
        List<Change> changes,
        List<ProductionRules.Risk> risks,
        Dictionary<string, int> kinds,
        int newFindings,
        int resolvedFindings) => new()
        {
            ["added"] = changes.Count(c => c.What == "added"),
            ["removed"] = changes.Count(c => c.What == "removed"),
            ["recreated"] = changes.Count(c => c.What == "recreated"),
            ["renamed"] = changes.Count(c => c.What == "renamed"),
            ["changed"] = changes.Count(c => c.What == "changed"),
            ["risks"] = risks.Count(r => !r.Info),
            ["info"] = risks.Count(r => r.Info),
            ["newFindings"] = newFindings,
            ["resolvedFindings"] = resolvedFindings,
            ["changes"] = changes.Count,
            ["byArea"] =
            new JsonObject(
                Areas.Where(x => changes.Any(c => c.Area == x.id))
                    .Select(x => KeyValuePair.Create(x.id, (JsonNode?)changes.Count(c => c.Area == x.id)))),
            ["changeKinds"] =
            new JsonObject(
                kinds.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.Ordinal)
                    .Select(k => KeyValuePair.Create(k.Key, (JsonNode?)k.Value))),
        };

    // A risk in the report. `info` only when it is one: worth a look, not a broken rule.
    static JsonObject Risk(ProductionRules.Risk r)
    {
        var risk = new JsonObject
        {
            ["rule"] = r.Rule,
            ["ruleName"] = RuleNames.GetValueOrDefault(r.Rule),
            ["element"] = r.Element,
            ["text"] = r.Text
        };
        if (r.Info) risk["info"] = true;
        return risk;
    }

    // The stdout copy: counts first, then every risk, change (with all its details) and new finding. Only the text
    // diffs (for --md, --html and --notes) and the finding fields a change line does not use stay out of it.
    static JsonObject Compact(JsonObject full)
    {
        var output = new JsonObject
        {
            ["module"] = full["module"]!.DeepClone(),
            ["gate"] = full["gate"]?.DeepClone(),
            ["summary"] = full["summary"]!.DeepClone(),
            ["risks"] =
                new JsonArray(
                    full["risks"]!.AsArray()
                        .Select(
                            n =>
                            {
                                var risk = n!.DeepClone().AsObject();
                                risk.Remove("ruleName");
                                return (JsonNode?)risk;
                            }).ToArray()),
            ["changes"] = new JsonArray(full["changes"]!.AsArray().Select(n =>
            {
                var c = n!.AsObject();
                return (JsonNode?)new JsonObject
                {
                    ["area"] = c["area"]!.DeepClone(),
                    ["kind"] = c["kind"]!.DeepClone(),
                    ["name"] = c["name"]!.DeepClone(),
                    ["change"] = c["change"]!.DeepClone(),
                    ["details"] = c["details"]!.DeepClone()
                };
            }).ToArray()),
            ["newFindings"] = full["newFindings"]!.DeepClone(),
        };
        foreach (var key in new[] { "skipped", "warnings" })
            if (full[key]!.AsArray().Count > 0) output[key] = full[key]!.DeepClone();
        // The parts that could not be read, as many as the page and the Markdown list.
        if (full["unreadable"]!.AsArray().Count > 0) output["unreadable"] = full["unreadable"]!.DeepClone();
        if (full["proofs"] is JsonArray pr) output["proofs"] = pr.DeepClone();
        output["note"] = NotCovered;
        output["elapsedSeconds"] = full["elapsedSeconds"]!.DeepClone();
        return output;
    }
}
