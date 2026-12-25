using System.Globalization;
using System.Text;
using OmlCli.Project;

namespace OmlCli.ShellFilter;

internal static class ShellTee
{
    internal const int LargeTruncatedThreshold = 4096;

    public static string? SaveRaw(string toolName, string rawOutput, int exitCode, bool truncated)
    {
        if (string.IsNullOrEmpty(rawOutput)) return null;
        if (exitCode == 0 && !(truncated && rawOutput.Length > LargeTruncatedThreshold))
            return null;

        try
        {
            var root = ProjectConfig.RootOf(Environment.CurrentDirectory);
            var folder = root is not null
                ? Path.Combine(root, ".oml", "out")
                : Path.Combine(Path.GetTempPath(), "oml-shell-out");
            Directory.CreateDirectory(folder);

            var slugChars = toolName.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').Take(24).ToArray();
            var slug = slugChars.Length > 0 ? new string(slugChars) : "cmd";
            var name = $"shell-{slug}-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..6]}.log";
            var path = Path.Combine(folder, name);
            File.WriteAllText(path, rawOutput, new UTF8Encoding(false));
            CleanupOld(folder, path);
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public static string FormatHint(string path) => $"\n[full output saved: {path}]";

    static void CleanupOld(string folder, string keep)
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-7);
            foreach (var file in Directory.EnumerateFiles(folder, "shell-*.log"))
            {
                if (!string.Equals(file, keep, StringComparison.OrdinalIgnoreCase)
                    && File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
