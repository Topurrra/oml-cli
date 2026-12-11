using System.Reflection;
using OmlCli.Shared;

namespace OmlCli.Core.StudioLink;

// Service Studio's own ownership predicates: OutSystems.RuntimeCommon.Constants (ships with Service Studio) has static
// bool(ObjectKey) methods that say which applications Studio hides or greys and which modules are protected. They live
// in Core, not with PlatformApps in OmlCli.Shared: Type.GetType resolves in the load context of the calling assembly,
// and only Core's (Service Studio's) can see OutSystems.RuntimeCommon. Core passes Flags to PlatformApps; the launcher
// passes nothing, so there the list alone decides.
static class StudioPredicates
{
    // Set only by the tests (tests/OmlCli.Tests, PlatformPredicatesTests): makes the predicates unreadable, so the list
    // alone decides (the fallback).
    internal static bool Off;

    sealed record Predicates(
        MethodInfo Parse, (string name, MethodInfo method)[] Application, (string name, MethodInfo method)[] Module);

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
            (string, MethodInfo)[] Bind(string[] names) =>
                names.Select(n => (n, constants.GetMethod(n, BindingFlags.Public | BindingFlags.Static, [keyType])
                ?? throw new MissingMethodException(n))).ToArray();
            return (
                new Predicates(parse, Bind(PlatformApps.ApplicationPredicates), Bind(PlatformApps.ModulePredicates)),
                null);
        }
        catch (Exception e) { return (null, e.Message); }   // reflection into Service Studio throws many types; the reason is kept for Unavailable
    }

    // Why the predicates cannot be read here (null when they can); for debugging, never shown to the user.
    internal static string? Unavailable => Off ? "switched off by the tests" : predicates.Value.reason;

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
}
