namespace OmlSearch.Index;

internal static class BestEffortFile
{
    /// <summary>Deletes a leftover temp or superseded file; a locked one stays for the next open.</summary>
    public static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // a leftover file
    }
}
