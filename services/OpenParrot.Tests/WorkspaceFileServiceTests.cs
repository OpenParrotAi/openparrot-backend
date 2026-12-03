using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using OpenParrot.Connect.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Filesystem;
using Xunit;

namespace OpenParrot.Tests;

public sealed partial class WorkspaceFileServiceTests : IDisposable
{
    private const string WorkspaceId = "11111111-1111-4111-8111-111111111111";
    private readonly string storePath = Path.Combine(Path.GetTempPath(), $"openparrot-workspace-{Guid.NewGuid():N}");
    private readonly string rootPath;
    private readonly WorkspaceFileService service;

    public WorkspaceFileServiceTests()
    {
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("user-1"))).ToLowerInvariant();
        rootPath = Path.Combine(storePath, "users", $"user-{digest}", WorkspaceId);
        Directory.CreateDirectory(rootPath);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Workspaces:Root"] = storePath,
            ["OpenParrot:Workspaces:QuarantineRoot"] = Path.Combine(storePath, "quarantine")
        }).Build();
        service = new WorkspaceFileService(configuration, new OpenParrot.Shared.Filesystem.RootedFileSystem(), P2PolicyTestValues.CapacityPolicy());
    }

    [Fact]
    public void ProvisionWorkspace_ByExactIds_CreatesHashedUuidRootIdempotently()
    {
        const string userId = "  User-Staging  ";
        var workspaceId = Guid.Parse("22222222-2222-4222-8222-222222222222");
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("user-staging"))).ToLowerInvariant();
        var expected = Path.Combine(storePath, "users", $"user-{digest}", workspaceId.ToString("D"));

        service.ProvisionWorkspace(userId, workspaceId);
        service.ProvisionWorkspace(userId, workspaceId);

        Assert.True(Directory.Exists(expected));
    }

    [Fact]
    public void DeleteWorkspace_ByExactIds_RemovesOnlyTargetIdempotently()
    {
        const string userId = "user-staging";
        var targetId = Guid.Parse("22222222-2222-4222-8222-222222222222");
        var siblingId = Guid.Parse("33333333-3333-4333-8333-333333333333");
        service.ProvisionWorkspace(userId, targetId);
        service.ProvisionWorkspace(userId, siblingId);
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(userId))).ToLowerInvariant();
        var userRoot = Path.Combine(storePath, "users", $"user-{digest}");
        var stagingRoot = Path.Combine(userRoot, $".staging-{targetId:D}");
        Directory.CreateDirectory(stagingRoot);
        File.WriteAllText(Path.Combine(stagingRoot, "partial.md"), "delete me");

        service.DeleteWorkspace(userId, targetId);
        service.DeleteWorkspace(userId, targetId);

        Assert.False(Directory.Exists(Path.Combine(userRoot, targetId.ToString("D"))));
        Assert.False(Directory.Exists(stagingRoot));
        Assert.True(Directory.Exists(Path.Combine(userRoot, siblingId.ToString("D"))));
    }

    [Fact]
    public void ExactWorkspaceLifecycle_DoesNotReplaceOrDeleteAFileAtTheManagedRoot()
    {
        const string userId = "user-staging";
        var workspaceId = Guid.Parse("22222222-2222-4222-8222-222222222222");
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(userId))).ToLowerInvariant();
        var userRoot = Path.Combine(storePath, "users", $"user-{digest}");
        var workspacePath = Path.Combine(userRoot, workspaceId.ToString("D"));
        Directory.CreateDirectory(userRoot);
        File.WriteAllText(workspacePath, "preserve me");

        Assert.Throws<IOException>(() => service.ProvisionWorkspace(userId, workspaceId));
        Assert.Throws<IOException>(() => service.DeleteWorkspace(userId, workspaceId));
        Assert.Equal("preserve me", File.ReadAllText(workspacePath));
    }

    [Fact]
    public void EraseUserWorkspaces_FencesFutureProvisioning_WithHashedIdempotentTombstone()
    {
        const string userId = "  Erased.Person@example.test  ";
        var normalizedUserId = userId.Trim().Normalize().ToLowerInvariant();
        var workspaceId = Guid.Parse("22222222-2222-4222-8222-222222222222");
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(normalizedUserId))).ToLowerInvariant();
        var userRoot = Path.Combine(storePath, "users", $"user-{digest}");
        var workspacePath = Path.Combine(userRoot, workspaceId.ToString("D"));
        service.ProvisionWorkspace(userId, workspaceId);
        File.WriteAllText(Path.Combine(workspacePath, "note.md"), "delete me");

        service.EraseUserWorkspaces(userId);
        service.EraseUserWorkspaces(userId);

        Assert.False(Directory.Exists(userRoot));
        var marker = Assert.Single(Directory.EnumerateFiles(
            Path.Combine(storePath, ".openparrot-erasure-tombstones")));
        Assert.Equal($"user-{digest}.tombstone", Path.GetFileName(marker));
        Assert.DoesNotContain("Erased.Person", marker, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, File.ReadAllText(marker));

        var first = Assert.Throws<WorkspaceAccessException>(() => service.ProvisionWorkspace(userId, workspaceId));
        var second = Assert.Throws<WorkspaceAccessException>(() => service.ProvisionWorkspace(userId, workspaceId));
        Assert.Equal(StatusCodes.Status409Conflict, first.StatusCode);
        Assert.Equal(StatusCodes.Status409Conflict, second.StatusCode);
        Assert.False(Directory.Exists(workspacePath));
    }

    [Fact]
    public void ProvisionWorkspace_ConvergesFromDeterministicStagingDirectory()
    {
        const string userId = "user-staging-recovery";
        var workspaceId = Guid.Parse("66666666-6666-4666-8666-666666666666");
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(userId))).ToLowerInvariant();
        var userRoot = Path.Combine(storePath, "users", $"user-{digest}");
        var staging = Path.Combine(userRoot, $".staging-{workspaceId:D}");
        var final = Path.Combine(userRoot, workspaceId.ToString("D"));
        Directory.CreateDirectory(staging);

        service.ProvisionWorkspace(userId, workspaceId);
        service.ProvisionWorkspace(userId, workspaceId);

        Assert.True(Directory.Exists(final));
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public async Task ProvisionAndErasureRace_NeverLeavesPromotedWorkspaceBehindFence()
    {
        const string userId = "user-erasure-race";
        var workspaceId = Guid.Parse("77777777-7777-4777-8777-777777777777");
        using var start = new Barrier(2);

        var provision = Task.Run(() =>
        {
            start.SignalAndWait();
            try
            {
                service.ProvisionWorkspace(userId, workspaceId);
            }
            catch (Exception ex) when (ex is WorkspaceAccessException or RootedFileSystemException or IOException)
            {
                // Either operation may win; the durable postcondition is asserted below.
            }
        });
        var erase = Task.Run(() =>
        {
            start.SignalAndWait();
            service.EraseUserWorkspaces(userId);
        });

        await Task.WhenAll(provision, erase);

        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(userId))).ToLowerInvariant();
        Assert.True(File.Exists(Path.Combine(
            storePath,
            ".openparrot-erasure-tombstones",
            $"user-{digest}.tombstone")));
        Assert.False(Directory.Exists(Path.Combine(storePath, "users", $"user-{digest}")));
    }

    [Fact]
    public void EraseUserWorkspaces_FencesMoveFallbackAndQuarantineRestore()
    {
        const string userId = "user-stale-compensation";
        const string quarantinedWorkspaceId = "88888888-8888-4888-8888-888888888888";
        const string moveSourceWorkspaceId = "99999999-9999-4999-8999-999999999999";
        const string moveTargetWorkspaceId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(userId))).ToLowerInvariant();
        var userRoot = Path.Combine(storePath, "users", $"user-{digest}");
        var quarantinedProfile = CreateWorkspaceProfile(userId, quarantinedWorkspaceId);
        service.ProvisionWorkspace(quarantinedProfile);
        var quarantinePath = Assert.IsType<string>(service.QuarantineWorkspace(quarantinedProfile));

        service.EraseUserWorkspaces(userId);

        var recreatedSource = Path.Combine(userRoot, moveSourceWorkspaceId);
        Directory.CreateDirectory(recreatedSource);
        File.WriteAllText(Path.Combine(recreatedSource, "stale.md"), "must not survive");
        var moveError = Assert.Throws<WorkspaceAccessException>(() => service.MoveWorkspace(
            CreateWorkspaceProfile(userId, moveSourceWorkspaceId),
            CreateWorkspaceProfile(userId, moveTargetWorkspaceId)));
        var restoreError = Assert.Throws<WorkspaceAccessException>(() =>
            service.RestoreQuarantinedWorkspace(quarantinePath, quarantinedProfile));

        Assert.Equal(StatusCodes.Status409Conflict, moveError.StatusCode);
        Assert.Equal(StatusCodes.Status409Conflict, restoreError.StatusCode);
        Assert.False(Directory.Exists(recreatedSource));
        Assert.False(Directory.Exists(Path.Combine(userRoot, moveTargetWorkspaceId)));
        Assert.False(Directory.Exists(Path.Combine(userRoot, quarantinedWorkspaceId)));
        Assert.True(Directory.Exists(quarantinePath));
    }

    [Fact]
    public void MoveWorkspace_RejectsOwnershipChangesAndPreservesSource()
    {
        const string sourceUserId = "workspace-owner";
        const string targetUserId = "different-owner";
        const string sourceWorkspaceId = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
        const string targetWorkspaceId = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
        var sourceProfile = CreateWorkspaceProfile(sourceUserId, sourceWorkspaceId);
        service.ProvisionWorkspace(sourceProfile);
        var sourceDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(sourceUserId))).ToLowerInvariant();
        var targetDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(targetUserId))).ToLowerInvariant();
        var source = Path.Combine(storePath, "users", $"user-{sourceDigest}", sourceWorkspaceId);
        var target = Path.Combine(storePath, "users", $"user-{targetDigest}", targetWorkspaceId);
        File.WriteAllText(Path.Combine(source, "note.md"), "preserve me");

        var error = Assert.Throws<WorkspaceAccessException>(() => service.MoveWorkspace(
            sourceProfile,
            CreateWorkspaceProfile(targetUserId, targetWorkspaceId)));

        Assert.Equal(StatusCodes.Status400BadRequest, error.StatusCode);
        Assert.Equal("preserve me", File.ReadAllText(Path.Combine(source, "note.md")));
        Assert.False(Directory.Exists(target));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(".")]
    [InlineData("./")]
    public void ListDirectory_RootAliasesHideDeniedFolders(string? relativePath)
    {
        Directory.CreateDirectory(Path.Combine(rootPath, ".obsidian"));
        Directory.CreateDirectory(Path.Combine(rootPath, "private"));
        File.WriteAllText(Path.Combine(rootPath, "public.md"), "hello");

        var listing = service.ListDirectory(CreateProfile(deniedFolders: ["private"]), "vault", relativePath);

        Assert.Equal(string.Empty, listing.Path);
        Assert.Contains(listing.Entries, entry => entry.Path == "public.md");
        Assert.DoesNotContain(listing.Entries, entry => entry.Path == ".obsidian");
        Assert.DoesNotContain(listing.Entries, entry => entry.Path == "private");
    }

    [Fact]
    public void ListDirectory_HidesIndexFiles()
    {
        File.WriteAllText(Path.Combine(rootPath, "_index.md"), "- [[public]]");
        File.WriteAllText(Path.Combine(rootPath, "_master_index.md"), "master");
        File.WriteAllText(Path.Combine(rootPath, ".DS_Store"), "system");
        File.WriteAllText(Path.Combine(rootPath, "public.md"), "hello");

        var listing = service.ListDirectory(CreateProfile(), "vault", null);

        Assert.Contains(listing.Entries, entry => entry.Path == "public.md");
        Assert.DoesNotContain(listing.Entries, entry => entry.Path == "_index.md");
        Assert.DoesNotContain(listing.Entries, entry => entry.Path == "_master_index.md");
        Assert.DoesNotContain(listing.Entries, entry => entry.Path == ".DS_Store");
    }

    [Theory]
    [InlineData("./note.md")]
    [InlineData("folder/.")]
    [InlineData("../note.md")]
    [InlineData("/note.md")]
    [InlineData("C:/note.md")]
    public void PreviewFile_RejectsNonNormalizedPaths(string path)
    {
        File.WriteAllText(Path.Combine(rootPath, "note.md"), "hello");

        var ex = Assert.Throws<WorkspaceAccessException>(() => service.PreviewFile(CreateProfile(), "vault", path));

        Assert.Equal(StatusCodes.Status400BadRequest, ex.StatusCode);
    }

    [Fact]
    public async Task Search_ReturnsMatchingPreviewableFiles()
    {
        File.WriteAllText(Path.Combine(rootPath, "note.md"), "alpha\nbeta needle\ngamma");
        File.WriteAllBytes(Path.Combine(rootPath, "image.bin"), [0, 1, 2, 3]);

        var response = await service.SearchAsync(CreateProfile(), "vault", "needle", maxResults: 10);

        var result = Assert.Single(response.Results);
        Assert.Equal("note.md", result.Path);
        Assert.Equal(2, result.LineNumber);
        Assert.Contains("needle", result.Snippet, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Search_SkipsFormerDrawingContents()
    {
        File.WriteAllText(Path.Combine(rootPath, "diagram.excalidraw"), CreateCanvasJson("Launch needle map"));
        var response = await service.SearchAsync(CreateProfile(), "vault", "needle", maxResults: 10);
        Assert.Empty(response.Results);
    }

    [Fact]
    public async Task Search_SkipsIndexFiles()
    {
        File.WriteAllText(Path.Combine(rootPath, "_index.md"), "needle");
        File.WriteAllText(Path.Combine(rootPath, "_master_index.md"), "needle");
        File.WriteAllText(Path.Combine(rootPath, ".DS_Store"), "needle");
        File.WriteAllText(Path.Combine(rootPath, "note.md"), "needle");

        var response = await service.SearchAsync(CreateProfile(), "vault", "needle", maxResults: 10);

        var result = Assert.Single(response.Results);
        Assert.Equal("note.md", result.Path);
    }

    [Fact]
    public async Task Search_FindsContentInNestedFolders()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "projects", "alpha"));
        File.WriteAllText(Path.Combine(rootPath, "projects", "alpha", "plan.md"), "first line\nDeep Needle note");

        var response = await service.SearchAsync(CreateProfile(), "vault", "needle", maxResults: 10);

        var result = Assert.Single(response.Results);
        Assert.Equal("projects/alpha/plan.md", result.Path);
        Assert.Equal(2, result.LineNumber);
        Assert.Contains("Needle", result.Snippet);
    }

    [Fact]
    public async Task Search_RestrictsResultsToTheRequestedDirectory()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "projects", "active"));
        Directory.CreateDirectory(Path.Combine(rootPath, "projects", "archive"));
        File.WriteAllText(Path.Combine(rootPath, "projects", "active", "plan.md"), "needle");
        File.WriteAllText(Path.Combine(rootPath, "projects", "archive", "old-plan.md"), "needle");

        var response = await service.SearchAsync(CreateProfile(), "vault", "needle", maxResults: 10, path: "projects/active");

        var result = Assert.Single(response.Results);
        Assert.Equal("projects/active/plan.md", result.Path);
    }

    [Fact]
    public async Task Search_RejectsAFileAsTheSearchDirectory()
    {
        File.WriteAllText(Path.Combine(rootPath, "note.md"), "needle");

        var exception = await Assert.ThrowsAsync<WorkspaceAccessException>(
            () => service.SearchAsync(CreateProfile(), "vault", "needle", maxResults: 10, path: "note.md"));

        Assert.Equal(StatusCodes.Status400BadRequest, exception.StatusCode);
    }

    [Fact]
    public async Task Search_ReturnsRecursivePathMatches()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "projects", "alpha"));
        File.WriteAllText(Path.Combine(rootPath, "projects", "alpha", "roadmap.md"), "ordinary content");

        var response = await service.SearchAsync(CreateProfile(), "vault", "roadmap", maxResults: 10);

        var result = Assert.Single(response.Results);
        Assert.Equal("projects/alpha/roadmap.md", result.Path);
        Assert.Null(result.LineNumber);
        Assert.Equal("projects/alpha/roadmap.md", result.Snippet);
    }

    [Fact]
    public async Task Search_TreatsQueryAsLiteralText()
    {
        File.WriteAllText(Path.Combine(rootPath, "literal.md"), "Use a+b in the note");
        File.WriteAllText(Path.Combine(rootPath, "regex.md"), "Use aaab in the note");

        var response = await service.SearchAsync(CreateProfile(), "vault", "a+b", maxResults: 10);

        var result = Assert.Single(response.Results);
        Assert.Equal("literal.md", result.Path);
    }

    [Fact]
    public async Task Search_SkipsDeniedBinaryAndOversizedFiles()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "private"));
        File.WriteAllText(Path.Combine(rootPath, "private", "secret.md"), "needle");
        File.WriteAllBytes(Path.Combine(rootPath, "binary.txt"), [0, 1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(rootPath, "too-large.md"), new string('x', 1024 * 1024 + 1) + "needle");
        File.WriteAllText(Path.Combine(rootPath, "public.md"), "needle");

        var response = await service.SearchAsync(CreateProfile(deniedFolders: ["private"]), "vault", "needle", maxResults: 10);

        var result = Assert.Single(response.Results);
        Assert.Equal("public.md", result.Path);
    }

    [Fact]
    public void SaveFile_UpdatesExistingFile_WhenProfileIsReadWrite()
    {
        File.WriteAllText(Path.Combine(rootPath, "note.md"), "old");
        var profile = CreateProfile(accessMode: "readWrite");

        var preview = service.SaveFile(profile, "vault", new WorkspaceFileSaveRequest("note.md", "new text"));

        Assert.Equal("new text", File.ReadAllText(Path.Combine(rootPath, "note.md")));
        Assert.Equal("note.md", preview.Path);
        Assert.Equal("new text", preview.Text);
    }

    [Fact]
    public void SaveFile_RejectsInvalidJson()
    {
        File.WriteAllText(Path.Combine(rootPath, "settings.json"), "{}");

        var ex = Assert.Throws<WorkspaceAccessException>(() => service.SaveFile(
            CreateProfile(accessMode: "readWrite"),
            "vault",
            new WorkspaceFileSaveRequest("settings.json", "{ invalid")));

        Assert.Equal(StatusCodes.Status400BadRequest, ex.StatusCode);
        Assert.Equal("{}", File.ReadAllText(Path.Combine(rootPath, "settings.json")));
    }

    [Fact]
    public void CreateMarkdownFile_CreatesJsonAndTextDefaults()
    {
        var profile = CreateProfile(accessMode: "readWrite");

        var json = service.CreateMarkdownFile(profile, "vault", new WorkspaceFileCreateRequest("", "settings", Kind: "json"));
        var text = service.CreateMarkdownFile(profile, "vault", new WorkspaceFileCreateRequest("", "notes", Kind: "text"));

        Assert.Equal("settings.json", json.Path);
        Assert.Equal("{}", File.ReadAllText(Path.Combine(rootPath, "settings.json")));
        Assert.Equal("notes.txt", text.Path);
        Assert.Equal(string.Empty, File.ReadAllText(Path.Combine(rootPath, "notes.txt")));
    }

    [Fact]
    public void SaveFile_RejectsReadOnlyProfile()
    {
        File.WriteAllText(Path.Combine(rootPath, "note.md"), "old");

        var ex = Assert.Throws<WorkspaceAccessException>(() => service.SaveFile(
            CreateProfile(accessMode: "readOnly"),
            "vault",
            new WorkspaceFileSaveRequest("note.md", "new text")));

        Assert.Equal(StatusCodes.Status403Forbidden, ex.StatusCode);
        Assert.Equal("old", File.ReadAllText(Path.Combine(rootPath, "note.md")));
    }

    [Fact]
    public void SaveFile_RejectsDeniedFolder()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "private"));
        File.WriteAllText(Path.Combine(rootPath, "private", "note.md"), "old");

        var ex = Assert.Throws<WorkspaceAccessException>(() => service.SaveFile(
            CreateProfile(accessMode: "readWrite", deniedFolders: ["private"]),
            "vault",
            new WorkspaceFileSaveRequest("private/note.md", "new text")));

        Assert.Equal(StatusCodes.Status403Forbidden, ex.StatusCode);
    }

    [Fact]
    public void SaveFile_RejectsMissingFile()
    {
        var ex = Assert.Throws<WorkspaceAccessException>(() => service.SaveFile(
            CreateProfile(accessMode: "readWrite"),
            "vault",
            new WorkspaceFileSaveRequest("missing.md", "new text")));

        Assert.Equal(StatusCodes.Status404NotFound, ex.StatusCode);
    }

    [Theory]
    [InlineData("source.cs", "text/plain")]
    [InlineData("styles.css", "text/css")]
    [InlineData("data.csv", "text/csv")]
    [InlineData("page.html", "text/html")]
    [InlineData("config.json", "application/json")]
    [InlineData("note.md", "text/markdown")]
    [InlineData("note.markdown", "text/markdown")]
    [InlineData("readme.txt", "text/plain")]
    [InlineData("source.ts", "text/plain")]
    [InlineData("view.tsx", "text/plain")]
    [InlineData("source.js", "text/plain")]
    [InlineData("view.jsx", "text/plain")]
    [InlineData("document.xml", "text/xml")]
    [InlineData("config.yaml", "application/yaml")]
    [InlineData("config.yml", "application/yaml")]
    public void WriteTextFile_CreatesSupportedUtf8File(string path, string contentType)
    {
        var preview = service.WriteTextFile(
            CreateProfile(accessMode: "readWrite"),
            "vault",
            path,
            path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "{}" : "hello",
            overwrite: false,
            out var existed);

        Assert.False(existed);
        Assert.Equal(path, preview.Path);
        Assert.Equal(contentType, preview.ContentType);
        Assert.True(File.Exists(Path.Combine(rootPath, path)));
    }

    [Fact]
    public void WriteTextFile_CreatesMarkdownIndexEntry()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "Inbox"));

        var preview = service.WriteTextFile(
            CreateProfile(accessMode: "readWrite"),
            "vault",
            "Inbox/Daily Note.md",
            "# Daily",
            overwrite: false,
            out var existed);

        Assert.False(existed);
        Assert.Equal("Inbox/Daily Note.md", preview.Path);
        Assert.Contains("[[Daily Note]]", File.ReadAllText(Path.Combine(rootPath, "Inbox", "_index.md")));
    }

    [Fact]
    public void WriteTextFile_RequiresExplicitOverwrite()
    {
        File.WriteAllText(Path.Combine(rootPath, "data.csv"), "old");
        var profile = CreateProfile(accessMode: "readWrite");

        var conflict = Assert.Throws<WorkspaceAccessException>(() => service.WriteTextFile(
            profile,
            "vault",
            "data.csv",
            "new",
            overwrite: false,
            out _));
        var preview = service.WriteTextFile(profile, "vault", "data.csv", "new", overwrite: true, out var existed);

        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.True(existed);
        Assert.Equal("new", preview.Text);
        Assert.Equal("new", File.ReadAllText(Path.Combine(rootPath, "data.csv")));
    }

    [Theory]
    [InlineData("binary.bin")]
    [InlineData("no-extension")]
    public void WriteTextFile_RejectsUnsupportedFileType(string path)
    {
        var ex = Assert.Throws<WorkspaceAccessException>(() => service.WriteTextFile(
            CreateProfile(accessMode: "readWrite"),
            "vault",
            path,
            "content",
            overwrite: false,
            out _));

        Assert.Equal(StatusCodes.Status400BadRequest, ex.StatusCode);
        Assert.False(File.Exists(Path.Combine(rootPath, path)));
    }

    [Fact]
    public void WriteTextFile_RejectsInvalidJsonWithoutChangingExistingFile()
    {
        File.WriteAllText(Path.Combine(rootPath, "settings.json"), "{}");

        var ex = Assert.Throws<WorkspaceAccessException>(() => service.WriteTextFile(
            CreateProfile(accessMode: "readWrite"),
            "vault",
            "settings.json",
            "{ invalid",
            overwrite: true,
            out _));

        Assert.Equal(StatusCodes.Status400BadRequest, ex.StatusCode);
        Assert.Equal("{}", File.ReadAllText(Path.Combine(rootPath, "settings.json")));
    }

    [Fact]
    public void WriteTextFile_RejectsFormerDrawingType()
    {
        var error = Assert.Throws<WorkspaceAccessException>(() => service.WriteTextFile(
            CreateProfile(accessMode: "readWrite"), "vault", "diagram.excalidraw", "{}", false, out _));
        Assert.Equal(StatusCodes.Status400BadRequest, error.StatusCode);
        Assert.False(File.Exists(Path.Combine(rootPath, "diagram.excalidraw")));
    }

    [Fact]
    public void WriteTextFile_RejectsMissingParentAndDeniedOrTraversingPaths()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "Private"));
        var profile = CreateProfile(accessMode: "readWrite", deniedFolders: ["Private"]);

        var missing = Assert.Throws<WorkspaceAccessException>(() => service.WriteTextFile(profile, "vault", "Missing/file.txt", "x", false, out _));
        var denied = Assert.Throws<WorkspaceAccessException>(() => service.WriteTextFile(profile, "vault", "Private/file.txt", "x", false, out _));
        var traversal = Assert.Throws<WorkspaceAccessException>(() => service.WriteTextFile(profile, "vault", "../file.txt", "x", false, out _));

        Assert.Equal(StatusCodes.Status404NotFound, missing.StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, denied.StatusCode);
        Assert.Equal(StatusCodes.Status400BadRequest, traversal.StatusCode);
    }

    [Fact]
    public void WriteTextFile_RejectsReadOnlyProfile()
    {
        var ex = Assert.Throws<WorkspaceAccessException>(() => service.WriteTextFile(
            CreateProfile(accessMode: "readOnly"),
            "vault",
            "file.txt",
            "content",
            overwrite: false,
            out _));

        Assert.Equal(StatusCodes.Status403Forbidden, ex.StatusCode);
        Assert.False(File.Exists(Path.Combine(rootPath, "file.txt")));
    }

    [Fact]
    public void WriteTextFile_RejectsWriteBeyondWorkspaceQuota()
    {
        File.WriteAllText(Path.Combine(rootPath, "existing.txt"), "12345");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Workspaces:Root"] = storePath
        }).Build();
        var quotaService = new WorkspaceFileService(
            configuration,
            new OpenParrot.Shared.Filesystem.RootedFileSystem(),
            P2PolicyTestValues.CapacityPolicy(new Dictionary<string, string?>
            {
                ["OpenParrot:Limits:Storage:PerUserWorkspaceBytes"] = "5"
            }));

        var ex = Assert.Throws<WorkspaceAccessException>(() => quotaService.WriteTextFile(
            CreateProfile(accessMode: "readWrite"),
            "vault",
            "new.txt",
            "x",
            overwrite: false,
            out _));

        Assert.Equal(StatusCodes.Status507InsufficientStorage, ex.StatusCode);
        Assert.False(File.Exists(Path.Combine(rootPath, "new.txt")));
    }

    [Fact]
    public void CreateMarkdownFile_NormalizesNameAndUpdatesIndex()
    {
        var profile = CreateProfile(accessMode: "readWrite");

        var preview = service.CreateMarkdownFile(
            profile,
            "vault",
            new WorkspaceFileCreateRequest("", "Über Café Prozess.md", "# Custom"));

        Assert.Equal("ueber-cafe-prozess.md", preview.Path);
        Assert.True(File.Exists(Path.Combine(rootPath, "ueber-cafe-prozess.md")));
        Assert.Equal("# Custom", File.ReadAllText(Path.Combine(rootPath, "ueber-cafe-prozess.md")));
        Assert.Contains("- [[ueber-cafe-prozess]]", File.ReadAllText(Path.Combine(rootPath, "_index.md")));
    }

    [Fact]
    public void CreateMarkdownFile_RejectsDuplicateName()
    {
        File.WriteAllText(Path.Combine(rootPath, "my-note.md"), "existing");

        var ex = Assert.Throws<WorkspaceAccessException>(() => service.CreateMarkdownFile(
            CreateProfile(accessMode: "readWrite"),
            "vault",
            new WorkspaceFileCreateRequest("", "My Note", null)));

        Assert.Equal(StatusCodes.Status409Conflict, ex.StatusCode);
        Assert.Equal("existing", File.ReadAllText(Path.Combine(rootPath, "my-note.md")));
    }

    [Fact]
    public void CreateMarkdownFile_RespectsAllowedWriteFolders()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "notes"));
        Directory.CreateDirectory(Path.Combine(rootPath, "drafts"));
        var profile = CreateProfile(accessMode: "readWrite", allowedWriteFolders: ["notes"]);

        var created = service.CreateMarkdownFile(profile, "vault", new WorkspaceFileCreateRequest("notes", "Allowed", null));
        var ex = Assert.Throws<WorkspaceAccessException>(() => service.CreateMarkdownFile(
            profile,
            "vault",
            new WorkspaceFileCreateRequest("drafts", "Denied", null)));

        Assert.Equal("notes/allowed.md", created.Path);
        Assert.Equal(StatusCodes.Status403Forbidden, ex.StatusCode);
    }

    [Theory]
    [InlineData("excalidraw")]
    [InlineData("canvas")]
    [InlineData("EXCALIDRAW")]
    public void CreateMarkdownFile_RejectsRemovedDrawingKinds(string kind)
    {
        var error = Assert.Throws<WorkspaceAccessException>(() => service.CreateMarkdownFile(
            CreateProfile(accessMode: "readWrite"), "vault", new WorkspaceFileCreateRequest("", "diagram", null, kind)));
        Assert.Equal(StatusCodes.Status400BadRequest, error.StatusCode);
        Assert.False(File.Exists(Path.Combine(rootPath, "diagram.md")));
        Assert.False(File.Exists(Path.Combine(rootPath, "diagram.excalidraw")));
    }

    [Fact]
    public void SaveFile_RejectsInvalidExcalidrawJson()
    {
        File.WriteAllText(Path.Combine(rootPath, "diagram.excalidraw"), CreateCanvasJson("valid"));
        var profile = CreateProfile(accessMode: "readWrite");

        var ex = Assert.Throws<WorkspaceAccessException>(() => service.SaveFile(
            profile,
            "vault",
            new WorkspaceFileSaveRequest("diagram.excalidraw", "not json")));

        Assert.Equal(StatusCodes.Status400BadRequest, ex.StatusCode);
        Assert.Contains("valid", File.ReadAllText(Path.Combine(rootPath, "diagram.excalidraw")));
    }

    [Fact]
    public void CreateFolder_NormalizesNameAndRejectsDuplicate()
    {
        var profile = CreateProfile(accessMode: "readWrite");

        var folder = service.CreateFolder(profile, "vault", new WorkspaceFolderCreateRequest("", "Über Projekte"));
        var ex = Assert.Throws<WorkspaceAccessException>(() => service.CreateFolder(
            profile,
            "vault",
            new WorkspaceFolderCreateRequest("", "ueber-projekte")));

        Assert.Equal("ueber-projekte", folder.Path);
        Assert.Equal(WorkspaceEntryKind.Directory, folder.Kind);
        Assert.True(Directory.Exists(Path.Combine(rootPath, "ueber-projekte")));
        Assert.Equal(StatusCodes.Status409Conflict, ex.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProjectFolder_PublishesCanonicalPathAndRetriesWithoutOverwriting(bool parentExists)
    {
        const string projectId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var profile = CreateProfile(accessMode: "readWrite");
        if (parentExists) Directory.CreateDirectory(Path.Combine(rootPath, "projects"));
        var missing = service.ProjectFolder(profile, "projects/website-relaunch", projectId, true);
        Assert.Equal("missing", missing.Folder.Status);
        Assert.False(Directory.Exists(Path.Combine(rootPath, "projects", "website-relaunch")));
        var ready = service.ProjectFolder(profile, "projects/website-relaunch", projectId, true, provision: true);
        Assert.Equal(new ProjectFolderStatus("projects/website-relaunch", "ready"), ready.Folder);
        var note = Path.Combine(rootPath, "projects", "website-relaunch", "note.md");
        File.WriteAllText(note, "Keep this content");
        Assert.Equal(ready, service.ProjectFolder(profile, ready.Folder.FolderPath, projectId, true, provision: true));
        Assert.Equal("Keep this content", File.ReadAllText(note));
        Assert.Single(Directory.GetDirectories(Path.Combine(rootPath, "projects")));
        Assert.DoesNotContain(service.ListDirectory(profile, "vault", ready.Folder.FolderPath).Entries, e => e.Name.StartsWith('.'));
        Assert.Equal(403, Assert.Throws<WorkspaceAccessException>(() => service.PreviewFile(profile, "vault", ready.Folder.FolderPath + "/.openparrot-project")).StatusCode);
        Assert.Equal(403, Assert.Throws<WorkspaceAccessException>(() => service.DeleteEntry(profile, "vault", new WorkspaceEntryDeleteRequest(ready.Folder.FolderPath + "/.openparrot-project"))).StatusCode);
    }

    [Fact]
    public void ProjectFolder_DoesNotAdoptOccupiedOrOtherProjectDirectories()
    {
        var profile = CreateProfile(accessMode: "readWrite");
        Directory.CreateDirectory(Path.Combine(rootPath, "projects", "occupied"));
        File.WriteAllText(Path.Combine(rootPath, "projects", "occupied", "secret.md"), "Original");
        var occupied = service.ProjectFolder(profile, "projects/occupied", new string('a', 32), true, provision: true);
        Assert.True(occupied.Occupied);
        Assert.Equal("missing", occupied.Folder.Status);
        Assert.False(File.Exists(Path.Combine(rootPath, "projects", "occupied", ".openparrot-project")));
        service.ProjectFolder(profile, "projects/owned", new string('a', 32), true, provision: true);
        Assert.True(service.ProjectFolder(profile, "projects/owned", new string('b', 32), true, provision: true).Occupied);
    }

    [Fact]
    public async Task ProjectFolder_ConcurrentPreparationPublishesOneDirectory()
    {
        var profile = CreateProfile(accessMode: "readWrite");
        var replies = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            service.ProjectFolder(profile, "projects/concurrent", new string('a', 32), true, provision: true))));
        Assert.All(replies, reply => { Assert.Equal("ready", reply.Folder.Status); Assert.False(reply.Occupied); });
        Assert.Single(Directory.GetDirectories(Path.Combine(rootPath, "projects")));
    }

    [Fact]
    public void ProjectFolder_ReconcilesOwnedStagingButRejectsUnclaimedStagingContents()
    {
        var profile = CreateProfile(accessMode: "readWrite");
        var id = new string('a', 32);
        var staging = Path.Combine(rootPath, "projects", ".openparrot-project-" + id);
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "unrelated.md"), "Keep this file");
        Assert.Equal(409, Assert.Throws<WorkspaceAccessException>(() => service.ProjectFolder(profile, "projects/retry", id, true, true)).StatusCode);
        Assert.False(Directory.Exists(Path.Combine(rootPath, "projects", "retry")));
        Assert.Empty(service.ListDirectory(profile, "vault", "projects").Entries);
        File.Delete(Path.Combine(staging, "unrelated.md"));
        File.WriteAllText(Path.Combine(staging, ".openparrot-project"), id);
        Assert.Equal("ready", service.ProjectFolder(profile, "projects/retry", id, true, true).Folder.Status);
        Assert.False(Directory.Exists(staging));
    }

    [Theory]
    [InlineData("Projects")]
    [InlineData("projects")]
    public void ProjectFolder_KeepsLegacyPathAndRecreatesItExactly(string parent)
    {
        var profile = CreateProfile(accessMode: "readWrite");
        var id = new string('a', 32);
        var path = parent + "/" + id;
        Directory.CreateDirectory(Path.Combine(rootPath, parent, id));
        Assert.Equal("ready", service.ProjectFolder(profile, path, id, false).Folder.Status);
        Directory.Delete(Path.Combine(rootPath, parent), recursive: true);
        Assert.Equal("ready", service.ProjectFolder(profile, path, id, false, provision: true).Folder.Status);
        Assert.True(Directory.Exists(Path.Combine(rootPath, parent, id)));
    }

    [Fact]
    public void ProjectFolder_EnforcesPoliciesAndRejectsSymlinkEscapes()
    {
        var id = new string('a', 32);
        var readOnly = CreateProfile(accessMode: "readOnly");
        Assert.Equal(403, Assert.Throws<WorkspaceAccessException>(() => service.ProjectFolder(readOnly, "projects/new", id, true, true)).StatusCode);
        var denied = CreateProfile(accessMode: "readWrite") with { DeniedFolders = ["projects"] };
        Assert.Equal(403, Assert.Throws<WorkspaceAccessException>(() => service.ProjectFolder(denied, "projects/new", id, true)).StatusCode);
        var limited = CreateProfile(accessMode: "readWrite") with { AllowedWriteFolders = ["inbox"] };
        Assert.Equal(403, Assert.Throws<WorkspaceAccessException>(() => service.ProjectFolder(limited, "projects/new", id, true, true)).StatusCode);
        var profile = CreateProfile(accessMode: "readWrite");
        Assert.Equal(400, Assert.Throws<WorkspaceAccessException>(() => service.ProjectFolder(profile, "projects/../escape", id, true, true)).StatusCode);
        Directory.CreateSymbolicLink(Path.Combine(rootPath, "projects"), Path.GetTempPath());
        // macOS can report a rejected directory symlink as ENOTDIR (404), while
        // Linux openat2 reports a policy denial (403). Neither may follow it.
        Assert.Contains(Assert.Throws<WorkspaceAccessException>(() => service.ProjectFolder(profile, "projects/new", id, true, true)).StatusCode, new[] { 403, 404 });
    }

    [Fact]
    public void ListFolders_ReturnsRootAndNestedFolders()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "inbox"));
        Directory.CreateDirectory(Path.Combine(rootPath, "projects", "alpha"));
        File.WriteAllText(Path.Combine(rootPath, "note.md"), "content");

        var response = service.ListFolders(CreateProfile(), "vault", query: null, maxResults: 100);

        Assert.Equal("vault", response.WorkspaceId);
        Assert.Contains(response.Folders, entry => entry.Path == "" && entry.Name == "Root");
        Assert.Contains(response.Folders, entry => entry.Path == "inbox");
        Assert.Contains(response.Folders, entry => entry.Path == "projects");
        Assert.Contains(response.Folders, entry => entry.Path == "projects/alpha");
        Assert.DoesNotContain(response.Folders, entry => entry.Kind != WorkspaceEntryKind.Directory);
    }

    [Fact]
    public void ListFolders_FiltersByNameOrPathAndSkipsDeniedFolders()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, ".obsidian"));
        Directory.CreateDirectory(Path.Combine(rootPath, "private", "alpha"));
        Directory.CreateDirectory(Path.Combine(rootPath, "public", "alpha"));
        Directory.CreateDirectory(Path.Combine(rootPath, "projects", "beta"));

        var response = service.ListFolders(
            CreateProfile(deniedFolders: ["private"]),
            "vault",
            query: "alpha",
            maxResults: 100);

        Assert.Contains(response.Folders, entry => entry.Path == "");
        Assert.Contains(response.Folders, entry => entry.Path == "public/alpha");
        Assert.DoesNotContain(response.Folders, entry => entry.Path.StartsWith("private", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(response.Folders, entry => entry.Path.StartsWith(".obsidian", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(response.Folders, entry => entry.Path == "projects/beta");
    }

    [Fact]
    public void MoveEntry_MovesFileToNestedFolderAndRoot()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "inbox"));
        Directory.CreateDirectory(Path.Combine(rootPath, "projects", "alpha"));
        File.WriteAllText(Path.Combine(rootPath, "note.md"), "content");
        File.WriteAllText(Path.Combine(rootPath, "inbox", "second.md"), "second");
        var profile = CreateProfile(accessMode: "readWrite");

        var nested = service.MoveEntry(profile, "vault", new WorkspaceEntryMoveRequest("note.md", "projects/alpha"));
        var root = service.MoveEntry(profile, "vault", new WorkspaceEntryMoveRequest("inbox/second.md", ""));

        Assert.Equal("projects/alpha/note.md", nested.Path);
        Assert.True(File.Exists(Path.Combine(rootPath, "projects", "alpha", "note.md")));
        Assert.False(File.Exists(Path.Combine(rootPath, "note.md")));
        Assert.Equal("second.md", root.Path);
        Assert.True(File.Exists(Path.Combine(rootPath, "second.md")));
        Assert.False(File.Exists(Path.Combine(rootPath, "inbox", "second.md")));
    }

    [Fact]
    public void MoveEntry_UpdatesMarkdownIndexes()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "old"));
        Directory.CreateDirectory(Path.Combine(rootPath, "new"));
        File.WriteAllText(Path.Combine(rootPath, "old", "_index.md"), "- [[note]]" + Environment.NewLine);
        File.WriteAllText(Path.Combine(rootPath, "new", "_index.md"), "- [[existing]]" + Environment.NewLine);
        File.WriteAllText(Path.Combine(rootPath, "old", "note.md"), "content");

        service.MoveEntry(
            CreateProfile(accessMode: "readWrite"),
            "vault",
            new WorkspaceEntryMoveRequest("old/note.md", "new"));

        Assert.DoesNotContain("note", File.ReadAllText(Path.Combine(rootPath, "old", "_index.md")));
        var newIndex = File.ReadAllText(Path.Combine(rootPath, "new", "_index.md"));
        Assert.Contains("[[existing]]", newIndex);
        Assert.Contains("[[note]]", newIndex);
    }

    [Fact]
    public void MoveEntry_RejectsDuplicateDestinationAndFolders()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "source-folder"));
        Directory.CreateDirectory(Path.Combine(rootPath, "target"));
        File.WriteAllText(Path.Combine(rootPath, "note.md"), "content");
        File.WriteAllText(Path.Combine(rootPath, "target", "note.md"), "existing");
        var profile = CreateProfile(accessMode: "readWrite");

        var duplicate = Assert.Throws<WorkspaceAccessException>(() => service.MoveEntry(
            profile,
            "vault",
            new WorkspaceEntryMoveRequest("note.md", "target")));
        var folderMove = Assert.Throws<WorkspaceAccessException>(() => service.MoveEntry(
            profile,
            "vault",
            new WorkspaceEntryMoveRequest("source-folder", "target")));

        Assert.Equal(StatusCodes.Status409Conflict, duplicate.StatusCode);
        Assert.Equal(StatusCodes.Status400BadRequest, folderMove.StatusCode);
    }

    [Fact]
    public void MoveEntry_RejectsReadOnlyAndWritePolicyViolations()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "notes"));
        Directory.CreateDirectory(Path.Combine(rootPath, "drafts"));
        File.WriteAllText(Path.Combine(rootPath, "notes", "note.md"), "content");

        var readOnly = Assert.Throws<WorkspaceAccessException>(() => service.MoveEntry(
            CreateProfile(accessMode: "readOnly"),
            "vault",
            new WorkspaceEntryMoveRequest("notes/note.md", "drafts")));
        var outsideAllowedFolder = Assert.Throws<WorkspaceAccessException>(() => service.MoveEntry(
            CreateProfile(accessMode: "readWrite", allowedWriteFolders: ["notes"]),
            "vault",
            new WorkspaceEntryMoveRequest("notes/note.md", "drafts")));

        Assert.Equal(StatusCodes.Status403Forbidden, readOnly.StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, outsideAllowedFolder.StatusCode);
        Assert.True(File.Exists(Path.Combine(rootPath, "notes", "note.md")));
    }

    [Fact]
    public void RenameEntry_RenamesFileAndUpdatesIndex()
    {
        File.WriteAllText(Path.Combine(rootPath, "_index.md"), "- [[old-note]]" + Environment.NewLine);
        File.WriteAllText(Path.Combine(rootPath, "old-note.md"), "content");
        var profile = CreateProfile(accessMode: "readWrite");

        var renamed = service.RenameEntry(profile, "vault", new WorkspaceEntryRenameRequest("old-note.md", "Neue Notiz.md"));

        Assert.Equal("neue-notiz.md", renamed.Path);
        Assert.False(File.Exists(Path.Combine(rootPath, "old-note.md")));
        Assert.True(File.Exists(Path.Combine(rootPath, "neue-notiz.md")));
        var index = File.ReadAllText(Path.Combine(rootPath, "_index.md"));
        Assert.DoesNotContain("old-note", index);
        Assert.Contains("[[neue-notiz]]", index);
    }

    [Fact]
    public void RenameEntry_RenamesFolderAndRejectsRootRename()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "old-folder"));
        var profile = CreateProfile(accessMode: "readWrite");

        var renamed = service.RenameEntry(profile, "vault", new WorkspaceEntryRenameRequest("old-folder", "New Folder"));
        var ex = Assert.Throws<WorkspaceAccessException>(() => service.RenameEntry(
            profile,
            "vault",
            new WorkspaceEntryRenameRequest("", "root")));

        Assert.Equal("new-folder", renamed.Path);
        Assert.True(Directory.Exists(Path.Combine(rootPath, "new-folder")));
        Assert.Equal(StatusCodes.Status400BadRequest, ex.StatusCode);
    }

    [Fact]
    public void DeleteEntry_DeletesFileAndRemovesIndexReference()
    {
        File.WriteAllText(Path.Combine(rootPath, "_index.md"), "- [[note]]" + Environment.NewLine);
        File.WriteAllText(Path.Combine(rootPath, "note.md"), "content");

        service.DeleteEntry(CreateProfile(accessMode: "readWrite"), "vault", new WorkspaceEntryDeleteRequest("note.md"));

        Assert.False(File.Exists(Path.Combine(rootPath, "note.md")));
        Assert.DoesNotContain("note", File.ReadAllText(Path.Combine(rootPath, "_index.md")));
    }

    [Fact]
    public void DeleteEntry_RequiresRecursiveForNonEmptyFolderAndRejectsRootDelete()
    {
        Directory.CreateDirectory(Path.Combine(rootPath, "folder"));
        File.WriteAllText(Path.Combine(rootPath, "folder", "note.md"), "content");
        var profile = CreateProfile(accessMode: "readWrite");

        var nonRecursive = Assert.Throws<WorkspaceAccessException>(() => service.DeleteEntry(
            profile,
            "vault",
            new WorkspaceEntryDeleteRequest("folder")));
        service.DeleteEntry(profile, "vault", new WorkspaceEntryDeleteRequest("folder", Recursive: true));
        var rootDelete = Assert.Throws<WorkspaceAccessException>(() => service.DeleteEntry(
            profile,
            "vault",
            new WorkspaceEntryDeleteRequest("", Recursive: true)));

        Assert.Equal(StatusCodes.Status400BadRequest, nonRecursive.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(rootPath, "folder")));
        Assert.Equal(StatusCodes.Status400BadRequest, rootDelete.StatusCode);
    }

    [Fact]
    public void ImportMarkdownFile_WritesContentAndUpdatesIndex()
    {
        var profile = CreateProfile(accessMode: "readWrite");

        var preview = service.ImportMarkdownFile(
            profile,
            "vault",
            new WorkspaceMarkdownImportRequest("", "Märchen Import.markdown", "# Imported"));

        Assert.Equal("maerchen-import.md", preview.Path);
        Assert.Equal("# Imported", File.ReadAllText(Path.Combine(rootPath, "maerchen-import.md")));
        Assert.Contains("[[maerchen-import]]", File.ReadAllText(Path.Combine(rootPath, "_index.md")));
    }

    [Fact]
    public void ImportMarkdownFile_RejectsNonMarkdownAndDuplicate()
    {
        File.WriteAllText(Path.Combine(rootPath, "note.md"), "existing");
        var profile = CreateProfile(accessMode: "readWrite");

        var nonMarkdown = Assert.Throws<WorkspaceAccessException>(() => service.ImportMarkdownFile(
            profile,
            "vault",
            new WorkspaceMarkdownImportRequest("", "note.txt", "content")));
        var duplicate = Assert.Throws<WorkspaceAccessException>(() => service.ImportMarkdownFile(
            profile,
            "vault",
            new WorkspaceMarkdownImportRequest("", "note.md", "content")));

        Assert.Equal(StatusCodes.Status400BadRequest, nonMarkdown.StatusCode);
        Assert.Equal(StatusCodes.Status409Conflict, duplicate.StatusCode);
    }

    [Fact]
    public void ProbeWorkspace_ReportsMissingManagedRootWithoutLeakingAPath()
    {
        Directory.Delete(rootPath, recursive: true);

        var result = service.ProbeWorkspace(CreateProfile());

        Assert.True(result.Reachable);
        Assert.False(result.Exists);
        Assert.False(result.IsDirectory);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task SaveFile_ProjectNoteVersionPreventsConcurrentOverwrite()
    {
        File.WriteAllText(Path.Combine(rootPath, "decision.md"), "Original decision");
        var profile = CreateProfile(accessMode: "readWrite");
        var version = service.PreviewFile(profile, WorkspaceId, "decision.md").Version;
        Assert.Equal(ProjectText.Hash("Original decision"), version);
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => Task.Run(() =>
        {
            try { return service.SaveFile(profile, i == 0 ? WorkspaceId : "vault", new("decision.md", "Edit " + i, version)).Version is not null; }
            catch (WorkspaceAccessException ex) when (ex.StatusCode == 409) { return false; }
        })));
        Assert.Single(outcomes, x => x);
        Assert.Single(outcomes, x => !x);
    }

    public void Dispose()
    {
        if (Directory.Exists(storePath))
        {
            Directory.Delete(storePath, recursive: true);
        }
    }

    private UserVaultProfile CreateProfile(string accessMode = "readOnly", IReadOnlyList<string>? allowedWriteFolders = null, IReadOnlyList<string>? deniedFolders = null)
        => new(
            UserId: "user-1",
            WorkspaceId: WorkspaceId,
            DisplayName: "Test Workspace",
            IsRuntimePersonalVault: true,
            Enabled: true,
            AccessMode: accessMode,
            InstructionsMarkdown: string.Empty,
            DefaultInboxFolder: null,
            TemplatesFolder: null,
            AllowedWriteFolders: allowedWriteFolders,
            DeniedFolders: deniedFolders,
            LinkStyle: "wikilink",
            ConflictPolicy: "append",
            UpdatedAt: DateTimeOffset.UtcNow);

    private static UserWorkspaceProfile CreateWorkspaceProfile(string userId, string workspaceId)
        => new(
            UserId: userId,
            WorkspaceId: workspaceId,
            DisplayName: "Test Workspace",
            IsRuntimePersonalVault: true,
            Enabled: true,
            AccessMode: "readWrite",
            InstructionsMarkdown: string.Empty,
            DefaultInboxFolder: null,
            TemplatesFolder: null,
            AllowedWriteFolders: null,
            DeniedFolders: null,
            LinkStyle: "wikilink",
            ConflictPolicy: "append",
            UpdatedAt: DateTimeOffset.UtcNow);

    private static string CreateCanvasJson(string text, string? deletedText = null)
    {
        var elements = new List<Dictionary<string, object?>>
        {
            new()
            {
                ["id"] = "text-1",
                ["type"] = "text",
                ["isDeleted"] = false,
                ["text"] = text,
                ["rawText"] = text,
                ["link"] = $"https://example.com/{text.Replace(" ", "-", StringComparison.Ordinal)}"
            }
        };

        if (deletedText is not null)
        {
            elements.Add(new Dictionary<string, object?>
            {
                ["id"] = "text-2",
                ["type"] = "text",
                ["isDeleted"] = true,
                ["text"] = deletedText,
                ["rawText"] = deletedText
            });
        }

        return System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "excalidraw",
            version = 2,
            source = "https://openparrot.ai",
            elements,
            appState = new { name = "Canvas" },
            files = new Dictionary<string, object>()
        });
    }
}
