using OmlCli.Core.Models;

namespace OmlCli.Tests.WithStudio;

[Collection(StudioCollection.Name)]
public sealed class ModelCacheTests(StudioFixture studio) : StudioTest(studio)
{
    [Fact]
    public void Shared_cache_tracks_hits_misses_and_invalidates_same_length_tamper()
    {
        var (blank, dir, failures) = Start();
        var copy = Path.Combine(dir, "cached.oml");
        File.Copy(blank, copy, overwrite: true);

        Model.EndSharing();
        Model.ResetSharedCacheStats();
        Model.ShareModules = true;
        try
        {
            // First borrow misses, second hits without reloading.
            using (var b1 = Model.Borrow(copy))
            {
                Assert.NotNull(b1.Module);
                Assert.Equal(1, Model.SharedCacheMisses);
                Assert.Equal(0, Model.SharedCacheHits);
            }
            using (var b2 = Model.Borrow(copy))
            {
                Assert.NotNull(b2.Module);
                Assert.Equal(1, Model.SharedCacheMisses);
                Assert.Equal(1, Model.SharedCacheHits);
            }

            // Flip the header bytes in place and restore timestamp to ensure streaming SHA-256 detects stale cache.
            var origTime = File.GetLastWriteTimeUtc(copy);
            var bytes = File.ReadAllBytes(copy);
            bytes[0] ^= 0xFF;
            bytes[1] ^= 0xFF;
            File.WriteAllBytes(copy, bytes);
            File.SetLastWriteTimeUtc(copy, origTime);

            // Restored invalid bytes must trigger a cache miss (reload attempt), not return the stale cached module.
            Assert.ThrowsAny<Exception>(() =>
            {
                using var _ = Model.Borrow(copy);
            });
            Assert.Equal(2, Model.SharedCacheMisses);
        }
        finally
        {
            Model.EndSharing();
        }
        Done(failures);
    }
}
