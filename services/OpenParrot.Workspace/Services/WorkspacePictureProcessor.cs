using OpenParrot.Imaging;
using OpenParrot.Connect.Services;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Workspace.Services;

public static class WorkspacePictureProcessor
{
    public static (byte[] Bytes, string ContentType, int Width, int Height) Process(WorkspacePictureUpload request)
    {
        if (request.FileName.Length > 255 || request.Base64Data.Length > (WorkspaceFileService.MaxPictureBytes + 2L) / 3 * 4)
            throw new WorkspaceAccessException("Picture upload is too large.", 413);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(request.Base64Data); }
        catch (FormatException) { throw new WorkspaceAccessException("Invalid picture data.", 400); }
        if (bytes.Length is < 1 or > WorkspaceFileService.MaxPictureBytes) throw new WorkspaceAccessException("Picture upload is too large.", 413);
        try
        {
            var image = RasterImages.Picture(bytes);
            return (image.Bytes, image.ContentType, image.Width, image.Height);
        }
        catch (InvalidOperationException ex)
        { throw new WorkspaceAccessException(ex.Message, ex.Message == "Normalized picture is too large." ? 413 : 400); }
    }
}
