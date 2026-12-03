using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OpenParrot.Settings.Data;
using OpenParrot.Settings.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class SettingsStagedWorkspacePublicationTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private string connectionString = null!;

    public async Task InitializeAsync()
        => connectionString = await postgres.CreateDatabaseConnectionStringAsync("settings-staged-workspace-publication");

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task PublishStagedWorkspace_CreatesExactId_AndNormalizedReplayIsIdempotent()
    {
        await using var factory = new SettingsStagedWorkspaceFactory(connectionString);
        var userId = $"staged-user-{Guid.NewGuid():N}";
        var workspaceId = Guid.NewGuid();
        using var client = CreateDelegatedClient(factory, userId, workspaceId);
        var path = $"/api/settings/users/{userId}/workspaces/{workspaceId.ToString("D").ToUpperInvariant()}/staged";
        var request = new UserWorkspaceCreateRequest(
            Name: "  Project Notes  ",
            Enabled: true,
            IsRuntimePersonalVault: true,
            AccessMode: "READWRITE",
            InstructionsMarkdown: "  Keep it tidy.  ",
            DefaultInboxFolder: "/Inbox/",
            TemplatesFolder: " Templates ",
            AllowedWriteFolders: ["Inbox", " Drafts ", "drafts"],
            DeniedFolders: [" Archive "],
            LinkStyle: "WIKILINK",
            ConflictPolicy: "APPEND");

        using var firstResponse = await client.PutAsJsonAsync(path, request, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        var first = await firstResponse.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions);
        Assert.NotNull(first);
        Assert.Equal(workspaceId.ToString("D"), first!.WorkspaceId);
        Assert.Equal("Project Notes", first.DisplayName);
        Assert.True(first.Enabled);
        Assert.True(first.IsRuntimePersonalVault);
        Assert.Equal("readWrite", first.AccessMode);
        Assert.Equal("Keep it tidy.", first.InstructionsMarkdown);
        Assert.Equal("Inbox", first.DefaultInboxFolder);
        Assert.Equal("Templates", first.TemplatesFolder);
        Assert.Equal(["Drafts", "Inbox"], first.AllowedWriteFolders);
        Assert.Equal(["Archive"], first.DeniedFolders);
        Assert.Equal("wikilink", first.LinkStyle);
        Assert.Equal("append", first.ConflictPolicy);

        var equivalentReplay = request with
        {
            Name = "Project Notes",
            AccessMode = "readWrite",
            InstructionsMarkdown = "Keep it tidy.",
            DefaultInboxFolder = "Inbox",
            TemplatesFolder = "Templates",
            AllowedWriteFolders = ["Drafts", "Inbox"],
            DeniedFolders = ["Archive"],
            LinkStyle = "wikilink",
            ConflictPolicy = "append"
        };
        using var retryResponse = await client.PutAsJsonAsync(path, equivalentReplay, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, retryResponse.StatusCode);
        var retry = await retryResponse.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions);
        Assert.NotNull(retry);
        Assert.Equal(first.WorkspaceId, retry!.WorkspaceId);
        Assert.Equal(first.UpdatedAt, retry.UpdatedAt);

        await using var verification = CreateDbContext(connectionString);
        var persisted = Assert.Single(await verification.UserWorkspaceProfiles
            .Where(x => x.UserId == userId)
            .ToListAsync());
        Assert.Equal(workspaceId.ToString("D"), persisted.WorkspaceId);
    }

    [Fact]
    public async Task PublishStagedWorkspace_ConflictsOnDifferentExactRowOrDuplicateDisplayName()
    {
        await using var factory = new SettingsStagedWorkspaceFactory(connectionString);
        var userId = $"staged-conflict-{Guid.NewGuid():N}";
        var firstWorkspaceId = Guid.NewGuid();
        var secondWorkspaceId = Guid.NewGuid();
        var request = new UserWorkspaceCreateRequest(Name: "Research", IsRuntimePersonalVault: true);

        using (var firstClient = CreateDelegatedClient(factory, userId, firstWorkspaceId))
        using (var firstResponse = await firstClient.PutAsJsonAsync(
                   StagedPath(userId, firstWorkspaceId),
                   request,
                   JsonOptions))
        {
            Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        }

        using (var exactClient = CreateDelegatedClient(factory, userId, firstWorkspaceId))
        using (var exactConflict = await exactClient.PutAsJsonAsync(
                   StagedPath(userId, firstWorkspaceId),
                   request with { InstructionsMarkdown = "Different" },
                   JsonOptions))
        {
            Assert.Equal(HttpStatusCode.Conflict, exactConflict.StatusCode);
        }

        using var duplicateClient = CreateDelegatedClient(factory, userId, secondWorkspaceId);
        using var nameConflict = await duplicateClient.PutAsJsonAsync(
            StagedPath(userId, secondWorkspaceId),
            request,
            JsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, nameConflict.StatusCode);

        await using var verification = CreateDbContext(connectionString);
        Assert.Single(await verification.UserWorkspaceProfiles.Where(x => x.UserId == userId).ToListAsync());
    }

    [Fact]
    public async Task PublishStagedWorkspace_RejectsInvalidUuidAndRequestBeforePersistence()
    {
        await using var factory = new SettingsStagedWorkspaceFactory(connectionString);
        var userId = $"staged-validation-{Guid.NewGuid():N}";
        var workspaceId = Guid.NewGuid();
        using var client = CreateDelegatedClient(factory, userId, workspaceId);

        using var invalidIdResponse = await client.PutAsJsonAsync(
            $"/api/settings/users/{userId}/workspaces/not-a-uuid/staged",
            new UserWorkspaceCreateRequest(Name: "Invalid ID", IsRuntimePersonalVault: true),
            JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, invalidIdResponse.StatusCode);

        using var invalidRequestResponse = await client.PutAsJsonAsync(
            StagedPath(userId, workspaceId),
            new UserWorkspaceCreateRequest(
                Name: "Invalid runtime",
                Enabled: false,
                IsRuntimePersonalVault: true),
            JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, invalidRequestResponse.StatusCode);

        await using var verification = CreateDbContext(connectionString);
        Assert.Empty(await verification.UserWorkspaceProfiles.Where(x => x.UserId == userId).ToListAsync());
    }

    [Fact]
    public async Task PublishStagedWorkspace_RequiresDelegatedConnectAndExactResources()
    {
        await using var factory = new SettingsStagedWorkspaceFactory(connectionString);
        var userId = $"staged-auth-{Guid.NewGuid():N}";
        var workspaceId = Guid.NewGuid();
        var path = StagedPath(userId, workspaceId);
        var request = new UserWorkspaceCreateRequest(Name: "Authorized only", IsRuntimePersonalVault: true);

        using var missingWorkspaceClient = CreateDelegatedClient(
            factory,
            userId,
            workspaceId,
            resources: [$"user:{userId}"]);
        using var missingWorkspaceResponse = await missingWorkspaceClient.PutAsJsonAsync(path, request, JsonOptions);
        Assert.Equal(HttpStatusCode.Forbidden, missingWorkspaceResponse.StatusCode);

        using var missingUserClient = CreateDelegatedClient(
            factory,
            userId,
            workspaceId,
            resources: [$"workspace:{workspaceId:D}"]);
        using var missingUserResponse = await missingUserClient.PutAsJsonAsync(path, request, JsonOptions);
        Assert.Equal(HttpStatusCode.Forbidden, missingUserResponse.StatusCode);

        using var wrongCapabilityClient = CreateDelegatedClient(
            factory,
            userId,
            workspaceId,
            capability: OpenParrotCapabilities.WorkspacesRead);
        using var wrongCapabilityResponse = await wrongCapabilityClient.PutAsJsonAsync(path, request, JsonOptions);
        Assert.Equal(HttpStatusCode.Forbidden, wrongCapabilityResponse.StatusCode);

        using var bareConnectClient = CreateServiceClient(
            factory,
            OpenParrotServicePrincipals.Connect,
            OpenParrotCapabilities.WorkspacesWrite);
        using var bareConnectResponse = await bareConnectClient.PutAsJsonAsync(path, request, JsonOptions);
        Assert.Equal(HttpStatusCode.Forbidden, bareConnectResponse.StatusCode);

        var legacyUserId = $"staged-auth-legacy-{Guid.NewGuid():N}";
        var legacyWorkspaceId = Guid.NewGuid();
        using var legacyDevelopmentClient = CreateLegacyClient(factory);
        using var legacyDevelopmentResponse = await legacyDevelopmentClient.PutAsJsonAsync(
            StagedPath(legacyUserId, legacyWorkspaceId),
            new UserWorkspaceCreateRequest(Name: "Development bridge", IsRuntimePersonalVault: true),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, legacyDevelopmentResponse.StatusCode);

        using var directUserClient = factory.CreateClient();
        directUserClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueAccessToken(
                factory.Services.GetRequiredService<IConfiguration>(),
                userId,
                $"{userId}@example.test",
                userId,
                UserRole.User));
        using var directUserResponse = await directUserClient.PutAsJsonAsync(path, request, JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, directUserResponse.StatusCode);

        await using var verification = CreateDbContext(connectionString);
        Assert.Empty(await verification.UserWorkspaceProfiles.Where(x => x.UserId == userId).ToListAsync());
    }

    [Fact]
    public async Task PublishStagedWorkspace_RejectsLegacyKeyOutsideDevelopment()
    {
        await using var factory = new SettingsStagedWorkspaceFactory(connectionString, Environments.Staging);
        var userId = $"staged-auth-nondev-{Guid.NewGuid():N}";
        using var client = CreateLegacyClient(factory);

        using var response = await client.PutAsJsonAsync(
            StagedPath(userId, Guid.NewGuid()),
            new UserWorkspaceCreateRequest(Name: "Forbidden bridge", IsRuntimePersonalVault: true),
            JsonOptions);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var verification = CreateDbContext(connectionString);
        Assert.Empty(await verification.UserWorkspaceProfiles.Where(x => x.UserId == userId).ToListAsync());
    }

    [Fact]
    public async Task PublishStagedWorkspace_ConcurrentIdenticalCallsConvergeOnOneUnchangedRow()
    {
        await using var factory = new SettingsStagedWorkspaceFactory(connectionString);
        var userId = $"staged-concurrent-{Guid.NewGuid():N}";
        var workspaceId = Guid.NewGuid();
        var clients = Enumerable.Range(0, 8)
            .Select(_ => CreateDelegatedClient(factory, userId, workspaceId))
            .ToArray();
        try
        {
            var responses = await Task.WhenAll(clients.Select(client => client.PutAsJsonAsync(
                StagedPath(userId, workspaceId),
                new UserWorkspaceCreateRequest(Name: "Concurrent", IsRuntimePersonalVault: true),
                JsonOptions)));
            try
            {
                Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
                var profiles = await Task.WhenAll(responses.Select(response =>
                    response.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions)));
                Assert.All(profiles, Assert.NotNull);
                Assert.Single(profiles.Select(profile => profile!.WorkspaceId).Distinct());
                Assert.Single(profiles.Select(profile => profile!.UpdatedAt).Distinct());
            }
            finally
            {
                foreach (var response in responses) response.Dispose();
            }
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
        }

        await using var verification = CreateDbContext(connectionString);
        Assert.Single(await verification.UserWorkspaceProfiles.Where(x => x.UserId == userId).ToListAsync());
    }

    [Fact]
    public async Task ErasureTombstone_BlocksStagedPublish_NormalCreate_AndLegacyVaultUpsert()
    {
        await using var factory = new SettingsStagedWorkspaceFactory(connectionString);
        var userId = $"staged-erased-{Guid.NewGuid():N}";
        using var legacyClient = CreateLegacyClient(factory);
        _ = factory.Services;
        await EraseAsync(userId);

        var workspaceId = Guid.NewGuid();
        using var stagedClient = CreateDelegatedClient(factory, userId, workspaceId);
        using var stagedResponse = await stagedClient.PutAsJsonAsync(
            StagedPath(userId, workspaceId),
            new UserWorkspaceCreateRequest(Name: "Too late", IsRuntimePersonalVault: true),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, stagedResponse.StatusCode);

        using var normalCreateResponse = await legacyClient.PostAsJsonAsync(
            $"/api/settings/users/{userId}/workspaces",
            new UserWorkspaceCreateRequest(Name: "Also too late", IsRuntimePersonalVault: true),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, normalCreateResponse.StatusCode);

        using var vaultResponse = await legacyClient.PutAsJsonAsync(
            $"/api/settings/users/{userId}/vault",
            new UserVaultProfileUpsert(Enabled: true, AccessMode: "readWrite"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, vaultResponse.StatusCode);

        await using var verification = CreateDbContext(connectionString);
        Assert.Empty(await verification.UserWorkspaceProfiles.Where(x => x.UserId == userId).ToListAsync());
    }

    [Fact]
    public async Task RetiredCreatePaths_CannotCreateProfilesEvenWithMissingLifecycleSchema()
    {
        await using var factory = new SettingsStagedWorkspaceFactory(connectionString);
        using var client = CreateLegacyClient(factory);

        await DropTombstoneTableAsync();
        var createUserId = $"fallback-create-{Guid.NewGuid():N}";
        using var createResponse = await client.PostAsJsonAsync(
            $"/api/settings/users/{createUserId}/workspaces",
            new UserWorkspaceCreateRequest(Name: "Created after fallback", IsRuntimePersonalVault: true),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, createResponse.StatusCode);

        var vaultUserId = $"fallback-vault-{Guid.NewGuid():N}";
        using var vaultResponse = await client.PutAsJsonAsync(
            $"/api/settings/users/{vaultUserId}/vault",
            new UserVaultProfileUpsert(Enabled: true, AccessMode: "readWrite"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, vaultResponse.StatusCode);

        await using var verification = CreateDbContext(connectionString);
        Assert.False(await verification.UserWorkspaceProfiles.AnyAsync(x => x.UserId == createUserId));
        Assert.False(await verification.UserWorkspaceProfiles.AnyAsync(x => x.UserId == vaultUserId));
    }

    [Fact]
    public async Task UserErasure_SerializesAheadOfConcurrentStagedPublish()
    {
        await using var factory = new SettingsStagedWorkspaceFactory(connectionString);
        var userId = $"staged-erasure-race-{Guid.NewGuid():N}";
        var workspaceId = Guid.NewGuid();
        using var client = CreateDelegatedClient(factory, userId, workspaceId);

        await using var blocker = new NpgsqlConnection(connectionString);
        await blocker.OpenAsync();
        await using var blockerTransaction = await blocker.BeginTransactionAsync();
        await using (var lockCommand = blocker.CreateCommand())
        {
            lockCommand.Transaction = blockerTransaction;
            lockCommand.CommandText = "LOCK TABLE \"UserAgentAssignments\" IN ACCESS EXCLUSIVE MODE";
            await lockCommand.ExecuteNonQueryAsync();
        }

        var erasureTask = EraseAsync(userId);
        var userIdHash = HashUserId(userId);
        await WaitUntilAsync(async () =>
        {
            await using var probe = new NpgsqlConnection(connectionString);
            await probe.OpenAsync();
            await using var command = probe.CreateCommand();
            command.CommandText = "SELECT pg_try_advisory_xact_lock(hashtextextended(@user_id_hash, 0))";
            command.Parameters.AddWithValue("user_id_hash", userIdHash);
            return !(bool)(await command.ExecuteScalarAsync())!;
        });

        var publishTask = client.PutAsJsonAsync(
            StagedPath(userId, workspaceId),
            new UserWorkspaceCreateRequest(Name: "Losing publish", IsRuntimePersonalVault: true),
            JsonOptions);
        await Task.Delay(100);
        Assert.False(publishTask.IsCompleted);

        await blockerTransaction.CommitAsync();
        Assert.True((await erasureTask.WaitAsync(TimeSpan.FromSeconds(10))).Completed);
        using var publishResponse = await publishTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.Conflict, publishResponse.StatusCode);

        await using var verification = CreateDbContext(connectionString);
        Assert.Empty(await verification.UserWorkspaceProfiles.Where(x => x.UserId == userId).ToListAsync());
        Assert.True(await verification.UserErasureTombstones.AnyAsync(x => x.UserIdHash == userIdHash));
    }

    private async Task<UserErasureDispatchResponse> EraseAsync(string userId)
    {
        await using var erasureContext = CreateDbContext(connectionString);
        return await new UserErasureHandler(erasureContext).EraseAsync(
            new UserErasureDispatchRequest(
                $"erasure-{Guid.NewGuid():N}",
                userId,
                $"erased-{Guid.NewGuid():N}",
                100),
            CancellationToken.None);
    }

    private async Task DropTombstoneTableAsync()
    {
        await using var context = CreateDbContext(connectionString);
        await context.Database.ExecuteSqlRawAsync("DROP TABLE \"UserErasureTombstones\"");
    }

    private static string StagedPath(string userId, Guid workspaceId)
        => $"/api/settings/users/{Uri.EscapeDataString(userId)}/workspaces/{workspaceId:D}/staged";

    private static HttpClient CreateDelegatedClient(
        SettingsStagedWorkspaceFactory factory,
        string userId,
        Guid workspaceId,
        string capability = OpenParrotCapabilities.WorkspacesWrite,
        IReadOnlyList<string>? resources = null)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueDelegatedToken(
                factory.Services.GetRequiredService<IConfiguration>(),
                userId,
                UserRole.User,
                OpenParrotServicePrincipals.Connect,
                OpenParrotServicePrincipals.Settings,
                [capability],
                resources ?? [$"user:{userId}", $"workspace:{workspaceId:D}"],
                "test-certificate-binding"));
        return client;
    }

    private static HttpClient CreateServiceClient(
        SettingsStagedWorkspaceFactory factory,
        string service,
        string scope)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(
                factory.Services.GetRequiredService<IConfiguration>(),
                service,
                scope));
        return client;
    }

    private static HttpClient CreateLegacyClient(SettingsStagedWorkspaceFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(
            OpenParrotSecurity.ApiKeyHeader,
            "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        return client;
    }

    private static string HashUserId(string userId)
    {
        var normalizedUserId = userId.Trim().Normalize().ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUserId)))
            .ToLowerInvariant();
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (await predicate()) return;
            await Task.Delay(25);
        }

        Assert.Fail("Condition was not met within five seconds.");
    }

    private static SettingsDbContext CreateDbContext(string connectionString)
        => new(new DbContextOptionsBuilder<SettingsDbContext>()
            .UseNpgsql(connectionString)
            .Options);

    private sealed class SettingsStagedWorkspaceFactory(
        string connectionString,
        string? authorizationEnvironmentName = null) : WebApplicationFactory<SettingsStore>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Development);
            builder.UseSetting("OpenParrot:SettingsConnectionString", connectionString);
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            builder.UseSetting(
                "OpenParrot:Security:InternalScopes",
                string.Join(',', OpenParrotSecurity.ScopeSettingsRead, OpenParrotSecurity.ScopeSettingsWrite));
            builder.UseSetting("OpenParrot:EgressBaseUrl", "http://egress.test");
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", OpenParrotJwt.DefaultIssuer);
            if (!string.IsNullOrWhiteSpace(authorizationEnvironmentName))
            {
                builder.ConfigureTestServices(services => services.AddSingleton<IHostEnvironment>(
                    new StagedAuthorizationHostEnvironment
                    {
                        EnvironmentName = authorizationEnvironmentName
                    }));
            }
        }
    }

    private sealed class StagedAuthorizationHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "OpenParrot.Settings";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; }
            = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
