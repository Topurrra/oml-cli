using System.Text.Json.Nodes;
using OmlCli.Cli;
using OmlCli.Project;

namespace OmlCli;

// The folder picker of every page: a browser cannot hand a page the real path of a local folder, so the page asks this
// read-only listing instead. GET fs (no path): the places to start from (the project, the start folder, Desktop,
// Documents, the home folder, the drives). GET fs?path=<folder>: its subfolders and, when asked, its files of the given
// kinds. Nothing is ever written, opened or run here.
// Safety: the path is made absolute and normalized first (".." cannot climb out of what it names: the answer always
// gives the normalized path), network shares (\\server\share), device paths (\\?\, \\.\), alternate data streams,
// wildcards and control characters are refused. Hidden and system entries are left out unless hidden=1, and links
// (junctions, symbolic links) are listed as folders but never followed while listing.
static partial class Dashboard
{
    // The file kinds a page may ask to see next to the folders (?types=oml,oap); anything else is refused.
    static readonly string[] PickerTypes = ["oml", "oap", "osp", "md", "json", "txt", "xif"];

    static Reply FolderList(string? typed, string? types, bool hidden)
    {
        if (string.IsNullOrWhiteSpace(typed)) return Places();
        var folder = PickerPath(typed);
        if (!Directory.Exists(folder))
            throw new BadInput($"Folder not found: {folder}. Pick another place on the left.");
        var kinds = new List<string>();
        foreach (var t in (types ?? "").Split(
            ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kind = t.TrimStart('.').ToLowerInvariant();
            if (!PickerTypes.Contains(kind))
                throw new BadInput(
                    $"The picker lists only these file kinds: {string.Join(", ", PickerTypes)}. '{t}' is not one of them.");
            kinds.Add("." + kind);
        }
        var skip = hidden ? (FileAttributes)0 : FileAttributes.Hidden | FileAttributes.System;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = skip,
            ReturnSpecialDirectories = false
        };
        var folders = new JsonArray();
        var files = new JsonArray();
        try
        {
            foreach (var dir in new DirectoryInfo(folder).EnumerateDirectories("*", options)
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                folders.Add(
                    new JsonObject
                    {
                        ["name"] = dir.Name,
                        ["path"] = dir.FullName,
                        ["link"] = dir.LinkTarget is not null ? true : null
                    });
            if (kinds.Count > 0)
                foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options)
                    .Where(f => kinds.Contains(f.Extension.ToLowerInvariant()))
                    .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                    files.Add(
                        new JsonObject
                        {
                            ["name"] = file.Name,
                            ["path"] = file.FullName,
                            ["bytes"] = file.Length,
                            ["modified"] =
                                file.LastWriteTimeUtc.ToString("o", System.Globalization.CultureInfo.InvariantCulture)
                        });
        }
        catch (UnauthorizedAccessException)
        {
            throw new BadInput($"Windows does not let oml read {folder}. Pick another folder.");
        }
        catch (IOException e) { throw new BadInput($"{folder} cannot be read: {e.Message}"); }
        var parent = Directory.GetParent(folder)?.FullName;
        return new Reply(200, new JsonObject
        {
            ["path"] = folder,
            ["name"] = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } n ? n : folder,
            ["parent"] = parent,
            ["folders"] = folders,
            ["files"] = files,
            ["hidden"] = hidden,
            ["project"] =
                ProjectConfig.RootOf(folder) is { } root && root.Equals(folder, StringComparison.OrdinalIgnoreCase),
        });
    }

    // A folder or file path from the picker: absolute, local, normalized. Every refusal says what to do instead.
    static string PickerPath(string text)
    {
        text = text.Trim().Trim('"');
        if (text.Length > 1000 || text.Any(char.IsControl))
            throw new BadInput("That is not a folder path. Pick a folder on the left.");
        if (text.StartsWith(@"\\", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal))
            throw new BadInput(
                "Network and device paths are not listed here. Copy the files to a local folder, then pick that folder.");
        if (text.IndexOfAny(['*', '?', '<', '>', '|']) >= 0)
            throw new BadInput("A folder path has no * ? < > or |. Pick a folder on the left.");
        if (!Path.IsPathFullyQualified(text)) throw new BadInput($"Give a full path, such as C:\\Work: {text}");
        // A colon only after the drive letter: C:\a:b names an alternate data stream.
        if (text.IndexOf(':', 2) >= 0) throw new BadInput($"That is not a folder path: {text}");
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(text)); } // a drive root keeps its separator (C:\)
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new BadInput($"That is not a folder path: {text}");
        }
    }

    // Where a person usually starts: the project, the folder the dashboard started in, the usual folders, every ready
    // drive.
    static Reply Places()
    {
        var places = new JsonArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string kind, string label, string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path) || !seen.Add(path)) return;
            places.Add(new JsonObject { ["kind"] = kind, ["label"] = label, ["path"] = path });
        }
        var project = CodeMode.ProjectRoot(Environment.CurrentDirectory);
        Add("project", "This project", project);
        Add("start", "Where the dashboard started", Environment.CurrentDirectory);
        foreach (var root in RecentProjects.List().Take(5))
            Add("recent", Path.GetFileName(root) is { Length: > 0 } n ? n : root, root);
        Add("desktop", "Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Add("documents", "Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Add("home", "Home", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is DriveType.Network or DriveType.NoRootDirectory || !drive.IsReady) continue;
                Add(
                    "drive",
                    string.IsNullOrWhiteSpace(drive.VolumeLabel) ? drive.Name.TrimEnd('\\')
                        : $"{drive.Name.TrimEnd('\\')} {drive.VolumeLabel}",
                    drive.RootDirectory.FullName);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // a drive that is not ready is left out
        }
        return new Reply(200, new JsonObject { ["places"] = places, ["project"] = project });
    }
}
