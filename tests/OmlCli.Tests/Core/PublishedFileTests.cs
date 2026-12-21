using OmlCli.Shared.Studio;

namespace OmlCli.Tests.Core;

public class PublishedFileTests
{
    [Fact]
    public void Only_the_exact_published_file_can_be_refreshed_by_a_newer_published_download()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".oml");
        var pulled = DateTime.UtcNow.AddMinutes(-1).ToString("o");
        bool Refresh() => PublishedFile.CanRefresh(path, "Orders", pulled, 7, 8, true, "published");
        try
        {
            File.WriteAllText(path, "applied");
            var digest = PublishedFile.Digest(path);
            Assert.False(Refresh());
            PublishedFile.Note(path, "Orders", digest);
            Assert.True(Refresh());
            Assert.False(PublishedFile.CanRefresh(path, "Other", pulled, 7, 8, true, "published"));
            Assert.False(PublishedFile.CanRefresh(path, "Orders", pulled, 7, 7, true, "published"));
            Assert.False(PublishedFile.CanRefresh(path, "Orders", pulled, 7, 8, false, "published"));
            Assert.False(PublishedFile.CanRefresh(path, "Orders", pulled, 7, 8, true, "latest"));
            Assert.False(PublishedFile.CanRefresh(path, "Orders", null, 7, 8, true, "published"));
            Assert.False(PublishedFile.CanRefresh(path, "Orders", DateTime.UtcNow.AddMinutes(1).ToString("o"),
                7, 8, true, "published"));
            var stamp = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, "another");
            File.SetLastWriteTimeUtc(path, stamp);
            Assert.False(Refresh());
            File.Delete(PublishedFile.Receipt(path, "Orders"));
            PublishedFile.Note(path, "Orders", digest);
            Assert.False(Refresh());
        }
        finally
        {
            File.Delete(path);
            File.Delete(PublishedFile.Receipt(path, "Orders"));
        }
    }
}
