using System.Text.Json.Nodes;
using OmlCli.Shared.Checks;
using OmlCli.Shared.Terminal;

namespace OmlCli.Studio;

static partial class StudioBridge
{
    // A module that changed is reviewed against the copy it replaced (what changed, rule risks, the findings it
    // introduced); a new one is checked (all its findings are new). The whole answer goes to a file of the run's
    // folder.
    internal static void ReviewModule(
        JsonObject entry,
        string? beforeFile,
        string afterFile,
        string runFolder,
        string name,
        JsonArray newFindings,
        ref int failures)
    {
        var (code, output, error) =
            beforeFile is null ? CaptureCore(["check", afterFile]) : CaptureCore(["review", beforeFile, afterFile]);
        var answer = ParseJson(output) as JsonObject;
        if (answer is null || Prop(answer, "error") is not null || code >= 2)
        {
            var message =
                Text(answer, "error") is { Length: > 0 } e ? e
                : (error.Trim().Length > 0 ? error.Trim()
                : $"{(beforeFile is null ? "oml check" : "oml review")} answered nothing oml can read (exit {code}).");
            // A module OutSystems protects (OutSystems Sample Data and others): Service Studio's model does not open it
            // outside Service Studio. Not a failure of the run: skipped with a note, its download kept.
            if (message.Contains("Load is not allowed for this module", StringComparison.OrdinalIgnoreCase))
            {
                entry["notRead"] =
                    $"Service Studio's model does not open this module outside Service Studio (OutSystems protects some of its own modules, such as those of OutSystems Sample Data), so oml cannot review it. "
                    + $"The download is kept: {afterFile}. Review the change in Service Studio.";
                return;
            }
            entry["error"] = message;
            failures++;
            return;
        }
        var file = Path.Combine(runFolder, Safe(name) + (beforeFile is null ? ".check.json" : ".review.json"));
        // A review file names the two copies it compared (oml review does not print them), so oml review can be run
        // again from it. The before copy is in previous.next/ now; RepointReviews makes it previous/ once the run moves
        // it there.
        var saved = answer;
        if (beforeFile is not null)
        {
            saved = new JsonObject { ["before"] = beforeFile, ["after"] = afterFile };
            foreach (var (key, value) in answer) if (key is not ("before" or "after")) saved[key] = value?.DeepClone();
        }
        WriteAtomic(file, saved.ToJsonString(JsonOutput.EscapedIndented));
        entry[beforeFile is null ? "check" : "review"] = file;
        entry["summary"] = Prop(answer, "summary")?.DeepClone();
        // oml check prints by rule: CheckShape gives each finding its title, detail and fix again (review's are whole).
        var findings =
            Prop(
                beforeFile is null ? CheckShape.Flat(answer) : answer,
                beforeFile is null ? "findings" : "newFindings") as JsonArray ?? [];
        foreach (var f in findings.OfType<JsonObject>())
        {
            var row =
                Row(
                    ("module", name),
                    ("application", Text(entry, "application")),
                    ("rule", Text(f, "rule")),
                    ("severity", Text(f, "severity")),
                    ("title", Text(f, "title")),
                ("element", Text(f, "element")), ("detail", Text(f, "detail")), ("fix", Text(f, "fix")));
            newFindings.Add(row);
        }
        if (beforeFile is not null && Prop(answer, "risks") is JsonArray { Count: > 0 } risks)
            entry["risks"] = risks.DeepClone();
        entry["newFindings"] = findings.Count;
        // What the review or check did not cover, whole: its warnings (parts it could not read, inputs it skipped) and
        // the rules that failed on the module. The parts themselves too: what a "nothing new" does not speak for.
        var notes = new JsonArray();
        foreach (var list in new[]
        {
            Prop(answer, "warnings"),
            Prop(answer, "skipped"),
            Prop(Prop(answer, "summary"), "skipped")
        })
            foreach (var w in ((list as JsonArray) ?? []))
                if (w is JsonValue v && v.TryGetValue<string>(out var text) && text.Length > 0) notes.Add(text);
                else if (w is JsonObject o && Text(o, "reason") is { Length: > 0 } reason
                    && !notes.Any(n => n?.GetValue<string>() == reason)) notes.Add(reason);
        if (notes.Count > 0) entry["warnings"] = notes;
        if (Prop(answer, "unreadable") is JsonArray { Count: > 0 } unreadable)
            entry["unreadable"] = unreadable.DeepClone();
    }

    // System Objects, which every environment has and the module list never shows: oml inspect names it "(System)" (as
    // Core/Authoring/ModuleReferences.cs and Core/Authoring/SystemActions.cs read it), an older answer "System".
    static bool IsSystemReference(string module) =>
        module.Trim().Trim('(', ')').Trim().Equals("System", StringComparison.OrdinalIgnoreCase);

    // A reference to a module the environment does not have (a producer deleted or renamed): broken. One the copy it
    // replaced did not have, and every one of a new module (no copy before), is marked new.
    // A module pulled before whose copy from then is missing (copyMissing) is no new module: whether it had a reference
    // is not known.
    static void ReferencesOf(
        JsonObject entry,
        string? beforeFile,
        string afterFile,
        string name,
        Dictionary<string, JsonNode> known,
        JsonArray broken,
        ref int failures,
        bool copyMissing = false)
    {
        HashSet<string>? Missing(string file)
        {
            var (code, output, _) = CaptureCore(["inspect", file, "--only", "references"]);
            if (code >= 2 || ParseJson(output) is not JsonObject answer
                || Prop(answer, "references") is not JsonArray references) return null;
            return references.OfType<JsonObject>().Select(r => Text(r, "module"))
                .Where(m => m.Length > 0 && !IsSystemReference(m)
                && !m.Equals(name, StringComparison.OrdinalIgnoreCase) && !known.ContainsKey(m))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        var now = Missing(afterFile);
        if (now is null)
        {
            entry["referencesNotRead"] = "oml inspect could not read the references of this module.";
            failures++;
            return;
        }
        var then = beforeFile is null ? null : Missing(beforeFile);
        var thenUnread = beforeFile is not null && then is null;   // the copy it replaced could not be read: whether a reference is new is unknown
        foreach (var producer in now.Order(StringComparer.OrdinalIgnoreCase))
            broken.Add(Row(("module", name), ("application", Text(entry, "application")), ("missingProducer", producer),
                (
                    "new",
                    (beforeFile is null && !copyMissing) || (then is not null && !then.Contains(producer)) ? true
                        : null),
                ("note", thenUnread
                    ? BrokenNote
                    + " oml inspect could not read the copy this version replaced, so whether that copy had this reference too is not known."
                    : copyMissing
                        ? BrokenNote
                        + " The module was pulled before, but the copy from then is missing, so whether it had this reference too is not known."
                    : BrokenNote)));
    }

    // The modules that reference each changed module (references from their published versions, one bulk call of oml
    // studio): who a change can reach. A module with no consumers has none; an oml studio without the bulk call leaves
    // it out, said.
    static void UsedBy(Client client, JsonArray changed, JsonArray warnings)
    {
        if (changed.Count == 0) return;
        try
        {
            if (!client.Takes("getConsumers", "modules"))
            {
                warnings.Add(
                    "The oml studio inside Service Studio is older than this oml: usedBy is left out. Close Service Studio and start it again with oml studio start.");
                return;
            }
            var names =
                changed.OfType<JsonObject>().Select(c => Text(c, "module")).Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            TerminalProgress.Message(
                $"Reading who uses {names.Length} changed module{(names.Length == 1 ? "" : "s")}...");
            var result =
                Page.ResultOf(
                    client.CallUntilDone(
                        "watch", "getConsumers", Args(("modules", string.Join(",", names))), "Reading consumers"));
            var byModule =
                Page.Of(Prop(result, "Modules")).Items.OfType<JsonNode>()
                    .ToDictionary(x => Text(x, "Name"), x => x, StringComparer.OrdinalIgnoreCase);
            foreach (var c in changed.OfType<JsonObject>())
                if (byModule.GetValueOrDefault(Text(c, "module")) is { } x && Prop(x, "Consumers") is not null)
                    c["usedBy"] =
                        new JsonArray(
                            Page.Of(Prop(x, "Consumers")).Items.OfType<JsonNode>()
                                .Select(
                                    u =>
                                        (JsonNode)Row(
                                            ("name", Text(u, "Name")),
                                            ("application", Text(u, "Application")))).ToArray());
            if (Int(Prop(result, "Unreached")) is { } unreached and > 0)
                warnings.Add($"{unreached} changed modules were not reached in time for usedBy.");
        }
        catch (BridgeError e) when (!e.NotRunning) { warnings.Add($"usedBy was not read: {e.Message}"); }
    }
}
