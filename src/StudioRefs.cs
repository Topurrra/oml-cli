using System.Text.Json.Nodes;
using OmlCli.Map;

namespace OmlCli;

// `oml studio uses <Element>[,<Element>...]`: references and uses of a public element in one answer. Two halves that
// exist apart: oml studio's environment-wide consumers (getElementConsumers, with countUsages: the modules whose published
// version references the element, and how many places in each use it, as Find Usages in all Modules counts) and oml map's
// uses (the flows that call or read it, including the producer's own, from the map oml map build wrote). Together they are
// the input for a safe delete and for moving an element to a core module. Without Service Studio the map half answers
// alone and says the consumer half needs Studio. An extension's elements are not covered: the answer says so. The map
// half covers the producer's own uses only when the map holds the producer and records every use of the element's kind
// (actions: calls, functions in flows and in screen and block expressions, properties that name them, JavaScript and
// timers); a block, structure, entity, theme or script is notCovered, and so is an action whose uses the model could not
// give, so such an element is never called safe to delete. An ambiguous name (no producer) is never more than unknown.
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
        // What would turn the unknown rows into answers, in the order first met, each once.
        var steps = new List<string>();
        // Every map's modules, read once for all the rows (only when a row has no --project and needs them).
        MapCommand.Holdings? holdings = null;
        MapCommand.Holdings Holdings() => holdings ??= MapCommand.ReadHoldings();
        try
        {
            foreach (var entry in entries)
            {
                // "Producer.Element" or "Producer:Element" names the producing module; --producer names it for the rest.
                var split = entry.IndexOfAny(['.', ':']);
                var (owner, element) = split > 0 ? (entry[..split], entry[(split + 1)..]) : (producer, entry);
                rows.Add(UsesRow(client, needsStudio, owner, element, kind, project, count, canCount, steps, Holdings));
            }
        }
        finally { client?.Dispose(); }

        var o = new JsonObject();
        if (host is not null) o["environment"] = host;
        // The map the flows' half came from, once for the answer when every row has the same (each row names its own too).
        if (rows.Select(r => Text(r, "mapProject")).Distinct().ToList() is [{ Length: > 0 } mapProject]) o["mapProject"] = mapProject;
        o["elements"] = new JsonArray(rows.ToArray());
        var unknown = rows.Count(r => Text(r, "verdict") == "unknown");
        o["total"] = rows.Count;
        o["unknown"] = unknown;
        o["note"] = "referencedBy: modules whose published version references the element (oml studio), with usages: the places in each that use it. usedIn: flows "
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
    // all in the map; an action whose referers the model could not give is listed as unread and is notCovered. Any other
    // kind (a block's instances, a structure or entity as a type, screen aggregates, a theme, a script) is used in places
    // the map does not hold.
    static readonly HashSet<string> MapCoveredKinds = new(["Action", "ServerAction", "ClientAction", "ServiceAction"], StringComparer.OrdinalIgnoreCase);

    static string NormalKind(string kind)
    {
        var k = kind.Trim();
        if (k.StartsWith("Reference", StringComparison.Ordinal) && k.Length > "Reference".Length) k = k["Reference".Length..];
        if (k.Length > 10 && k[0] == 'I' && char.IsUpper(k[1]) && k.EndsWith("Signature", StringComparison.Ordinal)) k = k[1..^"Signature".Length];
        return k;
    }

    // The uses of a kind the map does not record, for the reason.
    static string UntrackedUses(string kind) => kind.ToLowerInvariant() switch
    {
        "webblock" or "block" or "mobileblock" => "its instances on screens and blocks",
        "structure" => "variables, parameters, attributes and lists typed with it",
        "entity" or "serverentity" or "staticentity" or "localentity" or "cliententity" => "screen and block aggregates, its entity actions, and the variables, parameters and attributes typed with it",
        "theme" => "the module's default theme and the screens, blocks and themes based on it",
        "script" => "the screens, blocks and themes that require it",
        "image" => "images and expressions on screens and blocks",
        "role" => "role checks of screens and its Check, Grant and Revoke actions",
        _ => "every use that is not a flow call",
    };

    static void Step(List<string> steps, string step) { if (!steps.Contains(step)) steps.Add(step); }

    // "a Structure", "an Entity": the article for a kind's name.
    static string An(string word) => (word.Length > 0 && "AEIOUaeiou".Contains(word[0]) ? "an " : "a ") + word;

    // Whether --kind names this kind: the same kind, or the general one of it (Action: ServerAction, ClientAction, ServiceAction;
    // Entity: StaticEntity; Block: WebBlock), either way round.
    static bool KindMatches(string asked, string defined)
    {
        var (a, d) = (NormalKind(asked), NormalKind(defined));
        return a.Length == 0 || d.Length == 0 || a.Equals(d, StringComparison.OrdinalIgnoreCase)
            || d.EndsWith(a, StringComparison.OrdinalIgnoreCase) || a.EndsWith(d, StringComparison.OrdinalIgnoreCase);
    }

    static JsonNode UsesRow(Client? client, string? needsStudio, string? owner, string element, string? kind, string? project, bool wantCount, bool canCount, List<string> steps, Func<MapCommand.Holdings> readMaps)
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
        int? consumersKept = null;   // seconds old: an empty consumer list oml studio kept and could not fetch again
        string? kindNote = null;     // --kind Action asked again without the kind: why
        if (client is null)
        {
            (studio, studioReason) = ("needsStudio", needsStudio + " The consumers of an element come from Service Studio; the map half below is what the flows say.");
        }
        else
        {
            JsonNode? Ask(string? askKind)
            {
                var a = Args(("element", element), ("producer", owner), ("kind", askKind));
                if (canCount) a["countUsages"] = true;
                var answer = Page.ResultOf(client.CallUntilDone("uses", "getElementConsumers", a, "Counting usages"));
                // An empty list oml studio kept (CacheAgeSeconds above 0) may predate a consumer published since, and an empty
                // list is what can make the element safe to delete: asked again, fetched now. A list with consumers is not
                // safe either way, so it is not fetched again.
                if (Int(Prop(answer, "CacheAgeSeconds")) is > 0 && Page.Of(answer).Items.Length == 0 && !a.ContainsKey("refresh") && client.Takes("getElementConsumers", "refresh"))
                {
                    var again = Args(("element", element), ("producer", owner), ("kind", askKind), ("refresh", true));
                    if (canCount) again["countUsages"] = true;
                    answer = Page.ResultOf(client.CallUntilDone("uses", "getElementConsumers", again, "Counting usages"));
                }
                return answer;
            }
            try
            {
                // --kind in Service Studio's words: its kind Action is a server action (oml's ServerAction). oml takes --kind Action for
                // any action, as the map half does: a ClientAction or ServiceAction Service Studio does not find as Action is asked
                // for again without the kind, and the row says so (Studio's notFound and the map's inUse used to sit side by side).
                var studioKind = kind is not null && NormalKind(kind).Equals("ServerAction", StringComparison.OrdinalIgnoreCase) ? "Action" : kind;
                JsonNode? result;
                try { result = Ask(studioKind); }
                catch (BridgeError e) when (kind is not null && NormalKind(kind).Equals("Action", StringComparison.OrdinalIgnoreCase)
                    && e.Message.StartsWith("No module exposes a public element named", StringComparison.Ordinal))
                {
                    var any = Ask(null);
                    var foundKind = Text(any, "Element") is { Length: > 0 } said && System.Text.RegularExpressions.Regex.Match(said, @"\(([^()]+)\) in .+$") is { Success: true } km ? km.Groups[1].Value : "";
                    if (foundKind.Length == 0 || !KindMatches("Action", foundKind)) throw;
                    result = any;
                    kindNote = $"Service Studio's kind Action means a server action, and {element} is {An(foundKind)} there, so it was asked without --kind (oml takes --kind Action for any action, as the map half does).";
                }
                if (Int(Prop(result, "CacheAgeSeconds")) is > 0 && Page.Of(result).Items.Length == 0) consumersKept = Int(Prop(result, "CacheAgeSeconds"));
                studio = "answered";
                counted = canCount && Prop(result, "Searched") is not null;
                if (Text(result, "Element") is { Length: > 0 } described) row["described"] = described;
                foreach (var c in Page.Of(result).Items.OfType<JsonObject>())
                    consumers.Add(Row(("module", Text(c, "Name")), ("application", Text(c, "Application")), ("usages", counted ? Int(Prop(c, "Usages")) : null)));
                foreach (var u in (Prop(result, "Unchecked") as JsonArray)?.OfType<JsonObject>() ?? [])
                    unchecked_.Add(Row(("module", Text(u, "Name")), ("reason", Text(u, "Reason"))));
                if (!wantCount) studioReason = "Not counted (--no-count): these are references from published versions, not uses.";
                else if (!canCount) studioReason = "Not counted: the running oml studio is older than this oml and cannot count usages; these are references, not uses.";
                if (kindNote is not null) studioReason = studioReason is null ? kindNote : kindNote + " " + studioReason;
            }
            catch (BridgeError e)
            {
                (studio, studioReason) = e.NotRunning ? ("needsStudio", e.Message)
                    : e.MissingTool is not null ? ("failed", e.Message)
                    : e.Message.Contains(ExtensionMark, StringComparison.Ordinal) ? ("notCovered", e.Message)
                    : e.Message.Contains("public elements match", StringComparison.Ordinal) ? ("ambiguous", e.Message)
                    : e.Message.StartsWith("No module exposes a public element named", StringComparison.Ordinal) ? ("notFound", e.Message)
                    : ("failed", e.Message);
            }
        }

        // The producer and kind Service Studio found: "Name (Kind) in Producer".
        string? describedKind = null, describedProducer = null;
        if (Text(row, "described") is { Length: > 0 } text && System.Text.RegularExpressions.Regex.Match(text, @"\(([^()]+)\) in (.+)$") is { Success: true } d)
            (describedKind, describedProducer) = (d.Groups[1].Value, d.Groups[2].Value.Trim());
        // The producer the map half asks about: the one named, else the one Service Studio found. An ambiguous name stays
        // without one: the map's same-named elements may be another producer's.
        var resolved = owner ?? (studio == "answered" ? describedProducer : null);
        if (owner is null && resolved is not null) row["producer"] = resolved;

        // ---- the flow half: oml map ----
        // A public element: calls to screen actions of the same name are not its uses (exact).
        var (mapAnswer, mapProblem) = MapCommand.UsesFor(project, resolved is null ? element : resolved + "." + element, exact: true);
        static List<string> DefinedModules(JsonNode? answer) => (Prop(answer, "definedIn") as JsonArray)?.OfType<JsonObject>().Select(x => Text(x, "module"))
            .Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        // No producer from the name or Service Studio (not running, or the search failed): the map names it when only one
        // of its modules holds the element. Never for an ambiguous name (Service Studio found several producers), nor when
        // Service Studio answered without naming one: the map's element may be another module's than the one it answered for.
        if (mapAnswer is not null && resolved is null && studio is not ("ambiguous" or "answered") && DefinedModules(mapAnswer) is [var only])
        {
            resolved = only;
            row["producer"] = only;
            (mapAnswer, mapProblem) = MapCommand.UsesFor(project, only + "." + element, exact: true);
        }
        var holdsProducer = Prop(mapAnswer, "producerMapped") is JsonValue privateMapped && privateMapped.TryGetValue<bool>(out var mapped) && mapped;
        // No --project, and more than one map holds the producer: which map answers is not the person's choice but the folder's
        // last build, so the map half is ambiguous until --project names one (the same command gave safeToDelete true from one map
        // and unknown from another). A map whose files could not be read may hold it too, so it counts the same. The doubt is
        // only about calling the element unused: uses the answering map shows are real uses (inUse stands).
        var holdings = project is null && resolved is not null && mapAnswer is not null ? readMaps() : null;
        var mapsHolding = holdings?.Holding(resolved!) ?? [];
        var acrossMaps = mapsHolding.Count > 1 ? mapsHolding : null;
        var unreadMaps = holdings?.UnreadMaps(Text(mapAnswer, "project")) ?? [];
        var mapsInDoubt = acrossMaps is not null || unreadMaps.Count > 0;
        var unreadWhy = unreadMaps.Count == 0 ? null
            : $"{(unreadMaps.Count == 1 ? "the map" : "the maps")} {string.Join(", ", unreadMaps)} could not be read whole ("
                + string.Join("; ", holdings!.Unreadable.Where(u => unreadMaps.Contains(u.Map, StringComparer.OrdinalIgnoreCase)).Select(u => u.Problem))
                + $"), so whether {(unreadMaps.Count == 1 ? "it holds" : "they hold")} {resolved} too is not known";
        var anotherMapMay = $"this folder's map ({Text(mapAnswer, "project")}) gave usedIn below, "
            + "but another map may say otherwise (uses it shows count; no use found is not proof). Pass --project <name> to say which map answers.";
        // The producer's file is an input of the map that could not be read (a module OutSystems protects, say): no pull fixes that.
        var unreadableCopy = Prop(mapAnswer, "producerUnreadable");
        // --project names a map that does not exist: fixing the name comes first (the maps are in mapNote).
        var unknownProject = project is not null && mapAnswer is null && mapProblem is not null && mapProblem.StartsWith("No map named", StringComparison.Ordinal);
        List<JsonObject> ownRows = resolved is null ? [] : (Prop(mapAnswer, "definedIn") as JsonArray)?.OfType<JsonObject>().Where(x => Text(x, "module").Equals(resolved, StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
        // --kind against the kinds the map's copy of the producer defines the element with: none of them is that kind, so the
        // map's calls and reads are another element's (an action named like the entity asked about), and Service Studio, which
        // filters by kind, finds none. Unknown, and the reason names the kind it has. When Service Studio answered, it found an
        // element of that kind, and its answer stands.
        string? kindMismatch = null, realKind = null;
        if (kind is not null && studio != "answered" && ownRows.Count > 0 && !ownRows.Any(x => KindMatches(kind, Text(x, "kind"))))
        {
            var has = ownRows.Select(x => Text(x, "kind")).Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            realKind = has.FirstOrDefault() ?? "<Kind>";
            kindMismatch = $"{element} in {resolved} is {An(string.Join(" or ", has))}, not {An(kind)}";
        }
        // Service Studio found no public element of that name, and the map's copy of the producer defines it without marking it
        // public: it is private to the producer, so no other module can reference it and the consumer half is complete with none.
        // Only for the kinds the map writes public for (an entity, a structure; an action, whose public is true or null): a process's
        // is never written (nor a structure's in a map an older oml built), so a public one Service Studio did not find would be
        // called private. The map half decides
        // (its own uses; for a kind the map does not track, they stay unknown), and the step is never to search for the name,
        // which finds public elements only.
        static bool PublicTrue(JsonObject x) => Prop(x, "public") is JsonValue pv && pv.TryGetValue<bool>(out var isPublic) && isPublic;
        var notFoundInMap = studio == "notFound" && kindMismatch is null && resolved is not null && mapAnswer is not null && holdsProducer && ownRows.Count > 0 && !ownRows.Any(PublicTrue);
        // The map's copy defines it only with kinds whose public it doesn't record: whether it is public is unknown here.
        string? publicUnrecorded = null;
        if (notFoundInMap && ownRows.Any(x => !x.ContainsKey("public")))
        {
            var ownKinds = ownRows.Select(x => Text(x, "kind")).Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            publicUnrecorded = string.Join(" or ", ownKinds);
            studioReason = $"Service Studio finds no public {element} in {resolved}, and the map's copy of {resolved} defines it as {An(publicUnrecorded)}, a kind whose public setting the map doesn't record: "
                + $"whether another module can reference it is not known here (if it is not public, none can). Find Usages on {element} in {resolved} in Service Studio shows its uses and whether it is public.";
        }
        if (notFoundInMap && publicUnrecorded is null)
        {
            studio = "private";
            var ownKinds = ownRows.Select(x => Text(x, "kind")).Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var untracked = ownKinds.Where(k => !MapCoveredKinds.Contains(NormalKind(k))).ToList();
            studioReason = $"{element} is not public in {resolved} (Service Studio finds no public {element} there, and the map's copy of {resolved} defines it as {An(string.Join(" or ", ownKinds))} not marked public): "
                + "no other module can reference it, so it has no consumers; Service Studio's consumer search covers public elements only. "
                + (untracked.Count == 0 ? $"Its uses inside {resolved} are the map's (usedIn)."
                    : $"Its uses inside {resolved} ({string.Join("; ", untracked.Select(k => UntrackedUses(NormalKind(k))).Distinct())}) are not in the map: Find Usages in Service Studio shows them.");
        }
        // A producer named that the map holds, whose copy defines nothing by that name, while another module of the map does: the
        // element is that module's (a private one Service Studio cannot find, or a producer mixed up). Said, with the uses call on
        // that module, instead of "its kind is unknown" or "the copy is older" (and a pull of a module that never had it).
        string? elsewhere = null;
        var elsewhereModules = new List<string>();
        if (owner is not null && resolved is not null && studio != "answered" && holdsProducer && ownRows.Count == 0
            && !(Prop(mapAnswer, "producerHas") is JsonValue ownHas && ownHas.TryGetValue<bool>(out var copyHas) && copyHas))
        {
            var (bare, _) = MapCommand.UsesFor(project, element, exact: true);
            var rows = (Prop(bare, "definedIn") as JsonArray)?.OfType<JsonObject>().Where(x => !Text(x, "module").Equals(resolved, StringComparison.OrdinalIgnoreCase) && Text(x, "module").Length > 0).ToList() ?? [];
            if (kind is not null && rows.Any(x => KindMatches(kind, Text(x, "kind")))) rows = rows.Where(x => KindMatches(kind, Text(x, "kind"))).ToList();
            if (rows.Count > 0)
            {
                elsewhereModules = rows.Select(x => Text(x, "module")).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                static string Visibility(JsonObject x) => Prop(x, "public") is JsonValue v && v.TryGetValue<bool>(out var p)
                    ? (p ? ", public" : ", not public")
                    : MapCoveredKinds.Contains(NormalKind(Text(x, "kind"))) ? ", not public" : "";
                elsewhere = $"The map's copy of {resolved} has no {element}; the map defines it in "
                    + string.Join(", ", rows.GroupBy(x => Text(x, "module"), StringComparer.OrdinalIgnoreCase).Select(g => $"{g.Key} ({string.Join(" or ", g.Select(x => Text(x, "kind") + Visibility(x)).Distinct())})"))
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
        // The kinds the element has, from Service Studio, --kind and the map: the map covers it only when it records every
        // use of each.
        var kinds = new List<string>();
        foreach (var k in new[] { describedKind, kindMismatch is null ? kind : null }.Concat((Prop(mapAnswer, "definedIn") as JsonArray)?.OfType<JsonObject>().Select(x => Text(x, "kind")) ?? []))
            if (k is { Length: > 0 } && NormalKind(k) is var normal && !kinds.Contains(normal, StringComparer.OrdinalIgnoreCase)) kinds.Add(normal);
        if (mapAnswer is null) map = "none";
        else
        {
            static string ModuleOf(string flow) => flow.Contains('/') ? flow[..flow.IndexOf('/')] : flow;
            // Another kind's element of that name (kindMismatch): its calls and reads are not this element's uses.
            List<JsonObject> callRows = kindMismatch is not null ? [] : (Prop(mapAnswer, "calledBy") as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            List<string> readRows = kindMismatch is not null ? [] : (Prop(mapAnswer, "readBy") as JsonArray)?.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList() ?? [];
            List<JsonObject> timerRows = kindMismatch is not null ? [] : (Prop(mapAnswer, "startedBy") as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            calls = callRows.Count + timerRows.Count;
            // Uses outside the flows (screen and block expressions, properties; the map marks them outside): counted with the
            // calls, and said apart. A flow node that names the action is a reference inside a flow, not one of them.
            others = callRows.Count(c => Prop(c, "outside") is JsonValue flag && flag.TryGetValue<bool>(out var isOutside) && isOutside);
            reads = readRows.Count;
            var modules = callRows.Select(c => ModuleOf(Text(c, "flow"))).Concat(readRows.Select(ModuleOf)).Concat(timerRows.Select(t => Text(t, "module")))
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
            foreach (var module in modules)
            {
                var mine = callRows.Where(c => ModuleOf(Text(c, "flow")).Equals(module, StringComparison.OrdinalIgnoreCase)).ToList();
                var myReads = readRows.Where(f => ModuleOf(f).Equals(module, StringComparison.OrdinalIgnoreCase)).ToList();
                var myTimers = timerRows.Where(t => Text(t, "module").Equals(module, StringComparison.OrdinalIgnoreCase)).ToList();
                usedIn.Add(Row(("module", module), ("application", mine.Select(c => Text(c, "application")).FirstOrDefault(s => s.Length > 0)), ("calls", mine.Count + myTimers.Count), ("reads", myReads.Count),
                    ("flows", new JsonArray(mine.Select(c => (JsonNode)JsonValue.Create(Text(c, "flow") + (Text(c, "node") is { Length: > 0 } n ? " (" + n + ")" : ""))!)
                        .Concat(myReads.Select(f => (JsonNode)JsonValue.Create(f + " (reads)")!))
                        .Concat(myTimers.Select(t => (JsonNode)JsonValue.Create($"timer {Text(t, "timer")} (runs it)")!)).ToArray()))));
            }
            if (Prop(mapAnswer, "definedIn") is JsonArray defined && defined.Count > 0) row["definedIn"] = defined.DeepClone();

            var producerMapped = Prop(mapAnswer, "producerMapped") is JsonValue pm && pm.TryGetValue<bool>(out var isMapped) && isMapped;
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
                    ? ("ambiguous", $"No producer named, and {(holders.Count > 1 ? $"the map holds {element} in {string.Join(", ", holders)}" : "Service Studio found several producers")}: the flows below are those of every element named {element}, which may not be the one you mean.")
                    : studio == "answered"
                    ? ("notMapped", $"Service Studio answered without naming {element}'s producer, so the map cannot say which module's {element} it is"
                        + (holders.Count == 1 ? $" (the map holds one in {holders[0]}, which may be another element)" : "") + $"; the flows below are those of every element named {element}.")
                    : ("notMapped", $"The map holds no element named {element} (" + (Text(mapAnswer, "hint") is { Length: > 0 } hint ? hint : "nothing defines it") + "), so it cannot say whose it is or which uses it has.");
            }
            else if (!producerMapped && unreadableCopy is not null)
                (map, mapReason) = ("notMapped", $"The map's copy of {resolved} ({Text(unreadableCopy, "file")}) could not be read when the map was built ({Text(unreadableCopy, "reason")}), "
                    + $"so {element}'s uses inside {resolved} cannot be mapped; the calls and reads below are from the modules the map holds. Find Usages in Service Studio shows the rest.");
            else if (!producerMapped)
                (map, mapReason) = ("notMapped", $"The map has no module {resolved}, so {element}'s uses inside {resolved} are unknown; the calls and reads below are from the modules the map holds.");
            else if (kindMismatch is not null)
                (map, mapReason) = ("notMapped", $"{kindMismatch}, so the map's calls and reads of that {realKind} are not counted here; drop --kind, or pass --kind {realKind}.");
            else if (elsewhere is not null)
                (map, mapReason) = ("notMapped", elsewhere);
            else if (kinds.Count == 0)
                (map, mapReason) = ("notCovered", $"The map holds no flow named {element} in {resolved} and its kind is unknown (Service Studio did not say, and no --kind), so the map cannot say whether it records every use.");
            else if (uncovered.Count > 0)
                (map, mapReason) = ("notCovered", $"The map records calls, functions in expressions, properties that name an action, entity reads in flows and timers only; uses of {An(string.Join(" or ", uncovered))} inside {resolved} ({string.Join("; ", uncovered.Select(UntrackedUses).Distinct())}) are not in it.");
            else if ((Prop(mapAnswer, "usesUnread") as JsonArray)?.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList() is { Count: > 0 } unread)
                (map, mapReason) = ("notCovered", $"The map could not read who uses {element} in {string.Join(", ", unread)} (the model did not give its referers when the map was built), so its uses there are unknown.");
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
            // The copy must be the producer's current version: one pulled before a screen began to use the element holds the
            // element but not that use, and Service Studio counts only the consumers. Checked when Service Studio answered.
            else if (studio is "answered" or "private" && client is not null && OutOfDateCopy(client, resolved, element, mapAnswer) is { } old)
                (map, mapReason, copyStep) = ("notMapped", old.Reason, old.Step);
            else map = "answered";
            // A map that could not be read whole may hold the producer too: it turns only an answer into "ambiguous" (no use found
            // is not proof then). Any other status keeps its own reason and step, which come first; the unreadable maps are added to
            // mapNote (they turned every row ambiguous, hiding steps such as --kind, a pull or Find Usages behind --project).
            if (unreadWhy is not null && acrossMaps is null)
            {
                if (map == "answered") (map, mapReason) = ("ambiguous", $"No --project, and {unreadWhy}: {anotherMapMay}");
                else mapReason = (mapReason is null ? "" : mapReason.TrimEnd() + " ") + $"Also, with no --project: {unreadWhy}.";
            }
        }

        // ---- the verdict ----
        var studioUses = consumers.Sum(c => Int(Prop(c, "usages")) ?? 0);
        var staleMap = mapAnswer is not null && Prop(mapAnswer, "stale") is not null;
        // An ambiguous name: neither half is about one element, so no verdict but unknown. Several maps (no --project) are no
        // ambiguous name: the element is one, so the uses the answering map shows stand; only "unused" (complete) needs one map.
        var unresolvedName = studio == "ambiguous" || (map == "ambiguous" && !mapsInDoubt);
        var inUse = !unresolvedName && (studioUses > 0 || calls + reads > 0);
        // References that were not counted may be uses; with no reference there is nothing to count.
        var uncountedRefs = studio == "answered" && !counted && consumers.Count > 0;
        // A private element: no consumer can exist, so the consumer half is complete with none.
        var studioComplete = studio == "private" || studio == "answered" && !uncountedRefs && unchecked_.Count == 0 && consumersKept is null;
        var complete = !unresolvedName && studioComplete && map == "answered" && !staleMap;
        string verdict;
        bool? safe;
        string reason;
        if (inUse)
        {
            (verdict, safe) = ("inUse", false);
            reason = $"Used: {(studioUses > 0 ? $"{studioUses} place(s) in {consumers.Count(c => (Int(Prop(c, "usages")) ?? 0) > 0)} consuming module(s)" : counted ? "no usage counted in the consumers" : "usages in the consumers not counted")}"
                + (calls + reads > 0 ? $"; {calls} call(s){(others > 0 ? $" ({others} outside the flows: screen or block expressions, properties)" : "")} and {reads} read(s) in {usedIn.Count} module(s) in the map" : "") + ".";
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
            var missing = new List<string>();
            var who = resolved ?? owner;
            if (studio == "ambiguous")
            {
                missing.Add(owner is null ? $"the name matches several producers, so whose {element} is meant is unknown: pass --producer <Module>" : $"{owner} has several public elements named {element}: pass --kind <Kind>");
                Step(steps, owner is null ? "pass --producer <Module> for a name several producers have" : "pass --kind <Kind> when one producer has several elements of that name");
            }
            else if (map == "ambiguous" && mapsInDoubt)
            {
                if (acrossMaps is not null)
                {
                    missing.Add($"no --project, and the maps {string.Join(", ", acrossMaps)} each hold {resolved}, so which map's flows count is not known: pass --project <name>");
                    Step(steps, $"pass --project <name> to say which map answers (maps that hold {resolved}: {string.Join(", ", acrossMaps)})");
                }
                if (unreadMaps.Count > 0)
                {
                    missing.Add($"no --project, and {string.Join(", ", unreadMaps)} could not be read whole, so whether another map holds {resolved} is not known: pass --project <name> (see mapNote)");
                    Step(steps, $"pass --project <name> to say which map answers (maps that could not be read whole: {string.Join(", ", unreadMaps)})");
                }
            }
            else if (map == "ambiguous")
            {
                missing.Add($"the map holds {element} in several modules and Service Studio did not say which is meant: pass --producer <Module>");
                Step(steps, "pass --producer <Module> for a name several producers have");
            }
            if (unknownProject)
            {
                // Before any other step: with the right map, a private element is answered (a search finds public elements only).
                var maps = MapCommand.MapNames();
                missing.Add($"there is no map named {project}");
                var fix = $"fix --project: {(maps.Count > 0 ? $"the maps are {string.Join(", ", maps)}" : "there is no map yet (oml map build <project> --in <folder>)")}";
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
                missing.Add($"Service Studio finds no public {element} in {resolved}, and the map doesn't record whether {An(publicUnrecorded)} is public, so whether another module references it is not known");
                Step(steps, $"check {element}'s uses in Service Studio (Find Usages in {resolved}), which also shows whether it is public");
            }
            else if (studio == "notFound" && kindMismatch is null && elsewhere is null)
            {
                missing.Add($"no module exposes a public element named {element}{(owner is null ? "" : " in " + owner)} (uses takes top-level elements only: for a record, attribute or entity action, ask about its entity)");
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
                Step(steps, wantCount ? "close Service Studio and start it again with oml studio start, so oml studio can count usages" : "run it again without --no-count to count the usages");
            }
            if (studio == "answered" && consumersKept is not null)
            {
                missing.Add($"the empty consumer list is one oml studio kept ({consumersKept} s old) and could not fetch again, so a consumer published since may be missing");
                Step(steps, "close Service Studio and start it again with oml studio start, so oml studio can fetch the consumers now");
            }
            if (studio == "answered" && unchecked_.Count > 0)
            {
                missing.Add($"{unchecked_.Count} consumer(s) could not be searched (see unchecked)");
                Step(steps, "run the same oml studio uses again for the consumers that could not be searched (see unchecked)");
            }
            if (map == "none" && !unknownProject)
            {
                missing.Add("no map for the flows (oml map build)");
                Step(steps, "oml map build <project> --in <folder of the .oml files> for the flows");
            }
            else if (kindMismatch is not null)
            {
                missing.Add($"{kindMismatch}: drop --kind, or pass --kind {realKind}");
                Step(steps, $"oml studio uses {Quote(element)} --producer {Quote(resolved!)} --kind {realKind} ({kindMismatch})");
            }
            else if (elsewhere is not null)
            {
                missing.Add($"{element} is not in {resolved}: the map defines it in {string.Join(", ", elsewhereModules)}");
                foreach (var module in elsewhereModules) Step(steps, $"oml studio uses {Quote(element)} --producer {Quote(module)}");
            }
            else if (studio == "notFound" && map is "notMapped" or "notCovered")
            {
                // No such element: what the map lacks about it says nothing more.
            }
            else if (map == "notMapped" && who is null && studio == "answered")
            {
                missing.Add($"Service Studio did not name {element}'s producer, so the map cannot say which module's {element} it is");
                Step(steps, "pass --producer <Module> when Service Studio does not name the producer");
            }
            else if (map == "notMapped" && copyStep is not null)
            {
                missing.Add($"the map's copy of {who} may not be its current version (see mapNote), so its own uses of {element} are unknown");
                Step(steps, copyStep);
            }
            else if (map == "notMapped" && producerLacks && actionsUnlisted)
            {
                missing.Add($"the map's copy of {who} does not list its actions (an older oml built the map), so whether it holds {element}, and its own uses of it, are unknown");
                Step(steps, $"rebuild the map: oml map build {Text(mapAnswer, "project")}");
            }
            else if (map == "notMapped" && producerLacks)
            {
                missing.Add($"the map's copy of {who} has no {element} (it is older), so its own uses of {element} are unknown");
                Step(steps, $"put the current {who}'s .oml in the map's input folder (oml studio pull {Quote(who!)}) and run oml map build {Text(mapAnswer, "project")} again");
            }
            else if (map == "notMapped" && who is not null && unreadableCopy is not null)
            {
                missing.Add($"the map's copy of {who} could not be read (see mapNote), so its own uses of {element} are unknown");
                Step(steps, $"check {element}'s uses inside {who} in Service Studio (Find Usages): oml cannot read {who}'s .oml ({Text(unreadableCopy, "file")}), so pulling it again and rebuilding the map does not help");
            }
            else if (map == "notMapped" && who is not null)
            {
                missing.Add($"the map does not hold {who}, so its own uses of {element} are unknown");
                // An extension has no .oml to put in the map: the studio half's step already says what is left.
                if (studio != "notCovered")
                    Step(steps, $"put {who}'s .oml in the map's input folder (oml studio pull {Quote(who)}) and run oml map build {Text(mapAnswer, "project")} again");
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
                    : notTracked.Count > 0 ? $"the map does not record uses of {An(string.Join(" or ", notTracked))} inside {who} (see mapNote)"
                    : "the map could not read who uses it in some modules (see mapNote)");
                Step(steps, kinds.Count == 0
                    ? studio == "needsStudio" ? "pass --kind <Kind>, or start Service Studio (oml studio start) so it names the element's kind" : "pass --kind <Kind>"
                    : $"check the uses inside {who} in Service Studio (Find Usages), which the map does not record");
            }
            if (map != "none" && staleMap)
            {
                missing.Add("the map is out of date (oml map build)");
                Step(steps, $"rebuild the map: oml map build {Text(mapAnswer, "project")}");
            }
            // "No use found" only when a search ran and nothing it found is still open (an uncounted reference, an
            // unsearched consumer, an ambiguous name).
            var searched = studio == "private" || (studio == "answered" && !uncountedRefs && unchecked_.Count == 0 && consumersKept is null)
                || (studio is "needsStudio" or "notCovered" && map is "answered" or "notCovered" or "notMapped");
            // An element of another kind than --kind, or of another module than --producer: nothing was searched for this one.
            reason = (searched && !unresolvedName && kindMismatch is null && elsewhere is null ? "No use found, but " : "Not known: ") + string.Join("; ", missing) + ".";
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
        if (mapProblem is not null) row["mapNote"] = mapProblem.TrimEnd('.') + ". The flows' half needs an application map.";
        else if (mapReason is not null) row["mapNote"] = mapReason;
        if (mapAnswer is not null && Prop(mapAnswer, "stale") is { } stale) row["mapStale"] = stale.DeepClone();
        row["usedIn"] = new JsonArray(usedIn.Select(u => (JsonNode)u).ToArray());
        // places.flows is a whole count only when the map half answered; otherwise it is the uses found (flowsPartial: there
        // may be more), and null when none was found, never a 0 that reads as "no flow uses it".
        var flowPlaces = map == "answered" || (mapAnswer is not null && (map != "ambiguous" || mapsInDoubt) && calls + reads > 0) ? calls + reads : (int?)null;
        var places = new JsonObject { ["studio"] = counted ? studioUses : null, ["flows"] = flowPlaces };
        if (flowPlaces is not null && map != "answered") places["flowsPartial"] = true;
        row["places"] = places;
        row["summary"] = $"{element}: " + (studio == "private" ? "not public, so referenced by no module" : studio == "answered" ? $"referenced by {(consumers.Count == 0 ? "no module" : string.Join(", ", consumers.Select(c => Text(c, "module"))))}" : $"consumers not read ({studio})")
            + (counted ? $", used in {studioUses} place(s) in them" : "")
            + (map == "none" ? "; flows: no map" : $"; flows: {calls} call(s), {reads} read(s)" + (map == "answered" ? "" : $" (map {map})")) + ".";
        return row;
    }

    // Whether the map's copy of the producer is its latest version in the environment: null when it is, else why not and the
    // step. Its version comes from the oml-studio.json manifest of the map's input folder (oml studio pull --app or --all), the
    // latest from the module list. A version that cannot be read on either side is not taken as current.
    static (string Reason, string Step)? OutOfDateCopy(Client client, string producer, string element, JsonNode? mapAnswer)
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
            return ($"The map cannot tell which version of {producer} its copy is ({file} is not in an oml-studio.json manifest with these bytes; oml studio pull --app or --all writes one), so {element}'s uses inside {producer} may have changed since.", pull);
        if (latest is null)
            return (row is not null ? $"The environment's module list gives no version for {producer}, so whether the map's copy (version {version}) is current is unknown."
                : read ? $"The environment lists no module {producer}, so whether the map's copy (version {version}) is current is unknown."
                : $"The module list could not be read, so whether the map's copy of {producer} (version {version}) is current is unknown.",
                row is not null ? $"check {producer}'s versions with oml studio versions {Quote(producer)}, then run the same oml studio uses again"
                : read ? $"check the producer's name with oml studio modules --filter {Quote(producer)}" : "run the same oml studio uses again");
        return version < latest
            ? ($"The map's copy of {producer} is version {version}; the environment's latest is {latest}, so {element}'s uses inside {producer} may have changed since.", pull)
            : null;
    }

    // layout <Module>: getFlowLayout of a module open in Service Studio, whole.
    static (JsonObject, int) Layout(Client client, string module, string? flows)
    {
        JsonNode? result;
        try { result = client.Call("layout", "getFlowLayout", Args(("module", module), ("flows", flows))); }
        catch (BridgeError e) when (IsNoSuchModule(e))
        {
            // The add-on found no such module in the environment (its NotOpenOrMissing): its message names the host and
            // the close matches, said once; the step is to find the name, never to open it or to drop --flows.
            throw FindNameInstead(e, module);
        }
        catch (BridgeError e) when (!e.NotRunning && e.MissingTool is null && IsNotOpen(e.Message))
        {
            // Not open, or no such module (an older add-on says not open for both): for a module given by name, the
            // environment's module list tells them apart (opening a module that does not exist would cost a person an
            // approval for nothing), as oml studio check does. A key or tabId keeps the add-on's message.
            if (IsPlainName(module) && NoSuchModule(client, module) is { } missing) throw missing;
            // A tabId or key: open takes a module's name, never a tabId or key.
            if (!IsPlainName(module)) throw NotOpenByTabOrKey(e, module, "layout");
            throw new BridgeError(e.Message) { Next = "oml studio tabs; open it first with oml studio open " + Quote(module) + " (a person approves opening a module)" };
        }
        catch (BridgeError e) when (!e.NotRunning && e.MissingTool is null && e.Next is null && flows is not null && e.Message.Contains("has no logic flow", StringComparison.Ordinal))
        {
            // The add-on's refusal of a --flows name ("<Module> has no logic flow X"): no step to open anything. Any other
            // failure (busy, a timeout) keeps its own message. An older add-on named its tool (getFlowLayout): oml's words.
            throw new BridgeError(StudioBridge.UserWords(e.Message)) { Next = "oml studio layout " + Quote(module) + " (without --flows) reads every flow, with each one's path" };
        }
        var body = Page.ResultOf(result);
        // --flows: every name must match a flow, as layoutFlows refuses it. The add-on refuses only when none matches; a name
        // that matches nothing next to one that does is refused here too, never dropped in silence.
        if (flows is not null && UnmatchedFlows(flows, Prop(body, "Flows")) is { Length: > 0 } unmatched)
        {
            string[] every = [];
            try { every = ((Prop(Page.ResultOf(client.Call("layout", "getFlowLayout", Args(("module", module)))), "Flows") as JsonArray) ?? []).Select(f => Text(f, "Path")).Where(p => p.Length > 0).ToArray(); }
            catch (BridgeError e) when (!e.NotRunning) { }
            var shown = ((Prop(body, "Flows") as JsonArray) ?? []).Select(f => Text(f, "Path")).Where(p => p.Length > 0).ToArray();
            var close = unmatched.SelectMany(u => Closest(u.TrimStart('/'), every.Select(p => p.TrimStart('/')))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var name = Text(body, "Module") is { Length: > 0 } real ? real : module;
            throw new BridgeError($"{name} has no logic flow {string.Join(", ", unmatched)} (--flows matched {(shown.Length == 0 ? "nothing else" : string.Join(", ", shown))})."
                + (close.Length > 0 ? $" Closest: {string.Join(", ", close.Select(c => "/" + c))}." : "")
                + " Names are paths or flow names, as each flow's path gives them" + (every.Length > 0 ? $" (\"{every[0]}\")." : shown.Length > 0 ? $" (\"{shown[0]}\")." : "."))
            { Next = "oml studio layout " + Quote(module) + " (without --flows) reads every flow, with each one's path" };
        }
        var o = new JsonObject { ["environment"] = Page.HostOf(result) };
        foreach (var (key, value) in (body as JsonObject) ?? [])
            o[char.ToLowerInvariant(key[0]) + key[1..]] = Lower(value);
        // Said in oml's words: the add-on's sizeNote named its own tool (layoutFlows), and oml has no layout dry run to point at.
        if (o["sizeNote"] is JsonValue size) o["sizeNote"] = StudioBridge.UserWords(size.ToString());
        o["next"] = "Positions are the module's own; width and height are null: the model holds no size.";
        // The human view shows width and height as null and keeps a comment's line breaks (TerminalRender, for every command).
        return (o, 0);
    }

    // The --flows names no flow of the answer matches, as the add-on matches them: the whole path, the path without its leading
    // '/', or the last part of the path (an action's name), in any case.
    static string[] UnmatchedFlows(string flows, JsonNode? answered)
    {
        var paths = ((answered as JsonArray) ?? []).Select(f => Text(f, "Path")).Where(p => p.Length > 0).ToArray();
        static bool Named(string path, string wanted) => string.Equals(path, wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path.TrimStart('/'), wanted.TrimStart('/'), StringComparison.OrdinalIgnoreCase)
            || string.Equals(path[(path.LastIndexOf('/') + 1)..], wanted, StringComparison.OrdinalIgnoreCase);
        return flows.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(w => !paths.Any(p => Named(p, w))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // The add-on names fields in PascalCase; oml's answers use camelCase. Empty (null) values are left out, except a null
    // branch target inside an array, which means "leads nowhere", and Width and Height, which are null on purpose (the model
    // holds no size: the add-on's sizeNote says so) and stay as null keys so a reader finds them.
    static readonly HashSet<string> KeptNulls = new(["Width", "Height"], StringComparer.OrdinalIgnoreCase);

    static JsonNode? Lower(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Where(p => p.Value is not null || KeptNulls.Contains(p.Key)).Select(p => KeyValuePair.Create(char.ToLowerInvariant(p.Key[0]) + p.Key[1..], Lower(p.Value)))),
        JsonArray array => new JsonArray(array.Select(Lower).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };
}
