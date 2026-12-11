namespace OmlCodeMode.Sandbox;

/// <summary>Best-effort cleanup of temp files and folders: a locked or unwritable leftover is harmless.</summary>
internal static class BestEffort
{
    /// <summary>Deletes a leftover temp file; a locked or unwritable one stays.</summary>
    internal static void DeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // a leftover temp file
    }

    /// <summary>Deletes a leftover temp folder tree; a locked or unwritable one stays.</summary>
    internal static void DeleteFolder(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // a leftover temp folder
    }
}
