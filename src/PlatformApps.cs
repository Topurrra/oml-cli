using System.Text.Json.Nodes;

namespace OmlCli;

// The OutSystems platform and system applications (System Components, Service Center, Users, LifeTime, ...) and the
// OutSystems-owned ones Service Studio greys (OutSystems UI, Charts, Maps, Templates, Sample Data, ...), with their
// modules: oml never changes them (read only), and oml studio pull --all skips them (pull --app or pull <Module> names
// them, so they are pulled). A developer's change goes into their own application or a new one.
// The list is Data/platform-apps.json (embedded; compiled into the launcher and Core). Its keys come from OutSystems'
// own packages, so they are the same in every environment; how to refresh it is in the file's "refresh" field.
// Independent Modules (the bucket of modules in no application) holds the user's own modules: never protected.
static class PlatformApps
{
    internal const string IndependentModulesKey = "00000000-0000-0000-0000-006f74686572";
    internal const string IndependentModules = "Independent Modules";
    // Tests only: more module keys to treat as OutSystems modules (comma-separated). It can only add protection.
    internal const string ExtraKeysVariable = "OML_PLATFORM_MODULE_KEYS";

    sealed record Lists(Dictionary<string, string> AppsByKey, HashSet<string> AppNames, Dictionary<string, (string name, string app)> ModulesByKey, Dictionary<string, string> AppOfModuleName);

    static readonly Lazy<Lists> data = new(Load);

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

    static bool Independent(string? key, string? name) =>
        string.Equals(key, IndependentModulesKey, StringComparison.OrdinalIgnoreCase) || (string.IsNullOrEmpty(key) && string.Equals(name, IndependentModules, StringComparison.OrdinalIgnoreCase));

    // The application, when it is protected: its key in the list, or (no key given) its name, or a bridge row that flags it.
    internal static string? Application(string? key, string? name, JsonNode? row = null)
    {
        if (Independent(key, name)) return null;
        if (!string.IsNullOrEmpty(key) && data.Value.AppsByKey.TryGetValue(key, out var known)) return known;
        if (string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(name) && data.Value.AppNames.Contains(name)) return name;
        return Flagged(row) ? (string.IsNullOrEmpty(name) ? key : name) : null;
    }

    // The application of a protected module: its module key in the list (or in OML_PLATFORM_MODULE_KEYS), or (no key
    // given) its name. Null: not protected by the module itself (its application may still be).
    internal static string? ModuleApplication(string? moduleKey, string? moduleName = null)
    {
        if (!string.IsNullOrEmpty(moduleKey))
        {
            if (data.Value.ModulesByKey.TryGetValue(moduleKey, out var m)) return m.app;
            if (Environment.GetEnvironmentVariable(ExtraKeysVariable) is { Length: > 0 } extra
                && extra.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Contains(moduleKey, StringComparer.OrdinalIgnoreCase))
                return ExtraKeysVariable;
            return null;
        }
        return !string.IsNullOrEmpty(moduleName) && data.Value.AppOfModuleName.TryGetValue(moduleName, out var app) ? app : null;
    }

    // A module name of the list (publish and references name an open module; module names are unique in an environment).
    internal static string? ApplicationOfModuleName(string moduleName) => data.Value.AppOfModuleName.GetValueOrDefault(moduleName);

    // A bridge row (listApplications or listModules) that says itself the application is the platform's or not
    // changeable: a true IsSystem, IsHidden, IsPlatform, IsOutSystems, IsReadOnly, IsProtected (any field whose name says
    // system, hidden, platform, outsystems, read only or protected), a false IsEditable or CanEdit/CanChange/CanModify,
    // or an owner, vendor or publisher "OutSystems". The bridge has no such field yet (0.18.0); Studio's own flags,
    // when it exposes them, are read by these names.
    internal static bool Flagged(JsonNode? row)
    {
        if (row is not JsonObject o) return false;
        foreach (var (name, value) in o)
        {
            if (value is not JsonValue v) continue;
            var n = name.ToLowerInvariant();
            if (v.TryGetValue<bool>(out var b))
            {
                if (b && (n.Contains("system") || n.Contains("hidden") || n.Contains("platform") || n.Contains("outsystems") || n.Contains("readonly") || n.Contains("protected"))) return true;
                if (!b && (n.Contains("editable") || n.Contains("canedit") || n.Contains("canchange") || n.Contains("canmodify") || n.Contains("changeable"))) return true;
            }
            else if (v.TryGetValue<string>(out var s) && n is "owner" or "ownername" or "vendor" or "publisher" or "createdby" && s.Trim().Equals("OutSystems", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static string Refusal(string module, string app) =>
        $"{module} belongs to {app}, an OutSystems application: oml never changes it. Put a copy of what you need in your own application or a new one.";
}
