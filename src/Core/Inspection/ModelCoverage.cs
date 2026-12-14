using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json.Nodes;
using OmlCli.Core.Authoring;
using OmlCli.Shared;
using OmlCli.Shared.Terminal;

namespace OmlCli.Core.Inspection;

// `oml model-coverage [--out <folder>]` (hidden, for maintainers): how much of the installed Model API a spec can
// change. Every public Model API interface reachable from IESpace (through property types, method return types, generic
// arguments, base interfaces and the interfaces that extend a reachable one) is listed with each of its members, and
// each member is classified:
//   covered     a spec key changes it: oml's apply code calls it (found in oml's own IL, starting from Apply), or the
//               generic `set` of edits and widget/node properties reaches it (Reflect.Plan: writable properties of a
//               type it converts, Set*(string) and Set*(bool) methods, on any element a path reaches).
//   rule        nothing in a spec changes it, and a production rule (skill/rules.md) forbids the change.
//   read-only   a getter-only property or a query method (Get*, Is*, Find*, ...).
//   not-covered a member that changes the model and no spec key reaches; `reason` says what is missing.
// A covered member may still be refused or held for the user's yes on existing elements: `existingRule` names that
// rule. The rules come from the same tables ProductionRules enforces. Nothing here is written by hand per member, so a
// new Service Studio build gives a new file that can be diffed with the old one.
static partial class ModelCoverage
{
    static readonly string[] Assemblies =
    {
        "OutSystems.Model.V1",
            "ServiceStudio.PluginAPI",
            "ServiceStudio.Plugin.NRWidgets",
            "ServiceStudio.Plugin.Widgets",
        "ServiceStudio.Plugin.REST", "ServiceStudio.Plugin.RESTService", "ServiceStudio.Plugin.SOAP",
    };

    // Query verbs: a method whose name starts with one of these reads the model.
    static readonly string[] ReadVerbs =
    {
        "Get",
            "Find",
            "Is",
            "Has",
            "Can",
            "Contains",
            "Try",
            "Equals",
            "ToString",
            "Lookup",
            "Resolve",
            "Validate",
            "Count",
        "Exists", "Describe", "Compare", "Matches", "Evaluate", "Calculate", "Compute", "Serialize", "Export", "Format",
        "Search", "Query", "List", "Enumerate", "Inspect", "Check", "Should", "Needs", "Allows", "Supports", "As", "To",
        "Accept", "Visit", "Dispose", "Load", "Read", "Clone", "Parse", "Build", "Enter", "Begin", "End", "Using",
    };

    // oml's source files (src/Core) and the spec keys their code serves. The file of each method comes from
    // OmlCli.Core.pdb; without it the outermost class name stands in. A file not listed shows as "apply (<file>)".
    static readonly (string file, string keys)[] FileKeys =
    {
        ("Apply", "entities, structures"), ("EntityOptions", "entities"), ("StaticEntities", "staticEntities"),
        ("Builder", "actions and flows"), ("ListLambdas", "flow nodes (list actions)"), ("Queries", "aggregate"),
        ("Sql", "sql"), ("SqlSelect", "sql"), ("Rest", "restClients, restServices"), ("RestImport", "restClients"),
        ("OpenApi", "restServices"), ("Emails", "emails, sendEmail"), ("ExternalSites", "externalSites"),
        ("Edits", "edits"), ("FieldMappings", "edits"), ("WebUi", "screens, blocks [Traditional Web]"),
        ("UiFlows", "uiFlows"), ("BlockEvents", "events, triggerEvent"), ("Tests", "tests"), ("TestScaffold", "tests"),
        ("ProcessFlow", "processes"), ("Platform", "timers, roles, siteProperties"), (
            "LogicExtensions", "clientVariables, sessionVariables, systemEvents, onException"),
        ("Content", "images, scripts, themes, resources, folders, locales, translations"), ("ImageAssets", "images"),
        ("ModuleSettings", "module"), ("ModuleReferences", "references"), ("Reuse", "copy"), (
            "Reuse.Builder", "copy"), ("Apply.Reuse", "copy"), ("Packages", "copy"),
        ("Scaffolding", "template"), ("TemplateCreation", "template"), ("Templates", "layout, template"),
        ("EntityDiagrams", "entityDiagrams"), ("Extensions", "extensions"), ("ExtensionTypes", "extensions"),
        ("FlowLayout", "tidyFlows"),
        ("DataDeletion", "edits.delete"), ("ElementPaths", "edits"), ("Reflect", "edits.set"),
        ("Authorship", "apply (authorship)"), ("NameClash", "apply (names)"), ("History", "apply (history)"),
        ("StudioUi", "screens, blocks"),
    };

    // Method token -> source file stem, from the portable PDB next to OmlCli.Core.dll.
    static Dictionary<int, string> SourceFiles(Assembly core)
    {
        var map = new Dictionary<int, string>();
        var pdb = Path.ChangeExtension(core.Location, ".pdb");
        if (!File.Exists(pdb)) return map;
        using var stream = File.OpenRead(pdb);
        using var provider = System.Reflection.Metadata.MetadataReaderProvider.FromPortablePdbStream(stream);
        var reader = provider.GetMetadataReader();
        foreach (var h in reader.MethodDebugInformation)
        {
            var info = reader.GetMethodDebugInformation(h);
            var document = info.Document;
            if (document.IsNil)
                foreach (var point in info.GetSequencePoints()) { document = point.Document; break; }
            if (document.IsNil) continue;
            var name = reader.GetString(reader.GetDocument(document).Name);
            map[System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(h.ToDefinitionHandle())] =
                Path.GetFileNameWithoutExtension(name.Replace('\\', '/').Split('/')[^1]);
        }
        return map;
    }

    // What Refs.Find resolves by name, so a property of one of these types (or a base of one) takes an element name in
    // `set`. Keep in step with Refs.Owned.
    static readonly string[] ReferableTypes =
    {
        "OutSystems.Model.Logic.IServerAction",
            "OutSystems.Model.Logic.IClientAction",
            "OutSystems.Model.Logic.IServiceAction",
        "OutSystems.Model.Logic.IRole", "OutSystems.Model.Logic.IUserException", "OutSystems.Model.Logic.IException",
        "OutSystems.Model.Data.IEntity", "OutSystems.Model.Data.IStaticEntity", "OutSystems.Model.Data.IStructure",
        "OutSystems.Model.UI.IImage", "OutSystems.Model.UI.IScript", "OutSystems.Model.Data.IResource",
        "OutSystems.Model.UI.Mobile.IMobileTheme",
            "OutSystems.Model.UI.Web.IWebTheme",
            "OutSystems.Model.UI.Mobile.IMobileScreen",
        "OutSystems.Model.UI.Mobile.IMobileBlock",
            "OutSystems.Model.UI.Web.IWebScreen",
            "OutSystems.Model.UI.Web.IWebBlock",
        "OutSystems.Model.Processes.IProcess", "OutSystems.Model.Processes.ITimer",
    };

    // Rules on existing elements, from the tables ProductionRules enforces. (interface name or "*", member, rule, why)
    static IEnumerable<(string iface, string member, int rule, string why)> RuleTable()
    {
        // Rule 2, always refused: an existing entity attribute is never renamed, retyped or deleted.
        yield return ("IEntityAttribute", "Name", 2, "an existing attribute is never renamed");
        yield return ("IEntityAttribute", "Delete", 2, "an existing attribute and its data are never deleted");
        foreach (var p in ProductionRules.AttributeShape)
            yield return ("IEntityAttribute", p, p == "DataType" ? 2 : 5, p == "DataType"
                ? "an existing attribute's data type never changes"
                : "a shorter length, fewer decimals, a new mandatory setting or an auto number change needs the user's yes");
        // Rule 2 for entities; rule 3 (the user's yes) for every other existing element. Renames are allowed.
        foreach (var c in ProductionRules.ContractTypes)
            yield return (
                c,
                "Delete",
                c.Contains("Entity") ? 2 : 3,
                c.Contains("Entity") ? "an existing entity and its data are never deleted"
                    : "deleting an existing element needs the user's yes");
        foreach (var p in ProductionRules.EntityDataRisk)
            yield return ("IEntity", p, 5, "changes how existing rows are keyed: needs the user's yes");
        yield return ("ISQLNode", "Statement", 6, "SQL that changes data needs the user's yes");
    }

    // Members that change the model but are not a change a spec should make, and why. By member name.
    static string? OutOfScope(string member) => member switch
    {
        _ when History.IsField(member) => "history field: Service Studio records who changed what and when",
        "Close" or "Save" or "Lock" or "Unlock" or "Dispose" or "DoReadOperation" or "ForceValidate"
            or "SaveTextResources" =>
            "a session or file operation, not a change to the module",
        "RefreshReferences"
            or "RefreshDependencies" => "refreshes references to producer modules: `oml references` does it, after the user says yes (rule 10)",
        "Merge" => "Service Studio's Compare and Merge of two versions, not a spec change",
        "CreateMetadata" or "CreateInitialMetadata"
            or "CreateMissingMetadata" => "metadata other tools keep on an element (managedBy), not part of the module's behavior",
        "AddUsage" or "RemoveUsage" => "Service Studio's own feature-usage tracking",
        "CreateNewKeyBasedOnThis" or "SubstituteAndSimplify" => "returns a new value and changes nothing in the module",
        "Hash" => "set by Service Studio when it refreshes a reference",
        "Hidden" => "a validation message flag in Service Studio's UI, not part of the module",
        _ => null,
    };

    // Namespaces to areas, first match wins.
    static readonly (string prefix, string area)[] Areas =
    {
        ("OutSystems.Model.Logic.Aggregates", "data queries"), ("OutSystems.Model.Logic.Nodes", "logic"), (
            "OutSystems.Model.Logic", "logic"),
        ("OutSystems.Model.Data", "data"), ("OutSystems.Model.Types", "data"), (
            "OutSystems.Model.Processes", "processes"),
        ("OutSystems.Model.UI.Web", "UI (Traditional Web)"), (
            "OutSystems.Model.UI.Mobile", "UI (Reactive and Mobile)"), ("OutSystems.Model.UI", "UI (shared)"),
        ("OutSystems.Model.Integrations", "integrations"), ("ServiceStudio.Plugin.REST", "integrations"), (
            "ServiceStudio.Plugin.SOAP", "integrations"),
        ("ServiceStudio.Plugin.NRWidgets", "UI (Reactive and Mobile)"), (
            "ServiceStudio.Plugin.Widgets", "UI (Traditional Web)"),
        ("ServiceStudio.Plugin", "plugins"), ("OutSystems.Model.Applications", "module"), (
            "OutSystems.Model", "module"),
    };
    static string Area(Type t) =>
        Areas.FirstOrDefault(a => (t.Namespace ?? "").StartsWith(a.prefix, StringComparison.Ordinal)).area ?? "other";

    public static int? Run(List<string> args)
    {
        string? outDir = null;
        for (var i = 1; i < args.Count; i++)
            if (args[i] == "--out" && i + 1 < args.Count) outDir = args[++i];
            else return null;
        Model.Services();
        var report = Build();
        if (outDir is null)
        {
            TerminalOutput.PrintNodeRaw(
                new JsonObject
                {
                    ["build"] = report["build"]!.DeepClone(),
                    ["areas"] = report["areas"]!.DeepClone(),
                    ["total"] = report["total"]!.DeepClone()
                });
            return 0;
        }
        Directory.CreateDirectory(outDir);
        var json = Path.Combine(outDir, "coverage.json");
        File.WriteAllText(json, report.ToJsonString(JsonOutput.EscapedIndented) + "\n");
        var md = Path.Combine(outDir, "coverage.md");
        File.WriteAllText(md, Markdown(report));
        TerminalOutput.PrintNodeRaw(
            new JsonObject { ["written"] = new JsonArray(json, md), ["total"] = report["total"]!.DeepClone() });
        return 0;
    }

    sealed record Member(
        Type type, string name, string kind, string signature, MemberInfo info, bool change, bool writable);

    internal static JsonObject Build()
    {
        var api = ApiTypes();
        var reachable = Reachable(api);
        var (calls, names) = OmlCalls();
        var rules = RuleTable().ToList();
        var objectSignature = typeof(OutSystems.Model.IObjectSignature);
        var referable = ReferableTypes.Select(n => api.FirstOrDefault(t => t.FullName == n)).OfType<Type>().ToList();

        var types = new JsonArray();
        var totals = new Dictionary<string, Dictionary<string, int>>();
        foreach (var t in reachable.OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            var members = Members(t).ToList();
            var list = new JsonArray();
            var isElement = objectSignature.IsAssignableFrom(t);
            foreach (var m in members)
            {
                var (entry, status) = MemberEntry(t, m, isElement, calls, names, rules, referable);
                list.Add(entry);
                var area = Area(t);
                if (!totals.TryGetValue(area, out var c)) totals[area] = c = new();
                Bump(c, "members"); Bump(c, status);
                if (m.change) Bump(c, "changes");
                if (status == "covered" && entry["existingRule"] is not null) Bump(c, "coveredWithRule");
            }
            if (!totals.TryGetValue(Area(t), out var tc)) totals[Area(t)] = tc = new();
            Bump(tc, "types");
            types.Add(new JsonObject
            {
                ["type"] = t.FullName,
                ["area"] = Area(t),
                ["assembly"] = t.Assembly.GetName().Name,
                ["element"] = isElement,
                ["members"] = list,
            });
        }
        var areas = new JsonObject();
        var total = new Dictionary<string, int>();
        foreach (var (area, c) in totals.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            areas[area] = Counts(c);
            foreach (var (k, v) in c) total[k] = total.GetValueOrDefault(k) + v;
        }
        return new JsonObject
        {
            ["build"] = Model.InstalledBuild(),
            ["generatedBy"] = "oml model-coverage --out tests/model-api",
            ["statuses"] = new JsonObject
            {
                ["covered"] =
                    "a spec key changes it (keys); existingRule: refused, or held for the user's yes, on elements that existed before the spec",
                ["rule"] = "no spec key changes it and a production rule refuses it or holds it for the user's yes",
                ["read-only"] = "a getter-only property or a query method",
                ["not-covered"] = "changes the model, no spec key reaches it (reason)",
                ["out-of-scope"] = "changes the model but is not a change a spec should make (reason)",
            },
            ["areas"] = areas,
            ["total"] = Counts(total),
            ["types"] = types,
        };
    }

    // One member's coverage entry and its status: read-only, out-of-scope, covered, rule or not-covered.
    static (JsonObject entry, string status) MemberEntry(
        Type t,
        Member m,
        bool isElement,
        Dictionary<MemberInfo, HashSet<string>> calls,
        Dictionary<string, List<NameUse>> names,
        List<(string iface, string member, int rule, string why)> rules, List<Type> referable)
    {
        var entry = new JsonObject { ["member"] = m.name, ["kind"] = m.kind, ["signature"] = m.signature };
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        if (calls.TryGetValue(m.info, out var users)) foreach (var u in users) keys.Add(u);
        var outOfScope = m.change ? OutOfScope(m.name) : null;
        // Called by name: a method through Reflect.Call or CallGeneric; a property where oml writes one by name.
        if (m.change && outOfScope is null && names.TryGetValue(m.name, out var uses))
            foreach (var u in uses.Where(
                u => Means(u, t, m.kind == "property", isElement) && (m.kind == "method" || u.writesProperty)))
                keys.Add(u.keys + " (by name)");
        // The generic set (Reflect.Plan): any element a path reaches.
        string? setGap = null;
        if (m.change && isElement && outOfScope is null)
        {
            if (m.kind == "property" && m.writable)
            {
                if (SetConverts(((PropertyInfo)m.info).PropertyType, referable) is { } gap) setGap = gap;
                else keys.Add("edits.set");
            }
            else if (m.kind == "method" && m.name.StartsWith("Set", StringComparison.Ordinal) && m.info is MethodInfo mi
                     && !mi.IsGenericMethodDefinition && mi.GetParameters() is [{ } p]
                         && (p.ParameterType == typeof(string) || p.ParameterType == typeof(bool)))
                keys.Add("edits.set");
            // The generic add (Builder.AddOp): a Create* factory of an element whose arguments Reflect.Convert takes
            // (a new key is made for an IKey); a generic Create*<T>() with T the type to make.
            else if (m.kind == "method" && m.name.StartsWith("Create", StringComparison.Ordinal)
                && m.info is MethodInfo factory
                     && factory.GetParameters()
                         .All(
                             x =>
                                 x.ParameterType == typeof(OutSystems.Model.IKey)
                                 || SetConverts(x.ParameterType, referable) is null))
                keys.Add("edits.add");
        }
        // The generic move (Builder.Position): the order operations of an ordered list.
        if (t.IsGenericTypeDefinition && t.Name == "ISequence`1" && m.name.StartsWith("Move", StringComparison.Ordinal))
            keys.Add("edits.move");
        var rule =
            rules.FirstOrDefault(
                r =>
                    r.member
                    == (m.name.StartsWith("Set", StringComparison.Ordinal) && m.kind == "method" && m.name.Length > 3
                    ? m.name[3..] : m.name)
            && (r.iface == "*" || t.Name == r.iface || t.Name == r.iface + "Signature"
                || t.GetInterfaces().Any(i => i.Name == r.iface || i.Name == r.iface + "Signature")));
        string status;
        if (!m.change) status = "read-only";
        else if (outOfScope is not null) status = "out-of-scope";
        else if (keys.Count > 0) status = "covered";
        else if (rule.member is not null) status = "rule";
        else status = "not-covered";
        entry["status"] = status;
        if (keys.Count > 0) entry["keys"] = new JsonArray(keys.Select(k => (JsonNode?)k).ToArray());
        if (rule.member is not null && m.change)
            entry[status == "covered" ? "existingRule" : "rule"] = $"rule {rule.rule}: {rule.why}";
        if (status == "not-covered")
            entry["reason"] =
                setGap ?? (isElement ? "no spec key calls it" : "not an element: no element path reaches it");
        if (status == "out-of-scope") entry["reason"] = outOfScope;
        return (entry, status);
    }

    static void Bump(Dictionary<string, int> c, string k) => c[k] = c.GetValueOrDefault(k) + 1;
    static JsonObject Counts(Dictionary<string, int> c)
    {
        var o = new JsonObject();
        foreach (var k in new[]
        {
            "types",
            "members",
            "read-only",
            "changes",
            "out-of-scope",
            "covered",
            "coveredWithRule",
            "rule",
            "not-covered"
        }) o[k] = c.GetValueOrDefault(k);
        // Percent of the changes a spec should be able to make (out-of-scope members left out).
        var changes = c.GetValueOrDefault("changes") - c.GetValueOrDefault("out-of-scope");
        o["coveredPercent"] = changes == 0 ? 0 : Math.Round(100.0 * c.GetValueOrDefault("covered") / changes, 1);
        return o;
    }

    // What Reflect.Plan converts for a property of this type, or why it cannot.
    static string? SetConverts(Type type, List<Type> referable)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        // What Reflect.Convert takes: see there.
        if (t == typeof(string) || t == typeof(bool) || t == typeof(int) || t == typeof(long) || t == typeof(decimal)
            || t == typeof(double)
            || t == typeof(float) || t == typeof(DateTime) || t.IsEnum) return null;
        if (typeof(OutSystems.Model.Types.ITypeSignature).IsAssignableFrom(t)) return null;
        if (referable.Any(r => t.IsAssignableFrom(r))) return null;
        // Any other element: by name or { "element": "<path>" }.
        if (t.IsInterface && IsApi(t)) return null;
        return $"set cannot convert a value to {Short(t)}";
    }

    static string Short(Type t) => t.IsGenericType
        ? t.Name[..t.Name.IndexOf('`')] + "<" + string.Join(", ", t.GetGenericArguments().Select(Short)) + ">" : t.Name;

    // Plugin API parts that extend Service Studio itself (descriptors, drag and drop, commands), not the model.
    static readonly string[] NotModel = [".Descriptors", ".DragDrop", ".Commands"];

    internal static List<Type> ApiTypes()
    {
        var context = AssemblyLoadContext.GetLoadContext(typeof(ModelCoverage).Assembly)!;
        var all = new List<Type>();
        foreach (var name in Assemblies)
        {
            Assembly asm;
            try { asm = context.LoadFromAssemblyName(new AssemblyName(name)); }
            catch (FileNotFoundException) { continue; }
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.OfType<Type>().ToArray(); }
            all.AddRange(
                types.Where(
                    t =>
                        t.IsInterface && t.IsPublic
                        && (t.Namespace?.StartsWith("OutSystems.Model", StringComparison.Ordinal) == true
                        || t.Namespace?.StartsWith("ServiceStudio.Plugin", StringComparison.Ordinal) == true)
                && !NotModel.Any(n => t.Namespace!.Contains(n, StringComparison.Ordinal))));
        }
        return all;
    }

    static HashSet<Type> Reachable(List<Type> api)
    {
        var known = api.ToHashSet();
        var root = api.First(t => t.FullName == "OutSystems.Model.IESpace");
        var seen = new HashSet<Type>();
        var pending = new Queue<Type>();
        void Visit(Type? t)
        {
            if (t is null) return;
            if (t.IsArray || t.IsByRef) { Visit(t.GetElementType()); return; }
            if (t.IsGenericType) foreach (var a in t.GetGenericArguments()) Visit(a);
            if (t.IsGenericParameter) { foreach (var c in t.GetGenericParameterConstraints()) Visit(c); return; }
            var def = t.IsGenericType ? t.GetGenericTypeDefinition() : t;
            if (known.Contains(def) && seen.Add(def)) pending.Enqueue(def);
        }
        Visit(root);
        while (pending.TryDequeue(out var t))
        {
            foreach (var b in t.GetInterfaces()) Visit(b);
            foreach (var sub in api.Where(x => x != t && t.IsAssignableFrom(x))) Visit(sub);
            foreach (var p in SafeProperties(t)) Visit(p.PropertyType);
            foreach (var m in SafeMethods(t))
            {
                try { Visit(m.ReturnType); } catch (Exception) { } // a return type that cannot load on this build: reflection throws many kinds
                if (m.IsGenericMethodDefinition) foreach (var g in m.GetGenericArguments()) Visit(g);
            }
        }
        return seen;
    }

    const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    // Reflection over a type whose dependencies do not load throws TypeLoadException, FileNotFoundException and others:
    // such a type has no members here.
    static PropertyInfo[] SafeProperties(Type t)
    {
        try { return t.GetProperties(Declared); }
        catch (Exception)
        {
            return [];
        }
    }
    static MethodInfo[] SafeMethods(Type t)
    {
        try
        {
            return t.GetMethods(Declared).Where(m => !m.IsSpecialName).ToArray();
        }
        catch (Exception) { return []; }
    }

    static IEnumerable<Member> Members(Type t)
    {
        foreach (var p in SafeProperties(t).OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            var writable = p.CanWrite && p.SetMethod?.IsPublic == true;
            yield return new(
                t,
                p.Name,
                "property",
                Signature(() => $"{Short(p.PropertyType)} {p.Name} {{ get;{(writable ? " set;" : "")} }}"),
                p,
                writable,
                writable);
        }
        foreach (var m in SafeMethods(t).OrderBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.GetParameters().Length))
        {
            var read =
                ReadVerbs.Any(
                    v =>
                        m.Name.StartsWith(v, StringComparison.Ordinal)
                        && (m.Name.Length == v.Length || char.IsUpper(m.Name[v.Length])));
            yield return new(
                t,
                m.Name,
                "method",
                Signature(
                    () =>
                        $"{Short(m.ReturnType)} {m.Name}{(m.IsGenericMethodDefinition ? "<" + string.Join(", ", m.GetGenericArguments().Select(a => a.Name)) + ">" : "")}({string.Join(", ", m.GetParameters().Select(x => Short(x.ParameterType) + " " + x.Name))})"),
                m,
                !read,
                false);
        }
    }

    static string Signature(Func<string> f) { try { return f(); } catch (Exception) { return "?"; } } // a signature type that cannot load

}
