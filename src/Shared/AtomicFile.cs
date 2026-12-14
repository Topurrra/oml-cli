using System.Text;

namespace OmlCli.Shared;

// Writes a file so a reader never sees half of it: the bytes go to a temp file beside it, which is then moved into place.
internal static class AtomicFile
{
    const int Attempts = 20;

    // Creates the folder when it is missing. overwrite: false refuses (IOException) when the file exists.
    public static void Write(string path, byte[] data, bool overwrite = true)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = $"{full}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, data);
            Move(temp, full, overwrite);
        }
        finally { if (File.Exists(temp)) BestEffort.DeleteFile(temp); }
    }

    public static void WriteText(string path, string text, Encoding? encoding = null) =>
        Write(path, (encoding ?? new UTF8Encoding(false)).GetBytes(text));

    // On Windows a reader or a virus scanner can hold the target for a moment, and the move fails with a sharing
    // violation: it is tried again for about two seconds. A move that refuses to overwrite is not retried (the file is
    // there for good).
    static void Move(string temp, string target, bool overwrite)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { File.Move(temp, target, overwrite); return; }
            catch (Exception e) when (overwrite && e is IOException or UnauthorizedAccessException
                && attempt < Attempts)
            {
                Thread.Sleep(10 * attempt);
            }
        }
    }
}
