using OmlCli.Shared;
using OmlCli.Shared.Studio;

namespace OmlCli.Tests.Shared;

public sealed class StudioPlatformTests
{
    [Fact]
    public void Reads_the_inner_bundle_version_and_refuses_a_missing_or_malformed_version()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var root = Directory.CreateTempSubdirectory("Ü Studio ");
        try
        {
            var folder = root.CreateSubdirectory("Contents/MacOS").FullName;
            var plist = Path.Combine(root.FullName, "Contents", "Info.plist");
            File.WriteAllText(plist, """
                <plist><dict><key>CFBundleVersion</key><string>42</string>
                <key>CFBundleShortVersionString</key><string>11.55.102.15</string></dict></plist>
                """);
            Assert.Equal("11.55.102.15", Locations.StudioBuild(folder));
            File.WriteAllText(plist, "<plist><dict/></plist>");
            Assert.Throws<IOException>(() => Locations.StudioBuild(folder));
            File.WriteAllText(plist, "<plist>");
            Assert.Throws<IOException>(() => Locations.StudioBuild(folder));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Studio_executable_and_version_file_match_the_platform()
    {
        var mac = OperatingSystem.IsMacOS();
        Assert.Equal(mac ? "ServiceStudio" : "ServiceStudio.exe", Locations.StudioExecutable);
        Assert.Equal(mac ? "Info.plist" : "Version.txt", Path.GetFileName(Locations.StudioVersionFile("Studio")));
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("Studio ");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "Version.txt"), "11.55.101.65529 build details\r\n");
            Assert.Equal("11.55.101.65529", Locations.StudioBuild(root.FullName));
            Assert.Contains(Locations.ServiceStudioFolders, path =>
                path.EndsWith(@"OutSystems\Service Studio 11\Service Studio", StringComparison.OrdinalIgnoreCase));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Publish_receipts_fold_path_case_only_on_Windows()
    {
        var first = PublishedFile.Receipt("A/Test.oml", "Test");
        var second = PublishedFile.Receipt("a/Test.oml", "Test");
        if (OperatingSystem.IsWindows()) Assert.Equal(first, second);
        else Assert.NotEqual(first, second);
    }

    [Fact]
    public void A_Mach_O_host_without_Windows_metadata_cannot_use_the_launch_test_seam()
    {
        if (!OperatingSystem.IsMacOS()) return;
        Assert.False(StudioLaunch.IsFakeHost("/usr/bin/true"));
    }
}
