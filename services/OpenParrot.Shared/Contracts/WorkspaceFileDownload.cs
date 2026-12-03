namespace OpenParrot.Shared.Contracts;

public sealed record WorkspaceFileDownload(string Name, byte[] Bytes);

public sealed class WorkspaceDownloadLimitException() : Exception("Workspace file exceeds the 10 MiB download limit.");

public static class WorkspaceDownloads
{
    public const int MaxBytes = 10 * 1024 * 1024;

    public static async Task<byte[]> ReadAsync(Stream input, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int count;
        while ((count = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + count > MaxBytes) throw new WorkspaceDownloadLimitException();
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    public static string SafeName(string path)
    {
        var name = path.Replace('\\', '/').Split('/').Last();
        name = string.Concat(name.Where(c => !char.IsControl(c) && !"<>:\"/\\|?*".Contains(c))).Trim(' ', '.');
        return string.IsNullOrWhiteSpace(name) ? "download" : name;
    }
}
