using System.Text.Json.Nodes;
using OmlCli.Map;

namespace OmlCli.Studio;

// `oml studio uses <Element>[,<Element>...]`: references and uses of a public element in one answer. Two halves that
// exist apart: oml studio's environment-wide consumers (getElementConsumers, with countUsages: the modules whose
// published version references the element, and how many places in each use it, as Find Usages in all Modules counts)
// and oml map's uses (the flows that call or read it, including the producer's own, from the map oml map build wrote).
// Together they are the input for a safe delete and for moving an element to a core module. Without Service Studio the
// map half answers alone and says the consumer half needs Studio. An extension's elements are not covered: the answer
// says so. The map half covers the producer's own uses only when the map holds the producer and records every use of
// the element's kind (actions: calls, functions in flows and in screen and block expressions, properties that name
// them, JavaScript and timers); a block, structure, entity, theme or script is notCovered, and so is an action whose
// uses the model could not give, so such an element is never called safe to delete. An ambiguous name (no producer) is
// never more than unknown. `oml studio layout <Module> [--flows <path>,...]`: where every node and comment of an open
// module's logic flows sits.
static partial class StudioBridge
{
    // The text of the add-on's refusal for an extension element (studio/src/Studio.ElementConsumers.cs): reported as
    // "notCovered".
    const string ExtensionMark = "comes from an extension";

    static (JsonObject, int) Uses(
        string list, string? producer, string? kind, string? project, bool count, bool refresh)
    {
        var entries =
            list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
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
        // What would turn the unknown rows into answers, in the order first met, each once.
        var steps = new List<string>();
        // Every map's modules, read once for all the rows (only when a row has no --project and needs them).
        MapCommand.Holdings? holdings = null;
        MapCommand.Holdings Holdings() => holdings ??= MapCommand.ReadHoldings();
        try
        {
            foreach (var entry in entries)
            {
                // "Producer.Element" or "Producer:Element" names the producing module; --producer names it for the
                // rest.
                var split = entry.IndexOfAny(['.', ':']);
                var (owner, element) = split > 0 ? (entry[..split], entry[(split + 1)..]) : (producer, entry);
                rows.Add(UsesRow(client, needsStudio, owner, element, kind, project, count, canCount, steps, Holdings));
            }
        }
        finally { client?.Dispose(); }

        var o = new JsonObject();
        if (host is not null) o["environment"] = host;
        // The map the flows' half came from, once for the answer when every row has the same (each row names its own
        // too).
        if (rows.Select(r => Text(r, "mapProject")).Distinct().ToList() is [{ Length: > 0 } mapProject])
            o["mapProject"] = mapProject;
        o["elements"] = new JsonArray(rows.ToArray());
        var unknown = rows.Count(r => Text(r, "verdict") == "unknown");
        o["total"] = rows.Count;
        o["unknown"] = unknown;
        o["note"] =
            "referencedBy: modules whose published version references the element (oml studio), with usages: the places in each that use it. usedIn: flows "
            + "that call or read it (oml map), the producer's own included. Both are needed to call an element unused: safeToDelete is true only then; "
            + "false when something uses it; null when a half is missing, out of date or not covered, or the name matches several producers. "
            + "studio: private when Service Studio finds no public element of that name and the map's copy of the producer defines it as an entity, structure or action not marked public (an action's definedIn public is null): no other module can reference it, so the map half decides. "
            + "The map doesn't record public for other kinds (a process, or a structure in a map an older oml built): studio stays notFound, the verdict unknown, and the step is Find Usages. "
            + "--kind is checked against the kinds the map defines the element with: another kind is unknown, and the reason names the kind it has. "
            + "map: answered (the map holds the producer and tracks every use of this kind), notCovered (the map does not track this kind's uses), "
            + "notMapped (the map does not hold the producer or the element, its copy of the producer could not be read, or is older than the environment's latest or of unknown version), "
            + "ambiguous (no producer named and several hold the name; or no --project and several maps hold the producer, or a map could not be read whole: then uses found still make it inUse, but it is never safeToDelete), none (no map). "
            + "mapProject: the map that gave usedIn (--project, else the folder's .oml/map.json, else the only map).";
        o["next"] = unknown > 0
            ? $"For the row(s) with verdict unknown: {string.Join("; ", steps)}."
            : "Move or delete the element only in Service Studio or with oml apply; every module in referencedBy and usedIn changes with it, and a publish is a person's.";
        return (o, unknown > 0 ? 1 : 0);
    }

    // Element kinds whose every use inside a module the map records (schema 5): actions are used by call nodes, as
    // functions in expressions (in flows, and on screens and blocks: an Expression widget, Visible, a style class, a
    // block's argument), by properties that name them (system events, handlers), by JavaScript $actions and by timers,
    // all in the map; an action whose referers the model could not give is listed as unread and is notCovered. Any
    // other kind (a block's instances, a structure or entity as a type, screen aggregates, a theme, a script) is used
    // in places the map does not hold.
    static readonly HashSet<string> MapCoveredKinds =
        new(["Action", "ServerAction", "ClientAction", "ServiceAction"], StringComparer.OrdinalIgnoreCase);

    static string NormalKind(string kind)
    {
        var k = kind.Trim();
        if (k.StartsWith("Reference", StringComparison.Ordinal) && k.Length > "Reference".Length)
            k = k["Reference".Length..];
        if (k.Length > 10 && k[0] == 'I' && char.IsUpper(k[1]) && k.EndsWith("Signature", StringComparison.Ordinal))
            k = k[1..^"Signature".Length];
        return k;
    }

    // The uses of a kind the map does not record, for the reason.
    static string UntrackedUses(string kind) => kind.ToLowerInvariant() switch
    {
        "webblock" or "block" or "mobileblock" => "its instances on screens and blocks",
        "structure" => "variables, parameters, attributes and lists typed with it",
        "entity" or "serverentity" or "staticentity" or "localentity"
            or "cliententity" => "screen and block aggregates, its entity actions, and the variables, parameters and attributes typed with it",
        "theme" => "the module's default theme and the screens, blocks and themes based on it",
        "script" => "the screens, blocks and themes that require it",
        "image" => "images and expressions on screens and blocks",
        "role" => "role checks of screens and its Check, Grant and Revoke actions",
        _ => "every use that is not a flow call",
    };

    static void Step(List<string> steps, string step) { if (!steps.Contains(step)) steps.Add(step); }

    // "a Structure", "an Entity": the article for a kind's name.
    static string An(string word) => (word.Length > 0 && "AEIOUaeiou".Contains(word[0]) ? "an " : "a ") + word;

    // Whether --kind names this kind: the same kind, or the general one of it (Action: ServerAction, ClientAction,
    // ServiceAction; Entity: StaticEntity; Block: WebBlock), either way round.
    static bool KindMatches(string asked, string defined)
    {
        var (a, d) = (NormalKind(asked), NormalKind(defined));
        return a.Length == 0 || d.Length == 0 || a.Equals(d, StringComparison.OrdinalIgnoreCase)
            || d.EndsWith(a, StringComparison.OrdinalIgnoreCase) || a.EndsWith(d, StringComparison.OrdinalIgnoreCase);
    }

    // Whether the map's copy of the producer is its latest version in the environment: null when it is, else why not
    // and the step. Its version comes from the oml-studio.json manifest of the map's input folder (oml studio pull
    // --app or --all), the latest from the module list. A version that cannot be read on either side is not taken as
    // current.
    static (string Reason, string Step)? OutOfDateCopy(
        Client client, string producer, string element, JsonNode? mapAnswer)
    {
        var copy = Prop(mapAnswer, "producerCopy");
        if (copy is null) return null;   // a map that does not hold the producer: notMapped already
        var (file, version, folder) = (Text(copy, "file"), Int(Prop(copy, "version")), Text(copy, "pulledInto"));
        var project = Text(mapAnswer, "project");
        // Fetched now: the list oml studio keeps can be minutes old and miss a version published since.
        var (row, read) = FindModuleRow(client, producer, fresh: true);
        var latest = Int(Prop(row, "Version"));
        var app = Text(row, "ApplicationName") is { Length: > 0 } a ? Quote(a) : "<App>";
        var pull = folder.Length > 0
            ? $"pull the current {producer} into the map's input folder (oml studio pull --app {app} --version latest --out {Quote(folder)}) and run oml map build {project} again"
            : $"pull {producer}'s application into a folder (oml studio pull --app {app} --version latest --out <folder>: it records each module's version) and run oml map build {project} --in <folder>";
        if (version is null)
            return (
                $"The map cannot tell which version of {producer} its copy is ({file} is not in an oml-studio.json manifest with these bytes; oml studio pull --app or --all writes one), so {element}'s uses inside {producer} may have changed since.",
                pull);
        if (latest is null)
            return (row is not null
                ? $"The environment's module list gives no version for {producer}, so whether the map's copy (version {version}) is current is unknown."
                : read
                    ? $"The environment lists no module {producer}, so whether the map's copy (version {version}) is current is unknown."
                : $"The module list could not be read, so whether the map's copy of {producer} (version {version}) is current is unknown.",
                row is not null
                    ? $"check {producer}'s versions with oml studio versions {Quote(producer)}, then run the same oml studio uses again"
                : read ? $"check the producer's name with oml studio modules --filter {Quote(producer)}"
                    : "run the same oml studio uses again");
        return version < latest
            ? (
                $"The map's copy of {producer} is version {version}; the environment's latest is {latest}, so {element}'s uses inside {producer} may have changed since.",
                pull)
            : null;
    }
}
