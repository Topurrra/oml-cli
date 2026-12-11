using System.Text.Json.Nodes;
using OmlCli.Map;

namespace OmlCli.Studio;

static partial class StudioBridge
{
    static JsonObject UsesRow(
        Client? client,
        string? needsStudio,
        string? owner,
        string element,
        string? kind,
        string? project,
        bool wantCount,
        bool canCount,
        List<string> steps,
        Func<MapCommand.Holdings> readMaps)
    {
        var row = new JsonObject { ["element"] = element };
        if (owner is not null) row["producer"] = owner;
        if (kind is not null) row["kind"] = kind;

        var studioResult = FetchStudioConsumers(client, needsStudio, owner, element, kind, wantCount, canCount);
        var studio = studioResult.Status;
        var studioReason = studioResult.Reason;
        var consumers = studioResult.Consumers;
        var unchecked_ = studioResult.Unchecked;
        var counted = studioResult.Counted;
        var consumersKept = studioResult.ConsumersKept;
        if (studioResult.Described is not null) row["described"] = studioResult.Described;

        // The producer and kind Service Studio found: "Name (Kind) in Producer".
        string? describedKind = null, describedProducer = null;
        if (Text(row, "described") is { Length: > 0 } text
            && System.Text.RegularExpressions.Regex.Match(text, @"\(([^()]+)\) in (.+)$") is { Success: true } d)
            (describedKind, describedProducer) = (d.Groups[1].Value, d.Groups[2].Value.Trim());
        // The producer the map half asks about: the one named, else the one Service Studio found. An ambiguous name
        // stays without one: the map's same-named elements may be another producer's.
        var resolved = owner ?? (studio == "answered" ? describedProducer : null);
        if (owner is null && resolved is not null) row["producer"] = resolved;

        // The flow half: oml map.
        // A public element: calls to screen actions of the same name are not its uses (exact).
        var (mapAnswer, mapProblem) =
            MapCommand.UsesFor(project, resolved is null ? element : resolved + "." + element, exact: true);
        static List<string> DefinedModules(JsonNode? answer) =>
            (Prop(answer, "definedIn") as JsonArray)?.OfType<JsonObject>().Select(x => Text(x, "module"))
            .Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        // No producer from the name or Service Studio (not running, or the search failed): the map names it when only
        // one of its modules holds the element. Never for an ambiguous name (Service Studio found several producers),
        // nor when Service Studio answered without naming one: the map's element may be another module's than the one
        // it answered for.
        if (mapAnswer is not null && resolved is null && studio is not ("ambiguous" or "answered")
            && DefinedModules(mapAnswer) is [var only])
        {
            resolved = only;
            row["producer"] = only;
            (mapAnswer, mapProblem) = MapCommand.UsesFor(project, only + "." + element, exact: true);
        }
        var holdsProducer =
            Prop(mapAnswer, "producerMapped") is JsonValue privateMapped
            && privateMapped.TryGetValue<bool>(out var mapped) && mapped;
        // No --project, and more than one map holds the producer: which map answers is not the person's choice but the
        // folder's last build, so the map half is ambiguous until --project names one (the same command gave
        // safeToDelete true from one map and unknown from another). A map whose files could not be read may hold it
        // too, so it counts the same. The doubt is only about calling the element unused: uses the answering map shows
        // are real uses (inUse stands).
        var holdings = project is null && resolved is not null && mapAnswer is not null ? readMaps() : null;
        var mapsHolding = holdings?.Holding(resolved!) ?? [];
        var acrossMaps = mapsHolding.Count > 1 ? mapsHolding : null;
        var unreadMaps = holdings?.UnreadMaps(Text(mapAnswer, "project")) ?? [];
        var mapsInDoubt = acrossMaps is not null || unreadMaps.Count > 0;
        var unreadWhy = unreadMaps.Count == 0 ? null
            : $"{(unreadMaps.Count == 1 ? "the map" : "the maps")} {string.Join(", ", unreadMaps)} could not be read whole ("
                + string.Join(
                    "; ",
                    holdings!.Unreadable.Where(u => unreadMaps.Contains(u.Map, StringComparer.OrdinalIgnoreCase))
                        .Select(u => u.Problem))
                + $"), so whether {(unreadMaps.Count == 1 ? "it holds" : "they hold")} {resolved} too is not known";
        var anotherMapMay = $"this folder's map ({Text(mapAnswer, "project")}) gave usedIn below, "
            + "but another map may say otherwise (uses it shows count; no use found is not proof). Pass --project <name> to say which map answers.";
        // The producer's file is an input of the map that could not be read (a module OutSystems protects, say): no
        // pull fixes that.
        var unreadableCopy = Prop(mapAnswer, "producerUnreadable");
        // --project names a map that does not exist: fixing the name comes first (the maps are in mapNote).
        var unknownProject =
            project is not null && mapAnswer is null && mapProblem is not null
            && mapProblem.StartsWith("No map named", StringComparison.Ordinal);
        List<JsonObject> ownRows =
            resolved is null ? []
            : (Prop(mapAnswer, "definedIn") as JsonArray)?.OfType<JsonObject>()
                .Where(x => Text(x, "module").Equals(resolved, StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
        // --kind against the kinds the map's copy of the producer defines the element with: none of them is that kind,
        // so the map's calls and reads are another element's (an action named like the entity asked about), and Service
        // Studio, which filters by kind, finds none. Unknown, and the reason names the kind it has. When Service Studio
        // answered, it found an element of that kind, and its answer stands.
        string? kindMismatch = null, realKind = null;
        if (kind is not null && studio != "answered" && ownRows.Count > 0
            && !ownRows.Any(x => KindMatches(kind, Text(x, "kind"))))
        {
            var has =
                ownRows.Select(x => Text(x, "kind")).Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            realKind = has.FirstOrDefault() ?? "<Kind>";
            kindMismatch = $"{element} in {resolved} is {An(string.Join(" or ", has))}, not {An(kind)}";
        }
        // Service Studio found no public element of that name, and the map's copy of the producer defines it without
        // marking it public: it is private to the producer, so no other module can reference it and the consumer half
        // is complete with none. Only for the kinds the map writes public for (an entity, a structure; an action, whose
        // public is true or null): a process's is never written (nor a structure's in a map an older oml built), so a
        // public one Service Studio did not find would be called private. The map half decides
        // (its own uses; for a kind the map does not track, they stay unknown), and the step is never to search for the
        // name, which finds public elements only.
        static bool PublicTrue(JsonObject x) =>
            Prop(x, "public") is JsonValue pv && pv.TryGetValue<bool>(out var isPublic) && isPublic;
        var notFoundInMap =
            studio == "notFound" && kindMismatch is null && resolved is not null && mapAnswer is not null
            && holdsProducer && ownRows.Count > 0 && !ownRows.Any(PublicTrue);
        // The map's copy defines it only with kinds whose public it doesn't record: whether it is public is unknown
        // here.
        string? publicUnrecorded = null;
        if (notFoundInMap && ownRows.Any(x => !x.ContainsKey("public")))
        {
            var ownKinds =
                ownRows.Select(x => Text(x, "kind")).Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            publicUnrecorded = string.Join(" or ", ownKinds);
            studioReason =
                $"Service Studio finds no public {element} in {resolved}, and the map's copy of {resolved} defines it as {An(publicUnrecorded)}, a kind whose public setting the map doesn't record: "
                + $"whether another module can reference it is not known here (if it is not public, none can). Find Usages on {element} in {resolved} in Service Studio shows its uses and whether it is public.";
        }
        if (notFoundInMap && publicUnrecorded is null)
        {
            studio = "private";
            var ownKinds =
                ownRows.Select(x => Text(x, "kind")).Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            var untracked = ownKinds.Where(k => !MapCoveredKinds.Contains(NormalKind(k))).ToList();
            studioReason =
                $"{element} is not public in {resolved} (Service Studio finds no public {element} there, and the map's copy of {resolved} defines it as {An(string.Join(" or ", ownKinds))} not marked public): "
                + "no other module can reference it, so it has no consumers; Service Studio's consumer search covers public elements only. "
                + (untracked.Count == 0 ? $"Its uses inside {resolved} are the map's (usedIn)."
                    : $"Its uses inside {resolved} ({string.Join("; ", untracked.Select(k => UntrackedUses(NormalKind(k))).Distinct())}) are not in the map: Find Usages in Service Studio shows them.");
        }
        // A producer named that the map holds, whose copy defines nothing by that name, while another module of the map
        // does: the element is that module's (a private one Service Studio cannot find, or a producer mixed up). Said,
        // with the uses call on that module, instead of "its kind is unknown" or "the copy is older" (and a pull of a
        // module that never had it).
        string? elsewhere = null;
        var elsewhereModules = new List<string>();
        if (owner is not null && resolved is not null && studio != "answered" && holdsProducer && ownRows.Count == 0
            && !(Prop(mapAnswer, "producerHas") is JsonValue ownHas && ownHas.TryGetValue<bool>(out var copyHas)
                && copyHas))
        {
            var (bare, _) = MapCommand.UsesFor(project, element, exact: true);
            var rows =
                (Prop(bare, "definedIn") as JsonArray)?.OfType<JsonObject>()
                    .Where(
                        x =>
                            !Text(x, "module").Equals(resolved, StringComparison.OrdinalIgnoreCase)
                            && Text(x, "module").Length > 0).ToList() ?? [];
            if (kind is not null && rows.Any(x => KindMatches(kind, Text(x, "kind"))))
                rows = rows.Where(x => KindMatches(kind, Text(x, "kind"))).ToList();
            if (rows.Count > 0)
            {
                elsewhereModules =
                    rows.Select(x => Text(x, "module")).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                static string Visibility(JsonObject x) =>
                    Prop(x, "public") is JsonValue v && v.TryGetValue<bool>(out var p)
                    ? (p ? ", public" : ", not public")
                    : MapCoveredKinds.Contains(NormalKind(Text(x, "kind"))) ? ", not public" : "";
                elsewhere = $"The map's copy of {resolved} has no {element}; the map defines it in "
                    + string.Join(
                        ", ",
                        rows.GroupBy(x => Text(x, "module"), StringComparer.OrdinalIgnoreCase)
                            .Select(
                                g =>
                                    $"{g.Key} ({string.Join(" or ", g.Select(x => Text(x, "kind") + Visibility(x)).Distinct())})"))
                    + $": did you mean --producer {elsewhereModules[0]}?";
            }
        }
        var usedIn = new List<JsonObject>();
        var calls = 0;
        var others = 0;
        var reads = 0;
        string map;
        string? mapReason = null;
        var producerLacks = false;   // the map holds the producer but its copy lacks the element (or lists no actions)
        var actionsUnlisted = false; // that copy lists no actions (an older oml built the map): whether it holds the element is unknown
        string? copyStep = null;     // the map's copy of the producer is older than the environment's, or its version is unknown: how to refresh it
        // The kinds the element has, from Service Studio, --kind and the map: the map covers it only when it records
        // every use of each.
        var kinds = new List<string>();
        foreach (var k in new[]
        {
            describedKind,
            kindMismatch is null ? kind : null
        }.Concat((Prop(mapAnswer, "definedIn") as JsonArray)?.OfType<JsonObject>().Select(x => Text(x, "kind")) ?? []))
            if (k is { Length: > 0 } && NormalKind(k) is var normal
                && !kinds.Contains(normal, StringComparer.OrdinalIgnoreCase)) kinds.Add(normal);
        if (mapAnswer is null) map = "none";
        else
        {
            CollectUsedIn(mapAnswer, kindMismatch is not null, usedIn, out calls, out others, out reads);
            if (Prop(mapAnswer, "definedIn") is JsonArray defined && defined.Count > 0)
                row["definedIn"] = defined.DeepClone();

            var producerMapped =
                Prop(mapAnswer, "producerMapped") is JsonValue pm && pm.TryGetValue<bool>(out var isMapped) && isMapped;
            var uncovered = kinds.Where(k => !MapCoveredKinds.Contains(k)).ToList();
            if (acrossMaps is not null)
            {
                var why = new List<string> { $"the maps {string.Join(", ", acrossMaps)} each hold {resolved}" };
                if (unreadWhy is not null) why.Add(unreadWhy);
                (map, mapReason) = ("ambiguous", $"No --project, and {string.Join(", and ", why)}: {anotherMapMay}");
            }
            else if (resolved is null)
            {
                var holders = DefinedModules(mapAnswer);
                (map, mapReason) = studio == "ambiguous" || holders.Count > 1
                    ? (
                        "ambiguous",
                        $"No producer named, and {(holders.Count > 1 ? $"the map holds {element} in {string.Join(", ", holders)}" : "Service Studio found several producers")}: the flows below are those of every element named {element}, which may not be the one you mean.")
                    : studio == "answered"
                    ? ("notMapped",
                        $"Service Studio answered without naming {element}'s producer, so the map cannot say which module's {element} it is"
                        + (holders.Count == 1 ? $" (the map holds one in {holders[0]}, which may be another element)"
                            : "") + $"; the flows below are those of every element named {element}.")
                    : (
                        "notMapped",
                        $"The map holds no element named {element} ("
                            + (Text(mapAnswer, "hint") is { Length: > 0 } hint ? hint : "nothing defines it")
                            + "), so it cannot say whose it is or which uses it has.");
            }
            else if (!producerMapped && unreadableCopy is not null)
                (map, mapReason) =
                    ("notMapped",
                    $"The map's copy of {resolved} ({Text(unreadableCopy, "file")}) could not be read when the map was built ({Text(unreadableCopy, "reason")}), "
                    + $"so {element}'s uses inside {resolved} cannot be mapped; the calls and reads below are from the modules the map holds. Find Usages in Service Studio shows the rest.");
            else if (!producerMapped)
                (map, mapReason) =
                    (
                        "notMapped",
                        $"The map has no module {resolved}, so {element}'s uses inside {resolved} are unknown; the calls and reads below are from the modules the map holds.");
            else if (kindMismatch is not null)
                (map, mapReason) =
                    (
                        "notMapped",
                        $"{kindMismatch}, so the map's calls and reads of that {realKind} are not counted here; drop --kind, or pass --kind {realKind}.");
            else if (elsewhere is not null)
                (map, mapReason) = ("notMapped", elsewhere);
            else if (kinds.Count == 0)
                (map, mapReason) =
                    (
                        "notCovered",
                        $"The map holds no flow named {element} in {resolved} and its kind is unknown (Service Studio did not say, and no --kind), so the map cannot say whether it records every use.");
            else if (uncovered.Count > 0)
                (map, mapReason) =
                    (
                        "notCovered",
                        $"The map records calls, functions in expressions, properties that name an action, entity reads in flows and timers only; uses of {An(string.Join(" or ", uncovered))} inside {resolved} ({string.Join("; ", uncovered.Select(UntrackedUses).Distinct())}) are not in it.");
            else if ((Prop(mapAnswer, "usesUnread") as JsonArray)?.Select(n => n?.GetValue<string>() ?? "")
                .Where(s => s.Length > 0).ToList() is { Count: > 0 } unread)
                (map, mapReason) =
                    (
                        "notCovered",
                        $"The map could not read who uses {element} in {string.Join(", ", unread)} (the model did not give its referers when the map was built), so its uses there are unknown.");
            // The map's copy of the producer must hold the element: one built from an older copy lacks an action added
            // since, and the uses of it inside the producer are then unknown (an action with nothing in its flow has no
            // flow in the map, so the facts' action list decides, not definedIn).
            else if (!(Prop(mapAnswer, "producerHas") is JsonValue ph && ph.TryGetValue<bool>(out var has) && has))
            {
                producerLacks = true;
                actionsUnlisted = Prop(mapAnswer, "producerHas") is null;
                (map, mapReason) = ("notMapped", actionsUnlisted
                    ? $"The map's copy of {resolved} does not list its actions (an older oml built the map), so whether it holds {element} is unknown."
                    : $"The map's copy of {resolved} has no {element}: it is older than {element}, so {element}'s uses inside {resolved} are unknown. Rebuild it from the current {resolved} (oml studio pull {Quote(resolved)}).");
            }
            // The copy must be the producer's current version: one pulled before a screen began to use the element
            // holds the element but not that use, and Service Studio counts only the consumers. Checked when Service
            // Studio answered.
            else if (studio is "answered" or "private" && client is not null
                && OutOfDateCopy(client, resolved, element, mapAnswer) is { } old)
                (map, mapReason, copyStep) = ("notMapped", old.Reason, old.Step);
            else map = "answered";
            // A map that could not be read whole may hold the producer too: it turns only an answer into "ambiguous"
            // (no use found is not proof then). Any other status keeps its own reason and step, which come first; the
            // unreadable maps are added to mapNote (they turned every row ambiguous, hiding steps such as --kind, a
            // pull or Find Usages behind --project).
            if (unreadWhy is not null && acrossMaps is null)
            {
                if (map == "answered")
                    (map, mapReason) = ("ambiguous", $"No --project, and {unreadWhy}: {anotherMapMay}");
                else
                    mapReason =
                        (mapReason is null ? "" : mapReason.TrimEnd() + " ") + $"Also, with no --project: {unreadWhy}.";
            }
        }

        var studioUses = consumers.Sum(c => Int(Prop(c, "usages")) ?? 0);
        var staleMap = mapAnswer is not null && Prop(mapAnswer, "stale") is not null;
        // An ambiguous name: neither half is about one element, so no verdict but unknown. Several maps (no --project)
        // are no ambiguous name: the element is one, so the uses the answering map shows stand; only "unused"
        // (complete) needs one map.
        var unresolvedName = studio == "ambiguous" || (map == "ambiguous" && !mapsInDoubt);
        var inUse = !unresolvedName && (studioUses > 0 || calls + reads > 0);
        // References that were not counted may be uses; with no reference there is nothing to count.
        var uncountedRefs = studio == "answered" && !counted && consumers.Count > 0;
        // A private element: no consumer can exist, so the consumer half is complete with none.
        var studioComplete =
            studio == "private" || studio == "answered" && !uncountedRefs && unchecked_.Count == 0
            && consumersKept is null;
        var complete = !unresolvedName && studioComplete && map == "answered" && !staleMap;
        string verdict;
        bool? safe;
        string reason;
        if (inUse)
        {
            (verdict, safe) = ("inUse", false);
            reason =
                $"Used: {(studioUses > 0 ? $"{studioUses} place(s) in {consumers.Count(c => (Int(Prop(c, "usages")) ?? 0) > 0)} consuming module(s)" : counted ? "no usage counted in the consumers" : "usages in the consumers not counted")}"
                + (calls + reads > 0
                    ? $"; {calls} call(s){(others > 0 ? $" ({others} outside the flows: screen or block expressions, properties)" : "")} and {reads} read(s) in {usedIn.Count} module(s) in the map" : "") + ".";
        }
        else if (complete)
        {
            (verdict, safe) = ("noUsesFound", true);
            reason = studio == "private"
                ? $"It is not public in {resolved}, so no other module can reference it, and nothing in the map calls, reads or uses it."
                : consumers.Count == 0
                ? "No module references it and nothing in the map calls, reads or uses it."
                : $"{consumers.Count} module(s) still reference it but none uses it (unused dependencies: they drop the reference on their next publish), and nothing in the map calls, reads or uses it.";
        }
        else
        {
            (verdict, safe) = ("unknown", null);
            reason = UnknownUsesReason(
                owner, element, kind, project, wantCount, steps,
                studio, consumers, unchecked_, counted, consumersKept, resolved,
                mapAnswer, map, acrossMaps, unreadMaps, mapsInDoubt, unknownProject,
                kindMismatch, realKind, publicUnrecorded, elsewhere, elsewhereModules,
                kinds, producerLacks, actionsUnlisted, copyStep, unreadableCopy,
                uncountedRefs, unresolvedName, staleMap);
        }

        row["verdict"] = verdict;
        row["safeToDelete"] = safe is { } canDelete ? canDelete : null;
        row["reason"] = reason;
        row["studio"] = studio;
        if (studioReason is not null) row["studioNote"] = studioReason;
        row["referencedBy"] = new JsonArray(consumers.Select(c => (JsonNode)c).ToArray());
        if (unchecked_.Count > 0) row["unchecked"] = new JsonArray(unchecked_.Select(u => (JsonNode)u).ToArray());
        row["map"] = map;
        if (mapAnswer is not null) row["mapProject"] = Text(mapAnswer, "project");
        if (mapProblem is not null)
            row["mapNote"] = mapProblem.TrimEnd('.') + ". The flows' half needs an application map.";
        else if (mapReason is not null) row["mapNote"] = mapReason;
        if (mapAnswer is not null && Prop(mapAnswer, "stale") is { } stale) row["mapStale"] = stale.DeepClone();
        row["usedIn"] = new JsonArray(usedIn.Select(u => (JsonNode)u).ToArray());
        // places.flows is a whole count only when the map half answered; otherwise it is the uses found (flowsPartial:
        // there may be more), and null when none was found, never a 0 that reads as "no flow uses it".
        var flowPlaces =
            map == "answered" || (mapAnswer is not null && (map != "ambiguous" || mapsInDoubt) && calls + reads > 0)
            ? calls + reads : (int?)null;
        var places = new JsonObject { ["studio"] = counted ? studioUses : null, ["flows"] = flowPlaces };
        if (flowPlaces is not null && map != "answered") places["flowsPartial"] = true;
        row["places"] = places;
        row["summary"] =
            $"{element}: "
            + (studio == "private" ? "not public, so referenced by no module" : studio == "answered"
            ? $"referenced by {(consumers.Count == 0 ? "no module" : string.Join(", ", consumers.Select(c => Text(c, "module"))))}" : $"consumers not read ({studio})")
            + (counted ? $", used in {studioUses} place(s) in them" : "")
            + (map == "none" ? "; flows: no map"
                : $"; flows: {calls} call(s), {reads} read(s)" + (map == "answered" ? "" : $" (map {map})")) + ".";
        return row;
    }
}
