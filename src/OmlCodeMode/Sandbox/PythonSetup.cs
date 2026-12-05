using System.IO.Compression;
using System.Security.Cryptography;
using OmlCodeMode.Errors;

namespace OmlCodeMode.Sandbox;

/// <summary>Where a Python embeddable package comes from and how to check it.</summary>
/// <param name="Url">http(s) URL, file:// URL or a local file path (the last two are for tests).</param>
/// <param name="Sha256">Expected SHA-256, hex, case-insensitive.</param>
/// <param name="SizeBytes">Expected size in bytes (0 = do not check).</param>
public sealed record PythonPackageSource(string Version, string Url, string Sha256, long SizeBytes);

/// <summary>What <c>setup-python</c> did.</summary>
public sealed record PythonSetupResult(string Dir, string Version, bool Installed, long DownloadedBytes);

/// <summary>
/// Full guest isolation with nothing to configure (phase C4b): finds a Python home we own and, on request, installs the pinned
/// python.org embeddable package (PSF licence) into <c>%LOCALAPPDATA%\OmlCodeMode\python\&lt;version&gt;</c>.
/// </summary>
public static class PythonSetup
{
    public const string PinnedVersion = "3.13.17";

    /// <summary>The pinned package: https://www.python.org/ftp/python/3.13.17/python-3.13.17-embed-amd64.zip (PSF licence).</summary>
    public static readonly PythonPackageSource Pinned = new(
        PinnedVersion,
        "https://www.python.org/ftp/python/3.13.17/python-3.13.17-embed-amd64.zip",
        "9e35319bffedab8b36ad44d8f377cb4f1733bcec257a0b6d04d94f01486ddb38",
        11_441_267);

    /// <summary>For tests: replaces <see cref="DefaultDir"/> (null = the real per-user folder).</summary>
    public static string? DefaultDirOverride { get; set; }

    /// <summary>The folder <c>setup-python</c> installs into when no <c>--dir</c> is given.</summary>
    public static string DefaultDir()
    {
        if (!string.IsNullOrWhiteSpace(DefaultDirOverride)) return DefaultDirOverride;
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) root = Path.Combine(Path.GetTempPath(), "OmlCodeMode-local");
        return Path.Combine(root, "OmlCodeMode", "python", PinnedVersion);
    }

    public static bool IsValidHome(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "python.exe"));

    /// <summary>First valid home in this order: config pythonHome, &lt;exe dir&gt;\python, the setup-python default folder.</summary>
    public static string? FindHome(string? configuredHome, string? exeDir = null, string? defaultDir = null)
    {
        if (IsValidHome(configuredHome)) return Path.GetFullPath(configuredHome!);

        exeDir ??= AppContext.BaseDirectory;
        if (!string.IsNullOrEmpty(exeDir))
        {
            var beside = Path.Combine(exeDir, "python");
            if (IsValidHome(beside)) return Path.GetFullPath(beside);
        }

        defaultDir ??= DefaultDir();
        return IsValidHome(defaultDir) ? Path.GetFullPath(defaultDir) : null;
    }

    public static async Task<PythonSetupResult> InstallAsync(
        string? dir = null,
        PythonPackageSource? source = null,
        Action<string>? progress = null,
        CancellationToken ct = default)
    {
        source ??= Pinned;
        var target = Path.GetFullPath(string.IsNullOrWhiteSpace(dir) ? DefaultDir() : dir);

        if (IsValidHome(target))
        {
            progress?.Invoke($"Python {source.Version} is already set up at {target}.");
            return new PythonSetupResult(target, source.Version, false, 0);
        }

        if (Directory.Exists(target))
        {
            if (Directory.EnumerateFileSystemEntries(target).Any())
            {
                throw new CodemodeException(
                    "SetupError",
                    $"'{target}' exists but has no python.exe.",
                    ExitCodes.Failed,
                    $"Delete that folder or pick another one with: omlcodemode setup-python --dir <new folder>");
            }

            Directory.Delete(target);
        }

        var parent = Path.GetDirectoryName(target) ?? throw CodemodeException.UsageError($"Not a usable folder: '{target}'.");
        Directory.CreateDirectory(parent);

        var token = Guid.NewGuid().ToString("N")[..8];
        var tmpZip = Path.Combine(parent, $".omlcm-python-{token}.zip");
        var tmpDir = Path.Combine(parent, $".omlcm-python-{token}.tmp");
        try
        {
            progress?.Invoke($"Downloading Python {source.Version} embeddable package (PSF licence) from {source.Url}");
            var bytes = await DownloadAsync(source, tmpZip, progress, ct);

            progress?.Invoke("Verifying SHA-256 ...");
            if (source.SizeBytes > 0 && bytes != source.SizeBytes)
            {
                throw new CodemodeException(
                    "SetupError",
                    $"The download is {bytes} bytes but {source.SizeBytes} were expected. Nothing was installed.",
                    ExitCodes.Failed,
                    "Check the network or proxy, then run 'omlcodemode setup-python' again.");
            }

            string actual;
            await using (var fs = File.OpenRead(tmpZip))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
            if (!actual.Equals(source.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new CodemodeException(
                    "SetupError",
                    $"SHA-256 mismatch: got {actual}, expected {source.Sha256.ToLowerInvariant()}. Nothing was installed.",
                    ExitCodes.Failed,
                    "The file was changed or corrupted in transit. Check the network or proxy, then run 'omlcodemode setup-python' again.");
            }

            progress?.Invoke("Unpacking ...");
            ZipFile.ExtractToDirectory(tmpZip, tmpDir);
            if (!IsValidHome(tmpDir))
            {
                throw new CodemodeException(
                    "SetupError",
                    "The package has no python.exe. Nothing was installed.",
                    ExitCodes.Failed,
                    "Run 'omlcodemode setup-python' again; if it keeps failing the pinned package is wrong, report it.");
            }

            try
            {
                Directory.Move(tmpDir, target);
            }
            catch (IOException) when (IsValidHome(target))
            {
                // Another setup-python finished first: that is fine.
            }

            progress?.Invoke($"Python {source.Version} is ready at {target}.");
            return new PythonSetupResult(target, source.Version, true, bytes);
        }
        finally
        {
            TryDelete(tmpZip);
            TryDeleteDir(tmpDir);
        }
    }

    private static async Task<long> DownloadAsync(PythonPackageSource source, string path, Action<string>? progress, CancellationToken ct)
    {
        var url = source.Url;
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
                using var resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? source.SizeBytes;
                await using var input = await resp.Content.ReadAsStreamAsync(ct);
                return await CopyWithProgressAsync(input, path, total, progress, ct);
            }

            var local = Uri.TryCreate(url, UriKind.Absolute, out var fu) && fu.IsFile ? fu.LocalPath : url;
            await using var file = File.OpenRead(local);
            return await CopyWithProgressAsync(file, path, file.Length, progress, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new CodemodeException(
                "SetupError",
                $"Could not download '{url}': {ex.Message}",
                ExitCodes.Failed,
                "Check the network or proxy, then run 'omlcodemode setup-python' again.");
        }
    }

    private static async Task<long> CopyWithProgressAsync(Stream input, string path, long total, Action<string>? progress, CancellationToken ct)
    {
        var buf = new byte[81920];
        long done = 0;
        var lastPct = -1;
        await using var output = File.Create(path);
        int n;
        while ((n = await input.ReadAsync(buf, ct)) > 0)
        {
            await output.WriteAsync(buf.AsMemory(0, n), ct);
            done += n;
            if (total > 0 && progress is not null)
            {
                var pct = (int)(done * 100 / total) / 10 * 10;
                if (pct != lastPct)
                {
                    lastPct = pct;
                    progress($"  {pct}% ({done / 1024 / 1024} of {total / 1024 / 1024} MB)");
                }
            }
        }

        return done;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { /* best effort */ }
    }
}
