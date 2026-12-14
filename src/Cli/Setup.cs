using System.Runtime.Versioning;
using Microsoft.Win32;
using OmlCli.Shared.Terminal;

namespace OmlCli.Cli;

// `oml menu explorer`: Explorer right-click entries for the current user, so a developer can convert fonts and images,
// export OpenAPI and make architecture pages without a terminal. It writes only under HKCU\Software\Classes (no admin),
// and marks every key it creates with the OmlSetup value: --remove deletes only marked keys, and an unmarked key with
// oml's verb name is never changed. `oml menu explorer run <action> <path>`, what the entries call, is ExplorerAction.
[SupportedOSPlatform("windows")]
static class Setup
{
    internal const string Usage =
        "oml menu explorer [--remove | --status]   |   oml menu explorer run <font|image|ico|trace|openapi|dashboard|fonts|images|architecture> <path> [--no-ui]";
    const string Marker = "OmlSetup", MarkerValue = "oml-cli";
    const string ClassesRoot = @"Software\Classes";
    // Only the tests use another root: a throwaway key under HKCU\Software, never the real Classes key.
    const string TestRootPrefix = @"Software\oml-setup-test-";
    internal static readonly string[] Fonts = [".ttf", ".otf", ".woff"];
    internal static readonly string[] Images = [".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".svg"];
    internal static readonly string[] Rasters = [".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp"];

    sealed record Entry(string Parent, string Verb, string Label, string Action, string Arg);

    static IEnumerable<Entry> Entries()
    {
        foreach (var ext in Fonts)
            yield return new(
                $@"SystemFileAssociations\{ext}\shell", "oml.font.woff2", "oml: Convert to WOFF2", "font", "%1");
        foreach (var ext in Images)
            yield return new(
                $@"SystemFileAssociations\{ext}\shell", "oml.image.optimize", "oml: Optimize image", "image", "%1");
        foreach (var ext in Images)
            yield return new(
                $@"SystemFileAssociations\{ext}\shell", "oml.image.ico", "oml: Convert to ICO", "ico", "%1");
        foreach (var ext in Rasters)
            yield return new(
                $@"SystemFileAssociations\{ext}\shell", "oml.image.trace", "oml: Trace to SVG", "trace", "%1");
        yield return new(@"SystemFileAssociations\.oml\shell", "oml.openapi", "oml: OpenAPI", "openapi", "%1");
        yield return new(
            @"SystemFileAssociations\.oml\shell", "oml.dashboard", "oml: Open in dashboard", "dashboard", "%1");
        // A right-click on a folder passes it as %1; a right-click on the empty space inside an open folder passes it
        // as %V.
        foreach (var (parent, arg) in new[] { (@"Directory\shell", "%1"), (@"Directory\Background\shell", "%V") })
        {
            yield return new(parent, "oml.folder.fonts", "oml: Convert all fonts to WOFF2", "fonts", arg);
            yield return new(parent, "oml.folder.images", "oml: Optimize all images", "images", arg);
            yield return new(parent, "oml.folder.architecture", "oml: Architecture report", "architecture", arg);
        }
    }

    public static int Run(string[] args)
    {
        if (args.FirstOrDefault() == "run") return ExplorerAction.Run(args[1..]);
        var root = ClassesRoot;
        string? mode = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--remove" or "--status" && mode is null) mode = args[i];
            else if (args[i] == "--registry-root" && i + 1 < args.Length) root = args[++i];
            else return Fail($"Usage: {Usage}", 2);
        }
        if (root != ClassesRoot
            && !(root.StartsWith(TestRootPrefix, StringComparison.Ordinal) && root.Length > TestRootPrefix.Length
            && root[TestRootPrefix.Length..].All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
            return Fail(
                $"--registry-root is for tests only and must look like {TestRootPrefix}<letters, digits, ->.", 2);
        var exe = Environment.ProcessPath;
        if (mode != "--remove"
            && (exe is null || !Path.GetFileName(exe).Equals("oml.exe", StringComparison.OrdinalIgnoreCase)))
            return Fail("Run oml.exe itself (not through dotnet), so the entries can call it.", 2);
        // Explorer reads %1, %V, %L, ... in a command; a '%' in the exe path could become one of them.
        if (mode is null && exe!.Contains('%'))
            return Fail(
                $"The path of oml.exe contains '%', which Explorer reads as a placeholder: {exe}. Move oml.exe to a folder without '%' and run oml menu explorer there.",
                2);
        try
        {
            return mode switch
            {
                "--remove" => Remove(root),
                "--status" => Status(root, exe!),
                _ => Install(root, exe!)
            };
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return Fail($"Cannot change HKCU\\{root}: {e.Message}", 1);
        }
    }

    static int Fail(string message, int code)
    {
        TerminalOutput.PrintObject(new { error = message });
        return code;
    }

    static string Command(string exe, Entry e) => $"\"{exe}\" menu explorer run {e.Action} \"{e.Arg}\"";
    static string KeyPath(string root, Entry e) => $@"{root}\{e.Parent}\{e.Verb}";
    static bool Ours(RegistryKey key) => key.GetValue(Marker) as string == MarkerValue;

    static int Install(string root, string exe)
    {
        var hkcu = Registry.CurrentUser;
        var entries = Entries().ToList();
        // Check everything first, so a refusal leaves the registry exactly as it was.
        var foreign =
            entries.Where(e => { using var k = hkcu.OpenSubKey(KeyPath(root, e)); return k is not null && !Ours(k); })
            .Select(e => @"HKCU\" + KeyPath(root, e)).ToList();
        if (foreign.Count > 0)
            return Fail(
                "Nothing changed. These keys have oml's names but oml did not make them, so it will not overwrite them: "
                + string.Join(
                    ", ", foreign) + ". Remove or rename them yourself, then run oml menu explorer again.", 1);
        foreach (var e in entries)
        {
            CreateParents(hkcu, root, e.Parent);
            using var verb = hkcu.CreateSubKey(KeyPath(root, e), writable: true);
            verb.SetValue("", e.Label);
            verb.SetValue(Marker, MarkerValue);
            verb.SetValue("MultiSelectModel", "Single"); // one file or folder at a time; many files at once go through the folder entries
            using var command = verb.CreateSubKey("command", writable: true);
            command.SetValue("", Command(exe, e));
        }
        TerminalOutput.PrintObject(new
        {
            installed = entries.Select(e => @"HKCU\" + KeyPath(root, e)).ToList(),
            exe,
            note = "Right-click a font, an image, an .oml file or a folder in Explorer. On Windows 11, choose 'Show more options' first. Remove them with: oml menu explorer --remove",
        });
        return 0;
    }

    // Each missing key on the way to the verbs is created with the marker, so --remove can delete it again once it is
    // empty.
    static void CreateParents(RegistryKey hkcu, string root, string parent)
    {
        var path = root;
        foreach (var part in parent.Split('\\'))
        {
            path += "\\" + part;
            using var existing = hkcu.OpenSubKey(path);
            if (existing is not null) continue;
            using var created = hkcu.CreateSubKey(path, writable: true);
            created.SetValue(Marker, MarkerValue);
        }
    }

    static int Remove(string root)
    {
        var hkcu = Registry.CurrentUser;
        var removed = new List<string>();
        var skipped = new List<string>();
        var parents = Entries().Select(e => e.Parent).Distinct().ToList();
        foreach (var parent in parents)
        {
            using var key = hkcu.OpenSubKey($@"{root}\{parent}", writable: true);
            if (key is null) continue;
            // Every oml.* verb under the parents oml uses, also ones an older oml added; only marked ones are deleted.
            foreach (var name in key.GetSubKeyNames()
                .Where(n => n.StartsWith("oml.", StringComparison.OrdinalIgnoreCase)))
            {
                bool ours;
                using (var verb = key.OpenSubKey(name)) ours = verb is not null && Ours(verb);
                if (ours)
                {
                    key.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                    removed.Add($@"HKCU\{root}\{parent}\{name}");
                }
                else skipped.Add($@"HKCU\{root}\{parent}\{name}");
            }
        }
        foreach (var parent in parents) PruneParents(hkcu, root, parent);
        TerminalOutput.PrintObject(new
        {
            removed,
            skipped,
            note = skipped.Count > 0
                ? "Skipped keys have oml's names but oml did not make them; they were left as they are." : null,
        });
        return 0;
    }

    // Deletes, from the deepest up, the keys oml created that are now empty (only the marker left). Stops at the first
    // other key.
    static void PruneParents(RegistryKey hkcu, string root, string parent)
    {
        var parts = parent.Split('\\');
        for (var n = parts.Length; n > 0; n--)
        {
            var path = root + "\\" + string.Join("\\", parts[..n]);
            using (var key = hkcu.OpenSubKey(path))
            {
                if (key is null) continue;
                if (!Ours(key) || key.SubKeyCount > 0 || key.ValueCount > 1) return;
            }
            try { hkcu.DeleteSubKey(path, throwOnMissingSubKey: false); }
            catch (InvalidOperationException) { return; } // another program added a subkey just now: keep the key
        }
    }

    static int Status(string root, string exe)
    {
        var hkcu = Registry.CurrentUser;
        var entries = Entries().Select(e =>
        {
            using var key = hkcu.OpenSubKey(KeyPath(root, e));
            using var command = key?.OpenSubKey("command");
            var text = command?.GetValue("") as string;
            var state =
                key is null ? "missing" : !Ours(key) ? "not made by oml" : string.IsNullOrEmpty(text) ? "incomplete"
                : text == Command(exe, e) || text == Command(exe, e).Replace(" explorer-menu run ", " setup run ")
                    ? "installed" // entries made before the rename still work (old name alias)
                 : "other oml.exe";
            return new { key = @"HKCU\" + KeyPath(root, e), label = e.Label, state, command = text };
        }).ToList();
        var installed = entries.Count(e => e.state == "installed");
        TerminalOutput.PrintObject(new
        {
            installed,
            total = entries.Count,
            entries,
            note = installed == entries.Count ? null
                : entries.Any(e => e.state == "not made by oml")
                    ? "Some keys have oml's names but oml did not make them; oml menu explorer will not overwrite them."
                : "Run oml menu explorer to add or update the missing entries.",
        });
        return 0;
    }
}
