namespace OmlCodeMode.Config;

/// <summary>
/// Finds the config file for a relative <c>--config</c> that does not exist in the current folder, so one codemode.json
/// in the main checkout serves every git worktree (the file is untracked, so a worktree never has its own). Candidates,
/// first hit wins: the current folder, the git root above it, and in a git worktree the main checkout. Nothing spawns
/// git: the <c>.git</c> file and the <c>commondir</c> file are read.
/// </summary>
public static class ConfigLocator
{
    /// <summary>
    /// <paramref name="Path"/> is the config to load (null when none was asked for). <paramref name="Discovered"/> is
    /// true when it was found by searching rather than given exactly. <paramref name="RepoRoot"/> is the worktree root
    /// when the config came from the main checkout but the current folder is in a worktree; otherwise null (the
    /// config's folder is the root). </summary>
    public readonly record struct Located(string? Path, bool Discovered, string? RepoRoot);

    public static Located Resolve(string? config, string cwd)
    {
        // Absolute paths, paths that exist, and no path at all behave exactly as before.
        if (string.IsNullOrEmpty(config) || System.IO.Path.IsPathRooted(config)
            || File.Exists(System.IO.Path.GetFullPath(config, cwd)))
            return new Located(config, false, null);

        var root = FindGitRoot(cwd);
        if (root is not null)
        {
            var atRoot = System.IO.Path.GetFullPath(config, root);
            if (File.Exists(atRoot)) return new Located(atRoot, true, null);

            var main = MainCheckoutOf(root);
            if (main is not null)
            {
                var atMain = System.IO.Path.GetFullPath(config, main);
                if (File.Exists(atMain)) return new Located(atMain, true, root);
            }
        }

        return new Located(config, false, null);
    }

    /// <summary>The nearest folder at or above <paramref name="start"/> that has a <c>.git</c> (folder or file), or
    /// null.</summary>
    public static string? FindGitRoot(string start)
    {
        for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
        {
            var git = System.IO.Path.Combine(d.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git)) return d.FullName;
        }

        return null;
    }

    /// <summary>
    /// For a worktree root (its <c>.git</c> is a file "gitdir: &lt;main&gt;/.git/worktrees/&lt;name&gt;") the main
    /// checkout folder; null for a normal checkout, a submodule, a bare repository or anything unreadable.
    /// </summary>
    public static string? MainCheckoutOf(string root)
    {
        try
        {
            var gitFile = System.IO.Path.Combine(root, ".git");
            if (!File.Exists(gitFile)) return null;

            string? gitDir = null;
            foreach (var line in File.ReadLines(gitFile))
            {
                if (line.StartsWith("gitdir:", StringComparison.Ordinal))
                {
                    gitDir = line["gitdir:".Length..].Trim();
                    break;
                }
            }

            if (string.IsNullOrEmpty(gitDir)) return null;
            gitDir = System.IO.Path.GetFullPath(gitDir, root);

            string common;
            var commonFile = System.IO.Path.Combine(gitDir, "commondir");
            if (File.Exists(commonFile))
            {
                common = System.IO.Path.GetFullPath(File.ReadAllText(commonFile).Trim(), gitDir);
            }
            else
            {
                var parent = Directory.GetParent(gitDir);
                if (parent is null || !parent.Name.Equals("worktrees", StringComparison.Ordinal)
                    || parent.Parent is null) return null;
                common = parent.Parent.FullName;
            }

            common = common.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            if (!System.IO.Path.GetFileName(common).Equals(".git", StringComparison.Ordinal)) return null;
            var main = System.IO.Path.GetDirectoryName(common);
            return main is not null && Directory.Exists(main) ? main : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return null;
        }
    }
}
