using System.Diagnostics;

namespace OmlCodeMode.Sandbox;

/// <summary>
/// Makes Python children (and anything else that honours these variables) use UTF-8 for stdio and default file
/// encodings, so printing tool output never throws on a legacy Windows code page. A value the user already set wins.
/// </summary>
internal static class Utf8Environment
{
    public static void Apply(ProcessStartInfo psi)
    {
        psi.Environment.TryAdd("PYTHONUTF8", "1");
        psi.Environment.TryAdd("PYTHONIOENCODING", "utf-8");
    }
}
