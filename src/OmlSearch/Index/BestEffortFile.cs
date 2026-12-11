namespace OmlSearch.Index;

internal static class BestEffortFile
{
    /// <summary>Deletes a temp or superseded file; a locked or protected one stays for the next open to clean.</summary>
    public static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // a leftover file
    }
}
