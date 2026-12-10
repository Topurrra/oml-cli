using System.Reflection;
using System.Text.Json.Nodes;

namespace OmlCli;

// The OutSystems platform and system applications (System Components, Service Center, Users, LifeTime, ...) and the
// OutSystems-owned ones Service Studio greys (OutSystems UI, Charts, Maps, Templates, Sample Data, ...), with their
// modules: oml never changes them (read only), and oml studio pull --all skips them (pull --app or pull <Module> names
// them, so they are pulled). A developer's change goes into their own application or a new one.
// The list is Data/platform-apps.json (embedded; compiled into the launcher and Core). Its keys come from OutSystems'
// own packages, so they are the same in every environment; how to refresh it is in the file's "refresh" field.
// Independent Modules (the bucket of modules in no application) holds the user's own modules: never protected.
// Service Studio's own predicates come first: OutSystems.RuntimeCommon.Constants (ships with Service Studio) has static
// bool(ObjectKey) methods that say which applications Studio hides or greys and which modules are protected; Core runs
// in Studio's load context, so it asks them with no server and no Studio running. The list is the fallback where they
// cannot be read (the launcher, a Studio without them) and adds what Studio leaves out (OutSystems Maps).
static class PlatformApps
{
    internal const string IndependentModulesKey = "00000000-0000-0000-0000-006f74686572";
    internal const string IndependentModules = "Independent Modules";
    // Set only inside `oml platform-predicates-test`: makes Studio's predicates unreadable, so the list alone decides (the fallback).
    static bool predicatesOff;

    // The predicates that count, from the flags of every application and module of a real environment (33 applications,
    // 175 modules): the hidden and greyed applications are all IsSystemApplication or IsReadonlyApplication (none of the
    // user's own is), every module of those applications but four is IsProtectedModule (none of the user's 23 is).
    // IsContentESpace and IsCloudComponent are not about ownership and never count.
    static readonly string[] ApplicationPredicates = ["IsSystemApplication", "IsReadonlyApplication", "IsHiddenCloudApplication", "IsOutSystemsComponentsDistributedViaForge"];
    static readonly string[] ModulePredicates = ["IsSystemESpace", "IsSystemComponent", "IsProtectedESpace", "IsProtectedModule", "IsProtectedExtension", "IsReadonlyESpace", "IsHiddenCloudModule", "IsOutSystemsNowComponents"];


    sealed record Lists(Dictionary<string, string> AppsByKey, HashSet<string> AppNames, Dictionary<string, (string name, string app)> ModulesByKey, Dictionary<string, string> AppOfModuleName);

    static readonly Lazy<Lists> data = new(Load);
    // The list always counts: Studio's predicates only add to it (Studio misses OutSystems Maps). No switch turns it off.
    static Lists Data => data.Value;

    static Lists Load()
    {
        var lists = new Lists(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));
        using var stream = typeof(PlatformApps).Assembly.GetManifestResourceStream("OmlCli.platform-apps.json")
            ?? throw new InvalidOperationException("platform-apps.json is not embedded in this build.");
        var doc = JsonNode.Parse(stream)!;
        foreach (var a in doc["applications"]!.AsArray())
        {
            lists.AppsByKey[a!["key"]!.GetValue<string>()] = a["name"]!.GetValue<string>();
            lists.AppNames.Add(a["name"]!.GetValue<string>());
        }
        foreach (var m in doc["modules"]!.AsArray())
        {
            var (name, app) = (m!["name"]!.GetValue<string>(), m["application"]!.GetValue<string>());
            lists.ModulesByKey[m["key"]!.GetValue<string>()] = (name, app);
            lists.AppOfModuleName[name] = app;
        }
        return lists;
    }

    sealed record Predicates(MethodInfo Parse, (string name, MethodInfo method)[] Application, (string name, MethodInfo method)[] Module);

    static readonly Lazy<(Predicates? api, string? reason)> predicates = new(FindPredicates);

    static (Predicates?, string?) FindPredicates()
    {
        try
        {
            // Type.GetType resolves in the load context of this assembly: Service Studio's for Core, nothing for the launcher.
            var constants = Type.GetType("OutSystems.RuntimeCommon.Constants, OutSystems.RuntimeCommon", false)
                ?? throw new MissingMemberException("OutSystems.RuntimeCommon.Constants is not loaded here");
            var keyType = Type.GetType("OutSystems.ObjectKeys.ObjectKey, OutSystems.RuntimeCommon", false)
                ?? throw new MissingMemberException("OutSystems.ObjectKeys.ObjectKey");
            var parse = keyType.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, [typeof(string)])
                ?? throw new MissingMethodException("ObjectKey.Parse(string)");
            (string, MethodInfo)[] Bind(string[] names) => names.Select(n => (n, constants.GetMethod(n, BindingFlags.Public | BindingFlags.Static, [keyType])
                ?? throw new MissingMethodException(n))).ToArray();
            return (new Predicates(parse, Bind(ApplicationPredicates), Bind(ModulePredicates)), null);
        }
        catch (Exception e) { return (null, e.Message); }
    }

    // Why Studio's predicates cannot be read here (null when they can); for --timings and debugging, never shown to the user.
    internal static string? PredicatesUnavailable => predicatesOff ? "switched off by the self-test" : predicates.Value.reason;

    // The names of Studio's predicates that are true for this key; null when they cannot be read (unknown, not "none").
    internal static string[]? StudioFlags(string? key, bool application)
    {
        if (string.IsNullOrEmpty(key) || PredicatesUnavailable is not null || predicates.Value.api is not { } api) return null;
        try
        {
            var argument = api.Parse.Invoke(null, [key]);
            var flags = new List<string>();
            foreach (var (name, method) in application ? api.Application : api.Module)
                if (method.Invoke(null, [argument]) is true) flags.Add(name);
            return flags.ToArray();
        }
        catch (Exception) { return null; }   // half a list would read as "the rest are false"
    }

    static bool Counts(IEnumerable<string>? flags, bool application) =>
        flags is not null && flags.Any(f => (application ? ApplicationPredicates : ModulePredicates).Contains(f, StringComparer.Ordinal));

    static bool Independent(string? key, string? name) =>
        string.Equals(key, IndependentModulesKey, StringComparison.OrdinalIgnoreCase) || (string.IsNullOrEmpty(key) && string.Equals(name, IndependentModules, StringComparison.OrdinalIgnoreCase));

    // The application, when it is protected: Studio's predicates on its key, its key in the list, or (no key given) its
    // name, or a add-on row that flags it.
    internal static string? Application(string? key, string? name, JsonNode? row = null)
    {
        if (Independent(key, name)) return null;
        if (Counts(StudioFlags(key, true), true)) return string.IsNullOrEmpty(name) ? (Data.AppsByKey.GetValueOrDefault(key!) ?? key) : name;
        if (!string.IsNullOrEmpty(key) && Data.AppsByKey.TryGetValue(key, out var known)) return known;
        if (string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(name) && Data.AppNames.Contains(name)) return name;
        return Flagged(row) ? (string.IsNullOrEmpty(name) ? key : name) : null;
    }

    // The application of a protected module: Studio's predicates on its module key, its module key in the list, or (no key
    // given) its name. Null: not protected by the module itself (its application may still be).
    internal static string? ModuleApplication(string? moduleKey, string? moduleName = null)
    {
        if (!string.IsNullOrEmpty(moduleKey))
        {
            if (Counts(StudioFlags(moduleKey, false), false)) return Data.ModulesByKey.TryGetValue(moduleKey, out var listed) ? listed.app : "OutSystems";
            if (Data.ModulesByKey.TryGetValue(moduleKey, out var m)) return m.app;
            return null;
        }
        return !string.IsNullOrEmpty(moduleName) && Data.AppOfModuleName.TryGetValue(moduleName, out var app) ? app : null;
    }

    // A module name of the list (publish and references name an open module; module names are unique in an environment).
    internal static string? ApplicationOfModuleName(string moduleName) => Data.AppOfModuleName.GetValueOrDefault(moduleName);

    // A add-on row (listApplications or listModules) of add-on 0.20.0 or later carries StudioFlags: the names of Service
    // Studio's own predicates that are true for its key. Protected when it holds one that counts. [] is not protected
    // by Studio (the list may still say so: Maps); null or no field is unknown, so the caller falls back to the list.
    internal static bool Flagged(JsonNode? row)
    {
        if (row is not JsonObject o || !o.TryGetPropertyValue("StudioFlags", out var flags) || flags is not JsonArray array) return false;
        var names = array.Select(f => f is JsonValue v && v.TryGetValue<string>(out var n) ? n : "").ToArray();
        return Counts(names, true) || Counts(names, false);
    }

    // `oml platform-predicates-test` (hidden, runs in Core, where Service Studio's assemblies load): Studio's own
    // predicates are read with no server and no Studio running, on real OutSystems keys and on a key of nobody's.
    internal static string PredicatesSelfTest()
    {
        if (PredicatesUnavailable is { } why) return "Studio's predicates cannot be read: " + why;
        bool Has(string key, bool application, string flag) => StudioFlags(key, application)?.Contains(flag) == true;
        if (!Has("8be17f2a-431c-4958-b894-c77b988a7271", false, "IsProtectedModule")) return "the OutSystemsUI module is not IsProtectedModule";
        if (!Has("992ce6c4-c3c4-4021-930a-ecd2a103cead", true, "IsReadonlyApplication")) return "the OutSystems UI application is not IsReadonlyApplication";
        if (!Has("95af914d-681a-4adc-b2bd-f546de23e411", true, "IsSystemApplication")) return "System Components is not IsSystemApplication";
        if (StudioFlags(Guid.NewGuid().ToString(), false) is not { Length: 0 }) return "a key of nobody's has flags, or none could be read";
        if (ModuleApplication("8be17f2a-431c-4958-b894-c77b988a7271") is null) return "the OutSystemsUI module is not protected";
        // With the predicates unreadable the list decides: the OutSystemsUI key by the list, Maps (which the predicates miss) too.
        predicatesOff = true;
        try
        {
            if (StudioFlags("8be17f2a-431c-4958-b894-c77b988a7271", false) is not null) return "the predicates were read while switched off";
            if (ModuleApplication("8be17f2a-431c-4958-b894-c77b988a7271") != "OutSystems UI") return "with the predicates unreadable, the list did not protect the OutSystemsUI module";
            if (ModuleApplication("95bb31d1-f079-4fd6-ab2e-5c8326855aaa") != "OutSystems Maps") return "with the predicates unreadable, the list did not protect the OutSystemsMaps module";
        }
        finally { predicatesOff = false; }
        return "ok";
    }

    // `oml platform-flags-test`: Flagged on StudioFlags [] / [a predicate that counts] / [one that does not] / null / missing.
    internal static string SelfTest()
    {
        bool Of(string json) => Flagged(JsonNode.Parse(json));
        if (Of("{\"StudioFlags\":[]}")) return "[] was protected";
        if (!Of("{\"StudioFlags\":[\"IsProtectedModule\"]}")) return "IsProtectedModule was not protected";
        if (!Of("{\"StudioFlags\":[\"IsReadonlyApplication\"]}")) return "IsReadonlyApplication was not protected";
        if (!Of("{\"StudioFlags\":[\"IsContentESpace\",\"IsSystemApplication\"]}")) return "a list with one that counts was not protected";
        if (Of("{\"StudioFlags\":[\"IsContentESpace\",\"IsCloudComponent\"]}")) return "ownership-neutral predicates were protected";
        if (Of("{\"StudioFlags\":null}")) return "null was protected by itself (unknown falls back to the list)";
        if (Of("{\"Name\":\"x\"}") || Of("{\"IsSystem\":true,\"Owner\":\"OutSystems\"}")) return "a row without StudioFlags was protected by guessed field names";
        if (Of("[]") || Flagged(null)) return "a non-row was protected";
        // The list still decides when the row cannot say: null flags and a key of the list.
        if (Application("992ce6c4-c3c4-4021-930a-ecd2a103cead", "OutSystems UI", JsonNode.Parse("{\"StudioFlags\":null}")) is null) return "a listed key with null flags was not protected";
        if (Application(Guid.NewGuid().ToString(), "Mine", JsonNode.Parse("{\"StudioFlags\":[]}")) is not null) return "an unlisted key with [] was protected";
        if (Application(Guid.NewGuid().ToString(), "Mine", JsonNode.Parse("{\"StudioFlags\":[\"IsSystemApplication\"]}")) != "Mine") return "an unlisted key with IsSystemApplication was not protected";
        return "ok";
    }

    internal static string Refusal(string module, string app) =>
        $"{module} belongs to {app}, an OutSystems application: oml never changes it. Put a copy of what you need in your own application or a new one.";
}
