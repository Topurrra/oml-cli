using System.Reflection;
using System.Text.Json;
using OmlCli.Core.Authoring;
using OmlCli.Core.Inspection;
using OmlCli.Core.Specs;
using OmlCli.Shared;
using OutSystems.Model;
using OutSystems.Model.Types;

namespace OmlCli.Core.Models;

// The reflection contract (skill §6): read and write through the declaring model interfaces, fall back to the
// concrete class, and match Set*(string) setters by name because their names drift between builds
// (SetJSON -> SetJSONString, SetMessage -> SetExceptionMessage).
static class Reflect
{
    // Lookups are cached per concrete type: a big module repeats the same few types thousands of times, and the
    // uncached reflection was a large part of an apply. The results are the same, in the same order.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Type[]> interfaces = new();
    static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, MethodInfo[]> methods = new();
    static readonly System.Collections.Concurrent.ConcurrentDictionary<(Type, string, bool), PropertyInfo?> properties =
        new();

    // An assembly's types, read once: widget and node kinds are looked up by name for every widget and node.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<Assembly, Type[]> types = new();
    internal static Type[] Types(Assembly assembly) => types.GetOrAdd(assembly, a => a.GetTypes());

    internal static Type[] Interfaces(object o) => interfaces.GetOrAdd(o.GetType(), t =>
        t.GetInterfaces().Where(i => i.Namespace is { } ns &&
            (ns.StartsWith("OutSystems.Model", StringComparison.Ordinal)
                || ns.StartsWith("ServiceStudio.Plugin", StringComparison.Ordinal))).ToArray());

    static MethodInfo[] Methods(object o) => methods.GetOrAdd(o.GetType(), _ =>
        Interfaces(o).SelectMany(i => i.GetMethods()).Concat(o.GetType().GetMethods()).ToArray());

    public static PropertyInfo? Property(object o, string name, bool writable = false) =>
        properties.GetOrAdd((o.GetType(), name, writable), _ =>
            Interfaces(o)
                .Select(i => i.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase))
                .Concat(
                    new[]
                    {
                        o.GetType()
                            .GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
                    })
                .FirstOrDefault(p => p is not null && (!writable || p.CanWrite)));

    // A throwing getter surfaces as the raw TargetInvocationException (Call and Set wrap theirs in ModelError): the model
    // readers in checks, map and review catch that type around Get, and an active Unreadable collects it instead.
    public static object? Get(object o, string name)
    {
        var property = Property(o, name);
        if (property is null || !Unreadable.Active) return property?.GetValue(o);
        try { return property.GetValue(o); }
        catch (TargetInvocationException e) when (ProxyLacks(o, e)) { return null; }
        catch (TargetInvocationException e)
        { Unreadable.Add(() => Unreadable.Where(o) + " property " + property.Name, e); return null; }
    }

    // A referenced module's element is a proxy that carries the signature only: its body getters (a block's Widgets,
    // an argument's Parameter) throw NotSupportedException, NullReferenceException or InvalidCastException. That part
    // does not exist there.
    internal static bool ProxyLacks(object o, TargetInvocationException e) =>
        o.GetType().Name.StartsWith("Reference", StringComparison.Ordinal)
            && e.InnerException is NotSupportedException or NullReferenceException or InvalidCastException;

    public static object? Call(object o, string name, params object?[] args)
    {
        var method = Methods(o).FirstOrDefault(m => m.Name == name && !m.IsGenericMethodDefinition && Fits(m, args))
                     ?? throw new ModelError($"{o.GetType().Name} has no {name}({args.Length} args) on this build");
        return Invoke(method, o, args);
    }

    public static object? CallGeneric(object o, string name, Type typeArg, params object?[] args)
    {
        var method =
            Methods(o)
                .FirstOrDefault(
                    m => m.Name == name && m.IsGenericMethodDefinition && m.GetParameters().Length == args.Length)
                     ?? throw new ModelError($"{o.GetType().Name} has no {name}<T> on this build");
        return Invoke(method.MakeGenericMethod(typeArg), o, args);
    }

    public static bool Has(object o, string name) => Methods(o).Any(m => m.Name == name);

    // A generic method `name` taking `args` arguments, as CallGeneric finds it (interface methods too).
    public static bool HasGeneric(object o, string name, int args) =>
        Methods(o).Any(m => m.Name == name && m.IsGenericMethodDefinition && m.GetParameters().Length == args);

    static bool Fits(MethodInfo m, object?[] args)
    {
        var ps = m.GetParameters();
        return ps.Length == args.Length && ps.Zip(args).All(p => p.Second is null
            ? !p.First.ParameterType.IsValueType
            : p.First.ParameterType.IsInstanceOfType(p.Second));
    }

    static object? Invoke(MethodInfo m, object o, object?[] args)
    {
        try { return m.Invoke(o, args); }
        catch (TargetInvocationException e)
        {
            Exception inner = e;
            while (inner is TargetInvocationException { InnerException: { } next }) inner = next;
            throw new ModelError($"{m.Name}: {inner.Message}");
        }
    }

    // A Set*(string) method for `key`: exact Set{key}, else (fuzzy) a unique setter whose name ends or starts with it.
    static MethodInfo? Setter(object o, string key, Type argType, bool fuzzy)
    {
        var candidates =
            Methods(o).Where(m => m.Name.StartsWith("Set", StringComparison.Ordinal) && !m.IsGenericMethodDefinition
            && m.GetParameters() is [{ } p] && p.ParameterType == argType).ToList();
        var exact = candidates.FirstOrDefault(m => m.Name.Equals("Set" + key, StringComparison.OrdinalIgnoreCase));
        if (exact is not null || !fuzzy) return exact;
        var matches = candidates.Where(m => m.Name[3..].EndsWith(key, StringComparison.OrdinalIgnoreCase)
                                          || m.Name[3..].StartsWith(key, StringComparison.OrdinalIgnoreCase))
            .GroupBy(m => m.Name).ToList();
        return matches.Count == 1 ? matches[0].First() : null;
    }

    // apply.strictExpressions: parse expression strings before writing them to IExpression properties (see Plan).
    internal static bool StrictExpressions => InternalEnv.Is(InternalEnv.StrictExpressions);

    public enum Stage { Reference, Expression }

    /// A spec value as a value of `type`: a property value in `set` and `add`, or a factory argument of `add`.
    /// true/false; a number (Integer, Long Integer, Decimal); text; an enum value by name; a type by its Service Studio
    /// name ("Text", "List of Order"); a date-time as ISO 8601 text; an element by name (actions, entities, screens,
    /// roles, ...) or, for any other element, `{ "element": "<element path>" }` (also a plain path when no name
    /// matches).
    public static object? Convert(IESpace m, JsonElement value, Type type, string key)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;
        string Expected() => ModelTypes.ValueKind(target);
        switch (value.ValueKind)
        {
            case JsonValueKind.Null: return null;
            case JsonValueKind.True or JsonValueKind.False when target == typeof(bool) || target == typeof(object):
                return value.GetBoolean();
            case JsonValueKind.Number when target == typeof(int):
                return value.TryGetInt32(out var i) ? i
                    : throw new ModelError($"'{key}' takes a whole number, not {value.GetRawText()}");
            case JsonValueKind.Number when target == typeof(long):
                return value.TryGetInt64(out var l) ? l
                    : throw new ModelError($"'{key}' takes a whole number, not {value.GetRawText()}");
            case JsonValueKind.Number when target == typeof(decimal): return value.GetDecimal();
            case JsonValueKind.Number when target == typeof(double): return value.GetDouble();
            case JsonValueKind.Number when target == typeof(float): return value.GetSingle();
            // A flag as text ("False": the view writes flags as text), and "" for a number the model may leave unset:
            // no value.
            case JsonValueKind.String when target == typeof(bool) && bool.TryParse(value.GetString(), out var flag):
                return flag;
            case JsonValueKind.String when value.GetString() == "" && Nullable.GetUnderlyingType(type) is not null:
                return null;
            // "" for an element (an Image's image): none.
            case JsonValueKind.String when value.GetString() == "" && target.IsInterface
                && !typeof(OutSystems.Model.IExpression).IsAssignableFrom(target):
                return null;
            case JsonValueKind.String when target == typeof(string): return value.GetString();
            case JsonValueKind.String when target == typeof(DateTime):
                return DateTime.TryParse(
                    value.GetString(),
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None,
                    out var d) ? d
                    : throw new ModelError(
                        $"'{key}' takes a date-time as ISO 8601 text (\"2026-01-31T09:00:00\"), not '{value.GetString()}'");
            case JsonValueKind.String when target.IsEnum:
                return Enum.TryParse(target, value.GetString()!, ignoreCase: true, out var named)
                    && !int.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture, out _)
                    ? named
                    : throw new ModelError(
                        $"'{value.GetString()}' is not a {key} value{SpecHelp.Hint(value.GetString()!, Enum.GetNames(target))}; use one of: {string.Join(", ", Enum.GetNames(target))}");
            case JsonValueKind.String when typeof(ITypeSignature).IsAssignableFrom(target)
                && Model.Resolve(m, value.GetString()!) is { } resolved:
                return resolved;
            case JsonValueKind.String when typeof(ITypeSignature).IsAssignableFrom(target)
                && !typeof(IObjectSignature).IsAssignableFrom(target):
                throw new ModelError(Model.UnknownType(value.GetString()!));
            case JsonValueKind.String when target.IsInterface:
            {
                var text = value.GetString()!;
                try { return Refs.Find(m, text, target); }
                catch (ModelError byName)
                {
                    // Not a name a spec can point at: an element path, checked against the type.
                    if (text.Contains('/') || Refs.All(m).All(c => Model.NameOf(c.element) != text))
                        try { return ElementOf(m, text, target, key); } catch (ModelError) { } // not a valid element path either: report the name error
                    throw new ModelError(
                        byName.Message
                            + $" For an element that has no name of its own, write {{ \"element\": \"<path>\" }} (copy the path from oml tree).");
                }
            }
            case JsonValueKind.Object when target.IsInterface && value.TryGetProperty("element", out var path)
                && path.ValueKind == JsonValueKind.String:
                return ElementOf(m, path.GetString()!, target, key);
        }
        throw new ModelError($"'{key}' takes {Expected()}, not {ModelTypes.Describe(value)}");
    }

    // An element by path, of the type a property or argument takes.
    static object ElementOf(IESpace m, string path, Type target, string key)
    {
        var found = ElementPaths.Resolve(m, path);
        return target.IsInstanceOfType(found) ? found
            : throw new ModelError(
                $"'{key}' takes a {ModelTypes.Short(target)}; '{path}' is a {ElementPaths.Kind(found)}");
    }

    /// Plans one property write. References (types, actions, exceptions, enums) are applied in the reference
    /// stage; expressions are applied last, after every node, variable and parameter exists (skill §9.2).
    public static (Stage stage, Action apply) Plan(IESpace m, object o, string key, JsonElement value)
    {
        var (stage, apply) = PlanOne(m, o, key, value);
        // Setting Width puts Margin Left back to Adaptive in the model: the width alone changes.
        if (key.Equals("width", StringComparison.OrdinalIgnoreCase)
            && Property(o, "MarginLeft", writable: true) is { PropertyType: var type } margin && type == typeof(string))
            return (stage, () =>
            {
                var before = margin.GetValue(o);
                apply();
                if (!Equals(margin.GetValue(o), before)) margin.SetValue(o, before);
            }
            );
        return (stage, apply);
    }

    static (Stage stage, Action apply) PlanOne(IESpace m, object o, string key, JsonElement value)
    {
        // An Image's own Type: the spec writes it as imageType ("type" is the widget's type there).
        if (key == "imageType" && Property(o, "Type", writable: true) is not null) key = "Type";
        // A Traditional Input's own Type: written as inputType, as a Reactive Input's Input Type is.
        if (key == "inputType" && Property(o, "InputType", writable: true) is null
            && Property(o, "Type", writable: true) is not null) key = "Type";
        // A widget's inline style: export and the view call Custom Style inlineStyle.
        if (key == "inlineStyle" && Property(o, "CustomStyle", writable: true) is not null) key = "CustomStyle";
        // A Traditional widget's style is its Style Classes, plain text: the view's text literal ("main-content")
        // without quotes.
        if (key == "style" && Property(o, "StyleClasses", writable: true) is { PropertyType: var classesType }
            && classesType == typeof(string) && value.ValueKind == JsonValueKind.String)
        {
            var classes = value.GetString()!;
            if (classes.Length >= 2 && classes[0] == '"' && classes[^1] == '"')
                classes = classes[1..^1].Replace("\"\"", "\"");
            return PlanOne(m, o, "StyleClasses", JsonSerializer.SerializeToElement(classes));
        }
        // A Traditional Link's or Button's method (Submit, Ajax Submit, Navigate) is on its On Click event.
        if (key == "method" && Property(o, "Method", writable: true) is null && Get(o, "OnClick") is { } click
            && click is not string) return PlanOne(m, click, key, value);
        // A Traditional list or record widget's source: Source Record List, or Source Record.
        if (key == "source" && Property(o, "Source", writable: true) is null && !Has(o, "SetSource"))
            key =
                Has(o, "SetSourceRecordList") || Property(o, "SourceRecordList", writable: true) is not null
                ? "sourceRecordList" : Has(o, "SetSourceRecord")
                || Property(o, "SourceRecord", writable: true) is not null ? "sourceRecord" : key;
        if (History.IsField(key))
            throw new ModelError("history fields are written by Service Studio; oml does not change them");
        // A per-field record mapping has one thing to set: the expression that fills the field.
        if (FieldMappings.Is(o))
            return key.Equals("value", StringComparison.OrdinalIgnoreCase) && value.ValueKind == JsonValueKind.String
                ? (Stage.Expression, () => FieldMappings.SetSource(o, value.GetString()!))
                : throw new ModelError(
                    $"a field mapping takes only \"value\" (the expression for field {FieldMappings.Field(o)}), as a string");
        // The key a widget takes instead of a natural guess, named in the refusal.
        static string SettableHint(string type, string key) => (type, key.ToLowerInvariant()) switch
        {
            (var t, "variable") when t.Contains("Upload", StringComparison.Ordinal) =>
                ". An Upload takes \"fileContent\" (a Binary Data variable) and \"fileName\" (a Text variable); it renders a label with a hidden file input",
            (var t, "visible") when t.Contains(
                "BlockInstance", StringComparison.Ordinal) => ". Put the BlockInstance in a Container with \"visible\"",
            _ => "",
        };

        // Exact setter, then exact writable property, then a fuzzy setter: "exception" must reach the Exception
        // property, not SetExceptionMessage, while "message" may still find SetExceptionMessage.
        if (value.ValueKind == JsonValueKind.String && Setter(o, key, typeof(string), fuzzy: false) is { } set)
            return (Stage.Expression, () => Invoke(set, o, new object?[] { value.GetString() }));
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False
            && Setter(o, key, typeof(bool), fuzzy: false) is { } setBool)
            return (Stage.Reference, () => Invoke(setBool, o, new object?[] { value.GetBoolean() }));
        var prop = Property(o, key, writable: true);
        if (prop is null && value.ValueKind == JsonValueKind.String
            && Setter(o, key, typeof(string), fuzzy: true) is { } near)
            return (Stage.Expression, () => Invoke(near, o, new object?[] { value.GetString() }));
        // A number for an expression the model sets from text (startIndex: 20 as "20"); the docs allow both.
        if (prop is null && value.ValueKind == JsonValueKind.Number
            && Setter(o, key, typeof(string), fuzzy: false) is { } asText)
            return (Stage.Expression, () => Invoke(asText, o, new object?[] { value.GetRawText() }));
        if (prop is null)
            throw new ModelError(
                $"{o.GetType().Name} has no settable '{key}' on this build{SettableHint(o.GetType().Name, key)}{ModelTypes.SettableHint(o, key)}");
        var t = prop.PropertyType;
        var target = Nullable.GetUnderlyingType(t) ?? t;
        return (Stage.Reference, () =>
        {
            var converted = Convert(m, value, t, key);
            // apply.strictExpressions checks expression strings before they are written to an expression property. It
            // is off by default because some legacy syntax (older literals, plugin expressions) may not parse; when on,
            // a bad expression fails the apply instead of reaching the module.
            if (StrictExpressions && converted is string exprText
                && typeof(OutSystems.Model.IExpression).IsAssignableFrom(t))
            {
                var parsed = Expressions.TryParse(exprText);
                if (!parsed.Ok) throw new ModelError($"invalid expression for '{key}': {parsed.Error?.Message}");
            }
            try { prop.SetValue(o, converted); }
            catch (TargetInvocationException e) { throw new ModelError($"{key}: {e.InnerException?.Message}"); }
        }
        );
    }
}

// A model write that failed: reported as a problem, never swallowed (skill rule 12).
class ModelError(string message) : Exception(message);

// Name lookup of model elements a spec can point at: actions (including generated entity CRUD actions and
// referenced producers' actions), exceptions, screens, blocks, entities and structures.
static class Refs
{
    public const string ReferenceHint =
        "If it lives in another module, pass its producer .oml in \"references\", or a module that already references it with \"module\"; " +
        "'oml find <Name> --in <folder of .oml files>' lists the modules that have it.";

    /// Resolves a spec name to one model element. "Module.Element" picks that module (this module or a
    /// reference). A plain name prefers this module's own element, then a reference that alone has it, and
    /// refuses when several references have it, because picking one silently can call the wrong action.
    // Where a navigation goes: a screen, else an External Site of that name.
    public static object Destination(IESpace m, string name)
    {
        try { return Find(m, name, typeof(OutSystems.Model.UI.IScreenSignature)); }
        catch (ModelError)
        {
            var sites =
                All(m)
                    .Where(
                        c =>
                            c.element is OutSystems.Model.UI.Mobile.IExternalSite
                            or OutSystems.Model.UI.Web.IExternalSite).ToList();
            if (Pick(m, name, "External Site", sites, missingIsNull: true) is { } site) return site;
            throw;
        }
    }

    /// The element name inside a spec name: "JWT.Supplier" -> "Supplier". Expressions never take the module prefix.
    public static string Unqualified(string name) => name.Contains('.') ? name[(name.LastIndexOf('.') + 1)..] : name;

    public static object Find(IESpace m, string name, Type wanted)
    {
        // Built-in exceptions have no Name; specs use the IESpace property names.
        if (typeof(OutSystems.Model.Logic.IException).IsAssignableFrom(wanted)
            && !m.UserExceptions.Any(e => e.Name == name)
            && Reflect.Get(m, name) is { } system && wanted.IsInstanceOfType(system)) return system;
        return Pick(m, name,
            wanted == typeof(IObjectSignature) ? "action or element"
                : (wanted.Name.StartsWith('I') ? wanted.Name[1..] : wanted.Name)
                    .Replace("Signature", ""),   // IImage: Image, not mage
            All(m).Where(c => wanted.IsInstanceOfType(c.element)).ToList(),
            () => RestModel.FindAction(m, name, wanted))!;
    }

    // missingIsNull: report "not found" as null (types: the caller names the unknown type); ambiguity always throws.
    public static T? Pick<T>(
        IESpace m,
        string name,
        string kind,
        List<(string owner, T element)> pool,
        Func<T?>? fallback = null,
        bool missingIsNull = false) where T : class
    {
        var own = ((OutSystems.Model.Applications.IModule)m).Name;
        var dot = name.IndexOf('.');
        var (module, element) = dot > 0 ? (name[..dot], name[(dot + 1)..]) : ((string?)null, name);
        var hits =
            pool.Where(c => Model.NameOf(c.element) == element).GroupBy(c => c.element).Select(g => g.First()).ToList();
        if (module is not null)
        {
            if (hits.FirstOrDefault(c => c.owner == module).element is { } qualified) return qualified;
            if (fallback?.Invoke() is { } other) return other; // e.g. a REST Client.Method
            if (missingIsNull) return null;
            throw new ModelError(pool.Any(c => c.owner == module)
                ? $"module '{module}' has no {kind} named '{element}'"
                : $"no module '{module}' among this module and its references ({string.Join(", ", pool.Select(c => c.owner).Distinct())}). {ReferenceHint}");
        }
        if (hits.FirstOrDefault(c => c.owner == own).element is { } mine) return mine;
        var owners = hits.Select(c => c.owner).Distinct().ToList();
        if (owners.Count == 1) return hits[0].element;
        if (owners.Count > 1)
            throw new ModelError(
                $"'{element}' is ambiguous: {string.Join(", ", hits.OrderBy(c => c.owner, StringComparer.Ordinal).Select(c => $"{c.owner}.{element}" + (c.element is IObjectSignature o ? $" ({Describe.Kind(o)})" : "")))}. Write the qualified name.");
        return fallback?.Invoke()
            ?? (missingIsNull ? null
            : throw new ModelError($"no {kind} named '{name}' in this module or its references. {ReferenceHint}"));
    }

    // Every element a spec can point at, with the module that owns it.
    public static IEnumerable<(string owner, object element)> All(IESpace m)
    {
        // Inside ElementPaths.Remember (a read store build): the list is read once for the module.
        if (ElementPaths.Remembered.Refs is { } memo)
        {
            if (memo.TryGetValue(m, out var known)) return known;
            try { return memo[m] = AllNow(m).ToList(); }
            catch (Exception e) when (e is not OutOfMemoryException) { return AllNow(m); }
        }
        return AllNow(m);
    }

    static IEnumerable<(string owner, object element)> AllNow(IESpace m)
    {
        var own = ((OutSystems.Model.Applications.IModule)m).Name;
        foreach (var o in Owned(m)) yield return (own, o);
        foreach (var r in m.References)
            foreach (var o in Referenced(r)) yield return (r.Name, o);
    }

    // The module properties that hold the built-in exceptions: a spec names one of them by this property name.
    internal static readonly string[] SystemExceptions =
        ["AllExceptions", "UserException", "DatabaseException", "SecurityException",
        "NotRegisteredException", "CommunicationException", "InvalidLoginException"];

    static IEnumerable<object> Owned(IESpace m)
    {
        foreach (var o in m.ServerActions) yield return o;
        foreach (var o in m.ClientActions) yield return o;
        foreach (var o in m.ServiceActions) yield return o;
        foreach (var e in m.Entities) foreach (var a in EntityActions(e)) yield return a;
        foreach (var role in m.Roles)
        {
            yield return role;
            foreach (var key in new[] { "CheckRoleAction", "GrantRoleAction", "RevokeRoleAction" })
                if (Reflect.Get(role, key) is { } action) yield return action;
        }
        foreach (var o in m.UserExceptions) yield return o;
        foreach (var name in SystemExceptions)
            if (Reflect.Get(m, name) is { } ex) yield return ex;
        foreach (var f in m.MobileFlows) foreach (var n in f.Nodes) yield return n;
        foreach (var f in m.WebFlows) foreach (var n in f.Nodes) yield return n;
        foreach (var o in m.Entities) yield return o;
        foreach (var o in m.Structures) yield return o;
        foreach (var o in m.Images) yield return o;
        foreach (var o in m.Scripts) yield return o;
        foreach (var o in m.Resources) yield return o;
        foreach (var o in m.MobileThemes) yield return o;
        foreach (var o in m.WebThemes) yield return o;
        // Processes (an Execute Process node names one) and timers.
        foreach (var o in (Reflect.Get(m, "Processes") as System.Collections.IEnumerable)?.Cast<object>() ?? [])
            yield return o;
        foreach (var o in (Reflect.Get(m, "Timers") as System.Collections.IEnumerable)?.Cast<object>() ?? [])
        {
            yield return o;
            if (Reflect.Get(o, "WakeTimerAction") is { } wake) yield return wake;   // Wake<Timer>: runs the timer now
        }
    }

    static IEnumerable<object> Referenced(IReference r)
    {
        foreach (var o in ModuleReferences.Elements(r).Where(o => o is OutSystems.Model.UI.IImageSignature
            or OutSystems.Model.UI.IScriptSignature or OutSystems.Model.UI.IThemeSignature
                or OutSystems.Model.Data.IResourceSignature)) yield return o;
        foreach (var o in ModuleReferences.Elements(r).OfType<OutSystems.Model.UI.IScreenSignature>()) yield return o;
        foreach (var o in r.ServerActions) yield return o;
        foreach (var o in r.ClientActions) yield return o;
        foreach (var o in r.ServiceActions) yield return o;
        foreach (var e in r.Entities) foreach (var a in EntityActions(e)) yield return a;
        foreach (var f in r.MobileFlows) foreach (var n in f.Nodes) yield return n;
        foreach (var f in r.WebFlows) foreach (var n in f.Nodes) yield return n;
        foreach (var o in r.Entities) yield return o;
        foreach (var o in r.Structures) yield return o;
        foreach (var o in (Reflect.Get(r, "Processes") as System.Collections.IEnumerable)?.Cast<object>() ?? [])
            yield return o;
        foreach (var role in r.Roles)
        {
            yield return role;
            foreach (var key in new[] { "CheckRoleAction", "GrantRoleAction", "RevokeRoleAction" })
                if (Reflect.Get(role, key) is { } action) yield return action;
        }
    }

    // Generated CRUD actions live only on the concrete class (skill §6.3), and only after a save and reopen.
    static IEnumerable<object> EntityActions(object entity) =>
        entity.GetType().GetProperty("EntityActions")?.GetValue(entity) is System.Collections.IEnumerable actions
            ? actions.Cast<object>() : Enumerable.Empty<object>();
}
