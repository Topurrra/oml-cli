namespace OmlCli;

// Linked into OmlCli.Core as well (see the Core csproj), so the launcher and the commands look in the same places.
static class Locations
{
    public static string ServiceStudio
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("OML_SERVICE_STUDIO");
            return string.IsNullOrWhiteSpace(env) ? @"C:\Program Files\OutSystems\Service Studio 11\Service Studio" : env;
        }
    }

    // Service Studio's MCP server (Edit > MCP Server > Start MCP server).
    public static int StudioPort => int.TryParse(Environment.GetEnvironmentVariable("OML_STUDIO_PORT"), out var p) ? p : 41820;
    // OML_STUDIO_URL: the whole address, when it is not the default one (the project profile sets it from outsystems.mcpServer).
    public static string StudioUrl => Environment.GetEnvironmentVariable("OML_STUDIO_URL") is { Length: > 0 } url ? url : $"http://127.0.0.1:{StudioPort}/mcp";

    // One line per Service Studio build whose self-test passed. OML_SELFTEST_RECORD (tests only) points it at another
    // file, so a test that removes the build from the record does not touch the record other oml processes read.
    public static string SelfTestRecord => Environment.GetEnvironmentVariable("OML_SELFTEST_RECORD") is { Length: > 0 } record
        ? Path.GetFullPath(record)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "oml-cli", "selftest-passed.txt");

    // The Service Studio version oml studio last saw and which of its tools worked with it (oml studio status writes it,
    // oml doctor and the dashboard read it): oml's own local state, never kept inside Service Studio. OML_STUDIO_CANARY
    // (tests only) points it at another file.
    public static string StudioCanary => Environment.GetEnvironmentVariable("OML_STUDIO_CANARY") is { Length: > 0 } canary
        ? Path.GetFullPath(canary)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "oml-cli", "studio-canary.json");

    // oml's data folder for oml studio (oml's part inside Service Studio): OML_STUDIO_HOME, else %LOCALAPPDATA%\oml-cli\studio
    // (token, config.json, studio.log, downloads, and published.json: StudioPublishRecord).
    public static string StudioHome => Environment.GetEnvironmentVariable("OML_STUDIO_HOME") is { Length: > 0 } h ? Path.GetFullPath(h)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "oml-cli", "studio");

    // Headless Edge or Chrome for `oml browser`. OML_BROWSER wins when it is set.
    public static string? BrowserPath()
    {
        var env = Environment.GetEnvironmentVariable("OML_BROWSER");
        if (!string.IsNullOrEmpty(env)) return File.Exists(env) ? env : null;
        var roots = new[] { Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Environment.GetEnvironmentVariable("ProgramFiles"),
            Environment.GetEnvironmentVariable("LocalAppData") }.Where(r => !string.IsNullOrEmpty(r));
        var tails = new[] { @"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe" };
        var found = tails.SelectMany(t => roots.Select(r => Path.Combine(r!, t))).Where(File.Exists).ToList();
        // Edge first, but not one whose policy turns DevTools off when Chrome is allowed: a company PC often blocks only Edge.
        return found.FirstOrDefault(p => DevToolsBlockedBy(p) is null) ?? found.FirstOrDefault();
    }

    // Why a browser policy turns DevTools off for this browser (RemoteDebuggingAllowed = 0, machine or user policy), or null.
    // oml only reads the policy, never changes it.
    public static string? DevToolsBlockedBy(string exe)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var (key, name) = exe.Contains("Edge", StringComparison.OrdinalIgnoreCase)
            ? (@"SOFTWARE\Policies\Microsoft\Edge", "Edge") : (@"SOFTWARE\Policies\Google\Chrome", "Chrome");
        foreach (var (hive, label) in new[] { (Microsoft.Win32.Registry.LocalMachine, "HKLM"), (Microsoft.Win32.Registry.CurrentUser, "HKCU") })
        {
            using var policies = hive.OpenSubKey(key);
            if (policies?.GetValue("RemoteDebuggingAllowed") is 0)
                return $"{name} remote debugging is turned off by policy ({label}\\{key}\\RemoteDebuggingAllowed = 0)";
        }
        return null;
    }
}
