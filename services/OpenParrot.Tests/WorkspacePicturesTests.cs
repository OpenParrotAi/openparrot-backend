using OpenParrot.Connect.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

public sealed partial class WorkspaceFileServiceTests
{
    private static readonly byte[] PictureBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aD1sAAAAASUVORK5CYII=");

    [Fact]
    public void Pictures_FilterAllTagsBeforePagination_AndVersionMetadata()
    {
        var profile = CreateProfile("readWrite");
        var first = service.StorePicture(profile, WorkspaceId, "anlage.png", PictureBytes, "image/png", 1, 1, ["#Projekt", "anlage", "PROJEKT"]);
        service.StorePicture(profile, WorkspaceId, "other.png", PictureBytes, "image/png", 1, 1, ["projekt"]);
        var result = service.ListPictures(profile, WorkspaceId, "anlage", ["#PROJEKT", "anlage"], 0, 1);
        Assert.Equal(1, result.Total);
        Assert.Equal(first.FileName, Assert.Single(result.Items).FileName);
        Assert.Equal(new[] { "anlage", "projekt" }, first.Tags);
        var updated = service.UpdatePictureTags(profile, WorkspaceId, first.FileName, new(["neu"], first.Version));
        Assert.NotEqual(first.Version, updated.Version);
        Assert.Equal(409, Assert.Throws<WorkspaceAccessException>(() => service.UpdatePictureTags(profile, WorkspaceId, first.FileName, new([], first.Version))).StatusCode);
        Assert.Equal(PictureBytes, service.ReadPictureContent(profile, WorkspaceId, first.FileName).Bytes);
        var denied = profile with { DeniedFolders = ["_pictures/" + first.FileName] };
        Assert.Throws<WorkspaceAccessException>(() => service.ReadPictureContent(denied, WorkspaceId, first.FileName));
        Assert.DoesNotContain(service.ListPictures(denied, WorkspaceId, null, []).Items, item => item.FileName == first.FileName);
        Assert.DoesNotContain("neu", service.PictureTags(denied, WorkspaceId));
        Assert.Throws<WorkspaceAccessException>(() => service.DeletePicture(denied, WorkspaceId, first.FileName));
        Assert.DoesNotContain(service.ListDirectory(profile, WorkspaceId, "_pictures").Entries, e => e.Name == ".metadata");
        Assert.Throws<WorkspaceAccessException>(() => service.PreviewFile(profile, WorkspaceId, "_pictures/.metadata/" + first.FileName + ".json"));
        service.DeleteEntry(profile, WorkspaceId, new("_pictures/" + first.FileName));
        Assert.False(File.Exists(Path.Combine(rootPath, "_pictures/.metadata", first.FileName + ".json")));
        Assert.True(Directory.Exists(Path.Combine(rootPath, "_pictures")));
    }

    [Fact]
    public async Task Pictures_OnlyOneConcurrentMetadataUpdateWins()
    {
        var profile = CreateProfile("readWrite");
        var picture = service.StorePicture(profile, WorkspaceId, "same.png", PictureBytes, "image/png", 1, 1, []);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            try { service.UpdatePictureTags(profile, WorkspaceId, picture.FileName, new([$"tag{i}"], picture.Version)); return 200; }
            catch (WorkspaceAccessException ex) { return ex.StatusCode; }
        })));
        Assert.Single(attempts, status => status == 200);
        Assert.Equal(7, attempts.Count(status => status == 409));
    }

    [Fact]
    public void Pictures_NormalizeUnicodeAndPaginateAfterAndFiltering()
    {
        var profile = CreateProfile("readWrite");
        Assert.Equal(new[] { "café", "project" }, WorkspaceFileService.NormalizePictureTags(["cafe\u0301", "CAFÉ", "ＰＲＯＪＥＣＴ"]));
        Assert.Throws<WorkspaceAccessException>(() => WorkspaceFileService.NormalizePictureTags([new string('a', 65)]));
        Assert.Throws<WorkspaceAccessException>(() => WorkspaceFileService.NormalizePictureTags(Enumerable.Range(0, 21).Select(i => $"t{i}")));
        service.StorePicture(profile, WorkspaceId, "a.png", PictureBytes, "image/png", 1, 1, ["one"]);
        service.StorePicture(profile, WorkspaceId, "b.png", PictureBytes, "image/png", 1, 1, ["one", "two"]);
        var last = service.StorePicture(profile, WorkspaceId, "c.png", PictureBytes, "image/png", 1, 1, ["one", "two"]);
        service.StorePicture(profile, WorkspaceId, "d.png", PictureBytes, "image/png", 1, 1, []);
        var filtered = service.ListPictures(profile, WorkspaceId, null, ["one", "two"], 1, 1);
        Assert.Equal(2, filtered.Total);
        Assert.Equal(last.FileName, Assert.Single(filtered.Items).FileName);
        Assert.Equal(4, service.ListPictures(profile, WorkspaceId, null, []).Total);
    }

    [Fact]
    public void Pictures_ProtectStorageAcrossGeneralMutations()
    {
        var profile = CreateProfile("readWrite");
        var picture = service.StorePicture(profile, WorkspaceId, "test.png", PictureBytes, "image/png", 1, 1, []);
        Assert.Throws<WorkspaceAccessException>(() => service.DeleteEntry(profile, WorkspaceId, new("_pictures", true)));
        Assert.Throws<WorkspaceAccessException>(() => service.RenameEntry(profile, WorkspaceId, new("_pictures", "changed")));
        Assert.Throws<WorkspaceAccessException>(() => service.RenameEntry(profile, WorkspaceId, new("_pictures/" + picture.FileName, "changed.png")));
        Assert.Throws<WorkspaceAccessException>(() => service.MoveEntry(profile, WorkspaceId, new("_pictures/" + picture.FileName, "")));
        Assert.Throws<WorkspaceAccessException>(() => service.CreateMarkdownFile(profile, WorkspaceId, new("_pictures", "bad.md", "content")));
        Assert.Throws<WorkspaceAccessException>(() => service.DeleteEntry(profile, WorkspaceId, new("_pictures/.metadata", true)));
        Assert.Throws<WorkspaceAccessException>(() => service.ReadPictureContent(profile, WorkspaceId, "../secret.png"));
        Assert.Throws<WorkspaceAccessException>(() => service.ReadPictureContent(profile, "other-vault", picture.FileName));
        Assert.Throws<WorkspaceAccessException>(() => service.UpdatePictureTags(CreateProfile(), WorkspaceId, picture.FileName, new([], picture.Version)));
        Assert.Throws<WorkspaceAccessException>(() => service.StorePicture(CreateProfile("readWrite", allowedWriteFolders: ["notes"]), WorkspaceId, "x.png", PictureBytes, "image/png", 1, 1, []));
    }

    [Fact]
    public void Pictures_RejectSymlinksAndOccupiedRoot()
    {
        File.WriteAllText(Path.Combine(rootPath, "_pictures"), "keep");
        Assert.Throws<WorkspaceAccessException>(() => service.StorePicture(CreateProfile("readWrite"), WorkspaceId, "x.png", PictureBytes, "image/png", 1, 1, []));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(rootPath, "_pictures")));
        File.Delete(Path.Combine(rootPath, "_pictures"));
        Directory.CreateDirectory(Path.Combine(rootPath, "_pictures"));
        File.WriteAllBytes(Path.Combine(storePath, "outside.png"), PictureBytes);
        File.CreateSymbolicLink(Path.Combine(rootPath, "_pictures/escape.png"), Path.Combine(storePath, "outside.png"));
        Assert.ThrowsAny<IOException>(() => service.ReadPictureContent(CreateProfile(), WorkspaceId, "escape.png"));
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("x/y")]
    [InlineData("")]
    public void Pictures_RejectInvalidTags(string tag) => Assert.Throws<WorkspaceAccessException>(() => WorkspaceFileService.NormalizePictureTags([tag]));
}
