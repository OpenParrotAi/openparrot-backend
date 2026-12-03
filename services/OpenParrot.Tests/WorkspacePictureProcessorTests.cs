extern alias WorkspaceApp;
using OpenParrot.Imaging;
using SkiaSharp;
using Xunit;
using Processor = WorkspaceApp::OpenParrot.Workspace.Services.WorkspacePictureProcessor;

namespace OpenParrot.Tests;

public sealed class WorkspacePictureProcessorTests
{
    internal static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Images", name));

    [Theory]
    [InlineData("landscape.png", 2048, 683)]
    [InlineData("small.png", 20, 10)]
    [InlineData("portrait.png", 683, 2048)]
    public void NormalizesPixelsAndPreservesAspectRatio(string fixture, int width, int height)
    {
        var result = Processor.Process(new(fixture, Convert.ToBase64String(Fixture(fixture)), []));
        Assert.Equal((width, height), (result.Width, result.Height));
        Assert.Equal("image/png", result.ContentType);
        using var output = SKBitmap.Decode(result.Bytes);
        Assert.Equal(100, output.GetPixel(width / 2, height / 2).Alpha);
    }

    [Theory]
    [InlineData(1, false, "red")]
    [InlineData(2, false, "lime")]
    [InlineData(3, false, "yellow")]
    [InlineData(4, false, "blue")]
    [InlineData(5, true, "red")]
    [InlineData(6, true, "blue")]
    [InlineData(7, true, "yellow")]
    [InlineData(8, true, "lime")]
    public void AppliesEveryOrientationAndRemovesMetadata(int orientation, bool swapped, string topLeft)
    {
        var result = Processor.Process(new("misleading.png", Convert.ToBase64String(Fixture($"orientation-{orientation}.jpg")), []));
        Assert.Equal(swapped ? (40, 80) : (80, 40), (result.Width, result.Height));
        Assert.Equal("image/jpeg", result.ContentType);
        Assert.DoesNotContain("private metadata", System.Text.Encoding.Latin1.GetString(result.Bytes));
        Assert.DoesNotContain("Exif", System.Text.Encoding.Latin1.GetString(result.Bytes));
        using var data = SKData.CreateCopy(result.Bytes);
        using var codec = SKCodec.Create(data);
        Assert.Equal(SKEncodedOrigin.TopLeft, codec.EncodedOrigin);
        using var output = SKBitmap.Decode(result.Bytes);
        var actual = output.GetPixel(5, 5);
        var expected = SKColor.Parse(topLeft == "lime" ? "#00ff00" : topLeft == "red" ? "#ff0000" : topLeft == "blue" ? "#0000ff" : "#ffff00");
        Assert.InRange(Math.Abs(actual.Red - expected.Red), 0, 5);
        Assert.InRange(Math.Abs(actual.Green - expected.Green), 0, 5);
        Assert.InRange(Math.Abs(actual.Blue - expected.Blue), 0, 5);
    }

    [Theory]
    [InlineData("animated.gif")]
    [InlineData("animated.webp")]
    public void ConvertsOnlyTheFirstAnimatedFrameToPng(string name)
    {
        var result = RasterImages.Picture(Fixture(name));
        using var output = SKBitmap.Decode(result.Bytes);
        Assert.Equal("image/png", result.ContentType);
        Assert.InRange(output.GetPixel(5, 5).Red, (byte)250, (byte)255);
        Assert.InRange(output.GetPixel(5, 5).Blue, (byte)0, (byte)5);
        using var data = SKData.CreateCopy(result.Bytes);
        using var codec = SKCodec.Create(data);
        Assert.True(codec.FrameCount <= 1);
    }

    [Fact]
    public void ConvertsWebpToPngPreservingTransparency()
    {
        var result = RasterImages.Picture(Fixture("transparent.webp"));
        Assert.Equal("image/png", result.ContentType);
        using var output = SKBitmap.Decode(result.Bytes);
        Assert.Equal(100, output.GetPixel(5, 5).Alpha);
    }

    [Theory]
    [InlineData("unsupported.bmp")]
    [InlineData("truncated.png")]
    public void RejectsUnsupportedOrIncompleteImages(string fixture)
        => Assert.Throws<InvalidOperationException>(() => RasterImages.Picture(Fixture(fixture)));

    [Fact]
    public void RejectsMoreThanFortyMegapixelsBeforeFullDecode()
    {
        var bytes = Fixture("over-pixel-limit.png");
        Assert.Contains("40 megapixels", Assert.Throws<InvalidOperationException>(() => RasterImages.Picture(bytes)).Message);
        Assert.Contains("40 megapixels", Assert.Throws<InvalidOperationException>(() => RasterImages.Avatar(bytes, 0, 0, 1)).Message);
    }

    [Fact]
    public void RejectsMalformedAndOversizedInput()
    {
        Assert.ThrowsAny<Exception>(() => Processor.Process(new("bad.png", "not base64", [])));
        Assert.ThrowsAny<Exception>(() => Processor.Process(new("bad.png", Convert.ToBase64String("not an image"u8.ToArray()), [])));
        Assert.ThrowsAny<Exception>(() => Processor.Process(new("huge.png", new string('A', 28_000_001), [])));
        Assert.Throws<InvalidOperationException>(() => RasterImages.Picture(new byte[20 * 1024 * 1024 + 1]));
        Assert.Throws<InvalidOperationException>(() => RasterImages.Avatar(new byte[8 * 1024 * 1024 + 1], 0, 0, 1));
    }

    [Theory]
    [InlineData("animated.gif", "image/png")]
    [InlineData("small.png", "image/png")]
    [InlineData("quadrants.jpg", "image/jpeg")]
    public void AvatarsKeepTheirDimensionsAndUsePngForGif(string name, string mime)
    {
        var result = RasterImages.Avatar(Fixture(name), 0, 0, 10);
        Assert.Equal((100, 100), (result.Width, result.Height));
        Assert.Equal(mime, result.ContentType);
        using var output = SKBitmap.Decode(result.Bytes);
        Assert.Equal(100, output.Width);
        if (name == "animated.gif") Assert.Equal(SKColors.Red, output.GetPixel(50, 50));
        if (name == "small.png") Assert.Equal(100, output.GetPixel(50, 50).Alpha);
    }

    [Theory]
    [InlineData(40, 0, 20)]
    [InlineData(int.MaxValue, int.MinValue, 20)]
    public void AvatarCropUsesExistingCoordinatesAndClampsSafely(int x, int y, int size)
    {
        var result = RasterImages.Avatar(Fixture("quadrants.jpg"), x, y, size);
        using var output = SKBitmap.Decode(result.Bytes);
        Assert.InRange(output.GetPixel(50, 50).Green, (byte)250, (byte)255);
        Assert.InRange(output.GetPixel(50, 50).Red, (byte)0, (byte)5);
    }

    [Fact]
    public void AvatarDoesNotAcceptWebpDisguisedAsPng()
        => Assert.Throws<InvalidOperationException>(() => RasterImages.Avatar(Fixture("transparent.webp"), 0, 0, 1));
}
