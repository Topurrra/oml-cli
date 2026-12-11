using System.Security.Cryptography;
using System.Text.Json;
using OmlCli.Shared;

namespace OmlCli.Core.Models;

// What oml wrote as a staged output: output path, SHA-256 of its bytes, source module. Kept in oml's own folder, never
// beside the module. apply replaces an existing output only when oml wrote it from the same source, nobody changed it
// since, and no other staged output was made from it; otherwise it refuses as before and names a free path.
static class StagedRecords
{
    const int Keep = 1000;   // the newest records stay; older ones go (oldest first), as other caches of oml do

    static string Dir => Locations.Staged;

    sealed record Rec(string Output, string Sha256, string Source, DateTime Written);

    static string Key(string path) =>
        Convert.ToHexString(
            SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToLowerInvariant())))[..16];
    static string Sha(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
    static bool Same(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    static Rec? Read(string file)
    {
        try { return JsonSerializer.Deserialize<Rec>(File.ReadAllText(file)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }   // an unreadable record counts as none
    }

    public static void Record(string output, string source)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(
                Path.Combine(Dir, Key(output) + ".json"),
                JsonSerializer.Serialize(
                    new Rec(Path.GetFullPath(output), Sha(output), Path.GetFullPath(source), DateTime.UtcNow)));
            var all = new DirectoryInfo(Dir).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            foreach (var old in all.Skip(Keep)) BestEffort.DeleteFile(old.FullName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // staging record is best-effort metadata
    }

    // Null when the existing output may be replaced; else why not.
    public static string? WhyNotReplace(string output, string source)
    {
        var rec =
            File.Exists(Path.Combine(Dir, Key(output) + ".json")) ? Read(Path.Combine(Dir, Key(output) + ".json"))
            : null;
        if (rec is null || !Same(rec.Output, output)) return "oml did not write it as a staged output";
        if (!Same(rec.Source, source))
            return $"it is a staged output of another module ({Path.GetFileName(rec.Source)})";
        if (!string.Equals(Sha(output), rec.Sha256, StringComparison.OrdinalIgnoreCase))
            return "it changed since oml wrote it";
        try
        {
            foreach (var f in new DirectoryInfo(Dir).GetFiles("*.json"))
                if (Read(f.FullName) is { } child && Same(child.Source, output) && File.Exists(child.Output))
                    return $"another staged output was made from it ({Path.GetFileName(child.Output)})";
        }
        catch (IOException) { } // unreadable staging folder: do not block overwriting
        return null;
    }

    // A path beside the output that does not exist yet: name-2.oml, name-3.oml, ...
    public static string FreeName(string output)
    {
        var dir = Path.GetDirectoryName(output) ?? ".";
        var name = Path.GetFileNameWithoutExtension(output);
        var ext = Path.GetExtension(output);
        for (var i = 2; ; i++)
            if (!File.Exists(Path.Combine(dir, $"{name}-{i}{ext}"))) return Path.Combine(dir, $"{name}-{i}{ext}");
    }
}
