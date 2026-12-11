namespace OmlCli.Shared;

/// Cleanup that must not fail the command it belongs to: a file or folder that another process still holds, or one
/// that is already gone, is left for the next run.
internal static class BestEffort
{
    public static void DeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // another process holds it, or already gone
    }

    public static void DeleteFolder(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // another process holds it, or already gone
    }
}
