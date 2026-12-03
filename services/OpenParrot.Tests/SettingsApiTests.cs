using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenParrot.Settings.Data;
using OpenParrot.Settings.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed partial class SettingsApiTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private string _connectionString = null!;

    public async Task InitializeAsync() => _connectionString = await postgres.CreateDatabaseConnectionStringAsync("settings-api");

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ChatHistorySettings_Default_UpdateValidation_AndRuntimeRead_Work()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var defaultSettings = await client.GetFromJsonAsync<ChatHistorySettingsRecord>("/api/settings/chat-history", JsonOptions);
        Assert.NotNull(defaultSettings);
        Assert.True(defaultSettings!.WarningEnabled);
        Assert.Equal(80000, defaultSettings.WarningInputTokenThreshold);

        var invalidResponse = await client.PutAsJsonAsync("/api/settings/chat-history", new ChatHistorySettingsUpsert(true, 0), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);

        var updateResponse = await client.PutAsJsonAsync("/api/settings/chat-history", new ChatHistorySettingsUpsert(false, 64000), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updatedSettings = await updateResponse.Content.ReadFromJsonAsync<ChatHistorySettingsRecord>(JsonOptions);
        Assert.NotNull(updatedSettings);
        Assert.False(updatedSettings!.WarningEnabled);
        Assert.Equal(64000, updatedSettings.WarningInputTokenThreshold);

        var runtimeSettings = await client.GetFromJsonAsync<ChatHistorySettingsRecord>("/api/settings/runtime/chat-history", JsonOptions);
        Assert.NotNull(runtimeSettings);
        Assert.False(runtimeSettings!.WarningEnabled);
        Assert.Equal(64000, runtimeSettings.WarningInputTokenThreshold);
    }

    [Fact]
    public async Task AgentCrud_AndRuntimeSnapshot_Work()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-managed-workspaces-{Guid.NewGuid():N}");
        var personalWorkspaceRoot = Path.Combine(workspaceRoot, "user-alpha", "personal");
        Directory.CreateDirectory(personalWorkspaceRoot);

        await using var factory = new SettingsApiFactory(_connectionString, workspacesRootPath: workspaceRoot);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var scribeResponse = await client.PutAsJsonAsync("/api/settings/agents/scribe", new AgentConfigurationUpsert(
            DisplayName: "Scribe",
            Description: "Delegated note taker",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-5.4-mini"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, scribeResponse.StatusCode);

        var createJarvisResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new
        {
            displayName = "Jarvis",
            description = "Ops assistant",
            provider = LlmProviderKind.OpenAI,
            model = "gpt-5.4-mini",
            systemPrompt = "Legacy prompt must be ignored.",
            toolAllowlist = new[] { "clock", "settings_agent_config_read" }
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, createJarvisResponse.StatusCode);
        Assert.DoesNotContain("systemPrompt", await createJarvisResponse.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        var skillResponse = await client.PostAsJsonAsync("/api/settings/skills", new SkillCreate(
            Name: "weather",
            Description: "Weather skill",
            Markdown: "# Weather"), JsonOptions);
        Assert.Equal(HttpStatusCode.Created, skillResponse.StatusCode);

        var upsertResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            DisplayName: "Jarvis",
            Description: "Ops assistant",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-5.4-mini",
            ToolAllowlist:
            [
                "clock",
                "settings_agent_config_read",
                "settings_skill_read",
                "agent_delegate",
                "agent_delegation_status",
                "agent_delegation_plan",
                "agent_delegation_plan_append",
                "agent_delegation_plan_status",
            ])
        {
            SkillAllowlist = ["weather"],
            DelegationAllowlist = ["scribe"]
        }, JsonOptions);

        Assert.Equal(HttpStatusCode.OK, upsertResponse.StatusCode);

        var instructionsResponse = await client.PutAsJsonAsync(
            "/api/settings/agents/jarvis/documents/Markdown",
            new AgentDocumentUpsert("# Jarvis\n\nUse the database-backed instructions.", "markdown"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, instructionsResponse.StatusCode);

        var runtimeResponse = await client.GetAsync("/api/settings/agents/jarvis/runtime");
        Assert.Equal(HttpStatusCode.OK, runtimeResponse.StatusCode);
        var runtimeJson = await runtimeResponse.Content.ReadAsStringAsync();
        Assert.Contains("markdownDocument", runtimeJson, StringComparison.Ordinal);
        Assert.Contains("Use the database-backed instructions.", runtimeJson, StringComparison.Ordinal);
        Assert.DoesNotContain("memoryDocument", runtimeJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("systemPrompt", runtimeJson, StringComparison.OrdinalIgnoreCase);

        await using (var seedContext = new SettingsDbContext(
            new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(_connectionString).Options))
        {
            seedContext.UserWorkspaceProfiles.Add(new UserWorkspaceProfileEntity
            {
                UserId = "user-alpha",
                WorkspaceId = "11111111-1111-4111-8111-111111111111",
                DisplayName = "Personal",
                DisplayNameNormalized = "personal",
                IsRuntimePersonalVault = true,
                Enabled = true,
                AccessMode = "readWrite",
                InstructionsMarkdown = "Managed personal workspace.",
                DefaultInboxFolder = "Inbox",
                TemplatesFolder = null,
                AllowedWriteFoldersJson = "[\"Inbox\"]",
                DeniedFoldersJson = "[]",
                LinkStyle = "wikilink",
                ConflictPolicy = "append",
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await seedContext.SaveChangesAsync();
        }

        var getResponse = await client.GetAsync("/api/settings/users/user-alpha/vault");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);

        var fetched = await getResponse.Content.ReadFromJsonAsync<UserVaultProfile>(JsonOptions);
        Assert.NotNull(fetched);
        Assert.Equal("11111111-1111-4111-8111-111111111111", fetched!.WorkspaceId);
        Assert.True(Directory.Exists(personalWorkspaceRoot));
        Assert.Equal("Managed personal workspace.", fetched.InstructionsMarkdown);

        Directory.Delete(workspaceRoot, recursive: true);
    }

    [Fact]
    public async Task AgentKind_PersistsDefaultsFilters_AndSurvivesRename()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var userResponse = await client.PutAsJsonAsync("/api/settings/agents/user-helper", new AgentConfigurationUpsert(
            "User Helper",
            "Visible assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, userResponse.StatusCode);
        var userAgent = await userResponse.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);
        Assert.Equal(AgentKind.UserAgent, userAgent!.Kind);

        var backofficeResponse = await client.PutAsJsonAsync("/api/settings/agents/backoffice-helper", new AgentConfigurationUpsert(
            "Backoffice Helper",
            "Workflow worker",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini")
        {
            Kind = AgentKind.BackofficeAgent
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, backofficeResponse.StatusCode);
        var backofficeAgent = await backofficeResponse.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);
        Assert.Equal(AgentKind.BackofficeAgent, backofficeAgent!.Kind);

        var userAgents = await client.GetFromJsonAsync<IReadOnlyList<AgentConfigurationSummary>>("/api/settings/agents?agentKind=UserAgent", JsonOptions);
        Assert.Equal(["user-helper"], userAgents!.Select(x => x.AgentId).ToArray());

        var backofficeAgents = await client.GetFromJsonAsync<IReadOnlyList<AgentConfigurationSummary>>("/api/settings/agents?agentKind=BackofficeAgent", JsonOptions);
        Assert.Equal(["backoffice-helper"], backofficeAgents!.Select(x => x.AgentId).ToArray());

        var renameResponse = await client.PutAsJsonAsync("/api/settings/agents/backoffice-renamed", new AgentConfigurationUpsert(
            "Backoffice Helper",
            "Workflow worker",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini")
        {
            PreviousAgentId = "backoffice-helper",
            Kind = AgentKind.BackofficeAgent
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, renameResponse.StatusCode);
        var renamed = await renameResponse.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);
        Assert.Equal("backoffice-renamed", renamed!.AgentId);
        Assert.Equal(AgentKind.BackofficeAgent, renamed.Kind);
    }

    [Fact]
    public async Task AgentSecondaryLlm_ValidatesPersistsAndFlowsToRuntimeSnapshot()
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var partialPairResponse = await client.PutAsJsonAsync("/api/settings/agents/failover-partial", new AgentConfigurationUpsert(
            "Partial",
            "Invalid partial fallback",
            LlmProviderKind.Ollama,
            "llama3.2")
        {
            SecondaryProvider = LlmProviderKind.OpenRouter
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, partialPairResponse.StatusCode);

        var duplicatePairResponse = await client.PutAsJsonAsync("/api/settings/agents/failover-duplicate", new AgentConfigurationUpsert(
            "Duplicate",
            "Invalid duplicate fallback",
            LlmProviderKind.Ollama,
            "llama3.2")
        {
            SecondaryProvider = LlmProviderKind.Ollama,
            SecondaryModel = "llama3.2"
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, duplicatePairResponse.StatusCode);

        var invalidModelResponse = await client.PutAsJsonAsync("/api/settings/agents/failover-invalid-model", new AgentConfigurationUpsert(
            "Invalid model",
            "Invalid secondary model",
            LlmProviderKind.Ollama,
            "llama3.2")
        {
            SecondaryProvider = LlmProviderKind.OpenRouter,
            SecondaryModel = "not-enabled"
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, invalidModelResponse.StatusCode);

        var createResponse = await client.PutAsJsonAsync("/api/settings/agents/failover-agent", new AgentConfigurationUpsert(
            "Failover Agent",
            "Uses a remote secondary when Ollama is unavailable",
            LlmProviderKind.Ollama,
            "llama3.2")
        {
            SecondaryProvider = LlmProviderKind.OpenRouter,
            SecondaryModel = "openai/gpt-4o-mini"
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);
        Assert.NotNull(created);
        Assert.Equal(LlmProviderKind.OpenRouter, created!.SecondaryProvider);
        Assert.Equal("openai/gpt-4o-mini", created.SecondaryModel);

        var runtime = await client.GetFromJsonAsync<AgentRuntimeSettingsDocument>(
            "/api/settings/agents/failover-agent/runtime",
            JsonOptions);
        Assert.NotNull(runtime);
        Assert.Equal(LlmProviderKind.OpenRouter, runtime!.Agent.SecondaryProvider);
        Assert.Equal("openai/gpt-4o-mini", runtime.Agent.SecondaryModel);

        var renameResponse = await client.PutAsJsonAsync("/api/settings/agents/failover-renamed", new AgentConfigurationUpsert(
            "Failover Renamed",
            "Uses a remote secondary when Ollama is unavailable",
            LlmProviderKind.Ollama,
            "llama3.2")
        {
            PreviousAgentId = "failover-agent",
            SecondaryProvider = LlmProviderKind.OpenRouter,
            SecondaryModel = "openai/gpt-4o-mini"
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, renameResponse.StatusCode);
        var renamed = await renameResponse.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);
        Assert.NotNull(renamed);
        Assert.Equal(LlmProviderKind.OpenRouter, renamed!.SecondaryProvider);
        Assert.Equal("openai/gpt-4o-mini", renamed.SecondaryModel);

        var clearResponse = await client.PutAsJsonAsync("/api/settings/agents/failover-renamed", new AgentConfigurationUpsert(
            "Failover Renamed",
            "Fallback cleared",
            LlmProviderKind.Ollama,
            "llama3.2"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, clearResponse.StatusCode);
        var cleared = await clearResponse.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);
        Assert.NotNull(cleared);
        Assert.Null(cleared!.SecondaryProvider);
        Assert.Null(cleared.SecondaryModel);
    }

    [Fact]
    public async Task UserWorkspaceProfiles_PublicCreationAndIdentityChangesAreRetired()
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/settings/users/user-alpha/workspaces",
            new UserWorkspaceCreateRequest("Extra"), JsonOptions)).StatusCode);
        var id = Guid.NewGuid().ToString("D");
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"/api/settings/users/user-alpha/workspaces/{id}",
            new UserWorkspaceUpdateRequest(true, true, "readWrite"), JsonOptions)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/settings/users/user-alpha/workspaces/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/settings/users/user-alpha/vault")).StatusCode);
    }

#if false // Removed path-addressed legacy behavior; P1-07 is covered by UUID workspace tests.
    [Fact]
    public async Task UserVaultProfile_RejectsRootOutsideServerManagedUserDirectory()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-managed-workspaces-{Guid.NewGuid():N}");
        var attackerSelectedRoot = Path.Combine(Path.GetTempPath(), $"openparrot-attacker-selected-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspaceRoot);

        try
        {
            await using var factory = new SettingsApiFactory(_connectionString, workspacesRootPath: workspaceRoot);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            var response = await client.PutAsJsonAsync(
                "/api/settings/users/vault-root-attacker/vault",
                new UserVaultProfileUpsert(
                    Enabled: true,
                    VaultRootPath: attackerSelectedRoot,
                    AccessMode: "readWrite"),
                JsonOptions);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("server-managed", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(attackerSelectedRoot));
        }
        finally
        {
            Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task UnsafeWorkspaceProfile_IsQuarantinedAndDeletionDoesNotTouchExternalDirectory()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-managed-workspaces-{Guid.NewGuid():N}");
        var externalRoot = Path.Combine(Path.GetTempPath(), $"openparrot-quarantined-workspace-{Guid.NewGuid():N}");
        var sentinelPath = Path.Combine(externalRoot, "must-survive.txt");
        Directory.CreateDirectory(workspaceRoot);
        Directory.CreateDirectory(externalRoot);
        await File.WriteAllTextAsync(sentinelPath, "do not delete");

        try
        {
            await using var factory = new SettingsApiFactory(_connectionString, workspacesRootPath: workspaceRoot);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            await using (var seedContext = new SettingsDbContext(
                new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(_connectionString).Options))
            {
                seedContext.UserWorkspaceProfiles.Add(new UserWorkspaceProfileEntity
                {
                    UserId = "quarantined-user",
                    WorkspaceId = "unsafe",
                    DisplayName = "Unsafe",
                    DisplayNameNormalized = "UNSAFE",
                    IsRuntimePersonalVault = true,
                    Enabled = true,
                    VaultRootPath = externalRoot,
                    AccessMode = "readWrite",
                    InstructionsMarkdown = string.Empty,
                    AllowedWriteFoldersJson = "[]",
                    DeniedFoldersJson = "[]",
                    LinkStyle = "wikilink",
                    ConflictPolicy = "append",
                    UpdatedAt = DateTimeOffset.UtcNow
                });
                await seedContext.SaveChangesAsync();
            }

            var listResponse = await client.GetAsync("/api/settings/users/quarantined-user/workspaces");
            Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
            var profiles = await listResponse.Content.ReadFromJsonAsync<IReadOnlyList<UserWorkspaceProfile>>(JsonOptions);
            var quarantined = Assert.Single(profiles!);
            Assert.False(quarantined.Enabled);
            Assert.False(quarantined.IsRuntimePersonalVault);

            var deleteResponse = await client.DeleteAsync("/api/settings/users/quarantined-user/workspaces/unsafe");
            Assert.Equal(HttpStatusCode.BadRequest, deleteResponse.StatusCode);
            Assert.True(File.Exists(sentinelPath));
        }
        finally
        {
            Directory.Delete(workspaceRoot, recursive: true);
            Directory.Delete(externalRoot, recursive: true);
        }
    }

    [Fact]
    public async Task UserWorkspaceProfiles_DistinctFormerlyCollidingUserIds_GetDistinctManagedRoots()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-managed-workspaces-{Guid.NewGuid():N}");
        var token = Guid.NewGuid().ToString("N");
        var firstUserId = $"collision+{token}@example.com";
        var secondUserId = $"collision-{token}-example-com";
        Directory.CreateDirectory(workspaceRoot);

        try
        {
            await using var factory = new SettingsApiFactory(_connectionString, workspacesRootPath: workspaceRoot);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            var firstResponse = await client.PostAsJsonAsync(
                $"/api/settings/users/{Uri.EscapeDataString(firstUserId)}/workspaces",
                new UserWorkspaceCreateRequest(Name: "Personal"),
                JsonOptions);
            var secondResponse = await client.PostAsJsonAsync(
                $"/api/settings/users/{Uri.EscapeDataString(secondUserId)}/workspaces",
                new UserWorkspaceCreateRequest(Name: "Personal"),
                JsonOptions);

            Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
            Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
            var firstProfile = await firstResponse.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions);
            var secondProfile = await secondResponse.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions);
            Assert.NotNull(firstProfile);
            Assert.NotNull(secondProfile);
            Assert.NotEqual(firstProfile!.VaultRootPath, secondProfile!.VaultRootPath);
            Assert.NotEqual(
                Path.GetDirectoryName(firstProfile.VaultRootPath),
                Path.GetDirectoryName(secondProfile.VaultRootPath));
            Assert.False(Directory.Exists(firstProfile.VaultRootPath));
            Assert.False(Directory.Exists(secondProfile.VaultRootPath));
        }
        finally
        {
            Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task CollidingLegacyUserRoots_AreQuarantinedInsteadOfAssignedToEitherUser()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-managed-workspaces-{Guid.NewGuid():N}");
        var token = Guid.NewGuid().ToString("N");
        var firstUserId = $"collision+{token}@example.com";
        var secondUserId = $"collision-{token}-example-com";
        var sharedLegacyRoot = Path.Combine(workspaceRoot, secondUserId, "personal-vault");
        var sentinelPath = Path.Combine(sharedLegacyRoot, "must-remain.txt");
        Directory.CreateDirectory(sharedLegacyRoot);
        await File.WriteAllTextAsync(sentinelPath, "ambiguous ownership");

        try
        {
            await using var factory = new SettingsApiFactory(_connectionString, workspacesRootPath: workspaceRoot);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            await using (var seedContext = new SettingsDbContext(
                new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(_connectionString).Options))
            {
                foreach (var userId in new[] { firstUserId, secondUserId })
                {
                    seedContext.UserVaultProfiles.Add(new UserVaultProfileEntity
                    {
                        UserId = userId,
                        Enabled = true,
                        VaultRootPath = sharedLegacyRoot,
                        AccessMode = "readWrite",
                        InstructionsMarkdown = string.Empty,
                        AllowedWriteFoldersJson = "[]",
                        DeniedFoldersJson = "[]",
                        LinkStyle = "wikilink",
                        ConflictPolicy = "append",
                        UpdatedAt = DateTimeOffset.UtcNow
                    });
                }

                await seedContext.SaveChangesAsync();
            }

            foreach (var userId in new[] { firstUserId, secondUserId })
            {
                var response = await client.GetAsync($"/api/settings/users/{Uri.EscapeDataString(userId)}/vault");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var profile = await response.Content.ReadFromJsonAsync<UserVaultProfile>(JsonOptions);
                Assert.NotNull(profile);
                Assert.False(profile!.Enabled);
                Assert.Equal(sharedLegacyRoot, profile.VaultRootPath);
            }

            Assert.True(File.Exists(sentinelPath));
            await using var verifyContext = new SettingsDbContext(
                new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(_connectionString).Options);
            var persisted = await verifyContext.UserVaultProfiles
                .Where(profile => profile.UserId == firstUserId || profile.UserId == secondUserId)
                .ToListAsync();
            Assert.Equal(2, persisted.Count);
            Assert.All(persisted, profile => Assert.False(profile.Enabled));
            Assert.All(persisted, profile => Assert.Equal(sharedLegacyRoot, profile.VaultRootPath));
        }
        finally
        {
            Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task UnsafeLegacyUserVaultProfile_IsQuarantinedWithoutTouchingExternalDirectory()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-managed-workspaces-{Guid.NewGuid():N}");
        var externalRoot = Path.Combine(Path.GetTempPath(), $"openparrot-unsafe-legacy-vault-{Guid.NewGuid():N}");
        var sentinelPath = Path.Combine(externalRoot, "must-survive.txt");
        var userId = $"unsafe-legacy-{Guid.NewGuid():N}";
        Directory.CreateDirectory(workspaceRoot);
        Directory.CreateDirectory(externalRoot);
        await File.WriteAllTextAsync(sentinelPath, "do not delete");

        try
        {
            await using var factory = new SettingsApiFactory(_connectionString, workspacesRootPath: workspaceRoot);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            await using (var seedContext = new SettingsDbContext(
                new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(_connectionString).Options))
            {
                seedContext.UserVaultProfiles.Add(new UserVaultProfileEntity
                {
                    UserId = userId,
                    Enabled = true,
                    VaultRootPath = externalRoot,
                    AccessMode = "readWrite",
                    InstructionsMarkdown = string.Empty,
                    AllowedWriteFoldersJson = "[]",
                    DeniedFoldersJson = "[]",
                    LinkStyle = "wikilink",
                    ConflictPolicy = "append",
                    UpdatedAt = DateTimeOffset.UtcNow
                });
                await seedContext.SaveChangesAsync();
            }

            var getResponse = await client.GetAsync($"/api/settings/users/{userId}/vault");
            Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
            var profile = await getResponse.Content.ReadFromJsonAsync<UserVaultProfile>(JsonOptions);
            Assert.NotNull(profile);
            Assert.False(profile!.Enabled);
            Assert.Equal(externalRoot, profile.VaultRootPath);
            Assert.True(File.Exists(sentinelPath));

            await using var verifyContext = new SettingsDbContext(
                new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(_connectionString).Options);
            var persisted = await verifyContext.UserVaultProfiles.SingleAsync(x => x.UserId == userId);
            Assert.False(persisted.Enabled);
            Assert.Equal(externalRoot, persisted.VaultRootPath);
        }
        finally
        {
            Directory.Delete(workspaceRoot, recursive: true);
            Directory.Delete(externalRoot, recursive: true);
        }
    }

    [Fact]
    public async Task SafeLegacyUserVaultProfile_IsMigratedToCollisionSafeManagedRoot()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-managed-workspaces-{Guid.NewGuid():N}");
        var userId = $"legacy-safe-{Guid.NewGuid():N}";
        var legacyRoot = Path.Combine(workspaceRoot, userId, "personal-vault");
        var legacySentinelPath = Path.Combine(legacyRoot, "preserve.txt");
        Directory.CreateDirectory(legacyRoot);
        await File.WriteAllTextAsync(legacySentinelPath, "preserve me");

        try
        {
            await using var factory = new SettingsApiFactory(_connectionString, workspacesRootPath: workspaceRoot);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            await using (var seedContext = new SettingsDbContext(
                new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(_connectionString).Options))
            {
                seedContext.UserVaultProfiles.Add(new UserVaultProfileEntity
                {
                    UserId = userId,
                    Enabled = true,
                    VaultRootPath = legacyRoot,
                    AccessMode = "readWrite",
                    InstructionsMarkdown = "Legacy settings.",
                    AllowedWriteFoldersJson = "[]",
                    DeniedFoldersJson = "[]",
                    LinkStyle = "wikilink",
                    ConflictPolicy = "append",
                    UpdatedAt = DateTimeOffset.UtcNow
                });
                await seedContext.SaveChangesAsync();
            }

            var getResponse = await client.GetAsync($"/api/settings/users/{userId}/vault");
            Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
            var profile = await getResponse.Content.ReadFromJsonAsync<UserVaultProfile>(JsonOptions);
            Assert.NotNull(profile);
            Assert.True(profile!.Enabled);
            Assert.NotEqual(legacyRoot, profile.VaultRootPath);
            Assert.Equal("personal-vault", Path.GetFileName(profile.VaultRootPath));
            Assert.True(Directory.Exists(legacyRoot));
            Assert.True(File.Exists(Path.Combine(legacyRoot, "preserve.txt")));
            Assert.False(Directory.Exists(profile.VaultRootPath));

            await using var verifyContext = new SettingsDbContext(
                new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(_connectionString).Options);
            var persistedPath = await verifyContext.UserVaultProfiles
                .Where(x => x.UserId == userId)
                .Select(x => x.VaultRootPath)
                .SingleAsync();
            Assert.Equal(profile.VaultRootPath, persistedPath);
        }
        finally
        {
            Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task DeletingSafeManagedWorkspace_RemovesOnlyItsDerivedDirectory()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-managed-workspaces-{Guid.NewGuid():N}");
        var userId = $"delete-safe-{Guid.NewGuid():N}";
        Directory.CreateDirectory(workspaceRoot);

        try
        {
            await using var factory = new SettingsApiFactory(_connectionString, workspacesRootPath: workspaceRoot);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            var createResponse = await client.PostAsJsonAsync(
                $"/api/settings/users/{userId}/workspaces",
                new UserWorkspaceCreateRequest(Name: "Delete Me"),
                JsonOptions);
            Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
            var profile = await createResponse.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions);
            Assert.NotNull(profile);

            var managedSentinelPath = Path.Combine(profile!.VaultRootPath, "delete-me.txt");
            var siblingRoot = Path.Combine(Path.GetDirectoryName(profile.VaultRootPath)!, "must-remain");
            var siblingSentinelPath = Path.Combine(siblingRoot, "keep-me.txt");
            Directory.CreateDirectory(profile.VaultRootPath);
            await File.WriteAllTextAsync(managedSentinelPath, "delete me");
            Directory.CreateDirectory(siblingRoot);
            await File.WriteAllTextAsync(siblingSentinelPath, "keep me");

            var deleteResponse = await client.DeleteAsync(
                $"/api/settings/users/{userId}/workspaces/{profile.WorkspaceId}");

            Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);
            Assert.True(Directory.Exists(profile.VaultRootPath));
            Assert.True(File.Exists(managedSentinelPath));
            Assert.True(File.Exists(siblingSentinelPath));
        }
        finally
        {
            Directory.Delete(workspaceRoot, recursive: true);
        }
    }

#endif
    [Fact]
    public async Task UserWorkspaceProfiles_LegacyDisableCannotReassignThePersonalVault()
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var id = Guid.NewGuid().ToString("D");
        await using (var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(_connectionString).Options))
        {
            db.UserWorkspaceProfiles.AddRange(
                new UserWorkspaceProfileEntity { UserId = "user-alpha", WorkspaceId = id, DisplayName = "Personal", DisplayNameNormalized = "PERSONAL", IsRuntimePersonalVault = true, Enabled = true, UpdatedAt = DateTimeOffset.UtcNow },
                new UserWorkspaceProfileEntity { UserId = "user-alpha", WorkspaceId = Guid.NewGuid().ToString("D"), DisplayName = "Old", DisplayNameNormalized = "OLD", Enabled = true, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"/api/settings/users/user-alpha/workspaces/{id}",
            new UserWorkspaceUpdateRequest(false, false, "readWrite"), JsonOptions)).StatusCode);
        var profile = await client.GetFromJsonAsync<UserVaultProfile>("/api/settings/users/user-alpha/vault", JsonOptions);
        Assert.NotNull(profile);
        Assert.Equal(id, profile.WorkspaceId);
        Assert.True(profile.Enabled);
    }

    [Fact]
    public async Task UserVaultProfile_DoesNotElectALegacyWorkspaceDuringReads()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-managed-workspaces-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspaceRoot);

        await using var factory = new SettingsApiFactory(_connectionString, workspacesRootPath: workspaceRoot);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var alphaId = "11111111-1111-4111-8111-111111111111";
        var zetaId = "22222222-2222-4222-8222-222222222222";

        await using (var seedContext = new SettingsDbContext(
            new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(_connectionString).Options))
        {
            seedContext.UserWorkspaceProfiles.AddRange(
                new UserWorkspaceProfileEntity
                {
                    UserId = "user-alpha",
                    WorkspaceId = zetaId,
                    DisplayName = "Zeta Notes",
                    DisplayNameNormalized = "ZETA NOTES",
                    IsRuntimePersonalVault = false,
                    Enabled = true,
                    AccessMode = "readWrite",
                    InstructionsMarkdown = "Zeta workspace.",
                    DefaultInboxFolder = "Inbox",
                    TemplatesFolder = null,
                    AllowedWriteFoldersJson = "[\"Inbox\"]",
                    DeniedFoldersJson = "[]",
                    LinkStyle = "wikilink",
                    ConflictPolicy = "append",
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                new UserWorkspaceProfileEntity
                {
                    UserId = "user-alpha",
                    WorkspaceId = alphaId,
                    DisplayName = "Alpha Notes",
                    DisplayNameNormalized = "ALPHA NOTES",
                    IsRuntimePersonalVault = false,
                    Enabled = true,
                    AccessMode = "readWrite",
                    InstructionsMarkdown = "Alpha workspace.",
                    DefaultInboxFolder = "Inbox",
                    TemplatesFolder = null,
                    AllowedWriteFoldersJson = "[\"Inbox\"]",
                    DeniedFoldersJson = "[]",
                    LinkStyle = "wikilink",
                    ConflictPolicy = "append",
                    UpdatedAt = DateTimeOffset.UtcNow
                });
            await seedContext.SaveChangesAsync();
        }

        var getResponse = await client.GetAsync("/api/settings/users/user-alpha/vault");
        Assert.Equal(HttpStatusCode.NotFound, getResponse.StatusCode);

        await using (var verifyContext = new SettingsDbContext(
            new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(_connectionString).Options))
        {
            var selectedWorkspaceIds = await verifyContext.UserWorkspaceProfiles
                .Where(x => x.UserId == "user-alpha" && x.IsRuntimePersonalVault)
                .OrderBy(x => x.WorkspaceId)
                .Select(x => x.WorkspaceId)
                .ToListAsync();

            Assert.Empty(selectedWorkspaceIds);
        }

        Directory.Delete(workspaceRoot, recursive: true);    }

    [Fact]
    public async Task JobCrud_LeavesJobsOutOfAgentDocuments()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);

        var createResponse = await client.PostAsJsonAsync("/api/settings/jobs", new SettingsJobCreate(
            AgentId: "jarvis",
            JobId: "morning-briefing",
            Name: "Morning Briefing",
            Description: "Daily summary",
            Schedule: "0 7 * * *",
            Message: "Create the daily briefing",
            TimeZone: "Europe/Berlin"), JsonOptions);

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var jobsDocumentResponse = await client.GetAsync("/api/settings/agents/jarvis/documents/Jobs");
    Assert.Equal(HttpStatusCode.NotFound, jobsDocumentResponse.StatusCode);

    var listResponse = await client.GetAsync("/api/settings/agents/jarvis/documents");
    var documents = await listResponse.Content.ReadFromJsonAsync<IReadOnlyList<AgentDocumentRecord>>(JsonOptions);
    Assert.NotNull(documents);
    Assert.DoesNotContain(documents!, document => document.DocumentType == AgentDocumentType.Jobs);

        var deleteResponse = await client.DeleteAsync("/api/settings/jobs/jarvis/morning-briefing");
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        var deletedDocumentResponse = await client.GetAsync("/api/settings/agents/jarvis/documents/Jobs");
        Assert.Equal(HttpStatusCode.NotFound, deletedDocumentResponse.StatusCode);
    }

    [Fact]
    public async Task Jobs_DefaultCreatorUserId_IsLocalAdmin_ForInternalCreates()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);

        var createResponse = await client.PostAsJsonAsync("/api/settings/jobs", new SettingsJobCreate(
            AgentId: "jarvis",
            JobId: "ops-digest",
            Name: "Ops Digest",
            Description: "Daily operations digest",
            Schedule: "0 7 * * *",
            Message: "Prepare the digest"), JsonOptions);

        var created = await createResponse.Content.ReadFromJsonAsync<SettingsJobRecord>(JsonOptions);

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        Assert.NotNull(created);
        Assert.Equal("local-admin", created!.CreatorUserId);
    }

    [Fact]
    public async Task Jobs_List_CanBeFiltered_ByCreatorUserId()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);

        await client.PostAsJsonAsync("/api/settings/jobs", new SettingsJobCreate(
            AgentId: "jarvis",
            JobId: "briefing-alpha",
            Name: "Briefing Alpha",
            Description: "Alpha summary",
            Schedule: "0 8 * * *",
            Message: "Create alpha summary",
            CreatorUserId: "user-alpha"), JsonOptions);

        await client.PostAsJsonAsync("/api/settings/jobs", new SettingsJobCreate(
            AgentId: "jarvis",
            JobId: "briefing-beta",
            Name: "Briefing Beta",
            Description: "Beta summary",
            Schedule: "0 9 * * *",
            Message: "Create beta summary",
            CreatorUserId: "user-beta"), JsonOptions);

        var response = await client.GetAsync("/api/settings/jobs?creatorUserId=user-alpha");
        var jobs = await response.Content.ReadFromJsonAsync<IReadOnlyList<SettingsJobRecord>>(JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(jobs);
        var job = Assert.Single(jobs!);
        Assert.Equal("briefing-alpha", job.JobId);
        Assert.Equal("user-alpha", job.CreatorUserId);
    }

    [Fact]
    public async Task DeletionImpact_ReportsOnlyLiveStructuredReferences_AndSummarizesHiddenOnes()
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var skillName = $"impact-skill-{Guid.NewGuid():N}";
        var visibleAgentId = $"impact-visible-{Guid.NewGuid():N}";
        var hiddenAgentId = $"impact-hidden-{Guid.NewGuid():N}";
        var workflowId = $"impact-workflow-{Guid.NewGuid():N}";
        await client.PostAsJsonAsync("/api/settings/skills", new SkillCreate(
            skillName,
            "Deletion impact skill",
            "# Impact"), JsonOptions);
        foreach (var (agentId, displayName) in new[] { (visibleAgentId, "Visible Agent"), (hiddenAgentId, "Hidden Agent") })
        {
            var agentResponse = await client.PutAsJsonAsync($"/api/settings/agents/{agentId}", new AgentConfigurationUpsert(
                displayName,
                "Deletion impact test agent",
                LlmProviderKind.OpenAI,
                "gpt-5.4-mini")
            {
                SkillAllowlist = [skillName]
            }, JsonOptions);
            Assert.Equal(HttpStatusCode.OK, agentResponse.StatusCode);
        }

        var assignmentResponse = await client.PutAsJsonAsync(
            "/api/settings/users/impact-viewer/agents",
            new UserAgentAssignmentsUpsert([visibleAgentId]),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, assignmentResponse.StatusCode);

        var visibleJobResponse = await client.PostAsJsonAsync("/api/settings/jobs", new SettingsJobCreate(
            visibleAgentId,
            "visible-workflow-job",
            "Visible workflow job",
            "Visible reference",
            "0 8 * * *",
            "Run workflow",
            CreatorUserId: "impact-viewer",
            ExecutionMode: JobExecutionMode.DelegationTemplate,
            DelegationTemplateId: workflowId), JsonOptions);
        Assert.Equal(HttpStatusCode.Created, visibleJobResponse.StatusCode);
        var hiddenJobResponse = await client.PostAsJsonAsync("/api/settings/jobs", new SettingsJobCreate(
            hiddenAgentId,
            "hidden-workflow-job",
            "Hidden workflow job",
            "Hidden reference",
            "0 9 * * *",
            "Run workflow",
            Enabled: false,
            CreatorUserId: "another-viewer",
            ExecutionMode: JobExecutionMode.DelegationTemplate,
            DelegationTemplateId: workflowId), JsonOptions);
        Assert.Equal(HttpStatusCode.Created, hiddenJobResponse.StatusCode);

        var skillImpact = await client.GetFromJsonAsync<DeletionImpact>(
            $"/api/settings/skills/{skillName}/deletion-impact?viewerUserId=impact-viewer&viewerIsAdmin=false",
            JsonOptions);
        Assert.NotNull(skillImpact);
        Assert.Equal(2, skillImpact!.TotalReferenceCount);
        Assert.Equal(1, skillImpact.HiddenReferenceCount);
        Assert.Equal(visibleAgentId, Assert.Single(skillImpact.References).ResourceId);

        var workflowImpact = await client.GetFromJsonAsync<DeletionImpact>(
            $"/api/settings/plan-templates/{workflowId}/deletion-impact?viewerUserId=impact-viewer&viewerIsAdmin=false",
            JsonOptions);
        Assert.NotNull(workflowImpact);
        Assert.Equal(2, workflowImpact!.TotalReferenceCount);
        Assert.Equal(1, workflowImpact.HiddenReferenceCount);
        var visibleJob = Assert.Single(workflowImpact.References);
        Assert.Equal("visible-workflow-job", visibleJob.ResourceId);
        Assert.Equal("Active scheduled job", visibleJob.Detail);

        var jobImpact = await client.GetFromJsonAsync<DeletionImpact>(
            $"/api/settings/jobs/{visibleAgentId}/visible-workflow-job/deletion-impact",
            JsonOptions);
        Assert.NotNull(jobImpact);
        Assert.Equal(DeletionResourceTypes.Job, jobImpact!.ResourceType);
        Assert.Empty(jobImpact.References);
        Assert.Equal(0, jobImpact.TotalReferenceCount);
    }

    [Fact]
    public async Task UserAgentAssignments_FilterVisibleAgents_AndRejectForeignPrivateAgents()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        await client.PutAsJsonAsync("/api/settings/agents/shared-helper", new AgentConfigurationUpsert(
            "Shared Helper",
            "Shared agent",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini")
        {
            OwnerUserIdSpecified = true,
            OwnerUserId = null
        }, JsonOptions);

        await client.PutAsJsonAsync("/api/settings/agents/alice-private", new AgentConfigurationUpsert(
            "Alice Private",
            "Alice only",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini")
        {
            OwnerUserIdSpecified = true,
            OwnerUserId = "user-alice"
        }, JsonOptions);

        await client.PutAsJsonAsync("/api/settings/agents/bob-private", new AgentConfigurationUpsert(
            "Bob Private",
            "Bob only",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini")
        {
            OwnerUserIdSpecified = true,
            OwnerUserId = "user-bob"
        }, JsonOptions);

        var assignmentResponse = await client.PutAsJsonAsync(
            "/api/settings/users/user-alice/agents",
            new UserAgentAssignmentsUpsert(["shared-helper", "alice-private"]),
            JsonOptions);
        var assignment = await assignmentResponse.Content.ReadFromJsonAsync<UserAgentAssignmentsRecord>(JsonOptions);

        Assert.Equal(HttpStatusCode.OK, assignmentResponse.StatusCode);
        Assert.NotNull(assignment);
        Assert.Equal(["alice-private", "shared-helper"], assignment!.AgentIds.OrderBy(x => x).ToArray());

        var listResponse = await client.GetAsync("/api/settings/agents?forUserId=user-alice");
        var visibleAgents = await listResponse.Content.ReadFromJsonAsync<IReadOnlyList<AgentConfigurationSummary>>(JsonOptions);

        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        Assert.NotNull(visibleAgents);
        Assert.Equal(["alice-private", "shared-helper"], visibleAgents!.Select(x => x.AgentId).OrderBy(x => x).ToArray());

        var visibleGet = await client.GetAsync("/api/settings/agents/shared-helper?forUserId=user-alice");
        Assert.Equal(HttpStatusCode.OK, visibleGet.StatusCode);

        var hiddenGet = await client.GetAsync("/api/settings/agents/bob-private?forUserId=user-alice");
        Assert.Equal(HttpStatusCode.NotFound, hiddenGet.StatusCode);

        var invalidAssignmentResponse = await client.PutAsJsonAsync(
            "/api/settings/users/user-alice/agents",
            new UserAgentAssignmentsUpsert(["bob-private"]),
            JsonOptions);
        var invalidAssignmentBody = await invalidAssignmentResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, invalidAssignmentResponse.StatusCode);
        Assert.Contains("privately owned by another user", invalidAssignmentBody, StringComparison.Ordinal);

        await client.PutAsJsonAsync("/api/settings/agents/legacy-worker", new AgentConfigurationUpsert(
            "Legacy Worker",
            "Existing assignment that becomes backoffice-only",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);

        var initialLegacyAssignmentResponse = await client.PutAsJsonAsync(
            "/api/settings/users/user-alice/agents",
            new UserAgentAssignmentsUpsert(["legacy-worker"]),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, initialLegacyAssignmentResponse.StatusCode);

        await client.PutAsJsonAsync("/api/settings/agents/legacy-worker", new AgentConfigurationUpsert(
            "Legacy Worker",
            "Existing assignment that becomes backoffice-only",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini")
        {
            Kind = AgentKind.BackofficeAgent
        }, JsonOptions);

        var preservedLegacyAssignmentResponse = await client.PutAsJsonAsync(
            "/api/settings/users/user-alice/agents",
            new UserAgentAssignmentsUpsert(["legacy-worker"]),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, preservedLegacyAssignmentResponse.StatusCode);

        var newBackofficeAssignmentResponse = await client.PutAsJsonAsync(
            "/api/settings/users/user-bob/agents",
            new UserAgentAssignmentsUpsert(["legacy-worker"]),
            JsonOptions);
        var newBackofficeAssignmentBody = await newBackofficeAssignmentResponse.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, newBackofficeAssignmentResponse.StatusCode);
        Assert.Contains("cannot be assigned to users", newBackofficeAssignmentBody, StringComparison.Ordinal);

        var removeLegacyAssignmentResponse = await client.PutAsJsonAsync(
            "/api/settings/users/user-alice/agents",
            new UserAgentAssignmentsUpsert([]),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, removeLegacyAssignmentResponse.StatusCode);
    }

    [Fact]
    public async Task UserAgentAssignments_Endpoints_Recover_WhenLegacyDatabaseIsMissingAssignmentTable()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        await client.PutAsJsonAsync("/api/settings/agents/shared-helper", new AgentConfigurationUpsert(
            "Shared Helper",
            "Shared agent",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini")
        {
            OwnerUserIdSpecified = true,
            OwnerUserId = null
        }, JsonOptions);

        using (var connection = new NpgsqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE IF EXISTS \"UserAgentAssignments\";";
            await command.ExecuteNonQueryAsync();
        }

        var getResponse = await client.GetAsync("/api/settings/users/user-alice/agents");
        var getPayload = await getResponse.Content.ReadFromJsonAsync<UserAgentAssignmentsRecord>(JsonOptions);

        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.NotNull(getPayload);
        Assert.Equal("user-alice", getPayload!.UserId);
        Assert.Empty(getPayload.AgentIds);

        var putResponse = await client.PutAsJsonAsync(
            "/api/settings/users/user-alice/agents",
            new UserAgentAssignmentsUpsert(["shared-helper"]),
            JsonOptions);
        var putPayload = await putResponse.Content.ReadFromJsonAsync<UserAgentAssignmentsRecord>(JsonOptions);

        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);
        Assert.NotNull(putPayload);
        Assert.Equal(["shared-helper"], putPayload!.AgentIds);
    }

    [Fact]
    public async Task UpsertAgent_ReturnsBadRequest_ForUnsupportedModel()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            DisplayName: "Jarvis",
            Description: "Ops assistant",
            Provider: LlmProviderKind.Gemini,
            Model: "gpt-5.4-mini"), JsonOptions);

        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("is not supported for provider", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpsertAgent_Accepts_DynamicallyDiscovered_OllamaModel_WhenEnabledInProviderSettings()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {
                    "models": [
                        { "name": "phi4-mini:3.8b" },
                        { "name": "gemma4:e4b" }
                    ]
                }
                """,
                System.Text.Encoding.UTF8,
                "application/json")
        }));

        await using var factory = new SettingsApiFactory(
            _connectionString,
            new StubHttpClientFactory(new HttpClient(handler)),
            extraSettings: new Dictionary<string, string?>
            {
                ["OpenParrot:Security:ProviderOrigins:AllowedOrigins"] = "http://ollama.local:11434"
            });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var providerResponse = await client.PutAsJsonAsync("/api/settings/providers/Ollama", new ProviderSettingsUpsert(
            EnabledModels: ["phi4-mini:3.8b"],
            BaseUrl: "http://ollama.local:11434"), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, providerResponse.StatusCode);

        var response = await client.PutAsJsonAsync("/api/settings/agents/hacker", new AgentConfigurationUpsert(
            DisplayName: "Hacker",
            Description: "Security training",
            Provider: LlmProviderKind.Ollama,
            Model: "phi4-mini:3.8b"), JsonOptions);

        var created = await response.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(created);
        Assert.Equal("phi4-mini:3.8b", created!.Model);
    }

    [Fact]
    public async Task LMStudioProvider_WithExplicitHttpCredentialApproval_IsAvailableToAgents()
    {
        string? authorization = null;
        var handler = new RecordingHandler(request =>
        {
            authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{ "data": [{ "id": "local-instruct" }] }""",
                    System.Text.Encoding.UTF8,
                    "application/json")
            });
        });
        const string origin = "http://lmstudio.local:1234";
        await using var factory = new SettingsApiFactory(
            _connectionString,
            new StubHttpClientFactory(new HttpClient(handler)),
            extraSettings: new Dictionary<string, string?>
            {
                [ProviderOriginPolicy.AllowedOriginsConfigurationKey] = origin,
                [ProviderOriginPolicy.InsecureCredentialOriginsConfigurationKey] = origin
            });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var providerResponse = await client.PutAsJsonAsync(
            "/api/settings/providers/LMStudio",
            new ProviderSettingsUpsert(
                ApiKey: "lm-studio-key",
                EnabledModels: ["local-instruct"],
                BaseUrl: $"{origin}/v1"),
            JsonOptions);
        var provider = await providerResponse.Content.ReadFromJsonAsync<ProviderSettingsRecord>(JsonOptions);

        Assert.Equal(HttpStatusCode.OK, providerResponse.StatusCode);
        Assert.NotNull(provider);
        Assert.True(provider!.HasApiKey);
        Assert.Equal(ProviderCredentialState.Present, provider.ApiKeyState);
        Assert.EndsWith("-key", provider.ApiKeyPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("lm-studio-key", await providerResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("Bearer lm-studio-key", authorization);

        await using (var database = new NpgsqlConnection(_connectionString))
        {
            await database.OpenAsync();
            await using var command = database.CreateCommand();
            command.CommandText = "SELECT \"ApiKeyCiphertext\" FROM \"ProviderSettings\" WHERE \"Provider\" = 'LMStudio' LIMIT 1";
            var storedCiphertext = (string?)await command.ExecuteScalarAsync();
            Assert.False(string.IsNullOrWhiteSpace(storedCiphertext));
            Assert.NotEqual("lm-studio-key", storedCiphertext);
            Assert.StartsWith("v2:", storedCiphertext, StringComparison.Ordinal);
        }

        var agentResponse = await client.PutAsJsonAsync(
            "/api/settings/agents/local-agent",
            new AgentConfigurationUpsert(
                DisplayName: "Local agent",
                Description: "Uses LM Studio",
                Provider: LlmProviderKind.LMStudio,
                Model: "local-instruct")
            {
                SecondaryProvider = LlmProviderKind.OpenRouter,
                SecondaryModel = "openai/gpt-4o-mini"
            },
            JsonOptions);
        var agent = await agentResponse.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);

        Assert.Equal(HttpStatusCode.OK, agentResponse.StatusCode);
        Assert.Equal(LlmProviderKind.LMStudio, agent?.Provider);
        Assert.Equal(LlmProviderKind.OpenRouter, agent?.SecondaryProvider);

        var runtime = await client.GetFromJsonAsync<AgentRuntimeSettingsDocument>(
            "/api/settings/agents/local-agent/runtime",
            JsonOptions);
        Assert.Equal(LlmProviderKind.LMStudio, runtime?.Agent.Provider);
        Assert.Equal(LlmProviderKind.OpenRouter, runtime?.Agent.SecondaryProvider);

        var connection = await client.GetFromJsonAsync<ProviderRuntimeConnectionRecord>(
            "/api/settings/runtime/providers/LMStudio/connection",
            JsonOptions);
        Assert.Equal("lm-studio-key", connection?.ApiKey);
        Assert.Equal(origin, connection?.CredentialOrigin);
    }

    [Fact]
    public async Task ProviderSettingsCrud_RedactsSecrets_AndEncryptsAtRest()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {
                    "data": [
                        { "id": "gpt-4o-mini" },
                        { "id": "gpt-5.4-mini" }
                    ]
                }
                """,
                System.Text.Encoding.UTF8,
                "application/json")
        }));

        await using var factory = new SettingsApiFactory(_connectionString, new StubHttpClientFactory(new HttpClient(handler)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var upsertResponse = await client.PutAsJsonAsync("/api/settings/providers/OpenAI", new ProviderSettingsUpsert(
            ApiKey: "sk-test-123456",
            EnabledModels: ["gpt-4o-mini"],
            ModelPricing:
            [
                new ProviderModelPricingRecord("gpt-4o-mini", 0.75m, 94.00m),
                new ProviderModelPricingRecord("gpt-5.4-mini", 1.00m, 4.00m)
            ],
            BaseUrl: "https://api.openai.com/v1/chat/completions",
            MonthlyMoneyCap: 25.50m,
            MonthlyTokenCap: 250000), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, upsertResponse.StatusCode);
        var upserted = await upsertResponse.Content.ReadFromJsonAsync<ProviderSettingsRecord>(JsonOptions);
        Assert.NotNull(upserted);
        Assert.True(upserted!.HasApiKey);
        Assert.Equal("**********3456", upserted.ApiKeyPreview);
        Assert.Equal(["gpt-4o-mini", "gpt-5.4-mini"], upserted.AvailableModels);
        Assert.Equal(["gpt-4o-mini"], upserted.EnabledModels);
        Assert.Single(upserted.ModelPricing);
        Assert.Equal(0.75m, upserted.ModelPricing.Single(x => x.Model == "gpt-4o-mini").InputPricePerMillionTokens);
        Assert.Equal(94.00m, upserted.ModelPricing.Single(x => x.Model == "gpt-4o-mini").OutputPricePerMillionTokens);
        Assert.Equal(25.50m, upserted.MonthlyMoneyCap);
        Assert.Equal(250000, upserted.MonthlyTokenCap);

        var getResponse = await client.GetAsync("/api/settings/providers/OpenAI");
        var fetched = await getResponse.Content.ReadFromJsonAsync<ProviderSettingsRecord>(JsonOptions);
        Assert.NotNull(fetched);
        Assert.True(fetched!.HasApiKey);
        Assert.Equal("**********3456", fetched.ApiKeyPreview);
        Assert.Single(fetched.ModelPricing);
        Assert.Equal(0.75m, fetched.ModelPricing.Single().InputPricePerMillionTokens);
        Assert.Equal(94.00m, fetched.ModelPricing.Single().OutputPricePerMillionTokens);
        Assert.Equal(25.50m, fetched.MonthlyMoneyCap);
        Assert.Equal(250000, fetched.MonthlyTokenCap);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT \"ApiKeyCiphertext\" FROM \"ProviderSettings\" WHERE \"Provider\" = 'OpenAI' LIMIT 1";
        var storedCiphertext = (string?)await command.ExecuteScalarAsync();

        Assert.False(string.IsNullOrWhiteSpace(storedCiphertext));
        Assert.NotEqual("sk-test-123456", storedCiphertext);
        Assert.StartsWith("v2:", storedCiphertext, StringComparison.Ordinal);

        command.CommandText = "SELECT \"ModelPricingJson\" FROM \"ProviderSettings\" WHERE \"Provider\" = 'OpenAI' LIMIT 1";
        var storedPricingJson = (string?)await command.ExecuteScalarAsync();
        Assert.NotNull(storedPricingJson);
        Assert.Contains("gpt-4o-mini", storedPricingJson!, StringComparison.Ordinal);
        Assert.DoesNotContain("gpt-5.4-mini", storedPricingJson!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProviderOriginChangeWithoutReplacementKey_ClearsStoredCredentialBeforeDiscovery()
    {
        var requestCount = 0;
        var observedAuthorization = new List<string?>();
        var handler = new RecordingHandler(request =>
        {
            requestCount++;
            observedAuthorization.Add(request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    { "data": [{ "id": "gpt-4o-mini" }] }
                    """,
                    System.Text.Encoding.UTF8,
                    "application/json")
            });
        });

        await using var factory = new SettingsApiFactory(
            _connectionString,
            new StubHttpClientFactory(new HttpClient(handler)),
            extraSettings: new Dictionary<string, string?>
            {
                ["OpenParrot:Security:ProviderOrigins:AllowedOrigins"] = "https://models.example.test"
            });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var initialResponse = await client.PutAsJsonAsync(
            "/api/settings/providers/OpenAI",
            new ProviderSettingsUpsert(
                ApiKey: "sk-origin-bound-secret",
                EnabledModels: ["gpt-4o-mini"],
                BaseUrl: "https://api.openai.com/v1/chat/completions"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, initialResponse.StatusCode);
        Assert.Equal(["sk-origin-bound-secret"], observedAuthorization);

        var changedOriginResponse = await client.PutAsJsonAsync(
            "/api/settings/providers/OpenAI",
            new ProviderSettingsUpsert(BaseUrl: "https://models.example.test/v1/chat/completions"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.OK, changedOriginResponse.StatusCode);
        var changed = await changedOriginResponse.Content.ReadFromJsonAsync<ProviderSettingsRecord>(JsonOptions);
        Assert.NotNull(changed);
        Assert.False(changed!.HasApiKey);
        Assert.Equal(1, requestCount);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT \"ApiKeyCiphertext\" FROM \"ProviderSettings\" WHERE \"Provider\" = 'OpenAI' LIMIT 1";
        var storedCiphertext = await command.ExecuteScalarAsync();
        Assert.True(storedCiphertext is null or DBNull);
    }

    [Fact]
    public async Task ConcurrentProviderOriginUpdates_NeverPairOneOriginWithTheOtherCredential()
    {
        // Discovery is intentionally serialized with currency and credential changes.
        // Keep the first request in flight while the second queues on the DB lock.
        var handler = new RecordingHandler(async _ =>
        {
            await Task.Delay(30);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{ "data": [{ "id": "gpt-4o-mini" }] }""",
                    System.Text.Encoding.UTF8,
                    "application/json")
            };
        });

        await using var factory = new SettingsApiFactory(
            _connectionString,
            new StubHttpClientFactory(new HttpClient(handler)),
            extraSettings: new Dictionary<string, string?>
            {
                [ProviderOriginPolicy.AllowedOriginsConfigurationKey] =
                    "https://models-a.example.test,https://models-b.example.test"
            });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(
            OpenParrotSecurity.ApiKeyHeader,
            "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var seeded = await client.PutAsJsonAsync(
            "/api/settings/providers/OpenAI",
            new ProviderSettingsUpsert(
                ApiKey: "sk-origin-a-initial",
                BaseUrl: "https://models-a.example.test/v1/chat/completions"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, seeded.StatusCode);

        var updateA = client.PutAsJsonAsync(
            "/api/settings/providers/OpenAI",
            new ProviderSettingsUpsert(
                ApiKey: "sk-origin-a-final",
                BaseUrl: "https://models-a.example.test/v2/chat/completions"),
            JsonOptions);
        var updateB = client.PutAsJsonAsync(
            "/api/settings/providers/OpenAI",
            new ProviderSettingsUpsert(
                ApiKey: "sk-origin-b-final",
                BaseUrl: "https://models-b.example.test/v1/chat/completions"),
            JsonOptions);

        var responses = await Task.WhenAll(updateA, updateB);
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));

        var connection = await client.GetFromJsonAsync<ProviderRuntimeConnectionRecord>(
            "/api/settings/runtime/providers/OpenAI/connection",
            JsonOptions);
        Assert.NotNull(connection);
        Assert.Equal(ProviderCredentialState.Present, connection!.ApiKeyState);
        if (connection.CredentialOrigin == "https://models-a.example.test")
        {
            Assert.Equal("sk-origin-a-final", connection.ApiKey);
        }
        else
        {
            Assert.Equal("https://models-b.example.test", connection.CredentialOrigin);
            Assert.Equal("sk-origin-b-final", connection.ApiKey);
        }
    }

    [Fact]
    public async Task LegacyProviderCredential_IsInertUntilExplicitReentry()
    {
        var requestCount = 0;
        var handler = new RecordingHandler(_ =>
        {
            requestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{ "data": [{ "id": "gpt-4o-mini" }] }""",
                    System.Text.Encoding.UTF8,
                    "application/json")
            });
        });

        await using var factory = new SettingsApiFactory(
            _connectionString,
            new StubHttpClientFactory(new HttpClient(handler)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(
            OpenParrotSecurity.ApiKeyHeader,
            "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var created = await client.PutAsJsonAsync(
            "/api/settings/providers/OpenAI",
            new ProviderSettingsUpsert(ApiKey: "sk-current", EnabledModels: ["gpt-4o-mini"]),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(1, requestCount);

        var legacyCiphertext = factory.Services
            .GetRequiredService<SettingsSecretProtector>()
            .Protect("sk-legacy-must-never-be-used");
        await using (var connection = new NpgsqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE \"ProviderSettings\" SET \"ApiKeyCiphertext\" = @ciphertext WHERE \"Provider\" = 'OpenAI'";
            command.Parameters.AddWithValue("ciphertext", legacyCiphertext);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var inertResponse = await client.GetAsync("/api/settings/providers/OpenAI");
        var inert = await inertResponse.Content.ReadFromJsonAsync<ProviderSettingsRecord>(JsonOptions);
        Assert.Equal(HttpStatusCode.OK, inertResponse.StatusCode);
        Assert.NotNull(inert);
        Assert.False(inert!.HasApiKey);
        Assert.Equal(ProviderCredentialState.ReentryRequired, inert.ApiKeyState);
        Assert.Null(inert.ApiKeyPreview);

        var connectionResponse = await client.GetAsync("/api/settings/runtime/providers/OpenAI/connection");
        var runtimeConnection = await connectionResponse.Content.ReadFromJsonAsync<ProviderRuntimeConnectionRecord>(JsonOptions);
        Assert.Equal(HttpStatusCode.OK, connectionResponse.StatusCode);
        Assert.NotNull(runtimeConnection);
        Assert.Equal(ProviderCredentialState.ReentryRequired, runtimeConnection!.ApiKeyState);
        Assert.Null(runtimeConnection.ApiKey);

        var refresh = await client.PostAsync("/api/settings/providers/OpenAI/refresh-models", content: null);
        Assert.Equal(HttpStatusCode.BadRequest, refresh.StatusCode);
        Assert.Equal(1, requestCount);

        var repairedResponse = await client.PutAsJsonAsync(
            "/api/settings/providers/OpenAI",
            new ProviderSettingsUpsert(ApiKey: "sk-reentered", EnabledModels: ["gpt-4o-mini"]),
            JsonOptions);
        var repaired = await repairedResponse.Content.ReadFromJsonAsync<ProviderSettingsRecord>(JsonOptions);
        Assert.Equal(HttpStatusCode.OK, repairedResponse.StatusCode);
        Assert.NotNull(repaired);
        Assert.True(repaired!.HasApiKey);
        Assert.Equal(ProviderCredentialState.Present, repaired.ApiKeyState);
        Assert.Equal(2, requestCount);

        var repairedConnection = await client.GetFromJsonAsync<ProviderRuntimeConnectionRecord>(
            "/api/settings/runtime/providers/OpenAI/connection",
            JsonOptions);
        Assert.Equal("sk-reentered", repairedConnection?.ApiKey);

        await using (var connection = new NpgsqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT \"ApiKeyCiphertext\" FROM \"ProviderSettings\" WHERE \"Provider\" = 'OpenAI'";
            var storedCiphertext = Assert.IsType<string>(await command.ExecuteScalarAsync());
            Assert.StartsWith("v2:", storedCiphertext, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ProviderCredentialOverHttp_IsRejectedBeforePersistenceOrDiscovery()
    {
        var requestCount = 0;
        var handler = new RecordingHandler(_ =>
        {
            requestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        await using var factory = new SettingsApiFactory(
            _connectionString,
            new StubHttpClientFactory(new HttpClient(handler)),
            extraSettings: new Dictionary<string, string?>
            {
                [ProviderOriginPolicy.AllowedOriginsConfigurationKey] = "http://models.example.test"
            });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(
            OpenParrotSecurity.ApiKeyHeader,
            "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PutAsJsonAsync(
            "/api/settings/providers/OpenAI",
            new ProviderSettingsUpsert(
                ApiKey: "sk-must-not-be-stored",
                BaseUrl: "http://models.example.test/v1/chat/completions"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("HTTPS", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, requestCount);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM \"ProviderSettings\" WHERE \"Provider\" = 'OpenAI'";
        Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task ProviderSettingsRejectsCustomOriginOutsideAdministratorAllowlist()
    {
        var requestCount = 0;
        var handler = new RecordingHandler(_ =>
        {
            requestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    { "data": [{ "id": "gpt-4o-mini" }] }
                    """,
                    System.Text.Encoding.UTF8,
                    "application/json")
            });
        });

        await using var factory = new SettingsApiFactory(
            _connectionString,
            new StubHttpClientFactory(new HttpClient(handler)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PutAsJsonAsync(
            "/api/settings/providers/OpenAI",
            new ProviderSettingsUpsert(
                ApiKey: "sk-must-not-leave",
                BaseUrl: "http://169.254.169.254/latest/meta-data"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("administrator allowlist", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, requestCount);
    }

    [Fact]
    public async Task SeededProviderWithUntrustedLegacyOrigin_IsQuarantinedBeforeCredentialReadOrRuntimeUse()
    {
        var requestCount = 0;
        var handler = new RecordingHandler(_ =>
        {
            requestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    { "data": [{ "id": "claude-sonnet-4-5" }] }
                    """,
                    System.Text.Encoding.UTF8,
                    "application/json")
            });
        });

        const string retainedApiKey = "sk-ant-retained-legacy-secret";
        const string untrustedBaseUrl = "https://legacy-provider.example.test/v1/messages?retained=url-marker";

        try
        {
            await using (var factory = new SettingsApiFactory(
                _connectionString,
                new StubHttpClientFactory(new HttpClient(handler))))
            {
                var client = factory.CreateClient();
                client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

                // Create a valid encrypted credential at the built-in provider
                // origin, then mutate only BaseUrl to simulate a pre-hardening row.
                var initialResponse = await client.PutAsJsonAsync(
                    "/api/settings/providers/Claude",
                    new ProviderSettingsUpsert(
                        ApiKey: retainedApiKey,
                        BaseUrl: "https://api.anthropic.com/v1/messages"),
                    JsonOptions);
                Assert.Equal(HttpStatusCode.OK, initialResponse.StatusCode);

                var defaultOriginConnection = await client.GetAsync("/api/settings/runtime/providers/Claude/connection");
                Assert.Equal(HttpStatusCode.OK, defaultOriginConnection.StatusCode);

                await using (var connection = new NpgsqlConnection(_connectionString))
                {
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = "UPDATE \"ProviderSettings\" SET \"BaseUrl\" = @baseUrl WHERE \"Provider\" = 'Claude'";
                    command.Parameters.AddWithValue("baseUrl", untrustedBaseUrl);
                    Assert.Equal(1, await command.ExecuteNonQueryAsync());
                }

                requestCount = 0;
                var quarantinedResponses = new[]
                {
                    await client.GetAsync("/api/settings/providers"),
                    await client.GetAsync("/api/settings/providers/Claude"),
                    await client.GetAsync("/api/settings/runtime/providers/Claude"),
                    await client.GetAsync("/api/settings/runtime/providers/Claude/connection"),
                    await client.PostAsync("/api/settings/providers/Claude/refresh-models", content: null)
                };

                foreach (var response in quarantinedResponses)
                {
                    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                    var body = await response.Content.ReadAsStringAsync();
                    Assert.Contains("quarantined", body, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("legacy-provider.example.test", body, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("url-marker", body, StringComparison.Ordinal);
                    Assert.DoesNotContain(retainedApiKey, body, StringComparison.Ordinal);
                }

                Assert.Equal(0, requestCount);
            }

            // The record is retained rather than destructively rewritten. Later
            // allowlisting makes the metadata readable, but can never revive a
            // credential bound to the previous origin.
            await using (var allowlistedFactory = new SettingsApiFactory(
                _connectionString,
                new StubHttpClientFactory(new HttpClient(handler)),
                extraSettings: new Dictionary<string, string?>
                {
                    ["OpenParrot:Security:ProviderOrigins:AllowedOrigins"] = "https://legacy-provider.example.test"
                }))
            {
                var allowlistedClient = allowlistedFactory.CreateClient();
                allowlistedClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

                var settingsResponse = await allowlistedClient.GetAsync("/api/settings/runtime/providers/Claude");
                Assert.Equal(HttpStatusCode.OK, settingsResponse.StatusCode);
                var settings = await settingsResponse.Content.ReadFromJsonAsync<ProviderRuntimeSettingsRecord>(JsonOptions);
                Assert.NotNull(settings);
                Assert.False(settings!.HasApiKey);

                var connectionResponse = await allowlistedClient.GetAsync("/api/settings/runtime/providers/Claude/connection");
                Assert.Equal(HttpStatusCode.OK, connectionResponse.StatusCode);
                var runtimeConnection = await connectionResponse.Content.ReadFromJsonAsync<ProviderRuntimeConnectionRecord>(JsonOptions);
                Assert.Equal(untrustedBaseUrl, runtimeConnection?.BaseUrl);
                Assert.Equal(ProviderCredentialState.ReentryRequired, runtimeConnection?.ApiKeyState);
                Assert.Null(runtimeConnection?.ApiKey);

                var providerResponse = await allowlistedClient.GetAsync("/api/settings/providers/Claude");
                var provider = await providerResponse.Content.ReadFromJsonAsync<ProviderSettingsRecord>(JsonOptions);
                Assert.NotNull(provider);
                Assert.Equal(ProviderCredentialState.ReentryRequired, provider?.ApiKeyState);
                Assert.False(provider!.HasApiKey);

                var refreshResponse = await allowlistedClient.PostAsync(
                    "/api/settings/providers/Claude/refresh-models",
                    content: null);
                Assert.Equal(HttpStatusCode.BadRequest, refreshResponse.StatusCode);
                Assert.Contains("re-entered", await refreshResponse.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            await using var cleanupContext = new SettingsDbContext(
                new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(_connectionString).Options);
            await cleanupContext.ProviderSettings
                .Where(entity => entity.Provider == LlmProviderKind.Claude.ToString())
                .ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task ProviderSettingsRefresh_PreservesEnabledModels_AndExistingPricing_WhenStillAvailable()
    {
        var requestCount = 0;
        var handler = new RecordingHandler(_ =>
        {
            requestCount++;
            var body = requestCount == 1
                ?
                """
                {
                    "data": [
                        { "id": "gpt-4o-mini" },
                        { "id": "gpt-5.4-mini" }
                    ]
                }
                """
                :
                """
                {
                    "data": [
                        { "id": "gpt-4o-mini" },
                        { "id": "gpt-5.4-mini" },
                        { "id": "gpt-5.4-nano" }
                    ]
                }
                """;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
        });

        await using var factory = new SettingsApiFactory(_connectionString, new StubHttpClientFactory(new HttpClient(handler)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var upsertResponse = await client.PutAsJsonAsync("/api/settings/providers/OpenAI", new ProviderSettingsUpsert(
            ApiKey: "sk-test-123456",
            EnabledModels: ["gpt-4o-mini"],
            ModelPricing:
            [
                new ProviderModelPricingRecord("gpt-4o-mini", 0.22m, 0.88m)
            ]), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, upsertResponse.StatusCode);

        var refreshResponse = await client.PostAsync("/api/settings/providers/OpenAI/refresh-models", content: null);
        Assert.Equal(HttpStatusCode.OK, refreshResponse.StatusCode);

        var refreshed = await refreshResponse.Content.ReadFromJsonAsync<ProviderSettingsRecord>(JsonOptions);
        Assert.NotNull(refreshed);
        Assert.Equal(["gpt-4o-mini"], refreshed!.EnabledModels);
        Assert.Equal(["gpt-4o-mini", "gpt-5.4-mini", "gpt-5.4-nano"], refreshed.AvailableModels);
        Assert.Single(refreshed.ModelPricing);
        Assert.Equal(0.22m, refreshed.ModelPricing.Single(x => x.Model == "gpt-4o-mini").InputPricePerMillionTokens);
    }

    [Fact]
    public async Task OpenRouterProviderSettings_SeedsPricingFromDiscoveredCatalog_WhenNoManualPricingProvided()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {
                    "data": [
                        {
                            "id": "openai/gpt-4o-mini",
                            "pricing": {
                                "prompt": "0.00000015",
                                "completion": "0.00000060"
                            }
                        },
                        {
                            "id": "anthropic/claude-3.5-haiku",
                            "pricing": {
                                "prompt": "0.00000080",
                                "completion": "0.00012540"
                            }
                        }
                    ]
                }
                """,
                System.Text.Encoding.UTF8,
                "application/json")
        }));

        await using var factory = new SettingsApiFactory(_connectionString, new StubHttpClientFactory(new HttpClient(handler)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PutAsJsonAsync("/api/settings/providers/OpenRouter", new ProviderSettingsUpsert(
            ApiKey: "or-key-123456", // gitleaks:allow -- synthetic provider key in an offline test
            EnabledModels: ["openai/gpt-4o-mini", "anthropic/claude-3.5-haiku"],
            ModelPricing: null,
            BaseUrl: null,
            MonthlyMoneyCap: null,
            MonthlyTokenCap: null), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var record = await response.Content.ReadFromJsonAsync<ProviderSettingsRecord>(JsonOptions);
        Assert.NotNull(record);
        Assert.Equal(["anthropic/claude-3.5-haiku", "openai/gpt-4o-mini"], record!.AvailableModels);
        Assert.Equal(2, record.ModelPricing.Count);
        Assert.Equal(0.15m, record.ModelPricing.Single(x => x.Model == "openai/gpt-4o-mini").InputPricePerMillionTokens);
        Assert.Equal(0.60m, record.ModelPricing.Single(x => x.Model == "openai/gpt-4o-mini").OutputPricePerMillionTokens);
        Assert.Equal(0.80m, record.ModelPricing.Single(x => x.Model == "anthropic/claude-3.5-haiku").InputPricePerMillionTokens);
        Assert.Equal(125.40m, record.ModelPricing.Single(x => x.Model == "anthropic/claude-3.5-haiku").OutputPricePerMillionTokens);
    }

    [Fact]
    public async Task OpenRouterProviderSettingsRefresh_PreservesManualPricingOverride_WhenModelRemainsAvailable()
    {
        var requestCount = 0;
        var handler = new RecordingHandler(_ =>
        {
            requestCount++;
            var body = requestCount == 1
                ?
                """
                {
                    "data": [
                        {
                            "id": "openai/gpt-4o-mini",
                            "pricing": {
                                "prompt": "0.00000015",
                                "completion": "0.00000060"
                            }
                        }
                    ]
                }
                """
                :
                """
                {
                    "data": [
                        {
                            "id": "openai/gpt-4o-mini",
                            "pricing": {
                                "prompt": "0.00000030",
                                "completion": "0.00000090"
                            }
                        },
                        {
                            "id": "google/gemini-2.5-flash",
                            "pricing": {
                                "prompt": "0.00000025",
                                "completion": "0.00000075"
                            }
                        }
                    ]
                }
                """;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
        });

        await using var factory = new SettingsApiFactory(_connectionString, new StubHttpClientFactory(new HttpClient(handler)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var upsertResponse = await client.PutAsJsonAsync("/api/settings/providers/OpenRouter", new ProviderSettingsUpsert(
            ApiKey: "or-key-123456", // gitleaks:allow -- synthetic provider key in an offline test
            EnabledModels: ["openai/gpt-4o-mini"],
            ModelPricing:
            [
                new ProviderModelPricingRecord("openai/gpt-4o-mini", 0.22m, 0.88m)
            ],
            BaseUrl: null,
            MonthlyMoneyCap: null,
            MonthlyTokenCap: null), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, upsertResponse.StatusCode);

        var refreshResponse = await client.PostAsync("/api/settings/providers/OpenRouter/refresh-models", content: null);
        Assert.Equal(HttpStatusCode.OK, refreshResponse.StatusCode);

        var refreshed = await refreshResponse.Content.ReadFromJsonAsync<ProviderSettingsRecord>(JsonOptions);
        Assert.NotNull(refreshed);
        Assert.Equal(["openai/gpt-4o-mini"], refreshed!.EnabledModels);
        Assert.Equal(["google/gemini-2.5-flash", "openai/gpt-4o-mini"], refreshed.AvailableModels);
        Assert.Single(refreshed.ModelPricing);
        Assert.Equal(0.22m, refreshed.ModelPricing.Single().InputPricePerMillionTokens);
        Assert.Equal(0.88m, refreshed.ModelPricing.Single().OutputPricePerMillionTokens);
    }

    [Fact]
    public async Task ProviderSettingsRejects_ModelPricing_BelowZero()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {
                    "data": [
                        { "id": "gpt-4o-mini" }
                    ]
                }
                """,
                System.Text.Encoding.UTF8,
                "application/json")
        }));

        await using var factory = new SettingsApiFactory(_connectionString, new StubHttpClientFactory(new HttpClient(handler)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.PutAsJsonAsync("/api/settings/providers/OpenAI", new ProviderSettingsUpsert(
            EnabledModels: ["gpt-4o-mini"],
            ModelPricing:
            [
                new ProviderModelPricingRecord("gpt-4o-mini", -0.01m, 0.75m)
            ]), JsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Model pricing must be zero or greater.", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProviderSettings_List_Survives_MissingDataProtectionKeyRing()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {
                    "data": [
                        { "id": "gpt-4o-mini" }
                    ]
                }
                """,
                System.Text.Encoding.UTF8,
                "application/json")
        }));

        await using (var factory = new SettingsApiFactory(
            _connectionString,
            new StubHttpClientFactory(new HttpClient(handler))))
        {
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            var putResponse = await client.PutAsJsonAsync("/api/settings/providers/OpenAI", new ProviderSettingsUpsert(
                ApiKey: "sk-test-123456",
                EnabledModels: ["gpt-4o-mini"]), JsonOptions);

            Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);
        }

        // Simulate a lost DataProtection key ring. The ring lives in the database
        // (PersistKeysToDbContext), so "losing" it means dropping the DataProtectionKeys rows while the
        // provider ciphertext remains. A fresh instance generates a new ring and can no longer decrypt it.
        await using (var keyReset = new SettingsDbContext(
            new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(_connectionString).Options))
        {
            await keyReset.DataProtectionKeys.ExecuteDeleteAsync();
        }

        await using (var factory = new SettingsApiFactory(
            _connectionString,
            new StubHttpClientFactory(new HttpClient(handler))))
        {
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            var response = await client.GetAsync("/api/settings/providers");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var providers = await response.Content.ReadFromJsonAsync<ProviderSettingsRecord[]>(JsonOptions);
            Assert.NotNull(providers);

            var openAi = Assert.Single(providers!, provider => provider.Provider == LlmProviderKind.OpenAI);
            Assert.False(openAi.HasApiKey);
            Assert.Equal(ProviderCredentialState.ReentryRequired, openAi.ApiKeyState);
            Assert.Null(openAi.ApiKeyPreview);
        }
    }

    [Fact]
    public void SettingsSecurityInventory_Covers_AllPersistedEntityProperties()
    {
        var expected = SettingsSecurityInventory.PersistedEntityTypes
            .SelectMany(entityType => entityType.GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly)
                .Select(property => $"{entityType.Name}.{property.Name}"))
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        var actual = SettingsSecurityInventory.GetFieldInventory()
            .Select(record => $"{record.EntityName}.{record.PropertyName}")
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void SettingsSecurityInventory_Classifies_AllCiphertextColumns_As_SecretProtected()
    {
        var ciphertextEntries = SettingsSecurityInventory.GetFieldInventory()
            .Where(record => record.PropertyName.EndsWith("Ciphertext", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(ciphertextEntries);
        Assert.All(ciphertextEntries, entry => Assert.Equal(SettingsFieldProtectionClass.SecretProtected, entry.ProtectionClass));
    }

    [Fact]
    public void SettingsStore_SecretHandling_Flows_Through_InventoryAwareHelpers()
    {
        var source = File.ReadAllText(GetRepositoryFilePath("services", "OpenParrot.Settings", "Services", "SettingsStore.cs"));
        var compactSource = string.Concat(source.Where(static character => !char.IsWhiteSpace(character)));

        Assert.Equal(2, CountOccurrences(source, "secretProtector.Protect("));
        Assert.Equal(3, CountOccurrences(source, "secretProtector.Unprotect("));

        var secretProtectedFields = SettingsSecurityInventory.GetFieldInventory()
            .Where(record => record.ProtectionClass == SettingsFieldProtectionClass.SecretProtected)
            .ToArray();

        Assert.NotEmpty(secretProtectedFields);

        foreach (var field in secretProtectedFields)
        {
            var protectCall = $"ProtectPersistedSecret<{field.EntityName}>(nameof({field.EntityName}.{field.PropertyName})";
            var protectDictionaryCall = $"ProtectStringDictionary<{field.EntityName}>(nameof({field.EntityName}.{field.PropertyName})";
            var unprotectCall = $"UnprotectPersistedSecret<{field.EntityName}>(nameof({field.EntityName}.{field.PropertyName})";
            var unprotectDictionaryCall = $"DeserializeProtectedStringDictionary<{field.EntityName}>(nameof({field.EntityName}.{field.PropertyName})";

            if (field.EntityName == nameof(ProviderSettingsEntity)
                && field.PropertyName == nameof(ProviderSettingsEntity.ApiKeyCiphertext))
            {
                Assert.Contains("ProtectBoundProviderCredential(", source, StringComparison.Ordinal);
                Assert.Contains("UnprotectBoundProviderCredential(", source, StringComparison.Ordinal);
                continue;
            }

            Assert.True(
                compactSource.Contains(protectCall, StringComparison.Ordinal) || compactSource.Contains(protectDictionaryCall, StringComparison.Ordinal),
                $"{field.EntityName}.{field.PropertyName} must be protected through an inventory-aware helper.");
            if (field.EntityName == nameof(McpServerEntity)
                && field.PropertyName == nameof(McpServerEntity.LegacyConfigurationQuarantineCiphertext))
            {
                continue;
            }
            Assert.True(compactSource.Contains(unprotectCall, StringComparison.Ordinal) || compactSource.Contains(unprotectDictionaryCall, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void SettingsPublicResponseContracts_DoNotExpose_CleartextSecretValues()
    {
        var forbiddenPropertyNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "ApiKey",
            "TavilyApiKey",
            "BotToken",
            "AuthToken",
            "ImapPassword",
            "SmtpPassword",
            "ClientSecret",
            "AccessToken",
            "RefreshToken"
        };

        foreach (var contractType in SettingsSecurityInventory.PublicResponseContracts)
        {
            var propertyNames = contractType.GetProperties().Select(property => property.Name).ToArray();
            Assert.DoesNotContain(propertyNames, propertyName => forbiddenPropertyNames.Contains(propertyName));
        }
    }

    [Fact]
    public void SettingsInternalRuntimeContracts_Expose_Only_Allowlisted_CleartextSecretValues()
    {
        var secretLikePropertyNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "ApiKey",
            "TavilyApiKey",
            "BotToken",
            "AuthToken",
            "ImapPassword",
            "SmtpPassword",
            "ClientSecret",
            "AccessToken",
            "RefreshToken"
        };

        foreach (var contractType in SettingsSecurityInventory.InternalRuntimeResponseContracts)
        {
            var actual = contractType.GetProperties()
                .Select(property => property.Name)
                .Where(propertyName => secretLikePropertyNames.Contains(propertyName))
                .OrderBy(propertyName => propertyName, StringComparer.Ordinal)
                .ToArray();

            var expected = SettingsSecurityInventory.AllowedInternalCleartextOutputProperties[contractType]
                .Where(propertyName => secretLikePropertyNames.Contains(propertyName))
                .OrderBy(propertyName => propertyName, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public async Task ProviderRuntimeConnectionEndpoint_Is_EgressOnly()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {
                    "data": [
                        { "id": "gpt-4o-mini" },
                        { "id": "gpt-5.4-mini" }
                    ]
                }
                """,
                System.Text.Encoding.UTF8,
                "application/json")
        }));

        await using var factory = new SettingsApiFactory(_connectionString, new StubHttpClientFactory(new HttpClient(handler)));

        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var putResponse = await internalClient.PutAsJsonAsync("/api/settings/providers/OpenAI", new ProviderSettingsUpsert(
            ApiKey: "sk-test-123456",
            EnabledModels: ["gpt-4o-mini"],
            BaseUrl: "https://api.openai.com/v1/chat/completions"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);

        var externalClient = factory.CreateClient();
        externalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        var rejected = await externalClient.GetAsync("/api/settings/runtime/providers/OpenAI/connection");
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);

        var routeClient = factory.CreateClient();
        routeClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(
                factory.Services.GetRequiredService<IConfiguration>(),
                OpenParrotServicePrincipals.Route,
                OpenParrotCapabilities.ProviderRuntimeUse));
        var routeRejected = await routeClient.GetAsync("/api/settings/runtime/providers/OpenAI/connection");
        Assert.Equal(HttpStatusCode.Forbidden, routeRejected.StatusCode);

        var egressClient = factory.CreateClient();
        egressClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(
                factory.Services.GetRequiredService<IConfiguration>(),
                OpenParrotServicePrincipals.Egress,
                OpenParrotCapabilities.ProviderRuntimeUse));
        var connectionResponse = await egressClient.GetAsync("/api/settings/runtime/providers/OpenAI/connection");
        Assert.Equal(HttpStatusCode.OK, connectionResponse.StatusCode);
        var connection = await connectionResponse.Content.ReadFromJsonAsync<ProviderRuntimeConnectionRecord>(JsonOptions);
        Assert.NotNull(connection);
        Assert.Equal("sk-test-123456", connection!.ApiKey);
        Assert.Equal("https://api.openai.com", connection.CredentialOrigin);
        Assert.Equal(ProviderCredentialState.Present, connection.ApiKeyState);

        var removedSecretEndpoint = await internalClient.GetAsync("/api/settings/runtime/providers/OpenAI/secret");
        Assert.Equal(HttpStatusCode.NotFound, removedSecretEndpoint.StatusCode);
    }

    [Fact]
    public async Task RuntimeAgentSettingsEndpoints_AreRouteOnly_AndPreservePublicEndpoints()
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        var config = factory.Services.GetRequiredService<IConfiguration>();
        var agentId = $"runtime-settings-{Guid.NewGuid():N}";
        var configurationPath = $"/api/settings/runtime/agents/{agentId}/configuration";
        var instructionsPath = $"/api/settings/runtime/agents/{agentId}/instructions";

        using var setupClient = factory.CreateClient();
        setupClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        Assert.Equal(HttpStatusCode.OK, (await setupClient.PutAsJsonAsync(
            $"/api/settings/agents/{agentId}",
            new AgentConfigurationUpsert("Runtime settings", "Initial description", LlmProviderKind.OpenAI, "gpt-5.4-mini"),
            JsonOptions)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await setupClient.PutAsJsonAsync(
            $"/api/settings/agents/{agentId}/documents/Markdown",
            new AgentDocumentUpsert("# Initial instructions", "markdown"),
            JsonOptions)).StatusCode);

        using var readClient = factory.CreateClient();
        readClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Route, OpenParrotCapabilities.AgentRuntimeRead));
        var configurationResponse = await readClient.GetAsync(configurationPath);
        Assert.Equal(HttpStatusCode.OK, configurationResponse.StatusCode);
        Assert.Equal(agentId, (await configurationResponse.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions))!.AgentId);
        var instructionsResponse = await readClient.GetAsync(instructionsPath);
        Assert.Equal(HttpStatusCode.OK, instructionsResponse.StatusCode);
        Assert.Equal("# Initial instructions", (await instructionsResponse.Content.ReadFromJsonAsync<AgentMarkdownDocument>(JsonOptions))!.Markdown);
        Assert.Equal(HttpStatusCode.NotFound, (await readClient.GetAsync(
            "/api/settings/runtime/agents/missing-runtime-agent/configuration")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await readClient.GetAsync(
            "/api/settings/runtime/agents/missing-runtime-agent/instructions")).StatusCode);

        using var writeClient = factory.CreateClient();
        writeClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Route, OpenParrotCapabilities.AgentRuntimeWrite));
        Assert.Equal(HttpStatusCode.OK, (await writeClient.PutAsJsonAsync(
            configurationPath,
            new AgentConfigurationUpsert("Runtime settings", "Updated description", LlmProviderKind.OpenAI, "gpt-5.4-mini"),
            JsonOptions)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await writeClient.PutAsJsonAsync(
            instructionsPath,
            new AgentMarkdownUpsert("# Updated instructions"),
            JsonOptions)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await writeClient.PutAsJsonAsync(
            "/api/settings/runtime/agents/missing-runtime-agent/configuration",
            new AgentConfigurationUpsert("Missing", "Must not be created", LlmProviderKind.OpenAI, "gpt-5.4-mini"),
            JsonOptions)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await writeClient.PutAsJsonAsync(
            "/api/settings/runtime/agents/missing-runtime-agent/instructions",
            new AgentMarkdownUpsert("# Must not be created"),
            JsonOptions)).StatusCode);

        using var wrongServiceClient = factory.CreateClient();
        wrongServiceClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Egress, OpenParrotCapabilities.AgentRuntimeRead));
        Assert.Equal(HttpStatusCode.Forbidden, (await wrongServiceClient.GetAsync(configurationPath)).StatusCode);
        wrongServiceClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Egress, OpenParrotCapabilities.AgentRuntimeWrite));
        Assert.Equal(HttpStatusCode.Forbidden, (await wrongServiceClient.PutAsJsonAsync(
            instructionsPath,
            new AgentMarkdownUpsert("# Rejected"),
            JsonOptions)).StatusCode);

        using var wrongCapabilityClient = factory.CreateClient();
        wrongCapabilityClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Route, OpenParrotCapabilities.AgentRuntimeWrite));
        Assert.Equal(HttpStatusCode.Forbidden, (await wrongCapabilityClient.GetAsync(configurationPath)).StatusCode);

        using var userClient = factory.CreateClient();
        userClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueAccessToken(config, "runtime-user", "runtime@example.test", "Runtime User", UserRole.Admin));
        Assert.Equal(HttpStatusCode.Unauthorized, (await userClient.GetAsync(configurationPath)).StatusCode);

        var publicConfiguration = await setupClient.GetFromJsonAsync<AgentConfiguration>(
            $"/api/settings/agents/{agentId}", JsonOptions);
        Assert.Equal("Updated description", publicConfiguration!.Description);
        var publicInstructions = await setupClient.GetFromJsonAsync<AgentDocumentRecord>(
            $"/api/settings/agents/{agentId}/documents/Markdown", JsonOptions);
        Assert.Equal("# Updated instructions", publicInstructions!.ContentText);
    }

    [Fact]
    public async Task RuntimeAgentSkillMutations_UpdateAllowanceAtomically()
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        var config = factory.Services.GetRequiredService<IConfiguration>();
        var suffix = Guid.NewGuid().ToString("N");
        var agentId = $"runtime-skills-{suffix}";
        var alwaysAllowedName = $"always-{suffix}";
        var restrictedName = $"restricted-{suffix}";
        var missingTargetSkillName = $"missing-target-{suffix}";

        using var setupClient = factory.CreateClient();
        setupClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        Assert.Equal(HttpStatusCode.OK, (await setupClient.PutAsJsonAsync(
            $"/api/settings/agents/{agentId}",
            new AgentConfigurationUpsert("Runtime skills", "Atomic skill tests", LlmProviderKind.OpenAI, "gpt-5.4-mini"),
            JsonOptions)).StatusCode);

        using var routeClient = factory.CreateClient();
        routeClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Route, OpenParrotCapabilities.SkillsRuntimeWrite));
        var path = $"/api/settings/runtime/users/user-{suffix}/agents/{agentId}/skills";

        using var wrongServiceClient = factory.CreateClient();
        wrongServiceClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Egress, OpenParrotCapabilities.SkillsRuntimeWrite));
        Assert.Equal(HttpStatusCode.Forbidden, (await wrongServiceClient.PostAsJsonAsync(
            path,
            new SkillCreate($"rejected-{suffix}", "Rejected", "# Rejected"),
            JsonOptions)).StatusCode);

        var alwaysAllowedResponse = await routeClient.PostAsJsonAsync(
            path,
            new SkillCreate(alwaysAllowedName, "Always allowed", "# Always", AgentAllowance: SkillAgentAllowance.AlwaysAllowed),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Created, alwaysAllowedResponse.StatusCode);
        var afterAlwaysAllowed = await setupClient.GetFromJsonAsync<AgentConfiguration>(
            $"/api/settings/agents/{agentId}", JsonOptions);
        Assert.DoesNotContain(alwaysAllowedName, afterAlwaysAllowed!.SkillAllowlist ?? []);

        var restrictedResponse = await routeClient.PostAsJsonAsync(
            path,
            new SkillCreate(restrictedName, "Restricted", "# Restricted", AgentAllowance: SkillAgentAllowance.AllowanceRequired),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Created, restrictedResponse.StatusCode);
        var afterRestricted = await setupClient.GetFromJsonAsync<AgentConfiguration>(
            $"/api/settings/agents/{agentId}", JsonOptions);
        Assert.Equal(restrictedName, Assert.Single(afterRestricted!.SkillAllowlist!));

        var duplicateApprovalResponse = await routeClient.PutAsJsonAsync(
            $"{path}/{restrictedName}",
            new SkillUpsert("Restricted updated", "# Restricted updated", AgentAllowance: SkillAgentAllowance.AllowanceRequired),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, duplicateApprovalResponse.StatusCode);
        var afterDuplicateApproval = await setupClient.GetFromJsonAsync<AgentConfiguration>(
            $"/api/settings/agents/{agentId}", JsonOptions);
        Assert.Equal(restrictedName, Assert.Single(afterDuplicateApproval!.SkillAllowlist!));

        var invalidTargetResponse = await routeClient.PostAsJsonAsync(
            $"/api/settings/runtime/users/user-{suffix}/agents/missing-{suffix}/skills",
            new SkillCreate(missingTargetSkillName, "Must roll back", "# Must roll back", AgentAllowance: SkillAgentAllowance.AllowanceRequired),
            JsonOptions);
        Assert.Equal(HttpStatusCode.NotFound, invalidTargetResponse.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await setupClient.GetAsync(
            $"/api/settings/skills/{missingTargetSkillName}")).StatusCode);
    }

    [Fact]
    public async Task RuntimeSkillMutations_PreserveActingUserAndOwnership()
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        using var client = factory.CreateClient();
        var config = factory.Services.GetRequiredService<IConfiguration>();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Route, OpenParrotCapabilities.SkillsRuntimeWrite));
        const string path = "/api/settings/runtime/users/user-1/skills";
        var create = await client.PostAsJsonAsync(path,
            new SkillCreate("runtime-skill", "Runtime skill", "# Instructions", OwnerUserId: "someone-else", SkillType: SkillType.UserSkill), JsonOptions);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<SkillRecord>(JsonOptions);
        Assert.Equal("user-1", created!.OwnerUserId);

        var update = await client.PutAsJsonAsync(path + "/runtime-skill", new SkillUpsert("Updated", "# Updated"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var updated = await update.Content.ReadFromJsonAsync<SkillRecord>(JsonOptions);
        Assert.Equal("user-1", updated!.OwnerUserId);
        var forbiddenUpdate = await client.PutAsJsonAsync("/api/settings/runtime/users/user-2/skills/runtime-skill",
            new SkillUpsert("Attempt", "# Attempt"), JsonOptions);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenUpdate.StatusCode);
        var forbiddenDelete = await client.DeleteAsync("/api/settings/runtime/users/user-2/skills/runtime-skill");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenDelete.StatusCode);

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Egress, OpenParrotCapabilities.SkillsRuntimeWrite));
        var wrongService = await client.DeleteAsync(path + "/runtime-skill");
        Assert.Equal(HttpStatusCode.Forbidden, wrongService.StatusCode);
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
            TestJwt.IssueDelegatedToken(config, "user-1", UserRole.Admin, OpenParrotServicePrincipals.Connect,
                OpenParrotServicePrincipals.Settings, [OpenParrotCapabilities.SkillsRuntimeWrite], ["user:user-1"], "test-binding"));
        var delegated = await client.DeleteAsync(path + "/runtime-skill");
        Assert.Equal(HttpStatusCode.Forbidden, delegated.StatusCode);

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Route, OpenParrotCapabilities.SkillsRuntimeWrite));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path + "/runtime-skill")).StatusCode);
    }

    [Fact]
    public async Task RuntimeJobEndpoints_RequireRouteAndScopeJobsToTheActingUser()
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        var config = factory.Services.GetRequiredService<IConfiguration>();
        var suffix = Guid.NewGuid().ToString("N");
        var agentId = $"runtime-jobs-{suffix}";
        var userId = $"runtime-user-{suffix}";
        var otherUserId = $"runtime-other-{suffix}";
        var unassignedUserId = $"runtime-unassigned-{suffix}";

        using var setupClient = factory.CreateClient();
        setupClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        Assert.Equal(HttpStatusCode.OK, (await setupClient.PutAsJsonAsync(
            $"/api/settings/agents/{agentId}",
            new AgentConfigurationUpsert("Runtime jobs", "Runtime job tests", LlmProviderKind.OpenAI, "gpt-5.4-mini"),
            JsonOptions)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await setupClient.PutAsJsonAsync(
            $"/api/settings/users/{userId}/agents",
            new UserAgentAssignmentsUpsert([agentId]),
            JsonOptions)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await setupClient.PutAsJsonAsync(
            $"/api/settings/users/{otherUserId}/agents",
            new UserAgentAssignmentsUpsert([agentId]),
            JsonOptions)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await setupClient.PostAsJsonAsync(
            "/api/settings/jobs",
            new SettingsJobCreate(
                agentId,
                "other-job",
                "Other job",
                "Owned by another user",
                "0 8 * * *",
                "Other message",
                CreatorUserId: otherUserId),
            JsonOptions)).StatusCode);

        var runtimePath = $"/api/settings/runtime/users/{userId}/agents/{agentId}/jobs";
        using var readClient = factory.CreateClient();
        readClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Route, OpenParrotCapabilities.JobsRuntimeRead));
        var initialListResponse = await readClient.GetAsync(runtimePath);
        Assert.Equal(HttpStatusCode.OK, initialListResponse.StatusCode);
        Assert.Empty((await initialListResponse.Content.ReadFromJsonAsync<IReadOnlyList<SettingsJobRecord>>(JsonOptions))!);

        var unassignedResponse = await readClient.GetAsync(
            $"/api/settings/runtime/users/{unassignedUserId}/agents/{agentId}/jobs");
        Assert.Equal(HttpStatusCode.Forbidden, unassignedResponse.StatusCode);
        Assert.Contains(
            "not assigned to the requested agent",
            await unassignedResponse.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);

        using var wrongServiceClient = factory.CreateClient();
        wrongServiceClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Egress, OpenParrotCapabilities.JobsRuntimeRead));
        Assert.Equal(HttpStatusCode.Forbidden, (await wrongServiceClient.GetAsync(runtimePath)).StatusCode);
        wrongServiceClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Connect, OpenParrotCapabilities.JobsRuntimeRead));
        Assert.Equal(HttpStatusCode.Forbidden, (await wrongServiceClient.GetAsync(runtimePath)).StatusCode);

        using var writeClient = factory.CreateClient();
        writeClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Route, OpenParrotCapabilities.JobsRuntimeWrite));
        var createResponse = await writeClient.PutAsJsonAsync(
            runtimePath + "/own-job",
            new SettingsJobUpsert(
                "Own job",
                "Owned by the run user",
                "0 6 * * *",
                "Run the weather skill",
                TimeZone: "Europe/Berlin",
                CreatorUserId: otherUserId),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<SettingsJobRecord>(JsonOptions);
        Assert.NotNull(created);
        Assert.Equal(userId, created!.CreatorUserId);

        var foreignUpdate = await writeClient.PutAsJsonAsync(
            runtimePath + "/other-job",
            new SettingsJobUpsert("Attempt", "Attempt", "0 9 * * *", "Attempt"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.NotFound, foreignUpdate.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await writeClient.DeleteAsync(runtimePath + "/other-job")).StatusCode);

        var finalListResponse = await readClient.GetAsync(runtimePath);
        var visibleJobs = await finalListResponse.Content.ReadFromJsonAsync<IReadOnlyList<SettingsJobRecord>>(JsonOptions);
        var visibleJob = Assert.Single(visibleJobs!);
        Assert.Equal("own-job", visibleJob.JobId);
        Assert.Equal(userId, visibleJob.CreatorUserId);
        Assert.Equal(HttpStatusCode.NoContent, (await writeClient.DeleteAsync(runtimePath + "/own-job")).StatusCode);
    }

    [Fact]
    public async Task InternalServiceBearerToken_CanAccess_RuntimeEndpoints()
    {

        await using var factory = new SettingsApiFactory(_connectionString);

        var setupClient = factory.CreateClient();
        setupClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        await setupClient.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);

        await setupClient.PutAsJsonAsync("/api/settings/channels/telegram/main-bot", new TelegramChannelSettingsUpsert(
            DisplayName: "Main Bot",
            Enabled: true,
            BotToken: "123456:ABCDEF-secret",
            PollingEnabled: true,
            ParseMode: "Markdown",
            AllowedUsers: [new TelegramChannelAllowedUserUpsert("12345", 12345)]), JsonOptions);

        await setupClient.PutAsJsonAsync("/api/settings/agents/jarvis/channels/Telegram", new AgentChannelBindingUpsert(
            ChannelId: "main-bot",
            Enabled: true), JsonOptions);

        var tokenClient = factory.CreateClient();
        tokenClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(
                factory.Services.GetRequiredService<IConfiguration>(),
                OpenParrotServicePrincipals.Connect,
                OpenParrotCapabilities.TelegramRuntimeSend));

        var runtimeResponse = await tokenClient.GetAsync("/api/settings/runtime/agents/jarvis/channels/telegram");

        Assert.Equal(HttpStatusCode.Forbidden, runtimeResponse.StatusCode);

        tokenClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer",
            TestJwt.IssueInternalServiceToken(
                factory.Services.GetRequiredService<IConfiguration>(),
                OpenParrotServicePrincipals.Route,
                $"{OpenParrotCapabilities.AgentRuntimeRead},{OpenParrotCapabilities.TelegramRuntimeSend}"));
        var summaryResponse = await tokenClient.GetAsync("/api/settings/runtime/agents/jarvis/channels/telegram/summary");
        Assert.Equal(HttpStatusCode.OK, summaryResponse.StatusCode);
        var summaryBody = await summaryResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain("123456:ABCDEF-secret", summaryBody);
        var summary = await summaryResponse.Content.ReadFromJsonAsync<TelegramChannelSettingsRecord>(JsonOptions);
        Assert.NotNull(summary);
        Assert.Null(summary.BotTokenPreview);
        Assert.Equal("main-bot", summary.ChannelId);
        Assert.Equal(12345, Assert.Single(summary.AllowedUsers!).ChatId);
        var routeSecretResponse = await tokenClient.GetAsync("/api/settings/runtime/agents/jarvis/channels/telegram");
        Assert.Equal(HttpStatusCode.Forbidden, routeSecretResponse.StatusCode);

        var disableResponse = await setupClient.PutAsJsonAsync("/api/settings/agents/jarvis/channels/Telegram",
            new AgentChannelBindingUpsert("main-bot", Enabled: false), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, disableResponse.StatusCode);
        var disabledSummary = await tokenClient.GetAsync("/api/settings/runtime/agents/jarvis/channels/telegram/summary");
        Assert.Equal(HttpStatusCode.NotFound, disabledSummary.StatusCode);
    }

    [Fact]
    public async Task TelegramChannelSettings_AndAgentBinding_Work()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);

        var channelResponse = await client.PutAsJsonAsync("/api/settings/channels/telegram/main-bot", new TelegramChannelSettingsUpsert(
            DisplayName: "Main Bot",
            Enabled: true,
            BotToken: "123456:ABCDEF-secret",
            PollingEnabled: true,
            ParseMode: "Markdown",
            AllowedUsers:
            [
                new TelegramChannelAllowedUserUpsert("12345", 12345),
                new TelegramChannelAllowedUserUpsert("67890", 67890)
            ]), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, channelResponse.StatusCode);
        var channel = await channelResponse.Content.ReadFromJsonAsync<TelegramChannelSettingsRecord>(JsonOptions);
        Assert.NotNull(channel);
        Assert.True(channel!.HasBotToken);
        Assert.EndsWith("cret", channel.BotTokenPreview, StringComparison.Ordinal);
        Assert.Equal([12345L, 67890L], channel.AllowedUsers!.Select(x => x.ChatId).OrderBy(x => x).ToArray());

        var bindingResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis/channels/Telegram", new AgentChannelBindingUpsert(
            ChannelId: "main-bot",
            Enabled: true), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, bindingResponse.StatusCode);
        var binding = await bindingResponse.Content.ReadFromJsonAsync<AgentChannelBindingRecord>(JsonOptions);
        Assert.NotNull(binding);
        Assert.Equal("jarvis", binding!.AgentId);
        Assert.Equal(SettingsChannelKind.Telegram, binding.ChannelKind);
        Assert.Equal("main-bot", binding.ChannelId);

        var bindingsResponse = await client.GetAsync("/api/settings/agents/jarvis/channels");
        var bindings = await bindingsResponse.Content.ReadFromJsonAsync<AgentChannelBindingRecord[]>(JsonOptions);
        Assert.NotNull(bindings);
        Assert.Single(bindings!);

        await using (var connection = new NpgsqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT \"BotTokenCiphertext\" FROM \"TelegramChannels\" WHERE \"ChannelId\" = 'main-bot' LIMIT 1";
            var storedCiphertext = (string?)await command.ExecuteScalarAsync();

            Assert.False(string.IsNullOrWhiteSpace(storedCiphertext));
            Assert.NotEqual("123456:ABCDEF-secret", storedCiphertext);
        }
    }

    [Fact]
    public async Task EmailAccountSettings_AndAgentBinding_Work()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);

        var accountResponse = await client.PutAsJsonAsync("/api/settings/channels/email/primary", new EmailAccountSettingsUpsert(
            DisplayName: "Primary Mailbox",
            Enabled: true,
            ImapHost: "imap.example.com",
            ImapPort: 993,
            ImapUseSsl: true,
            ImapUsername: "ops@example.com",
            ImapPassword: "imap-secret",
            SmtpHost: "smtp.example.com",
            SmtpPort: 587,
            SmtpSecurity: "StartTls",
            SmtpUsername: "ops@example.com",
            SmtpPassword: "smtp-secret",
            FromAddress: "ops@example.com"), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, accountResponse.StatusCode);
        var account = await accountResponse.Content.ReadFromJsonAsync<EmailAccountSettingsRecord>(JsonOptions);
        Assert.NotNull(account);
        Assert.True(account!.HasImapPassword);
        Assert.True(account.HasSmtpPassword);
        Assert.Equal(993, account.ImapPort);

        var bindingResponse = await client.PutAsJsonAsync("/api/settings/channels/email/primary/polling", new EmailAccountPollingUpsert(
            Enabled: true,
            PollingIntervalSeconds: 120,
            Folder: "INBOX"), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, bindingResponse.StatusCode);
        var polling = await bindingResponse.Content.ReadFromJsonAsync<EmailAccountPollingRecord>(JsonOptions);
        Assert.NotNull(polling);
        Assert.Equal("primary", polling!.AccountId);
        Assert.Equal(120, polling.PollingIntervalSeconds);
        Assert.Equal("INBOX", polling.Folder);

        var ruleCreate = await client.PostAsJsonAsync("/api/settings/channels/email/primary/rules", new EmailRoutingRuleUpsert(
            TargetAgentId: "jarvis",
            Priority: 100,
            MatchFolder: null,
            MatchFromContains: null,
            MatchToContains: null,
            MatchSubjectContains: null,
            Enabled: true), JsonOptions);
        Assert.Equal(HttpStatusCode.Created, ruleCreate.StatusCode);

        var runtimeResponse = await client.GetAsync("/api/settings/runtime/agents/jarvis/email/accounts/primary");
        Assert.Equal(HttpStatusCode.OK, runtimeResponse.StatusCode);
        var runtime = await runtimeResponse.Content.ReadFromJsonAsync<EmailAccountRuntimeRecord>(JsonOptions);
        Assert.NotNull(runtime);
        Assert.Equal("imap-secret", runtime!.ImapPassword);
        Assert.Equal("smtp-secret", runtime.SmtpPassword);
        Assert.Equal(120, runtime.PollingIntervalSeconds);
        Assert.Single(runtime.EnabledRules);
        Assert.Equal("jarvis", runtime.EnabledRules[0].TargetAgentId);

        var advanceResponse = await client.PostAsync("/api/settings/runtime/email/accounts/primary/advance?uid=42", content: null);
        Assert.Equal(HttpStatusCode.NoContent, advanceResponse.StatusCode);

        runtime = await (await client.GetAsync("/api/settings/runtime/agents/jarvis/email/accounts/primary"))
            .Content.ReadFromJsonAsync<EmailAccountRuntimeRecord>(JsonOptions);
        Assert.NotNull(runtime);
        Assert.Equal(42u, runtime!.LastSeenImapUid);

        var agentAccounts = await client.GetFromJsonAsync<AgentEmailAccountSummary[]>(
            "/api/settings/agents/jarvis/channels/email/accounts", JsonOptions);
        Assert.NotNull(agentAccounts);
        Assert.Single(agentAccounts!);
        Assert.Equal("primary", agentAccounts![0].AccountId);
        Assert.True(agentAccounts[0].HasEnabledRule);

        await using (var connection = new NpgsqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT \"ImapPasswordCiphertext\", \"SmtpPasswordCiphertext\" FROM \"EmailAccounts\" WHERE \"AccountId\" = 'primary' LIMIT 1";
            await using var reader = await command.ExecuteReaderAsync();

            Assert.True(await reader.ReadAsync());
            var imapCiphertext = reader.IsDBNull(0) ? null : reader.GetString(0);
            var smtpCiphertext = reader.IsDBNull(1) ? null : reader.GetString(1);

            Assert.False(string.IsNullOrWhiteSpace(imapCiphertext));
            Assert.False(string.IsNullOrWhiteSpace(smtpCiphertext));
            Assert.NotEqual("imap-secret", imapCiphertext);
            Assert.NotEqual("smtp-secret", smtpCiphertext);
        }
    }

    [Fact]
    public async Task ToolsApi_IgnoresLegacyFileRegistry_AndRejectsSettingsAuthoredDefinitions()
    {
        var toolsPath = Path.Combine(Path.GetTempPath(), $"openparrot-settings-tools-source-{Guid.NewGuid():N}.json");

        File.WriteAllText(toolsPath, JsonSerializer.Serialize(new
        {
            tools = new object[]
            {
                new ToolDefinition(
                    Name: "echo_json",
                    Description: "File-backed duplicate.",
                    JsonSchema: null,
                    ExecutionKind: "external",
                    TimeoutMs: 1000,
                    RiskLevel: "low",
                    Command: new ExternalToolCommand(
                        Path: "file_echo.sh",
                        ParametersSchema: "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
                        Runner: "sh")),
                new ToolDefinition(
                    Name: "file_only_tool",
                    Description: "File-only tool.",
                    JsonSchema: null,
                    ExecutionKind: "external",
                    TimeoutMs: 1000,
                    RiskLevel: "low",
                    Command: new ExternalToolCommand(
                        Path: "file_only.sh",
                        ParametersSchema: "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
                        Runner: "sh"))
            }
        }, JsonOptions));

        await using var factory = new SettingsApiFactory(_connectionString, toolRegistryPath: toolsPath);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var settingsTool = new ToolDefinition(
            Name: "echo_json",
            Description: "Settings-backed tool.",
            JsonSchema: null,
            ExecutionKind: "external",
            TimeoutMs: 1000,
            RiskLevel: "low",
            Command: new ExternalToolCommand(
                Path: "echo_json.sh",
                ParametersSchema: "{\"type\":\"object\",\"properties\":{\"message\":{\"type\":\"string\"}},\"required\":[\"message\"],\"additionalProperties\":false}",
                Arguments: ["{{message}}"],
                Runner: "sh"));

        var createToolResponse = await client.PostAsJsonAsync("/api/settings/tools", new ToolCreate(settingsTool), JsonOptions);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, createToolResponse.StatusCode);

        var listResponse = await client.GetAsync("/api/settings/tools");
        var tools = await listResponse.Content.ReadFromJsonAsync<ToolRecord[]>(JsonOptions);

        Assert.NotNull(tools);
        Assert.DoesNotContain(tools!, tool => tool.Name == "file_only_tool");
        Assert.DoesNotContain(tools!, tool => tool.Name == "echo_json");
        Assert.DoesNotContain(tools!, tool => tool.Name == "virus_scan");

        File.Delete(toolsPath);
    }

    [Fact]
    public async Task LegacyExternalToolDefinitionCreation_IsForbidden()
    {

        await using var factory = new SettingsApiFactory(_connectionString);

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var toolDefinition = new ToolDefinition(
            Name: "web_search_brave",
            Description: "Brave search client.",
            JsonSchema: null,
            ExecutionKind: "external",
            TimeoutMs: 1000,
            RiskLevel: "low",
            Command: new ExternalToolCommand(
                Path: "echo_json.sh",
                ParametersSchema: "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
                Runner: "sh"),
            RuntimeConfigSchema:
            [
                new ExternalToolRuntimeConfigField(
                    Key: "country",
                    Label: "Country",
                    TargetEnvironmentVariable: "BRAVE_SEARCH_COUNTRY"),
                new ExternalToolRuntimeConfigField(
                    Key: "braveApiKey",
                    Label: "Brave API key",
                    TargetEnvironmentVariable: "BRAVE_SEARCH_API_KEY",
                    Type: ExternalToolRuntimeConfigFieldType.Secret,
                    Required: true)
            ]);

        var createToolResponse = await client.PostAsJsonAsync("/api/settings/tools", new ToolCreate(toolDefinition), JsonOptions);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, createToolResponse.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignedToolAllowlist_RejectsNewNativeGrants_AndPreservesPackage(bool managed)
    {
        var fixture = CreateSignedRuntimeToolBundle();
        try
        {
            var settings = new Dictionary<string, string?>
            {
                ["OpenParrot:Tools:SignedBundleRoot"] = fixture.BundleRoot,
                ["OpenParrot:Tools:SigningCertificatePath"] = fixture.CertificatePath
            };
            if (managed)
            {
                var packageRoot = Path.Combine(fixture.Root, "packages");
                Directory.CreateDirectory(packageRoot);
                await File.WriteAllTextAsync(Path.Combine(packageRoot, "legacy-state.json"), "{\"enabled\":false}");
                settings["OpenParrot:Tools:PackageRoot"] = packageRoot;
            }
            var originalFiles = Directory.GetFiles(fixture.Root, "*", SearchOption.AllDirectories)
                .ToDictionary(path => path, path => SHA256.HashData(File.ReadAllBytes(path)));
            await using var factory = new SettingsApiFactory(_connectionString, extraSettings: settings);
            using var client = factory.CreateClient();
            using var scope = factory.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            var db = scope.ServiceProvider.GetRequiredService<SettingsDbContext>();
            var catalog = scope.ServiceProvider.GetRequiredService<SignedToolBundle>();
            Assert.False(await db.Tools.AnyAsync(x => x.Name == fixture.Definition.Name));
            Assert.Null(scope.ServiceProvider.GetService<ToolPackageManager>());
            Assert.Empty(catalog.Definitions);
            Assert.False(catalog.IsExecutable(fixture.Definition.Name));
            var saved = await store.UpsertAgentAsync("signed-allowlist-probe",
                new AgentConfigurationUpsert("Signed allowlist probe", "Test signed references", LlmProviderKind.OpenAI,
                    "gpt-4o-mini", ToolAllowlist: [fixture.Definition.Name, "unknown-package"],
                    AllowedToolRiskLevels: ["high"]), CancellationToken.None);
            Assert.Empty(saved.ToolAllowlist!);
            var runtime = await store.GetRuntimeAsync(saved.AgentId, CancellationToken.None);
            Assert.Empty(runtime!.Agent.ToolAllowlist!);
            Assert.Contains(await store.ListToolsAsync(CancellationToken.None), tool => tool.Name == "clock");
            Assert.DoesNotContain(await store.ResolveAllowedToolsAsync(
                ["*", fixture.Definition.Name], CancellationToken.None), tool => tool.Definition.IsExternal());
            var request = new ToolRunnerExecutionBundleRequest(fixture.Definition.Name,
                ToolRunnerDefinitionDigest.Compute(fixture.Definition));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.GetToolRunnerExecutionBundleAsync(request, CancellationToken.None));
            Assert.Contains("external_tools_disabled", error.Message);
            Assert.Equal(originalFiles.Keys.Order(), Directory.GetFiles(fixture.Root, "*", SearchOption.AllDirectories).Order());
            foreach (var (path, hash) in originalFiles)
            {
                Assert.Equal(hash, SHA256.HashData(await File.ReadAllBytesAsync(path)));
            }
        }
        finally { Directory.Delete(fixture.Root, recursive: true); }
    }

    [Fact]
    public async Task SignedExternalTool_IsUnavailableAndItsPackageIsPreserved()
    {
        var fixture = CreateSignedRuntimeToolBundle();
        try
        {
            await using var factory = new SettingsApiFactory(_connectionString, extraSettings: new Dictionary<string, string?>
            {
                ["OpenParrot:Tools:SignedBundleRoot"] = fixture.BundleRoot,
                ["OpenParrot:Tools:SigningCertificatePath"] = fixture.CertificatePath
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            using var scope = factory.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            var db = scope.ServiceProvider.GetRequiredService<SettingsDbContext>();
            var digest = ToolRunnerDefinitionDigest.Compute(fixture.Definition);
            var request = new ToolRunnerExecutionBundleRequest(fixture.Definition.Name, digest);

            Assert.False(await db.Tools.AnyAsync(x => x.Name == fixture.Definition.Name));
            Assert.Null(await store.GetToolAsync(fixture.Definition.Name, CancellationToken.None));
            Assert.DoesNotContain(await store.ListToolsAsync(CancellationToken.None), tool => tool.Definition.IsExternal());
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.GetToolRunnerExecutionBundleAsync(request, CancellationToken.None));
            Assert.Contains("external_tools_disabled", error.Message);
            Assert.True(File.Exists(Path.Combine(fixture.BundleRoot, "manifest.json")));

        }
        finally
        {
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    [Fact]
    public async Task ToolPackageUpload_IsAbsentForJsonAndMultipart()
    {
        var fixture = CreateSignedRuntimeToolBundle();
        try
        {
            var packageRoot = Path.Combine(fixture.Root, "packages");
            await using var factory = new SettingsApiFactory(_connectionString, extraSettings: new Dictionary<string, string?>
            {
                ["OpenParrot:Tools:PackageRoot"] = packageRoot,
                ["OpenParrot:Tools:SignedBundleRoot"] = fixture.BundleRoot,
                ["OpenParrot:Tools:SigningCertificatePath"] = fixture.CertificatePath,
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            using var invalid = await client.PostAsJsonAsync("/api/settings/tool-packages/uploads",
                new { fileName = "echo.zip", base64Data = "UEs=" });
            Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);

            var archivePath = Path.Combine(fixture.Root, "echo.zip");
            ZipFile.CreateFromDirectory(fixture.BundleRoot, archivePath);
            using var upload = new MultipartFormDataContent();
            upload.Add(new ByteArrayContent(File.ReadAllBytes(archivePath)), "package", "echo.zip");
            using var accepted = await client.PostAsync("/api/settings/tool-packages/uploads", upload);
            Assert.Equal(HttpStatusCode.NotFound, accepted.StatusCode);

        }
        finally { Directory.Delete(fixture.Root, recursive: true); }
    }

    private static (string Root, string BundleRoot, string CertificatePath, ToolDefinition Definition) CreateSignedRuntimeToolBundle()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-signed-runtime-{Guid.NewGuid():N}");
        var bundle = Path.Combine(root, "bundle");
        Directory.CreateDirectory(Path.Combine(bundle, "definitions"));
        Directory.CreateDirectory(Path.Combine(bundle, "files"));
        var command = new ExternalToolCommand("files/echo.sh", "{\"type\":\"object\"}",
            Runner: "sh", Sandbox: ExternalToolSandboxMode.GVisor);
        var definition = new ToolDefinition("signed_runtime_test", "Signed runtime test tool", null, "external", 1000,
            Command: command,
            RuntimeConfigSchema:
            [
                new ExternalToolRuntimeConfigField("region", "Region", "SIGNED_TOOL_REGION", DefaultValue: "default-region"),
                new ExternalToolRuntimeConfigField("apiKey", "API key", "SIGNED_TOOL_API_KEY", ExternalToolRuntimeConfigFieldType.Secret, Required: true)
            ]);
        var commandBytes = Encoding.UTF8.GetBytes("#!/bin/sh\nprintf 'ok'\n");
        var definitionBytes = JsonSerializer.SerializeToUtf8Bytes(definition, JsonOptions);
        File.WriteAllBytes(Path.Combine(bundle, "files", "echo.sh"), commandBytes);
        File.WriteAllBytes(Path.Combine(bundle, "definitions", "echo.json"), definitionBytes);
        static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            tools = new[] { new { definitionPath = "definitions/echo.json", sha256 = Hash(definitionBytes) } },
            files = new[] { new { path = "files/echo.sh", sha256 = Hash(commandBytes) } }
        });
        File.WriteAllBytes(Path.Combine(bundle, "manifest.json"), manifestBytes);
        using var rsa = RSA.Create(2048);
        var certificateRequest = new CertificateRequest("CN=OpenParrot signed runtime test", rsa,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var certificatePath = Path.Combine(root, "tool-signing.cer");
        File.WriteAllBytes(certificatePath, certificate.Export(X509ContentType.Cert));
        File.WriteAllText(Path.Combine(bundle, "manifest.sig"),
            Convert.ToBase64String(rsa.SignData(manifestBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)));
        return (root, bundle, certificatePath, definition);
    }

    [Fact]
    public async Task SkillUpdate_ReturnsConflict_WhenSynonymMatchesAnotherSkillAlias()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);

        var firstSkillResponse = await client.PostAsJsonAsync("/api/settings/skills", new SkillCreate(
            Name: "security-news",
            Description: "Security headlines",
            Markdown: "# Security\n\nNews."), JsonOptions);
        Assert.Equal(HttpStatusCode.Created, firstSkillResponse.StatusCode);

        var secondSkillResponse = await client.PostAsJsonAsync("/api/settings/skills", new SkillCreate(
            Name: "threat-watch",
            Description: "Threat watch",
            Markdown: "# Threats\n\nWatch."), JsonOptions);
        Assert.Equal(HttpStatusCode.Created, secondSkillResponse.StatusCode);

        var updateResponse = await client.PutAsJsonAsync("/api/settings/skills/threat-watch", new SkillUpsert(
            Description: "Threat watch",
            Markdown: "# Threats\n\nWatch.",
            Synonyms: ["security-news"]), JsonOptions);

        Assert.Equal(HttpStatusCode.Conflict, updateResponse.StatusCode);
        Assert.Contains("security-news", await updateResponse.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AgentRuntime_ReturnsOnlyCompactAllowlistedDelegationTargets_InAllowlistOrder()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        foreach (var target in new[]
        {
            new { AgentId = "rese", DisplayName = "Rese", Description = "Researches trustworthy evidence.", Prompt = "TARGET_RESE_PRIVATE_INSTRUCTIONS" },
            new { AgentId = "anne", DisplayName = "Anne", Description = "Analyzes evidence and proposals.", Prompt = "TARGET_ANNE_PRIVATE_INSTRUCTIONS" },
            new { AgentId = "rogue", DisplayName = "Rogue", Description = "Must not be returned.", Prompt = "TARGET_ROGUE_PRIVATE_INSTRUCTIONS" },
        })
        {
            var response = await client.PutAsJsonAsync($"/api/settings/agents/{target.AgentId}", new AgentConfigurationUpsert(
                target.DisplayName,
                target.Description,
                LlmProviderKind.OpenAI,
                "gpt-5.4-mini"), JsonOptions);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var orchestratorResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Coordinates specialist agents.",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist:
            [
                "agent_delegate",
                "agent_delegation_status",
                "agent_delegation_plan",
                "agent_delegation_plan_append",
                "agent_delegation_plan_status",
            ])
        {
            DelegationAllowlist = ["anne", "rese"]
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, orchestratorResponse.StatusCode);

        var runtimeResponse = await client.GetAsync("/api/settings/agents/jarvis/runtime");
        Assert.Equal(HttpStatusCode.OK, runtimeResponse.StatusCode);
        var runtimeJson = await runtimeResponse.Content.ReadAsStringAsync();
        var runtime = JsonSerializer.Deserialize<AgentRuntimeSettingsDocument>(runtimeJson, JsonOptions);

        Assert.NotNull(runtime);
        Assert.Collection(
            runtime!.DelegationTargets,
            target =>
            {
                Assert.Equal("anne", target.AgentId);
                Assert.Equal("Anne", target.DisplayName);
                Assert.Equal("Analyzes evidence and proposals.", target.Description);
            },
            target =>
            {
                Assert.Equal("rese", target.AgentId);
                Assert.Equal("Rese", target.DisplayName);
                Assert.Equal("Researches trustworthy evidence.", target.Description);
            });
        Assert.DoesNotContain("rogue", runtime.DelegationTargets.Select(target => target.AgentId));
        Assert.DoesNotContain("TARGET_ANNE_PRIVATE_INSTRUCTIONS", runtimeJson, StringComparison.Ordinal);
        Assert.DoesNotContain("TARGET_RESE_PRIVATE_INSTRUCTIONS", runtimeJson, StringComparison.Ordinal);
        Assert.DoesNotContain("TARGET_ROGUE_PRIVATE_INSTRUCTIONS", runtimeJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentSave_RequiresNonBlankDescription_WithoutChangingExistingAgent()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var blankCreateResponse = await client.PutAsJsonAsync("/api/settings/agents/blank-agent", new AgentConfigurationUpsert(
            "Blank",
            "   ",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, blankCreateResponse.StatusCode);
        Assert.Contains("description is required.", await blankCreateResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/settings/agents/blank-agent")).StatusCode);

        var createResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Original description",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);

        var blankUpdateResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Changed Jarvis",
            "\t\n",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, blankUpdateResponse.StatusCode);
        Assert.Contains("description is required.", await blankUpdateResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var unchanged = await (await client.GetAsync("/api/settings/agents/jarvis"))
            .Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);
        Assert.NotNull(unchanged);
        Assert.Equal("Jarvis", unchanged!.DisplayName);
        Assert.Equal("Original description", unchanged.Description);
    }

    [Fact]
    public async Task AgentSave_DropsUnknownToolAndSkillReferences()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var unknownToolResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist: ["missing_tool", "virus_scan"]), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, unknownToolResponse.StatusCode);

        var agentAfterToolDrop = await (await client.GetAsync("/api/settings/agents/jarvis"))
            .Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);
        Assert.NotNull(agentAfterToolDrop);
        Assert.Empty(agentAfterToolDrop!.ToolAllowlist ?? []);

        var unknownSkillResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini")
        {
            SkillAllowlist = ["missing-skill"]
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, unknownSkillResponse.StatusCode);

        var agentAfterSkillDrop = await (await client.GetAsync("/api/settings/agents/jarvis"))
            .Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);
        Assert.NotNull(agentAfterSkillDrop);
        Assert.Empty(agentAfterSkillDrop!.SkillAllowlist ?? []);

        var invalidRiskResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            AllowedToolRiskLevels: ["low", "hazardous"]), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, invalidRiskResponse.StatusCode);
        Assert.Contains("AllowedToolRiskLevels", await invalidRiskResponse.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        var skillResponse = await client.PostAsJsonAsync("/api/settings/skills", new SkillCreate(
            Name: "briefing",
            Description: "Briefing skill",
            Markdown: "# Briefing"), JsonOptions);
        Assert.Equal(HttpStatusCode.Created, skillResponse.StatusCode);

        var skillApprovalWithoutSettingsReadResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini")
        {
            SkillAllowlist = ["briefing"]
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, skillApprovalWithoutSettingsReadResponse.StatusCode);

        var skillWithDedicatedSettingsReadResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist: ["settings_skill_read"])
        {
            SkillAllowlist = ["briefing"]
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, skillWithDedicatedSettingsReadResponse.StatusCode);

        var createResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);

        var selfDelegationResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini")
        {
            DelegationAllowlist = ["jarvis"]
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, selfDelegationResponse.StatusCode);
        Assert.Contains("cannot delegate to itself", await selfDelegationResponse.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        var unknownDelegationResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini")
        {
            DelegationAllowlist = ["missing-agent"]
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, unknownDelegationResponse.StatusCode);
        Assert.Contains("Unknown delegation target", await unknownDelegationResponse.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AgentSave_KeepsWildcardPatternAndRiskLevelCoverage()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var settingsReadPatternResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist: ["settings_*_read"],
            AllowedToolRiskLevels: ["low", "medium", "high"]), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, settingsReadPatternResponse.StatusCode);

        var settingsReadAgent = await (await client.GetAsync("/api/settings/agents/jarvis"))
            .Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);
        Assert.NotNull(settingsReadAgent);
        Assert.Equal(new[] { "settings_*_read" }, settingsReadAgent!.ToolAllowlist);

        var broadPatternResponse = await client.PutAsJsonAsync("/api/settings/agents/james", new AgentConfigurationUpsert(
            "James",
            "Orchestrator",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist: ["*"],
            AllowedToolRiskLevels: ["critical"]), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, broadPatternResponse.StatusCode);

        var broadPatternAgent = await (await client.GetAsync("/api/settings/agents/james"))
            .Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);
        Assert.NotNull(broadPatternAgent);
        Assert.Equal(new[] { "*" }, broadPatternAgent!.ToolAllowlist);

        var riskTooLowResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist: ["email_send"],
            AllowedToolRiskLevels: ["low"]), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, riskTooLowResponse.StatusCode);
        var riskTooLowBody = await riskTooLowResponse.Content.ReadAsStringAsync();
        Assert.Contains("high", riskTooLowBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("email_send", riskTooLowBody, StringComparison.OrdinalIgnoreCase);

        var patternRiskTooLowResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist: ["*"],
            AllowedToolRiskLevels: ["low"]), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, patternRiskTooLowResponse.StatusCode);
        Assert.Contains("risk", await patternRiskTooLowResponse.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AgentSave_WildcardPattern_SatisfiesSkillDependency()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createSkillResponse = await client.PostAsJsonAsync("/api/settings/skills", new SkillCreate(
            Name: "briefing",
            Description: "Briefing skill",
            Markdown: "# Briefing"), JsonOptions);
        Assert.Equal(HttpStatusCode.Created, createSkillResponse.StatusCode);

        var starPatternResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist: ["*"],
            AllowedToolRiskLevels: ["critical"])
        {
            SkillAllowlist = ["briefing"]
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, starPatternResponse.StatusCode);

        var settingsReadPatternResponse = await client.PutAsJsonAsync("/api/settings/agents/james", new AgentConfigurationUpsert(
            "James",
            "Orchestrator",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist: ["settings_*_read"],
            AllowedToolRiskLevels: ["low", "medium", "high", "critical"])
        {
            SkillAllowlist = ["briefing"]
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, settingsReadPatternResponse.StatusCode);
    }

    [Fact]
    public async Task AgentSave_DelegationAllowlist_RequiresAllAgentDelegateTools()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var scribeResponse = await client.PutAsJsonAsync("/api/settings/agents/scribe", new AgentConfigurationUpsert(
            "Scribe",
            "Delegated note taker",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, scribeResponse.StatusCode);

        var noToolsResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini")
        {
            DelegationAllowlist = ["scribe"]
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, noToolsResponse.StatusCode);
        var noToolsBody = await noToolsResponse.Content.ReadAsStringAsync();
        Assert.Contains("agent_delegate", noToolsBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("agent_delegation_status", noToolsBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("agent_delegation_plan", noToolsBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("agent_delegation_plan_append", noToolsBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("agent_delegation_plan_status", noToolsBody, StringComparison.OrdinalIgnoreCase);

        var partialToolsResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist: ["agent_delegate"])
        {
            DelegationAllowlist = ["scribe"]
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, partialToolsResponse.StatusCode);
        var partialBody = await partialToolsResponse.Content.ReadAsStringAsync();
        Assert.Contains("agent_delegation_status", partialBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("agent_delegation_plan", partialBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("agent_delegation_plan_append", partialBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("agent_delegation_plan_status", partialBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("agent_delegate,", partialBody, StringComparison.OrdinalIgnoreCase);

        var allLiteralsResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist:
            [
                "agent_delegate",
                "agent_delegation_status",
                "agent_delegation_plan",
                "agent_delegation_plan_append",
                "agent_delegation_plan_status",
            ])
        {
            DelegationAllowlist = ["scribe"]
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, allLiteralsResponse.StatusCode);

        var agentPrefixResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist: ["agent_*"])
        {
            DelegationAllowlist = ["scribe"]
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, agentPrefixResponse.StatusCode);

        var starResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist: ["*"],
            AllowedToolRiskLevels: ["low", "medium", "high", "critical"])
        {
            DelegationAllowlist = ["scribe"]
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, starResponse.StatusCode);

        var noDelegationResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, noDelegationResponse.StatusCode);
    }

    [Fact]
    public async Task AgentSave_RejectsInvalidWildcardPattern()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var tooLowRiskNoToolsResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist: ["clock"],
            AllowedToolRiskLevels: ["critical"]), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, tooLowRiskNoToolsResponse.StatusCode);
    }

    [Fact]
    public async Task LegacyToolCreation_IsForbidden_EvenWhenCommandExists()
    {
        var commandsRoot = Path.Combine(Path.GetTempPath(), $"openparrot-commands-{Guid.NewGuid():N}");
        Directory.CreateDirectory(commandsRoot);
        File.WriteAllText(Path.Combine(commandsRoot, "echo.sh"), "#!/bin/sh\nprintf 'ok'\n");

        await using var factory = new SettingsApiFactory(_connectionString, commandsRootPath: commandsRoot);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var toolCreateResponse = await client.PostAsJsonAsync("/api/settings/tools", new ToolCreate(
            new ToolDefinition(
                "echo_helper",
                "Echo helper.",
                null,
                "external",
                1000,
                Command: new ExternalToolCommand(
                    Path: "echo.sh",
                    ParametersSchema: "{\"type\":\"object\",\"properties\":{\"message\":{\"type\":\"string\"}},\"required\":[\"message\"],\"additionalProperties\":false}",
                    Runner: "sh"))), JsonOptions);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, toolCreateResponse.StatusCode);
        Directory.Delete(commandsRoot, recursive: true);
    }

    [Theory]
    [InlineData("small.png")]
    [InlineData("animated.gif")]
    public async Task AgentAvatar_UploadFetchAndDelete_Work(string fixture)
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            DisplayName: "Jarvis",
            Description: "Ops assistant",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-5.4-mini"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);

        using var upload = new MultipartFormDataContent();
        using var avatarContent = new ByteArrayContent(WorkspacePictureProcessorTests.Fixture(fixture));
        avatarContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        upload.Add(avatarContent, "avatar", "jarvis.png");
        upload.Add(new StringContent("0"), "cropX");
        upload.Add(new StringContent("0"), "cropY");
        upload.Add(new StringContent("1"), "cropSize");

        var uploadResponse = await client.PutAsync("/api/settings/agents/jarvis/avatar", upload);
        Assert.Equal(HttpStatusCode.OK, uploadResponse.StatusCode);
        var updated = await uploadResponse.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);
        Assert.NotNull(updated);
        Assert.NotNull(updated!.AvatarUpdatedAt);

        var getAgentResponse = await client.GetAsync("/api/settings/agents/jarvis");
        var agent = await getAgentResponse.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions);
        Assert.Equal(HttpStatusCode.OK, getAgentResponse.StatusCode);
        Assert.NotNull(agent);
        Assert.NotNull(agent!.AvatarUpdatedAt);

        var fetchAvatarResponse = await client.GetAsync("/api/settings/agents/jarvis/avatar");
        Assert.Equal(HttpStatusCode.OK, fetchAvatarResponse.StatusCode);
        Assert.Equal("image/png", fetchAvatarResponse.Content.Headers.ContentType?.MediaType);
        var fetchedBytes = await fetchAvatarResponse.Content.ReadAsByteArrayAsync();
        Assert.NotEmpty(fetchedBytes);
        using var bitmap = SkiaSharp.SKBitmap.Decode(fetchedBytes);
        Assert.Equal((100, 100), (bitmap.Width, bitmap.Height));
        if (fixture == "animated.gif") Assert.Equal(SkiaSharp.SKColors.Red, bitmap.GetPixel(50, 50));

        // Invalid replacement must not remove or change the existing avatar.
        using var invalid = new MultipartFormDataContent();
        invalid.Add(new ByteArrayContent("not an image"u8.ToArray()), "avatar", "bad.png");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsync("/api/settings/agents/jarvis/avatar", invalid)).StatusCode);
        Assert.Equal(fetchedBytes, await client.GetByteArrayAsync("/api/settings/agents/jarvis/avatar"));

        // Previously persisted animated GIFs are served verbatim, without migration.
        var oldGif = WorkspacePictureProcessorTests.Fixture("animated.gif");
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<OpenParrot.Settings.Services.SettingsStore>();
            await store.UpsertAgentAvatarAsync("jarvis", "image/gif", oldGif, default);
        }
        using var legacy = await client.GetAsync("/api/settings/agents/jarvis/avatar");
        Assert.Equal("image/gif", legacy.Content.Headers.ContentType!.MediaType);
        Assert.Equal(oldGif, await legacy.Content.ReadAsByteArrayAsync());

        var deleteResponse = await client.DeleteAsync("/api/settings/agents/jarvis/avatar");
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        var fetchDeletedResponse = await client.GetAsync("/api/settings/agents/jarvis/avatar");
        Assert.Equal(HttpStatusCode.NotFound, fetchDeletedResponse.StatusCode);
    }

    [Fact]
    public async Task LegacyToolCreation_IsForbidden_BeforeReferenceValidation()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var missingAgentTool = new ToolDefinition(
            Name: "restricted_echo",
            Description: "Echoes JSON.",
            JsonSchema: null,
            ExecutionKind: "external",
            TimeoutMs: 1000,
            AllowedAgents: ["missing-agent"],
            RiskLevel: "low",
            Command: new ExternalToolCommand(Path: "echo.sh", ParametersSchema: "{\"type\":\"object\"}", Runner: "sh"));

        var missingAgentResponse = await client.PostAsJsonAsync("/api/settings/tools", new ToolCreate(missingAgentTool), JsonOptions);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, missingAgentResponse.StatusCode);
    }

    [Fact]
    public async Task AgentDelete_CleansDelegationReferences_AndLegacyToolCreationStaysForbidden()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var jarvisResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, jarvisResponse.StatusCode);

        var scribeResponse = await client.PutAsJsonAsync("/api/settings/agents/scribe", new AgentConfigurationUpsert(
            "Scribe",
            "Delegated writer",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, scribeResponse.StatusCode);

        var delegateResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini",
            ToolAllowlist:
            [
                "agent_delegate",
                "agent_delegation_status",
                "agent_delegation_plan",
                "agent_delegation_plan_append",
                "agent_delegation_plan_status",
            ])
        {
            DelegationAllowlist = ["scribe"]
        }, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, delegateResponse.StatusCode);

        var deleteScribeResponse = await client.DeleteAsync("/api/settings/agents/scribe");
        Assert.Equal(HttpStatusCode.NoContent, deleteScribeResponse.StatusCode);

        var runtimeResponse = await client.GetAsync("/api/settings/agents/jarvis/runtime");
        Assert.Equal(HttpStatusCode.OK, runtimeResponse.StatusCode);
        var runtime = await runtimeResponse.Content.ReadFromJsonAsync<AgentRuntimeSettingsDocument>(JsonOptions);
        Assert.NotNull(runtime);
        Assert.NotNull(runtime!.Agent.DelegationAllowlist);
        Assert.Empty(runtime.Agent.DelegationAllowlist);

        var tool = new ToolDefinition(
            Name: "restricted_echo_for_delete",
            Description: "Echoes JSON.",
            JsonSchema: null,
            ExecutionKind: "external",
            TimeoutMs: 1000,
            AllowedAgents: ["jarvis"],
            RiskLevel: "low",
            Command: new ExternalToolCommand(Path: "echo.sh", ParametersSchema: "{\"type\":\"object\"}", Runner: "sh"));
        var toolResponse = await client.PostAsJsonAsync("/api/settings/tools", new ToolCreate(tool), JsonOptions);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, toolResponse.StatusCode);
    }

    [Fact]
    public async Task AgentChannelBindingSave_RejectsMissingChannelTarget()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var agentResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis", new AgentConfigurationUpsert(
            "Jarvis",
            "Ops assistant",
            LlmProviderKind.OpenAI,
            "gpt-5.4-mini"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, agentResponse.StatusCode);

        var bindingResponse = await client.PutAsJsonAsync("/api/settings/agents/jarvis/channels/Telegram", new AgentChannelBindingUpsert(
            ChannelId: "missing-channel",
            Enabled: true), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, bindingResponse.StatusCode);
        Assert.Contains("was not found", await bindingResponse.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task McpServerCrud_Works_And_Validates_TransportSpecificFields()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var upsertResponse = await client.PutAsJsonAsync("/api/settings/mcp-servers/github", new McpServerUpsert(
            DisplayName: "GitHub MCP",
            Description: "Remote MCP endpoint",
            Enabled: true,
            Transport: "streamableHttp",
            Url: "https://mcp.example.com/server",
            SecretValues: new Dictionary<string, string>
            {
                ["MCP_API_KEY"] = "secret-token"
            }), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, upsertResponse.StatusCode);
        var created = await upsertResponse.Content.ReadFromJsonAsync<McpServerRecord>(JsonOptions);
        Assert.NotNull(created);
        Assert.Equal("github", created!.ServerId);
        Assert.Equal("streamableHttp", created.Transport);
        Assert.Equal("https://mcp.example.com/server", created.Url);
        Assert.Contains("MCP_API_KEY", created.SecretKeys);
        Assert.DoesNotContain("secret-token", JsonSerializer.Serialize(created), StringComparison.Ordinal);
        Assert.EndsWith("oken", created.SecretPreviews["MCP_API_KEY"], StringComparison.Ordinal);

        var listResponse = await client.GetAsync("/api/settings/mcp-servers");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var list = await listResponse.Content.ReadFromJsonAsync<McpServerRecord[]>(JsonOptions);
        Assert.NotNull(list);
        Assert.Single(list!);

        var invalidResponse = await client.PutAsJsonAsync("/api/settings/mcp-servers/local", new McpServerUpsert(
            DisplayName: "Local MCP",
            Description: "Missing stdio command",
            Enabled: true,
            Transport: "stdio"), JsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);

        var deleteResponse = await client.DeleteAsync("/api/settings/mcp-servers/github");
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);
    }

    [Fact]
    public async Task CreateSkill_NormalizesGlobalSkillName_ToLowercaseHyphenSlug()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createResponse = await client.PostAsJsonAsync("/api/settings/skills", new SkillCreate(
            Name: " AI Agent   Overview ",
            Description: "Normalization test",
            Markdown: "# Skill\n\nNormalized."), JsonOptions);

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var created = await createResponse.Content.ReadFromJsonAsync<SkillRecord>(JsonOptions);
        Assert.NotNull(created);
        Assert.Equal("ai-agent-overview", created!.Name);
        Assert.Equal(SkillType.AgentSkill, created.SkillType);

        var getResponse = await client.GetAsync("/api/settings/skills/ai-agent-overview");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
    }

    [Fact]
    public async Task SkillCreateAndUpdate_RoundTripsSkillType_AndPreservesWhenOmitted()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createResponse = await client.PostAsJsonAsync("/api/settings/skills", new SkillCreate(
            Name: "manual-news",
            Description: "Manual news workflow",
            Markdown: "# Manual News",
            SkillType: SkillType.UserSkill), JsonOptions);

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<SkillRecord>(JsonOptions);
        Assert.NotNull(created);
        Assert.Equal(SkillType.UserSkill, created!.SkillType);

        var updateResponse = await client.PutAsJsonAsync("/api/settings/skills/manual-news", new SkillUpsert(
            Description: "Updated manual news workflow",
            Markdown: "# Manual News\n\nUpdated."), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updated = await updateResponse.Content.ReadFromJsonAsync<SkillRecord>(JsonOptions);
        Assert.NotNull(updated);
        Assert.Equal(SkillType.UserSkill, updated!.SkillType);

        var typeUpdateResponse = await client.PutAsJsonAsync("/api/settings/skills/manual-news", new SkillUpsert(
            Description: "Autonomous news workflow",
            Markdown: "# Manual News\n\nAutonomous.",
            SkillType: SkillType.AgentSkill), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, typeUpdateResponse.StatusCode);
        var typeUpdated = await typeUpdateResponse.Content.ReadFromJsonAsync<SkillRecord>(JsonOptions);
        Assert.NotNull(typeUpdated);
        Assert.Equal(SkillType.AgentSkill, typeUpdated!.SkillType);
    }

    [Fact]
    public void SettingsAuthorization_RejectsDelegatedTokenWithoutClientCertificate_WhenMeshEnabled()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = TestJwtKeys.VerificationKeySetPath,
            ["OpenParrot:Identity:Jwt:Issuer"] = OpenParrotJwt.DefaultIssuer,
            ["OpenParrot:Security:InternalMesh:Enabled"] = "true",
            ["OpenParrot:Security:InternalMesh:ServiceName"] = OpenParrotServicePrincipals.Settings
        }).Build();
        var token = TestJwt.IssueDelegatedToken(config, "user-alice", UserRole.User,
            OpenParrotServicePrincipals.Connect, OpenParrotServicePrincipals.Settings,
            [OpenParrotCapabilities.SkillsWrite], ["user:user-alice"], "test-certificate-binding");
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {token}";

        var result = OpenParrotSecurity.AuthorizeGatewayCapability(context, config,
            OpenParrotCapabilities.SkillsWrite);

        Assert.Equal(StatusCodes.Status401Unauthorized,
            Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    [Fact]
    public async Task CreateSkill_NormalizesSynonyms_AndRejectsConflicts()
    {

        await using var factory = new SettingsApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createResponse = await client.PostAsJsonAsync("/api/settings/skills", new SkillCreate(
            Name: "news-summary",
            Description: "Morning news summary",
            Markdown: "# Skill",
            Synonyms: ["/Morning", "news-digest", "news-digest"]), JsonOptions);

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var created = await createResponse.Content.ReadFromJsonAsync<SkillRecord>(JsonOptions);
        Assert.NotNull(created);
        Assert.Equal(["morning", "news-digest"], created!.Synonyms);

        var conflictResponse = await client.PostAsJsonAsync("/api/settings/skills", new SkillCreate(
            Name: "daily-briefing",
            Description: "Another summary",
            Markdown: "# Skill",
            Synonyms: ["morning"]), JsonOptions);

        Assert.Equal(HttpStatusCode.Conflict, conflictResponse.StatusCode);
    }

    private sealed class SettingsApiFactory(
        string connectionString,
        IHttpClientFactory? httpClientFactory = null,
        string? settingsProtectionKeysPath = null,
        string? toolRegistryPath = null,
        string? workspacesRootPath = null,
        string? commandsRootPath = null,
        IReadOnlyDictionary<string, string?>? extraSettings = null) : WebApplicationFactory<SettingsStore>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("OpenParrot:SettingsConnectionString", connectionString);
            if (!string.IsNullOrWhiteSpace(settingsProtectionKeysPath))
            {
                builder.UseSetting("OpenParrot:SettingsProtectionKeysPath", settingsProtectionKeysPath);
            }
            if (!string.IsNullOrWhiteSpace(toolRegistryPath))
            {
                builder.UseSetting("OpenParrot:Tools:RegistryPath", toolRegistryPath);
            }
            if (!string.IsNullOrWhiteSpace(workspacesRootPath))
            {
                builder.UseSetting("Workspaces:RootPath", workspacesRootPath);
            }
            if (!string.IsNullOrWhiteSpace(commandsRootPath))
            {
                builder.UseSetting("OpenParrot:Tools:CommandsRoot", commandsRootPath);
                builder.UseSetting("OpenParrot:Tools:WorkspaceRoot", Path.GetDirectoryName(commandsRootPath) ?? commandsRootPath);
            }
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            builder.UseSetting("OpenParrot:Security:InternalScopes", string.Join(',', OpenParrotSecurity.ScopeSettingsRead, OpenParrotSecurity.ScopeSettingsWrite));
            builder.UseSetting("OpenParrot:EgressBaseUrl", "http://egress.test");
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", OpenParrotJwt.DefaultIssuer);
            if (extraSettings is not null)
            {
                foreach (var setting in extraSettings)
                {
                    builder.UseSetting(setting.Key, setting.Value);
                }
            }

            if (httpClientFactory is not null)
            {
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IHttpClientFactory>();
                    services.AddSingleton(httpClientFactory);
                });
            }
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpClient client;

        public StubHttpClientFactory(HttpClient providerUpstream)
        {
            client = new HttpClient(new ProviderDiscoveryBrokerStubHandler(providerUpstream));
        }

        public HttpClient CreateClient(string name) => client;
    }

    /// <summary>
    /// Existing Settings tests describe provider wire payloads. Settings now
    /// talks only to Egress, so this fixture represents that boundary while
    /// preserving the provider payloads and request observations in each test.
    /// </summary>
    private sealed class ProviderDiscoveryBrokerStubHandler(HttpClient providerUpstream) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (!string.Equals(
                    request.RequestUri?.AbsolutePath,
                    "/api/egress/providers/discovery",
                    StringComparison.Ordinal))
            {
                return await providerUpstream.SendAsync(request, cancellationToken);
            }

            var discovery = await request.Content!.ReadFromJsonAsync<EgressProviderDiscoveryRequest>(
                JsonOptions,
                cancellationToken);
            Assert.NotNull(discovery);
            var target = ProviderOriginPolicy.ResolveEffectiveBaseUrl(
                discovery!.Provider,
                discovery.BaseUrl);
            using var upstreamRequest = new HttpRequestMessage(HttpMethod.Get, target);
            switch (discovery.Provider)
            {
                case LlmProviderKind.OpenAI:
                case LlmProviderKind.OpenRouter:
                    upstreamRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                        "Bearer",
                        discovery.ApiKey);
                    break;
                case LlmProviderKind.LMStudio:
                case LlmProviderKind.Ollama:
                    if (!string.IsNullOrWhiteSpace(discovery.ApiKey))
                    {
                        upstreamRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                            "Bearer",
                            discovery.ApiKey);
                    }
                    break;
                case LlmProviderKind.Claude:
                    upstreamRequest.Headers.TryAddWithoutValidation("x-api-key", discovery.ApiKey);
                    break;
                case LlmProviderKind.Gemini:
                    upstreamRequest.Headers.TryAddWithoutValidation("x-goog-api-key", discovery.ApiKey);
                    break;
            }

            using var upstreamResponse = await providerUpstream.SendAsync(upstreamRequest, cancellationToken);
            if (!upstreamResponse.IsSuccessStatusCode)
            {
                return new HttpResponseMessage(upstreamResponse.StatusCode);
            }

            await using var stream = await upstreamResponse.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var models = ParseDiscoveryModels(discovery.Provider, document.RootElement);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(
                    new EgressProviderDiscoveryResponse(models),
                    options: JsonOptions)
            };
        }

        private static EgressDiscoveredProviderModel[] ParseDiscoveryModels(
            LlmProviderKind provider,
            JsonElement root)
        {
            var collectionName = provider is LlmProviderKind.Ollama or LlmProviderKind.Gemini
                ? "models"
                : "data";
            var valueName = provider is LlmProviderKind.Ollama or LlmProviderKind.Gemini ? "name" : "id";
            if (!root.TryGetProperty(collectionName, out var collection)
                || collection.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return collection.EnumerateArray()
                .Select(item =>
                {
                    var name = item.TryGetProperty(valueName, out var value) ? value.GetString() : null;
                    if (provider == LlmProviderKind.Gemini
                        && name?.StartsWith("models/", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        name = name[7..];
                    }

                    decimal? input = null;
                    decimal? output = null;
                    if (provider == LlmProviderKind.OpenRouter
                        && item.TryGetProperty("pricing", out var pricing)
                        && pricing.ValueKind == JsonValueKind.Object)
                    {
                        input = ReadPerTokenPrice(pricing, "prompt");
                        output = ReadPerTokenPrice(pricing, "completion");
                    }

                    return string.IsNullOrWhiteSpace(name)
                        ? null
                        : new EgressDiscoveredProviderModel(name, input, output);
                })
                .Where(model => model is not null)
                .Cast<EgressDiscoveredProviderModel>()
                .OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        private static decimal? ReadPerTokenPrice(JsonElement pricing, string propertyName)
        {
            if (!pricing.TryGetProperty(propertyName, out var value))
            {
                return null;
            }

            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
            return decimal.TryParse(
                text,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed)
                    ? parsed * 1_000_000m
                    : null;
        }
    }

    private static string GetRepositoryFilePath(params string[] pathSegments)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "services", "OpenParrot.slnx")))
            {
                return Path.Combine([directory.FullName, .. pathSegments]);
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate the repository root for test source inspection.");
    }

    private static int CountOccurrences(string content, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return 0;
        }

        var count = 0;
        var searchIndex = 0;
        while ((searchIndex = content.IndexOf(value, searchIndex, StringComparison.Ordinal)) >= 0)
        {
            count++;
            searchIndex += value.Length;
        }

        return count;
    }

    private static readonly byte[] TinyPngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGNgAAAAAgABSK+kcQAAAABJRU5ErkJggg==");

    private sealed class RecordingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }
}
