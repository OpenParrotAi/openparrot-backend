using Microsoft.AspNetCore.Http;
using OpenParrot.Connect.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

public sealed partial class WorkspaceFileServiceTests
{
    [Fact]
    public async Task FormerDrawings_KeepOriginalBytesAndOrdinaryFileOperations()
    {
        byte[] bytes = [0xff, 0xfe, 0, 0x80, 13, 10];
        File.WriteAllBytes(Path.Combine(rootPath, "drawing.excalidraw"), bytes);
        var profile = CreateProfile("readWrite");
        var preview = service.PreviewFile(profile, WorkspaceId, "drawing.excalidraw");
        Assert.Null(preview.Text);
        Assert.Null(preview.Version);
        Assert.Equal("application/octet-stream", preview.ContentType);
        Assert.False(Assert.Single(service.ListDirectory(profile, WorkspaceId, "").Entries).IsPreviewable);
        var download = await service.DownloadFileAsync(profile, WorkspaceId, "drawing.excalidraw", CancellationToken.None);
        Assert.Equal(bytes, download.Bytes);
        Assert.Equal("drawing.excalidraw", download.Name);
        service.RenameEntry(profile, WorkspaceId, new("drawing.excalidraw", "renamed"));
        Directory.CreateDirectory(Path.Combine(rootPath, "archive"));
        service.MoveEntry(profile, WorkspaceId, new("renamed.excalidraw", "archive"));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(rootPath, "archive/renamed.excalidraw")));
        service.DeleteEntry(profile, WorkspaceId, new("archive/renamed.excalidraw"));
        Assert.False(File.Exists(Path.Combine(rootPath, "archive/renamed.excalidraw")));
    }

    [Theory]
    [InlineData("json")]
    [InlineData("text")]
    public void CreateFile_CannotBypassUnsupportedTypeThroughAnotherKind(string kind)
    {
        Assert.Equal(400, Assert.Throws<WorkspaceAccessException>(() => service.CreateMarkdownFile(
            CreateProfile("readWrite"), WorkspaceId, new("", "bypass.excalidraw", "{}", kind))).StatusCode);
        Assert.False(File.Exists(Path.Combine(rootPath, "bypass.excalidraw")));
    }

    [Theory]
    [InlineData("../outside", 400)]
    [InlineData("/absolute", 400)]
    [InlineData("private/secret.bin", 403)]
    [InlineData(".obsidian/config.json", 403)]
    [InlineData(".openparrot-project-owner.json", 403)]
    public async Task Download_EnforcesPathAndProfileBoundaries(string path, int status)
    {
        var error = await Assert.ThrowsAsync<WorkspaceAccessException>(() => service.DownloadFileAsync(
            CreateProfile(deniedFolders: ["private"]), WorkspaceId, path, CancellationToken.None));
        Assert.Equal(status, error.StatusCode);
    }

    [Fact]
    public async Task Download_DoesNotExposeHiddenWorkspaceIndexes()
    {
        foreach (var name in new[] { "_index.md", "_master_index.md", ".DS_Store" })
        {
            File.WriteAllText(Path.Combine(rootPath, name), "internal");
            var error = await Assert.ThrowsAsync<WorkspaceAccessException>(() =>
                service.DownloadFileAsync(CreateProfile(), WorkspaceId, name, CancellationToken.None));
            Assert.Equal(StatusCodes.Status403Forbidden, error.StatusCode);
        }
    }

    [Fact]
    public async Task Download_RejectsSymlinkEscapes()
    {
        var outside = Path.Combine(storePath, "outside.bin");
        File.WriteAllText(outside, "private");
        File.CreateSymbolicLink(Path.Combine(rootPath, "escape.bin"), outside);
        await Assert.ThrowsAsync<WorkspaceAccessException>(() => service.DownloadFileAsync(
            CreateProfile(), WorkspaceId, "escape.bin", CancellationToken.None));
    }

    [Theory]
    [InlineData(10 * 1024 * 1024, true)]
    [InlineData(10 * 1024 * 1024 + 1, false)]
    public async Task Download_EnforcesExactSizeLimit(int size, bool allowed)
    {
        using (var file = File.Create(Path.Combine(rootPath, "large.bin"))) file.SetLength(size);
        if (allowed)
            Assert.Equal(size, (await service.DownloadFileAsync(CreateProfile(), WorkspaceId, "large.bin", CancellationToken.None)).Bytes.Length);
        else
            Assert.Equal(StatusCodes.Status413PayloadTooLarge, (await Assert.ThrowsAsync<WorkspaceAccessException>(() =>
                service.DownloadFileAsync(CreateProfile(), WorkspaceId, "large.bin", CancellationToken.None))).StatusCode);
    }
}

public sealed class WorkspaceDownloadTests
{
    [Theory]
    [InlineData(10 * 1024 * 1024, true)]
    [InlineData(10 * 1024 * 1024 + 1, false)]
    public async Task UnknownLengthResponses_EnforceTheSameBound(int size, bool allowed)
    {
        using var input = new UnknownLengthStream(new byte[size]);
        if (allowed) Assert.Equal(size, (await WorkspaceDownloads.ReadAsync(input, CancellationToken.None)).Length);
        else await Assert.ThrowsAsync<WorkspaceDownloadLimitException>(() => WorkspaceDownloads.ReadAsync(input, CancellationToken.None));
    }

    [Fact]
    public async Task DownloadRead_ObservesCancellation()
    {
        using var input = new UnknownLengthStream([1, 2, 3]);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorkspaceDownloads.ReadAsync(input, cancelled.Token));
    }

    [Theory]
    [InlineData("../drawing.excalidraw", "drawing.excalidraw")]
    [InlineData("folder\\drawing.excalidraw", "drawing.excalidraw")]
    [InlineData("bad\r\nname.bin", "badname.bin")]
    [InlineData("...", "download")]
    public void DownloadNames_AreHeaderSafeAndKeepTheirExtension(string path, string expected)
        => Assert.Equal(expected, WorkspaceDownloads.SafeName(path));

    private sealed class UnknownLengthStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }
}
