using System.Reflection;
using System.Runtime.Loader;

namespace OmlCli;

class ServiceStudioContext(string ss, string corePath) : AssemblyLoadContext("ServiceStudio")
{
    readonly string[] dirs = { ss, Path.Combine(ss, "Plugins", "ServiceStudio") };

    static readonly Dictionary<string, string> Platform =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Where(p => p.Length > 0)
        .GroupBy(p => Path.GetFileNameWithoutExtension(p), StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    protected override Assembly? Load(AssemblyName name)
    {
        if (name.Name == Path.GetFileNameWithoutExtension(corePath)) return LoadFromAssemblyPath(corePath);
        // The launcher's own copy: ICoreEntry must be one type on both sides, and the output, usage log and Service
        // Studio launch state one copy per process.
        if (name.Name == "OmlCli.Shared") return null;
        var local = dirs.Select(d => Path.Combine(d, name.Name + ".dll")).FirstOrDefault(File.Exists);
        if (local is null) return null;
        // Share the runtime's own copy unless Service Studio ships a newer one (e.g. its .NET 10 System.Text.Json).
        if (Platform.TryGetValue(name.Name!, out var platform)
            && (name.Name == "System.Private.CoreLib" || Version(local) <= Version(platform)))
            return null;
        return LoadFromAssemblyPath(local);
    }

    protected override IntPtr LoadUnmanagedDll(string name)
    {
        if (OperatingSystem.IsMacOS())
        {
            if (Path.GetFileName(name) != name) return IntPtr.Zero;
            var library = name.EndsWith(".dylib", StringComparison.Ordinal) ? name : name + ".dylib";
            foreach (var dir in dirs)
            {
                var path = Path.Combine(dir, library);
                if (File.Exists(path)) return LoadUnmanagedDllFromPath(path);
                path = Path.Combine(dir, "lib" + library);
                if (File.Exists(path)) return LoadUnmanagedDllFromPath(path);
            }
            return IntPtr.Zero;
        }
        var file = name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name : name + ".dll";
        var nativeDirs =
            dirs.Concat(
                new[]
                {
                    Path.Combine(
                        ss,
                        "runtimes",
                        "win-" + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString()
                            .ToLowerInvariant(),
                        "native")
                });
        var local = nativeDirs.Select(d => Path.Combine(d, file)).FirstOrDefault(File.Exists);
        return local is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(local);
    }

    static Version Version(string path)
    {
        try { return AssemblyName.GetAssemblyName(path).Version ?? new Version(); }
        catch (BadImageFormatException) { return new Version(); }
    }
}
