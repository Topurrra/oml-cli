using System.Text.Json.Nodes;
using OmlCli.Core.Authoring;
using OmlCli.Core.Checks;
using OmlCli.Core.Commands;
using OmlCli.Core.Inspection;
using OmlCli.Core.Models;
using OmlCli.Core.Reviews;
using OmlCli.Core.Visuals;
using OmlCli.Shared;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.Enumerations;
using OutSystems.Model.Types;

namespace OmlCli.Core.Specs;

static partial class Apply
{
    // raw: the spec's JSON, to tell keys the spec sets on an existing element from record defaults (Reuse).
    static (int code, object report) Execute(
        Spec spec,
        JsonNode? raw,
        IESpace m,
        string source,
        string output,
        int commentsRemoved,
        IReadOnlyList<string>? specs,
        ApplyOptions? options,
        List<IESpace> opened,
        List<string>? pathWarnings = null,
        bool dryRun = false,
        HashSet<int>? skipEdits = null,
        bool inPlace = false)
    {
        using var pass =
            new Pass(
                spec,
                raw,
                m,
                source,
                output,
                commentsRemoved,
                specs,
                options,
                opened,
                pathWarnings,
                dryRun,
                skipEdits,
                inPlace);
        return pass.Run();
    }

    /// One build of the spec on one open module: the snapshots taken before, the steps, the checks and the report.
    sealed class Pass : IDisposable
    {
        readonly Spec spec;
        readonly JsonNode? raw;
        IESpace m;
        readonly string source;
        readonly string output;
        readonly int commentsRemoved;
        readonly IReadOnlyList<string>? specs;
        readonly ApplyOptions? options;
        readonly List<IESpace> opened;
        readonly bool dryRun;
        readonly HashSet<int>? skipEdits;
        readonly bool inPlace;

        readonly ProductionRules rules;
        readonly ProductionRules? review;
        readonly Dictionary<string, FlowLayout.FlowState> flowLayoutBefore;
        readonly string? author;
        readonly ReviewModel.Snapshot? historyBefore;
        readonly IModelServices services;
        readonly IValidationMessage[] baseline;
        readonly IValidationMessage[] baselineWarnings;
        readonly Dictionary<string, string> scriptsBefore;
        readonly Timings.Running? build;
        readonly List<string> created = [];
        readonly List<string> existing = [];
        readonly List<string> problems = [];
        readonly List<string> warnings;
        readonly List<string> changed = [];   // what apply changed on existing elements
        readonly Dictionary<string, (string label, string css)> sheetsBefore;
        // Warnings oml itself raises; the report lists them in newWarnings, next to the model's, so they are explained
        // too.
        readonly List<(string id, string owner, string message, int count)> notices = [];

        int endsAdded;
        int tidied;
        object? removedDependencies;
        List<object> approved = [];
        List<object> pending = [];
        List<string>? breaking;

        public Pass(
            Spec spec,
            JsonNode? raw,
            IESpace m,
            string source,
            string output,
            int commentsRemoved,
            IReadOnlyList<string>? specs,
            ApplyOptions? options,
            List<IESpace> opened,
            List<string>? pathWarnings,
            bool dryRun,
            HashSet<int>? skipEdits,
            bool inPlace)
        {
            this.spec = spec;
            this.raw = raw;
            this.m = m;
            this.source = source;
            this.output = output;
            this.commentsRemoved = commentsRemoved;
            this.specs = specs;
            this.options = options;
            this.opened = opened;
            this.dryRun = dryRun;
            this.skipEdits = skipEdits;
            this.inPlace = inPlace;
            rules = Timings.Measure("rules snapshot", () => new ProductionRules(m));
            // Generic model operations (edits add, remove, move, set with type) reach any member: the result is also
            // checked the way `oml review` checks a change, against the module as it was.
            review = UsesModelOps(spec) ? Timings.Measure("review snapshot", () => ProductionRules.ForReview(m)) : null;
            flowLayoutBefore = Timings.Measure("flow snapshot", () => FlowLayout.Capture(m));
            // The author for what this run creates or changes; the module as it was, to find those elements before the
            // save.
            author = dryRun ? null : Authorship.Name;
            historyBefore = author is null ? null : Timings.Measure("author snapshot", () => ReviewModel.Read(m));
            services = Model.Services();
            var sourceAll = Model.All(m, "validate source"); // one validation for errors and warnings
            baseline = sourceAll.Where(e => e.Type == ValidationMessageType.Error).ToArray();
            baselineWarnings = sourceAll.Where(e => e.Type == ValidationMessageType.Warning).ToArray();
            // JavaScript texts as they were: only snippets this run adds or changes are syntax-checked, like SQL.
            scriptsBefore = Timings.Measure("javascript snapshot", () => JavaScriptSyntax.Snapshot(m));
            build = Timings.Phase("build");
            warnings = [.. pathWarnings ?? []];
            sheetsBefore = Timings.Measure("style sheet snapshot", () => StyleSheets(m));
        }

        public void Dispose() => build?.Dispose();

        public (int code, object report) Run()
        {
            ModuleReferences.Add(m, spec.References, created, existing, problems, warnings);
            ModuleReferences.Alias(m, spec.ReferenceAliases, problems);

            // Themes (content) first: module.defaultTheme may name a theme this spec creates.
            Timings.Measure("content", () => Content.Before(m, spec, created, existing, changed, problems));
            ModuleSettings.Apply(m, spec.Module, problems, warnings);
            var staticEntities = StaticEntities.Create(m, spec.StaticEntities, created, existing, problems);
            AddDataModel(staticEntities);

            // Phase 2: logic. Entity CRUD actions (CreateOrder, GetOrder, ...) exist only after a save and reopen
            // (skill §8.2), so the data model is saved to a scratch file and reloaded before any flow is built.
            if (HasLogic())
            {
                var dataErrors = Subtract(Model.Errors(m, "validate data"), baseline);
                if (problems.Count > 0 || dataErrors.Length > 0)
                    return (
                        1,
                        new
                        {
                            saved = false,
                            phase = "data model",
                            problems,
                            newErrors = Model.Grouped(
                            dataErrors),
                            existing
                        });
                BuildLogic();
            }

            Finish();
            Decide();
            build?.Dispose();
            if (CheckBuilt() is { } failed) return failed;

            // spec check --module: the build ran, nothing is written. Its new warnings (a Long Integer into an Integer,
            // ...) are what apply would report, with the same hints.
            if (dryRun)
            {
                var dryWarnings =
                    Subtract(
                        Model.All(m, "validate built").Where(e => e.Type == ValidationMessageType.Warning).ToArray(),
                        baselineWarnings);
                return (
                    0,
                    new
                    {
                        saved = false,
                        dryRun = true,
                        newWarnings = dryWarnings.Length > 0
                        ? Model.Grouped(dryWarnings) : null
                    });
            }
            if (pending.Count > 0)
                return (
                    1,
                    new
                    {
                        saved = false,
                        needsApproval = pending,
                        breaking,
                        warnings,
                        changed,
                        created,
                        existing,
                        next = inPlace ? ApprovalNextInPlace : ApprovalNext
                    });
            StampAuthor();
            return SaveAndReport();
        }

        void AddDataModel(List<(StaticEntitySpec spec, IStaticEntity entity)> staticEntities)
        {
            AddExceptions();
            var entities = CreateEntities();
            var structures = CreateStructures();
            AddEntityAttributes(entities);
            // Identifier, options and indexes need every attribute of the entity.
            foreach (var (s, e, isNew) in entities)
            {
                var uniqueIndexWarnings = new List<string>();
                EntityOptions.Apply(m, e, s, isNew, created, existing, problems, uniqueIndexWarnings);
                notices.AddRange(uniqueIndexWarnings.Select(w => ("UniqueIndexOnExistingEntity", s.Name, w, 1)));
            }
            AddStructureAttributes(structures);

            StaticEntities.Populate(m, staticEntities, created, existing, problems, raw, rules);
            var platform = new Builder(m, services, created, existing, problems, rules) { Raw = raw };
            platform.PlatformData(spec.Roles, spec.SiteProperties);
            warnings.AddRange(platform.Warnings);
            changed.AddRange(platform.Changed);
        }

        void AddExceptions()
        {
            foreach (var name in spec.Exceptions ?? new())
                if (m.UserExceptions.Any(e => e.Name == name)) existing.Add($"exception {name}");
                else
                {
                    var ex = m.CreateUserException(name, services.NewKey());
                    if (ex.Name != name)
                    {
                        problems.Add(
                            $"exception {name}: {ProductionRules.ConsumedClash(ex, name) ?? $"{NameClash.Taken(ex, name)}; the model renamed it {ex.Name}"}");
                        ex.Delete();
                    }
                    else created.Add($"exception {name}");
                }
        }

        // Pass 1: every record type exists before any attribute is typed, so specs can reference each other.
        // A spec whose new element the model renamed is deleted and left out.
        List<(EntitySpec s, IEntity e, bool isNew)> CreateEntities()
        {
            var refused = new HashSet<object>();
            return (spec.Entities ?? new()).Select(s =>
            {
                var e = m.Entities.SingleOrDefault(x => x.Name == s.Name);
                if (e is null)
                {
                    e = m.CreateServerEntity(s.Name, services.NewKey());
                    if (e.Name != s.Name)
                    {
                        problems.Add(
                            $"entity {s.Name}: {ProductionRules.ConsumedClash(e, s.Name) ?? $"{NameClash.Taken(e, s.Name)}; the model renamed it {e.Name}"}");
                        e.Delete();
                        refused.Add(s);
                        return (s, e, isNew: true);
                    }
                    // This factory adds no Id; without one the entity has no Identifier type to reference.
                    if (e.IdentifierAttribute is null)
                    {
                        var id = e.CreateAttribute("Id", services.NewKey());
                        id.DataType = m.LongIntegerType; // as Service Studio and OutSystems examples do; the generic identifier type validates but is not a real column type
                        id.IsAutoNumber = AutoNumber.Yes;
                        id.IsMandatory = true;
                        e.IdentifierAttribute = id;
                    }
                    created.Add($"entity {s.Name}");
                    return (s, e, isNew: true);
                }
                existing.Add($"entity {s.Name}");
                return (s, e, isNew: false);
            }).Where(x => !refused.Contains(x.s)).ToList();
        }

        List<(RecordSpec s, IStructure st)> CreateStructures()
        {
            var refused = new HashSet<object>();
            return (spec.Structures ?? new()).Select(s =>
            {
                var st = m.Structures.SingleOrDefault(x => x.Name == s.Name);
                if (st is null)
                {
                    st = m.CreateStructure(s.Name, services.NewKey());
                    if (st.Name != s.Name)
                    {
                        problems.Add(
                            $"structure {s.Name}: {ProductionRules.ConsumedClash(st, s.Name) ?? $"{NameClash.Taken(st, s.Name)}; the model renamed it {st.Name}"}");
                        st.Delete();
                        refused.Add(s);
                        return (s, st);
                    }
                    created.Add($"structure {s.Name}");
                }
                else existing.Add($"structure {s.Name}");
                return (s, st);
            }).Where(x => !refused.Contains(x.s)).ToList();
        }

        // Pass 2: attributes. An existing attribute listed again goes through Apply.Attribute (its type never changes,
        // rule 2).
        void AddEntityAttributes(List<(EntitySpec s, IEntity e, bool isNew)> entities)
        {
            foreach (var (s, e, isNew) in entities)
            {
                if (s.Description is not null) e.Description = s.Description;
                if (s.Public is { } entityPublic) e.Public = entityPublic;
                foreach (var a in s.Attributes ?? new())
                {
                    var old = e.Attributes.FirstOrDefault(x => x.Name == a.Name);
                    // The Id seeded on a new entity takes the spec's shape: nothing is published yet.
                    if (old is not null && isNew && a.Name == "Id" && ReferenceEquals(old, e.IdentifierAttribute))
                    {
                        if (Model.Resolve(m, a.Type, problems, $"{s.Name}.Id") is not IBasicType idType)
                        {
                            problems.Add(
                                $"{s.Name}.Id: an identifier needs a basic or Identifier type, got '{a.Type}'");
                            continue;
                        }
                        old.DataType = idType;
                        SetCommon(old, a);
                        old.IsMandatory = true;
                        if (!ReferenceEquals(idType, m.IntegerType) && !ReferenceEquals(idType, m.LongIntegerType))
                            old.IsAutoNumber = AutoNumber.No;
                        created.Add($"attribute {s.Name}.Id");
                        continue;
                    }
                    if (old is not null)
                    {
                        if (!isNew)
                            Apply.Attribute(
                                m,
                                old,
                                a,
                                Reuse.Item(Reuse.Item(raw, "entities", s.Name), "attributes", a.Name),
                                $"{s.Name}.{a.Name}",
                                problems);
                        existing.Add($"attribute {s.Name}.{a.Name}");
                        continue;
                    }
                    var resolved = Model.Resolve(m, a.Type, problems, $"{s.Name}.{a.Name}");
                    if (resolved is null) continue;
                    if (resolved is not IBasicType type)
                    {
                        problems.Add(
                            $"{s.Name}.{a.Name}: entity attributes need a basic or Identifier type, got '{a.Type}'");
                        continue;
                    }
                    var attr = e.CreateAttribute(a.Name, services.NewKey());
                    attr.DataType = type;
                    if (!SetDeleteRule(attr, type, a, $"{s.Name}.{a.Name}", problems)) continue;
                    SetCommon(attr, a);
                    if (a.Label is not null) attr.Label = a.Label;
                    created.Add($"attribute {s.Name}.{a.Name}");
                }
            }
        }

        void AddStructureAttributes(List<(RecordSpec s, IStructure st)> structures)
        {
            foreach (var (s, st) in structures)
            {
                if (s.Description is not null) st.Description = s.Description;
                if (s.Public is { } structurePublic) st.Public = structurePublic;
                foreach (var a in s.Attributes ?? new())
                {
                    if (st.Attributes.FirstOrDefault(x => x.Name == a.Name) is { } old)
                    {
                        if (!rules.Existed(st)) { existing.Add($"attribute {s.Name}.{a.Name}"); continue; }
                        Apply.Attribute(
                            m,
                            old,
                            a,
                            Reuse.Item(Reuse.Item(raw, "structures", s.Name), "attributes", a.Name),
                            $"{s.Name}.{a.Name}",
                            problems);
                        existing.Add($"attribute {s.Name}.{a.Name}");
                        continue;
                    }
                    if (Model.Resolve(m, a.Type, problems, $"{s.Name}.{a.Name}") is not { } type) continue;
                    var attr = st.CreateAttribute(a.Name, services.NewKey());
                    attr.DataType = type;
                    SetCommon(attr, a);
                    if (a.JsonName is not null) attr.NameInJSON = a.JsonName;
                    created.Add($"attribute {s.Name}.{a.Name}");
                }
            }
        }

        bool HasLogic() =>
            new[] { spec.ServerActions, spec.ServiceActions, spec.ClientActions }.Any(l => l is { Count: > 0 })
            || spec.Blocks is { Count: > 0 } || spec.Screens is { Count: > 0 } || spec.Edits is { Count: > 0 }
            || spec.RestClients is { Count: > 0 } || spec.RestServices is { Count: > 0 }
            || spec.Timers is { Count: > 0 } || spec.Processes is { Count: > 0 }
            || spec.ClientVariables is not null || spec.SessionVariables is not null || spec.SystemEvents is not null
            || spec.OnException is not null || spec.GlobalExceptionHandler is not null
            || spec.Emails is { Count: > 0 } || spec.ExternalSites is { Count: > 0 } || spec.UiFlows is { Count: > 0 }
                || spec.Tests is { Count: > 0 } || spec.EntityDiagrams is { Count: > 0 };

        void BuildLogic()
        {
            // A spec with only logic keys left the data phase nothing to do: the module is still as it was loaded,
            // so the reload would give the same model. On a big module that skips seconds.
            if (!LogicOnly(raw))
            {
                var scratch = Path.Combine(Path.GetTempPath(), $"oml-{Guid.NewGuid():N}.oml");
                try
                {
                    Model.Save(m, scratch, "save scratch");
                    m = Model.Load(scratch, "reload scratch");
                    opened.Add(m);
                }
                finally { File.Delete(scratch); }
            }

            using var logicPhase = Timings.Phase("build logic");
            var builder = new Builder(m, services, created, existing, problems, rules)
            {
                Raw = raw,
                SkipEdits = skipEdits ?? []
            };
            builder.Rest(spec.RestClients, spec.RestServices);
            builder.Emails(spec.Emails);
            foreach (var a in spec.ServerActions ?? new()) builder.Action("serverAction", a);
            foreach (var a in spec.ServiceActions ?? new()) builder.Action("serviceAction", a);
            foreach (var a in spec.ClientActions ?? new()) builder.Action("clientAction", a);
            builder.Tests(spec.Tests);
            builder.EntityDiagrams(spec.EntityDiagrams);
            builder.ExternalSites(spec.ExternalSites);   // before the screens that navigate to them
            foreach (var b in spec.Blocks ?? new()) builder.Screen(b, block: true);
            foreach (var sc in Scaffolding.Expand(m, spec.Screens ?? new(), problems)) builder.Screen(sc, block: false);
            builder.UiFlows(spec.UiFlows);   // entries go to the screens
            builder.PlatformLogic(spec.Timers, spec.Processes);
            builder.LogicExtensions(
                spec.ClientVariables, spec.SessionVariables, spec.OnException, spec.GlobalExceptionHandler,
                spec.SystemEvents);
            builder.Run(spec.Edits);
            if (builder.Unchanged.Count > 0 && skipEdits is not { Count: > 0 })
                throw new UnchangedWidgets(builder.Unchanged);
            warnings.AddRange(builder.Warnings);
            changed.AddRange(builder.Changed);
            notices.AddRange(builder.RestNotices.Select(n => (n.id, n.owner, n.message, 1)));
        }

        // The steps that need every element in place: content, flow layout, unused dependencies, and the production
        // rules.
        void Finish()
        {
            Timings.Measure("content", () => Content.After(m, spec, created, existing, problems));
            var ends = 0;
            tidied =
                Timings.Measure(
                    "flow layout", () => FlowLayout.Apply(m, flowLayoutBefore, spec.TidyFlows, problems, out ends));
            endsAdded = ends;

            // Service Studio's "Remove Unused Dependencies" (module context menu); runs last so new usages count.
            removedDependencies = spec.RemoveUnusedDependencies ? RemoveUnused(m) : null;

            warnings.AddRange(ShrunkStyleSheets(sheetsBefore, m));
            Timings.Measure("rules check", () =>
            {
                rules.Validate(m, problems);
                changed.AddRange(rules.MadePublic.Where(c => !changed.Contains(c)));
                warnings.AddRange(rules.Warnings.Where(w => !warnings.Contains(w)));
                if (review is not null && problems.Count == 0) ReviewCheck(review, m, warnings);
                var newPublic = rules.NewPublicServerActions(m).ToList();
                var allowPublic = ProjectSettings.Current.AllowPublic;
                notices.AddRange(newPublic.Select(a => ("PublicServerAction", a, allowPublic
                    ? $"server action {a} is public: other modules can call it (rule 7). It is kept because apply.allowPublic is on."
                    : $"server action {a} is public: other modules can call it (rule 7). Next step: remove `public` from the spec, or turn on apply.allowPublic (oml config set apply.allowPublic on).", 1)));
            });
        }

        // Deletes of existing elements (rule 3) and changes that can lose production data (rules 5 and 6) save only
        // with the user's yes.
        void Decide()
        {
            var userApproved = options?.UserApproved == true;
            approved = rules.NeedsApproval.Where(a => ApprovedBy(a.Kind, userApproved) is not null)
                .Select(
                    a =>
                        (object)new
                        {
                            kind = a.Kind,
                            element = a.Element,
                            what = a.What,
                            by = ApprovedBy(
                            a.Kind, userApproved)
                        }).ToList();
            pending = rules.NeedsApproval.Where(a => ApprovedBy(a.Kind, userApproved) is null)
                .Select(a => (object)new { kind = a.Kind, element = a.Element, what = a.What }).ToList();
            breaking = rules.Breaking.Count > 0 ? rules.Breaking.Distinct().ToList() : null;
        }

        // The failure report when the built module has problems or new errors; null when it is fine.
        (int code, object report)? CheckBuilt()
        {
            var after = Model.Errors(m, "validate built");
            var (scriptErrors, scriptNote) =
                Timings.Measure("javascript check", () => JavaScriptSyntax.Check(JavaScriptSyntax.Collect(m)
                .Where(s => !scriptsBefore.TryGetValue(s.Key, out var code) || code != s.Code).ToList()));
            if (scriptNote is not null) warnings.Add(scriptNote);
            var newErrors = Subtract(after, baseline).Concat(scriptErrors).ToArray();
            if (problems.Count == 0 && newErrors.Length == 0) return null;
            return (1, new
            {
                saved = false,
                problems,
                needsApproval = pending.Count > 0 ? pending : null,
                warnings,
                newErrors = Model.Grouped(newErrors),
                changed,
                // Nothing was saved: no created and no existing (an existing element without the parts this change
                // would add to it reads as a change that did nothing).
                next = pending.Count > 0
                    ? "Fix the problems and newErrors first. The needsApproval items also need the user's yes: ask, and on a yes apply again with --user-approved" + (inPlace ? "." : " and a new staged path.") : null
            });
        }

        void StampAuthor()
        {
            if (author is not { } writer || historyBefore is null) return;
            var (made, touched) =
                Authorship.Touched(historyBefore, Timings.Measure("author snapshot", () => ReviewModel.Read(m)));
            var (_, blocked) = Timings.Measure("author", () => Authorship.Stamp(m, writer, made, touched));
            if (blocked) warnings.Add(Authorship.NotWritable);
        }

        (int code, object report) SaveAndReport()
        {
            // An output that exists here passed StagedRecords' check when apply began (else it was refused): replaced,
            // and said so.
            if (!inPlace && File.Exists(output))
            {
                File.Delete(output);
                changed.Add($"replaced {output} (a staged output of this module)");
            }
            // `oml batch`: an output only the next step reads is held open instead of saved and reopened (Model.Hold).
            var deferred = !inPlace && Model.ShouldDefer(output);
            if (!deferred) Model.Save(m, output);
            if (!inPlace && !deferred) StagedRecords.Record(output, source);
            // In place: the scratch file's bytes are what gets checked and written over the source; the scratch file
            // goes at once.
            byte[]? bytes = null;
            if (inPlace)
                try { bytes = File.ReadAllBytes(output); }
                finally { File.Delete(output); }
            if (deferred) { opened.Remove(m); Model.Hold(output, source, m); }
            using var open =
                deferred ? new Borrowed(m) : inPlace ? new Borrowed(Model.Load(bytes!, "reopen", source))
                : Model.Borrow(output, "reopen");
            var reopened = open.Module; // an `oml batch` keeps a staged one for the next command
            var reopenedAll = Model.All(reopened, "validate reopened");
            var reopenNew = Subtract(reopenedAll.Where(e => e.Type == ValidationMessageType.Error).ToArray(), baseline);
            // Warnings do not block a save, but a type mismatch warning can still mean a wrong model: report them.
            var newWarnings =
                Subtract(reopenedAll.Where(e => e.Type == ValidationMessageType.Warning).ToArray(), baselineWarnings);
            if (inPlace && reopenNew.Length > 0)
                return (1, new
                {
                    saved = false,
                    phase = "reopen",
                    reopenNewErrors = Model.Grouped(reopenNew),
                    warnings,
                    changed,
                    created,
                    existing,
                    next = "Nothing was changed: these errors show only after the module is saved and opened again. Fix the spec and apply again."
                });
            var backup =
                inPlace
                ? Cli.WriteWithBackup(
                    source, bytes!, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes!))) : null;
            if (inPlace) Model.Share(source, bytes!, reopened); // the next command of a batch reads the changed module without loading it again
            var (described, describeErrors) =
                Timings.Measure("describe", () => DescribeResults(reopened, options, created));
            return (reopenNew.Length == 0 ? 0 : 1, new
            {
                saved = true,
                specs,
                staged = inPlace ? null : output,
                installed = inPlace ? source : null,
                backup,
                commentsRemoved = commentsRemoved > 0 ? commentsRemoved : (int?)null, // characters stripped from styleSheet/javaScript
                created,
                changed,
                approved = approved.Count > 0 ? approved : null, // deletes and data changes saved with the user's yes: the user checks them
                breaking, // public elements whose consumers must refresh references or change their calls (rule 4)
                author,
                removedDependencies,
                tidied = spec.TidyFlows is null ? (int?)null : tidied, // flows laid out whole by tidyFlows (oml tidy)
                endsAdded = endsAdded > 0 ? endsAdded : (int?)null, // End nodes the layout added: a shared End far from a path, one per path
                existing,
                warnings,
                baselineErrors = baseline.Length,
                reopenNewErrors = Model.Grouped(reopenNew),
                newWarnings = Model.Grouped(newWarnings).Concat(Notices(notices)).ToArray(),
                describe = described,
                describeErrors,
                next = NextStep(backup),
            });
        }

        string NextStep(string? backup) =>
            (inPlace
                ? $"The module is changed; it was backed up to {Arg(backup!)}. oml review {Arg(backup!)} {Arg(source)} --md <new .md> shows the change."
                      + (ProfileSteps.Publish(Arg(source)) is { } publish ? " " + publish : "")
                    : $"Run oml review {Arg(source)} {Arg(output)} --md <new .md> and show it; " + ProfileSteps.Install(
                        $"oml install {Arg(output)} {Arg(source)}"))
            + (breaking is not null
                ? " Tell the user each breaking change: the modules that use these public elements must refresh references and fix their callers."
                                      + (ProfileSteps.References("<consumer module>") is { } refresh ? " " + refresh
                                          : "") : "")
            + (author is null && created.Count + changed.Count > 0 && Authorship.AskForHuman is { } ask ? " " + ask : "");
    }
}
