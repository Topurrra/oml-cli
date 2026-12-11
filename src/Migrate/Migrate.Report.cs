using System.Diagnostics;
using System.Text.Json.Nodes;

namespace OmlCli.Migrate;

static partial class Migrate
{
    // The plain-words notes: what the command cannot do for the developer.
    static void Notes(Result r, JsonNode inspect)
    {
        var timers = Names(inspect, "timers"); var processes = Names(inspect, "processes");
        var head = new List<string>();
        if (timers.Length + processes.Length > 0)
            head.Add(
                $"Timers and processes exist in both modules after the copy ({string.Join(", ", timers.Concat(processes))}). Remove or deactivate each in one of the two modules, or both will run.");
        head.Add(
            "The old module keeps the entities (public now, but read only for other modules) and is best turned into a service module once its screens and blocks are gone.");
        if (r.EntityNames.Length > 0)
            head.Add(r.WrapperNames.Count > 0
                ? $"The entities stay read only for other modules, so the old module gains {r.WrapperCreate} public wrapper server action(s) for the entity actions its copied logic and its translated screens call ({string.Join(", ", r.WrapperNames)}; apply warns PublicServerAction for each, as intended), and the copied logic calls the wrappers: 2-source.json re-points {r.Calls.Count} Execute node(s) in a working copy of the old module."
                : "The entities stay read only for other modules. The copied logic and the screens write no entity directly, so the old module gains no wrapper.");
        if (r.Calls.Count > 0)
            head.Add(
                "The logic is re-pointed to the wrappers in a working copy of the old module before it is copied, so the copied calls bind to the wrapper references in the new module.");
        head.Add(
            "Wrappers are made for the entity actions the copied logic and the exported screens and blocks call. A rebuilt screen that writes an entity in a way the translator did not see needs one more: add a wrapper to the old module the same way (a public server action with the entity action's inputs and outputs), add it to the references of the new module and call it.");
        head.Add(
            "Site property values, timer schedules and integration settings (REST, e-mail) set in Service Center do not follow a copy: set them again for the new module.");
        var clients = r.SessionDecisions.Where(d => d.Decision == "client").Select(d => d.Name).ToArray();
        var noDefault =
            r.SessionDecisions.Where(d => d.Decision == "client" && string.IsNullOrEmpty(d.Default)).Select(d => d.Name)
                .ToArray();
        if (clients.Length > 0)
            head.Add(
                $"Session variable(s) of a basic type with a harmless name become client variables of the same name in 4-screens.json ({string.Join(", ", clients)}); a client variable is readable by the user, so nothing sensitive goes there."
            + (r.SessionInputs.Count > 0
                ? $" The copied server actions that read one get it as an input instead ({string.Join(", ", r.SessionInputs.Keys.Order(StringComparer.Ordinal))}; 2-source.json), and the screens pass the client variable." : "") + (noDefault.Length > 0 ? $" The default value of a session variable is not read by this oml inspect ({string.Join(", ", noDefault)}): set the default of each of these client variables by hand if the session variable had one." : " Each keeps the default value inspect gave."));
        foreach (var d in r.SessionDecisions.Where(d => d.Decision == "manual"))
            head.Add($"Session variable {d.Name} is not migrated, it needs a decision by hand: {d.Why}.");
        foreach (var d in r.SessionDecisions.Where(d => d.Decision == "store"))
            head.Add($"Session variable {d.Name} is {d.Why}.");
        if (r.Store is not null)
            head.Add(
                "The server store: 2-source.json creates the entity SessionValue and the GetSession_/SetSession_ actions in the working copy, and the copy brings them to the new module. "
            + $"The copied actions that need it get the input {SessionKey} ({string.Join(", ", r.Store.Actions)}); screens pass Client.{SessionKey}, which 4-screens.json makes once per browser at application start (InitSessionKey). "
            + "A row belongs to a session key and a user. Rows are never deleted: add a timer that deletes old ones (ChangedOn). Traditional ended a session at logout or timeout; this key lasts as long as the browser keeps it.");
        if (r.Others.Count > 0)
            foreach (var g in r.Others.GroupBy(o => (o.Decision, o.Kind))
                .OrderBy(g => g.Key.Decision, StringComparer.Ordinal).ThenBy(g => g.Key.Kind, StringComparer.Ordinal))
                head.Add($"{g.Key.Kind} ({string.Join(", ", g.Select(o => o.Name))}): {g.First().Why}");
        if (r.NoOtherContent)
            head.Add(
                "This oml did not report otherContent in inspect: emails, SOAP references, entry points and other elements outside the usual sections were not looked at. Use a newer oml, or check them by hand.");
        foreach (var p in Rows(inspect, "processes").Where(p => S(p, "launchOn") is not null))
            head.Add(
                $"Process {S(p, "name")} launches on entity {S(p, "launchOn")}, which stays in the old module: check that the copy still launches, or start it from a server action.");
        r.Notes.InsertRange(0, head);
    }

    internal static List<string> Next(Result r, string old, string name, string outDir, string? template = null)
    {
        string Q(string s) => s.Contains(' ') ? "\"" + s + "\"" : s;
        string F(string f) => Q(Path.Combine(outDir, f));
        var next = new List<string>();
        if (r.ExposedKept.Count > 0)
            next.Add(
                $"Ask the person: the old module exposes {string.Join(", ", r.ExposedKept)}. They stay there, so their consumers keep working. Copy them into the new module too? If yes, plan again with --copy-exposed: the person then owns moving every consumer to the new URL.");
        if (r.Prepare is not null)
        {
            next.Add(
                $"oml apply {Q(old)} {F("1-prepare-old.json")} {Q(r.Prepared)}   (a staged copy of the old module: public entities, static entities, roles{(r.WrapperCreate > 0 ? " and the wrapper actions" : "")})");
            next.Add(
                $"Ask the person to review it, then install and publish it: oml install {Q(r.Prepared)} {Q(old)} ; oml publish {Q(old)}. The new module cannot reference what is not published.");
        }
        else
            next.Add(
                "The old module needs no preparation: its entities and roles are public and no wrapper is missing.");
        if (r.Source is not null)
            next.Add(
                $"oml apply {Q(r.Prepared)} {F("2-source.json")} {Q(r.MigrateSource)}   ({(r.Calls.Count > 0 ? $"{r.Calls.Count} repoint edit(s) so the logic calls the wrappers" : "the edits of 2-source.json")}: a working copy to copy from; never install it)");
        var created = Q(Path.Combine(outDir, name + ".oml"));
        var staged = Q(Path.Combine(outDir, name + ".staged.oml"));
        var last = staged;
        next.Add(
            $"oml new {created} --template {(template is null ? "<a Reactive template module: see oml new --templates>" : Q(template))} --name {name}");
        if (r.Unresolved.Count > 0)
            next.Add(
                $"Before the next step, ask the person to open {name} in Service Studio and add in Manage Dependencies: {string.Join("; ", r.Unresolved)}. The copy refuses without them. Then: oml pull {name} --out {created}");
        next.Add(
            $"oml apply {created} {F("3-new-module.json")} {staged}   (references, then the copy from {(r.Source is null ? "the prepared module" : "the working copy")})");
        if (r.ScreensSpec is not null)
        {
            last = Q(Path.Combine(outDir, name + ".screens.oml"));
            next.Add(
                $"oml apply {staged} {F("4-screens.json")} {last}   (the translated screens, blocks and client variables; the TODO stubs and untranslated ones are in 4-screens.md)");
        }
        next.Add("Check the apply report, then ask the person to install and publish the new module.");
        next.Add(
            $"Give {F("4-screens.md")} to an AI agent with: oml doc traditional-to-reactive (it lists what is built, what is left per element, and css/README.md for the theme)");
        next.Add(
            $"oml migrate status {Q(old)} {last} --plan {Q(outDir)}   (what is done, what is still to do, what exists twice, the screens by status)");
        next.Add(
            $"oml migrate check {Q(old)} {last}   (validation, copied action signatures, who may open each screen, TODO stubs left; fix every failed check)");
        return next;
    }

    // Names like <Entity>_Create that are server actions of the old module: the wrappers it holds.
    static string[] WrappersIn(JsonNode inspect)
    {
        var statics = Set(Names(inspect, "staticEntities"));
        var names = Set(Names(inspect, "serverActions"));
        return Rows(inspect, "entities").Select(e => S(e, "name")!).Where(n => !statics.Contains(n))
            .SelectMany(e => EntityOps.Select(o => e + "_" + o)).Where(names.Contains).ToArray();
    }

    // The name-based comparison of oml migrate status.
    internal static JsonObject Compare(JsonNode oldI, JsonNode newI)
    {
        var present = WrappersIn(oldI);
        var wrapperSet = Set(present);
        // Roles stay in the old module and the new one references them: a referenced role counts as present.
        var newRoles =
            Names(newI, "roles")
                .Concat(
                    Rows(newI, "references").SelectMany(x => Rows(x, "elements"))
                        .Where(e => (S(e, "kind") ?? "").Contains("Role")).Select(e => S(e, "name")!));
        var kinds = new (string label, string[] old, string[] now)[]
        {
            ("screens", Names(oldI, "screens"), Names(newI, "screens")),
            ("blocks", Names(oldI, "blocks"), Names(newI, "blocks")),
            // wrappers stay in the old module
            (
                "serverActions",
                Names(oldI, "serverActions").Where(n => !wrapperSet.Contains(n)).ToArray(),
                Names(newI, "serverActions")),
            ("serviceActions", Names(oldI, "serviceActions"), Names(newI, "serviceActions")),
            ("structures", Names(oldI, "structures"), Names(newI, "structures")),
            ("exceptions", Names(oldI, "exceptions"), Names(newI, "exceptions")),
            ("siteProperties", Names(oldI, "siteProperties"), Names(newI, "siteProperties")),
            ("timers", Names(oldI, "timers"), Names(newI, "timers")),
            ("processes", Names(oldI, "processes"), Names(newI, "processes")),
            ("roles", Names(oldI, "roles"), newRoles.ToArray()),
            (
                "rest",
                Names(oldI, "restClients").Concat(Names(oldI, "restServices")).ToArray(),
                Names(newI, "restClients").Concat(Names(newI, "restServices")).ToArray()),
        };
        var result = new JsonObject { ["old"] = S(oldI, "name"), ["new"] = S(newI, "name") };
        var done = new Dictionary<string, (int have, int of)>();
        var duplicates = new JsonObject();
        foreach (var (label, old, now) in kinds)
        {
            var n = Set(now); var o = Set(old);
            var both =
                old.Where(n.Contains).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)
                    .ToArray();
            result[label] = new JsonObject
            {
                ["both"] = Arr(both),
                ["onlyOld"] = Arr(old.Where(x => !n.Contains(x)).Order(StringComparer.Ordinal)),
                ["onlyNew"] =
                    Arr(
                        now.Where(x => !o.Contains(x)).Distinct(StringComparer.OrdinalIgnoreCase)
                            .Order(StringComparer.Ordinal))
            };
            done[label] = (both.Length, o.Count);
            if (label is "timers" or "processes" && both.Length > 0) duplicates[label] = Arr(both);
        }
        result["duplicates"] = duplicates;
        result["wrappers"] = new JsonObject { ["presentInOld"] = Arr(present) };
        string P1(string label, string text) => $"{text} {done[label].have} of {done[label].of}";
        result["progress"] =
            string.Join(
                "; ",
                P1("screens", "screens"),
                P1("blocks", "blocks"),
                P1("serverActions", "server actions"),
                P1("structures", "structures")) + $"; wrappers in the old module: {present.Length}";
        return result;
    }
}
