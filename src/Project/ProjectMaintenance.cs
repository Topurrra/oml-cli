using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
#if !OML_READONLY
using OmlCli.Skills;
#endif

namespace OmlCli.Project;

// Receipts live outside the checkout. A project cannot declare its own files safe to replace.
static class ProjectMaintenance
{
#if OML_READONLY
    const string Edition = "analyst";
#else
    const string Edition = "developer";
#endif
    internal sealed record Report(string Edition, string[] Updates, string[] Conflicts, string? Skipped = null);
    sealed record Receipt(string Build, Dictionary<string, string> Files, Report Status);
    internal static string Mode(string root)
    {
        var config = ProjectConfig.Load(root);
#if !OML_READONLY
        if (config.Error != null) return "off";
#endif
        return config.Get("project.autoRefresh") switch
        {
            "" or "auto" => "auto", "notify" => "notify", _ => "off"
        };
    }

    internal static void OnUse(string[] args)
    {
        if (args is [] or ["project" or "create" or "config" or "hooks" or "warm" or "version" or "--version", ..]
            || args[0].StartsWith('-') || args.Contains("--dry-run") || args.Contains("--no-profile")) return;
        try
        {
            if (ProjectConfig.RootOf(null) is not { } root || !File.Exists(Path.Combine(root, "skill", "SKILL.md"))) return;
            var mode = Mode(root);
            if (mode == "off") return;
            var result = Check(root, preview: mode == "notify", automatic: true);
            if (result.Updates.Length > 0 && mode == "notify")
                Console.Error.WriteLine("Project updates available. Preview with oml project refresh --dry-run.");
            if (result.Conflicts.Length > 0)
                Console.Error.WriteLine("Kept customized project files. Review with oml project refresh --dry-run.");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.Error.WriteLine("Project refresh skipped. Run oml project refresh --dry-run for details.");
        }
    }

    static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    // Never follow a project-controlled link when updating a managed file.
    internal static bool Safe(string root, string relative)
    {
        var path = root;
        foreach (var segment in relative.Split('/', '\\'))
        {
            if (segment is "" or "." or "..") return false;
            path = Path.Combine(path, segment);
            if (new FileInfo(path).LinkTarget != null || new DirectoryInfo(path).LinkTarget != null ||
                ((File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)))
                return false;
        }
        return true;
    }

    static void Replace(string path, byte[] bytes, string? before)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(tmp, bytes);
            if (before != null && Digest(File.ReadAllBytes(path)) != before) throw new IOException("Changed during refresh.");
            File.Move(tmp, path, overwrite: before != null);
        }
        finally { File.Delete(tmp); }
    }

    internal static Report Check(string root, bool preview, bool automatic = false, bool includeAgents = true)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        Report Skip(string reason) => new(Edition, [], [], reason);
        var stamp = Path.Combine(root, "skill", ".oml-version");
        var skill = Path.Combine(root, "skill", "SKILL.md");
        if (!Safe(root, "skill/SKILL.md") || !File.Exists(skill)) return Skip("No local skill copy.");
        if (!Safe(root, ".oml/oml-config.json")) return Skip("Linked settings file.");
        var analyst = File.ReadLines(skill).Take(5).Any(line => line.Trim() == "name: oml-analyst");
        if (analyst != (Edition == "analyst") || (!analyst && File.Exists(Path.Combine(root, "FirstPrompt.md")) &&
            !File.Exists(stamp))) return Skip("Workspace edition mismatch.");
        string build = $"{typeof(ProjectMaintenance).Module.ModuleVersionId}|{Environment.ProcessPath}|{AppContext.BaseDirectory}";
#if !OML_READONLY
        if (CreateCommand.SkillFolder() is not { } source) return Skip("Installed skill folder unavailable.");
        if (Path.GetFullPath(source).Equals(Path.Combine(root, "skill"), StringComparison.OrdinalIgnoreCase))
            return Skip("Source checkout.");
        if (automatic && !File.Exists(stamp)) return Skip("Unmanaged workspace.");
        build += "|" + source + "|" + File.GetLastWriteTimeUtc(Path.Combine(source, "SKILL.md")).Ticks;
#endif
        var path = Path.Combine(Locations.OmlFolder, "refresh", Hash(Edition + root) + ".json");
        Receipt? previous = null;
        var stored = File.Exists(path) ? File.ReadAllBytes(path) : null;
        if (stored != null)
        {
            try { previous = JsonSerializer.Deserialize<Receipt>(stored); }
            catch (JsonException) { /* Treat interrupted or incompatible receipts as an unknown baseline. */ }
        }
        if (automatic && previous?.Build == build) return previous.Status with { Conflicts = [] };
        if (automatic && preview && previous?.Build == "notify:" + build) return previous.Status;
        var previousHashes = previous?.Files ?? new Dictionary<string, string>();
        var files = new Dictionary<string, string>(previousHashes);
        var updates = new List<string>();
        var conflicts = new List<string>();

        void Compare(string name, byte[] desired, bool optional = false)
        {
            name = name.Replace('\\', '/');
            var target = Path.Combine(root, name);
            if (!Safe(root, name)) { conflicts.Add(name); return; }
            var exists = File.Exists(target);
            if (!exists && optional) return;
            var next = Digest(desired);
            var before = exists ? Digest(File.ReadAllBytes(target)) : null;
            files.TryGetValue(name, out var original);
            if (before != next)
            {
                // Only add a missing path when the previous inventory proves it is new.
                var canWrite = before == null
                    ? original == null && previousHashes.Count > 0
                    : before == original || (original == null && Legacy(name, target));
                if (!canWrite)
                {
                    // A locally deleted file stays deleted, even after another upgrade.
                    if (before == null) files[name] = "absent";
                    conflicts.Add(name);
                    return;
                }
                updates.Add(name);
                if (!preview) Replace(target, desired, before);
            }
            files[name] = next;
        }

#if OML_READONLY
        Workspace.Templates("all", "all", (name, contents) =>
            Compare(name, Encoding.UTF8.GetBytes(contents + Environment.NewLine), optional: name is not ("skill/SKILL.md" or "FirstPrompt.md")));
#else
        foreach (var file in Directory.EnumerateFiles(source, "*", new EnumerationOptions
            { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative == CreateCommand.VersionFile) continue;
            var bytes = File.ReadAllBytes(file);
            Compare("skill/" + relative, bytes);
            if (relative == "AGENTS.md") Compare(relative, bytes, optional: true);
        }
        AgentHooks.Templates(root, (name, bytes) =>
        {
            if (files.ContainsKey(name.Replace('\\', '/')) || AgentHooks.HasEntry(root, name))
                Compare(name, bytes, optional: true);
        });
        if (includeAgents)
            AgentFiles.Refresh(root, preview, (file, changed) => (changed ? updates : conflicts).Add(file));
#endif
        var report = new Report(Edition, [.. updates], [.. conflicts]);
        if (!preview)
        {
#if !OML_READONLY
            if (conflicts.Count == 0 && Safe(root, "skill/.oml-version") &&
                (!File.Exists(stamp) || File.ReadAllText(stamp).Trim() != CreateCommand.OmlVersion))
                Replace(stamp, Encoding.UTF8.GetBytes(CreateCommand.OmlVersion + "\n"),
                    File.Exists(stamp) ? Digest(File.ReadAllBytes(stamp)) : null);
#endif
            Save(new Receipt(build, files, report with { Updates = [] }));
        }
        else if (automatic)
        {
            // A notification records no new ownership. Switching to auto must still run the update.
            Save(new Receipt("notify:" + build, previousHashes, report));
        }

        void Save(Receipt receipt)
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(receipt);
            if (stored != null && stored.AsSpan().SequenceEqual(data)) return;
            Replace(path, data, stored == null ? null : Digest(stored));
        }
        return report;
    }

    // Recognize exact pre-receipt templates across LF and CRLF checkouts. Unknown edits stay local.
    static bool Legacy(string name, string path)
    {
        if (new FileInfo(path).Length > 1_000_000) return false;
        var hash = Hash(File.ReadAllText(path).Replace("\r\n", "\n").TrimEnd('\n'));
        return (name, hash) switch
        {
            ("AGENTS.md", "2F2C155355EF62E40CA32B79EE081C6EFB2ABD49163B893B3C376BA5D42A2E18") => true,
            ("AGENTS.md", "40DC06AA0E3006CEEB104CF28D0DEC4E01A52CC4C4C0A6F3ED159E694AB43801") => true,
            ("FirstPrompt.md", "28960A6A8AA312FF5150CB839A1E45774A15BC41360584E38761EF265CA44B42") => true,
            ("skill/AGENTS.md", "2F2C155355EF62E40CA32B79EE081C6EFB2ABD49163B893B3C376BA5D42A2E18") => true,
            ("skill/AGENTS.md", "40DC06AA0E3006CEEB104CF28D0DEC4E01A52CC4C4C0A6F3ED159E694AB43801") => true,
            ("skill/SKILL.md", "53E66051B9DE05B52F6CF3F66BD37A6FE37F64CE0C33F537A9DC58FAEE86BB04") => true,
            ("skill/SKILL.md", "6BD1478BF611595C42A1FA99996F50D2062B76AE0BD071EE9069C71AFCD33E1A") => true,
            ("skill/SKILL.md", "A1D462A72D635F1B33D257AF666ED2C3404819DEDF030650CDCB36A021E5BAD0") => true,
            ("skill/SKILL.md", "BBD91B79AEB42497B7E93C49A602427EAA9AF293DC39347D08CBB5825C45BCD8") => true,
            ("skill/reference/commands.md", "B1342BE172E66C5F9DAD9E222058DFB87BAE39E74CBB830012D4C0BCA085D5E1") => true,
            ("skill/reference/commands.md", "CCF15B3176085A5B33D0ED8C100EA59591BA83205A73B85634F9EF1A912EB3A4") => true,
            ("skill/reference/commands.md", "DD50758AA15EAF9095990AE8DD446459BE4DAD5589D5F02816208A2DEBD4E0A7") => true,
            _ => false
        };
    }
}
