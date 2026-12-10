using System.Text.Json.Nodes;

namespace OmlCli;

// The OutSystems platform and system applications (System Components, Service Center, Users, LifeTime, ...) and the
// OutSystems-owned ones Service Studio greys (OutSystems UI, Charts, Maps, Templates, Sample Data, ...), with their
// modules: oml never changes them (read only), and oml studio pull --all skips them (pull --app or pull <Module> names
// them, so they are pulled). A developer's change goes into their own application or a new one.
// The list is Data/platform-apps.json (embedded). Its keys come from OutSystems'
// own packages, so they are the same in every environment; how to refresh it is in the file's "refresh" field.
// Independent Modules (the bucket of modules in no application) holds the user's own modules: never protected.
// Service Studio's own predicates come first where the caller can read them (studioFlags: StudioPredicates.Flags in Core,
// which runs in Studio's load context and asks them with no server and no Studio running). The list is the fallback where
// they cannot be read (the launcher, a Studio without them) and adds what Studio leaves out (OutSystems Maps).
static class PlatformApps
{
    internal const string IndependentModulesKey = "00000000-0000-0000-0000-006f74686572";
    internal const string IndependentModules = "Independent Modules";

    // The predicates that count, from the flags of every application and module of a real environment (33 applications,
    // 175 modules): the hidden and greyed applications are all IsSystemApplication or IsReadonlyApplication (none of the
    // user's own is), every module of those applications but four is IsProtectedModule (none of the user's 23 is).
    // IsContentESpace and IsCloudComponent are not about ownership and never count.
    internal static readonly string[] ApplicationPredicates = ["IsSystemApplication", "IsReadonlyApplication", "IsHiddenCloudApplication", "IsOutSystemsComponentsDistributedViaForge"];
    internal static readonly string[] ModulePredicates = ["IsSystemESpace", "IsSystemComponent", "IsProtectedESpace", "IsProtectedModule", "IsProtectedExtension", "IsReadonlyESpace", "IsHiddenCloudModule", "IsOutSystemsNowComponents"];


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

    static bool Counts(IEnumerable<string>? flags, bool application) =>
        flags is not null && flags.Any(f => (application ? ApplicationPredicates : ModulePredicates).Contains(f, StringComparer.Ordinal));

    static bool Independent(string? key, string? name) =>
        string.Equals(key, IndependentModulesKey, StringComparison.OrdinalIgnoreCase) || (string.IsNullOrEmpty(key) && string.Equals(name, IndependentModules, StringComparison.OrdinalIgnoreCase));

    // The application, when it is protected: Studio's predicates on its key (studioFlags, where the caller can read them),
    // its key in the list, or (no key given) its name, or a add-on row that flags it.
    internal static string? Application(string? key, string? name, JsonNode? row = null, Func<string?, bool, string[]?>? studioFlags = null)
    {
        if (Independent(key, name)) return null;
        if (Counts(studioFlags?.Invoke(key, true), true)) return string.IsNullOrEmpty(name) ? (Data.AppsByKey.GetValueOrDefault(key!) ?? key) : name;
        if (!string.IsNullOrEmpty(key) && Data.AppsByKey.TryGetValue(key, out var known)) return known;
        if (string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(name) && Data.AppNames.Contains(name)) return name;
        return Flagged(row) ? (string.IsNullOrEmpty(name) ? key : name) : null;
    }

    // The application of a protected module: Studio's predicates on its module key, its module key in the list, or (no key
    // given) its name. Null: not protected by the module itself (its application may still be).
    internal static string? ModuleApplication(string? moduleKey, string? moduleName = null, Func<string?, bool, string[]?>? studioFlags = null)
    {
        if (!string.IsNullOrEmpty(moduleKey))
        {
            if (Counts(studioFlags?.Invoke(moduleKey, false), false)) return Data.ModulesByKey.TryGetValue(moduleKey, out var listed) ? listed.app : "OutSystems";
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
