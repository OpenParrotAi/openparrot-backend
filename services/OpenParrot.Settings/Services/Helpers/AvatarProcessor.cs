using OpenParrot.Imaging;

namespace OpenParrot.Settings.Services.Helpers;

/// <summary>
/// Square-crop / resize / re-encode pipeline for agent avatars. Called by
/// <c>PUT /api/settings/agents/{agentId}/avatar</c> to produce a 100×100
/// PNG / JPEG blob (GIF input becomes a still PNG). Lifted from <c>Program.cs</c>.
/// </summary>
internal static class AvatarProcessor
{
    /// <summary>Process a freshly-uploaded avatar stream into a normalized 100×100 blob.</summary>
    public static async Task<ProcessedAvatar> ProcessAsync(Stream input, string? declaredContentType, AvatarCrop crop, CancellationToken ct)
    {
        // Enforce the stream bound as well as the HTTP file-size check.
        using var inputBytes = new MemoryStream();
        var buffer = new byte[81920];
        int count;
        while ((count = await input.ReadAsync(buffer, ct)) != 0)
        {
            if (inputBytes.Length + count > 8 * 1024 * 1024)
                throw new InvalidOperationException("Avatar file must not exceed 8 MB.");
            await inputBytes.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        ct.ThrowIfCancellationRequested();
        var result = RasterImages.Avatar(inputBytes.ToArray(), crop.X, crop.Y, crop.Size);
        return new ProcessedAvatar(result.ContentType, result.Bytes);
    }
}

/// <summary>Square-crop selection parsed from the multipart upload form.</summary>
internal readonly record struct AvatarCrop(int X, int Y, int Size)
{
    public static AvatarCrop FromForm(IFormCollection form)
    {
        static int Read(IFormCollection form, string key)
            => int.TryParse(form[key].FirstOrDefault(), out var value) ? value : 0;

        return new AvatarCrop(Read(form, "cropX"), Read(form, "cropY"), Read(form, "cropSize"));
    }
}

/// <summary>Server-processed avatar bytes ready to be persisted.</summary>
internal sealed record ProcessedAvatar(string ContentType, byte[] Content);
