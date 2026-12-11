namespace OmlMemory.Storage;

internal static class BestEffort
{
    /// <summary>
    /// Deletes a temp or cache file whose leftover is harmless; a locked or unwritable file is left as it is.
    /// </summary>
    internal static void DeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }
    }
}
