using System.Text.Json.Nodes;

namespace OmlCli;

// `oml studio uses <Element>[,<Element>...]`: references and uses of a public element in one answer. Two halves that
// exist apart: oml studio's environment-wide consumers (getElementConsumers, with countUsages: the modules whose published
// version references the element, and how many places in each use it, as Find Usages in all Modules counts) and oml map's
// uses (the flows that call or read it, including the producer's own, from the map oml map build wrote). Together they are
// the input for a safe delete and for moving an element to a core module. Without Service Studio the map half answers
// alone and says the consumer half needs Studio. An extension's elements are not covered: the answer says so.
// `oml studio layout <Module> [--flows <path>,...]`: where every node and comment of an open module's logic flows sits.
static partial class StudioBridge
{
    // The text of the add-on's refusal for an extension element (studio/src/Studio.ElementConsumers.cs): reported as "notCovered".
    const string ExtensionMark = "comes from an extension";

    static (JsonObject, int) Uses(string list, string? producer, string? kind, string? project, bool count, bool refresh)
    {
        var entries = list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (entries.Length == 0) throw new BridgeError("uses needs an element's name. " + Usage);

        // The consumer half needs oml studio inside a signed-in Service Studio; without it the map half answers alone.
        Client? client = null;
        string? needsStudio = null, host = null;
        try
        {
            var found = Client.Find();
            try { host = found.Status().Host; client = found; found.Refresh = refresh; }
            catch { found.Dispose(); throw; }
        }
        catch (BridgeError e) when (e.NotRunning) { needsStudio = e.Message; }
        var canCount = client is not null && count && client.Takes("getElementConsumers", "countUsages");
        var rows = new List<JsonNode>();
        try
        {
            foreach (var entry in entries)
            {
                // "Producer.Element" or "Producer:Element" names the producing module; --producer names it for the rest.
                var split = entry.IndexOfAny(['.', ':']);
                var (owner, element) = split > 0 ? (entry[..split], entry[(split + 1)..]) : (producer, entry);
                rows.Add(UsesRow(client, needsStudio, owner, element, kind, project, count, canCount));
            }
        }
        finally { client?.Dispose(); }

        var o = new JsonObject();
        if (host is not null) o["environment"] = host;
        o["elements"] = new JsonArray(rows.ToArray());
        var unknown = rows.Count(r => Text(r, "verdict") == "unknown");
        o["total"] = rows.Count;
        o["unknown"] = unknown;
        o["note"] = "referencedBy: modules whose published version references the element (oml studio), with usages: the places in each that use it. usedIn: flows "
            + "that call or read it (oml map), the producer's own included. Both are needed to call an element unused: safeToDelete is true only then; "
            + "false when something uses it; null when a half is missing, out of date or not covered.";
        o["next"] = unknown > 0
            ? "A row with verdict unknown says what is missing: start Service Studio with oml studio start for the consumers, oml map build <project> --in <folder> for the flows, or pass --producer <Module> when the name is ambiguous."
            : "Move or delete the element only in Service Studio or with oml apply; every module in referencedBy and usedIn changes with it, and a publish is a person's.";
        return (o, unknown > 0 ? 1 : 0);
    }

    static JsonNode UsesRow(Client? client, string? needsStudio, string? owner, string element, string? kind, string? project, bool wantCount, bool canCount)
    {
        var row = new JsonObject { ["element"] = element };
        if (owner is not null) row["producer"] = owner;
        if (kind is not null) row["kind"] = kind;

        // ---- the consumer half: oml studio ----
        string studio;
        string? studioReason = null;
        var consumers = new List<JsonObject>();
        var unchecked_ = new List<JsonObject>();
        var counted = false;
        if (client is null)
        {
            (studio, studioReason) = ("needsStudio", needsStudio + " The consumers of an element come from Service Studio; the map half below is what the flows say.");
        }
        else
        {
            try
            {
                var a = Args(("element", element), ("producer", owner), ("kind", kind));
                if (canCount) a["countUsages"] = true;
                var result = Page.ResultOf(client.CallUntilDone("uses", "getElementConsumers", a, "Counting usages"));
                studio = "answered";
                counted = canCount && Prop(result, "Searched") is not null;
                if (Text(result, "Element") is { Length: > 0 } described) row["described"] = described;
                foreach (var c in Page.Of(result).Items.OfType<JsonObject>())
                    consumers.Add(Row(("module", Text(c, "Name")), ("application", Text(c, "Application")), ("usages", counted ? Int(Prop(c, "Usages")) : null)));
                foreach (var u in (Prop(result, "Unchecked") as JsonArray)?.OfType<JsonObject>() ?? [])
                    unchecked_.Add(Row(("module", Text(u, "Name")), ("reason", Text(u, "Reason"))));
                if (!wantCount) studioReason = "Not counted (--no-count): these are references from published versions, not uses.";
                else if (!canCount) studioReason = "Not counted: the running oml studio is older than this oml and cannot count usages; these are references, not uses.";
            }
            catch (BridgeError e)
            {
                (studio, studioReason) = e.NotRunning ? ("needsStudio", e.Message)
                    : e.MissingTool is not null ? ("failed", e.Message)
                    : e.Message.Contains(ExtensionMark, StringComparison.Ordinal) ? ("notCovered", e.Message)
                    : e.Message.Contains("public elements match", StringComparison.Ordinal) ? ("ambiguous", e.Message)
                    : ("failed", e.Message);
            }
        }

        // ---- the flow half: oml map ----
        // A public element: calls to screen actions of the same name are not its uses (exact).
        var (mapAnswer, mapProblem) = MapCommand.UsesFor(project, owner is null ? element : owner + "." + element, exact: true);
        var usedIn = new List<JsonObject>();
        var calls = 0;
        var reads = 0;
        string map;
        if (mapAnswer is null) map = "none";
        else
        {
            map = "answered";
            static string ModuleOf(string flow) => flow.Contains('/') ? flow[..flow.IndexOf('/')] : flow;
            var callRows = (Prop(mapAnswer, "calledBy") as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            var readRows = (Prop(mapAnswer, "readBy") as JsonArray)?.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList() ?? [];
            calls = callRows.Count;
            reads = readRows.Count;
            var modules = callRows.Select(c => ModuleOf(Text(c, "flow"))).Concat(readRows.Select(ModuleOf)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
            foreach (var module in modules)
            {
                var mine = callRows.Where(c => ModuleOf(Text(c, "flow")).Equals(module, StringComparison.OrdinalIgnoreCase)).ToList();
                var myReads = readRows.Where(f => ModuleOf(f).Equals(module, StringComparison.OrdinalIgnoreCase)).ToList();
                usedIn.Add(Row(("module", module), ("application", mine.Select(c => Text(c, "application")).FirstOrDefault(s => s.Length > 0)), ("calls", mine.Count), ("reads", myReads.Count),
                    ("flows", new JsonArray(mine.Select(c => (JsonNode)JsonValue.Create(Text(c, "flow") + (Text(c, "node") is { Length: > 0 } n ? " (" + n + ")" : ""))!)
                        .Concat(myReads.Select(f => (JsonNode)JsonValue.Create(f + " (reads)")!)).ToArray()))));
            }
            if (Prop(mapAnswer, "definedIn") is JsonArray defined && defined.Count > 0) row["definedIn"] = defined.DeepClone();
        }

        // ---- the verdict ----
        var studioUses = consumers.Sum(c => Int(Prop(c, "usages")) ?? 0);
        var staleMap = mapAnswer is not null && Prop(mapAnswer, "stale") is not null;
        var inUse = studioUses > 0 || calls + reads > 0;
        var complete = studio == "answered" && counted && unchecked_.Count == 0 && map == "answered" && !staleMap;
        string verdict;
        bool? safe;
        string reason;
        if (inUse)
        {
            (verdict, safe) = ("inUse", false);
            reason = $"Used: {(studioUses > 0 ? $"{studioUses} place(s) in {consumers.Count(c => (Int(Prop(c, "usages")) ?? 0) > 0)} consuming module(s)" : "no usage counted in the consumers")}"
                + (calls + reads > 0 ? $"; {calls} call(s) and {reads} read(s) in flows of {usedIn.Count} module(s) in the map" : "") + ".";
        }
        else if (complete)
        {
            (verdict, safe) = ("noUsesFound", true);
            reason = consumers.Count == 0
                ? "No module references it and no flow in the map calls or reads it."
                : $"{consumers.Count} module(s) still reference it but none uses it (unused dependencies: they drop the reference on their next publish), and no flow in the map calls or reads it.";
        }
        else
        {
            (verdict, safe) = ("unknown", null);
            var missing = new List<string>();
            if (studio == "needsStudio") missing.Add("the consumers need Service Studio (oml studio start)");
            else if (studio == "notCovered") missing.Add("an extension's elements are not covered by the consumer search");
            else if (studio == "ambiguous") missing.Add("the element name matches several producers: pass --producer <Module>");
            else if (studio == "failed") missing.Add("the consumer search failed (see studio)");
            else if (!counted) missing.Add("usages were not counted, so a reference may still be a use");
            else if (unchecked_.Count > 0) missing.Add($"{unchecked_.Count} consumer(s) could not be searched (see unchecked)");
            if (map == "none") missing.Add("no map for the flows (oml map build)");
            else if (staleMap) missing.Add("the map is out of date (oml map build)");
            reason = "No use found, but " + string.Join("; ", missing) + ".";
        }

        row["verdict"] = verdict;
        row["safeToDelete"] = safe is { } canDelete ? canDelete : null;
        row["reason"] = reason;
        row["studio"] = studio;
        if (studioReason is not null) row["studioNote"] = studioReason;
        row["referencedBy"] = new JsonArray(consumers.Select(c => (JsonNode)c).ToArray());
        if (unchecked_.Count > 0) row["unchecked"] = new JsonArray(unchecked_.Select(u => (JsonNode)u).ToArray());
        row["map"] = map;
        if (mapProblem is not null) row["mapNote"] = mapProblem.TrimEnd('.') + ". The flows' half needs an application map.";
        if (mapAnswer is not null && Prop(mapAnswer, "stale") is { } stale) row["mapStale"] = stale.DeepClone();
        row["usedIn"] = new JsonArray(usedIn.Select(u => (JsonNode)u).ToArray());
        row["places"] = new JsonObject { ["studio"] = counted ? studioUses : null, ["flows"] = map == "answered" ? calls + reads : null };
        row["summary"] = $"{element}: " + (studio == "answered" ? $"referenced by {(consumers.Count == 0 ? "no module" : string.Join(", ", consumers.Select(c => Text(c, "module"))))}" : $"consumers not read ({studio})")
            + (counted ? $", used in {studioUses} place(s) in them" : "")
            + (map == "answered" ? $"; flows: {calls} call(s), {reads} read(s)" : "; flows: no map") + ".";
        return row;
    }

    // layout <Module>: getFlowLayout of a module open in Service Studio, whole.
    static (JsonObject, int) Layout(Client client, string module, string? flows)
    {
        var result = client.Call("layout", "getFlowLayout", Args(("module", module), ("flows", flows)), next: "oml studio tabs; open it first with oml studio open " + Quote(module) + " (a person approves opening a module)");
        var body = Page.ResultOf(result);
        var o = new JsonObject { ["environment"] = Page.HostOf(result) };
        foreach (var (key, value) in (body as JsonObject) ?? [])
            o[char.ToLowerInvariant(key[0]) + key[1..]] = Lower(value);
        o["next"] = "Positions are the module's own. oml studio's layoutFlows (dryRun) says what a layout would move; width and height are not in the model.";
        return (o, 0);
    }

    // The add-on names fields in PascalCase; oml's answers use camelCase. Empty (null) values are left out, except a null
    // branch target inside an array, which means "leads nowhere".
    static JsonNode? Lower(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Where(p => p.Value is not null).Select(p => KeyValuePair.Create(char.ToLowerInvariant(p.Key[0]) + p.Key[1..], Lower(p.Value)))),
        JsonArray array => new JsonArray(array.Select(Lower).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };
}
