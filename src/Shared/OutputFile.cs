namespace OmlCli.Shared;

// Where a command that makes a file from other files may write it, and writing it without harming the inputs.
internal static class OutputFile
{
    // The output path: the one given, else the input's folder and name with ".optimized.<extension>".
    public static string PathFor(string input, string? output, string extension) => Path.GetFullPath(output ??
        Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(input))!,
            Path.GetFileNameWithoutExtension(input) + ".optimized." + extension));

    public static void Check(string output, IEnumerable<string> inputs, bool force)
    {
        var resolvedOutput = ResolvePath(output);
        if (inputs.Any(p => string.Equals(ResolvePath(p), resolvedOutput, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Never overwrite an input; choose a separate output path.");
        // A hard link or symlink can alias an input even when its path differs. Never truncate existing files.
        if (File.Exists(output) && !force)
            throw new IOException($"Output exists: {output}. Use --force to replace it.");
        if (File.Exists(output) && File.GetAttributes(output).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Output is a link; choose a regular output file.");
    }

    // The path with every link on the way followed, so two names for one file compare equal.
    static string ResolvePath(string path)
    {
        var full = Path.GetFullPath(path); var current = Path.GetPathRoot(full)!;
        foreach (var component in full[current.Length..].Split(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, component);
            FileSystemInfo? info =
                Directory.Exists(current) ? new DirectoryInfo(current) : File.Exists(current) ? new FileInfo(current)
                : null;
            if (info is not null && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                current = info.ResolveLinkTarget(true)?.FullName ?? current;
        }
        return current;
    }

    public static void Write(string output, byte[] data, bool force) => AtomicFile.Write(output, data, force);
}
