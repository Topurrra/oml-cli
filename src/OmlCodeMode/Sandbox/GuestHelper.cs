using System.Security.Cryptography;
using System.Text;

namespace OmlCodeMode.Sandbox;

/// <summary>
/// A host-injected helper module: Python source the guest loads before the program and exposes as <c>helpers.&lt;Name&gt;</c>.
/// It is ordinary guest code: it runs inside the guest with the guest's restrictions and the same guest API
/// (call, parallel, namespace proxies, ...), and never gets host access the program does not have.
/// </summary>
public sealed record GuestHelper(string Name, string Source)
{
    /// <summary>SHA-256 (hex) of the UTF-8 source; the log records it so a verify can tell a changed helper.</summary>
    public string Sha256 => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Source))).ToLowerInvariant();

    /// <summary>A helper name is an ASCII identifier (so <c>helpers.name</c> works) and not a Python keyword.</summary>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || char.IsAsciiDigit(name[0]))
            return false;
        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
                return false;
        }

        return !Keywords.Contains(name);
    }

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del",
        "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in", "is", "lambda", "nonlocal",
        "not", "or", "pass", "raise", "return", "try", "while", "with", "yield",
    };
}
