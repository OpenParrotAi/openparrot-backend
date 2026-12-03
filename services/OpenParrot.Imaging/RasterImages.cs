using SkiaSharp;

namespace OpenParrot.Imaging;

public sealed record ProcessedImage(byte[] Bytes, string ContentType, int Width, int Height);

/// <summary>CPU-only processing of bounded, untrusted raster uploads. No file or network access.</summary>
public static class RasterImages
{
    public const long MaxPixels = 40_000_000;

    public static ProcessedImage Picture(byte[] bytes)
        => Process(bytes, avatar: false, 0, 0, 0);

    public static ProcessedImage Avatar(byte[] bytes, int cropX, int cropY, int cropSize)
        => Process(bytes, avatar: true, cropX, cropY, cropSize);

    private static ProcessedImage Process(byte[] bytes, bool avatar, int cropX, int cropY, int cropSize)
    {
        var maxBytes = (avatar ? 8 : 20) * 1024 * 1024;
        if (bytes.Length == 0 || bytes.Length > maxBytes)
            throw new InvalidOperationException("Image upload exceeds the allowed size.");

        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null) throw new InvalidOperationException("The image could not be decoded.");
        var format = codec.EncodedFormat;
        if (format is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or SKEncodedImageFormat.Gif)
            && (avatar || format != SKEncodedImageFormat.Webp))
            throw new InvalidOperationException(avatar
                ? "Avatar must be a GIF, PNG, or JPEG image."
                : "Use PNG, JPEG, WebP or GIF pictures.");

        var info = codec.Info;
        if (info.Width < 1 || info.Height < 1 || (long)info.Width * info.Height > MaxPixels)
            throw new InvalidOperationException("Pictures may contain at most 40 megapixels.");

        // A fresh sRGB buffer holds frame zero only. Never accept partially decoded pixels.
        using var colorSpace = SKColorSpace.CreateSrgb();
        using var pixels = new SKBitmap(new SKImageInfo(info.Width, info.Height,
            SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace));
        if (pixels.GetPixels() == IntPtr.Zero
            || codec.GetPixels(pixels.Info, pixels.GetPixels(), new SKCodecOptions(0)) != SKCodecResult.Success)
            throw new InvalidOperationException("The image could not be decoded.");

        var origin = avatar ? SKEncodedOrigin.TopLeft : codec.EncodedOrigin;
        var swapsAxes = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var width = swapsAxes ? info.Height : info.Width;
        var height = swapsAxes ? info.Width : info.Height;
        var scale = Math.Min(1d, 2048d / Math.Max(width, height));
        var outputWidth = avatar ? 100 : Math.Max(1, (int)Math.Round(width * scale, MidpointRounding.AwayFromZero));
        var outputHeight = avatar ? 100 : Math.Max(1, (int)Math.Round(height * scale, MidpointRounding.AwayFromZero));

        // No source metadata or color profile is attached to this output buffer.
        using var output = new SKBitmap(new SKImageInfo(outputWidth, outputHeight,
            SKColorType.Rgba8888, SKAlphaType.Premul));
        if (output.GetPixels() == IntPtr.Zero) throw new InvalidOperationException("The image could not be processed.");
        using (var canvas = new SKCanvas(output))
        using (var image = SKImage.FromBitmap(pixels))
        {
            canvas.Clear(SKColors.Transparent);
            var sampling = new SKSamplingOptions(SKCubicResampler.Mitchell);
            if (avatar)
            {
                // Preserve the existing API: crop coordinates refer to the decoded raster.
                var size = Math.Clamp(cropSize <= 0 ? Math.Min(width, height) : cropSize, 1, Math.Min(width, height));
                var x = Math.Clamp(cropX, 0, width - size);
                var y = Math.Clamp(cropY, 0, height - size);
                canvas.DrawImage(image, new SKRect(x, y, x + size, y + size), new SKRect(0, 0, 100, 100), sampling);
            }
            else
            {
                canvas.Scale((float)outputWidth / width, (float)outputHeight / height);
                var matrix = Orientation(origin, info.Width, info.Height);
                canvas.Concat(in matrix);
                canvas.DrawImage(image, new SKRect(0, 0, info.Width, info.Height), sampling);
            }
            canvas.Flush();
        }
        using var clean = SKImage.FromBitmap(output);
        var jpeg = format == SKEncodedImageFormat.Jpeg;
        using var encoded = clean.Encode(jpeg ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, avatar ? 90 : 85);
        if (encoded is null) throw new InvalidOperationException("The image could not be encoded.");
        if (encoded.Size > 20 * 1024 * 1024) throw new InvalidOperationException("Normalized picture is too large.");
        return new(encoded.ToArray(), jpeg ? "image/jpeg" : "image/png", outputWidth, outputHeight);
    }

    private static SKMatrix Orientation(SKEncodedOrigin origin, int width, int height) => origin switch
    {
        SKEncodedOrigin.TopRight => new(-1, 0, width, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new(-1, 0, width, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new(1, 0, 0, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new(0, -1, height, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new(0, -1, height, -1, 0, width, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new(0, 1, 0, -1, 0, width, 0, 0, 1),
        _ => SKMatrix.Identity
    };
}
