using System.Reflection;

namespace OmlCli;

// Service Studio's own ownership predicates: OutSystems.RuntimeCommon.Constants (ships with Service Studio) has static
// bool(ObjectKey) methods that say which applications Studio hides or greys and which modules are protected. They live
// in Core, not with PlatformApps in OmlCli.Shared: Type.GetType resolves in the load context of the calling assembly,
// and only Core's (Service Studio's) can see OutSystems.RuntimeCommon. Core passes Flags to PlatformApps; the launcher
// passes nothing, so there the list alone decides.
static class StudioPredicates
{
    // Set only inside `oml platform-predicates-test`: makes the predicates unreadable, so the list alone decides (the fallback).
    static bool off;

    sealed record Predicates(MethodInfo Parse, (string name, MethodInfo method)[] Application, (string name, MethodInfo method)[] Module);

    static readonly Lazy<(Predicates? api, string? reason)> predicates = new(Find);

    static (Predicates?, string?) Find()
    {
        try
        {
            var constants = Type.GetType("OutSystems.RuntimeCommon.Constants, OutSystems.RuntimeCommon", false)
                ?? throw new MissingMemberException("OutSystems.RuntimeCommon.Constants is not loaded here");
            var keyType = Type.GetType("OutSystems.ObjectKeys.ObjectKey, OutSystems.RuntimeCommon", false)
                ?? throw new MissingMemberException("OutSystems.ObjectKeys.ObjectKey");
            var parse = keyType.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, [typeof(string)])
                ?? throw new MissingMethodException("ObjectKey.Parse(string)");
            (string, MethodInfo)[] Bind(string[] names) => names.Select(n => (n, constants.GetMethod(n, BindingFlags.Public | BindingFlags.Static, [keyType])
                ?? throw new MissingMethodException(n))).ToArray();
            return (new Predicates(parse, Bind(PlatformApps.ApplicationPredicates), Bind(PlatformApps.ModulePredicates)), null);
        }
        catch (Exception e) { return (null, e.Message); }
    }

    // Why the predicates cannot be read here (null when they can); for debugging, never shown to the user.
    internal static string? Unavailable => off ? "switched off by the self-test" : predicates.Value.reason;

    // The names of Studio's predicates that are true for this key; null when they cannot be read (unknown, not "none").
    internal static string[]? Flags(string? key, bool application)
    {
        if (string.IsNullOrEmpty(key) || Unavailable is not null || predicates.Value.api is not { } api) return null;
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

    // `oml platform-predicates-test` (hidden): the predicates are read with no server and no Studio running, on real
    // OutSystems keys and on a key of nobody's.
    internal static string SelfTest()
    {
        if (Unavailable is { } why) return "Studio's predicates cannot be read: " + why;
        bool Has(string key, bool application, string flag) => Flags(key, application)?.Contains(flag) == true;
        if (!Has("8be17f2a-431c-4958-b894-c77b988a7271", false, "IsProtectedModule")) return "the OutSystemsUI module is not IsProtectedModule";
        if (!Has("992ce6c4-c3c4-4021-930a-ecd2a103cead", true, "IsReadonlyApplication")) return "the OutSystems UI application is not IsReadonlyApplication";
        if (!Has("95af914d-681a-4adc-b2bd-f546de23e411", true, "IsSystemApplication")) return "System Components is not IsSystemApplication";
        if (Flags(Guid.NewGuid().ToString(), false) is not { Length: 0 }) return "a key of nobody's has flags, or none could be read";
        if (PlatformApps.ModuleApplication("8be17f2a-431c-4958-b894-c77b988a7271", studioFlags: Flags) is null) return "the OutSystemsUI module is not protected";
        // With the predicates unreadable the list decides: the OutSystemsUI key by the list, Maps (which the predicates miss) too.
        off = true;
        try
        {
            if (Flags("8be17f2a-431c-4958-b894-c77b988a7271", false) is not null) return "the predicates were read while switched off";
            if (PlatformApps.ModuleApplication("8be17f2a-431c-4958-b894-c77b988a7271", studioFlags: Flags) != "OutSystems UI") return "with the predicates unreadable, the list did not protect the OutSystemsUI module";
            if (PlatformApps.ModuleApplication("95bb31d1-f079-4fd6-ab2e-5c8326855aaa", studioFlags: Flags) != "OutSystems Maps") return "with the predicates unreadable, the list did not protect the OutSystemsMaps module";
        }
        finally { off = false; }
        return "ok";
    }
}
