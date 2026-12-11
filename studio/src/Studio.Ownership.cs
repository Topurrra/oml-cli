using System.Reflection;

namespace ServiceStudioBridge;

/// <summary>
/// What Service Studio itself knows about who owns an application or a module: the same predicates
/// its Open from environment list uses to hide the system applications and grey the OutSystems
/// ones. They are static bool(ObjectKey) methods on OutSystems.RuntimeCommon.Constants, each a
/// lookup in a key set Studio ships, so they cost no server call.
///
/// A row carries the names of the ones that are true, as Studio names them (StudioFlags). An empty
/// array means none applies — the user's own; null means Studio's predicates couldn't be read, which
/// is not the same as "none", and status says so under Capabilities.Ownership.
/// </summary>
internal static partial class Studio
{
    /// <summary>What Studio's application list hides or greys (DownloadPresenter reads the first two).</summary>
    private static readonly string[] ApplicationFlagNames =
    [
        "IsSystemApplication",
        "IsReadonlyApplication",
        "IsHiddenCloudApplication",
        "IsOutSystemsComponentsDistributedViaForge",
    ];

    /// <summary>What Studio knows about a module: system, protected, read-only, cloud, OutSystems Now.</summary>
    private static readonly string[] ModuleFlagNames =
    [
        "IsSystemESpace",
        "IsSystemComponent",
        "IsProtectedESpace",
        "IsProtectedModule",
        "IsProtectedExtension",
        "IsReadonlyESpace",
        "IsContentESpace",
        "IsHiddenCloudModule",
        "IsOutSystemsNowComponents",
        "IsCloudComponent",
    ];

    private sealed record OwnershipApi(
        Type KeyType,
        MethodInfo Parse,
        (string Name, MethodInfo Method)[] Application,
        (string Name, MethodInfo Method)[] Module);

    private static readonly Lazy<OwnershipApi?> ownership =
        new(FindOwnership, LazyThreadSafetyMode.ExecutionAndPublication);

    private static OwnershipApi? FindOwnership()
    {
        try
        {
            var constants = Reflect.FindType("OutSystems.RuntimeCommon.Constants", "OutSystems.RuntimeCommon")
                ?? throw new MissingMemberException("OutSystems.RuntimeCommon.Constants");
            var keyType = Reflect.FindType("OutSystems.ObjectKeys.ObjectKey", "OutSystems.RuntimeCommon")
                ?? throw new MissingMemberException("OutSystems.ObjectKeys.ObjectKey");
            var parse = keyType.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, [typeof(string)])
                ?? throw new MissingMethodException(keyType.FullName, "Parse(string)");

            (string, MethodInfo)[] Bind(string[] names) => names
                .Select(n => (n, constants.GetMethod(n, BindingFlags.Public | BindingFlags.Static, [keyType])
                    ?? throw new MissingMethodException(constants.FullName, n)))
                .ToArray();

            return new OwnershipApi(keyType, parse, Bind(ApplicationFlagNames), Bind(ModuleFlagNames));
        }
        catch (Exception ex)
        {
            Log.Info($"Studio's ownership flags aren't available: {Reflect.Unwrap(ex).Message}");
            return null;
        }
    }

    /// <summary>
    /// The names of Studio's predicates that are true for this key, or null when they can't be read.
    /// The key the server gave is used as it is when it is already an ObjectKey.
    /// </summary>
    private static string[]? StudioFlags(object? key, bool application)
    {
        if (key == null || ownership.Value is not { } api)
        {
            return null;
        }

        try
        {
            var argument = api.KeyType.IsInstanceOfType(key)
                ? key
                : api.Parse.Invoke(null, [KeyId(key) ?? throw new BridgeException("The key has no text.")])!;
            var flags = new List<string>();
            foreach (var (name, method) in application ? api.Application : api.Module)
            {
                if (method.Invoke(null, [argument]) is true)
                {
                    flags.Add(name);
                }
            }

            return flags.ToArray();
        }
        catch (Exception ex)
        {
            // Half a list of flags would read as "the rest are false": unknown is reported instead.
            Log.Info($"Studio's ownership flags couldn't be read for a key: {Reflect.Unwrap(ex).Message}");
            return null;
        }
    }

    private static string OwnershipStatus() => ownership.Value != null
        ? "ok"
        : "unavailable: OutSystems.RuntimeCommon.Constants' ownership predicates or ObjectKey.Parse(string) not found";
}
