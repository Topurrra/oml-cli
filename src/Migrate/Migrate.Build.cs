using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class Migrate
{
    // The plan and the specs. inspect is the JSON of `oml inspect <old.oml>`; producers maps a module name to its file;
    // calls are the entity actions the copied logic calls (FindCalls), which decide the wrappers and the repoint edits.
    internal static Result Build(
        JsonNode inspect,
        string oldFile,
        string newName,
        string outDir,
        IReadOnlyDictionary<string, string> producers,
        IReadOnlyList<Call> calls,
        Extra? extra = null) =>
        new PlanBuilder(inspect, oldFile, newName, outDir, producers, calls, extra ?? Extra.None).Run();

    // The steps of Build in order; the fields are what the steps share.
    sealed class PlanBuilder(
        JsonNode inspect,
        string oldFile,
        string newName,
        string outDir,
        IReadOnlyDictionary<string, string> producers,
        IReadOnlyList<Call> allCalls,
        Extra extra)
    {
        static readonly string[] NamedSections =
            [
                "structures",
                "serverActions",
                "serviceActions",
                "clientActions",
                "screens",
                "blocks",
                "timers",
                "processes",
                "roles",
                "siteProperties",
                "exceptions",
                "restClients",
                "restServices"];

        readonly Result r = new() { OldName = S(inspect, "name") ?? Path.GetFileNameWithoutExtension(oldFile) };
        readonly JsonArray elements = [];
        readonly JsonArray wrappers = [];
        readonly JsonArray wrapperSpecs = [];
        readonly HashSet<string> existingWrappers = Set([]);
        readonly List<string> copyPaths = [];
        readonly List<JsonObject> sessionEdits = [];
        readonly JsonArray clientVars = [];
        readonly JsonArray references = [];
        readonly List<JsonObject> refSpecs = [];
        HashSet<string> staticNames = [];
        HashSet<string> dup = [];
        JsonObject[] entityRows = [];
        JsonObject[] serverActions = [];
        JsonObject[] roles = [];
        List<Call> calls = [];

        internal Result Run()
        {
            Classify();
            PlanWrappers();
            CopyElements();
            DecideSessions();
            ListScreens();
            DecideOtherContent();
            DecideReferences();
            PlanPrepare();
            PlanSource();
            PlanNewModule();
            r.Plan = new JsonObject
            {
                ["source"] = oldFile,
                ["sourceModule"] = r.OldName,
                ["target"] = newName,
                ["preparedModule"] = r.Prepare is null ? null : r.Prepared,
                ["migrateSource"] = r.Source is null ? null : r.MigrateSource,
                ["elements"] = elements,
                ["wrappers"] = wrappers,
                ["references"] = references,
                ["otherContent"] =
                    new JsonArray(
                        r.Others.Select(
                            o => (JsonNode?)new JsonObject
                            {
                                ["kind"] = o.Kind,
                                ["name"] = o.Name,
                                ["decision"] = o.Decision,
                                ["why"] = o.Why
                            }).ToArray()),
            };
            Notes(r, inspect);
            r.Plan["notes"] = Arr(r.Notes);
            return r;
        }

        void Element(string kind, string name, string decision, string why)
        {
            elements.Add(new JsonObject { ["kind"] = kind, ["name"] = name, ["decision"] = decision, ["why"] = why });
            r.Counts[decision] = r.Counts.GetValueOrDefault(decision) + 1;
        }

        void Copy(string kind, string label, string name, string why, bool describeToo = false)
        {
            Element(kind, name, "copy", why);
            copyPaths.Add(dup.Contains(name) && label.Length > 0 ? label + ":" + name : name);
            if (describeToo) r.Logic.Add((label + ":" + name, name));
        }

        void Classify()
        {
            // A static entity is listed under entities (kind StaticEntity) and under staticEntities.
            staticNames =
                Set(
                    Names(inspect, "staticEntities")
                        .Concat(
                            Rows(inspect, "entities").Where(e => S(e, "kind") == "StaticEntity")
                                .Select(e => S(e, "name")!)));
            entityRows =
                Rows(inspect, "entities").Where(e => S(e, "name") is { } n && !staticNames.Contains(n)).ToArray();
            r.EntityNames = entityRows.Select(e => S(e, "name")!).ToArray();
            serverActions = Rows(inspect, "serverActions");
            roles = Rows(inspect, "roles");
        }

        // A wrapper action in the old module for each entity action the copied logic calls, since the entities stay
        // read only outside it. An action that is itself a wrapper (Order_Create calling CreateOrder) is not copied, so
        // its call is not one to re-point.
        void PlanWrappers()
        {
            var actionNames = Set(serverActions.Select(a => S(a, "name")!));
            calls =
                allCalls.Where(c => !string.Equals(c.Element, c.Wrapper, StringComparison.OrdinalIgnoreCase)).ToList();
            r.Calls = calls.ToList();
            // The entity actions that screens and blocks call need a wrapper too (their Path is empty: nothing to
            // re-point, the translator calls it).
            foreach (var g in calls.Concat(
                extra.ScreenWrites.Where(c => !string.Equals(c.Element, c.Wrapper, StringComparison.OrdinalIgnoreCase)))
                    .GroupBy(c => c.Wrapper, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var c = g.First();
                r.WrapperMap.TryAdd(c.Op + c.Entity, c.Wrapper);
                var exists = actionNames.Contains(c.Wrapper);
                r.WrapperNames.Add(c.Wrapper);
                wrappers.Add(
                    new JsonObject
                    {
                        ["kind"] = "wrapper",
                        ["entity"] = c.Entity,
                        ["name"] = c.Wrapper,
                        ["entityAction"] = c.Op + c.Entity,
                        ["decision"] = exists ? "exists" : "create",
                        ["usedBy"] = Arr(g.Select(x => x.Element).Distinct().Order(StringComparer.Ordinal))
                    });
                if (exists)
                {
                    r.WrapperExists++; existingWrappers.Add(c.Wrapper);
                    if (serverActions.First(
                        a => string.Equals(S(a, "name"), c.Wrapper, StringComparison.OrdinalIgnoreCase)) is var row
                            && B(row, "public") != true)
                        wrapperSpecs.Add(new JsonObject { ["name"] = S(row, "name"), ["public"] = true });
                }
                else { r.WrapperCreate++; wrapperSpecs.Add(Wrapper(c.Entity, c.Op)); }
            }
            if (r.WrapperExists > 0)
                r.Notes.Add(
                    $"{r.WrapperExists} wrapper action(s) already exist in the old module ({string.Join(", ", r.WrapperNames.Where(existingWrappers.Contains))}); they are not created again and not copied. Check that each has the signature of the entity action it wraps (input Source or Id, output Id); a private one is made public.");
        }

        void CopyElements()
        {
            // Names used by more than one element of the old module: a copy path then needs Kind:Name.
            var all = r.EntityNames.Concat(staticNames).Concat(NamedSections.SelectMany(k => Names(inspect, k)));
            dup =
                Set(all.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key));

            foreach (var e in entityRows)
                Element(
                    "entity",
                    S(e, "name")!,
                    "stay",
                    B(e, "public") == true
                        ? "stays in the old module, already public; the new module references it (read only there: use the wrapper actions to write)" : "stays in the old module and is made public; the new module references it (read only there: use the wrapper actions to write)");
            foreach (var e in staticNames.Order(StringComparer.Ordinal))
                Element(
                    "staticEntity",
                    e,
                    "stay",
                    "stays in the old module and is made public; the new module references it");
            foreach (var x in roles)
                Element(
                    "role",
                    S(x, "name")!,
                    "stay",
                    "stays in the old module; a copied role would be a new role with no users granted");
            foreach (var x in Rows(inspect, "structures"))
                Copy("structure", "Structure", S(x, "name")!, "data definition: copied into the new module");
            foreach (var x in Rows(inspect, "exceptions"))
                Copy("exception", "UserException", S(x, "name")!, "user exception: copied");
            foreach (var x in Rows(inspect, "siteProperties"))
                Copy(
                    "siteProperty",
                    "SiteProperty",
                    S(x, "name")!,
                    "site property: copied (its value in Service Center does not follow)");
            foreach (var x in serverActions)
            {
                var n = S(x, "name")!;
                if (existingWrappers.Contains(n))
                    Element("serverAction", n, "stay", "wrapper of the old module: the new module references it");
                else
                    Copy(
                        "serverAction",
                        "ServerAction",
                        n,
                        "logic: copied; a call that writes an entity directly is re-pointed to a wrapper in 2-source.json",
                        true);
            }
            foreach (var x in Rows(inspect, "serviceActions"))
                Copy("serviceAction", "ServiceAction", S(x, "name")!, "service action: copied", true);
            foreach (var x in Rows(inspect, "clientActions"))
                Element(
                    "clientAction",
                    S(x, "name")!,
                    "manual",
                    "a Traditional Web module has no client actions in this version; check it by hand");
            foreach (var x in Rows(inspect, "restClients"))
                Copy(
                    "restClient",
                    "",
                    S(x, "name")!,
                    "consumed REST API: copied (its integration settings in Service Center do not follow)");
            foreach (var x in Rows(inspect, "restServices"))
                if (extra.CopyExposed)
                    Copy(
                        "restService",
                        "",
                        S(x, "name")!,
                        "exposed REST API: copied because the person chose --copy-exposed; they move its consumers to the new module's URL");
                else
                {
                    Element(
                        "restService",
                        S(x, "name")!,
                        "stay",
                        "exposed REST API: stays in the old module, so its consumers keep working; the person decides whether to copy it (--copy-exposed)");
                    r.ExposedKept.Add(S(x, "name")!);
                }
            foreach (var x in Rows(inspect, "timers"))
                Copy("timer", "Timer", S(x, "name")!, "timer: copied; it now exists in both modules");
            foreach (var x in Rows(inspect, "processes"))
                Copy("process", "Process", S(x, "name")!, "process (BPT): copied; it now exists in both modules", true);
        }

        // Session variables: client when only screens and blocks use them (DecideSession), else a decision for a
        // person.
        void DecideSessions()
        {
            r.Sessions = Names(inspect, "sessionVariables");
            var storeVars = new List<StoreVariable>();
            foreach (var x in Rows(inspect, "sessionVariables").Where(x => S(x, "name") is not null))
                DecideSessionVariable(x, storeVars);
            if (storeVars.Count > 0) AddSessionStore(storeVars);
            r.ClientVariables = clientVars;
        }

        void DecideSessionVariable(JsonObject x, List<StoreVariable> storeVars)
        {
            var n = S(x, "name")!; var type = S(x, "type") ?? "";
            extra.ServerSession.TryGetValue(n, out var serverUse);
            // a newer inspect gives the default of a session variable; an older one gives name and type only, so this
            // is null then
            var def = S(x, "default");
            var (decision, why) =
                DecideSession(
                    n,
                    type,
                    serverUse ?? [],
                    extra.ScreenSession.Contains(n),
                    !string.IsNullOrEmpty(def),
                    threads: extra.ServerTexts is not null);
            // Read by copied server logic: the client variable reaches it as an input (ThreadSession), or the reason it
            // cannot.
            if (decision == "client" && serverUse is { Length: > 0 })
            {
                var th =
                    ThreadSession(
                        n,
                        type,
                        def,
                        serverUse,
                        extra.ServerTexts ?? new Dictionary<string, string>(),
                        extra.ActionCalls ?? [],
                        r.Logic);
                if (th.Why is not null)
                    (decision, why) =
                        (
                            "manual",
                            $"read by copied server logic ({string.Join(", ", serverUse)}), and it cannot be passed as an input: {th.Why}");
                else
                {
                    sessionEdits.AddRange(th.Edits);
                    foreach (var (action, input) in th.InputOf) AddSessionInput(action, input, n);
                }
            }
            // Used by copied server logic but not fit for the browser (written there, a sensitive name, a record or
            // list): the server store.
            var storable =
                decision == "manual" && extra.ServerTexts is not null && type.Length > 0
                && (serverUse is { Length: > 0 } || extra.ScreenSession.Contains(n))
                && ((extra.SessionWrites ?? []).Any(w => w.Variable.Equals(n, StringComparison.OrdinalIgnoreCase))
                    || SensitiveName(n) || !IsBasicType(type));
            if (storable && !extra.ServerStore)
                why += "; the server store is off for this project (migrate.serverStore in .oml/oml-config.json)";
            if (storable && extra.ServerStore)
            {
                var users =
                    (serverUse ?? []).Concat(
                        (extra.SessionWrites ?? []).Where(w => w.Variable.Equals(n, StringComparison.OrdinalIgnoreCase))
                            .Select(w => w.Action))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                storeVars.Add(new StoreVariable(n, type, def, users));
                (decision, why) =
                    ("store", $"kept on the server, in the entity SessionValue by session key and user (2-source.json)"
                    + (users.Length > 0
                        ? $": copied server logic ({string.Join(", ", users)}) reads and writes it through GetSession_{n} and SetSession_{n}" : "")
                    + (extra.ScreenSession.Contains(n)
                        ? $"; screens read it through their data action SessionValues and write it with SetSession_{n}"
                        : ""));
            }
            r.SessionDecisions.Add(new SessionDecision(n, type, def, decision, why));
            Element("sessionVariable", n, decision, why);
            if (decision == "client")
            {
                var cv = new JsonObject { ["name"] = n, ["type"] = type };
                if (!string.IsNullOrEmpty(def)) cv["default"] = def;
                clientVars.Add(cv);
            }
        }

        void AddSessionInput(string action, string input, string variable)
        {
            if (!r.SessionInputs.TryGetValue(action, out var list)) r.SessionInputs[action] = list = [];
            list.Add((input, variable));
        }

        void AddSessionStore(List<StoreVariable> storeVars)
        {
            var store = StoreSessions(storeVars, extra.ActionCalls ?? [], extra.SessionWrites ?? [], r.Logic);
            r.Store = store;
            sessionEdits.AddRange(store.Edits);
            foreach (var action in store.Actions) AddSessionInput(action, SessionKey, SessionKey);
            copyPaths.AddRange(store.CopyPaths);
            clientVars.Add(new JsonObject { ["name"] = SessionKey, ["type"] = "Text" });
        }

        void ListScreens()
        {
            var emails =
                Rows(inspect, "otherContent")
                    .Where(o => (S(o, "kind") ?? "").Contains("Email", StringComparison.OrdinalIgnoreCase)).ToArray();
            var screenRows = Rows(inspect, "screens");
            string FileFor(string kind, string n, int taken) =>
                "screens/" + Regex.Replace(
                    n, @"[^A-Za-z0-9_-]", "_") + (taken > 0 ? "-" + kind.ToLowerInvariant() : "") + ".txt";
            foreach (var x in screenRows)
                r.Screens.Add(
                    new Screen(
                        S(x, "name")!,
                        "Screen",
                        S(x, "flow") ?? "",
                        Strings(x, "inputs"),
                        Strings(x, "roles"),
                        FileFor("Screen", S(x, "name")!, 0)));
            foreach (var x in Rows(inspect, "blocks"))
                r.Screens.Add(
                    new Screen(
                        S(x, "name")!,
                        "Block",
                        S(x, "flow") ?? "",
                        Strings(x, "inputs"),
                        Strings(x, "roles"),
                        FileFor("Block", S(x, "name")!, r.Screens.Count(q => q.Name == S(x, "name")))));
            foreach (var x in emails)
                r.Screens.Add(
                    new Screen(
                        S(x, "name")!,
                        "Email",
                        "",
                        [],
                        [],
                        FileFor("Email", S(x, "name")!, r.Screens.Count(q => q.Name == S(x, "name"))),
                        S(x, "kind")));
        }

        // Everything else the inspect lists under otherContent: a decision by kind name, nothing dropped silently.
        void DecideOtherContent()
        {
            r.NoOtherContent = P(inspect, "otherContent") is not JsonArray;
            foreach (var x in Rows(inspect, "otherContent").Where(o => S(o, "name") is not null))
            {
                var (kind, n) = (S(x, "kind") ?? "?", S(x, "name")!);
                var (decision, why) = DecideOther(kind);
                if (decision == "stay" && extra.CopyExposed)
                    (decision, why) =
                        (
                            "copy",
                            "exposed SOAP web service: copied because the person chose --copy-exposed; they move its consumers to the new module's URL");
                else if (decision == "stay") r.ExposedKept.Add(n);
                r.Others.Add(new Other(kind, n, decision, why));
                if (decision == "copy") { Element(kind, n, "copy", why); copyPaths.Add(n); }
                else if (decision is "manual" or "stay") Element(kind, n, decision, why);
            }
            if (dup.Count > 0)
                r.Notes.Add(
                    $"These names are used by more than one element of the old module: {string.Join(", ", dup.Order(StringComparer.Ordinal))}. Their copy paths carry the kind (Kind:Name); check them if apply says a path is ambiguous.");
        }

        // System Objects is in every module: oml inspect names it "(System)" (an older answer "System"); a plain
        // "System" match left it unresolved, asking for a producer.
        static bool IsSystemReference(string module) =>
            module.Trim().Trim('(', ')').Trim().Equals("System", StringComparison.OrdinalIgnoreCase);

        // References of the old module: producers found in --in get added to the new module.
        void DecideReferences()
        {
            foreach (var rf in Rows(inspect, "references"))
            {
                var module = S(rf, "module") ?? "";
                var all2 =
                    Rows(rf, "elements").Select(e => (name: S(e, "name") ?? "", kind: S(e, "kind") ?? "")).ToArray();
                var keep = all2.Where(e => !UiKind.IsMatch(e.kind)).Select(e => e.name).ToArray();
                var skipped = all2.Where(e => UiKind.IsMatch(e.kind)).Select(e => e.name).ToArray();
                producers.TryGetValue(module, out var file);
                string decision, why;
                if (IsSystemReference(module)) { decision = "builtin"; why = "System is part of every module"; }
                else if (keep.Length == 0 && skipped.Length > 0)
                {
                    decision = "skip-ui";
                    why = "only web screens, blocks or themes are used: Traditional UI is rebuilt, not referenced";
                }
                else if (keep.Length == 0)
                {
                    decision = "unresolved";
                    why =
                        "no element is listed (an extension or an unused reference): add it in Manage Dependencies if the new module needs it";
                }
                else if (file is null)
                {
                    decision = "unresolved";
                    why =
                        "no producer file found: give its folder with --in, or add the reference in Manage Dependencies";
                }
                else
                {
                    decision = "add";
                    why = "added to the new module from the producer file";
                    refSpecs.Add(new JsonObject { ["producer"] = Path.GetFullPath(file), ["elements"] = Arr(keep) });
                }
                r.RefCounts[decision]++;
                var entry = new JsonObject
                {
                    ["module"] = module,
                    ["elements"] = Arr(keep),
                    ["producerFile"] = file is null ? null : Path.GetFullPath(file),
                    ["decision"] = decision,
                    ["why"] = why
                };
                if (skipped.Length > 0) entry["skippedUi"] = Arr(skipped);
                references.Add(entry);
                if (decision == "unresolved" && keep.Length > 0)
                    r.Unresolved.Add($"{module} ({string.Join(", ", keep)})");
                if (decision == "unresolved")
                    r.Notes.Add(
                        $"Reference {module} is unresolved ({(keep.Length > 0 ? string.Join(", ", keep) : "no elements")}): give its producer file with --in and plan again, or add it in Manage Dependencies of the new module.");
            }
        }

        // 1-prepare-old.json: public entities, static entities and roles, and the wrappers. Nothing else changes;
        // exposeReadOnly is never set.
        void PlanPrepare()
        {
            var prepare = new JsonObject();
            static JsonArray Publics(IEnumerable<string> names) =>
                new(names.Select(n => (JsonNode?)new JsonObject { ["name"] = n, ["public"] = true }).ToArray());
            var privateEntities = entityRows.Where(e => B(e, "public") != true).Select(e => S(e, "name")!).ToArray();
            var staticRows = Rows(inspect, "staticEntities");
            var privateStatics =
                staticNames.Where(
                    n =>
                        staticRows.FirstOrDefault(
                            s => string.Equals(S(s, "name"), n, StringComparison.OrdinalIgnoreCase)) is not { } s
                                || B(s, "public") != true).Order(StringComparer.Ordinal).ToArray();
            var privateRoles = roles.Where(x => B(x, "public") == false).Select(x => S(x, "name")!).ToArray();
            if (roles.Any(x => B(x, "public") is null))
                r.Notes.Add(
                    "The public flag of a role was not readable; check in the old module that every role the new module references is public.");
            if (privateEntities.Length > 0) prepare["entities"] = Publics(privateEntities);
            if (privateStatics.Length > 0) prepare["staticEntities"] = Publics(privateStatics);
            if (privateRoles.Length > 0) prepare["roles"] = Publics(privateRoles);
            if (wrapperSpecs.Count > 0) prepare["serverActions"] = wrapperSpecs;
            r.Prepare = prepare.Count > 0 ? prepare : null;
            r.Prepared = r.Prepare is null ? oldFile : Path.Combine(outDir, r.OldName + ".prepared.oml");
        }

        // 2-source.json: the repoint edits, applied to the prepared module to make a working copy that is only copied
        // from. Re-pointing there, before the copy, works: the entity actions and the wrappers are both local, so every
        // node resolves; in the new module the entity is a read-only reference with no Create/Update/Delete, so a
        // pasted node would arrive with a dangling action. The action is the plain wrapper name: a name resolves to the
        // module's own element first, so it cannot be ambiguous. The path is the one `oml tree` prints for the old
        // module; the prepared module changes no path of an existing element.
        void PlanSource()
        {
            r.MigrateSource = Path.Combine(outDir, r.OldName + ".migrate-source.oml");
            // Then the session inputs (ThreadSession): new inputs, reads rewritten, the input passed on by each copied
            // caller.
            if (r.Calls.Count == 0 && sessionEdits.Count == 0) return;
            r.Source = new JsonObject();
            // the session store, created in the working copy
            if (r.Store is not null) foreach (var (key, value) in r.Store.Creation) r.Source[key] = value?.DeepClone();
            r.Source["edits"] =
                new JsonArray(
                    r.Calls.Select(
                        c => (JsonNode?)new JsonObject
                        {
                            ["op"] = "repoint",
                            ["element"] = c.Path,
                            ["action"] = c.Wrapper
                        })
                .Concat(sessionEdits.Select(e => (JsonNode?)e)).ToArray());
        }

        // 3-new-module.json: references first (the prepared old module, then the producers), then the copy from the
        // working copy.
        void PlanNewModule()
        {
            var refs = new JsonArray();
            var fromOld =
                r.EntityNames.Concat(staticNames.Order(StringComparer.Ordinal)).Concat(roles.Select(x => S(x, "name")!))
                    .Concat(r.WrapperNames).ToArray();
            if (fromOld.Length > 0) refs.Add(new JsonObject { ["producer"] = r.Prepared, ["elements"] = Arr(fromOld) });
            foreach (var s in refSpecs) refs.Add(s);
            if (refs.Count > 0) r.NewModule["references"] = refs;
            if (copyPaths.Count > 0)
                r.NewModule["copy"] =
                    new JsonArray(
                        new JsonObject
                        {
                            ["from"] = r.Source is null ? r.Prepared : r.MigrateSource,
                            ["elements"] = Arr(copyPaths)
                        });
        }
    }

    // One public wrapper server action with the signature of the entity action it wraps, so the arguments of a call
    // line up by name: Create and CreateOrUpdate and Update take `Source` (the record), Delete takes `Id`; Create and
    // CreateOrUpdate answer with `Id` (the keys of skill/recipes/entity-with-crud.jsonc).
    internal static JsonObject Wrapper(string entity, string op)
    {
        var spec = new JsonObject
        {
            ["name"] = entity + "_" + op,
            ["public"] = true,
            ["description"] = $"Calls {op}{entity} for other modules: {entity} is read only outside its own module."
        };
        JsonObject Arg(string name, string type) => new() { ["name"] = name, ["type"] = type, ["mandatory"] = true };
        if (op == "Delete")
        {
            spec["inputs"] = new JsonArray(Arg("Id", entity + " Identifier"));
            spec["flow"] =
                new JsonArray(
                    new JsonObject
                    {
                        ["kind"] = "execute",
                        ["name"] = "Remove",
                        ["action"] = "Delete" + entity,
                        ["args"] = new JsonObject { ["Id"] = "Id" }
                    });
            return spec;
        }
        spec["inputs"] = new JsonArray(Arg("Source", entity));
        var save = new JsonObject
        {
            ["kind"] = "execute",
            ["name"] = "Save",
            ["action"] = op + entity,
            ["args"] = new JsonObject { ["Source"] = "Source" }
        };
        if (op == "Update") { spec["flow"] = new JsonArray(save); return spec; }
        spec["outputs"] = new JsonArray(new JsonObject { ["name"] = "Id", ["type"] = entity + " Identifier" });
        spec["flow"] =
            new JsonArray(
                save,
                new JsonObject
                {
                    ["kind"] = "assign",
                    ["name"] = "ReturnId",
                    ["assign"] = new JsonObject { ["Id"] = "Save.Id" },
                    ["next"] = "End"
                });
        return spec;
    }
}
