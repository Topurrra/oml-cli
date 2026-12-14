namespace OmlCli.Warm;

// How a warm worker is started from its copy of oml's files (bin-<key>). A build folder from a zip or a source
// build has oml.exe, and the worker is that exe. A dotnet tool install has no oml.exe next to oml.dll (the shim in
// the tools folder starts oml.dll), so the worker is the dotnet host running the copied oml.dll.
internal static class WarmLaunch
{
    // The file to start and the arguments that come before the worker's own: [] for oml.exe, [oml.dll] for dotnet.
    internal sealed record Command(string File, string[] Prefix);

    // copy: the folder holding the copied files. hostPath: this process's own host (Environment.ProcessPath: oml.exe,
    // or dotnet). dotnetRoot: the DOTNET_ROOT variable. runtimeDir: the folder of the running shared framework
    // (<root>/shared/Microsoft.NETCore.App/<version>/). Null when no host can be found.
    internal static Command? Choose(
        string copy, string? hostPath, string? dotnetRoot, string? runtimeDir, Func<string, bool> exists)
    {
        var exe = Path.Combine(copy, "oml.exe");
        if (exists(exe)) return new Command(exe, []);
        var dll = Path.Combine(copy, "oml.dll");
        if (!exists(dll)) return null;
        foreach (var host in Hosts(hostPath, dotnetRoot, runtimeDir))
            if (exists(host)) return new Command(host, [dll]);
        return null;
    }

    // Candidates in order: the host that runs this process, DOTNET_ROOT, the root above the running framework.
    static IEnumerable<string> Hosts(string? hostPath, string? dotnetRoot, string? runtimeDir)
    {
        if (!string.IsNullOrEmpty(hostPath)
            && string.Equals(Path.GetFileNameWithoutExtension(hostPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            yield return hostPath;
        if (!string.IsNullOrEmpty(dotnetRoot)) yield return Path.Combine(dotnetRoot, MuxerName);
        if (!string.IsNullOrEmpty(runtimeDir))
        {
            // <root>/shared/Microsoft.NETCore.App/<version>: three levels up is the root that holds the muxer.
            var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(
                Path.TrimEndingDirectorySeparator(runtimeDir))));
            if (!string.IsNullOrEmpty(root)) yield return Path.Combine(root, MuxerName);
        }
    }

    static string MuxerName => OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    // For this process.
    internal static Command? ChooseHere(string copy) =>
        Choose(
            copy,
            Environment.ProcessPath,
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(),
            File.Exists);
}
