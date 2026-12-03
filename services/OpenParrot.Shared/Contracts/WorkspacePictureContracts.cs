namespace OpenParrot.Shared.Contracts;

public sealed record WorkspacePicture(string Path, string FileName, string ContentType, int Width, int Height,
    long Size, string[] Tags, string Version);
public sealed record WorkspacePicturePage(IReadOnlyList<WorkspacePicture> Items, int Total, int Offset, int Limit);
public sealed record WorkspacePictureUpload(string FileName, string Base64Data, string[] Tags);
public sealed record WorkspacePictureTags(string[] Tags, string ExpectedVersion);
public sealed record WorkspacePictureContent(string ContentType, byte[] Bytes);

// Endpoint metadata: a bounded JSON envelope for one 20 MiB base64 picture.
public sealed class WorkspacePictureUploadRequestLimit
{
    public const long Bytes = 28L * 1024 * 1024;
}
