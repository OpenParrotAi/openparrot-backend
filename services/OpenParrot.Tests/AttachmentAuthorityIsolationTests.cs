using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Shared.Attachments;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

public sealed class AttachmentAuthorityIsolationTests
{
    [Fact]
    public async Task ConnectPruner_PaginatesBothOwnersAndDeletesOnlyUnreferencedFiles()
    {
        var root = CreateRoot(out var routeReference, out var sessionReference, out var orphan);
        try
        {
            var handler = new StubHandler(request =>
            {
                var cursor = QueryValue(request.RequestUri!, "cursor");
                if (request.RequestUri!.Host == "route.test")
                {
                    return Page(cursor is null
                        ? new AttachmentReferencePage([Relative(root, routeReference)], "next")
                        : new AttachmentReferencePage([], null));
                }
                return Page(new AttachmentReferencePage([Relative(root, sessionReference)], null));
            });
            var pruner = CreatePruner(root, handler);

            var deleted = await pruner.DeleteExpiredUnreferencedFilesAsync(DateTimeOffset.UtcNow.AddDays(-1), CancellationToken.None);

            Assert.Equal(1, deleted);
            Assert.True(File.Exists(routeReference));
            Assert.True(File.Exists(sessionReference));
            Assert.False(File.Exists(orphan));
            Assert.Equal(3, handler.CallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectPruner_RetainsEverythingWhenAnOwnerIsUnavailableOrInvalid(bool invalidPayload)
    {
        var root = CreateRoot(out _, out _, out var orphan);
        try
        {
            var handler = new StubHandler(request => request.RequestUri!.Host == "route.test"
                ? Page(new AttachmentReferencePage([], null))
                : invalidPayload
                    ? Page(new AttachmentReferencePage(["../outside"], null))
                    : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var pruner = CreatePruner(root, handler);

            var deleted = await pruner.DeleteExpiredUnreferencedFilesAsync(DateTimeOffset.UtcNow.AddDays(-1), CancellationToken.None);

            Assert.Equal(0, deleted);
            Assert.True(File.Exists(orphan));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReferenceCodec_ReturnsRootRelativeDistinctPaginatedKeys()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-reference-codec-{Guid.NewGuid():N}");
        var inside = Path.Combine(root, "agent", "file.bin");
        var json = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new { storagePath = inside },
            new { storagePath = Path.Combine(root, "other.bin") },
            new { storagePath = Path.Combine(Path.GetTempPath(), "outside.bin") }
        });

        var keys = AttachmentReferenceCodec.ExtractStorageKeys(json, root);
        var first = AttachmentReferenceCodec.Page(keys, null, 1);
        var second = AttachmentReferenceCodec.Page(keys, first.NextCursor, 1);

        Assert.Equal(["agent/file.bin"], first.StorageKeys);
        Assert.Equal(["other.bin"], second.StorageKeys);
        Assert.Null(second.NextCursor);
    }

    [Fact]
    public async Task UserErasure_DeletesCapturedFilesImmediately_ButPreservesSharedReferences()
    {
        var root = CreateRoot(out var shared, out _, out var privateFile);
        try
        {
            var handler = new StubHandler(request => Page(new AttachmentReferencePage([Relative(root, shared)], null)));
            var pruner = CreatePruner(root, handler);
            await pruner.EraseUserFilesAsync(new UserAttachmentErasureRequest("user", [Relative(root, shared), Relative(root, privateFile)]), CancellationToken.None);
            Assert.True(File.Exists(shared));
            Assert.False(File.Exists(privateFile));
            var marker = Path.Combine(root, ".erasure-tombstones", OpenParrot.Shared.Data.UserErasureFence.Hash("user"));
            Assert.True(File.Exists(marker));
            await pruner.DeleteExpiredUnreferencedFilesAsync(DateTimeOffset.UtcNow.AddDays(1), CancellationToken.None);
            Assert.True(File.Exists(marker));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("../outside.bin")]
    [InlineData("/tmp/outside.bin")]
    [InlineData(".erasure-tombstones/keep")]
    public async Task UserErasure_RejectsUnsafeKeys(string key)
    {
        var root = CreateRoot(out _, out _, out _);
        try
        {
            var pruner = CreatePruner(root, new StubHandler(_ => Page(new AttachmentReferencePage([], null))));
            await Assert.ThrowsAsync<InvalidOperationException>(() => pruner.EraseUserFilesAsync(new UserAttachmentErasureRequest("user", [key]), CancellationToken.None));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task UserErasure_RejectsSymlinks_AndBlocksFutureUploads()
    {
        var root = CreateRoot(out _, out _, out _);
        var outside = Path.Combine(Path.GetTempPath(), $"openparrot-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        var target = Path.Combine(outside, "keep.bin");
        File.WriteAllText(target, "keep");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(root, "link"), outside);
            var pruner = CreatePruner(root, new StubHandler(_ => Page(new AttachmentReferencePage([], null))));
            await Assert.ThrowsAsync<InvalidOperationException>(() => pruner.EraseUserFilesAsync(new UserAttachmentErasureRequest("user", ["link/keep.bin"]), CancellationToken.None));
            Assert.Equal("keep", File.ReadAllText(target));
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenParrot:Attachments:RootPath"] = root }).Build();
            var policy = P2PolicyTestValues.CapacityPolicy();
            var store = new OpenParrot.Connect.Services.AttachmentFileStore(config, policy);
            var attachment = new MessageAttachment("file", AttachmentKind.Binary, "application/octet-stream", Base64Data: "YQ==", FileName: "file.bin", SizeBytes: 1);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.PersistAsync("agent", attachment, CancellationToken.None, "user"));
            var disabled = new OpenParrot.Connect.Services.AttachmentFileStore(config, policy, new TestUserLifecycle(false));
            await Assert.ThrowsAsync<InvalidOperationException>(() => disabled.PersistAsync("agent", attachment, CancellationToken.None, "disabled-user"));
            Assert.False(Directory.Exists(Path.Combine(root, ".users")));
        }
        finally { Directory.Delete(root, true); Directory.Delete(outside, true); }
    }

    [Fact]
    public async Task PersonalAgentErasure_RemovesExternalSenderOrphans_AndPreventsNewUploads()
    {
        var root = CreateRoot(out _, out _, out _);
        try
        {
            var file = WriteOld(root, $".users/{OpenParrot.Shared.Data.UserErasureFence.Hash("external@example.test")}/private-agent/upload.bin");
            var keep = WriteOld(root, $".users/{OpenParrot.Shared.Data.UserErasureFence.Hash("other-user")}/shared-agent/keep.bin");
            var pruner = CreatePruner(root, new StubHandler(_ => Page(new AttachmentReferencePage([], null))));
            await pruner.EraseUserFilesAsync(new UserAttachmentErasureRequest("owner", []) { OwnedAgentIds = ["private-agent"] }, CancellationToken.None);
            Assert.False(File.Exists(file)); Assert.True(File.Exists(keep));
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenParrot:Attachments:RootPath"] = root }).Build();
            var store = new OpenParrot.Connect.Services.AttachmentFileStore(config, P2PolicyTestValues.CapacityPolicy());
            var attachment = new MessageAttachment("id", AttachmentKind.Binary, "application/octet-stream", "YQ==");
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.PersistAsync("private-agent", attachment, CancellationToken.None, "late@example.test"));
        }
        finally { Directory.Delete(root, true); }
    }

    private static AttachmentRetentionPruner CreatePruner(string root, HttpMessageHandler handler)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Attachments:RootPath"] = root,
            ["OpenParrot:RouteBaseUrl"] = "https://route.test",
            ["OpenParrot:SessionBaseUrl"] = "https://session.test"
        }).Build();
        return new AttachmentRetentionPruner(
            config,
            new StubFactory(new HttpClient(handler)),
            NullLogger<AttachmentRetentionPruner>.Instance);
    }

    private static string CreateRoot(out string routeReference, out string sessionReference, out string orphan)
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-attachment-authority-{Guid.NewGuid():N}");
        routeReference = WriteOld(root, "route/ref.bin");
        sessionReference = WriteOld(root, "session/ref.bin");
        orphan = WriteOld(root, "orphan.bin");
        return root;
    }

    private static string WriteOld(string root, string key)
    {
        var path = Path.Combine(root, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "payload");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        return path;
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
    private static HttpResponseMessage Page(AttachmentReferencePage page) => new(HttpStatusCode.OK) { Content = JsonContent.Create(page) };

    private static string? QueryValue(Uri uri, string name)
    {
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (Uri.UnescapeDataString(parts[0]) == name) return parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
        }
        return null;
    }

    private sealed class StubFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(response(request));
        }
    }
}
