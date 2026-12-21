using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace OmlCli.Shared.Studio;

// A successful file publish may be reserialized by Studio. Keep the exact local input (or
// write-back) digest outside the checkout. A name-only publish cannot vouch for any file.
internal static class PublishedFile
{
    internal static string Receipt(string path, string module)
    {
        var full = Path.GetFullPath(path);
        var id = (OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full) + "\n" + module;
        return Path.Combine(Locations.StudioHome, "published-files",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))) + ".sha256");
    }

    internal static string? Digest(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static void Note(string path, string module, string? digest)
    {
        if (digest is null || Digest(path) != digest) return;
        try
        {
            var receipt = Receipt(path, module);
            Directory.CreateDirectory(Path.GetDirectoryName(receipt)!);
            File.WriteAllText(receipt, digest);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static bool CanRefresh(string path, string module, string? pulledAt, int? previous,
        int? version, bool? published, string mode)
    {
        if (mode != "published" || published != true || previous is null || version is null || version <= previous
            || !DateTimeOffset.TryParseExact(pulledAt, "o", CultureInfo.InvariantCulture, DateTimeStyles.None, out var pulled))
            return false;
        try
        {
            var receipt = Receipt(path, module);
            var time = File.GetLastWriteTimeUtc(receipt);
            return time > pulled.UtcDateTime && time <= DateTime.UtcNow && File.GetLastWriteTimeUtc(path) <= time
                && File.ReadAllText(receipt) == Digest(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
