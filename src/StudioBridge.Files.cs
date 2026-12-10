using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli;

static partial class StudioBridge
{
    // A name as a folder or file name, the same every run: characters Windows refuses become _, a trailing dot or space
    // becomes _, a reserved device name (CON, NUL, COM1, ...) gets a _ after it, and an empty name is _.
    internal static string Safe(string name)
    {
        var bad = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        var s = new StringBuilder(name.Length);
        foreach (var c in name) s.Append(bad.Contains(c) || char.IsControl(c) ? '_' : c);
        var text = s.ToString();
        var end = text.Length;
        while (end > 0 && text[end - 1] is '.' or ' ') end--;
        text = text[..end] + new string('_', text.Length - end);
        if (text.Length == 0) return "_";
        var stem = text.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '0' and <= '9')
            text = text.Insert(text.Split('.')[0].Length, "_");
        return text;
    }

    // The manifest (oml-studio.json): environment, the folder of each application, and per module key its file,
    // version, the latest upload seen, size and hash.

    sealed class Manifest
    {
        public string? Host;
        public readonly Dictionary<string, JsonObject?> Modules = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Folders = new(StringComparer.OrdinalIgnoreCase);

        public static Manifest Read(string folder)
        {
            var m = new Manifest();
            try
            {
                var path = Path.Combine(folder, ManifestName);
                if (!File.Exists(path) || JsonNode.Parse(ReadShared(path)) is not JsonObject o) return m;
                m.Host = o["environment"]?.GetValue<string>();
                if (o["applications"] is JsonObject apps)
                    foreach (var (app, dir) in apps) if (dir?.GetValue<string>() is { Length: > 0 } d) m.Folders[app] = d;
                if (o["modules"] is JsonObject modules)
                    foreach (var (key, entry) in modules) if (entry is JsonObject e) m.Modules[key] = (JsonObject)e.DeepClone();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }   // an unreadable manifest counts as none: the folder is pulled whole
            return m;
        }

        // The application's folder: the one the manifest has for it, else its safe name; when another application has that
        // folder already, the safe name and a short hash of the real name, so two names never share a folder.
        public string FolderOf(string app)
        {
            if (Folders.TryGetValue(app, out var known)) return known;
            var safe = Safe(app);
            if (Folders.Values.Contains(safe, StringComparer.OrdinalIgnoreCase))
                safe += "~" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(app))).ToLowerInvariant()[..8];
            Folders[app] = safe;
            return safe;
        }

        public void Write(string folder)
        {
            var apps = new JsonObject();
            foreach (var (app, dir) in Folders.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)) apps[app] = dir;
            var modules = new JsonObject();
            foreach (var (key, entry) in Modules.OrderBy(p => p.Value?["file"]?.GetValue<string>() ?? p.Key, StringComparer.OrdinalIgnoreCase)) modules[key] = entry?.DeepClone();
            var doc = new JsonObject { ["schema"] = 1, ["environment"] = Host, ["applications"] = apps, ["modules"] = modules };
            WriteAtomic(Path.Combine(folder, ManifestName), doc.ToJsonString(JsonOutput.EscapedIndented));
        }
    }

    // Reads a file the way a reader that must never block a writer does: FileShare.Delete lets the writer's replace (File.Move
    // over the file) go through while this handle is open. File.ReadAllText opens with FileShare.Read only.
    internal static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        return reader.ReadToEnd();
    }

    // Writes the file whole or not at all: a unique temp file in the same folder, then a replace. On Windows the replace fails
    // (UnauthorizedAccessException or IOException) while another handle holds the destination without FILE_SHARE_DELETE (an
    // antivirus or indexer scan, an editor's file watcher, another oml reading it), so it is retried with a short backoff:
    // 50+100+200+400+800+1000 ms, about 2.5 s, longer than any scan of a small file and short enough that a handle that is
    // held for good fails the command in a few seconds instead of hanging.
    static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            try { File.WriteAllText(tmp, text); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { throw new BridgeError($"Could not write {path}: {e.Message} Check that the folder is writable."); }
            int[] waits = [50, 100, 200, 400, 800, 1000];
            for (var attempt = 0; ; attempt++)
            {
                try { File.Move(tmp, path, overwrite: true); return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (attempt < waits.Length) { Thread.Sleep(waits[attempt]); continue; }
                    throw new BridgeError($"Could not write {path}: {e.Message} Close the program that holds {Path.GetFileName(path)} open (an editor, a file watcher or antivirus), then run the same command again.");
                }
            }
        }
        finally { try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }   // best-effort cleanup of the temp file
    }

    static void CreateFolder(string folder)
    {
        try { Directory.CreateDirectory(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { throw new BridgeError($"Could not create the folder {folder}. Check the path."); }
    }

    static void TryDeleteFolder(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // best-effort cleanup of the staging folder
    }

    static string Sha256(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
