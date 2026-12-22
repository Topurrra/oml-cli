using System.Globalization;

namespace OmlCli.Shared;

// The launcher and Core both use it, so they look in the same places.
static class Locations
{
    // The Program Files folders, from the standard process variables first (a test redirects them), the known folders
    // second.
    static IEnumerable<string> ProgramFilesRoots()
    {
        var roots = new List<string>();
        foreach (var (name, known) in new[]
        {
            ("ProgramFiles", Environment.SpecialFolder.ProgramFiles),
            ("ProgramFiles(x86)", Environment.SpecialFolder.ProgramFilesX86)
        })
            if ((Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v
                : Environment.GetFolderPath(known)) is { Length: > 0 } root) roots.Add(root);
        return roots.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    // Service Studio 11's standard folders, the 64-bit one first.
    public static IReadOnlyList<string> ServiceStudioFolders =>
        OperatingSystem.IsMacOS()
            ? MacStudioFolders()
            : ProgramFilesRoots().Select(r => Path.Combine(r, @"OutSystems\Service Studio 11\Service Studio")).ToList();

    static IReadOnlyList<string> MacStudioFolders()
    {
        const string inner = "Contents/Resources/app/ServiceStudio.app/Contents/MacOS";
        if (Environment.GetEnvironmentVariable("OML_STUDIO_APP") is { Length: > 0 } app)
            return [Path.Combine(Path.GetFullPath(app), inner)];
        return [Path.Combine("/Applications/ServiceStudio.app", inner),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications/ServiceStudio.app", inner)];
    }

    public static string StudioExecutable => OperatingSystem.IsMacOS() ? "ServiceStudio" : "ServiceStudio.exe";

    public static string StudioVersionFile(string folder) => OperatingSystem.IsMacOS()
        ? Path.Combine(folder, "..", "Info.plist") : Path.Combine(folder, "Version.txt");

    public static string StudioBuild(string folder)
    {
        var file = StudioVersionFile(folder);
        if (!OperatingSystem.IsMacOS()) return File.ReadAllText(file).Split(' ', '\r', '\n')[0];
        try
        {
            var key = System.Xml.Linq.XDocument.Load(file).Root?.Element("dict")?.Elements("key")
                .FirstOrDefault(k => k.Value == "CFBundleShortVersionString");
            if (key?.ElementsAfterSelf().FirstOrDefault() is { } value && Version.TryParse(value.Value, out _))
                return value.Value;
        }
        catch (System.Xml.XmlException e) { throw new IOException($"Invalid {file}", e); }
        throw new IOException($"Missing or invalid CFBundleShortVersionString in {file}");
    }

    // The standard folder that holds Service Studio; with none installed, the first standard folder (so a message can
    // name it).
    public static string ServiceStudio
    {
        get
        {
            var folders = ServiceStudioFolders;
            return folders.FirstOrDefault(f => File.Exists(Path.Combine(f, "OutSystems.Model.V1.dll")))
                ?? folders.FirstOrDefault(f => File.Exists(Path.Combine(f, StudioExecutable)))
                ?? (folders is [var first, ..] ? first
                    : @"C:\Program Files\OutSystems\Service Studio 11\Service Studio");
        }
    }

    // The folders looked in, for the message when Service Studio is not found.
    public static string ServiceStudioLooked => string.Join(", ", ServiceStudioFolders);

    // Service Studio's MCP server (Edit > MCP Server > Start MCP server).
    public static int StudioPort =>
        ProjectSettings.Current.StudioPort ?? 41820;
    // The session token Service Studio granted oml-cli after a person clicked Approve: an authorization secret, so it
    // lives in the temp folder, never in a project.
    public static string StudioTokenFile =>
        Path.Combine(Path.GetTempPath(), "oml-cli", $"studio-token-{StudioPort}");
    // Whether that token is cached (a file read: no MCP message, no dialog).
    public static bool StudioTokenCached() =>
        File.Exists(StudioTokenFile) && File.ReadAllText(StudioTokenFile).Trim().Length > 0;
    // The whole address, when it is not the default one (outsystems.mcpServer of the project configuration, set by
    // ApplyEnvironment).
    public static string StudioUrl =>
        ProjectSettings.Current.StudioUrl is { Length: > 0 } url ? url : $"http://127.0.0.1:{StudioPort}/mcp";

    // The two standard per-user folders: the process environment first (Environment.GetFolderPath ignores a variable a
    // test redirected), the Windows known folder second.
    public static string LocalApp => Environment.GetEnvironmentVariable("LOCALAPPDATA") is { Length: > 0 } l ? l
        : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static string RoamingApp => Environment.GetEnvironmentVariable("APPDATA") is { Length: > 0 } a ? a
        : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    // oml's own folder: every folder below is in it, the one place oml keeps its state and caches. No variable moves
    // any of them.
    public static string OmlFolder => Path.Combine(LocalApp, "oml-cli");
    static string In(params string[] parts) => Path.Combine([OmlFolder, .. parts]);

    // The map folder (one folder per project), the read store beside it (maps\_store, which map commands never list),
    // staged records and the caches of search and doc reading.
#if OML_READONLY
    public static string Maps => In("analyst", "maps");
#else
    public static string Maps => In("maps");
#endif
    public static string Store => Path.Combine(Maps, "_store");
    public static string Staged => In("staged");
#if OML_READONLY
    public static string SearchCache => In("analyst", "search-index.oml2");
#else
    public static string SearchCache => In("search-index.oml2");
#endif
    public static string DocCache => In("doc-cache");
    public static string Library => In("library");
    public static string RecentProjects => In("projects.json");
    public static string TeamRulesCache => In("skills-cache");
    public static string CompanySkills => In("skills");
    public static string SetupLog => In("setup.log");
    public static string BrowserSession => In("browser-session.json");
    public static string WarmState => In("warm");
    public static string UsageLog => In("usage.jsonl");
    public static string DashboardWork => In("dashboard");

    // The permit and its log: only the person's own profile folder reaches them.
    public static string StudioPermit => In("studio-permit.json");
    public static string StudioPermitLog => In("studio-permit-log.txt");

    // One line per Service Studio build whose self-test passed.
    public static string SelfTestRecord => In("selftest-passed.txt");

    // The Service Studio version oml studio last saw and which of its tools worked with it (oml studio status writes
    // it, oml doctor and the dashboard read it): oml's own local state, never kept inside Service Studio.
    public static string StudioCanary => In("studio-canary.json");

    // oml's data folder for oml studio (oml's part inside Service Studio): %LOCALAPPDATA%\oml-cli\studio
    // (token, config.json, studio.log, downloads, and published.json: StudioPublishRecord).
    public static string StudioHome => In("studio");

    // The per-user Start menu Programs folder.
    public static string StartMenuPrograms =>
        Path.Combine(RoamingApp, "Microsoft", "Windows", "Start Menu", "Programs");

    static IEnumerable<string> BrowserRoots() =>
        OperatingSystem.IsMacOS()
            ? ["/Applications", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications")]
            : new[] { Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Environment.GetEnvironmentVariable(
            "ProgramFiles"),
            Environment.GetEnvironmentVariable("LocalAppData"),
            // the known folder too: a redirected LOCALAPPDATA (a test's scratch) still finds the per-user browser
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) }
                .OfType<string>().Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);

    static readonly string[] BrowserTails =
        OperatingSystem.IsMacOS()
            ? ["Microsoft Edge.app/Contents/MacOS/Microsoft Edge", "Google Chrome.app/Contents/MacOS/Google Chrome"]
            : [@"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe"];

    // The folders looked in, for the message when no browser is found.
    public static string BrowserLooked =>
        string.Join(
            ", ", BrowserTails.SelectMany(t => BrowserRoots().Select(r => Path.GetDirectoryName(Path.Combine(r, t))!)));

    // Headless Edge or Chrome for `oml browser`, found in the standard folders.
    public static string? BrowserPath()
    {
        var found =
            BrowserTails.SelectMany(t => BrowserRoots().Select(r => Path.Combine(r, t))).Where(File.Exists).ToList();
        // Edge first, but not one whose policy turns DevTools off when Chrome is allowed: a company PC often blocks
        // only Edge.
        return found.FirstOrDefault(p => DevToolsBlockedBy(p) is null) ?? found.FirstOrDefault();
    }

    // Why a browser policy turns DevTools off for this browser (RemoteDebuggingAllowed = 0, machine or user policy), or
    // null. oml only reads the policy, never changes it.
    public static string? DevToolsBlockedBy(string exe)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var (key, name) = exe.Contains("Edge", StringComparison.OrdinalIgnoreCase)
            ? (@"SOFTWARE\Policies\Microsoft\Edge", "Edge") : (@"SOFTWARE\Policies\Google\Chrome", "Chrome");
        foreach (var (hive, label) in new[]
        {
            (Microsoft.Win32.Registry.LocalMachine, "HKLM"),
            (Microsoft.Win32.Registry.CurrentUser, "HKCU")
        })
        {
            using var policies = hive.OpenSubKey(key);
            if (policies?.GetValue("RemoteDebuggingAllowed") is 0)
                return $"{name} remote debugging is turned off by policy ({label}\\{key}\\RemoteDebuggingAllowed = 0)";
        }
        return null;
    }
}
