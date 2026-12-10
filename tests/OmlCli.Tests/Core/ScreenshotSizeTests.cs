using OmlCli.Shared;
namespace OmlCli.Tests.Core;

// oml browser --max-width/--max-height: the size math (aspect ratio kept, never enlarged, both limits), the token
// estimate, the PNG header read and the box-filter shrink.
public class ScreenshotSizeTests
{
    [Theory]
    [InlineData(1366, 900, 800, null, 800, 527)] // 1366x900 to width 800
    [InlineData(1366, 900, 2000, null, 1366, 900)] // a limit above the capture (never enlarged)
    [InlineData(1366, 900, null, null, 1366, 900)] // no limit
    [InlineData(1366, 900, 0, 0, 1366, 900)] // 0 is no limit
    [InlineData(1366, 900, 1000, 300, 455, 300)] // the height limit is the tighter one
    [InlineData(390, 4000, 800, 1000, 98, 1000)] // a tall capture
    [InlineData(3, 3000, 1, null, 1, 1000)] // a one-pixel limit
    public void Fit_keeps_the_aspect_ratio_and_never_enlarges(int width, int height, int? maxWidth, int? maxHeight, int wantWidth, int wantHeight) =>
        Assert.Equal((wantWidth, wantHeight), ScreenshotSize.Fit(width, height, maxWidth, maxHeight));

    [Fact]
    public void Tokens_and_report()
    {
        Assert.True(ScreenshotSize.Tokens(1366, 900) == 1639, $"screenshot size: tokens for 1366x900 are {ScreenshotSize.Tokens(1366, 900)}, expected 1639");
        var report = ScreenshotSize.Report(800, 527, 1366, 900);
        Assert.True(report.ToJsonString() == """{"width":800,"height":527,"tokens":562,"scaledFrom":"1366x900"}""", $"screenshot size: report {report.ToJsonString()}");
        Assert.True(ScreenshotSize.Report(800, 527, 800, 527)["scaledFrom"] is null, "screenshot size: scaledFrom on a capture that was not shrunk");
    }

    [Fact]
    public void PngSize_reads_the_header()
    {
        byte[] header = [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 5, 0x56, 0, 0, 3, 0x84];
        Assert.Equal((1366, 900), ScreenshotSize.PngSize(header));
        Assert.Equal((0, 0), ScreenshotSize.PngSize(new byte[24])); // not a PNG
    }

    // 4x2 pixels to 2x1: each target pixel averages a 2x2 block.
    static readonly byte[] Pixels = [0, 0, 0, 255, 100, 100, 100, 255, 10, 20, 30, 255, 10, 20, 30, 255,
                                     0, 0, 0, 255, 100, 100, 100, 255, 10, 20, 30, 255, 10, 20, 30, 255];

    [Fact]
    public void Shrink_averages_blocks_and_keeps_an_unchanged_size()
    {
        var small = ScreenshotSize.Shrink(Pixels, 4, 2, 2, 1);
        Assert.True(small.SequenceEqual(new byte[] { 50, 50, 50, 255, 10, 20, 30, 255 }), $"screenshot size: shrink gave {string.Join(",", small)}");
        Assert.True(ReferenceEquals(ScreenshotSize.Shrink(Pixels, 4, 2, 4, 2), Pixels), "screenshot size: shrink to the same size copied the pixels");
    }

    // A PNG round trip: written, shrunk to width 2, read back; a PNG within the limit comes back as the same bytes.
    [Fact]
    public void Png_round_trip()
    {
        var small = ScreenshotSize.Shrink(Pixels, 4, 2, 2, 1);
        var png = ScreenshotSize.Encode(Pixels, 4, 2);
        Assert.Equal((4, 2), ScreenshotSize.PngSize(png));
        var shrunk = ScreenshotSize.ShrinkPng(png, 2, null);
        Assert.Equal((2, 1), ScreenshotSize.PngSize(shrunk));
        Assert.True(ScreenshotSize.Decode(shrunk) is { } back && back.SequenceEqual(small), "screenshot size: the shrunk PNG does not read back as the shrunk pixels");
        Assert.True(ReferenceEquals(ScreenshotSize.ShrinkPng(png, 4, 2), png), "screenshot size: a PNG within the limit was rewritten");
    }
}
