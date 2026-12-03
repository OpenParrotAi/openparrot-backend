using Microsoft.AspNetCore.Http;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

public sealed partial class WorkspaceFileServiceTests
{
    [Fact]
    public void ProjectAssignmentPreservesBytesAndNumbersConflictsAndRetries()
    {
        var profile = CreateProfile("readWrite");
        Directory.CreateDirectory(Path.Combine(rootPath, "projects/demo"));
        File.WriteAllText(Path.Combine(rootPath, "projects/demo/report.md"), "occupied");
        File.WriteAllText(Path.Combine(rootPath, "projects/demo/report-2.md"), "also occupied");
        var bytes = new byte[] { 0, 1, 2, 255, 10 };
        File.WriteAllBytes(Path.Combine(rootPath, "report.md"), bytes);
        var request = new ProjectSourceAssign("report.md", Guid.NewGuid().ToString("N"));

        var result = service.AssignProjectFile(profile, "projects/demo", request);
        Assert.Equal("projects/demo/report-3.md", result.Path);
        Assert.False(File.Exists(Path.Combine(rootPath, "report.md")));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(rootPath, result.Path)));
        Assert.Equal("occupied", File.ReadAllText(Path.Combine(rootPath, "projects/demo/report.md")));
        Assert.Equal(result, service.AssignProjectFile(profile, "projects/demo", request));
        Assert.DoesNotContain(service.ListDirectory(profile, WorkspaceId, "projects/demo").Entries, e => e.Name.StartsWith(".openparrot"));
        Assert.Throws<OpenParrot.Connect.Services.WorkspaceAccessException>(() => service.PreviewFile(profile, WorkspaceId,
            "projects/demo/.openparrot-project-moves/" + request.OperationId + ".json"));
    }

    [Fact]
    public void ProjectAssignmentReconcilesTheMoveAfterAnInterruptedReceiptUpdate()
    {
        var profile = CreateProfile("readWrite");
        Directory.CreateDirectory(Path.Combine(rootPath, "projects/demo"));
        File.WriteAllText(Path.Combine(rootPath, "report.txt"), "source");
        var request = new ProjectSourceAssign("report.txt", Guid.NewGuid().ToString("N"));
        var result = service.AssignProjectFile(profile, "projects/demo", request);
        var receipt = "projects/demo/.openparrot-project-moves/" + request.OperationId + ".json";
        using var storage = new OpenParrot.Shared.Filesystem.RootedFileSystem().OpenRoot(rootPath);
        storage.WriteAllText(receipt, storage.ReadAllText(receipt).Replace("\"Completed\":true", "\"Completed\":false"), true);
        Assert.Equal(result, service.AssignProjectFile(profile, "projects/demo", request));
        Assert.Equal("source", File.ReadAllText(Path.Combine(rootPath, result.Path)));
    }

    [Fact]
    public void ProjectAssignmentLeavesDocumentsAlreadyInsideTheFolderInPlace()
    {
        var profile = CreateProfile("readWrite");
        Directory.CreateDirectory(Path.Combine(rootPath, "projects/demo/sub"));
        File.WriteAllText(Path.Combine(rootPath, "projects/demo/sub/report.md"), "source");
        var result = service.AssignProjectFile(profile, "projects/demo", new("projects/demo/sub/report.md", Guid.NewGuid().ToString("N")));
        Assert.Equal(result.PreviousPath, result.Path);
    }

    [Fact]
    public void ProjectAssignmentEnforcesBothSourceAndDestinationPermissions()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "projects/demo"));
        File.WriteAllText(Path.Combine(rootPath, "report.md"), "source");
        foreach (var profile in new[] { CreateProfile("readOnly"), CreateProfile("readWrite", ["projects/demo"]),
            CreateProfile("readWrite", deniedFolders: ["projects"]) })
        {
            var error = Assert.Throws<OpenParrot.Connect.Services.WorkspaceAccessException>(() =>
                service.AssignProjectFile(profile, "projects/demo", new("report.md", Guid.NewGuid().ToString("N"))));
            Assert.Equal(StatusCodes.Status403Forbidden, error.StatusCode);
            Assert.True(File.Exists(Path.Combine(rootPath, "report.md")));
        }
    }

    [Fact]
    public void ProjectAssignmentRejectsReusedOperationsAndSymlinkDestinations()
    {
        var profile = CreateProfile("readWrite");
        Directory.CreateDirectory(Path.Combine(rootPath, "projects/demo"));
        File.WriteAllText(Path.Combine(rootPath, "report.txt"), "source");
        File.WriteAllText(Path.Combine(rootPath, "other.txt"), "other");
        var operation = Guid.NewGuid().ToString("N");
        service.AssignProjectFile(profile, "projects/demo", new("report.txt", operation));
        Assert.Throws<OpenParrot.Connect.Services.WorkspaceAccessException>(() =>
            service.AssignProjectFile(profile, "projects/demo", new("other.txt", operation)));
        Directory.CreateSymbolicLink(Path.Combine(rootPath, "projects/linked"), Path.GetTempPath());
        Assert.Throws<OpenParrot.Connect.Services.WorkspaceAccessException>(() =>
            service.AssignProjectFile(profile, "projects/linked", new("other.txt", Guid.NewGuid().ToString("N"))));
        Assert.Equal("other", File.ReadAllText(Path.Combine(rootPath, "other.txt")));
    }

    [Theory]
    [InlineData("report.md", "# Markdown")]
    [InlineData("sub/report.txt", "Text")]
    [InlineData("sub/report.json", "{}")]
    [InlineData("projects/demo/report.md", "# Already scoped")]
    public void ProjectChatCreatesFilesWithinTheProject(string requested, string content)
    {
        var profile = CreateProfile("readWrite");
        Directory.CreateDirectory(Path.Combine(rootPath, "projects/demo"));
        var result = service.WriteTextFile(profile, WorkspaceId, requested, content, false, out var existed, "projects/demo");
        var expected = requested.StartsWith("projects/demo/") ? requested : "projects/demo/" + requested;
        Assert.False(existed);
        Assert.Equal(expected, result.Path);
        Assert.Equal(content, File.ReadAllText(Path.Combine(rootPath, expected)));
        Assert.False(File.Exists(Path.Combine(rootPath, "sub/report.txt")));
    }

    [Fact]
    public void ProjectChatKeepsExplicitExistingReplacementsAndScopesMissingOnes()
    {
        var profile = CreateProfile("readWrite");
        Directory.CreateDirectory(Path.Combine(rootPath, "projects/demo"));
        File.WriteAllText(Path.Combine(rootPath, "existing.txt"), "before");
        var existing = service.WriteTextFile(profile, WorkspaceId, "existing.txt", "after", true, out var existed, "projects/demo");
        Assert.True(existed);
        Assert.Equal("existing.txt", existing.Path);
        var created = service.WriteTextFile(profile, WorkspaceId, "missing.txt", "new", true, out existed, "projects/demo");
        Assert.False(existed);
        Assert.Equal("projects/demo/missing.txt", created.Path);
    }

    [Theory]
    [InlineData("../escape.md")]
    [InlineData("/absolute.md")]
    [InlineData("projects/other/report.md")]
    [InlineData(".obsidian/private.md")]
    public void ProjectChatRejectsInvalidOrOtherProjectDestinations(string path)
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "projects/demo"));
        Assert.Throws<OpenParrot.Connect.Services.WorkspaceAccessException>(() =>
            service.WriteTextFile(CreateProfile("readWrite"), WorkspaceId, path, "text", false, out _, "projects/demo"));
    }

    [Fact]
    public void ProjectChatRejectsFormerDrawingFilesEvenInAnExistingProject()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "projects/demo"));
        var error = Assert.Throws<OpenParrot.Connect.Services.WorkspaceAccessException>(() =>
            service.WriteTextFile(CreateProfile("readWrite"), WorkspaceId, "sketch.excalidraw", "{}", false, out _, "projects/demo"));
        Assert.Equal(400, error.StatusCode);
        Assert.False(File.Exists(Path.Combine(rootPath, "projects/demo/sketch.excalidraw")));
    }

    [Fact]
    public void ProjectChatCreatesSubfoldersAndCannotBypassDeniedParents()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "projects/demo"));
        var result = service.CreateFolder(CreateProfile("readWrite"), WorkspaceId, new("sub", "nested"), "projects/demo");
        Assert.Equal("projects/demo/sub/nested", result.Path);
        Assert.Throws<OpenParrot.Connect.Services.WorkspaceAccessException>(() => service.WriteTextFile(
            CreateProfile("readWrite", deniedFolders: ["projects/demo/private"]), WorkspaceId,
            "private/nested/report.md", "secret", false, out _, "projects/demo"));
        Assert.False(Directory.Exists(Path.Combine(rootPath, "projects/demo/private")));
    }
}
