namespace OmlCli.Project;

// The author name when the `author` setting gives none, so agents have no reason to ask: the Windows
// user name, lower-cased, unless it is a shared name (user, admin, administrator). null otherwise; oml then asks.
static class AuthorDetect
{
    static readonly string[] SharedNames = ["user", "admin", "administrator"];

    internal static string? Detect() => FromUserName(Environment.UserName);

    // The name for a user name, or null: tests hand the user name in.
    internal static string? FromUserName(string? userName)
    {
        var name = userName?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(name) || name.Length > 100 || name.Any(char.IsControl) || SharedNames.Contains(name))
            return null;
        return name;
    }
}
