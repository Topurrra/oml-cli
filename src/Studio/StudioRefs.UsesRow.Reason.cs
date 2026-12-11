using System.Text.Json.Nodes;
using OmlCli.Map;

namespace OmlCli.Studio;

static partial class StudioBridge
{
    static string UnknownUsesReason(
        string? owner, string element, string? kind, string? project, bool wantCount, List<string> steps,
        string studio,
            List<JsonObject> consumers,
            List<JsonObject> unchecked_,
            bool counted,
            int? consumersKept,
            string? resolved,
        JsonNode? mapAnswer,
            string map,
            IReadOnlyList<string>? acrossMaps,
            List<string> unreadMaps,
            bool mapsInDoubt,
            bool unknownProject,
        string? kindMismatch,
            string? realKind,
            string? publicUnrecorded,
            string? elsewhere,
            List<string> elsewhereModules,
        List<string> kinds, bool producerLacks, bool actionsUnlisted, string? copyStep, JsonNode? unreadableCopy,
        bool uncountedRefs, bool unresolvedName, bool staleMap)
    {
        var missing = new List<string>();
        var who = resolved ?? owner;
        if (studio == "ambiguous")
        {
            missing.Add(
                owner is null
                    ? $"the name matches several producers, so whose {element} is meant is unknown: pass --producer <Module>" : $"{owner} has several public elements named {element}: pass --kind <Kind>");
            Step(
                steps,
                owner is null ? "pass --producer <Module> for a name several producers have"
                    : "pass --kind <Kind> when one producer has several elements of that name");
        }
        else if (map == "ambiguous" && mapsInDoubt)
        {
            if (acrossMaps is not null)
            {
                missing.Add(
                    $"no --project, and the maps {string.Join(", ", acrossMaps)} each hold {resolved}, so which map's flows count is not known: pass --project <name>");
                Step(
                    steps,
                    $"pass --project <name> to say which map answers (maps that hold {resolved}: {string.Join(", ", acrossMaps)})");
            }
            if (unreadMaps.Count > 0)
            {
                missing.Add(
                    $"no --project, and {string.Join(", ", unreadMaps)} could not be read whole, so whether another map holds {resolved} is not known: pass --project <name> (see mapNote)");
                Step(
                    steps,
                    $"pass --project <name> to say which map answers (maps that could not be read whole: {string.Join(", ", unreadMaps)})");
            }
        }
        else if (map == "ambiguous")
        {
            missing.Add(
                $"the map holds {element} in several modules and Service Studio did not say which is meant: pass --producer <Module>");
            Step(steps, "pass --producer <Module> for a name several producers have");
        }
        if (unknownProject)
        {
            // Before any other step: with the right map, a private element is answered (a search finds public elements
            // only).
            var maps = MapCommand.MapNames();
            missing.Add($"there is no map named {project}");
            var fix =
                $"fix --project: {(maps.Count > 0 ? $"the maps are {string.Join(", ", maps)}" : "there is no map yet (oml map build <project> --in <folder>)")}";
            if (!steps.Contains(fix)) steps.Insert(0, fix);
        }
        if (studio == "needsStudio")
        {
            missing.Add("the consumers need Service Studio (oml studio start)");
            Step(steps, "start Service Studio with oml studio start for the consumers");
        }
        else if (studio == "notCovered")
        {
            missing.Add("an extension's elements are not covered by the consumer search");
            Step(steps, "an extension's element: check its consumers by hand in Service Studio, oml cannot");
        }
        else if (studio == "notFound" && publicUnrecorded is not null)
        {
            missing.Add(
                $"Service Studio finds no public {element} in {resolved}, and the map doesn't record whether {An(publicUnrecorded)} is public, so whether another module references it is not known");
            Step(
                steps,
                $"check {element}'s uses in Service Studio (Find Usages in {resolved}), which also shows whether it is public");
        }
        else if (studio == "notFound" && kindMismatch is null && elsewhere is null)
        {
            missing.Add(
                $"no module exposes a public element named {element}{(owner is null ? "" : " in " + owner)} (uses takes top-level elements only: for a record, attribute or entity action, ask about its entity)");
            Step(steps, $"check the name with oml studio search {Quote(element)}");
        }
        else if (studio == "failed")
        {
            missing.Add("the consumer search failed (see studioNote)");
            Step(steps, "see studioNote for why the consumer search failed");
        }
        else if (uncountedRefs)
        {
            missing.Add(wantCount
                ? $"{consumers.Count} module(s) reference it but the running oml studio cannot count usages, so a reference may still be a use"
                : $"{consumers.Count} module(s) reference it and usages were not counted (--no-count), so a reference may still be a use");
            Step(
                steps,
                wantCount
                    ? "close Service Studio and start it again with oml studio start, so oml studio can count usages"
                    : "run it again without --no-count to count the usages");
        }
        if (studio == "answered" && consumersKept is not null)
        {
            missing.Add(
                $"the empty consumer list is one oml studio kept ({consumersKept} s old) and could not fetch again, so a consumer published since may be missing");
            Step(
                steps,
                "close Service Studio and start it again with oml studio start, so oml studio can fetch the consumers now");
        }
        if (studio == "answered" && unchecked_.Count > 0)
        {
            missing.Add($"{unchecked_.Count} consumer(s) could not be searched (see unchecked)");
            Step(
                steps,
                "run the same oml studio uses again for the consumers that could not be searched (see unchecked)");
        }
        if (map == "none" && !unknownProject)
        {
            missing.Add("no map for the flows (oml map build)");
            Step(steps, "oml map build <project> --in <folder of the .oml files> for the flows");
        }
        else if (kindMismatch is not null)
        {
            missing.Add($"{kindMismatch}: drop --kind, or pass --kind {realKind}");
            Step(
                steps,
                $"oml studio uses {Quote(element)} --producer {Quote(resolved!)} --kind {realKind} ({kindMismatch})");
        }
        else if (elsewhere is not null)
        {
            missing.Add($"{element} is not in {resolved}: the map defines it in {string.Join(", ", elsewhereModules)}");
            foreach (var module in elsewhereModules)
                Step(steps, $"oml studio uses {Quote(element)} --producer {Quote(module)}");
        }
        else if (studio == "notFound" && map is "notMapped" or "notCovered")
        {
            // No such element: what the map lacks about it says nothing more.
        }
        else if (map == "notMapped" && who is null && studio == "answered")
        {
            missing.Add(
                $"Service Studio did not name {element}'s producer, so the map cannot say which module's {element} it is");
            Step(steps, "pass --producer <Module> when Service Studio does not name the producer");
        }
        else if (map == "notMapped" && copyStep is not null)
        {
            missing.Add(
                $"the map's copy of {who} may not be its current version (see mapNote), so its own uses of {element} are unknown");
            Step(steps, copyStep);
        }
        else if (map == "notMapped" && producerLacks && actionsUnlisted)
        {
            missing.Add(
                $"the map's copy of {who} does not list its actions (an older oml built the map), so whether it holds {element}, and its own uses of it, are unknown");
            Step(steps, $"rebuild the map: oml map build {Text(mapAnswer, "project")}");
        }
        else if (map == "notMapped" && producerLacks)
        {
            missing.Add(
                $"the map's copy of {who} has no {element} (it is older), so its own uses of {element} are unknown");
            Step(
                steps,
                $"put the current {who}'s .oml in the map's input folder (oml studio pull {Quote(who!)}) and run oml map build {Text(mapAnswer, "project")} again");
        }
        else if (map == "notMapped" && who is not null && unreadableCopy is not null)
        {
            missing.Add(
                $"the map's copy of {who} could not be read (see mapNote), so its own uses of {element} are unknown");
            Step(
                steps,
                $"check {element}'s uses inside {who} in Service Studio (Find Usages): oml cannot read {who}'s .oml ({Text(unreadableCopy, "file")}), so pulling it again and rebuilding the map does not help");
        }
        else if (map == "notMapped" && who is not null)
        {
            missing.Add($"the map does not hold {who}, so its own uses of {element} are unknown");
            // An extension has no .oml to put in the map: the studio half's step already says what is left.
            if (studio != "notCovered")
                Step(
                    steps,
                    $"put {who}'s .oml in the map's input folder (oml studio pull {Quote(who)}) and run oml map build {Text(mapAnswer, "project")} again");
        }
        else if (map == "notMapped")
        {
            missing.Add($"the map holds no element named {element}, so the producer and its own uses are unknown");
            Step(steps, "pass --producer <Module>, and put that module's .oml in the map (oml map build)");
        }
        else if (map == "notCovered")
        {
            var notTracked = kinds.Where(k => !MapCoveredKinds.Contains(k)).ToList();
            missing.Add(kinds.Count == 0
                ? $"its kind is unknown, so whether the map records every use of it inside {who} is unknown"
                : notTracked.Count > 0
                    ? $"the map does not record uses of {An(string.Join(" or ", notTracked))} inside {who} (see mapNote)"
                : "the map could not read who uses it in some modules (see mapNote)");
            Step(steps, kinds.Count == 0
                ? studio == "needsStudio"
                    ? "pass --kind <Kind>, or start Service Studio (oml studio start) so it names the element's kind"
                    : "pass --kind <Kind>"
                : $"check the uses inside {who} in Service Studio (Find Usages), which the map does not record");
        }
        if (map != "none" && staleMap)
        {
            missing.Add("the map is out of date (oml map build)");
            Step(steps, $"rebuild the map: oml map build {Text(mapAnswer, "project")}");
        }
        // "No use found" only when a search ran and nothing it found is still open (an uncounted reference, an
        // unsearched consumer, an ambiguous name).
        var searched =
            studio == "private"
            || (studio == "answered" && !uncountedRefs && unchecked_.Count == 0 && consumersKept is null)
            || (studio is "needsStudio" or "notCovered" && map is "answered" or "notCovered" or "notMapped");
        // An element of another kind than --kind, or of another module than --producer: nothing was searched for this
        // one.
        return (searched && !unresolvedName && kindMismatch is null && elsewhere is null ? "No use found, but "
            : "Not known: ") + string.Join("; ", missing) + ".";
    }
}
