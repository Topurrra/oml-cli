using System.Text.RegularExpressions;

namespace OmlCli;

// The author name when neither OML_AUTHOR nor the `author` setting gives one, so agents have no reason to ask:
//   1. the Windows user name, lower-cased, unless it is a shared name (user, admin, administrator);
//   2. the GitHub user name from the GitHub CLI's hosts.yml (GH_CONFIG_DIR, else %APPDATA%\GitHub CLI): only the `user:` value
//      is read. That file can hold a token: no other line is kept, printed or logged. No network, no process.
// null when neither exists; oml then asks, as before. OML_AUTHOR_DETECT=0 turns detection off (the tests).
static class AuthorDetect
{
    static readonly string[] SharedNames = ["user", "admin", "administrator"];
    // A GitHub user name: letters, digits and single hyphens. A token (gho_..., ghp_...) never matches.
    static readonly Regex GitHubName = new("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$", RegexOptions.CultureInvariant);
    const long MaxHostsFile = 1_000_000;

    internal static string? Detect() => Detect(Environment.UserName, Environment.GetEnvironmentVariable, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    // The inputs are injected: the user name, the environment reader and the APPDATA fallback.
    internal static string? Detect(string? userName, Func<string, string?> env, string appDataFallback)
    {
        if (env("OML_AUTHOR_DETECT") == "0") return null;
        return FromUserName(userName) ?? FromGitHub(env, appDataFallback);
    }

    internal static string? FromUserName(string? userName)
    {
        var name = userName?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(name) || name.Length > 100 || name.Any(char.IsControl) || SharedNames.Contains(name)) return null;
        return name;
    }

    internal static string? HostsFile(Func<string, string?> env, string appDataFallback)
    {
        var dir = env("GH_CONFIG_DIR") is { Length: > 0 } custom ? custom
            : Path.Combine(env("APPDATA") is { Length: > 0 } app ? app : appDataFallback, "GitHub CLI");
        return Path.Combine(dir, "hosts.yml");
    }

    // The first `user:` value (github.com's first), read line by line; every other line is dropped unseen.
    internal static string? FromGitHub(Func<string, string?> env, string appDataFallback)
    {
        try
        {
            var file = HostsFile(env, appDataFallback);
            if (file is null || !File.Exists(file) || new FileInfo(file).Length > MaxHostsFile) return null;
            string? host = null, first = null;
            foreach (var line in File.ReadLines(file))
            {
                if (line.Length > 0 && !char.IsWhiteSpace(line[0]) && !line.StartsWith('#') && line.TrimEnd().EndsWith(':')) { host = line.TrimEnd().TrimEnd(':').Trim('"', '\''); continue; }
                var text = line.TrimStart();
                if (!text.StartsWith("user:", StringComparison.Ordinal)) continue;
                var value = text[5..].Trim().Trim('"', '\'');
                if (!GitHubName.IsMatch(value)) continue;
                if (string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase)) return value;
                first ??= value;
            }
            return first;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}
