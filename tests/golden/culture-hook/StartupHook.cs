using System.Globalization;

// A .NET startup hook for tests/culture-check.ps1: DOTNET_STARTUP_HOOKS names this assembly, and it runs before the
// program's Main, in the child process only. It sets the culture the process runs under (the variable CULTURE_CHECK_NAME:
// a culture name such as tr-TR, or empty / "invariant" for the invariant culture). The system's own settings are not touched.
internal class StartupHook
{
    public static void Initialize()
    {
        var name = Environment.GetEnvironmentVariable("CULTURE_CHECK_NAME");
        var culture = string.IsNullOrEmpty(name) || name == "invariant" ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(name);
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }
}
