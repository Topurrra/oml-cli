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
    List<ActionSpec>? ServerActions = null, List<ActionSpec>? ServiceActions = null, List<ActionSpec>? ClientActions =
        null,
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
    List<EmailSpec>? Emails = null, List<JsonElement>? ExternalSites = null, List<JsonElement>? UiFlows =
        null, List<JsonElement>? Tests = null, List<JsonElement>? EntityDiagrams = null);

/// `--describe` names and `--describe-created` for `oml apply`: the report then carries describe output.
/// UserApproved (`--user-approved`): the user said yes to the deletes and data changes that a run without it listed in
/// `needsApproval`.
record ApplyOptions(List<string> Describe, bool DescribeCreated, bool UserApproved = false);

static partial class Apply
{
    static readonly string[] DescribableKinds =
        ["entity", "structure", "static entity", "serverAction", "serviceAction", "clientAction", "screen", "block"];
    static readonly string[] PartKinds = ["aggregate", "dataAction", "screenAction"];

    // output null: in place (see Execute).
    public static int Run(
        string source,
        IReadOnlyList<string> specPaths,
        string? output,
        ApplyOptions? options = null,
        string? reportPath = null)
    {
        if (reportPath is not null)
        {
            reportPath = Path.GetFullPath(reportPath);
            try { CheckInput.NewOutput(reportPath); } catch (CheckInputError e) { throw new CliError(e.Message, 2); }
            if (new[]
            {
                source,
                output
            }.OfType<string>().Concat(specPaths)
                .Any(p => string.Equals(Path.GetFullPath(p), reportPath, StringComparison.OrdinalIgnoreCase)))
                throw new CliError("--report must be a new file: it is the source, the staged output or a spec.", 2);
        }
        var (code, report) = Execute(source, specPaths, output, options);
        var node = (JsonObject)JsonSerializer.SerializeToNode(report)!;
        // A staged path where the profile lets apply change the module itself: the shorter way, once, before next.
        if (output is not null && node["saved"]?.GetValue<bool>() == true
            && ProfileSteps.LongWay(Arg(source), string.Join(" ", specPaths.Select(Arg))) is { } way)
            node["profile"] = way;
        var shaped = Shape(node);
        if (reportPath is not null)
        {
            try { Check.Write(reportPath, JsonOutput.Serialize(shaped)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new CliError(e.Message, 2);
            }
            shaped = Short(shaped, reportPath);
        }
        Cli.Emit(shaped);
        return code;
    }

    // What an agent must see even when the tool output is cut short: the summary, then the lists that decide the next
    // step.
    static readonly string[] FirstKeys =
        [
            "summary",
            "saved",
            "phase",
            "problems",
            "needsApproval",
            "newErrors",
            "reopenNewErrors",
            "newWarnings",
            "warnings",
            "approved",
            "breaking",
            "describe",
            "describeErrors",
            "staged",
            "installed",
            "backup",
            "profile",
            "next"];

    static int Count(JsonNode? list) =>
        list is JsonArray a ? a.Sum(x => x is JsonObject o && o["count"] is { } c ? c.GetValue<int>() : 1) : 0;

    internal static JsonObject Shape(JsonObject report)
    {
        var summary = new JsonObject { ["saved"] = report["saved"]?.GetValue<bool>() ?? false };
        foreach (var key in new[] { "newErrors", "reopenNewErrors", "newWarnings", "problems" })
            summary[key] = Count(report[key]);
        // Only when there are some: what waits for the user's yes, and what breaks the modules that use a public
        // element.
        foreach (var key in new[] { "needsApproval", "breaking" }) if (Count(report[key]) is > 0 and var n)
            summary[key] = n;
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

    public static (int code, object report) Execute(
        string source, string specPath, string output, bool userApproved = false) =>
        Execute(source, [specPath], output, userApproved ? new ApplyOptions([], false, UserApproved: true) : null);

    // In place (no staged path): the project lets install run without asking (autoApprove.install, and install not
    // turned off). The launcher sets it from the project profile on every run (ProjectSettings).
    internal static bool InPlaceAllowed => ProjectSettings.Current.AutoApproveInstall;

    internal const string InPlaceRefused =
        "Without a staged path, oml apply changes the module itself, and this project installs only after the user's yes (autoApprove.install is off, or install is turned off). Give a new staged path as the last argument: oml apply <module.oml> <spec.json> <staged.oml>.";

    // output null: in place. The change is saved to a scratch file, checked, then written over the source the way
    // `oml install` writes (a backup first, the bytes checked by hash, the source restored on failure). A change with
    // new errors, or one that waits for the user's yes, leaves the source as it was.
    public static (int code, object report) Execute(
        string source, IReadOnlyList<string> specPaths, string? output, ApplyOptions? options, bool dryRun = false)
    {
        source = Path.GetFullPath(source);
        var inPlace = output is null;
        if (inPlace)
        {
            if (!File.Exists(source)) throw new CliError($"File not found: {source}", 2);
            // An OutSystems application's module is never changed (a staged output of it is fine).
            if (!dryRun) PlatformGuard.RefuseFile(source);
            if (!dryRun && !InPlaceAllowed) throw new CliError(InPlaceRefused, 2, CliErrorKind.InPlaceRefused);
            if (new FileInfo(source).IsReadOnly)
                throw new CliError($"The module is read-only: {source}. Nothing changed.", 2);
            output = Path.Combine(Path.GetTempPath(), $"oml-apply-{Guid.NewGuid():N}.oml");
        }
        output = Path.GetFullPath(output!);
        if (string.Equals(source, output, StringComparison.OrdinalIgnoreCase))
            throw new CliError(
                "Output must differ from source; install with 'oml install' after review"
                    + (InPlaceAllowed ? ", or leave the staged path out to change the module itself." : "."),
                2);
        // An existing output is replaced only when it is oml's own staged output of this module, unchanged, with no
        // staged output made from it (StagedRecords); otherwise refused, with a free path to use.
        if (!dryRun && File.Exists(output) && StagedRecords.WhyNotReplace(output, source) is { } why)
            throw new CliError(
                $"Staged output already exists: {output} ({why}). Use a new path, for example {StagedRecords.FreeName(output)}, or delete that file first.",
                2);

        using var specPhase = Timings.Phase("spec");
        var many = specPaths.Count > 1;
        var parts = specPaths.Select(p =>
        {
            try
            {
                return (file: p, node: System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(p),
                    documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip }));
            }
            catch (JsonException e)
            {
                throw new CliError($"Invalid spec JSON{(many ? $" in {p}" : "")}: {e.Message}", 2);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new CliError($"Cannot read the spec: {e.Message}", 2);
            }
        }).ToList();
        foreach (var (file, node) in parts)
            if (JsonOutput.UnpairedSurrogatePath(node) is { } bad)
                return (
                    1,
                    new
                    {
                        saved = false,
                        phase = "spec",
                        problems = new[]
                    {
                        $"{(many ? Path.GetFileName(file) + ": " : "")}{bad}: {JsonOutput.UnpairedSurrogate}"
                    }
                    });
        // Per spec file: comments go from inline code first, then {"file": ...} values are read relative to that
        // file, so file text is stored as written.
        var keep =
            parts.Any(
                p =>
                    p.node is System.Text.Json.Nodes.JsonObject o
                    && (o["keepComments"]?.GetValueKind() == JsonValueKind.True
                                  || o["KeepComments"]?.GetValueKind() == JsonValueKind.True));
        var commentsRemoved = keep ? 0 : parts.Sum(p => Minify.Spec(p.node));
        var pathWarnings = parts.SelectMany(p => SpecFiles.Rebase(p.node, p.file)).ToList();
        var fileProblems = parts.SelectMany(p => SpecFiles.Resolve(p.node, p.file)
            .Select(x => $"{(many ? Path.GetFileName(p.file) + ": " : "")}{x.path}: {x.message}")).ToList();
        if (fileProblems.Count > 0) return (1, new { saved = false, phase = "spec", problems = fileProblems });
        System.Text.Json.Nodes.JsonNode? json;
        try
        {
            json =
                many ? SpecMerge.Merge(parts.Select(p => (Path.GetFileName(p.file), p.node)).ToList()) : parts[0].node;
        }
        catch (SpecMerge.Conflict c)
        {
            return (1, new { saved = false, specs = specPaths, problems = new[] { c.Message } });
        }

        if (SpecHelp.UnknownKeys(json, typeof(Spec)) is { Count: > 0 } unknown)
            return (1, new { saved = false, phase = "spec", problems = unknown });
        Spec spec;
        try
        {
            spec = json?.Deserialize<Spec>(JsonOutput.CaseInsensitive)
                   ?? throw new CliError("Empty spec.", 2);
        }
        catch (JsonException e)
        {
            return (1, new { saved = false, phase = "spec", problems = new[] { SpecHelp.TypeProblem(e, typeof(Spec)) } });
        }
        specPhase?.Dispose();

        var skip = new HashSet<int>();
        while (true)
        {
            var m = Model.Take(source);
            // Every module this apply opens: the source and, after the scratch reload, the reloaded one. The source
            // stays open to the end, because the production rules name its elements in their messages.
            var opened = new List<IESpace> { m };
            try
            {
                return Execute(
                    spec,
                    json,
                    m,
                    source,
                    output,
                    commentsRemoved,
                    many ? specPaths : null,
                    options,
                    opened,
                    pathWarnings,
                    dryRun,
                    skip,
                    inPlace);
            }
            // replaceWidgets edits that built exactly the widgets the module has: build once more without them, so
            // those widgets keep their keys (no change for review, merge or publish). At most one retry: the set only
            // grows once.
            catch (UnchangedWidgets u) when (skip.Count == 0) { skip = u.Edits; }
            finally { foreach (var module in opened) Timings.Measure("close", module.Dispose); }
        }
    }

    sealed class UnchangedWidgets(HashSet<int> edits) : Exception
    {
        public HashSet<int> Edits { get; } = edits;
    }

    // Describes the named elements, then every created one, of the saved module.
    static (Dictionary<string, object>? described, object[]? errors) DescribeResults(
        IESpace saved, ApplyOptions? options, List<string> created)
    {
        if (options is null) return (null, null);
        var names = options.Describe.Distinct().ToList();
        if (options.DescribeCreated)
        {
            // A part added to an existing screen or block ("aggregate Home/GetMore") is described through its owner.
            var all =
                created.Select(
                    c =>
                        DescribableKinds.FirstOrDefault(k => c.StartsWith(k + " ", StringComparison.Ordinal)) is { } k
                        ? c[(k.Length + 1)..]
                    : PartKinds.FirstOrDefault(k => c.StartsWith(k + " ", StringComparison.Ordinal)) is { } part
                        ? c[(part.Length + 1)..].Split('/')[0] : null)
                .OfType<string>().Except(names).Distinct().ToList();
            names.AddRange(all);
        }
        if (names.Count == 0) return (null, null);
        var results = Describe.Many(saved, names, 0, [], collectErrors: true);
        var described =
            names.Zip(results).Where(x => x.Second is not Describe.DescribeError)
                .ToDictionary(x => x.First, x => x.Second);
        return (described, results.OfType<Describe.DescribeError>().Cast<object>().ToArray());
    }

    static bool UsesModelOps(Spec spec) => spec.Edits?.Any(e => e.ValueKind == System.Text.Json.JsonValueKind.Object
        && e.TryGetProperty("op", out var op) && op.ValueKind == System.Text.Json.JsonValueKind.String
        && (op.GetString() is "add" or "remove" or "move"
            || (op.GetString() == "set" && e.TryGetProperty("type", out _)))) == true;

    // The before/after check of `oml review` on a change made with generic operations: a rule 7 risk or a new unique
    // index is a warning, as everywhere else (the user decides). Rules 2 to 6 are ProductionRules.Validate's, on every
    // apply.
    static void ReviewCheck(ProductionRules before, IESpace after, List<string> warnings)
    {
        foreach (var risk in before.Risks(after)
            .Where(r => !r.Info && (r.Rule == 7 || r.Text.StartsWith("unique index", StringComparison.Ordinal))))
            if ($"rule {risk.Rule}: {risk.Text}" is var warning && !warnings.Contains(warning)) warnings.Add(warning);
    }

    // Who said yes: --user-approved for both kinds, or the project's autoApprove.deletes and autoApprove.dataDeletion
    // (the launcher sets these from the project profile on every run). Null: nobody yet.
    static string? ApprovedBy(string kind, bool userApproved) => userApproved ? "--user-approved"
        : (kind == "delete" ? ProjectSettings.Current.AutoApproveDeletes : ProjectSettings.Current.AutoApproveData)
            ? (kind == "delete" ? "autoApprove.deletes" : "autoApprove.dataDeletion") : null;

    internal const string ApprovalNext =
        "Nothing was saved. Ask the user about each needsApproval item. On a yes, run the same apply again with --user-approved and a new staged path. On a no, take that part out of the spec.";
    const string ApprovalNextInPlace =
        "Nothing was changed. Ask the user about each needsApproval item. On a yes, run the same apply again with --user-approved. On a no, take that part out of the spec.";

    // Keys the data phase never reads (they are built after the scratch reload, or need no reload). Any other key,
    // even an empty list or one added to the spec later, keeps the reload.
    static readonly HashSet<string> LogicKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "serverActions", "serviceActions", "clientActions", "blocks", "screens", "edits", "restClients", "restServices",
        "timers",
            "processes",
            "clientVariables",
            "sessionVariables",
            "systemEvents",
            "onException",
            "globalExceptionHandler",
        "emails",
            "locales",
            "translations",
            "translate",
            "folders",
            "tidyFlows",
            "removeUnusedDependencies",
            "keepComments",
    };

    static bool LogicOnly(System.Text.Json.Nodes.JsonNode? raw) =>
        raw is System.Text.Json.Nodes.JsonObject spec && spec.All(p => LogicKeys.Contains(p.Key));

    // Same shape as Model.Grouped, so agents read oml's own warnings like the model's.
    // Non-empty style sheets of the source's screens, blocks, emails and themes, by key: a styleSheet in a spec
    // replaces the whole sheet, so a much smaller new sheet usually means the agent sent only its new rules.
    static Dictionary<string, (string label, string css)> StyleSheets(IESpace m) =>
        ProductionRules.Walk(m).Where(o => Reflect.Property(o, "StyleSheet") is not null)
            .Select(o => (o, css: Sheet(o)))
            .Where(x => !string.IsNullOrWhiteSpace(x.css))
            .GroupBy(x => x.o.GlobalKey.ToString()!)
                .ToDictionary(g => g.Key, g => (SheetLabel(g.First().o), g.First().css!));

    static string Arg(string path) => path.Contains(' ') ? "\"" + path + "\"" : path;

    static string? Sheet(IObjectSignature o)
    {
        try { return Reflect.Get(o, "StyleSheet") as string; }
        catch (System.Reflection.TargetInvocationException) { return null; } // a platform part that cannot be read has no sheet to protect
    }

    static string SheetLabel(IObjectSignature o) =>
        (o is OutSystems.Model.UI.IEmail ? "email" : Inspect.IsBlock(o) ? "block"
        : o is OutSystems.Model.UI.IScreenSignature ? "screen" : ElementPaths.Kind(o).Contains("Theme") ? "theme"
            : ElementPaths.Kind(o)) + " " + Model.NameOf(o);

    internal static IEnumerable<string> ShrunkStyleSheets(
        Dictionary<string, (string label, string css)> before, IESpace m)
    {
        foreach (var o in ProductionRules.Walk(m))
        {
            if (!before.TryGetValue(o.GlobalKey.ToString()!, out var old) || Sheet(o) is not string now
                || Reuse.Css(now) == Reuse.Css(old.css)) continue;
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
        return gone.Count == 0 ? ""
            : $", {gone.Count} selector{(gone.Count == 1 ? "" : "s")} gone ({string.Join(", ", gone)})";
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
            samples = g.Select(
                n => new { message = n.message, detail = (string?)null, owner = n.owner == "" ? null : n.owner }),
        });

    // Protect, Delete or Ignore, on a reference attribute only. False (and a problem) for anything else.
    internal static bool SetDeleteRule(
        IEntityAttribute attr, IBasicType type, AttrSpec a, string where, List<string> problems)
    {
        if (type is not IIdentifierType)
        {
            if (a.DeleteRule is null) return true;
            attr.Delete();
            problems.Add($"{where}: deleteRule applies only to a reference attribute (type '<Entity> Identifier')");
            return false;
        }
        if (Enum.TryParse<DeleteRule>(a.DeleteRule ?? "Protect", ignoreCase: true, out var rule))
        {
            attr.DeleteRule = rule;
            return true;
        }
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

    // An existing attribute listed again: length, decimals and mandatory are set as the spec says (a shorter length,
    // fewer decimals or a new mandatory setting on an entity attribute then needs the user's yes, rule 5). An entity
    // attribute's type never changes (rule 2); a structure attribute's may. Default, delete rule and JSON name go
    // through edits set.
    public static void Attribute(
        IESpace m, IAttribute old, AttrSpec a, JsonObject? raw, string where, List<string> problems)
    {
        if (Reuse.Has(raw, "type") && Model.Resolve(m, a.Type, new List<string>(), where) is { } type
            && Model.Describe(m, type) != Model.Describe(m, old.DataType))
        {
            if (old is IEntityAttribute)
                problems.Add(
                    $"{where}: " + ProductionRules.Forbidden(
                        $"'{where}' is an existing attribute (a column with production data); changing its data type ({Model.Describe(m, old.DataType)} to {a.Type}) can lose that data."));
            else old.DataType = type;
        }
        if (a.Length is { } length && length != old.Length) old.Length = length;
        if (a.Decimals is { } decimals && decimals != old.Decimals) old.Decimals = decimals;
        if (Reuse.Has(raw, "mandatory") && a.Mandatory != old.IsMandatory) old.IsMandatory = a.Mandatory;
        var other = new List<string>();
        if (a.Default is not null && Reuse.Norm(a.Default) != Reuse.Norm(old.DefaultValue?.Text)) other.Add("default");
        if (a.DeleteRule is not null && old.DataType is IIdentifierType
            && !(Reflect.Get(old, "DeleteRule")?.ToString() ?? "")
                .Equals(a.DeleteRule, StringComparison.OrdinalIgnoreCase)) other.Add("deleteRule");
        if (a.JsonName is not null && Reflect.Property(old, "NameInJSON") is not null
            && (Reflect.Get(old, "NameInJSON") as string ?? "") != a.JsonName) other.Add("jsonName");
        if (other.Count > 0)
            problems.Add(
                Reuse.Changed(
                    $"{where}: attribute", other, "Change it with an edits \"set\" op, or by hand in Service Studio."));
        // A description is documentation only: it is applied, as for the entity itself.
        if (a.Description is not null) old.Description = a.Description;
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
                .GroupBy(e => e.module)
                    .ToDictionary(
                        g => g.Key,
                        g => g.Select(e => e.name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray()),
        };
    }

    // Multiset difference keyed by (Id, Message, Detail): pre-existing errors are never blamed on this change, and the
    // samples of a new one show the new occurrence (a warning id and message can repeat with another element in
    // Detail).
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
