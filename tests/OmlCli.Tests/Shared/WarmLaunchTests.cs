using OmlCli.Warm;

namespace OmlCli.Tests.Shared;

// WarmLaunch.Choose: how a warm worker is started from its copy of oml's files, with a fake file system.
public class WarmLaunchTests
{
    static readonly string Copy = Path.Combine("c", "bin-key");

    static Func<string, bool> Files(params string[] present) =>
        path => present.Contains(path, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void A_copy_with_oml_exe_starts_the_exe_and_ignores_the_host()
    {
        var exe = Path.Combine(Copy, "oml.exe");
        var host = Path.Combine("d", "dotnet.exe");
        var c = WarmLaunch.Choose(Copy, host, null, null, Files(exe, Path.Combine(Copy, "oml.dll"), host));
        Assert.Equal(exe, c?.File);
        Assert.Empty(c!.Prefix);
    }

    [Fact]
    public void A_tool_copy_without_exe_runs_oml_dll_under_the_dotnet_that_runs_this_process()
    {
        var dll = Path.Combine(Copy, "oml.dll");
        var host = Path.Combine("d", "dotnet.exe");
        var c = WarmLaunch.Choose(Copy, host, null, null, Files(dll, host));
        Assert.Equal(host, c?.File);
        Assert.Equal([dll], c!.Prefix);
    }

    [Fact]
    public void The_tool_shim_as_host_falls_back_to_DOTNET_ROOT_then_the_framework_root()
    {
        var dll = Path.Combine(Copy, "oml.dll");
        var muxer = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var shim = Path.Combine("tools", "oml.exe");
        var viaRoot = WarmLaunch.Choose(Copy, shim, "r", null, Files(dll, shim, Path.Combine("r", muxer)));
        Assert.Equal(Path.Combine("r", muxer), viaRoot?.File);
        var runtime = Path.Combine("x", "shared", "Microsoft.NETCore.App", "10.0.1") + Path.DirectorySeparatorChar;
        var viaRuntime = WarmLaunch.Choose(Copy, shim, null, runtime, Files(dll, Path.Combine("x", muxer)));
        Assert.Equal(Path.Combine("x", muxer), viaRuntime?.File);
    }

    [Fact]
    public void No_dll_or_no_host_gives_nothing()
    {
        Assert.Null(WarmLaunch.Choose(Copy, null, null, null, Files()));
        Assert.Null(WarmLaunch.Choose(Copy, "oml.exe", null, null, Files(Path.Combine(Copy, "oml.dll"))));
    }
}
