using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using OmlCli.Shared;

namespace OmlCli.Tests.WithStudio;

// OmlCli.Core compiles against Service Studio's assemblies but ships none of them (Private="false"), so in this process the
// default load context cannot find them. oml.exe loads Core into its own ServiceStudioContext; the tests instead resolve
// Service Studio's assemblies into the default context, where Core, OmlCli.Shared and the test code already are. One context
// means one copy of every type: a Core type the test names, the one Core uses, and the model types both see are the same
// types, so casts and `is` checks behave as in oml.exe. What the runtime itself ships (System.*) comes from the runtime, as
// in ServiceStudioContext whenever the runtime's copy is not older than Service Studio's; with RollForward=LatestMajor it never is.
static class StudioAssemblies
{
    [ModuleInitializer]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255", Justification = "The test assembly must resolve Service Studio's assemblies before any test touches a Core type.")]
    internal static void Register()
    {
        var ss = Locations.ServiceStudio;
        string[] managed = [ss, Path.Combine(ss, "Plugins", "ServiceStudio")];
        string[] native = [.. managed, Path.Combine(ss, "runtimes", "win-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), "native")];

        AssemblyLoadContext.Default.Resolving += (context, name) =>
            managed.Select(d => Path.Combine(d, name.Name + ".dll")).FirstOrDefault(File.Exists) is { } path
                ? context.LoadFromAssemblyPath(path)
                : null;
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) =>
        {
            var file = name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name : name + ".dll";
            return native.Select(d => Path.Combine(d, file)).FirstOrDefault(File.Exists) is { } path ? NativeLibrary.Load(path) : IntPtr.Zero;
        };
    }
}
