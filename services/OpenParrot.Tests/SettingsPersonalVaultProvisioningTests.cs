using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenParrot.Settings.Data;
using OpenParrot.Settings.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class SettingsPersonalVaultProvisioningTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private string connectionString = null!;

    public async Task InitializeAsync()
        => connectionString = await postgres.CreateDatabaseConnectionStringAsync("settings-personal-vault-provisioning");

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task EnsurePersonalVault_CreatesExactRequestedProfile_AndIsIdempotent()
    {
        await using var factory = new SettingsProvisioningFactory(connectionString);
        using var client = CreateServiceClient(factory, OpenParrotServicePrincipals.Identity, OpenParrotSecurity.ScopeSettingsWrite);
        var userId = $"provision-user-{Guid.NewGuid():N}";
        var workspaceId = Guid.NewGuid().ToString("D");
        var path = $"/api/internal/users/{userId}/personal-vault";

        using var firstResponse = await client.PutAsJsonAsync(path, new { workspaceId }, JsonOptions);
        var first = await firstResponse.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions);

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.NotNull(first);
        Assert.Equal(userId, first!.UserId);
        Assert.Equal(workspaceId, first.WorkspaceId);
        Assert.Equal("Personal Vault", first.DisplayName);
        Assert.True(first.Enabled);
        Assert.True(first.IsRuntimePersonalVault);
        Assert.Equal("readWrite", first.AccessMode);
        Assert.Equal(string.Empty, first.InstructionsMarkdown);
        Assert.Null(first.DefaultInboxFolder);
        Assert.Null(first.TemplatesFolder);
        Assert.Empty(first.AllowedWriteFolders ?? []);
        Assert.Empty(first.DeniedFolders ?? []);
        Assert.Equal("wikilink", first.LinkStyle);
        Assert.Equal("append", first.ConflictPolicy);

        using var retryResponse = await client.PutAsJsonAsync(path, new { workspaceId }, JsonOptions);
        var retry = await retryResponse.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions);

        Assert.Equal(HttpStatusCode.OK, retryResponse.StatusCode);
        Assert.NotNull(retry);
        Assert.Equal(first.WorkspaceId, retry!.WorkspaceId);
        Assert.Equal(first.DisplayName, retry.DisplayName);
        Assert.Equal(first.UpdatedAt, retry.UpdatedAt);

        await using var verifyContext = CreateDbContext(connectionString);
        var persisted = await verifyContext.UserWorkspaceProfiles
            .Where(x => x.UserId == userId)
            .ToListAsync();
        Assert.Single(persisted);
        Assert.Equal(workspaceId, persisted[0].WorkspaceId);
    }

    [Fact]
    public async Task EnsurePersonalVault_PreservesExistingEnabledRuntimeVault()
    {
        await using var factory = new SettingsProvisioningFactory(connectionString);
        var userId = $"existing-runtime-{Guid.NewGuid():N}";
        var existingWorkspaceId = Guid.NewGuid().ToString("D");
        var reservedWorkspaceId = Guid.NewGuid().ToString("D");
        var updatedAt = new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero).AddTicks(1234560);
        using var client = CreateServiceClient(factory, OpenParrotServicePrincipals.Identity, OpenParrotSecurity.ScopeSettingsWrite);

        await using (var seedContext = CreateDbContext(connectionString))
        {
            seedContext.UserWorkspaceProfiles.Add(new UserWorkspaceProfileEntity
            {
                UserId = userId,
                WorkspaceId = existingWorkspaceId,
                DisplayName = "My Notes",
                DisplayNameNormalized = "MY NOTES",
                IsRuntimePersonalVault = true,
                Enabled = true,
                AccessMode = "readOnly",
                InstructionsMarkdown = "Keep these settings.",
                DefaultInboxFolder = "Incoming",
                TemplatesFolder = "Templates",
                AllowedWriteFoldersJson = "[\"Incoming\"]",
                DeniedFoldersJson = "[\"Archive\"]",
                LinkStyle = "markdown",
                ConflictPolicy = "requireConfirmation",
                UpdatedAt = updatedAt
            });
            await seedContext.SaveChangesAsync();
        }

        using var response = await client.PutAsJsonAsync(
            $"/api/internal/users/{userId}/personal-vault",
            new { workspaceId = reservedWorkspaceId },
            JsonOptions);
        var profile = await response.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(profile);
        Assert.Equal(existingWorkspaceId, profile!.WorkspaceId);
        Assert.Equal("My Notes", profile.DisplayName);
        Assert.Equal("readOnly", profile.AccessMode);
        Assert.Equal("Keep these settings.", profile.InstructionsMarkdown);
        Assert.Equal(updatedAt, profile.UpdatedAt);

        await using var verifyContext = CreateDbContext(connectionString);
        var persisted = await verifyContext.UserWorkspaceProfiles
            .Where(x => x.UserId == userId)
            .ToListAsync();
        Assert.Single(persisted);
        Assert.DoesNotContain(persisted, x => x.WorkspaceId == reservedWorkspaceId);
    }

    [Fact]
    public async Task EnsurePersonalVault_DoesNotAdoptUnselectedProfileWithCanonicalName()
    {
        await using var factory = new SettingsProvisioningFactory(connectionString);
        var userId = $"disabled-canonical-{Guid.NewGuid():N}";
        var existingWorkspaceId = Guid.NewGuid().ToString("D");
        var reservedWorkspaceId = Guid.NewGuid().ToString("D");
        using var client = CreateServiceClient(factory, OpenParrotServicePrincipals.Identity, OpenParrotSecurity.ScopeSettingsWrite);

        await using (var seedContext = CreateDbContext(connectionString))
        {
            seedContext.UserWorkspaceProfiles.Add(new UserWorkspaceProfileEntity
            {
                UserId = userId,
                WorkspaceId = existingWorkspaceId,
                DisplayName = "Personal Vault",
                DisplayNameNormalized = "PERSONAL VAULT",
                IsRuntimePersonalVault = false,
                Enabled = false,
                AccessMode = "readOnly",
                InstructionsMarkdown = "Preserve my configuration.",
                AllowedWriteFoldersJson = "[]",
                DeniedFoldersJson = "[]",
                LinkStyle = "markdown",
                ConflictPolicy = "createNewNote",
                UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
            });
            await seedContext.SaveChangesAsync();
        }

        using var response = await client.PutAsJsonAsync(
            $"/api/internal/users/{userId}/personal-vault",
            new { workspaceId = reservedWorkspaceId },
            JsonOptions);
        var profile = await response.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(profile);
        Assert.Equal(reservedWorkspaceId, profile!.WorkspaceId);
        Assert.True(profile.Enabled);
        Assert.True(profile.IsRuntimePersonalVault);
        Assert.Equal("readWrite", profile.AccessMode);
        Assert.Equal(string.Empty, profile.InstructionsMarkdown);
        Assert.Equal("wikilink", profile.LinkStyle);
        Assert.Equal("append", profile.ConflictPolicy);

        await using var verifyContext = CreateDbContext(connectionString);
        var profiles = await verifyContext.UserWorkspaceProfiles.Where(x => x.UserId == userId).ToListAsync();
        Assert.Equal(2, profiles.Count);
        var legacy = profiles.Single(x => x.WorkspaceId == existingWorkspaceId);
        Assert.False(legacy.Enabled);
        Assert.False(legacy.IsRuntimePersonalVault);
        Assert.Equal("Preserve my configuration.", legacy.InstructionsMarkdown);
    }

    [Fact]
    public async Task EnsurePersonalVault_SelectsCreatedProfile_WhenAnEnabledNonRuntimeWorkspaceExists()
    {
        await using var factory = new SettingsProvisioningFactory(connectionString);
        var userId = $"enabled-non-runtime-{Guid.NewGuid():N}";
        var existingWorkspaceId = Guid.NewGuid().ToString("D");
        var reservedWorkspaceId = Guid.NewGuid().ToString("D");
        using var client = CreateServiceClient(factory, OpenParrotServicePrincipals.Identity, OpenParrotSecurity.ScopeSettingsWrite);

        await using (var seedContext = CreateDbContext(connectionString))
        {
            seedContext.UserWorkspaceProfiles.Add(new UserWorkspaceProfileEntity
            {
                UserId = userId,
                WorkspaceId = existingWorkspaceId,
                DisplayName = "Work",
                DisplayNameNormalized = "WORK",
                IsRuntimePersonalVault = false,
                Enabled = true,
                AccessMode = "readWrite",
                InstructionsMarkdown = string.Empty,
                AllowedWriteFoldersJson = "[]",
                DeniedFoldersJson = "[]",
                LinkStyle = "wikilink",
                ConflictPolicy = "append",
                UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
            });
            await seedContext.SaveChangesAsync();
        }

        using var response = await client.PutAsJsonAsync(
            $"/api/internal/users/{userId}/personal-vault",
            new { workspaceId = reservedWorkspaceId },
            JsonOptions);
        var profile = await response.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(profile);
        Assert.Equal(reservedWorkspaceId, profile!.WorkspaceId);

        await using var verifyContext = CreateDbContext(connectionString);
        var persisted = await verifyContext.UserWorkspaceProfiles
            .Where(x => x.UserId == userId)
            .OrderBy(x => x.DisplayName)
            .ToListAsync();
        Assert.Equal(2, persisted.Count);
        Assert.Single(persisted, x => x.Enabled && x.IsRuntimePersonalVault);
        Assert.True(persisted.Single(x => x.WorkspaceId == reservedWorkspaceId).IsRuntimePersonalVault);
        Assert.False(persisted.Single(x => x.WorkspaceId == existingWorkspaceId).IsRuntimePersonalVault);
    }

    [Fact]
    public async Task EnsurePersonalVault_ConcurrentWorkersConvergeOnOneProfile()
    {
        await using var factory = new SettingsProvisioningFactory(connectionString);
        var userId = $"concurrent-provision-{Guid.NewGuid():N}";
        var requestedWorkspaceIds = Enumerable.Range(0, 8)
            .Select(_ => Guid.NewGuid().ToString("D"))
            .ToArray();
        var clients = requestedWorkspaceIds
            .Select(_ => CreateServiceClient(factory, OpenParrotServicePrincipals.Identity, OpenParrotSecurity.ScopeSettingsWrite))
            .ToArray();

        try
        {
            var responses = await Task.WhenAll(requestedWorkspaceIds.Select((workspaceId, index) =>
                clients[index].PutAsJsonAsync(
                    $"/api/internal/users/{userId}/personal-vault",
                    new { workspaceId },
                    JsonOptions)));
            try
            {
                Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
                var profiles = await Task.WhenAll(responses.Select(response =>
                    response.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions)));
                Assert.All(profiles, Assert.NotNull);
                var effectiveWorkspaceId = Assert.Single(profiles.Select(x => x!.WorkspaceId).Distinct());
                Assert.Contains(effectiveWorkspaceId, requestedWorkspaceIds);

                await using var verifyContext = CreateDbContext(connectionString);
                var persisted = await verifyContext.UserWorkspaceProfiles
                    .Where(x => x.UserId == userId)
                    .ToListAsync();
                var profile = Assert.Single(persisted);
                Assert.Equal(effectiveWorkspaceId, profile.WorkspaceId);
                Assert.True(profile.Enabled);
                Assert.True(profile.IsRuntimePersonalVault);
            }
            finally
            {
                foreach (var response in responses)
                {
                    response.Dispose();
                }
            }
        }
        finally
        {
            foreach (var client in clients)
            {
                client.Dispose();
            }
        }
    }

    [Fact]
    public async Task EnsurePersonalVault_IsIdentityOnlyAndRequiresSettingsWrite()
    {
        await using var factory = new SettingsProvisioningFactory(connectionString);
        var path = $"/api/internal/users/authz-{Guid.NewGuid():N}/personal-vault";
        var request = new { workspaceId = Guid.NewGuid().ToString("D") };

        using var wrongServiceClient = CreateServiceClient(
            factory,
            OpenParrotServicePrincipals.Route,
            OpenParrotSecurity.ScopeSettingsWrite);
        using var wrongServiceResponse = await wrongServiceClient.PutAsJsonAsync(path, request, JsonOptions);
        Assert.Equal(HttpStatusCode.Forbidden, wrongServiceResponse.StatusCode);

        using var wrongScopeClient = CreateServiceClient(
            factory,
            OpenParrotServicePrincipals.Identity,
            OpenParrotSecurity.ScopeSettingsRead);
        using var wrongScopeResponse = await wrongScopeClient.PutAsJsonAsync(path, request, JsonOptions);
        Assert.Equal(HttpStatusCode.Forbidden, wrongScopeResponse.StatusCode);

        using var directAdminClient = factory.CreateClient();
        directAdminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueAccessToken(
                factory.Services.GetRequiredService<IConfiguration>(),
                "admin-user",
                "admin@example.test",
                "Admin",
                UserRole.Admin));
        using var directAdminResponse = await directAdminClient.PutAsJsonAsync(path, request, JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, directAdminResponse.StatusCode);
    }

    [Fact]
    public async Task UserErasure_PersistsHashedTombstone_AndBlocksLateProvisioning()
    {
        await using var factory = new SettingsProvisioningFactory(connectionString);
        using var client = CreateServiceClient(factory, OpenParrotServicePrincipals.Identity, OpenParrotSecurity.ScopeSettingsWrite);
        var userId = $"Erasure-Fence-{Guid.NewGuid():N}";
        var path = $"/api/internal/users/{userId}/personal-vault";

        using (var initialResponse = await client.PutAsJsonAsync(
                   path,
                   new { workspaceId = Guid.NewGuid().ToString("D") },
                   JsonOptions))
        {
            Assert.Equal(HttpStatusCode.OK, initialResponse.StatusCode);
        }

        var erasureRequest = new UserErasureDispatchRequest(
            $"erasure-{Guid.NewGuid():N}",
            userId,
            $"erased-{Guid.NewGuid():N}",
            100);
        await using (var erasureContext = CreateDbContext(connectionString))
        {
            var erasure = new UserErasureHandler(erasureContext);
            Assert.True((await erasure.EraseAsync(erasureRequest, CancellationToken.None)).Completed);
            Assert.True((await erasure.EraseAsync(erasureRequest, CancellationToken.None)).Completed);
        }

        using var lateResponse = await client.PutAsJsonAsync(
            path,
            new { workspaceId = Guid.NewGuid().ToString("D") },
            JsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, lateResponse.StatusCode);

        await using var verification = CreateDbContext(connectionString);
        Assert.Empty(await verification.UserWorkspaceProfiles.Where(x => x.UserId == userId).ToListAsync());
        var tombstone = Assert.Single(await verification.UserErasureTombstones.ToListAsync());
        var expectedHash = HashUserId(userId);
        Assert.Equal(expectedHash, tombstone.UserIdHash);
        Assert.Equal(64, tombstone.UserIdHash.Length);
        Assert.DoesNotContain(userId, tombstone.UserIdHash, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EnsurePersonalVault_RecreatesMissingTombstoneSchema_ForLegacyDatabase()
    {
        await using var factory = new SettingsProvisioningFactory(connectionString);
        using var client = CreateServiceClient(factory, OpenParrotServicePrincipals.Identity, OpenParrotSecurity.ScopeSettingsWrite);

        // Creating the client starts the host and applies its baseline migration;
        // now simulate a lazily-created workspace schema that predates tombstones.
        await using (var legacyContext = CreateDbContext(connectionString))
        {
            await legacyContext.Database.ExecuteSqlRawAsync("DROP TABLE \"UserErasureTombstones\"");
        }

        var userId = $"legacy-schema-{Guid.NewGuid():N}";
        using var response = await client.PutAsJsonAsync(
            $"/api/internal/users/{userId}/personal-vault",
            new { workspaceId = Guid.NewGuid().ToString("D") },
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var verification = CreateDbContext(connectionString);
        Assert.Empty(await verification.UserErasureTombstones.ToListAsync());
        Assert.Single(await verification.UserWorkspaceProfiles.Where(x => x.UserId == userId).ToListAsync());
    }

    [Fact]
    public async Task UserErasure_SerializesAheadOfConcurrentEnsure_OnTheSameAdvisoryFence()
    {
        await using var factory = new SettingsProvisioningFactory(connectionString);
        using var client = CreateServiceClient(factory, OpenParrotServicePrincipals.Identity, OpenParrotSecurity.ScopeSettingsWrite);
        var userId = $"concurrent-erasure-{Guid.NewGuid():N}";
        var path = $"/api/internal/users/{userId}/personal-vault";

        using (var initialResponse = await client.PutAsJsonAsync(
                   path,
                   new { workspaceId = Guid.NewGuid().ToString("D") },
                   JsonOptions))
        {
            Assert.Equal(HttpStatusCode.OK, initialResponse.StatusCode);
        }

        await using var blocker = new NpgsqlConnection(connectionString);
        await blocker.OpenAsync();
        await using var blockerTransaction = await blocker.BeginTransactionAsync();
        await using (var lockCommand = blocker.CreateCommand())
        {
            lockCommand.Transaction = blockerTransaction;
            lockCommand.CommandText = "LOCK TABLE \"UserAgentAssignments\" IN ACCESS EXCLUSIVE MODE";
            await lockCommand.ExecuteNonQueryAsync();
        }

        async Task<UserErasureDispatchResponse> EraseAsync()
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

        var erasureTask = EraseAsync();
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

        var ensureTask = client.PutAsJsonAsync(
            path,
            new { workspaceId = Guid.NewGuid().ToString("D") },
            JsonOptions);
        await Task.Delay(100);
        Assert.False(ensureTask.IsCompleted);

        await blockerTransaction.CommitAsync();
        Assert.True((await erasureTask.WaitAsync(TimeSpan.FromSeconds(10))).Completed);
        using var ensureResponse = await ensureTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.Conflict, ensureResponse.StatusCode);

        await using var verification = CreateDbContext(connectionString);
        Assert.Empty(await verification.UserWorkspaceProfiles.Where(x => x.UserId == userId).ToListAsync());
        Assert.True(await verification.UserErasureTombstones.AnyAsync(x => x.UserIdHash == userIdHash));
    }

    [Fact]
    public async Task PersonalVaultSettings_SeparatePreferencesFromPolicy_AndKeepTheFixedIdentity()
    {
        await using var factory = new SettingsProvisioningFactory(connectionString);
        const string userId = "personal-settings-owner";
        var workspaceId = Guid.NewGuid().ToString("D");
        using var identity = CreateServiceClient(factory, OpenParrotServicePrincipals.Identity, OpenParrotSecurity.ScopeSettingsWrite);
        Assert.Equal(HttpStatusCode.OK, (await identity.PutAsJsonAsync($"/api/internal/users/{userId}/personal-vault", new { workspaceId })).StatusCode);
        await using (var db = CreateDbContext(connectionString))
        {
            var current = await db.UserWorkspaceProfiles.SingleAsync(x => x.UserId == userId);
            current.DisplayName = "My existing notes";
            current.DisplayNameNormalized = "MY EXISTING NOTES";
            db.UserWorkspaceProfiles.Add(new UserWorkspaceProfileEntity {
                UserId = userId, WorkspaceId = Guid.NewGuid().ToString("D"), DisplayName = "Old project",
                DisplayNameNormalized = "OLD PROJECT", Enabled = true, AccessMode = "readWrite", UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var config = factory.Services.GetRequiredService<IConfiguration>();
        using var owner = factory.CreateClient();
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestJwt.IssueDelegatedToken(
            config, userId, UserRole.User, OpenParrotServicePrincipals.Connect, OpenParrotServicePrincipals.Settings,
            [OpenParrotCapabilities.VaultRead, OpenParrotCapabilities.VaultWrite, OpenParrotCapabilities.WorkspacesWrite], [$"user:{userId}"], "test-binding"));
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestJwt.IssueDelegatedToken(
            config, "admin", UserRole.Admin, OpenParrotServicePrincipals.Connect, OpenParrotServicePrincipals.Settings,
            [OpenParrotCapabilities.VaultWrite], [$"user:{userId}"], "test-binding"));
        var path = $"/api/settings/users/{userId}/vault";
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PutAsJsonAsync(path + "/policy", new PersonalVaultPolicy("none"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync(path + "/preferences", new { instructionsMarkdown = "test", agentAccessMode = "readWrite" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(path + "/policy", new PersonalVaultPolicy("none", ["Inbox"], ["Private"]))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync(path + "/preferences", new PersonalVaultPreferences("New instructions", "Inbox", null, "markdown"))).StatusCode);
        var profile = await owner.GetFromJsonAsync<UserVaultProfile>(path);
        Assert.NotNull(profile);
        Assert.Equal(workspaceId, profile.WorkspaceId);
        Assert.Equal("My existing notes", profile.DisplayName);
        Assert.True(profile.Enabled);
        Assert.True(profile.IsRuntimePersonalVault);
        Assert.Equal("readWrite", profile.AccessMode);
        Assert.Equal("none", profile.AgentAccessMode);
        Assert.Equal(["Private"], profile.DeniedFolders);
        Assert.Equal("New instructions", profile.InstructionsMarkdown);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PutAsJsonAsync(path, new UserVaultProfileUpsert(true, "readWrite"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync($"/api/settings/users/{userId}/workspaces", new UserWorkspaceCreateRequest("Another"))).StatusCode);
        await using var verify = CreateDbContext(connectionString);
        Assert.Equal(2, await verify.UserWorkspaceProfiles.CountAsync(x => x.UserId == userId));
        Assert.Single(await verify.UserWorkspaceProfiles.Where(x => x.UserId == userId && x.IsRuntimePersonalVault).ToArrayAsync());
    }

    private static HttpClient CreateServiceClient(
        SettingsProvisioningFactory factory,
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

    private sealed class SettingsProvisioningFactory(string connectionString) : WebApplicationFactory<SettingsStore>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("OpenParrot:SettingsConnectionString", connectionString);
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            builder.UseSetting(
                "OpenParrot:Security:InternalScopes",
                string.Join(',', OpenParrotSecurity.ScopeSettingsRead, OpenParrotSecurity.ScopeSettingsWrite));
            builder.UseSetting("OpenParrot:EgressBaseUrl", "http://egress.test");
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", OpenParrotJwt.DefaultIssuer);
        }
    }
}
