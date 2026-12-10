using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Core.Authoring;
using OmlCli.Core.Checks;
using OmlCli.Core.Commands;
using OmlCli.Core.Inspection;
using OmlCli.Core.Reviews;
using OmlCli.Core.Visuals;
using OmlCli.Shared;
using OmlCli.Shared.Checks;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.Enumerations;
using OutSystems.Model.Logic;
using OutSystems.Model.Types;

namespace OmlCli.Core.Specs;

record AttrSpec(string Name, string Type = "Text", int? Length = null, int? Decimals = null,
    bool Mandatory = false, string? Default = null, string? Description = null, string? DeleteRule = null,
    string? JsonName = null, bool? SendDefault = null, string? Label = null);
// Public is null when the spec leaves it out: a reused element keeps its own value.
record RecordSpec(string Name, List<AttrSpec>? Attributes = null, bool? Public = null, string? Description = null);
record Spec(List<EntitySpec>? Entities = null, List<RecordSpec>? Structures = null, List<string>? Exceptions = null,
    List<ActionSpec>? ServerActions = null, List<ActionSpec>? ServiceActions = null, List<ActionSpec>? ClientActions = null,
    List<ScreenSpec>? Blocks = null, List<ScreenSpec>? Screens = null, List<JsonElement>? Edits = null,
    List<RestSpec>? RestClients = null, List<RestSpec>? RestServices = null,
    List<JsonElement>? Timers = null,
    List<JsonElement>? Roles = null,
    List<JsonElement>? Processes = null,
    List<JsonElement>? SiteProperties = null,
    List<ReferenceSpec>? References = null, List<StaticEntitySpec>? StaticEntities = null,
    Dictionary<string, string>? ReferenceAliases = null,
    bool RemoveUnusedDependencies = false,
    bool KeepComments = false,
    JsonElement? Module = null,
    List<ModuleVariableSpec>? ClientVariables = null,
    List<ModuleVariableSpec>? SessionVariables = null,
    Dictionary<string, string>? SystemEvents = null,
    JsonElement? OnException = null,   // one OnException action { name, flow, locals, nodes }, or an array of them (one per UI flow)
    string? GlobalExceptionHandler = null,
    List<CopySpec>? Copy = null,
    List<string>? Locales = null, TranslationImportSpec? Translations = null, List<TranslationSpec>? Translate = null,
    List<ContentFileSpec>? Images = null, List<ContentFileSpec>? Scripts = null,
    List<ThemeSpec>? Themes = null, List<ContentFileSpec>? Resources = null,
    List<FolderSpec>? Folders = null, List<string>? TidyFlows = null,
    List<EmailSpec>? Emails = null, List<JsonElement>? ExternalSites = null, List<JsonElement>? UiFlows = null, List<JsonElement>? Tests = null, List<JsonElement>? EntityDiagrams = null);

/// `--describe` names and `--describe-created` for `oml apply`: the report then carries describe output.
/// UserApproved (`--user-approved`): the user said yes to the deletes and data changes that a run without it listed in `needsApproval`.
record ApplyOptions(List<string> Describe, bool DescribeCreated, bool UserApproved = false);

static class Apply
{
    static readonly string[] DescribableKinds = ["entity", "structure", "static entity", "serverAction", "serviceAction", "clientAction", "screen", "block"];
    static readonly string[] PartKinds = ["aggregate", "dataAction", "screenAction"];

    // output null: in place (see Execute).
    public static int Run(string source, IReadOnlyList<string> specPaths, string? output, ApplyOptions? options = null, string? reportPath = null)
    {
        if (reportPath is not null)
        {
            reportPath = Path.GetFullPath(reportPath);
            try { CheckInput.NewOutput(reportPath); } catch (CheckInputError e) { throw new CliError(e.Message, 2); }
            if (new[] { source, output }.OfType<string>().Concat(specPaths).Any(p => string.Equals(Path.GetFullPath(p), reportPath, StringComparison.OrdinalIgnoreCase)))
                throw new CliError("--report must be a new file: it is the source, the staged output or a spec.", 2);
        }
        var (code, report) = Execute(source, specPaths, output, options);
        var node = (JsonObject)JsonSerializer.SerializeToNode(report)!;
        // A staged path where the profile lets apply change the module itself: the shorter way, once, before next.
        if (output is not null && node["saved"]?.GetValue<bool>() == true && ProfileSteps.LongWay(Arg(source), string.Join(" ", specPaths.Select(Arg))) is { } way)
            node["profile"] = way;
        var shaped = Shape(node);
        if (reportPath is not null)
        {
            try { Check.Write(reportPath, JsonOutput.Serialize(shaped)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new CliError(e.Message, 2); }
            shaped = Short(shaped, reportPath);
        }
        Cli.Emit(shaped);
        return code;
    }

    // What an agent must see even when the tool output is cut short: the summary, then the lists that decide the next step.
    static readonly string[] FirstKeys = ["summary", "saved", "phase", "problems", "needsApproval", "newErrors", "reopenNewErrors", "newWarnings", "warnings", "approved", "breaking", "describe", "describeErrors", "staged", "installed", "backup", "profile", "next"];

    static int Count(JsonNode? list) => list is JsonArray a ? a.Sum(x => x is JsonObject o && o["count"] is { } c ? c.GetValue<int>() : 1) : 0;

    internal static JsonObject Shape(JsonObject report)
    {
        var summary = new JsonObject { ["saved"] = report["saved"]?.GetValue<bool>() ?? false };
        foreach (var key in new[] { "newErrors", "reopenNewErrors", "newWarnings", "problems" }) summary[key] = Count(report[key]);
        // Only when there are some: what waits for the user's yes, and what breaks the modules that use a public element.
        foreach (var key in new[] { "needsApproval", "breaking" }) if (Count(report[key]) is > 0 and var n) summary[key] = n;
        var shaped = new JsonObject { ["summary"] = summary };
        foreach (var key in FirstKeys.Skip(1).Concat(report.Select(p => p.Key)).Distinct().ToList())
            if (report[key] is { } value) { report.Remove(key); shaped[key] = value; }
        return shaped;
    }

    // With --report: stdout keeps the summary and the decision lists; the long lists are only in the file.
    static JsonObject Short(JsonObject shaped, string reportPath)
    {
        var kept = new JsonObject();
        var left = new List<string>();
        foreach (var key in shaped.Select(p => p.Key).ToList())
        {
            var value = shaped[key]; shaped.Remove(key);
            if (FirstKeys.Contains(key)) kept[key] = value; else if (value is not JsonArray { Count: 0 }) left.Add(key);
        }
        kept["fullReport"] = $"{reportPath} (also holds: {string.Join(", ", left)})";
        return kept;
    }

    public static (int code, object report) Execute(string source, string specPath, string output, bool userApproved = false) =>
        Execute(source, [specPath], output, userApproved ? new ApplyOptions([], false, UserApproved: true) : null);

    // In place (no staged path): the project lets install run without asking (autoApprove.install, and install not turned
    // off). The launcher mirrors this from the project profile on every run (InternalEnv).
    internal static bool InPlaceAllowed => InternalEnv.Is(InternalEnv.AutoApproveInstall);

    internal const string InPlaceRefused = "Without a staged path, oml apply changes the module itself, and this project installs only after the user's yes (autoApprove.install is off, or install is turned off). Give a new staged path as the last argument: oml apply <module.oml> <spec.json> <staged.oml>.";

    // output null: in place. The change is saved to a scratch file, checked, then written over the source the way
    // `oml install` writes (a backup first, the bytes checked by hash, the source restored on failure). A change with new
    // errors, or one that waits for the user's yes, leaves the source as it was.
    public static (int code, object report) Execute(string source, IReadOnlyList<string> specPaths, string? output, ApplyOptions? options, bool dryRun = false)
    {
        source = Path.GetFullPath(source);
        var inPlace = output is null;
        if (inPlace)
        {
            if (!File.Exists(source)) throw new CliError($"File not found: {source}", 2);
            // An OutSystems application's module is never changed (a staged output of it is fine).
            if (!dryRun) PlatformGuard.RefuseFile(source);
            if (!dryRun && !InPlaceAllowed) throw new CliError(InPlaceRefused, 2);
            if (new FileInfo(source).IsReadOnly) throw new CliError($"The module is read-only: {source}. Nothing changed.", 2);
            output = Path.Combine(Path.GetTempPath(), $"oml-apply-{Guid.NewGuid():N}.oml");
        }
        output = Path.GetFullPath(output!);
        if (string.Equals(source, output, StringComparison.OrdinalIgnoreCase))
            throw new CliError("Output must differ from source; install with 'oml install' after review" + (InPlaceAllowed ? ", or leave the staged path out to change the module itself." : "."), 2);
        // An existing output is replaced only when it is oml's own staged output of this module, unchanged, with no staged
        // output made from it (StagedRecords); otherwise refused, with a free path to use.
        if (!dryRun && File.Exists(output) && StagedRecords.WhyNotReplace(output, source) is { } why)
            throw new CliError($"Staged output already exists: {output} ({why}). Use a new path, for example {StagedRecords.FreeName(output)}, or delete that file first.", 2);

        using var specPhase = Timings.Phase("spec");
        var many = specPaths.Count > 1;
        var parts = specPaths.Select(p =>
        {
            try
            {
                return (file: p, node: System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(p),
                    documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip }));
            }
            catch (JsonException e) { throw new CliError($"Invalid spec JSON{(many ? $" in {p}" : "")}: {e.Message}", 2); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new CliError($"Cannot read the spec: {e.Message}", 2); }
        }).ToList();
        foreach (var (file, node) in parts)
            if (JsonOutput.UnpairedSurrogatePath(node) is { } bad)
                return (1, new { saved = false, phase = "spec", problems = new[] { $"{(many ? Path.GetFileName(file) + ": " : "")}{bad}: {JsonOutput.UnpairedSurrogate}" } });
        // Per spec file: comments go from inline code first, then {"file": ...} values are read relative to that
        // file, so file text is stored as written.
        var keep = parts.Any(p => p.node is System.Text.Json.Nodes.JsonObject o && (o["keepComments"]?.GetValueKind() == JsonValueKind.True
                                  || o["KeepComments"]?.GetValueKind() == JsonValueKind.True));
        var commentsRemoved = keep ? 0 : parts.Sum(p => Minify.Spec(p.node));
        var pathWarnings = parts.SelectMany(p => SpecFiles.Rebase(p.node, p.file)).ToList();
        var fileProblems = parts.SelectMany(p => SpecFiles.Resolve(p.node, p.file)
            .Select(x => $"{(many ? Path.GetFileName(p.file) + ": " : "")}{x.path}: {x.message}")).ToList();
        if (fileProblems.Count > 0) return (1, new { saved = false, phase = "spec", problems = fileProblems });
        System.Text.Json.Nodes.JsonNode? json;
        try { json = many ? SpecMerge.Merge(parts.Select(p => (Path.GetFileName(p.file), p.node)).ToList()) : parts[0].node; }
        catch (SpecMerge.Conflict c) { return (1, new { saved = false, specs = specPaths, problems = new[] { c.Message } }); }

        if (SpecHelp.UnknownKeys(json) is { Count: > 0 } unknown) return (1, new { saved = false, phase = "spec", problems = unknown });
        Spec spec;
        try
        {
            spec = json?.Deserialize<Spec>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                   ?? throw new CliError("Empty spec.", 2);
        }
        catch (JsonException e) { return (1, new { saved = false, phase = "spec", problems = new[] { SpecHelp.TypeProblem(e) } }); }
        specPhase?.Dispose();

        var skip = new HashSet<int>();
        while (true)
        {
            var m = Model.Take(source);
            // Every module this apply opens: the source and, after the scratch reload, the reloaded one. The source stays
            // open to the end, because the production rules name its elements in their messages.
            var opened = new List<IESpace> { m };
            try { return Execute(spec, json, m, source, output, commentsRemoved, many ? specPaths : null, options, opened, pathWarnings, dryRun, skip, inPlace); }
            // replaceWidgets edits that built exactly the widgets the module has: build once more without them, so those
            // widgets keep their keys (no change for review, merge or publish). At most one retry: the set only grows once.
            catch (UnchangedWidgets u) when (skip.Count == 0) { skip = u.Edits; }
            finally { foreach (var module in opened) Timings.Measure("close", module.Dispose); }
        }
    }

    sealed class UnchangedWidgets(HashSet<int> edits) : Exception
    {
        public HashSet<int> Edits { get; } = edits;
    }

    // Describes the named elements, then every created one, of the saved module.
    static (Dictionary<string, object>? described, object[]? errors) DescribeResults(IESpace saved, ApplyOptions? options, List<string> created)
    {
        if (options is null) return (null, null);
        var names = options.Describe.Distinct().ToList();
        if (options.DescribeCreated)
        {
            // A part added to an existing screen or block ("aggregate Home/GetMore") is described through its owner.
            var all = created.Select(c => DescribableKinds.FirstOrDefault(k => c.StartsWith(k + " ", StringComparison.Ordinal)) is { } k ? c[(k.Length + 1)..]
                    : PartKinds.FirstOrDefault(k => c.StartsWith(k + " ", StringComparison.Ordinal)) is { } part ? c[(part.Length + 1)..].Split('/')[0] : null)
                .OfType<string>().Except(names).Distinct().ToList();
            names.AddRange(all);
        }
        if (names.Count == 0) return (null, null);
        var results = Describe.Many(saved, names, 0, [], collectErrors: true);
        var described = names.Zip(results).Where(x => x.Second is not Describe.DescribeError).ToDictionary(x => x.First, x => x.Second);
        return (described, results.OfType<Describe.DescribeError>().Cast<object>().ToArray());
    }

    static bool UsesModelOps(Spec spec) => spec.Edits?.Any(e => e.ValueKind == System.Text.Json.JsonValueKind.Object
        && e.TryGetProperty("op", out var op) && op.ValueKind == System.Text.Json.JsonValueKind.String
        && (op.GetString() is "add" or "remove" or "move" || (op.GetString() == "set" && e.TryGetProperty("type", out _)))) == true;

    // The before/after check of `oml review` on a change made with generic operations: a rule 7 risk or a new unique
    // index is a warning, as everywhere else (the user decides). Rules 2 to 6 are ProductionRules.Validate's, on every apply.
    static void ReviewCheck(ProductionRules before, IESpace after, List<string> warnings)
    {
        foreach (var risk in before.Risks(after).Where(r => !r.Info && (r.Rule == 7 || r.Text.StartsWith("unique index", StringComparison.Ordinal))))
            if ($"rule {risk.Rule}: {risk.Text}" is var warning && !warnings.Contains(warning)) warnings.Add(warning);
    }

    // Who said yes: --user-approved for both kinds, or the project's autoApprove.deletes and autoApprove.dataDeletion
    // (the launcher mirrors these from the project profile on every run). Null: nobody yet.
    static string? ApprovedBy(string kind, bool userApproved) => userApproved ? "--user-approved"
        : InternalEnv.Is(kind == "delete" ? InternalEnv.AutoApproveDeletes : InternalEnv.AutoApproveData)
            ? (kind == "delete" ? "autoApprove.deletes" : "autoApprove.dataDeletion") : null;

    internal const string ApprovalNext = "Nothing was saved. Ask the user about each needsApproval item. On a yes, run the same apply again with --user-approved and a new staged path. On a no, take that part out of the spec.";
    const string ApprovalNextInPlace = "Nothing was changed. Ask the user about each needsApproval item. On a yes, run the same apply again with --user-approved. On a no, take that part out of the spec.";

    // raw: the spec's JSON, to tell keys the spec sets on an existing element from record defaults (Reuse).
    static (int code, object report) Execute(Spec spec, System.Text.Json.Nodes.JsonNode? raw, IESpace m, string source, string output, int commentsRemoved, IReadOnlyList<string>? specs, ApplyOptions? options, List<IESpace> opened, List<string>? pathWarnings = null, bool dryRun = false, HashSet<int>? skipEdits = null, bool inPlace = false)
    {
        var rules = Timings.Measure("rules snapshot", () => new ProductionRules(m));
        // Generic model operations (edits add, remove, move, set with type) reach any member: the result is also checked
        // the way `oml review` checks a change, against the module as it was.
        var review = UsesModelOps(spec) ? Timings.Measure("review snapshot", () => ProductionRules.ForReview(m)) : null;
        var flowLayoutBefore = Timings.Measure("flow snapshot", () => FlowLayout.Capture(m));
        // The author for what this run creates or changes; the module as it was, to find those elements before the save.
        var author = dryRun ? null : Authorship.Name;
        var historyBefore = author is null ? null : Timings.Measure("author snapshot", () => ReviewModel.Read(m));
        var services = Model.Services();
        var sourceAll = Model.All(m, "validate source"); // one validation for errors and warnings
        var baseline = sourceAll.Where(e => e.Type == ValidationMessageType.Error).ToArray();
        var baselineWarnings = sourceAll.Where(e => e.Type == ValidationMessageType.Warning).ToArray();
        // JavaScript texts as they were: only snippets this run adds or changes are syntax-checked, like SQL.
        var scriptsBefore = Timings.Measure("javascript snapshot", () => JavaScriptSyntax.Snapshot(m));
        using var build = Timings.Phase("build");
        var created = new List<string>();
        var existing = new List<string>();
        var problems = new List<string>();
        var warnings = new List<string>(pathWarnings ?? []);
        var changed = new List<string>(); // what apply changed on existing elements
        var sheetsBefore = Timings.Measure("style sheet snapshot", () => StyleSheets(m));

        ModuleReferences.Add(m, spec.References, created, existing, problems, warnings);
        ModuleReferences.Alias(m, spec.ReferenceAliases, problems);

        // Themes (content) first: module.defaultTheme may name a theme this spec creates.
        Timings.Measure("content", () => Content.Before(m, spec, created, existing, changed, problems));
        ModuleSettings.Apply(m, spec.Module, problems, warnings);
        var staticEntities = StaticEntities.Create(m, spec.StaticEntities, created, existing, problems);
        // Warnings oml itself raises; the report lists them in newWarnings, next to the model's, so they are explained too.
        var notices = new List<(string id, string owner, string message, int count)>();

        foreach (var name in spec.Exceptions ?? new())
            if (m.UserExceptions.Any(e => e.Name == name)) existing.Add($"exception {name}");
            else
            {
                var ex = m.CreateUserException(name, services.NewKey());
                if (ex.Name != name)
                {
                    problems.Add($"exception {name}: {ProductionRules.ConsumedClash(ex, name) ?? $"{NameClash.Taken(ex, name)}; the model renamed it {ex.Name}"}");
                    ex.Delete();
                }
                else created.Add($"exception {name}");
            }

        var refused = new HashSet<object>(); // specs whose new element the model renamed: deleted, and skipped below
        // Pass 1: every record type exists before any attribute is typed, so specs can reference each other.
        var entities = (spec.Entities ?? new()).Select(s =>
        {
            var e = m.Entities.SingleOrDefault(x => x.Name == s.Name);
            if (e is null)
            {
                e = m.CreateServerEntity(s.Name, services.NewKey());
                if (e.Name != s.Name)
                {
                    problems.Add($"entity {s.Name}: {ProductionRules.ConsumedClash(e, s.Name) ?? $"{NameClash.Taken(e, s.Name)}; the model renamed it {e.Name}"}");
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
        var structures = (spec.Structures ?? new()).Select(s =>
        {
            var st = m.Structures.SingleOrDefault(x => x.Name == s.Name);
            if (st is null)
            {
                st = m.CreateStructure(s.Name, services.NewKey());
                if (st.Name != s.Name)
                {
                    problems.Add($"structure {s.Name}: {ProductionRules.ConsumedClash(st, s.Name) ?? $"{NameClash.Taken(st, s.Name)}; the model renamed it {st.Name}"}");
                    st.Delete();
                    refused.Add(s);
                    return (s, st);
                }
                created.Add($"structure {s.Name}");
            }
            else existing.Add($"structure {s.Name}");
            return (s, st);
        }).Where(x => !refused.Contains(x.s)).ToList();

        // Pass 2: attributes. An existing attribute listed again goes through Reuse.Attribute (its type never changes, rule 2).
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
                    { problems.Add($"{s.Name}.Id: an identifier needs a basic or Identifier type, got '{a.Type}'"); continue; }
                    old.DataType = idType;
                    SetCommon(old, a);
                    old.IsMandatory = true;
                    if (!ReferenceEquals(idType, m.IntegerType) && !ReferenceEquals(idType, m.LongIntegerType)) old.IsAutoNumber = AutoNumber.No;
                    created.Add($"attribute {s.Name}.Id");
                    continue;
                }
                if (old is not null)
                {
                    if (!isNew) Reuse.Attribute(m, old, a, Reuse.Item(Reuse.Item(raw, "entities", s.Name), "attributes", a.Name), $"{s.Name}.{a.Name}", problems);
                    existing.Add($"attribute {s.Name}.{a.Name}");
                    continue;
                }
                var resolved = Model.Resolve(m, a.Type, problems, $"{s.Name}.{a.Name}");
                if (resolved is null) continue;
                if (resolved is not IBasicType type)
                {
                    problems.Add($"{s.Name}.{a.Name}: entity attributes need a basic or Identifier type, got '{a.Type}'");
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
        // Identifier, options and indexes need every attribute of the entity.
        foreach (var (s, e, isNew) in entities)
        {
            var uniqueIndexWarnings = new List<string>();
            EntityOptions.Apply(m, e, s, isNew, created, existing, problems, uniqueIndexWarnings);
            notices.AddRange(uniqueIndexWarnings.Select(w => ("UniqueIndexOnExistingEntity", s.Name, w, 1)));
        }
        foreach (var (s, st) in structures)
        {
            if (s.Description is not null) st.Description = s.Description;
            if (s.Public is { } structurePublic) st.Public = structurePublic;
            foreach (var a in s.Attributes ?? new())
            {
                if (st.Attributes.FirstOrDefault(x => x.Name == a.Name) is { } old)
                {
                    if (!rules.Existed(st)) { existing.Add($"attribute {s.Name}.{a.Name}"); continue; }
                    Reuse.Attribute(m, old, a, Reuse.Item(Reuse.Item(raw, "structures", s.Name), "attributes", a.Name), $"{s.Name}.{a.Name}", problems);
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

        StaticEntities.Populate(m, staticEntities, created, existing, problems, raw, rules);
        var platform = new Builder(m, services, created, existing, problems, rules) { Raw = raw };
        platform.PlatformData(spec);
        warnings.AddRange(platform.Warnings);
        changed.AddRange(platform.Changed);

        // Phase 2: logic. Entity CRUD actions (CreateOrder, GetOrder, ...) exist only after a save and reopen
        // (skill §8.2), so the data model is saved to a scratch file and reloaded before any flow is built.
        var logic = new[] { spec.ServerActions, spec.ServiceActions, spec.ClientActions }.Any(l => l is { Count: > 0 })
                    || spec.Blocks is { Count: > 0 } || spec.Screens is { Count: > 0 } || spec.Edits is { Count: > 0 }
                    || spec.RestClients is { Count: > 0 } || spec.RestServices is { Count: > 0 }
                    || spec.Timers is { Count: > 0 } || spec.Processes is { Count: > 0 }
                    || spec.ClientVariables is not null || spec.SessionVariables is not null || spec.SystemEvents is not null
                    || spec.OnException is not null || spec.GlobalExceptionHandler is not null
                    || spec.Emails is { Count: > 0 } || spec.ExternalSites is { Count: > 0 } || spec.UiFlows is { Count: > 0 } || spec.Tests is { Count: > 0 } || spec.EntityDiagrams is { Count: > 0 };
        if (logic)
        {
            var dataErrors = Subtract(Model.Errors(m, "validate data"), baseline);
            if (problems.Count > 0 || dataErrors.Length > 0)
                return (1, new { saved = false, phase = "data model", problems, newErrors = Model.Grouped(dataErrors), existing });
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
            var builder = new Builder(m, services, created, existing, problems, rules) { Raw = raw, SkipEdits = skipEdits ?? [] };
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
            builder.PlatformLogic(spec);
            builder.LogicExtensions(spec);
            builder.Run(spec.Edits);
            if (builder.Unchanged.Count > 0 && skipEdits is not { Count: > 0 }) throw new UnchangedWidgets(builder.Unchanged);
            warnings.AddRange(builder.Warnings);
            changed.AddRange(builder.Changed);
            notices.AddRange(builder.RestNotices.Select(n => (n.id, n.owner, n.message, 1)));
        }

        Timings.Measure("content", () => Content.After(m, spec, created, existing, problems));
        var endsAdded = 0;
        var tidied = Timings.Measure("flow layout", () => FlowLayout.Apply(m, flowLayoutBefore, spec.TidyFlows, problems, out endsAdded));

        // Service Studio's "Remove Unused Dependencies" (module context menu); runs last so new usages count.
        var removedDependencies = spec.RemoveUnusedDependencies ? RemoveUnused(m) : null;

        warnings.AddRange(ShrunkStyleSheets(sheetsBefore, m));
        Timings.Measure("rules check", () =>
        {
            rules.Validate(m, problems);
            changed.AddRange(rules.MadePublic.Where(c => !changed.Contains(c)));
            warnings.AddRange(rules.Warnings.Where(w => !warnings.Contains(w)));
            if (review is not null && problems.Count == 0) ReviewCheck(review, m, warnings);
            var newPublic = rules.NewPublicServerActions(m).ToList();
            var allowPublic = InternalEnv.Is(InternalEnv.AllowPublic);
            notices.AddRange(newPublic.Select(a => ("PublicServerAction", a, allowPublic
                ? $"server action {a} is public: other modules can call it (rule 7). It is kept because apply.allowPublic is on."
                : $"server action {a} is public: other modules can call it (rule 7). Next step: remove `public` from the spec, or turn on apply.allowPublic (oml config set apply.allowPublic on).", 1)));
        });
        // Deletes of existing elements (rule 3) and changes that can lose production data (rules 5 and 6) save only with the user's yes.
        var userApproved = options?.UserApproved == true;
        var approved = rules.NeedsApproval.Where(a => ApprovedBy(a.Kind, userApproved) is not null)
            .Select(a => new { kind = a.Kind, element = a.Element, what = a.What, by = ApprovedBy(a.Kind, userApproved) }).ToList();
        var pending = rules.NeedsApproval.Where(a => ApprovedBy(a.Kind, userApproved) is null)
            .Select(a => new { kind = a.Kind, element = a.Element, what = a.What }).ToList();
        var breaking = rules.Breaking.Count > 0 ? rules.Breaking.Distinct().ToList() : null;

        build?.Dispose();
        var after = Model.Errors(m, "validate built");
        var (scriptErrors, scriptNote) = Timings.Measure("javascript check", () => JavaScriptSyntax.Check(JavaScriptSyntax.Collect(m)
            .Where(s => !scriptsBefore.TryGetValue(s.Key, out var code) || code != s.Code).ToList()));
        if (scriptNote is not null) warnings.Add(scriptNote);
        var newErrors = Subtract(after, baseline).Concat(scriptErrors).ToArray();
        if (problems.Count > 0 || newErrors.Length > 0)
        {
            return (1, new
            {
                saved = false,
                problems,
                needsApproval = pending.Count > 0 ? pending : null,
                warnings,
                newErrors = Model.Grouped(newErrors),
                changed,
                // Nothing was saved: no created and no existing (an existing element without the parts this change would
                // add to it reads as a change that did nothing).
                next = pending.Count > 0 ? "Fix the problems and newErrors first. The needsApproval items also need the user's yes: ask, and on a yes apply again with --user-approved" + (inPlace ? "." : " and a new staged path.") : null
            });
        }

        // spec check --module: the build ran, nothing is written. Its new warnings (a Long Integer into an Integer, ...) are
        // what apply would report, with the same hints.
        if (dryRun)
        {
            var dryWarnings = Subtract(Model.All(m, "validate built").Where(e => e.Type == ValidationMessageType.Warning).ToArray(), baselineWarnings);
            return (0, new { saved = false, dryRun = true, newWarnings = dryWarnings.Length > 0 ? Model.Grouped(dryWarnings) : null });
        }
        if (pending.Count > 0)
            return (1, new { saved = false, needsApproval = pending, breaking, warnings, changed, created, existing, next = inPlace ? ApprovalNextInPlace : ApprovalNext });
        if (author is { } writer && historyBefore is not null)
        {
            var (made, touched) = Authorship.Touched(historyBefore, Timings.Measure("author snapshot", () => ReviewModel.Read(m)));
            var (_, blocked) = Timings.Measure("author", () => Authorship.Stamp(m, writer, made, touched));
            if (blocked) warnings.Add(Authorship.NotWritable);
        }
        // An output that exists here passed StagedRecords' check when apply began (else it was refused): replaced, and said so.
        if (!inPlace && File.Exists(output)) { File.Delete(output); changed.Add($"replaced {output} (a staged output of this module)"); }
        // `oml batch`: an output only the next step reads is held open instead of saved and reopened (Model.Hold).
        var deferred = !inPlace && Model.ShouldDefer(output);
        if (!deferred) Model.Save(m, output);
        if (!inPlace && !deferred) StagedRecords.Record(output, source);
        // In place: the scratch file's bytes are what gets checked and written over the source; the scratch file goes at once.
        byte[]? bytes = null;
        if (inPlace)
            try { bytes = File.ReadAllBytes(output); }
            finally { File.Delete(output); }
        if (deferred) { opened.Remove(m); Model.Hold(output, source, m); }
        using var open = deferred ? new Borrowed(m) : inPlace ? new Borrowed(Model.Load(bytes!, "reopen", source)) : Model.Borrow(output, "reopen"); var reopened = open.Module; // an `oml batch` keeps a staged one for the next command
        var reopenedAll = Model.All(reopened, "validate reopened");
        var reopenNew = Subtract(reopenedAll.Where(e => e.Type == ValidationMessageType.Error).ToArray(), baseline);
        // Warnings do not block a save, but a type mismatch warning can still mean a wrong model: report them.
        var newWarnings = Subtract(reopenedAll.Where(e => e.Type == ValidationMessageType.Warning).ToArray(), baselineWarnings);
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
        var backup = inPlace ? Cli.WriteWithBackup(source, bytes!, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes!))) : null;
        if (inPlace) Model.Share(source, bytes!, reopened); // the next command of a batch reads the changed module without loading it again
        var (described, describeErrors) = Timings.Measure("describe", () => DescribeResults(reopened, options, created));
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
            next = (inPlace ? $"The module is changed; it was backed up to {Arg(backup!)}. oml review {Arg(backup!)} {Arg(source)} --md <new .md> shows the change."
                              + (ProfileSteps.Publish(Arg(source)) is { } publish ? " " + publish : "")
                            : $"Run oml review {Arg(source)} {Arg(output)} --md <new .md> and show it; " + ProfileSteps.Install($"oml install {Arg(output)} {Arg(source)}"))
                   + (breaking is not null ? " Tell the user each breaking change: the modules that use these public elements must refresh references and fix their callers."
                                             + (ProfileSteps.References("<consumer module>") is { } refresh ? " " + refresh : "") : "")
                   + (author is null && created.Count + changed.Count > 0 ? " " + Authorship.Ask : ""),
        });
    }

    // Keys the data phase never reads (they are built after the scratch reload, or need no reload). Any other key,
    // even an empty list or one added to the spec later, keeps the reload.
    static readonly HashSet<string> LogicKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "serverActions", "serviceActions", "clientActions", "blocks", "screens", "edits", "restClients", "restServices",
        "timers", "processes", "clientVariables", "sessionVariables", "systemEvents", "onException", "globalExceptionHandler",
        "emails", "locales", "translations", "translate", "folders", "tidyFlows", "removeUnusedDependencies", "keepComments",
    };

    static bool LogicOnly(System.Text.Json.Nodes.JsonNode? raw) =>
        raw is System.Text.Json.Nodes.JsonObject spec && spec.All(p => LogicKeys.Contains(p.Key));

    // Same shape as Model.Grouped, so agents read oml's own warnings like the model's.
    // Non-empty style sheets of the source's screens, blocks, emails and themes, by key: a styleSheet in a spec replaces
    // the whole sheet, so a much smaller new sheet usually means the agent sent only its new rules.
    static Dictionary<string, (string label, string css)> StyleSheets(IESpace m) =>
        ProductionRules.Walk(m).Where(o => Reflect.Property(o, "StyleSheet") is not null)
            .Select(o => (o, css: Sheet(o)))
            .Where(x => !string.IsNullOrWhiteSpace(x.css))
            .GroupBy(x => x.o.GlobalKey.ToString()!).ToDictionary(g => g.Key, g => (SheetLabel(g.First().o), g.First().css!));

    static string Arg(string path) => path.Contains(' ') ? "\"" + path + "\"" : path;

    static string? Sheet(IObjectSignature o)
    {
        try { return Reflect.Get(o, "StyleSheet") as string; }
        catch (System.Reflection.TargetInvocationException) { return null; } // a platform part that cannot be read has no sheet to protect
    }

    static string SheetLabel(IObjectSignature o) => (o is OutSystems.Model.UI.IEmail ? "email" : Inspect.IsBlock(o) ? "block"
        : o is OutSystems.Model.UI.IScreenSignature ? "screen" : ElementPaths.Kind(o).Contains("Theme") ? "theme" : ElementPaths.Kind(o)) + " " + Model.NameOf(o);

    internal static IEnumerable<string> ShrunkStyleSheets(Dictionary<string, (string label, string css)> before, IESpace m)
    {
        foreach (var o in ProductionRules.Walk(m))
        {
            if (!before.TryGetValue(o.GlobalKey.ToString()!, out var old) || Sheet(o) is not string now || Reuse.Css(now) == Reuse.Css(old.css)) continue;
            if (ShrinkNote(old.css, now) is { } note)
                yield return $"styleSheet of {old.label} replaced: {old.css.Length} -> {now.Length} characters{note}; the whole sheet is replaced, not merged. "
                    + $"Read the current one with 'oml describe <module> {Model.NameOf(o)} --css' and edit it.";
        }
    }

    // Null when the new sheet is at least half the old one and keeps every selector it had.
    internal static string? ShrinkNote(string old, string now)
    {
        var gone = Selectors(old).Except(Selectors(now)).ToList();
        if (Reuse.Css(now).Length * 2 >= Reuse.Css(old).Length && gone.Count == 0) return null;
        return gone.Count == 0 ? "" : $", {gone.Count} selector{(gone.Count == 1 ? "" : "s")} gone ({string.Join(", ", gone)})";
    }

    // The selectors of each rule (not @media and other at-rule headers), as Reuse.Css normalizes them.
    static HashSet<string> Selectors(string css)
    {
        var text = Reuse.Css(css);
        var found = new HashSet<string>(StringComparer.Ordinal);
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is ';' or '}') start = i + 1;
            else if (text[i] == '{')
            {
                var head = text[start..i].Trim();
                if (head.Length > 0 && head[0] != '@') foreach (var s in head.Split(',')) found.Add(s.Trim());
                start = i + 1;
            }
        }
        return found;
    }

    static IEnumerable<object> Notices(List<(string id, string owner, string message, int count)> notices) =>
        notices.GroupBy(n => n.id).Select(g => (object)new
        {
            id = g.Key,
            count = g.Sum(n => n.count),
            hint = WarningTable.Hint(g.Key), // rows in warnings.md, so `oml doc warning` finds them too
            samples = g.Select(n => new { message = n.message, detail = (string?)null, owner = n.owner == "" ? null : n.owner }),
        });

    // Protect, Delete or Ignore, on a reference attribute only. False (and a problem) for anything else.
    internal static bool SetDeleteRule(IEntityAttribute attr, IBasicType type, AttrSpec a, string where, List<string> problems)
    {
        if (type is not IIdentifierType)
        {
            if (a.DeleteRule is null) return true;
            attr.Delete();
            problems.Add($"{where}: deleteRule applies only to a reference attribute (type '<Entity> Identifier')");
            return false;
        }
        if (Enum.TryParse<DeleteRule>(a.DeleteRule ?? "Protect", ignoreCase: true, out var rule)) { attr.DeleteRule = rule; return true; }
        attr.Delete();
        problems.Add($"{where}: deleteRule '{a.DeleteRule}' is not Protect, Delete or Ignore");
        return false;
    }

    internal static void SetCommon(IAttribute attr, AttrSpec a)
    {
        if (a.Length is { } length) attr.Length = length;
        if (a.Decimals is { } decimals) attr.Decimals = decimals;
        attr.IsMandatory = a.Mandatory;
        if (a.Default is not null) attr.SetDefaultValue(a.Default);
        if (a.Description is not null) attr.Description = a.Description;
    }

    // Reports what went, per producer module: whole modules, or single elements of modules still referenced.
    static object RemoveUnused(IESpace m)
    {
        var own = ((OutSystems.Model.Applications.IModule)m).Name;
        List<(string module, string name)> Referenced() => Refs.All(m).Where(c => c.owner != own)
            .Select(c => (c.owner, Model.NameOf(c.element) ?? "")).Distinct().ToList();
        var before = Referenced();
        var modulesBefore = m.References.Select(r => r.Name).ToList();
        m.RemoveUnusedDependencies();
        var after = Referenced().ToHashSet();
        var modulesAfter = m.References.Select(r => r.Name).ToHashSet();
        return new
        {
            modules = modulesBefore.Where(n => !modulesAfter.Contains(n)).ToArray(),
            elements = before.Where(e => !after.Contains(e) && modulesAfter.Contains(e.module))
                .GroupBy(e => e.module).ToDictionary(g => g.Key, g => g.Select(e => e.name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray()),
        };
    }

    // Multiset difference keyed by (Id, Message, Detail): pre-existing errors are never blamed on this change, and the
    // samples of a new one show the new occurrence (a warning id and message can repeat with another element in Detail).
    internal static IValidationMessage[] Subtract(IValidationMessage[] after, IValidationMessage[] baseline)
    {
        var remaining = baseline.GroupBy(e => (e.Id, e.Message, e.Detail)).ToDictionary(g => g.Key, g => g.Count());
        return after.Where(e =>
        {
            var key = (e.Id, e.Message, e.Detail);
            if (remaining.GetValueOrDefault(key) == 0) return true;
            remaining[key]--;
            return false;
        }).ToArray();
    }
}
