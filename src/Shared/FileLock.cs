namespace OmlCli.Shared;

// An exclusive lock on a file: the operating system holds it for the stream's life and drops it when the process ends,
// so a lock file a crashed process left behind blocks nobody (there is no stale rule to apply).
internal static class FileLock
{
    // Waits up to `wait` (none: one try) for the lock, then throws what `fail` makes of the last error. `fail` is also
    // called, at once, for an error that waiting cannot cure (a missing folder, a path too long, a disk error); use
    // IsContention to tell the two apart. deleteOnClose: the file goes when the lock is released.
    public static FileStream Acquire(
        string path, TimeSpan wait, Func<Exception, Exception> fail, bool deleteOnClose = false, int pollMs = 20)
    {
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                return new FileStream(
                    path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
                    deleteOnClose ? FileOptions.DeleteOnClose : FileOptions.None);
            }
            catch (Exception e) when (IsContention(e) && DateTime.UtcNow < until) { Thread.Sleep(pollMs); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw fail(e); }
        }
    }

    // Another process holds the file (a sharing or lock violation), or Windows is still closing it (access denied for a
    // moment): trying again can succeed.
    public static bool IsContention(Exception e) => e switch
    {
        UnauthorizedAccessException => true,
        DirectoryNotFoundException or PathTooLongException => false,
        IOException io when OperatingSystem.IsWindows() => (io.HResult & 0xFFFF) is 32 or 33,
        IOException => true,
        _ => false,
    };
}
