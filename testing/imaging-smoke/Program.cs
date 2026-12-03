using OpenParrot.Imaging;
using SkiaSharp;

if (args.Length != 1) throw new ArgumentException("Provide the image fixture directory.");
foreach (var name in new[] { "small.png", "quadrants.jpg", "transparent.webp", "animated.gif", "animated.webp", "orientation-6.jpg" })
{
    var source = File.ReadAllBytes(Path.Combine(args[0], name));
    var result = RasterImages.Picture(source);
    using var decoded = SKBitmap.Decode(result.Bytes);
    if (decoded is null || decoded.Width != result.Width || decoded.Height != result.Height)
        throw new InvalidOperationException("Native image roundtrip failed: " + name);
    if (name == "orientation-6.jpg" && (result.Width != 40 || result.Height != 80))
        throw new InvalidOperationException("Orientation failed.");
    if (name is "small.png" or "transparent.webp" && decoded.GetPixel(5, 5).Alpha != 100)
        throw new InvalidOperationException("Transparency failed.");
    if (name == "animated.gif")
    {
        var avatar = RasterImages.Avatar(source, 0, 0, 10);
        using var still = SKBitmap.Decode(avatar.Bytes);
        if (avatar.ContentType != "image/png" || still.Width != 100 || still.GetPixel(50, 50) != SKColors.Red)
            throw new InvalidOperationException("Avatar normalization failed.");
    }
    Console.WriteLine($"{name}: {result.ContentType} {result.Width}x{result.Height}");
}
Console.WriteLine($"Native image smoke test passed ({System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}).");
