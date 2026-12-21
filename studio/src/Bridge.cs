using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace ServiceStudioBridge;

internal static class Bridge
{
    public const int DefaultPort = 48720;

    /// <summary>How long a fetched list is kept between calls, unless config.json says otherwise (0 keeps
    /// nothing).</summary>
    public const int DefaultCacheSeconds = 300;

    public static string Version => typeof(Bridge).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>Starts oml studio on a background thread when the host process is Service Studio; does nothing
    /// otherwise.</summary>
    public static void StartIfServiceStudio()
    {
        // The add-on's off switch: it runs inside Service Studio, where no project config applies.
        if (Environment.GetEnvironmentVariable("OML_STUDIO_DISABLE") == "1")
        {
            return;
        }

        // DOTNET_STARTUP_HOOKS reaches every .NET process the user starts (ODC Studio, Service
        // Studio's own helper processes, …). Only Service Studio's main process runs oml studio.
        var process = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? string.Empty);
        if (!string.Equals(process, "ServiceStudio", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        new Thread(Run) { IsBackground = true, Name = "oml-studio" }.Start();
    }

    private static void Run()
    {
        try
        {
            var config = Config.Current;
            Log.Info(
                $"Starting {Version} in {Environment.ProcessPath} (pid {Environment.ProcessId}) on port {config.Port}");
            new McpServer(config.Port, Paths.EnsureToken()).Run();
        }
        catch (System.Net.HttpListenerException ex) when (ex.ErrorCode is 48 or 98 or 32 or 183)
        {
            // Service Studio briefly starts helper processes with its own executable, which load
            // the hook too: the first process keeps the port and the others step aside.
            Log.Info(
                $"Port {Config.Current.Port} is already taken (by another Service Studio process?); pid {Environment.ProcessId} won't serve oml studio.");
        }
        catch (Exception ex)
        {
            Log.Error("oml studio stopped", ex);
        }
    }
}

/// <summary>An error whose message is meant for the agent as is.</summary>
internal sealed class BridgeException(string message) : Exception(message);

internal static class Paths
{
    public static string Home
    {
        get
        {
            // oml's data folder: oml studio reads the token and the port from the same place (the process's
            // LOCALAPPDATA first, as oml does, else the known folder).
            var local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrEmpty(local))
            {
                local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            }

            return Path.Combine(local, "oml-cli", "studio");
        }
    }

    public static string ConfigFile => Path.Combine(Home, "config.json");

    public static string TokenFile => Path.Combine(Home, "token");

    public static string LogFile => Path.Combine(Home, "studio.log");

    public static string Downloads => Path.Combine(Home, "downloads");

    /// <summary>Returns the bearer token clients must send, creating it (readable by the user only) on first
    /// use.</summary>
    public static string EnsureToken()
    {
        Directory.CreateDirectory(Home);
        if (File.Exists(TokenFile))
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(TokenFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var existing = File.ReadAllText(TokenFile).Trim();
            if (existing.Length >= 32)
            {
                return existing;
            }
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(TokenFile, token);
            RestrictToCurrentUser(TokenFile);
        }
        else
        {
            using var stream = new FileStream(TokenFile, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
            stream.Write(System.Text.Encoding.UTF8.GetBytes(token));
        }

        return token;
    }

    /// <summary>
    /// On Windows a file's permissions are its ACL, not a mode: only the user Service Studio runs as
    /// may read the token. icacls sets it (the managed ACL APIs need a Windows-targeted build, and this
    /// assembly loads into Service Studio's own runtime). A failure is logged, never fatal: the token
    /// is in the user's own profile, and the installer sets the same ACL.
    /// </summary>
    private static void RestrictToCurrentUser(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var user = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
            if (user == null)
            {
                return;
            }

            // System32's icacls by full path (no PATH lookup), each argument passed on its own.
            var start =
                new System.Diagnostics.ProcessStartInfo(
                    System.IO.Path.Combine(Environment.SystemDirectory, "icacls.exe"))
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
            foreach (var arg in new[] { path, "/inheritance:r", "/grant:r", $"*{user}:F" })
            {
                start.ArgumentList.Add(arg);
            }

            using var process = System.Diagnostics.Process.Start(start);
            if (process == null)
            {
                return;
            }

            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            if (!process.WaitForExit(10_000))
            {
                process.Kill();
                Log.Error($"icacls didn't finish setting the token's permissions on {path}");
                return;
            }

            if (process.ExitCode != 0)
            {
                Log.Error($"icacls couldn't set the token's permissions on {path}: {output.Trim()}");
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Couldn't set the token's permissions on {path}", ex);
        }
    }
}

/// <summary>
/// config.json, optional: the port, and how long a fetched list is kept between calls (cacheSeconds,
/// 300 by default, 0 to keep nothing), both read at start. The environment is whichever one Service
/// Studio is signed in to.
/// </summary>
internal sealed record Config(int Port, int CacheSeconds = Bridge.DefaultCacheSeconds)
{
    /// <summary>The configuration this process started with: a change to it needs a restart, as the port
    /// does.</summary>
    public static Config Current { get; } = Load();

    public static Config Load()
    {
        try
        {
            if (File.Exists(Paths.ConfigFile))
            {
                var node = JsonNode.Parse(File.ReadAllText(Paths.ConfigFile));
                return new Config(
                    node?["port"]?.GetValue<int>() ?? Bridge.DefaultPort,
                    node?["cacheSeconds"]?.GetValue<int>() ?? Bridge.DefaultCacheSeconds);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Can't read {Paths.ConfigFile}; using the defaults", ex);
        }

        return new Config(Bridge.DefaultPort);
    }
}

internal static class Log
{
    private static readonly object Gate = new();

    public static void Info(string message) => Write("INFO", message);

    public static void Error(string message, Exception? exception = null) =>
        Write("ERROR", exception == null ? message : $"{message}: {exception}");

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Paths.Home);
                var file = new FileInfo(Paths.LogFile);
                if (file.Exists && file.Length > 1_000_000)
                {
                    File.Move(file.FullName, file.FullName + ".1", overwrite: true);
                }

                File.AppendAllText(
                    Paths.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {message}{Environment.NewLine}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // Logging never breaks oml studio.
    }
}
