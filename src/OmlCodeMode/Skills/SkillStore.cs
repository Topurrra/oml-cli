using System.Security.Cryptography;
using System.Text;
using OmlCodeMode.Errors;

namespace OmlCodeMode.Skills;

/// <summary>One saved skill as listed: name and one-line description.</summary>
/// <param name="Shared">true when it comes from the shared skills dir (null otherwise, so the output of home-only
/// setups is unchanged).</param>
public sealed record SkillInfo(string Name, string Description, bool? Shared = null);

/// <summary>A skill loaded for the guest: its source and the SHA-256 (hex) of skill.py.</summary>
public sealed record SkillLoad(string Name, string Description, string Sha256, string Source);

/// <summary>What the execution log records for a skill load: name and source hash, never the source.</summary>
public sealed record SkillRef(string Name, string Sha256);

/// <summary>Everything `skills show --json` prints.</summary>
public sealed record SkillDetail(string Name, string Description, string Sha256, string Notes, string Source);

/// <summary>
/// Saved skills: a folder per skill, `&lt;dir&gt;/&lt;name&gt;/SKILL.md` (front matter name + description, then notes)
/// and `skill.py` (plain functions). Only the host CLI writes here; the guest can only read through the gateway.
/// </summary>
public sealed class SkillStore
{
    public const string SourceFile = "skill.py";
    public const string NotesFile = "SKILL.md";
    private const int MaxSourceBytes = 512 * 1024;
    private const string ListHint = "Run 'omlcodemode skills list' to see the saved skills.";
    private static readonly UTF8Encoding Utf8 = new(false);

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "con", "prn", "aux", "nul",
        "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9",
    };

    public string Dir { get; }

    /// <summary>Optional read-only skills dir searched after <see cref="Dir"/> (config <c>skills.sharedDir</c>). The
    /// home dir wins on a name clash.</summary>
    public string? SharedDir { get; }

    public SkillStore(string skillsDir, string? sharedDir = null)
    {
        Dir = Path.GetFullPath(skillsDir);
        SharedDir = string.IsNullOrWhiteSpace(sharedDir) ? null : Path.GetFullPath(sharedDir);
    }

    public static string DefaultDir(string home) => Path.Combine(Path.GetFullPath(home), "skills");

    public static bool IsValidName(string? name) => CheckName(name) is null;

    public static void ValidateName(string? name)
    {
        var problem = CheckName(name);
        if (problem is not null)
        {
            throw CodemodeException.UsageError(
                $"Bad skill name '{name}': {problem}.",
                "Use 1-64 lowercase letters, digits, '_' or '-', starting with a letter or digit, e.g. 'refund_report'.");
        }
    }

    private static string? CheckName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "it is empty";
        if (name.Length > 64) return "it is longer than 64 characters";
        foreach (var ch in name)
        {
            var ok = (ch is >= 'a' and <= 'z') || (ch is >= '0' and <= '9') || ch is '_' or '-';
            if (!ok) return "it may only contain lowercase letters, digits, '_' and '-'";
        }

        if (name[0] is '_' or '-') return "it must start with a letter or digit";
        if (Reserved.Contains(name)) return "it is a reserved device name on Windows";
        return null;
    }

    private string SkillDir(string name)
    {
        ValidateName(name);
        var path = Path.GetFullPath(Path.Combine(Dir, name));
        if (!path.StartsWith(Dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw CodemodeException.UsageError($"Bad skill name '{name}': it points outside the skills folder.");
        }

        return path;
    }

    public SkillInfo[] List()
    {
        var list = new List<SkillInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (root, shared) in Roots())
        {
            if (!Directory.Exists(root)) continue;
            foreach (var d in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(d);
                if (!IsValidName(name) || !File.Exists(Path.Combine(d, SourceFile)) || !seen.Add(name)) continue;
                list.Add(new SkillInfo(name, ReadDescription(Path.Combine(d, NotesFile)), shared ? true : null));
            }
        }

        list.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return list.ToArray();
    }

    private IEnumerable<(string Root, bool Shared)> Roots()
    {
        yield return (Dir, false);
        if (SharedDir is not null && !string.Equals(SharedDir, Dir, StringComparison.OrdinalIgnoreCase))
            yield return (SharedDir, true);
    }

    /// <summary>The folder a skill is read from: home first, then the shared dir; home when neither has it (for the
    /// error).</summary>
    private string ReadDir(string name)
    {
        var home = SkillDir(name);
        if (File.Exists(Path.Combine(home, SourceFile)) || SharedDir is null) return home;
        var shared = Path.GetFullPath(Path.Combine(SharedDir, name));
        return shared.StartsWith(SharedDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
               && File.Exists(Path.Combine(shared, SourceFile))
            ? shared
            : home;
    }

    /// <summary>True when the skill exists only in the shared dir.</summary>
    public bool IsSharedOnly(string name) =>
        !File.Exists(Path.Combine(SkillDir(name), SourceFile)) && ReadDir(name) != SkillDir(name);

    public SkillLoad Load(string name)
    {
        var dir = ReadDir(name);
        var file = Path.Combine(dir, SourceFile);
        if (!File.Exists(file))
        {
            throw CodemodeException.NotFound($"Skill '{name}' not found.", ListHint);
        }

        var bytes = File.ReadAllBytes(file);
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var source = Utf8.GetString(bytes, start, bytes.Length - start);
        return new SkillLoad(name, ReadDescription(Path.Combine(dir, NotesFile)), sha, source);
    }

    public SkillDetail Show(string name)
    {
        var load = Load(name);
        var notesPath = Path.Combine(ReadDir(name), NotesFile);
        var notes = File.Exists(notesPath) ? File.ReadAllText(notesPath, Utf8) : "";
        return new SkillDetail(load.Name, load.Description, load.Sha256, notes, load.Source);
    }

    public SkillRef Add(string name, string source, string description, string? notes, bool force)
    {
        var dir = SkillDir(name);
        var line = OneLine(description);
        if (line.Length == 0)
        {
            throw CodemodeException.UsageError(
                "A skill needs a description.", "Add --description \"what it does, in one line\".");
        }

        if (string.IsNullOrWhiteSpace(source))
        {
            throw CodemodeException.UsageError(
                "The skill source is empty.", "Give a skill.py that defines at least one function.");
        }

        if (Utf8.GetByteCount(source) > MaxSourceBytes)
        {
            throw CodemodeException.UsageError(
                $"The skill source is larger than {MaxSourceBytes / 1024} KB.", "Split it into smaller skills.");
        }

        if (File.Exists(Path.Combine(dir, SourceFile)) && !force)
        {
            throw CodemodeException.StateError(
                $"Skill '{name}' already exists.",
                $"Add --force to replace it, or run 'omlcodemode skills remove {name}' first.");
        }

        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, SourceFile), source, Utf8);
        var body = string.IsNullOrWhiteSpace(notes)
            ? $"# {name}\n\nUse it in a program: `m = use_skill(\"{name}\")`, then call its functions, e.g. `m.run(...)`.\n"
            : notes.TrimEnd() + "\n";
        File.WriteAllText(Path.Combine(dir, NotesFile), $"---\nname: {name}\ndescription: {line}\n---\n\n{body}", Utf8);
        return new SkillRef(name, Load(name).Sha256);
    }

    public void Remove(string name)
    {
        var dir = SkillDir(name);
        if (!Directory.Exists(dir) && IsSharedOnly(name))
        {
            throw CodemodeException.StateError(
                $"Skill '{name}' is in the shared skills folder, which this command never changes.",
                $"Delete the folder '{Path.Combine(SharedDir!, name)}' yourself if it should go.");
        }

        if (!Directory.Exists(dir))
        {
            throw CodemodeException.NotFound($"Skill '{name}' not found.", ListHint);
        }

        Directory.Delete(dir, recursive: true);
    }

    private static string OneLine(string text) =>
        string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();

    /// <summary>Reads `description:` from the front matter of SKILL.md ("" when missing).</summary>
    private static string ReadDescription(string notesPath)
    {
        if (!File.Exists(notesPath)) return "";
        var inFront = false;
        foreach (var raw in File.ReadLines(notesPath, Utf8))
        {
            var line = raw.TrimEnd();
            if (!inFront)
            {
                if (line.Length == 0) continue;
                if (line == "---") { inFront = true; continue; }
                return "";
            }

            if (line == "---") return "";
            if (line.StartsWith("description:", StringComparison.Ordinal))
            {
                return line["description:".Length..].Trim();
            }
        }

        return "";
    }
}
