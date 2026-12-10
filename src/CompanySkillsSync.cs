using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli;

// `oml team-rules sync [<git-url|folder>]`: a team keeps its company skills in one shared repository or folder and every
// developer pulls them with one command. The source's Markdown files (any depth, not in dot folders) go through the same
// checks as `add` and are installed under their skill name. What came from a source is recorded in sync.json next to the
// skills; a local skill that did not come from it is never replaced (without --force) and never deleted, and a skill that
// left the source is reported as stale and stays. The source is remembered in the config (teamRules.source), so a sync with
// no argument repeats it. A git URL is cloned shallowly with the git on this machine into oml's cache.
static partial class CompanySkills
{
    const string SyncFile = "sync.json";
    const int GitSeconds = 120;

    static string CacheRoot => Environment.GetEnvironmentVariable("OML_TEAM_RULES_CACHE") is { Length: > 0 } c
        ? Path.GetFullPath(c)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "oml-cli", "team-rules-cache");

    static int Sync(string[] args)
    {
        var force = args.Contains("--force");
        var dryRun = args.Contains("--dry-run");
        var positional = args.Where(a => a is not ("--force" or "--dry-run")).ToList();
        if (positional.Any(a => a.StartsWith("--"))) return Fail($"Unknown option {positional.First(a => a.StartsWith("--"))}.\n{Usage}");
        if (positional.Count > 1) return Fail(Usage);
        var setting = ProjectConfig.Find("teamRules.source")!;
        var given = positional.Count == 1;
        var source = given ? positional[0] : ProjectConfig.Load(null).Get("teamRules.source");
        if (source.Length == 0) return Fail("No source yet. Give one once: oml team-rules sync <git-url|folder>   (it is remembered, so later: oml team-rules sync)");

        var isGit = IsGit(source, out var kindProblem);
        if (kindProblem is not null) return Fail(kindProblem, 1);
        if (Regex.IsMatch(source, @"://[^/@\s]+:[^/@\s]*@"))
            return Fail("The source holds a password or token. Use a URL without credentials (git uses your own credential manager).");
        if (!isGit) source = Path.GetFullPath(source);

        string folder;
        if (isGit)
        {
            var (cloned, problem) = Fetch(source);
            if (problem is not null) return Fail(problem);
            folder = cloned!;
        }
        else folder = source;

        var root = Root;
        var manifest = ReadManifest();
        var installed = Installed();
        var added = new List<string>(); var updated = new List<string>(); var unchanged = new List<string>();
        var conflicts = new List<JsonNode>(); var refused = new List<JsonNode>(); var skipped = new List<string>();
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // name -> hash, the new manifest entries
        foreach (var (name, hash) in manifest) files[name] = hash;

        foreach (var file in SourceFiles(folder))
        {
            var rel = Path.GetRelativePath(folder, file).Replace('\\', '/');
            var text = File.ReadAllText(file);
            if (Header(text) is null) { skipped.Add(rel); continue; }
            var (header, _, problem) = Check(text);
            if (problem is null && seen.TryGetValue(header.Name, out var first)) problem = $"The name '{header.Name}' is also used by {first}.";
            if (problem is not null) { refused.Add(new JsonObject { ["file"] = rel, ["reason"] = problem }); continue; }
            seen[header.Name] = rel;
            var hash = Hash(text);
            if (!installed.TryGetValue(header.Name, out var local))
            {
                added.Add(header.Name);
                if (!dryRun) Write(root, header.Name, text);
                files[header.Name] = hash;
                continue;
            }
            var same = Hash(File.ReadAllText(local)) == hash;
            var fromSource = manifest.ContainsKey(header.Name);
            if (same) { unchanged.Add(header.Name); files[header.Name] = hash; continue; }
            if (!fromSource && !force)
            {
                conflicts.Add(new JsonObject { ["name"] = header.Name, ["file"] = rel, ["reason"] = $"a local skill with this name did not come from the source. Add --force to replace it with the source's copy: oml team-rules sync --force" });
                continue;
            }
            updated.Add(header.Name);
            if (!dryRun) Write(root, header.Name, text);
            files[header.Name] = hash;
        }

        // Came from a source, no longer in it: report, keep. A name whose file the user removed leaves the record.
        var stale = manifest.Keys.Where(n => !seen.ContainsKey(n)).Order(StringComparer.Ordinal).ToList();
        foreach (var name in stale.ToList()) if (!installed.ContainsKey(name)) { files.Remove(name); stale.Remove(name); }

        var output = new JsonObject
        {
            ["source"] = source, ["kind"] = isGit ? "git" : "folder", ["folder"] = root, ["dryRun"] = dryRun,
            ["added"] = Strings(added), ["updated"] = Strings(updated), ["unchanged"] = unchanged.Count,
            ["stale"] = Strings(stale), ["conflicts"] = new JsonArray(conflicts.ToArray()), ["refused"] = new JsonArray(refused.ToArray()),
            ["skipped"] = Strings(skipped),
        };
        if (stale.Count > 0) output["staleNote"] = "These came from the source earlier and are not in it now. They stay installed; remove one with: oml team-rules remove <name>";
        if (!dryRun)
        {
            if (added.Count + updated.Count + unchanged.Count > 0 || manifest.Count > 0) WriteManifest(root, source, files);
            output["remembered"] = Remember(setting, source, given, output);
        }
        TerminalOutput.PrintNode(output);
        return conflicts.Count + refused.Count > 0 ? 1 : 0;
    }

    static JsonArray Strings(IEnumerable<string> items) => new(items.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());

    static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"))));

    static void Write(string root, string name, string text)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, name + ".md"), text);
    }

    // Markdown files at any depth, in a stable order, without dot folders (.git, .github) and node_modules.
    static IEnumerable<string> SourceFiles(string folder)
    {
        var found = new List<string>();
        void Walk(string dir)
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*.md")) found.Add(f);
            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                var n = Path.GetFileName(d);
                if (!n.StartsWith('.') && n != "node_modules") Walk(d);
            }
        }
        Walk(folder);
        return found.Order(StringComparer.Ordinal);
    }

    static Dictionary<string, string> ReadManifest()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var file = Path.Combine(Root, SyncFile);
            if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file))?["files"] is JsonObject files)
                foreach (var (name, hash) in files) map[name] = hash?.GetValue<string>() ?? "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { }
        return map;
    }

    static void WriteManifest(string root, string source, Dictionary<string, string> files)
    {
        Directory.CreateDirectory(root);
        var list = new JsonObject();
        foreach (var (name, hash) in files.OrderBy(f => f.Key, StringComparer.Ordinal)) list[name] = hash;
        File.WriteAllText(Path.Combine(root, SyncFile), new JsonObject { ["source"] = source, ["files"] = list }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    // Saves the source in the project's config (teamRules.source) when it is new. Outside a project nothing is saved: it only warns.
    static JsonNode Remember(ProjectConfig.Setting setting, string source, bool given, JsonObject output)
    {
        var root = ProjectConfig.RootOf(null);
        var current = ProjectConfig.Load(null);
        if (current.Get(setting.Key) == source) return new JsonObject { ["saved"] = false, ["file"] = current.FileOf(setting.Key) };
        if (!given) return new JsonObject { ["saved"] = false };
        if (root is null)
        {
            output["warning"] = "The source was not remembered: this folder is not an oml project (no .oml/oml-config.json here or above). Run oml create or oml config init first, then oml team-rules <source> again.";
            return new JsonObject { ["saved"] = false };
        }
        var (problem, hint, _, _) = ProjectConfig.Change(root, setting, source);
        if (problem is not null)
        {
            output["warning"] = $"The source was not remembered: {problem}" + (hint is null ? "" : " " + hint);
            return new JsonObject { ["saved"] = false };
        }
        return new JsonObject { ["saved"] = true, ["file"] = ProjectConfig.PathIn(root) };
    }

    // A git source: a URL (scheme://, git@host:path, ending .git) or a folder that is a bare repository. A folder is a folder.
    static bool IsGit(string source, out string? problem)
    {
        problem = null;
        if (Directory.Exists(source))
            return File.Exists(Path.Combine(source, "HEAD")) && Directory.Exists(Path.Combine(source, "objects")) && Directory.Exists(Path.Combine(source, "refs"));
        if (source.Contains("://") || Regex.IsMatch(source, @"^[\w.-]+@[\w.-]+:") || source.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) return true;
        problem = $"'{source}' is not a folder or a git URL. Give a folder that exists or a URL such as https://git.example.com/team/rules.git";
        return false;
    }

    // Clones (first time) or fetches (later) the source into the cache, one folder per source. Shallow: one commit.
    static (string? Folder, string? Problem) Fetch(string url)
    {
        var dir = Path.Combine(CacheRoot, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..12].ToLowerInvariant());
        try
        {
            if (Directory.Exists(Path.Combine(dir, ".git")))
            {
                if (Git(["-C", dir, "fetch", "--depth", "1", "-q", "origin", "HEAD"], out var err1) is { } p1) return (null, GitProblem(p1, err1, url));
                if (Git(["-C", dir, "reset", "--hard", "-q", "FETCH_HEAD"], out var err2) is { } p2) return (null, GitProblem(p2, err2, url));
                return (dir, null);
            }
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            Directory.CreateDirectory(CacheRoot);
            return Git(["clone", "--depth", "1", "-q", url, dir], out var err) is { } p ? (null, GitProblem(p, err, url)) : (dir, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, $"The cache folder {dir} cannot be written: {e.Message}"); }
    }

    static string GitProblem(string kind, string error, string url) => kind == "missing"
        ? "git is not installed or not on PATH. Install Git for Windows (https://git-scm.com/download/win), or give a folder instead: oml team-rules sync <folder>"
        : kind == "timeout" ? $"git took over {GitSeconds} seconds on {url}. Check the address and your network, then run the command again."
        : $"git could not fetch {url}: {error.Trim()}\nCheck the address and that you have access (sign in with your git credential manager), then run the command again.";

    // Runs git without prompts and with a time limit. Null when it succeeded, else "missing", "timeout" or "failed".
    static string? Git(string[] args, out string error)
    {
        error = "";
        var info = new ProcessStartInfo("git") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in new[] { "-c", "protocol.ext.allow=never" }.Concat(args)) info.ArgumentList.Add(a);
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        try
        {
            using var process = Process.Start(info)!;
            var stderr = process.StandardError.ReadToEndAsync();
            process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(GitSeconds * 1000)) { try { process.Kill(true); } catch (InvalidOperationException) { } return "timeout"; }
            process.WaitForExit();
            error = stderr.GetAwaiter().GetResult();
            return process.ExitCode == 0 ? null : "failed";
        }
        catch (System.ComponentModel.Win32Exception) { return "missing"; }
    }
}
