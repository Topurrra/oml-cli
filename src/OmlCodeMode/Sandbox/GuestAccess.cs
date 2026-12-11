using OmlCodeMode.Errors;

namespace OmlCodeMode.Sandbox;

/// <summary>One folder the AppContainer guest may be able to read, and whether the container SID has our ACE on it
/// right now.</summary> <param name="Kind">"readPath" (sandbox.readPaths) or "pythonHome".</param>
public sealed record GuestAccessEntry(string Path, string Kind, bool Granted);

/// <summary>
/// Opt-in read access for the AppContainer guest (config <c>sandbox.readPaths</c>), for hosts that run their own
/// executor too. A grant is one inheritable read+execute ACE for the container SID (derived from a fixed name, never
/// registered) on the folder: the guest can then read that folder and its children, and nothing else; it still cannot
/// write. Nothing here is ever granted unless a caller names the folder. Windows only (other platforms throw a
/// ConfigError, as there is no AppContainer). </summary>
public static class GuestAccess
{
    /// <summary>
    /// Validates a folder for a read grant and returns its full path. Refuses drive and share roots, the user-profile
    /// root and any folder that contains it (for example C:\Users), including through a junction or symlink, and
    /// folders that do not exist. </summary>
    public static string CheckReadPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw CodemodeException.ConfigError(
                "A readPaths entry is empty.", "Remove it or give a folder, for example \"specs\".");

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Directory.Exists(full))
        {
            throw CodemodeException.ConfigError(
                $"readPaths folder '{full}' does not exist.",
                "Create the folder or fix the path in sandbox.readPaths (relative paths resolve against the config file).");
        }

        Refuse(full, full);
        try
        {
            if (new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true) is { } target)
                Refuse(Path.TrimEndingDirectorySeparator(target.FullName), full);
        }
        catch (IOException) { } // not a link, or unreadable: the checks on the path itself still apply

        return full;
    }

    private static void Refuse(string resolved, string asListed)
    {
        const string how = "List the specific project folders the guest needs instead, for example \"specs\".";
        var root = Path.GetPathRoot(resolved);
        if (!string.IsNullOrEmpty(root) && SamePath(root.TrimEnd('\\', '/'), resolved.TrimEnd('\\', '/')))
        {
            throw CodemodeException.ConfigError(
                $"readPaths '{asListed}' is a drive or share root: that would let the guest read the whole disk.",
                how);
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
        {
            profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile));
            if (SamePath(profile, resolved) || IsUnder(profile, resolved))
            {
                throw CodemodeException.ConfigError(
                    $"readPaths '{asListed}' is your user-profile folder or contains it: that would expose your documents, keys and browser data to the guest.",
                    how);
            }
        }
    }

    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="child"/> is inside <paramref name="parent"/>.</summary>
    private static bool IsUnder(string child, string parent) =>
        child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Gives the container SID inheritable read+execute on <paramref name="folder"/>. Returns false when it
    /// was already granted.</summary>
    public static bool GrantRead(string folder)
    {
        var full = CheckReadPath(folder);
        if (!OperatingSystem.IsWindows())
            throw CodemodeException.ConfigError(
                "AppContainer read grants exist on Windows only.", "Remove sandbox.readPaths on this platform.");
        if (WindowsGuestIsolation.HasReadGrant(full)) return false;
        WindowsGuestIsolation.GrantRead(full);
        return true;
    }

    /// <summary>True when the container SID has our read+execute ACE on <paramref name="folder"/>. Needs no validation:
    /// it only reads.</summary>
    public static bool IsGranted(string folder)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(folder)) return false;
        return WindowsGuestIsolation.HasReadGrant(Path.GetFullPath(folder));
    }

    /// <summary>Removes the ACEs we added for the container SID from <paramref name="folder"/> and its children. False
    /// when there were none.</summary>
    public static bool Revoke(string folder)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(folder)) return false;
        return WindowsGuestIsolation.RevokeAccess(Path.GetFullPath(folder));
    }

    /// <summary>Status of each folder (missing folders are skipped).</summary>
    public static GuestAccessEntry[] Status(IEnumerable<(string Path, string Kind)> folders) =>
        folders.Where(static f => Directory.Exists(f.Path))
            .Select(static f => new GuestAccessEntry(Path.GetFullPath(f.Path), f.Kind, IsGranted(f.Path)))
            .ToArray();

    /// <summary>The container SID string (S-1-15-2-...), or null off Windows.</summary>
    public static string? ContainerSid =>
        OperatingSystem.IsWindows() ? WindowsGuestIsolation.ContainerSidString() : null;
}
