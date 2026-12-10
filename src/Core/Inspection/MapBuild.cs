using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OmlCli.Core.Authoring;
using OmlCli.Core.Checks;
using OmlCli.Core.Commands;
using OmlCli.Shared;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.Logic;
using OutSystems.Model.Logic.Nodes;
using OutSystems.Model.Processes;
using OutSystems.Model.Types;

namespace OmlCli.Core.Inspection;

// `oml map build <project> [--in <folder|file.oap|file.oml>]... [--app <Name>]...`: an application map of every module of
// a project, for agents to query without loading modules (`oml map overview|uses|impact|data|api`, in the launcher).
// The map holds what Service Studio itself sees: references, the public elements, every flow's calls (actions, REST
// methods, entity actions, process launches), the uses of actions outside the flows (screen and block expressions,
// properties), aggregate sources, assignments and argument expressions (the lineage of an API's output into an entity
// attribute and into the next API's input), processes (launch on an entity event, the launch action, the activities),
// timers, REST methods with their sample request and response, structures and entities.
// One file per input file, so a rebuild reads only the inputs whose bytes changed. Read only: no module is saved.
static class MapBuild
{
    // 2: a file with a module that could not be read is marked partial and read again (1.16.0 kept such files as complete).
    // 3: calls also hold actions used as functions in expressions ("function") and $actions of JavaScript nodes
    // ("javascript"); a file read by an older schema is read again, and the map queries call it stale until then.
    // 4: a call to a screen's or block's own action holds that action's path (schema 3 files have none, so a module
    // action and same-named screen actions looked alike).
    // 5: uses of an action outside the flows (otherUses: expressions on screens and blocks, properties that name it) and
    // the actions whose uses could not be read (usesUnread); schema 4 left a function used only on a screen unused. Also
    // the module's own actions (actions), so a copy of a module older than an action is not taken for "nothing uses it".
    internal const string Schema = "5";
    static readonly Regex ProjectName = new("^[a-z0-9][a-z0-9-]{0,39}$", RegexOptions.CultureInvariant);

    internal static string Root => Locations.Maps;

    public static int Run(List<string> args)
    {
        // args: map build <project> [--in x]... [--app y]...
        if (args.Count < 3 || args[2].StartsWith("--", StringComparison.Ordinal))
            throw new CliError("Usage: oml map build <project> [--in <folder|file.oap|file.oml>]... [--app <Name>]...", 2);
        var project = args[2].ToLowerInvariant();
        if (!ProjectName.IsMatch(project)) throw new CliError($"Project name '{args[2]}': use 1-40 lower-case letters, digits and hyphens, such as falcon.", 2);
        var sources = new List<string>();
        var apps = new List<string>();
        for (var i = 3; i < args.Count; i++)
        {
            if (args[i] is not ("--in" or "--app") || i + 1 >= args.Count) throw new CliError($"map build accepts --in <folder|file> and --app <Name>; got {args[i]}.", 2);
            (args[i] == "--in" ? sources : apps).Add(args[++i]);
        }
        var folder = Path.Combine(Root, project);
        var projectFile = Path.Combine(folder, "project.json");
        var previous = File.Exists(projectFile) ? JsonNode.Parse(File.ReadAllText(projectFile)) as JsonObject : null;
        if (sources.Count == 0)
        {
            sources = (previous?["inputs"] as JsonArray)?.Select(x => x!.GetValue<string>()).ToList() ?? [];
            if (sources.Count == 0) throw new CliError($"The map '{project}' has no inputs yet. Give --in <folder of the project's .oap files>.", 2);
            if (apps.Count == 0) apps = (previous?["apps"] as JsonArray)?.Select(x => x!.GetValue<string>()).ToList() ?? [];
        }
        sources = sources.Select(Path.GetFullPath).ToList();
        foreach (var s in sources) if (!Directory.Exists(s) && !File.Exists(s)) throw new CliError($"Not found: {s}", 2);

        var files = sources.SelectMany(s => Directory.Exists(s)
                ? Directory.EnumerateFiles(s, "*", SearchOption.AllDirectories).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".oap" or ".oml")
                : [s])
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0) throw new CliError("No .oap or .oml file in the inputs.", 2);

        var store = Path.Combine(folder, "sources");
        Directory.CreateDirectory(store);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var (read, reused, warnings) = (new List<string>(), new List<string>(), new List<string>());
        var failed = new List<(string file, string reason)>();
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var appFilter = string.Join("|", apps.Order(StringComparer.OrdinalIgnoreCase));
        foreach (var file in files)
        {
            var key = Key(file);
            keep.Add(key + ".json");
            var target = Path.Combine(store, key + ".json");
            var hash = Sha(file);
            // The application oml studio pull wrote for a loose .oml (Architecture.ApplicationHint): a file that moved to
            // another application, or got one, is read again.
            var appHint = Path.GetExtension(file).Equals(".oml", StringComparison.OrdinalIgnoreCase) ? Architecture.ApplicationHint(file) : null;
            if (File.Exists(target) && JsonNode.Parse(File.ReadAllText(target)) is JsonObject old
                && old["sha256"]?.GetValue<string>() == hash && old["schema"]?.GetValue<string>() == Schema && old["apps"]?.GetValue<string>() == appFilter
                && old["appHint"]?.GetValue<string>() == appHint && old["partial"] is null)
            {
                // Same bytes, new write time (a project folder made again, a copy, an extract): the stored stamps follow the
                // file, or every map command would call the map stale for ever.
                var (size, mtime) = (new FileInfo(file).Length, File.GetLastWriteTimeUtc(file).Ticks);
                if (old["size"]?.GetValue<long>() != size || old["mtime"]?.GetValue<long>() != mtime || old["file"]?.GetValue<string>() != file)
                {
                    old["size"] = size; old["mtime"] = mtime; old["file"] = file;
                    File.WriteAllText(target, old.ToJsonString());
                }
                reused.Add(file);
                continue;
            }
            var facts = new JsonArray();
            var result = Architecture.Read([file], apps, null, new Dictionary<string, string>(), visit: (m, app) => facts.Add(Module(m, app)));
            // A file that could not be read is in failed, with its reason: not said a second time as a "Skipped" warning.
            warnings.AddRange(result.warnings.Where(w => !result.skipped.Any(x => w == $"Skipped {x.input}: {x.reason}")));
            // A file no module could be read from stays out of the map (and out of keep), so the next build tries it again.
            if (facts.Count == 0 && result.skipped.Count > 0) { keep.Remove(key + ".json"); failed.Add((file, result.skipped[0].reason)); continue; }
            // Some modules read, some not: the map keeps what was read, the file is marked partial and read again next time.
            foreach (var (input, reason) in result.skipped) failed.Add((input == file ? file : file + "!" + Path.GetFileName(input), reason));
            var doc = new JsonObject
            {
                ["schema"] = Schema,
                ["file"] = file,
                ["sha256"] = hash,
                ["size"] = new FileInfo(file).Length,
                ["mtime"] = File.GetLastWriteTimeUtc(file).Ticks,
                ["apps"] = appFilter,
                ["appHint"] = appHint,
                ["readAt"] = DateTime.UtcNow.ToString("O"),
                ["modules"] = result.document["modules"]!.DeepClone(),
                ["edges"] = result.document["edges"]!.DeepClone(),
                ["applications"] = result.document["applications"]!.DeepClone(),
                ["facts"] = facts,
                ["partial"] = result.skipped.Count > 0 ? true : null,
            };
            File.WriteAllText(target, doc.ToJsonString());
            read.Add(file);
        }
        if (read.Count + reused.Count == 0)
            throw new CliError("No module could be read: " + string.Join("; ", failed.Select(f => $"{Path.GetFileName(f.file)}: {f.reason}")), 1);
        // An input that is gone (or no longer in the inputs) leaves the map.
        var removed = Directory.EnumerateFiles(store, "*.json").Where(f => !keep.Contains(Path.GetFileName(f))).ToList();
        foreach (var f in removed) File.Delete(f);
        var info = new JsonObject
        {
            ["project"] = project,
            ["inputs"] = new JsonArray(sources.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
            ["apps"] = new JsonArray(apps.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
            ["builtAt"] = DateTime.UtcNow.ToString("O"),
            ["files"] = files.Count,
            // The inputs that could not be read and why (a module OutSystems protects, say): oml studio uses tells "not in the map"
            // from "its file could not be read", which a pull and a rebuild do not fix.
            ["failed"] = new JsonArray(failed.Select(f => (JsonNode)new JsonObject { ["file"] = f.file, ["module"] = Path.GetFileNameWithoutExtension(f.file.Split('!')[^1]), ["reason"] = f.reason }).ToArray()),
        };
        File.WriteAllText(projectFile, info.ToJsonString(JsonOutput.EscapedIndented));
        // The current folder remembers its project, so later map commands here need no --project.
        try
        {
            Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, ".oml"));
            File.WriteAllText(Path.Combine(Environment.CurrentDirectory, ".oml", "map.json"), new JsonObject { ["project"] = project }.ToJsonString() + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { warnings.Add("Could not write .oml/map.json in this folder: give --project <name> to later map commands."); }
        return Cli.Emit(new
        {
            project,
            map = folder,
            files = files.Count,
            read = read.Count,
            reused = reused.Count,
            removed = removed.Count,
            failed = failed.Select(f => new { file = f.file, reason = f.reason }).ToArray(),
            warnings,
            seconds = Math.Round(watch.Elapsed.TotalSeconds, 1),
            next = $"oml map overview --project {project}",
        });
    }

    static string Key(string file) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(file.ToLowerInvariant()))).ToLowerInvariant()[..16];

    static string Sha(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    // ---- one module ----

    static string Name(object? o) => o is null ? "" : Model.NameOf(o) ?? "";

    // A timer's facts; a part the model cannot read is left blank (an action that cannot be read is then no timer use: the
    // referers of the action keep it as a use outside the flows, see ActionUsesOf).
    static JsonObject TimerFact(object t)
    {
        static string? Read(Func<string?> read) { try { return read(); } catch (Exception e) when (CannotRead(e)) { return null; } }
        var run = TimerAction(t);
        return new JsonObject
        {
            ["name"] = Read(() => Name(t)) ?? "",
            ["action"] = run is null ? "" : Read(() => Name(run)) ?? "",
            ["actionModule"] = run is null ? null : Read(() => Owner(run!)),
            ["schedule"] = Read(() => Reflect.Get(t, "Schedule") as string),
        };
    }

    static object? TimerAction(object timer)
    {
        try { return Reflect.Get(timer, "Action"); }
        catch (Exception e) when (CannotRead(e)) { return null; }
    }

    // The module that owns an element: this module, or the reference it comes from.
    static string Owner(object element)
    {
        for (var o = element as IObjectSignature; o is not null; o = o.Parent)
            if (o is IESpace || o is IReference) return Name(o);
        return "";
    }

    internal static JsonObject Module(IESpace m, string app)
    {
        var name = Name(m);
        var restMethods = new Dictionary<object, (string api, string method)>(ReferenceEqualityComparer.Instance);
        var consumed = new JsonArray();
        foreach (var integration in RestModel.Integrations(m, false))
        {
            var methods = new JsonArray();
            foreach (var a in RestModel.Actions(integration))
            {
                restMethods[a] = (Name(integration), Name(a));
                methods.Add(new JsonObject
                {
                    ["name"] = Name(a),
                    ["verb"] = Reflect.Get(a, "HTTPMethod")?.ToString(),
                    ["url"] = Reflect.Get(a, "URLPath") as string,
                    ["inputs"] = Params(m, Reflect.Get(a, "InputParameters"), "InputPlacement", Reflect.Get(a, "URLPath") as string),
                    ["outputs"] = Params(m, Reflect.Get(a, "OutputParameters"), "OutputPlacement", null),
                    ["sampleRequest"] = Clip(Reflect.Get(a, "SampleRequest") as string),
                    ["sampleResponse"] = Clip(Reflect.Get(a, "SampleResponse") as string),
                });
            }
            // The structures the API brought with it (CrmApiCustomerDto): what its requests and responses hold.
            var dtos = new JsonArray(((Reflect.Get(integration, "Structures") as System.Collections.IEnumerable)?.Cast<object>() ?? []).OfType<IStructureSignature>()
                .Select(d => (JsonNode)new JsonObject { ["name"] = Name(d), ["attributes"] = Attributes(m, (Reflect.Get(d, "Attributes") as System.Collections.IEnumerable)?.Cast<object>().OfType<IAttribute>() ?? [], null) }).ToArray());
            // The model gives an API's methods and structures in no fixed order: by name, as every fact list (see Sorted).
            consumed.Add(new JsonObject { ["name"] = Name(integration), ["baseUrl"] = Reflect.Get(integration, "BaseURL") as string, ["methods"] = Sorted(methods, "name"), ["structures"] = Sorted(dtos, "name") });
        }
        var exposed = new JsonArray(RestModel.Integrations(m, true).Select(i => (JsonNode)new JsonObject
        {
            ["name"] = Name(i),
            ["methods"] = Sorted(new JsonArray(RestModel.Actions(i).Select(a => (JsonNode)new JsonObject
            {
                ["name"] = Name(a),
                ["verb"] = Reflect.Get(a, "HTTPMethod")?.ToString(),
                ["url"] = Reflect.Get(a, "URLPath") as string,
            }).ToArray()), "name"),
        }).ToArray());

        var flows = new JsonArray();
        var actionUses = ActionUsesOf(m);
        var placed = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var called = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var (owner, kind) in Flows(m))
            if (Flow(m, owner, kind, restMethods, actionUses.InFlow, placed, called) is { } f) flows.Add(f);
        // A call node no flow recorded (its flow is not one Flows() lists, or the node could not be read): its call is kept
        // with its holder, as a use outside the flows.
        foreach (var (node, action) in actionUses.CallNodes)
            if (!called.Contains(node)) actionUses.Outside.Add((node, "reference", action));
        // A node with a use that sits in no flow the map reads (a screen's own aggregate): the use is kept with its screen.
        foreach (var (node, list) in actionUses.InFlow)
            if (!placed.Contains(node))
                foreach (var (action, type) in list) actionUses.Outside.Add((node, type == "function" ? "expression" : type, action));

        var processes = new JsonArray();
        foreach (IProcess p in m.Processes)
        {
            var trigger = p.LaunchOn;
            processes.Add(new JsonObject
            {
                ["name"] = Name(p),
                ["launchOn"] = trigger?.Entity is { } e && trigger.Action != EntityActionKind.None ? new JsonObject { ["entity"] = Name(e), ["event"] = trigger.Action.ToString() } : null,
                ["launchAction"] = Name(Reflect.Get(p, "LaunchProcessAction")),
                ["activities"] = Sorted(new JsonArray(p.Nodes.Select(n => (JsonNode)new JsonObject
                {
                    ["name"] = Name(n),
                    ["kind"] = ElementPaths.Kind(n),
                    ["startsOn"] = Reflect.Get(n, "StartOn") is ITrigger t && t.Entity is { } te ? Name(te) + " " + t.Action : null,
                    ["process"] = n is OutSystems.Model.Processes.Nodes.IExecuteProcessNode x ? Name(x.Process) : null,
                }).ToArray()), "name"),
            });
        }
        // actionModule: the module that owns the action the timer runs (this one, or a reference), so uses matches it by both.
        var timers = new JsonArray(m.Timers.Cast<object>().Select(t => (JsonNode)TimerFact(t)).ToArray());

        return new JsonObject
        {
            ["name"] = name,
            ["application"] = app,
            ["entities"] = Sorted(new JsonArray(m.Entities.Select(e => (JsonNode)new JsonObject
            {
                ["name"] = e.Name,
                ["public"] = e.Public,
                ["static"] = Reflect.Get(e, "EntityKind")?.ToString() == "Static",
                ["attributes"] = Attributes(m, e.Attributes.Cast<IAttribute>(), e.IdentifierAttribute),
            }).ToArray()), "name"),
            ["structures"] = Sorted(new JsonArray(m.Structures.Select(s => (JsonNode)new JsonObject
            {
                ["name"] = s.Name,
                ["public"] = Reflect.Get(s, "Public") is true,
                ["attributes"] = Attributes(m, s.Attributes.Cast<IAttribute>(), null),
            }).ToArray()), "name"),
            ["restConsumed"] = Sorted(consumed, "name"),
            ["restExposed"] = Sorted(exposed, "name"),
            ["processes"] = Sorted(processes, "name"),
            ["timers"] = Sorted(timers, "name"),
            ["flows"] = Sorted(flows, "path"),
            // The module's own actions: a query tells an action this copy of the module lacks (an older copy) from one
            // nothing uses, since an action with nothing in its flow has no flow here.
            ["actions"] = Sorted(new JsonArray(new[] { ("ServerActions", "ServerAction"), ("ClientActions", "ClientAction"), ("ServiceActions", "ServiceAction") }
                .SelectMany(x => Items(m, x.Item1).Select(a => (JsonNode)new JsonObject { ["name"] = Name(a), ["kind"] = x.Item2 })).ToArray()), "name"),
            ["otherUses"] = OtherUses(actionUses.Outside),
            ["usesUnread"] = new JsonArray(actionUses.Unread.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
        };
    }

    // The model lists elements in its load order, which differs between a package and the same module as a file: each
    // fact list is written in a fixed order (by name or path, ordinal), so the same module gives the same facts every build.
    static JsonArray Sorted(JsonArray list, string key) => new(list
        .Select(n => (n, key: (n as JsonObject)?[key] is JsonValue v && v.TryGetValue<string>(out var k) ? k : "", text: n?.ToJsonString() ?? ""))
        .OrderBy(x => x.key, StringComparer.Ordinal).ThenBy(x => x.text, StringComparer.Ordinal)
        .Select(x => x.n?.DeepClone()).ToArray());

    static string? Clip(string? s) => s is null || s.Length == 0 ? null : s; // whole: a cut sample is broken JSON for oml mock

    static JsonArray Attributes(IESpace m, IEnumerable<IAttribute> attributes, object? id) => new(attributes.Select(a =>
    {
        var o = new JsonObject { ["name"] = a.Name, ["type"] = Model.Describe(m, a.DataType) };
        if (a.Length is { } length) o["length"] = length;
        if (a.IsMandatory) o["mandatory"] = true;
        if (ReferenceEquals(a, id)) o["identifier"] = true;
        // The name a REST structure uses on the wire ("Name in JSON"), when the build exposes it.
        foreach (var p in a.GetType().GetProperties().Where(p => p.PropertyType == typeof(string) && p.Name.Contains("Json", StringComparison.OrdinalIgnoreCase)))
            if (p.GetValue(a) is string wire && wire.Length > 0 && wire != a.Name) { o["json"] = wire; break; }
        return (JsonNode)o;
    }).ToArray());

    // in: path, query, body or header. A consumed method keeps path and query inputs in its URL (/credits?CustomerId={CustomerId}).
    static JsonArray Params(IESpace m, object? list, string placement, string? url) => new((list as System.Collections.IEnumerable)?.Cast<object>().Select(p =>
    {
        var o = new JsonObject { ["name"] = Name(p), ["type"] = Model.Describe(m, Reflect.Get(p, "DataType") as ITypeSignature) };
        if (Reflect.Get(p, placement)?.ToString()?.Replace("Placement", "").ToLowerInvariant() is { } where)
        {
            var wireName = Reflect.Get(p, "OriginalName") as string is { Length: > 0 } w ? w : Name(p);
            o["in"] = where != "url" ? where : url is not null && url.IndexOf("{" + wireName + "}", StringComparison.Ordinal) is var at and >= 0
                && (url.IndexOf('?') < 0 || at < url.IndexOf('?')) ? "path" : "query";
        }
        if (Reflect.Get(p, "OriginalName") is string wire && wire.Length > 0 && wire != Name(p)) o["wire"] = wire;
        if (Reflect.Get(p, "IsMandatory") is true) o["mandatory"] = true;
        return (JsonNode)o;
    }).ToArray() ?? []);

    // Every flow of the module: actions, screen actions and preparations, process activities (automatic activities, and
    // the callbacks of processes and human activities). A flow is an owner with a Start node among its children.
    static IEnumerable<(IObjectSignature owner, string kind)> Flows(IESpace m)
    {
        var seen = new HashSet<IObjectSignature>();
        var pending = new Stack<IObjectSignature>(((IObjectSignature)m).Children);
        while (pending.TryPop(out var o))
        {
            if (o is IReference || !seen.Add(o)) continue;
            if (ElementPaths.Children(o).Any(c => c is IStartNode)) yield return (o, Architecture.ElementKind(o) is var k && k != "Other" ? k : ElementPaths.Kind(o));
            foreach (var c in o.Children) pending.Push(c);
        }
    }

    // A Reactive screen action has no outputs, and the model throws NotImplementedException when asked for them.
    static object? Parameters(object owner, string property)
    {
        try { return Reflect.Get(owner, property); }
        catch (Exception e) when ((e as System.Reflection.TargetInvocationException)?.InnerException is NotImplementedException || e is NotImplementedException) { return null; }
    }

    static string Text(object? expression) => expression is IExpression e ? (e.Text ?? "").Trim() : "";

    static IEnumerable<object> Items(object? owner, string property) =>
        owner is null ? [] : (Reflect.Get(owner, property) as System.Collections.IEnumerable)?.Cast<object>() ?? [];

    // Every use of an action that is not a call node's own Action. InFlow: the flow node that holds it, with "function"
    // (in an expression: an If's condition, an assignment, a call's argument, an aggregate's filter) or "reference" (the
    // node names it otherwise). Outside: a referer in no flow node, with "expression" (an Expression widget, Visible, a
    // style class, a block's argument, a site property's default) or "reference" (a property that names it, such as a
    // system event). Unread: the actions whose referers the model could not give (Module.Action): their uses are unknown.
    // A timer that runs the action is left out (the facts' timers hold it), and so is a referer inside a reference or the action
    // itself. A referer under a timer whose Action is not this action, or cannot be read, stays a use outside the flows ("reference"):
    // the timer facts may not name it.
    sealed class ActionUses
    {
        public readonly Dictionary<object, List<(object action, string type)>> InFlow = new(ReferenceEqualityComparer.Instance);
        public readonly List<(object referer, string type, object action)> Outside = [];
        public readonly SortedSet<string> Unread = new(StringComparer.Ordinal);
        // The call nodes whose own Action was left to Flow(): one Flow() did not record (a flow Flows() does not list, a node
        // that could not be read) is kept as a use outside the flows, so the action never looks unused.
        public readonly List<(object node, object action)> CallNodes = [];
    }

    static ActionUses ActionUsesOf(IESpace m)
    {
        var uses = new ActionUses();
        var timers = new HashSet<object>(m.Timers.Cast<object>(), ReferenceEqualityComparer.Instance);
        static IEnumerable<object> Actions(object holder) => Items(holder, "ServerActions").Concat(Items(holder, "ClientActions")).Concat(Items(holder, "ServiceActions"));
        foreach (var action in Actions(m).Concat(m.References.SelectMany(r => Actions(r))))
        {
            if (Referers(action) is not { } referers) { uses.Unread.Add(Owner(action) + "." + Name(action)); continue; }
            foreach (var referer in referers)
            {
                if (referer is IObjectSignature { WasDeleted: true }) continue;
                // The whole way up: a use inside the action itself (its own recursion) does not keep it from a delete.
                var (inExpression, skip, underTimer) = (false, false, false);
                IFlowNodeSignature? node = null;
                for (var (o, depth) = (referer, 0); o is not null && o is not IESpace && depth < 64; o = Parent(o), depth++)
                {
                    if (o is IReference || ReferenceEquals(o, action)) { skip = true; break; }
                    if (timers.Contains(o)) { if (TimerAction(o) is { } run && (ReferenceEquals(run, action) || run.Equals(action))) skip = true; else underTimer = true; break; }
                    if (node is null && o is IExpression) inExpression = true;
                    if (node is null && o is IFlowNodeSignature n) node = n;
                }
                if (skip) continue;
                if (underTimer) { uses.Outside.Add((referer, "reference", action)); continue; }
                if (node is null) { uses.Outside.Add((referer, inExpression ? "expression" : "reference", action)); continue; }
                // The call node's own Action is the call the flow records.
                if (!inExpression && node is IExecuteServerActionNode or IExecuteClientActionNode)
                {
                    if (!uses.CallNodes.Any(x => ReferenceEquals(x.node, node) && ReferenceEquals(x.action, action))) uses.CallNodes.Add((node, action));
                    continue;
                }
                var type = inExpression ? "function" : "reference";
                if (!uses.InFlow.TryGetValue(node, out var list)) uses.InFlow[node] = list = [];
                if (!list.Any(x => ReferenceEquals(x.action, action) && x.type == type)) list.Add((action, type));
            }
        }
        return uses;
    }

    static bool CannotRead(Exception e) => e is System.Reflection.TargetInvocationException or NullReferenceException or InvalidCastException or InvalidOperationException or NotImplementedException or NotSupportedException;

    // Who refers to an action; null when the model cannot say (no Referers on this build, or reading it failed).
    static List<object>? Referers(object action)
    {
        try { return Reflect.Property(action, "Referers") is not null && Reflect.Get(action, "Referers") is System.Collections.IEnumerable rs ? rs.Cast<object>().ToList() : null; }
        catch (Exception e) when (CannotRead(e)) { return null; }
    }

    static object? Parent(object o)
    {
        try { return Reflect.Property(o, "Parent") is null ? null : Reflect.Get(o, "Parent"); }
        catch (Exception e) when (CannotRead(e)) { return null; }
    }

    // The uses outside the flows, one entry per holder: the screen or block that holds them, else the module element
    // above them (a UI flow, a site property, a theme), else "(module)". node is the part inside the holder (a widget's
    // path) or the property that names the action (OnBeginWebRequest).
    static JsonArray OtherUses(List<(object referer, string type, object action)> outside)
    {
        var holders = new Dictionary<string, (string kind, List<JsonObject> calls)>(StringComparer.Ordinal);
        foreach (var (referer, type, action) in outside)
        {
            var (path, kind, node) = ("(module)", "Module", "");
            try { (path, kind, node) = Holder(referer, action); }
            catch (Exception e) when (CannotRead(e)) { }
            JsonObject call;
            try { call = Target(new JsonObject { ["node"] = node, ["type"] = type }, action); }
            catch (Exception e) when (CannotRead(e)) { call = new JsonObject { ["node"] = node, ["type"] = type, ["target"] = Name(action), ["module"] = Owner(action) }; }
            if (!holders.TryGetValue(path, out var h)) holders[path] = h = (kind, []);
            if (!h.calls.Any(c => c.ToJsonString() == call.ToJsonString())) h.calls.Add(call);
        }
        return Sorted(new JsonArray(holders.Select(x => (JsonNode)new JsonObject
        {
            ["path"] = x.Key,
            ["kind"] = x.Value.kind,
            ["calls"] = new JsonArray(x.Value.calls.OrderBy(c => c.ToJsonString(), StringComparer.Ordinal).Select(c => (JsonNode)c).ToArray()),
        }).ToArray()), "path");
    }

    static (string path, string kind, string node) Holder(object referer, object action)
    {
        IObjectSignature? nearest = null, top = null;
        for (var (o, depth) = (referer, 0); o is not null && o is not IESpace && depth < 64; o = Parent(o), depth++)
        {
            if (o is not IObjectSignature sig) continue;
            nearest ??= sig;
            if (Architecture.ElementKind(sig) is ("Screen" or "Block") and var kind) return (CheckRules.PathOf(sig), kind, Inside(sig, nearest, referer, action));
            top = sig;
        }
        if (top is not null) return (CheckRules.PathOf(top), Architecture.ElementKind(top) is var k && k != "Other" ? k : ElementPaths.Kind(top), Inside(top, nearest!, referer, action));
        return ("(module)", "Module", NamingProperty(referer, action) ?? "");
    }

    static string Inside(IObjectSignature holder, IObjectSignature nearest, object referer, object action)
    {
        if (ReferenceEquals(holder, nearest)) return NamingProperty(referer, action) ?? "";
        var (h, n) = (CheckRules.PathOf(holder), CheckRules.PathOf(nearest));
        return n.StartsWith(h + "/", StringComparison.Ordinal) ? n[(h.Length + 1)..] : n;
    }

    // The referer's property that holds the action (OnBeginWebRequest, Handler), when one does.
    static string? NamingProperty(object referer, object action)
    {
        foreach (var p in referer.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length > 0 || p.PropertyType == typeof(object) || !p.PropertyType.IsInstanceOfType(action)) continue;
            try { if (ReferenceEquals(p.GetValue(referer), action)) return p.Name; }
            catch (Exception e) when (CannotRead(e)) { }
        }
        return null;
    }

    // The client action a JavaScript node names as $actions.Name: the screen's or block's own action, else the module's
    // client action, else a referenced one. Null when none has that name.
    static object? JavaScriptTarget(IESpace m, IObjectSignature owner, string name)
    {
        bool Named(object a) => string.Equals(Name(a), name, StringComparison.Ordinal);
        if (owner.Parent is { } holder and not IESpace && Items(holder, "ScreenActions").FirstOrDefault(Named) is { } own) return own;
        return Items(m, "ClientActions").FirstOrDefault(Named) ?? m.References.SelectMany(r => Items(r, "ClientActions")).FirstOrDefault(Named);
    }

    // A call's target, and the target's path when it is an action inside a screen or block of this module (a screen
    // action): names like Refresh repeat across screens, so the map queries match such a call by its path, never by name.
    static JsonObject Target(JsonObject call, object action)
    {
        call["target"] = Name(action);
        call["module"] = Owner(action);
        if (action is IObjectSignature sig)
        {
            for (var o = sig.Parent; o is not null and not IESpace; o = o.Parent) if (o is IReference) return call;
            if (CheckRules.PathOf(sig) is var path && path.Contains('/')) call["path"] = path;
        }
        return call;
    }

    static JsonObject? Flow(IESpace m, IObjectSignature owner, string kind, Dictionary<object, (string api, string method)> rest, Dictionary<object, List<(object action, string type)>> nodeUses, HashSet<object> placed, HashSet<object> called)
    {
        var calls = new JsonArray();
        var reads = new JsonArray();
        var assigns = new JsonArray();
        // Calls that are not call nodes: actions used as functions in the node's expressions ("function") or named by it
        // otherwise ("reference"), and client actions a JavaScript node calls through $actions ("javascript"). After the
        // node calls, in node and name order. placed: the nodes whose uses are written here.
        var uses = new List<JsonObject>();
        foreach (var node in ElementPaths.Children(owner).Where(c => c is IFlowNodeSignature))
        {
            try
            {
                var scripted = new List<object>();
                try
                {
                    if (Reflect.Property(node, "JavaScript") is not null && ElementPaths.Kind(node).Contains("JavaScript", StringComparison.OrdinalIgnoreCase))
                        foreach (var name in JavaScriptSyntax.Actions(Describe.Text(Reflect.Get(node, "JavaScript")) ?? ""))
                            if (JavaScriptTarget(m, owner, name) is { } target) scripted.Add(target);
                }
                catch (Exception e) when (CannotRead(e)) { scripted.Clear(); }
                if (nodeUses.TryGetValue(node, out var used))
                {
                    // A JavaScript node's $actions name is also a referer of the action: it is written once, as "javascript".
                    foreach (var (action, type) in used)
                        if (type != "reference" || !scripted.Any(t => ReferenceEquals(t, action)))
                            uses.Add(Target(new JsonObject { ["node"] = Name(node), ["type"] = type }, action));
                    placed.Add(node);
                }
                foreach (var target in scripted)
                    uses.Add(Target(new JsonObject { ["node"] = Name(node), ["type"] = "javascript" }, target));
            }
            catch (Exception e) when (e is System.Reflection.TargetInvocationException or NullReferenceException or InvalidCastException or InvalidOperationException or NotImplementedException) { }
            try
            {
                if (node is IAssignNode assign)
                {
                    foreach (var a in assign.Assignments) assigns.Add(new JsonObject { ["to"] = Text(a.Variable), ["value"] = Text(a.Value) });
                    continue;
                }
                if (Reflect.Property(node, "AsDatabaseAggregate") is not null && Reflect.Get(node, "AsDatabaseAggregate") is { } db)
                {
                    // Sources: an unordered collection in the model, so by name.
                    var sources = (Reflect.Get(db, "Sources") as System.Collections.IEnumerable)?.Cast<object>().Select(s => Name(Reflect.Get(s, "Source"))).Where(s => s.Length > 0).Distinct().Order(StringComparer.Ordinal).ToArray() ?? [];
                    reads.Add(new JsonObject { ["node"] = Name(node), ["entities"] = new JsonArray(sources.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()) });
                    continue;
                }
                if (node is IExecuteServerActionNode or IExecuteClientActionNode && Reflect.Get(node, "Action") is { } action)
                {
                    var call = new JsonObject { ["node"] = Name(node), ["target"] = Name(action), ["module"] = Owner(action) };
                    if (rest.TryGetValue(action, out var r)) { call["type"] = "rest"; call["api"] = r.api; call["target"] = r.method; call["module"] = Name(m); }
                    else if (action is IObjectSignature { Parent: IEntitySignature entity })
                    {
                        call["type"] = "entity"; call["entity"] = Name(entity);
                        var actionName = Name(action);
                        call["op"] = actionName.StartsWith("CreateOrUpdate", StringComparison.Ordinal) ? "createOrUpdate" : actionName.StartsWith("Create", StringComparison.Ordinal) ? "create"
                            : actionName.StartsWith("Update", StringComparison.Ordinal) ? "update" : actionName.StartsWith("Delete", StringComparison.Ordinal) ? "delete" : "get";
                    }
                    else if (action is IObjectSignature { Parent: IProcessSignature process }) { call["type"] = "launch"; call["process"] = Name(process); }
                    else call["type"] = "action";
                    // The call is kept before its path and arguments are read: ActionUsesOf leaves a call node's own Action
                    // to this record, so a path or an argument that cannot be read must never drop the call (the action
                    // would look unused).
                    calls.Add(call);
                    called.Add(node);
                    if (call["type"]?.GetValue<string>() == "action")
                    {
                        try { Target(call, action); }
                        catch (Exception e) when (CannotRead(e) || e is ArgumentException) { }
                    }
                    var args = new JsonObject();
                    try
                    {
                        // In the called action's parameter order: the model gives a node's arguments in no fixed order.
                        foreach (var arg in ElementPaths.Ordered((Reflect.Get(node, "Arguments") as System.Collections.IEnumerable)?.OfType<IObjectSignature>() ?? [], node))
                        {
                            string parameter;
                            try { parameter = Name(Reflect.Get(arg, "Parameter")); }
                            catch (Exception e) when (e is System.Reflection.TargetInvocationException or NullReferenceException) { continue; } // a broken reference
                            var value = Text(Reflect.Get(arg, "Value"));
                            if (parameter.Length > 0 && value.Length > 0) args[parameter] = value;
                        }
                    }
                    catch (Exception e) when (CannotRead(e)) { }
                    if (args.Count > 0) call["args"] = args;
                }
            }
            catch (Exception e) when (e is System.Reflection.TargetInvocationException or NullReferenceException or InvalidCastException or InvalidOperationException or NotImplementedException) { }
        }
        foreach (var use in uses.OrderBy(u => u["node"]!.GetValue<string>(), StringComparer.Ordinal).ThenBy(u => u["type"]!.GetValue<string>(), StringComparer.Ordinal)
                     .ThenBy(u => u["module"]!.GetValue<string>(), StringComparer.Ordinal).ThenBy(u => u["target"]!.GetValue<string>(), StringComparer.Ordinal))
            calls.Add(use);
        if (calls.Count == 0 && reads.Count == 0 && assigns.Count == 0) return null;
        // Its parameters, so a wrapper action (an API call behind a server action in another module) passes the lineage on.
        static JsonArray Names(object? list) => new(((list as System.Collections.IEnumerable)?.Cast<object>() ?? []).Select(p => Name(p)).Where(n => n.Length > 0).Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
        return new JsonObject
        {
            ["path"] = CheckRules.PathOf(owner),
            ["kind"] = kind,
            ["public"] = Reflect.Get(owner, "Public") is true ? true : null,
            ["inputs"] = Names(Parameters(owner, "InputParameters")),
            ["outputs"] = Names(Parameters(owner, "OutputParameters")),
            ["calls"] = calls,
            ["reads"] = reads,
            ["assigns"] = assigns,
        };
    }
}
