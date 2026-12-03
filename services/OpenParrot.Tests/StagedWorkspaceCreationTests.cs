using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Connect.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

public sealed class StagedWorkspaceCreationTests
{
    private static readonly UserWorkspaceCreateRequest Request = new(
        "Project Vault",
        Enabled: true,
        IsRuntimePersonalVault: false,
        AccessMode: "readWrite",
        InstructionsMarkdown: "Keep project notes.",
        AllowedWriteFolders: ["Notes"],
        DeniedFolders: ["Private"],
        LinkStyle: "wikilink",
        ConflictPolicy: "append");

    private static readonly UserVaultProfileUpsert VaultRequest = new(
        Enabled: true,
        AccessMode: "readWrite",
        InstructionsMarkdown: "Keep personal notes.",
        AllowedWriteFolders: ["Notes"],
        DeniedFolders: ["Private"],
        LinkStyle: "wikilink",
        ConflictPolicy: "append");

    [Fact]
    public async Task Create_StagesGeneratedUuidBeforeExactSettingsPublish()
    {
        var factory = new ScriptedHttpClientFactory((request, _) => Task.FromResult(
            request.RequestUri!.Host == "workspace"
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : JsonResponse(HttpStatusCode.OK, ProfileFor(request))));
        var gateway = CreateGateway(factory);

        var profile = await gateway.CreateUserWorkspaceProfileAsync("user-1", Request, CancellationToken.None);

        var calls = factory.Requests.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal(HttpMethod.Put, calls[0].Method);
        Assert.Equal("workspace", calls[0].Host);
        Assert.EndsWith("/staging", calls[0].Path, StringComparison.Ordinal);
        Assert.Equal(HttpMethod.Put, calls[1].Method);
        Assert.Equal("settings", calls[1].Host);
        Assert.EndsWith("/staged", calls[1].Path, StringComparison.Ordinal);
        Assert.Equal(WorkspaceIdFromPath(calls[0].Path), WorkspaceIdFromPath(calls[1].Path));
        Assert.Equal(profile.WorkspaceId, WorkspaceIdFromPath(calls[1].Path));
        Assert.Contains("Project Vault", calls[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_DeletesStagingAfterConclusivePublishRejection()
    {
        var factory = new ScriptedHttpClientFactory((request, _) => Task.FromResult(
            request.RequestUri!.Host == "settings"
                ? JsonResponse(HttpStatusCode.Conflict, new { error = "duplicate workspace" })
                : new HttpResponseMessage(HttpStatusCode.NoContent)));
        var gateway = CreateGateway(factory);

        await Assert.ThrowsAsync<AgentConfigurationConflictException>(() =>
            gateway.CreateUserWorkspaceProfileAsync("user-1", Request, CancellationToken.None));

        var calls = factory.Requests.ToArray();
        Assert.Equal([HttpMethod.Put, HttpMethod.Put, HttpMethod.Delete], calls.Select(call => call.Method));
        Assert.EndsWith("/staging", calls[0].Path, StringComparison.Ordinal);
        Assert.EndsWith("/staged", calls[1].Path, StringComparison.Ordinal);
        Assert.EndsWith("/staging", calls[2].Path, StringComparison.Ordinal);
        Assert.Equal(WorkspaceIdFromPath(calls[0].Path), WorkspaceIdFromPath(calls[2].Path));
    }

    [Fact]
    public async Task Create_RetriesSameExactPublishAfterResponseLossWithoutCleanup()
    {
        var settingsAttempts = 0;
        var factory = new ScriptedHttpClientFactory((request, _) =>
        {
            if (request.RequestUri!.Host == "workspace")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            if (Interlocked.Increment(ref settingsAttempts) == 1)
            {
                throw new HttpRequestException("response lost");
            }
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, ProfileFor(request)));
        });
        var gateway = CreateGateway(factory);

        var profile = await gateway.CreateUserWorkspaceProfileAsync("user-1", Request, CancellationToken.None);

        var calls = factory.Requests.ToArray();
        Assert.Equal(3, calls.Length);
        Assert.Equal(calls[1].Path, calls[2].Path);
        Assert.Equal(profile.WorkspaceId, WorkspaceIdFromPath(calls[1].Path));
        Assert.DoesNotContain(calls, call => call.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task Create_TreatsServerErrorsAsAmbiguousAndRecoversByExactProbe()
    {
        var factory = new ScriptedHttpClientFactory((request, _) =>
        {
            if (request.RequestUri!.Host == "workspace")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            return Task.FromResult(request.Method == HttpMethod.Put
                ? JsonResponse(HttpStatusCode.InternalServerError, new { error = "response failed after commit" })
                : JsonResponse(HttpStatusCode.OK, ProfileFor(request)));
        });
        var gateway = CreateGateway(factory);

        var profile = await gateway.CreateUserWorkspaceProfileAsync("user-1", Request, CancellationToken.None);

        var calls = factory.Requests.ToArray();
        Assert.Equal(4, calls.Length);
        Assert.Equal([HttpMethod.Put, HttpMethod.Put, HttpMethod.Put, HttpMethod.Get], calls.Select(call => call.Method));
        Assert.All(calls.Skip(1), call => Assert.Equal(profile.WorkspaceId, WorkspaceIdFromPath(call.Path)));
        Assert.DoesNotContain(calls, call => call.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task Create_AmbiguousPublishThenRecovery404_RetainsStaging()
    {
        var factory = new ScriptedHttpClientFactory((request, _) =>
        {
            if (request.RequestUri!.Host == "workspace")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            if (request.Method == HttpMethod.Put)
            {
                throw new HttpRequestException("response lost after request delivery");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var gateway = CreateGateway(factory);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            gateway.CreateUserWorkspaceProfileAsync("user-1", Request, CancellationToken.None));

        Assert.Equal("response lost after request delivery", failure.Message);
        var calls = factory.Requests.ToArray();
        Assert.Equal([HttpMethod.Put, HttpMethod.Put, HttpMethod.Put, HttpMethod.Get], calls.Select(call => call.Method));
        Assert.DoesNotContain(calls, call => call.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task Create_AmbiguousPublishThenConflict_RetainsStaging()
    {
        var settingsWrites = 0;
        var factory = new ScriptedHttpClientFactory((request, _) =>
        {
            if (request.RequestUri!.Host == "workspace")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            if (Interlocked.Increment(ref settingsWrites) == 1)
            {
                throw new HttpRequestException("first response lost");
            }
            return Task.FromResult(JsonResponse(HttpStatusCode.Conflict, new { error = "conflict" }));
        });
        var gateway = CreateGateway(factory);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            gateway.CreateUserWorkspaceProfileAsync("user-1", Request, CancellationToken.None));

        Assert.Equal("first response lost", failure.Message);
        var calls = factory.Requests.ToArray();
        Assert.Equal([HttpMethod.Put, HttpMethod.Put, HttpMethod.Put], calls.Select(call => call.Method));
        Assert.DoesNotContain(calls, call => call.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task LegacyVaultUpsert_WhenMissing_StagesBeforeExactPublish()
    {
        var factory = new ScriptedHttpClientFactory((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/vault", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            if (request.RequestUri.Host == "workspace")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, PersonalVaultProfileFor(request)));
        });
        var gateway = CreateGateway(factory);

        var profile = await gateway.UpsertUserVaultProfileAsync("user-1", VaultRequest, CancellationToken.None);

        var calls = factory.Requests.ToArray();
        Assert.Equal(3, calls.Length);
        Assert.Equal([HttpMethod.Get, HttpMethod.Put, HttpMethod.Put], calls.Select(call => call.Method));
        Assert.EndsWith("/vault", calls[0].Path, StringComparison.Ordinal);
        Assert.Equal("workspace", calls[1].Host);
        Assert.EndsWith("/staging", calls[1].Path, StringComparison.Ordinal);
        Assert.EndsWith("/staged", calls[2].Path, StringComparison.Ordinal);
        Assert.Equal(WorkspaceIdFromPath(calls[1].Path), WorkspaceIdFromPath(calls[2].Path));
        Assert.Equal(profile.WorkspaceId, WorkspaceIdFromPath(calls[2].Path));
        Assert.Equal("Personal Vault", profile.DisplayName);
        Assert.Contains("Personal Vault", calls[2].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LegacyVaultUpsert_WhenPresent_PreservesExistingUpdateRoute()
    {
        const string existingId = "c65466ea-c10c-4044-9abc-590959d5d2ec";
        var factory = new ScriptedHttpClientFactory((request, _) => Task.FromResult(
            JsonResponse(HttpStatusCode.OK, VaultProfile(existingId))));
        var gateway = CreateGateway(factory);

        var profile = await gateway.UpsertUserVaultProfileAsync("user-1", VaultRequest, CancellationToken.None);

        var calls = factory.Requests.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal([HttpMethod.Get, HttpMethod.Put], calls.Select(call => call.Method));
        Assert.EndsWith("/vault", calls[0].Path, StringComparison.Ordinal);
        Assert.EndsWith($"/workspaces/{existingId}", calls[1].Path, StringComparison.Ordinal);
        Assert.DoesNotContain(calls, call => call.Method == HttpMethod.Put && call.Path.EndsWith("/vault", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, call => call.Host == "workspace");
        Assert.Equal(existingId, profile.WorkspaceId);
    }

    [Fact]
    public async Task LegacyVaultUpsert_WhenExistingVaultIsDeleted_StagesReplacementBeforePublishing()
    {
        const string deletedId = "67eeaa61-205f-4270-af75-88563d14cd05";
        var vaultReads = 0;
        var factory = new ScriptedHttpClientFactory((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/vault", StringComparison.Ordinal))
            {
                return Task.FromResult(Interlocked.Increment(ref vaultReads) == 1
                    ? JsonResponse(HttpStatusCode.OK, VaultProfile(deletedId))
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            if (request.Method == HttpMethod.Put && path.EndsWith($"/workspaces/{deletedId}", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            if (request.RequestUri.Host == "workspace")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, PersonalVaultProfileFor(request)));
        });
        var gateway = CreateGateway(factory);

        var profile = await gateway.UpsertUserVaultProfileAsync("user-1", VaultRequest, CancellationToken.None);

        var calls = factory.Requests.ToArray();
        Assert.Equal(4, calls.Length);
        Assert.Equal([HttpMethod.Get, HttpMethod.Put, HttpMethod.Put, HttpMethod.Put], calls.Select(call => call.Method));
        Assert.EndsWith($"/workspaces/{deletedId}", calls[1].Path, StringComparison.Ordinal);
        Assert.Equal("workspace", calls[2].Host);
        Assert.EndsWith("/staging", calls[2].Path, StringComparison.Ordinal);
        Assert.EndsWith("/staged", calls[3].Path, StringComparison.Ordinal);
        Assert.Equal(WorkspaceIdFromPath(calls[2].Path), profile.WorkspaceId);
        Assert.DoesNotContain(calls, call => call.Method == HttpMethod.Put && call.Path.EndsWith("/vault", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LegacyVaultUpsert_WhenConcurrentVaultWins_CleansStageAndUpdatesWinner()
    {
        const string winnerId = "d38eab33-f6cd-4fd2-b690-ef5914e83f06";
        var vaultReads = 0;
        var factory = new ScriptedHttpClientFactory((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/vault", StringComparison.Ordinal))
            {
                return Task.FromResult(Interlocked.Increment(ref vaultReads) == 1
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : JsonResponse(HttpStatusCode.OK, VaultProfile(winnerId)));
            }
            if (request.RequestUri.Host == "workspace")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            if (path.EndsWith("/staged", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.Conflict, new { error = "duplicate workspace" }));
            }
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, VaultProfile(winnerId)));
        });
        var gateway = CreateGateway(factory);

        var profile = await gateway.UpsertUserVaultProfileAsync("user-1", VaultRequest, CancellationToken.None);

        var calls = factory.Requests.ToArray();
        Assert.Equal(6, calls.Length);
        Assert.Equal(
            [HttpMethod.Get, HttpMethod.Put, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Get, HttpMethod.Put],
            calls.Select(call => call.Method));
        Assert.EndsWith("/staging", calls[1].Path, StringComparison.Ordinal);
        Assert.EndsWith("/staged", calls[2].Path, StringComparison.Ordinal);
        Assert.EndsWith("/staging", calls[3].Path, StringComparison.Ordinal);
        Assert.EndsWith("/vault", calls[4].Path, StringComparison.Ordinal);
        Assert.EndsWith($"/workspaces/{winnerId}", calls[5].Path, StringComparison.Ordinal);
        Assert.DoesNotContain(calls, call => call.Method == HttpMethod.Put && call.Path.EndsWith("/vault", StringComparison.Ordinal));
        Assert.Equal(winnerId, profile.WorkspaceId);
    }

    [Fact]
    public async Task Delete_RemovesMetadataBeforeExactStorageCleanup()
    {
        const string workspaceId = "075388f1-33b4-42d1-964b-cc5e3ef5d13b";
        var factory = new ScriptedHttpClientFactory((request, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.NoContent)));
        var gateway = CreateGateway(factory);

        var deleted = await gateway.DeleteUserWorkspaceProfileAsync("user-1", workspaceId, CancellationToken.None);

        Assert.True(deleted);
        var calls = factory.Requests.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.All(calls, call => Assert.Equal(HttpMethod.Delete, call.Method));
        Assert.Equal("settings", calls[0].Host);
        Assert.EndsWith($"/workspaces/{workspaceId}", calls[0].Path, StringComparison.Ordinal);
        Assert.Equal("workspace", calls[1].Host);
        Assert.EndsWith($"/workspaces/{workspaceId}/staging", calls[1].Path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delete_WhenMetadataDeletionFails_DoesNotRemoveStorage()
    {
        const string workspaceId = "e1d57dfa-15fe-4545-8b32-dc28ce3f0c6f";
        var factory = new ScriptedHttpClientFactory((request, _) => Task.FromResult(
            JsonResponse(HttpStatusCode.InternalServerError, new { error = "settings unavailable" })));
        var gateway = CreateGateway(factory);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            gateway.DeleteUserWorkspaceProfileAsync("user-1", workspaceId, CancellationToken.None));

        var call = Assert.Single(factory.Requests);
        Assert.Equal("settings", call.Host);
        Assert.Equal(HttpMethod.Delete, call.Method);
    }

    [Fact]
    public async Task Delete_WhenMetadataAlreadyMissing_StillRetriesExactStorageCleanup()
    {
        const string workspaceId = "96925d5a-3ad2-4f62-98ae-9acb1d5be219";
        var factory = new ScriptedHttpClientFactory((request, _) => Task.FromResult(
            request.RequestUri!.Host == "settings"
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.NoContent)));
        var gateway = CreateGateway(factory);

        var deleted = await gateway.DeleteUserWorkspaceProfileAsync("user-1", workspaceId, CancellationToken.None);

        Assert.False(deleted);
        var calls = factory.Requests.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal("settings", calls[0].Host);
        Assert.Equal("workspace", calls[1].Host);
        Assert.EndsWith("/staging", calls[1].Path, StringComparison.Ordinal);
    }

    private static AgentSettingsGateway CreateGateway(IHttpClientFactory clients)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:WorkspaceBaseUrl"] = "http://workspace",
            ["OpenParrot:SettingsBaseUrl"] = "http://settings"
        }).Build();
        var workspaces = new WorkspaceGateway(configuration, clients);
        return new AgentSettingsGateway(
            configuration,
            clients,
            workspaces,
            NullLogger<AgentSettingsGateway>.Instance);
    }

    private static UserWorkspaceProfile ProfileFor(HttpRequestMessage request)
        => new(
            "user-1",
            WorkspaceIdFromPath(request.RequestUri!.AbsolutePath),
            "Project Vault",
            IsRuntimePersonalVault: true,
            Enabled: true,
            AccessMode: "readWrite",
            InstructionsMarkdown: "Keep project notes.",
            DefaultInboxFolder: null,
            TemplatesFolder: null,
            AllowedWriteFolders: ["Notes"],
            DeniedFolders: ["Private"],
            LinkStyle: "wikilink",
            ConflictPolicy: "append",
            UpdatedAt: DateTimeOffset.UtcNow);

    private static UserWorkspaceProfile PersonalVaultProfileFor(HttpRequestMessage request)
        => new(
            "user-1",
            WorkspaceIdFromPath(request.RequestUri!.AbsolutePath),
            "Personal Vault",
            IsRuntimePersonalVault: true,
            Enabled: true,
            AccessMode: "readWrite",
            InstructionsMarkdown: "Keep personal notes.",
            DefaultInboxFolder: null,
            TemplatesFolder: null,
            AllowedWriteFolders: ["Notes"],
            DeniedFolders: ["Private"],
            LinkStyle: "wikilink",
            ConflictPolicy: "append",
            UpdatedAt: DateTimeOffset.UtcNow);

    private static UserVaultProfile VaultProfile(string workspaceId)
        => new(
            "user-1",
            workspaceId,
            "Personal Vault",
            IsRuntimePersonalVault: true,
            Enabled: true,
            AccessMode: "readWrite",
            InstructionsMarkdown: "Keep personal notes.",
            DefaultInboxFolder: null,
            TemplatesFolder: null,
            AllowedWriteFolders: ["Notes"],
            DeniedFolders: ["Private"],
            LinkStyle: "wikilink",
            ConflictPolicy: "append",
            UpdatedAt: DateTimeOffset.UtcNow);

    private static string WorkspaceIdFromPath(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var workspaceSegment = Array.FindIndex(segments, segment => segment.Equals("workspaces", StringComparison.OrdinalIgnoreCase));
        var workspaceId = segments[workspaceSegment + 1];
        Assert.True(Guid.TryParseExact(workspaceId, "D", out _));
        return workspaceId;
    }

    private static HttpResponseMessage JsonResponse<T>(HttpStatusCode statusCode, T payload)
        => new(statusCode) { Content = JsonContent.Create(payload) };

    private sealed record CapturedRequest(HttpMethod Method, string Host, string Path, string Body);

    private sealed class ScriptedHttpClientFactory(
        Func<HttpRequestMessage, int, Task<HttpResponseMessage>> responseFactory) : IHttpClientFactory
    {
        private int requestCount;
        public ConcurrentQueue<CapturedRequest> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(new Handler(this, responseFactory));

        private sealed class Handler(
            ScriptedHttpClientFactory owner,
            Func<HttpRequestMessage, int, Task<HttpResponseMessage>> responseFactory) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                var body = request.Content is null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync(cancellationToken);
                owner.Requests.Enqueue(new CapturedRequest(
                    request.Method,
                    request.RequestUri!.Host,
                    request.RequestUri.AbsolutePath,
                    body));
                return await responseFactory(request, Interlocked.Increment(ref owner.requestCount));
            }
        }
    }
}
