using System.Net;
using System.Net.Http.Json;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Jobs;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Skills;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services;

public sealed class AgentSettingsGateway(
    IConfiguration config,
    IHttpClientFactory httpClientFactory,
    WorkspaceGateway workspaces,
    ILogger<AgentSettingsGateway> logger)
{
    public async Task<BillingCurrency> GetBillingCurrencyAsync(CancellationToken ct)
    {
        using var client = CreateSettingsClient();
        using var response = await client.GetAsync(BuildSettingsUrl("/api/settings/billing-currency"), ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<BillingCurrency>(JsonOptions, ct))!;
    }

    public async Task<BillingCurrency> ChangeBillingCurrencyAsync(BillingCurrencyChange request, CancellationToken ct)
    {
        using var client = CreateSettingsClient();
        using var response = await client.PutAsJsonAsync(BuildSettingsUrl("/api/settings/billing-currency"), request, JsonOptions, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<BillingCurrency>(JsonOptions, ct))!;
    }

    public async Task<LocalizationPreferences?> GetLocalizationAsync(string userId, CancellationToken ct)
    {
        EnsureSettingsServiceConfigured();
        using var client = CreateSettingsClient();
        using var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/users/{Uri.EscapeDataString(userId)}/localization"), ct);
        await EnsureSuccessAsync(response, ct);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        return await response.Content.ReadFromJsonAsync<LocalizationPreferences>(JsonOptions, ct);
    }

    public async Task<LocalizationPreferences?> SaveLocalizationAsync(string userId, LocalizationPreferences preferences, bool initializeOnly, CancellationToken ct)
    {
        EnsureSettingsServiceConfigured();
        using var client = CreateSettingsClient();
        using var request = new HttpRequestMessage(HttpMethod.Put, BuildSettingsUrl($"/api/settings/users/{Uri.EscapeDataString(userId)}/localization?initializeOnly={initializeOnly.ToString().ToLowerInvariant()}"));
        request.Content = JsonContent.Create(preferences, options: JsonOptions);
        using var response = await client.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<LocalizationPreferences>(JsonOptions, ct);
    }

    public async Task<(int Status, string Body)> ForwardToolManagementAsync(
        HttpMethod method, string settingsPath, JsonElement? body, CancellationToken cancellationToken)
    {
        EnsureSettingsServiceConfigured();
        using var client = CreateSettingsClient();
        using var request = new HttpRequestMessage(method, BuildSettingsUrl(settingsPath));
        if (body.HasValue) request.Content = JsonContent.Create(body.Value, options: JsonOptions);
        using var response = await client.SendAsync(request, cancellationToken);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
    }

    public async Task<(int Status, string Body)> ForwardToolPackageUploadAsync(
        string fileName, byte[] bytes, CancellationToken cancellationToken)
    {
        EnsureSettingsServiceConfigured();
        using var client = CreateSettingsClient();
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
        form.Add(content, "package", fileName);
        using var response = await client.PostAsync(BuildSettingsUrl("/api/settings/tool-packages/uploads"),
            form, cancellationToken);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
    }
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public Task<IReadOnlyList<AgentConfigurationSummary>> ListAsync(CancellationToken cancellationToken, AgentKind? agentKind = null)
        => ListRemoteAsync(cancellationToken, agentKind);

    /// <summary>
    /// Lists agents visible to a specific user (shared + owned). Falls back to full list when Settings service is not wired.
    /// </summary>
    public async Task<IReadOnlyList<AgentConfigurationSummary>> ListForUserAsync(string userId, CancellationToken cancellationToken, AgentKind? agentKind = null)
    {
        EnsureSettingsServiceConfigured();
        using var client = CreateSettingsClient();
        var url = $"/api/settings/agents?forUserId={Uri.EscapeDataString(userId)}";
        if (agentKind is not null)
        {
            url += $"&agentKind={Uri.EscapeDataString(agentKind.Value.ToString())}";
        }

        var response = await client.GetAsync(BuildSettingsUrl(url), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<IReadOnlyList<AgentConfigurationSummary>>(JsonOptions, cancellationToken) ?? [];
    }

    public async Task<AgentConfiguration?> GetForUserAsync(string userId, string agentId, CancellationToken cancellationToken)
    {
        EnsureSettingsServiceConfigured();
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/agents/{Uri.EscapeDataString(agentId)}?forUserId={Uri.EscapeDataString(userId)}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions, cancellationToken);
    }

    public Task<UserAgentAssignmentsRecord> GetUserAgentAssignmentsAsync(string userId, CancellationToken cancellationToken)
        => UseSettingsService()
            ? GetRemoteUserAgentAssignmentsAsync(userId, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to manage user agent assignments.");

    public Task<UserAgentAssignmentsRecord> ReplaceUserAgentAssignmentsAsync(string userId, UserAgentAssignmentsUpsert request, CancellationToken cancellationToken)
        => UseSettingsService()
            ? ReplaceRemoteUserAgentAssignmentsAsync(userId, request, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to manage user agent assignments.");

    public async Task<UserVaultProfile?> GetUserVaultProfileAsync(string userId, CancellationToken cancellationToken)
    {
        EnsureSettingsServiceConfigured();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var existing = await GetRemoteUserVaultProfileAsync(userId, cancellationToken);
            if (existing is not null) return existing;
            var profiles = await ListRemoteUserWorkspaceProfilesAsync(userId, cancellationToken);
            var name = profiles.Any(x => string.Equals(x.DisplayName, "Personal Vault", StringComparison.OrdinalIgnoreCase))
                ? $"Personal Vault ({Guid.NewGuid():D})" : "Personal Vault";
            try
            {
                return ToUserVaultProfile(await StageAndPublishWorkspaceAsync(userId,
                    new UserWorkspaceCreateRequest(name, IsRuntimePersonalVault: true), cancellationToken));
            }
            catch (AgentConfigurationConflictException) when (attempt < 2) { }
        }
        throw new AgentConfigurationConflictException("Personal vault provisioning is not yet available.");
    }

    public Task<UserVaultProfile?> UpdatePersonalVaultPreferencesAsync(string userId, PersonalVaultPreferences request, CancellationToken ct)
        => UpdatePersonalVaultSettingAsync(userId, "preferences", request, ct);

    public Task<UserVaultProfile?> UpdatePersonalVaultPolicyAsync(string userId, PersonalVaultPolicy request, CancellationToken ct)
        => UpdatePersonalVaultSettingAsync(userId, "policy", request, ct);

    private async Task<UserVaultProfile?> UpdatePersonalVaultSettingAsync<T>(string userId, string setting, T request, CancellationToken ct)
    {
        EnsureSettingsServiceConfigured();
        using var client = CreateSettingsClient();
        using var response = await client.PutAsJsonAsync(BuildSettingsUrl($"/api/settings/users/{Uri.EscapeDataString(userId)}/vault/{setting}"), request, JsonOptions, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<UserVaultProfile>(JsonOptions, ct);
    }

    public async Task<UserVaultProfile> UpsertUserVaultProfileAsync(string userId, UserVaultProfileUpsert request, CancellationToken cancellationToken)
    {
        if (!UseSettingsService()) throw new AgentConfigurationValidationException("Settings service is required to manage user vault profiles.");
        if (string.IsNullOrWhiteSpace(userId)) throw new AgentConfigurationValidationException("userId is required to update a vault profile.");

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var existing = await GetRemoteUserVaultProfileAsync(userId, cancellationToken);
            if (existing is not null)
            {
                var updated = await UpdateRemoteUserWorkspaceProfileAsync(
                    userId,
                    existing.WorkspaceId,
                    ToPersonalVaultUpdateRequest(request),
                    cancellationToken);
                if (updated is not null)
                {
                    return ToUserVaultProfile(updated);
                }
            }

            try
            {
                var created = await StageAndPublishWorkspaceAsync(
                    userId,
                    ToPersonalVaultCreateRequest(request),
                    cancellationToken);
                return ToUserVaultProfile(created);
            }
            catch (AgentConfigurationConflictException) when (attempt < 2)
            {
                // A vault may have appeared after the read, or disappeared after an
                // exact update returned 404. Retry from a fresh read. Every mutation
                // remains exact-ID and therefore can never create unstaged metadata.
            }
        }

        throw new InvalidOperationException("Unreachable personal-vault upsert retry state.");
    }

    public Task<bool> DeleteUserVaultProfileAsync(string userId, CancellationToken cancellationToken)
        => UseSettingsService()
            ? DeleteRemoteUserVaultProfileAsync(userId, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to manage user vault profiles.");

    public async Task<IReadOnlyList<UserWorkspaceProfile>> ListUserWorkspaceProfilesAsync(string userId, CancellationToken cancellationToken)
    {
        var profile = await GetUserVaultProfileAsync(userId, cancellationToken);
        if (profile is null) return [];
        var workspace = await GetRemoteUserWorkspaceProfileAsync(userId, profile.WorkspaceId, cancellationToken);
        return workspace is null ? [] : [workspace];
    }

    public Task<UserWorkspaceProfile?> GetUserWorkspaceProfileAsync(string userId, string workspaceId, CancellationToken cancellationToken)
        => UseSettingsService()
            ? GetRemoteUserWorkspaceProfileAsync(userId, workspaceId, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to manage user workspaces.");

    public async Task<UserWorkspaceProfile> CreateUserWorkspaceProfileAsync(string userId, UserWorkspaceCreateRequest request, CancellationToken cancellationToken)
    {
        if (!UseSettingsService()) throw new AgentConfigurationValidationException("Settings service is required to manage user workspaces.");
        if (string.IsNullOrWhiteSpace(userId)) throw new AgentConfigurationValidationException("userId is required to create a workspace.");
        return await StageAndPublishWorkspaceAsync(userId, request, cancellationToken);
    }

    private async Task<UserWorkspaceProfile> StageAndPublishWorkspaceAsync(
        string userId,
        UserWorkspaceCreateRequest request,
        CancellationToken cancellationToken)
    {
        var workspaceId = Guid.NewGuid().ToString("D");
        try
        {
            await workspaces.ProvisionAsync(userId, workspaceId, cancellationToken);
        }
        catch (Exception stagingError)
        {
            await TryDeleteStagingAsync(userId, workspaceId, stagingError);
            throw;
        }

        try
        {
            return await PublishStagedUserWorkspaceProfileWithRecoveryAsync(
                userId,
                workspaceId,
                request,
                cancellationToken);
        }
        catch (StagedWorkspacePublishRejectedException ex)
        {
            await TryDeleteStagingAsync(userId, workspaceId, ex.Failure);
            ExceptionDispatchInfo.Capture(ex.Failure).Throw();
            throw new InvalidOperationException("Unreachable staged workspace publish failure.");
        }
    }

    public Task<UserWorkspaceProfile?> UpdateUserWorkspaceProfileAsync(string userId, string workspaceId, UserWorkspaceUpdateRequest request, CancellationToken cancellationToken)
        => UseSettingsService()
            ? UpdateRemoteUserWorkspaceProfileAsync(userId, workspaceId, request, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to manage user workspaces.");

    public async Task<UserWorkspaceProfile?> RenameUserWorkspaceProfileAsync(string userId, string workspaceId, UserWorkspaceRenameRequest request, CancellationToken cancellationToken)
    {
        if (!UseSettingsService()) throw new AgentConfigurationValidationException("Settings service is required to manage user workspaces.");
        var updated = await RenameRemoteUserWorkspaceProfileAsync(userId, workspaceId, request, cancellationToken);
        return updated;
    }

    public async Task<bool> DeleteUserWorkspaceProfileAsync(string userId, string workspaceId, CancellationToken cancellationToken)
    {
        if (!UseSettingsService()) throw new AgentConfigurationValidationException("Settings service is required to manage user workspaces.");
        // Hide metadata first so a downstream failure cannot leave a visible
        // workspace pointing at storage that has already been removed. The exact
        // staging cleanup deletes both the final and deterministic staging paths.
        // It also runs after a metadata 404 so retries can finish orphan cleanup.
        var deleted = await DeleteRemoteUserWorkspaceProfileAsync(userId, workspaceId, cancellationToken);
        await workspaces.DeleteStagingAsync(userId, workspaceId, cancellationToken);
        return deleted;
    }

    public Task<AgentConfiguration?> GetAsync(string agentId, CancellationToken cancellationToken)
        => GetRemoteAgentAsync(agentId, cancellationToken);

    public Task<AgentConfiguration> UpsertAsync(string agentId, AgentConfigurationUpsert request, CancellationToken cancellationToken, bool createOnly = false)
        => UpsertRemoteAgentAsync(agentId, request, cancellationToken, createOnly);

    public Task<bool> DeleteAsync(string agentId, CancellationToken cancellationToken)
        => DeleteRemoteAgentAsync(agentId, cancellationToken);

    public Task<IReadOnlyList<ProviderSettingsRecord>> ListProviderSettingsAsync(CancellationToken cancellationToken)
        => UseSettingsService()
            ? ListRemoteProviderSettingsAsync(cancellationToken)
            : Task.FromResult<IReadOnlyList<ProviderSettingsRecord>>(LlmProviderCatalog.Entries
                .Select(entry => new ProviderSettingsRecord(entry.Provider, false, null, entry.Models, [], [], null, null, null, null))
                .ToArray());

    public Task<IReadOnlyList<SettingsJobRecord>> ListSettingsJobsAsync(string? agentId, string? creatorUserId, CancellationToken cancellationToken)
        => UseSettingsService()
            ? ListRemoteSettingsJobsAsync(agentId, creatorUserId, cancellationToken)
            : Task.FromResult<IReadOnlyList<SettingsJobRecord>>([]);

    public Task<WorkspaceAgentSettingsRecord> GetWorkspaceAgentSettingsAsync(CancellationToken cancellationToken)
        => GetRequiredSettingsResourceAsync<WorkspaceAgentSettingsRecord>("/api/settings/workspace/agents", cancellationToken);

    public Task<WorkspaceAgentSettingsRecord> UpsertWorkspaceAgentSettingsAsync(WorkspaceAgentSettingsUpsert request, CancellationToken cancellationToken)
        => WriteSettingsResourceAsync<WorkspaceAgentSettingsUpsert, WorkspaceAgentSettingsRecord>(HttpMethod.Put, "/api/settings/workspace/agents", request, cancellationToken);

    public Task<WebSearchSettingsRecord> GetWebSearchSettingsAsync(CancellationToken cancellationToken)
        => GetRequiredSettingsResourceAsync<WebSearchSettingsRecord>("/api/settings/search", cancellationToken);

    public Task<WebSearchSettingsRecord> UpsertWebSearchSettingsAsync(WebSearchSettingsUpsert request, CancellationToken cancellationToken)
        => WriteSettingsResourceAsync<WebSearchSettingsUpsert, WebSearchSettingsRecord>(HttpMethod.Put, "/api/settings/search", request, cancellationToken);

    public Task<IReadOnlyList<McpServerRecord>> ListMcpServersAsync(CancellationToken cancellationToken)
        => GetRequiredSettingsResourceAsync<IReadOnlyList<McpServerRecord>>("/api/settings/mcp-servers", cancellationToken);

    public Task<IReadOnlyList<McpToolRecord>> ListMcpToolsAsync(string serverId, CancellationToken ct)
        => GetRequiredSettingsResourceAsync<IReadOnlyList<McpToolRecord>>($"/api/settings/mcp-servers/{Uri.EscapeDataString(serverId)}/tools", ct);

    public Task<IReadOnlyList<McpToolRecord>> DiscoverMcpToolsAsync(string serverId, CancellationToken ct)
        => WriteSettingsResourceAsync<object, IReadOnlyList<McpToolRecord>>(HttpMethod.Post, $"/api/settings/mcp-servers/{Uri.EscapeDataString(serverId)}/discover", new { }, ct);

    public Task<IReadOnlyList<McpToolRecord>> ApproveMcpToolAsync(string serverId, McpToolApproval request, CancellationToken ct)
        => WriteSettingsResourceAsync<McpToolApproval, IReadOnlyList<McpToolRecord>>(HttpMethod.Put, $"/api/settings/mcp-servers/{Uri.EscapeDataString(serverId)}/tools/approval", request, ct);

    public Task<McpServerRecord?> GetMcpServerAsync(string serverId, CancellationToken cancellationToken)
        => GetOptionalSettingsResourceAsync<McpServerRecord>($"/api/settings/mcp-servers/{Uri.EscapeDataString(serverId)}", cancellationToken);

    public Task<McpServerRecord> UpsertMcpServerAsync(string serverId, McpServerUpsert request, CancellationToken cancellationToken)
        => WriteSettingsResourceAsync<McpServerUpsert, McpServerRecord>(HttpMethod.Put, $"/api/settings/mcp-servers/{Uri.EscapeDataString(serverId)}", request, cancellationToken);

    public Task<bool> DeleteMcpServerAsync(string serverId, CancellationToken cancellationToken)
        => DeleteSettingsResourceAsync($"/api/settings/mcp-servers/{Uri.EscapeDataString(serverId)}", cancellationToken);

    public Task<IReadOnlyList<ToolRecord>> ListToolsAsync(CancellationToken cancellationToken)
        => GetRequiredSettingsResourceAsync<IReadOnlyList<ToolRecord>>("/api/settings/tools", cancellationToken);

    public Task<ToolRecord?> GetToolAsync(string name, CancellationToken cancellationToken)
        => GetOptionalSettingsResourceAsync<ToolRecord>($"/api/settings/tools/{Uri.EscapeDataString(name)}", cancellationToken);

    public Task<ToolRecord> CreateToolAsync(ToolCreate request, CancellationToken cancellationToken)
        => WriteSettingsResourceAsync<ToolCreate, ToolRecord>(HttpMethod.Post, "/api/settings/tools", request, cancellationToken);

    public Task<ToolRecord> UpsertToolAsync(string name, ToolUpsert request, CancellationToken cancellationToken)
        => WriteSettingsResourceAsync<ToolUpsert, ToolRecord>(HttpMethod.Put, $"/api/settings/tools/{Uri.EscapeDataString(name)}", request, cancellationToken);

    public Task<bool> DeleteToolAsync(string name, CancellationToken cancellationToken)
        => DeleteSettingsResourceAsync($"/api/settings/tools/{Uri.EscapeDataString(name)}", cancellationToken);

    public Task<ExternalToolRuntimeConfigRecord?> GetToolRuntimeConfigAsync(string name, CancellationToken cancellationToken)
        => GetOptionalSettingsResourceAsync<ExternalToolRuntimeConfigRecord>($"/api/settings/tools/{Uri.EscapeDataString(name)}/runtime-config", cancellationToken);

    public Task<ExternalToolRuntimeConfigRecord> UpsertToolRuntimeConfigAsync(string name, ExternalToolRuntimeConfigUpsert request, CancellationToken cancellationToken)
        => WriteSettingsResourceAsync<ExternalToolRuntimeConfigUpsert, ExternalToolRuntimeConfigRecord>(HttpMethod.Put, $"/api/settings/tools/{Uri.EscapeDataString(name)}/runtime-config", request, cancellationToken);

    public Task<EmailAccountPollingRecord?> GetEmailAccountPollingAsync(string accountId, CancellationToken cancellationToken)
        => GetOptionalSettingsResourceAsync<EmailAccountPollingRecord>($"/api/settings/channels/email/{Uri.EscapeDataString(accountId)}/polling", cancellationToken);

    public Task<EmailAccountPollingRecord?> UpsertEmailAccountPollingAsync(string accountId, EmailAccountPollingUpsert request, CancellationToken cancellationToken)
        => WriteOptionalSettingsResourceAsync<EmailAccountPollingUpsert, EmailAccountPollingRecord>(HttpMethod.Put, $"/api/settings/channels/email/{Uri.EscapeDataString(accountId)}/polling", request, cancellationToken);

    public Task<IReadOnlyList<EmailRoutingRuleRecord>> ListEmailRoutingRulesAsync(string accountId, CancellationToken cancellationToken)
        => GetRequiredSettingsResourceAsync<IReadOnlyList<EmailRoutingRuleRecord>>($"/api/settings/channels/email/{Uri.EscapeDataString(accountId)}/rules", cancellationToken);

    public Task<EmailRoutingRuleRecord?> GetEmailRoutingRuleAsync(string accountId, string ruleId, CancellationToken cancellationToken)
        => GetOptionalSettingsResourceAsync<EmailRoutingRuleRecord>($"/api/settings/channels/email/{Uri.EscapeDataString(accountId)}/rules/{Uri.EscapeDataString(ruleId)}", cancellationToken);

    public Task<EmailRoutingRuleRecord?> CreateEmailRoutingRuleAsync(string accountId, EmailRoutingRuleUpsert request, CancellationToken cancellationToken)
        => WriteOptionalSettingsResourceAsync<EmailRoutingRuleUpsert, EmailRoutingRuleRecord>(HttpMethod.Post, $"/api/settings/channels/email/{Uri.EscapeDataString(accountId)}/rules", request, cancellationToken);

    public Task<EmailRoutingRuleRecord?> UpsertEmailRoutingRuleAsync(string accountId, string ruleId, EmailRoutingRuleUpsert request, CancellationToken cancellationToken)
        => WriteOptionalSettingsResourceAsync<EmailRoutingRuleUpsert, EmailRoutingRuleRecord>(HttpMethod.Put, $"/api/settings/channels/email/{Uri.EscapeDataString(accountId)}/rules/{Uri.EscapeDataString(ruleId)}", request, cancellationToken);

    public Task<bool> DeleteEmailRoutingRuleAsync(string accountId, string ruleId, CancellationToken cancellationToken)
        => DeleteSettingsResourceAsync($"/api/settings/channels/email/{Uri.EscapeDataString(accountId)}/rules/{Uri.EscapeDataString(ruleId)}", cancellationToken);

    public Task<bool> ReorderEmailRoutingRulesAsync(string accountId, EmailRoutingRuleReorder request, CancellationToken cancellationToken)
        => WriteSettingsNoContentAsync(HttpMethod.Post, $"/api/settings/channels/email/{Uri.EscapeDataString(accountId)}/rules/reorder", request, cancellationToken);

    public Task<AgentRuntimeSettingsDocument?> GetAgentRuntimeSettingsAsync(string agentId, CancellationToken cancellationToken)
        => GetOptionalSettingsResourceAsync<AgentRuntimeSettingsDocument>($"/api/settings/agents/{Uri.EscapeDataString(agentId)}/runtime", cancellationToken);

    public Task<ProviderSettingsRecord> GetProviderSettingsAsync(LlmProviderKind provider, CancellationToken cancellationToken)
        => UseSettingsService()
            ? GetRemoteProviderSettingsAsync(provider, cancellationToken)
            : Task.FromResult(new ProviderSettingsRecord(provider, false, null, LlmProviderCatalog.GetModels(provider), [], [], null, null, null, null));

    public Task<ProviderSettingsRecord> UpsertProviderSettingsAsync(LlmProviderKind provider, ProviderSettingsUpsert request, CancellationToken cancellationToken)
        => UseSettingsService()
            ? UpsertRemoteProviderSettingsAsync(provider, request, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to persist provider settings.");

    public Task<ProviderSettingsRecord> RefreshProviderSettingsModelsAsync(LlmProviderKind provider, CancellationToken cancellationToken)
        => UseSettingsService()
            ? RefreshRemoteProviderSettingsModelsAsync(provider, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to refresh provider models.");

    public Task<bool> DeleteProviderSettingsAsync(LlmProviderKind provider, CancellationToken cancellationToken)
        => UseSettingsService()
            ? DeleteRemoteProviderSettingsAsync(provider, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to delete provider settings.");

    public Task<IReadOnlyList<TelegramChannelSettingsRecord>> ListTelegramChannelsAsync(CancellationToken cancellationToken)
        => UseSettingsService()
            ? ListRemoteTelegramChannelsAsync(cancellationToken)
            : Task.FromResult<IReadOnlyList<TelegramChannelSettingsRecord>>([]);

    public Task<TelegramChannelSettingsRecord?> GetTelegramChannelAsync(string channelId, CancellationToken cancellationToken)
        => UseSettingsService()
            ? GetRemoteTelegramChannelAsync(channelId, cancellationToken)
            : Task.FromResult<TelegramChannelSettingsRecord?>(null);

    public Task<TelegramChannelSettingsRecord> UpsertTelegramChannelAsync(string channelId, TelegramChannelSettingsUpsert request, CancellationToken cancellationToken)
        => UseSettingsService()
            ? UpsertRemoteTelegramChannelAsync(channelId, request, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to persist telegram channel settings.");

    public Task<bool> DeleteTelegramChannelAsync(string channelId, CancellationToken cancellationToken)
        => UseSettingsService()
            ? DeleteRemoteTelegramChannelAsync(channelId, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to delete telegram channel settings.");

    public Task<IReadOnlyList<EmailAccountSettingsRecord>> ListEmailAccountsAsync(CancellationToken cancellationToken)
        => UseSettingsService()
            ? ListRemoteEmailAccountsAsync(cancellationToken)
            : Task.FromResult<IReadOnlyList<EmailAccountSettingsRecord>>([]);

    public Task<EmailAccountSettingsRecord?> GetEmailAccountAsync(string accountId, CancellationToken cancellationToken)
        => UseSettingsService()
            ? GetRemoteEmailAccountAsync(accountId, cancellationToken)
            : Task.FromResult<EmailAccountSettingsRecord?>(null);

    public Task<EmailAccountSettingsRecord> UpsertEmailAccountAsync(string accountId, EmailAccountSettingsUpsert request, CancellationToken cancellationToken)
        => UseSettingsService()
            ? UpsertRemoteEmailAccountAsync(accountId, request, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to persist email account settings.");

    public Task<bool> DeleteEmailAccountAsync(string accountId, CancellationToken cancellationToken)
        => UseSettingsService()
            ? DeleteRemoteEmailAccountAsync(accountId, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to delete email account settings.");

    public Task<IReadOnlyList<AgentChannelBindingRecord>> ListAgentChannelBindingsAsync(string agentId, CancellationToken cancellationToken)
        => UseSettingsService()
            ? ListRemoteAgentChannelBindingsAsync(agentId, cancellationToken)
            : Task.FromResult<IReadOnlyList<AgentChannelBindingRecord>>([]);

    public Task<AgentChannelBindingRecord?> GetAgentChannelBindingAsync(string agentId, SettingsChannelKind channelKind, CancellationToken cancellationToken)
        => UseSettingsService()
            ? GetRemoteAgentChannelBindingAsync(agentId, channelKind, cancellationToken)
            : Task.FromResult<AgentChannelBindingRecord?>(null);

    public Task<TelegramAgentRuntimeBindingRecord?> GetTelegramRuntimeBindingAsync(string agentId, CancellationToken cancellationToken)
        => UseSettingsService()
            ? GetRemoteTelegramRuntimeBindingAsync(agentId, cancellationToken)
            : Task.FromResult<TelegramAgentRuntimeBindingRecord?>(null);

    public Task<TelegramChannelRuntimeRecord?> GetTelegramChannelRuntimeAsync(string channelId, CancellationToken cancellationToken)
        => UseSettingsService()
            ? GetRemoteTelegramChannelRuntimeAsync(channelId, cancellationToken)
            : Task.FromResult<TelegramChannelRuntimeRecord?>(null);

    public Task<EmailAccountRuntimeRecord?> GetEmailAccountRuntimeAsync(string accountId, CancellationToken cancellationToken)
        => UseSettingsService()
            ? GetRemoteEmailAccountRuntimeAsync(accountId, cancellationToken)
            : Task.FromResult<EmailAccountRuntimeRecord?>(null);

    public Task<EmailAccountRuntimeRecord?> GetEmailAccountRuntimeForAgentAsync(string agentId, string accountId, CancellationToken cancellationToken)
        => UseSettingsService()
            ? GetRemoteEmailAccountRuntimeForAgentAsync(agentId, accountId, cancellationToken)
            : Task.FromResult<EmailAccountRuntimeRecord?>(null);

    public Task<IReadOnlyList<EmailAccountRuntimeRecord>> ListEnabledEmailAccountRuntimesAsync(CancellationToken cancellationToken)
        => UseSettingsService()
            ? ListRemoteEnabledEmailAccountRuntimesAsync(cancellationToken)
            : Task.FromResult<IReadOnlyList<EmailAccountRuntimeRecord>>(Array.Empty<EmailAccountRuntimeRecord>());

    public Task AdvanceEmailAccountLastSeenUidAsync(string accountId, uint uid, CancellationToken cancellationToken)
        => UseSettingsService()
            ? AdvanceRemoteEmailAccountLastSeenUidAsync(accountId, uid, cancellationToken)
            : Task.CompletedTask;

    public Task<AgentChannelBindingRecord?> UpsertAgentChannelBindingAsync(string agentId, SettingsChannelKind channelKind, AgentChannelBindingUpsert request, CancellationToken cancellationToken)
        => UseSettingsService()
            ? UpsertRemoteAgentChannelBindingAsync(agentId, channelKind, request, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to persist agent channel bindings.");

    public Task<bool> DeleteAgentChannelBindingAsync(string agentId, SettingsChannelKind channelKind, CancellationToken cancellationToken)
        => UseSettingsService()
            ? DeleteRemoteAgentChannelBindingAsync(agentId, channelKind, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to delete agent channel bindings.");

    public Task<AgentMarkdownDocument?> GetMarkdownAsync(string agentId, CancellationToken cancellationToken)
        => GetRemoteMarkdownAsync(agentId, cancellationToken);

    public Task<AgentMarkdownDocument?> UpsertMarkdownAsync(string agentId, AgentMarkdownUpsert request, CancellationToken cancellationToken)
        => UpsertRemoteMarkdownAsync(agentId, request, cancellationToken);

    public Task<AgentMemoryDocument?> GetMemoryAsync(string userId, string agentId, CancellationToken cancellationToken)
        => GetRemoteMemoryAsync(userId, agentId, cancellationToken);

    public Task<AgentMemoryDocument?> UpsertMemoryAsync(string userId, string agentId, AgentMemoryUpsert request, CancellationToken cancellationToken)
        => UpsertRemoteMemoryAsync(userId, agentId, request, cancellationToken);

    public Task<bool> DeleteMemoryAsync(string userId, string agentId, CancellationToken cancellationToken)
        => DeleteRemoteMemoryAsync(userId, agentId, cancellationToken);

    public Task<IReadOnlyList<UserAgentMemorySummary>> ListAgentMemoryUsersAsync(string agentId, CancellationToken cancellationToken)
        => ListRemoteAgentMemoryUsersAsync(agentId, cancellationToken);

    public Task<AgentJobsStructuredDocument?> GetJobsAsync(string agentId, CancellationToken cancellationToken)
        => GetRemoteJobsAsync(agentId, cancellationToken);

    public Task<AgentJobsStructuredDocument?> UpsertJobsAsync(string agentId, AgentJobsStructuredUpsert request, string? creatorUserId, CancellationToken cancellationToken)
        => UpsertRemoteJobsAsync(agentId, request, creatorUserId, cancellationToken);

    public Task<AgentJobDocumentEntry?> GetJobAsync(string agentId, string jobId, CancellationToken cancellationToken)
        => GetRemoteJobAsync(agentId, jobId, cancellationToken);

    public Task<AgentJobDocumentEntry?> UpsertJobAsync(string agentId, string jobId, AgentJobDocumentEntry entry, string? creatorUserId, CancellationToken cancellationToken)
        => UpsertRemoteJobAsync(agentId, jobId, entry, creatorUserId, cancellationToken);

    public Task<bool> DeleteJobAsync(string agentId, string jobId, CancellationToken cancellationToken)
        => DeleteRemoteJobAsync(agentId, jobId, cancellationToken);

    public Task<IReadOnlyList<SkillRecord>> ListSkillsForUserAsync(string userId, bool isAdmin, CancellationToken cancellationToken)
        => UseSettingsService()
            ? ListRemoteSkillsForUserAsync(userId, isAdmin, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to manage skills.");

    public Task<SkillRecord?> GetSkillForUserAsync(string userId, bool isAdmin, string name, CancellationToken cancellationToken)
        => UseSettingsService()
            ? GetRemoteSkillForUserAsync(userId, isAdmin, name, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to manage skills.");

    public Task<SkillRecord> CreateSkillForUserAsync(string userId, bool isAdmin, SkillCreate request, CancellationToken cancellationToken)
        => UseSettingsService()
            ? CreateRemoteSkillForUserAsync(userId, isAdmin, request, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to manage skills.");

    public Task<SkillRecord?> UpdateSkillForUserAsync(string userId, bool isAdmin, string name, SkillUpsert request, CancellationToken cancellationToken)
        => UseSettingsService()
            ? UpdateRemoteSkillForUserAsync(userId, isAdmin, name, request, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to manage skills.");

    public Task<bool> DeleteSkillForUserAsync(string userId, bool isAdmin, string name, CancellationToken cancellationToken)
        => UseSettingsService()
            ? DeleteRemoteSkillForUserAsync(userId, isAdmin, name, cancellationToken)
            : throw new AgentConfigurationValidationException("Settings service is required to manage skills.");

    public Task<DeletionImpact?> GetSkillDeletionImpactAsync(string userId, bool isAdmin, string name, CancellationToken cancellationToken)
        => GetRemoteDeletionImpactAsync(
            $"/api/settings/skills/{Uri.EscapeDataString(name)}/deletion-impact?viewerUserId={Uri.EscapeDataString(userId)}&viewerIsAdmin={isAdmin.ToString().ToLowerInvariant()}",
            cancellationToken);

    public Task<DeletionImpact?> GetJobDeletionImpactAsync(string agentId, string jobId, CancellationToken cancellationToken)
        => GetRemoteDeletionImpactAsync(
            $"/api/settings/jobs/{Uri.EscapeDataString(agentId)}/{Uri.EscapeDataString(jobId)}/deletion-impact",
            cancellationToken);

    public Task<DeletionImpact?> GetWorkflowDeletionImpactAsync(string userId, bool isAdmin, string templateId, CancellationToken cancellationToken)
        => GetRemoteDeletionImpactAsync(
            $"/api/settings/plan-templates/{Uri.EscapeDataString(templateId)}/deletion-impact?viewerUserId={Uri.EscapeDataString(userId)}&viewerIsAdmin={isAdmin.ToString().ToLowerInvariant()}",
            cancellationToken);

    private bool UseSettingsService() => !string.IsNullOrWhiteSpace(config["OpenParrot:SettingsBaseUrl"]);

    private void EnsureSettingsServiceConfigured()
    {
        if (!UseSettingsService())
        {
            throw new AgentConfigurationValidationException("Settings service is required to manage agents.");
        }
    }

    private async Task<IReadOnlyList<AgentConfigurationSummary>> ListRemoteAsync(CancellationToken cancellationToken, AgentKind? agentKind = null)
    {
        EnsureSettingsServiceConfigured();
        using var client = CreateSettingsClient();
        var path = agentKind is null
            ? "/api/settings/agents"
            : $"/api/settings/agents?agentKind={Uri.EscapeDataString(agentKind.Value.ToString())}";
        var response = await client.GetAsync(BuildSettingsUrl(path), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<IReadOnlyList<AgentConfigurationSummary>>(JsonOptions, cancellationToken) ?? [];
    }

    private async Task<AgentConfiguration?> GetRemoteAgentAsync(string agentId, CancellationToken cancellationToken)
    {
        EnsureSettingsServiceConfigured();
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/agents/{Uri.EscapeDataString(agentId)}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions, cancellationToken);
    }

    private async Task<UserAgentAssignmentsRecord> GetRemoteUserAgentAssignmentsAsync(string userId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/users/{Uri.EscapeDataString(userId)}/agents"), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<UserAgentAssignmentsRecord>(JsonOptions, cancellationToken))
            ?? throw new AgentConfigurationValidationException("Settings service returned an empty user-agent assignment payload.");
    }

    private async Task<UserAgentAssignmentsRecord> ReplaceRemoteUserAgentAssignmentsAsync(string userId, UserAgentAssignmentsUpsert request, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.PutAsJsonAsync(BuildSettingsUrl($"/api/settings/users/{Uri.EscapeDataString(userId)}/agents"), request, JsonOptions, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<UserAgentAssignmentsRecord>(JsonOptions, cancellationToken))
            ?? throw new AgentConfigurationValidationException("Settings service returned an empty user-agent assignment payload.");
    }

    private async Task<UserVaultProfile?> GetRemoteUserVaultProfileAsync(string userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/users/{Uri.EscapeDataString(userId)}/vault"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<UserVaultProfile>(JsonOptions, cancellationToken);
    }

    private async Task<bool> DeleteRemoteUserVaultProfileAsync(string userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return false;
        }

        using var client = CreateSettingsClient();
        var response = await client.DeleteAsync(BuildSettingsUrl($"/api/settings/users/{Uri.EscapeDataString(userId)}/vault"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return true;
    }

    private async Task<IReadOnlyList<UserWorkspaceProfile>> ListRemoteUserWorkspaceProfilesAsync(string userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return [];
        }

        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/users/{Uri.EscapeDataString(userId)}/workspaces"), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<IReadOnlyList<UserWorkspaceProfile>>(JsonOptions, cancellationToken) ?? [];
    }

    private async Task<UserWorkspaceProfile?> GetRemoteUserWorkspaceProfileAsync(string userId, string workspaceId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(workspaceId))
        {
            return null;
        }

        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/users/{Uri.EscapeDataString(userId)}/workspaces/{Uri.EscapeDataString(workspaceId)}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions, cancellationToken);
    }

    private async Task<UserWorkspaceProfile> PublishStagedUserWorkspaceProfileWithRecoveryAsync(
        string userId,
        string workspaceId,
        UserWorkspaceCreateRequest request,
        CancellationToken cancellationToken)
    {
        Exception? responseLoss = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return await PublishStagedUserWorkspaceProfileOnceAsync(
                    userId,
                    workspaceId,
                    request,
                    cancellationToken);
            }
            catch (StagedWorkspacePublishRejectedException) when (responseLoss is not null)
            {
                // Once any attempt has an ambiguous outcome, a later rejection does
                // not prove that the earlier request cannot still commit. Retain the
                // staged directory and surface the original ambiguous failure.
                ExceptionDispatchInfo.Capture(responseLoss).Throw();
                throw new InvalidOperationException("Unreachable staged workspace ambiguous rejection.");
            }
            catch (StagedWorkspacePublishRejectedException)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsAmbiguousPublishFailure(ex))
            {
                responseLoss = ex;
            }
        }

        try
        {
            var existing = await GetRemoteUserWorkspaceProfileAsync(userId, workspaceId, cancellationToken);
            if (existing is null)
            {
                // A late first request may still publish after this read. A 404 is
                // therefore not conclusive after response loss and must never cause
                // storage cleanup.
                ExceptionDispatchInfo.Capture(responseLoss!).Throw();
                throw new InvalidOperationException("Unreachable staged workspace recovery miss.");
            }
            if (IsRecoveredStagedWorkspaceSemanticallyCompatible(existing, userId, workspaceId, request))
            {
                return existing;
            }

            logger.LogWarning(
                "Settings returned workspace {WorkspaceId} after an ambiguous publish response, but its profile did not match the staged request; retaining storage.",
                workspaceId);
            ExceptionDispatchInfo.Capture(responseLoss!).Throw();
            throw new InvalidOperationException("Unreachable staged workspace recovery mismatch.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            ExceptionDispatchInfo.Capture(responseLoss!).Throw();
            throw new InvalidOperationException("Unreachable staged workspace response-loss failure.");
        }
    }

    private async Task<UserWorkspaceProfile> PublishStagedUserWorkspaceProfileOnceAsync(
        string userId,
        string workspaceId,
        UserWorkspaceCreateRequest request,
        CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        using var response = await client.PutAsJsonAsync(
            BuildSettingsUrl($"/api/settings/users/{Uri.EscapeDataString(userId)}/workspaces/{workspaceId}/staged"),
            request,
            JsonOptions,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var failure = await CreateStagedWorkspacePublishFailureAsync(response, cancellationToken);
            if (IsConclusivePublishRejection(response.StatusCode))
            {
                throw new StagedWorkspacePublishRejectedException(failure);
            }
            throw failure;
        }

        return await response.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions, cancellationToken)
            ?? throw new InvalidDataException("Settings service returned an empty staged workspace profile payload.");
    }

    private async Task<UserWorkspaceProfile?> UpdateRemoteUserWorkspaceProfileAsync(string userId, string workspaceId, UserWorkspaceUpdateRequest request, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.PutAsJsonAsync(BuildSettingsUrl($"/api/settings/users/{Uri.EscapeDataString(userId)}/workspaces/{Uri.EscapeDataString(workspaceId)}"), request, JsonOptions, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions, cancellationToken);
    }

    private async Task<UserWorkspaceProfile?> RenameRemoteUserWorkspaceProfileAsync(string userId, string workspaceId, UserWorkspaceRenameRequest request, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        using var message = new HttpRequestMessage(HttpMethod.Patch, BuildSettingsUrl($"/api/settings/users/{Uri.EscapeDataString(userId)}/workspaces/{Uri.EscapeDataString(workspaceId)}"))
        {
            Content = JsonContent.Create(request, options: JsonOptions)
        };
        var response = await client.SendAsync(message, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<UserWorkspaceProfile>(JsonOptions, cancellationToken);
    }

    private async Task<bool> DeleteRemoteUserWorkspaceProfileAsync(string userId, string workspaceId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.DeleteAsync(BuildSettingsUrl($"/api/settings/users/{Uri.EscapeDataString(userId)}/workspaces/{Uri.EscapeDataString(workspaceId)}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return true;
    }

    private async Task<IReadOnlyList<ProviderSettingsRecord>> ListRemoteProviderSettingsAsync(CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl("/api/settings/providers"), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<IReadOnlyList<ProviderSettingsRecord>>(JsonOptions, cancellationToken) ?? [];
    }

    private async Task<ProviderSettingsRecord> GetRemoteProviderSettingsAsync(LlmProviderKind provider, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/providers/{Uri.EscapeDataString(provider.ToString())}"), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<ProviderSettingsRecord>(JsonOptions, cancellationToken))
            ?? throw new AgentConfigurationValidationException("Settings service returned an empty provider payload.");
    }

    private async Task<ProviderSettingsRecord> UpsertRemoteProviderSettingsAsync(LlmProviderKind provider, ProviderSettingsUpsert request, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.PutAsJsonAsync(BuildSettingsUrl($"/api/settings/providers/{Uri.EscapeDataString(provider.ToString())}"), request, JsonOptions, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<ProviderSettingsRecord>(JsonOptions, cancellationToken))
            ?? throw new AgentConfigurationValidationException("Settings service returned an empty provider payload.");
    }

    private async Task<ProviderSettingsRecord> RefreshRemoteProviderSettingsModelsAsync(LlmProviderKind provider, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.PostAsync(BuildSettingsUrl($"/api/settings/providers/{Uri.EscapeDataString(provider.ToString())}/refresh-models"), content: null, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<ProviderSettingsRecord>(JsonOptions, cancellationToken))
            ?? throw new AgentConfigurationValidationException("Settings service returned an empty provider payload.");
    }

    private async Task<bool> DeleteRemoteProviderSettingsAsync(LlmProviderKind provider, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.DeleteAsync(BuildSettingsUrl($"/api/settings/providers/{Uri.EscapeDataString(provider.ToString())}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return true;
    }

    private async Task<IReadOnlyList<TelegramChannelSettingsRecord>> ListRemoteTelegramChannelsAsync(CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl("/api/settings/channels/telegram"), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<IReadOnlyList<TelegramChannelSettingsRecord>>(JsonOptions, cancellationToken) ?? [];
    }

    private async Task<TelegramChannelSettingsRecord?> GetRemoteTelegramChannelAsync(string channelId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/channels/telegram/{Uri.EscapeDataString(channelId)}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<TelegramChannelSettingsRecord>(JsonOptions, cancellationToken);
    }

    private async Task<TelegramChannelSettingsRecord> UpsertRemoteTelegramChannelAsync(string channelId, TelegramChannelSettingsUpsert request, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.PutAsJsonAsync(BuildSettingsUrl($"/api/settings/channels/telegram/{Uri.EscapeDataString(channelId)}"), request, JsonOptions, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<TelegramChannelSettingsRecord>(JsonOptions, cancellationToken))
            ?? throw new AgentConfigurationValidationException("Settings service returned an empty telegram channel payload.");
    }

    private async Task<IReadOnlyList<EmailAccountSettingsRecord>> ListRemoteEmailAccountsAsync(CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl("/api/settings/channels/email"), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<IReadOnlyList<EmailAccountSettingsRecord>>(JsonOptions, cancellationToken) ?? [];
    }

    private async Task<EmailAccountSettingsRecord?> GetRemoteEmailAccountAsync(string accountId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/channels/email/{Uri.EscapeDataString(accountId)}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<EmailAccountSettingsRecord>(JsonOptions, cancellationToken);
    }

    private async Task<EmailAccountSettingsRecord> UpsertRemoteEmailAccountAsync(string accountId, EmailAccountSettingsUpsert request, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.PutAsJsonAsync(BuildSettingsUrl($"/api/settings/channels/email/{Uri.EscapeDataString(accountId)}"), request, JsonOptions, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<EmailAccountSettingsRecord>(JsonOptions, cancellationToken))
            ?? throw new AgentConfigurationValidationException("Settings service returned an empty email account payload.");
    }

    private async Task<TelegramAgentRuntimeBindingRecord?> GetRemoteTelegramRuntimeBindingAsync(string agentId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/runtime/agents/{Uri.EscapeDataString(agentId)}/channels/telegram"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<TelegramAgentRuntimeBindingRecord>(JsonOptions, cancellationToken);
    }

    private async Task<TelegramChannelRuntimeRecord?> GetRemoteTelegramChannelRuntimeAsync(string channelId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/runtime/channels/telegram/{Uri.EscapeDataString(channelId)}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<TelegramChannelRuntimeRecord>(JsonOptions, cancellationToken);
    }

    private async Task<EmailAccountRuntimeRecord?> GetRemoteEmailAccountRuntimeAsync(string accountId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/runtime/email/accounts/{Uri.EscapeDataString(accountId)}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<EmailAccountRuntimeRecord>(JsonOptions, cancellationToken);
    }

    private async Task<EmailAccountRuntimeRecord?> GetRemoteEmailAccountRuntimeForAgentAsync(string agentId, string accountId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/runtime/agents/{Uri.EscapeDataString(agentId)}/email/accounts/{Uri.EscapeDataString(accountId)}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<EmailAccountRuntimeRecord>(JsonOptions, cancellationToken);
    }

    private async Task<IReadOnlyList<EmailAccountRuntimeRecord>> ListRemoteEnabledEmailAccountRuntimesAsync(CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl("/api/settings/runtime/email/accounts"), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<IReadOnlyList<EmailAccountRuntimeRecord>>(JsonOptions, cancellationToken) ?? Array.Empty<EmailAccountRuntimeRecord>();
    }

    private async Task AdvanceRemoteEmailAccountLastSeenUidAsync(string accountId, uint uid, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.PostAsync(BuildSettingsUrl($"/api/settings/runtime/email/accounts/{Uri.EscapeDataString(accountId)}/advance?uid={uid}"), content: null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return;
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private async Task<bool> DeleteRemoteTelegramChannelAsync(string channelId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.DeleteAsync(BuildSettingsUrl($"/api/settings/channels/telegram/{Uri.EscapeDataString(channelId)}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return true;
    }

    private async Task<bool> DeleteRemoteEmailAccountAsync(string accountId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.DeleteAsync(BuildSettingsUrl($"/api/settings/channels/email/{Uri.EscapeDataString(accountId)}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return true;
    }

    private async Task<IReadOnlyList<AgentChannelBindingRecord>> ListRemoteAgentChannelBindingsAsync(string agentId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/agents/{Uri.EscapeDataString(agentId)}/channels"), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<IReadOnlyList<AgentChannelBindingRecord>>(JsonOptions, cancellationToken) ?? [];
    }

    private async Task<AgentChannelBindingRecord?> GetRemoteAgentChannelBindingAsync(string agentId, SettingsChannelKind channelKind, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/agents/{Uri.EscapeDataString(agentId)}/channels/{Uri.EscapeDataString(channelKind.ToString())}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AgentChannelBindingRecord>(JsonOptions, cancellationToken);
    }

    private async Task<AgentChannelBindingRecord?> UpsertRemoteAgentChannelBindingAsync(string agentId, SettingsChannelKind channelKind, AgentChannelBindingUpsert request, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.PutAsJsonAsync(BuildSettingsUrl($"/api/settings/agents/{Uri.EscapeDataString(agentId)}/channels/{Uri.EscapeDataString(channelKind.ToString())}"), request, JsonOptions, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AgentChannelBindingRecord>(JsonOptions, cancellationToken);
    }

    private async Task<bool> DeleteRemoteAgentChannelBindingAsync(string agentId, SettingsChannelKind channelKind, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.DeleteAsync(BuildSettingsUrl($"/api/settings/agents/{Uri.EscapeDataString(agentId)}/channels/{Uri.EscapeDataString(channelKind.ToString())}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return true;
    }

    private async Task<AgentConfiguration> UpsertRemoteAgentAsync(string agentId, AgentConfigurationUpsert request, CancellationToken cancellationToken, bool createOnly)
    {
        using var client = CreateSettingsClient();
        var path = $"/api/settings/agents/{Uri.EscapeDataString(agentId)}";
        if (createOnly)
        {
            path = $"{path}?createOnly=true";
        }

        var response = await client.PutAsJsonAsync(BuildSettingsUrl(path), request, JsonOptions, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var error = await ExtractErrorAsync(response, cancellationToken);
            throw new AgentConfigurationConflictException(error);
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<AgentConfiguration>(JsonOptions, cancellationToken))
            ?? throw new AgentConfigurationValidationException("Settings service returned an empty agent payload.");
    }

    private async Task<bool> DeleteRemoteAgentAsync(string agentId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.DeleteAsync(BuildSettingsUrl($"/api/settings/agents/{Uri.EscapeDataString(agentId)}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return true;
    }

    private async Task<AgentMarkdownDocument?> GetRemoteMarkdownAsync(string agentId, CancellationToken cancellationToken)
    {
        var document = await GetRemoteDocumentAsync(agentId, AgentDocumentType.Markdown, cancellationToken);
        return document is null
            ? null
            : new AgentMarkdownDocument(agentId, document.ContentText, document.UpdatedAt);
    }

    private async Task<AgentMarkdownDocument?> UpsertRemoteMarkdownAsync(string agentId, AgentMarkdownUpsert request, CancellationToken cancellationToken)
    {
        var agent = await GetRemoteAgentAsync(agentId, cancellationToken);
        if (agent is null)
        {
            return null;
        }

        var document = await UpsertRemoteDocumentAsync(agentId, AgentDocumentType.Markdown, new AgentDocumentUpsert(request.Markdown, "markdown"), cancellationToken);
        return document is null ? null : new AgentMarkdownDocument(agentId, document.ContentText, document.UpdatedAt);
    }

    private async Task<AgentMemoryDocument?> GetRemoteMemoryAsync(string userId, string agentId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(agentId))
        {
            return null;
        }

        using var client = CreateSettingsClient();
        var path = $"/api/settings/users/{Uri.EscapeDataString(userId)}/agents/{Uri.EscapeDataString(agentId)}/memory";
        var response = await client.GetAsync(BuildSettingsUrl(path), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AgentMemoryDocument>(JsonOptions, cancellationToken);
    }

    private async Task<AgentMemoryDocument?> UpsertRemoteMemoryAsync(string userId, string agentId, AgentMemoryUpsert request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(agentId))
        {
            return null;
        }

        using var client = CreateSettingsClient();
        var path = $"/api/settings/users/{Uri.EscapeDataString(userId)}/agents/{Uri.EscapeDataString(agentId)}/memory";
        var response = await client.PutAsJsonAsync(BuildSettingsUrl(path), request, JsonOptions, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AgentMemoryDocument>(JsonOptions, cancellationToken);
    }

    private async Task<bool> DeleteRemoteMemoryAsync(string userId, string agentId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(agentId))
        {
            return false;
        }

        using var client = CreateSettingsClient();
        var path = $"/api/settings/users/{Uri.EscapeDataString(userId)}/agents/{Uri.EscapeDataString(agentId)}/memory";
        var response = await client.DeleteAsync(BuildSettingsUrl(path), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return true;
    }

    private async Task<IReadOnlyList<UserAgentMemorySummary>> ListRemoteAgentMemoryUsersAsync(string agentId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var path = $"/api/settings/agents/{Uri.EscapeDataString(agentId)}/memory/users";
        var response = await client.GetAsync(BuildSettingsUrl(path), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<IReadOnlyList<UserAgentMemorySummary>>(JsonOptions, cancellationToken) ?? [];
    }

    private async Task<AgentJobsStructuredDocument?> GetRemoteJobsAsync(string agentId, CancellationToken cancellationToken)
    {
        if (await GetRemoteAgentAsync(agentId, cancellationToken) is null)
        {
            return null;
        }

        var jobs = await ListRemoteSettingsJobsAsync(agentId, cancellationToken);
        if (jobs.Count == 0)
        {
            return new AgentJobsStructuredDocument(agentId, [], DateTimeOffset.UtcNow);
        }

        var entries = jobs.Select(ToJobDocumentEntry).ToArray();
        var updatedAt = jobs.Max(x => x.UpdatedAt);
        return new AgentJobsStructuredDocument(agentId, entries, updatedAt);
    }

    private async Task<AgentJobsStructuredDocument?> UpsertRemoteJobsAsync(string agentId, AgentJobsStructuredUpsert request, string? creatorUserId, CancellationToken cancellationToken)
    {
        if (await GetRemoteAgentAsync(agentId, cancellationToken) is null)
        {
            return null;
        }

        var savedJobs = await UpsertRemoteSettingsJobsAsync(agentId, request.Jobs ?? [], creatorUserId, cancellationToken);
        if (savedJobs.Count == 0)
        {
            return new AgentJobsStructuredDocument(agentId, [], DateTimeOffset.UtcNow);
        }

        var entries = savedJobs.Select(ToJobDocumentEntry).ToArray();
        return new AgentJobsStructuredDocument(agentId, entries, savedJobs.Max(x => x.UpdatedAt));
    }

    private async Task<AgentJobDocumentEntry?> GetRemoteJobAsync(string agentId, string jobId, CancellationToken cancellationToken)
    {
        if (await GetRemoteAgentAsync(agentId, cancellationToken) is null)
        {
            return null;
        }

        using var client = CreateSettingsClient();
        var response = await client.GetAsync(
            BuildSettingsUrl($"/api/settings/jobs/{Uri.EscapeDataString(agentId)}/{Uri.EscapeDataString(jobId)}"),
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var saved = await response.Content.ReadFromJsonAsync<SettingsJobRecord>(JsonOptions, cancellationToken)
            ?? throw new AgentConfigurationValidationException($"Settings service returned no job payload for '{jobId}'.");
        return ToJobDocumentEntry(saved);
    }

    private async Task<AgentJobDocumentEntry?> UpsertRemoteJobAsync(string agentId, string jobId, AgentJobDocumentEntry entry, string? creatorUserId, CancellationToken cancellationToken)
    {
        if (await GetRemoteAgentAsync(agentId, cancellationToken) is null)
        {
            return null;
        }

        using var client = CreateSettingsClient();
        var response = await client.PutAsJsonAsync(
            BuildSettingsUrl($"/api/settings/jobs/{Uri.EscapeDataString(agentId)}/{Uri.EscapeDataString(jobId)}"),
            new SettingsJobUpsert(
                entry.Name,
                entry.Description,
                entry.Schedule,
                entry.Message,
                entry.Enabled,
                entry.TimeZone,
                creatorUserId ?? entry.CreatorUserId,
                entry.ExecutionMode,
                entry.DelegationTemplateId),
            JsonOptions,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var saved = await response.Content.ReadFromJsonAsync<SettingsJobRecord>(JsonOptions, cancellationToken)
            ?? throw new AgentConfigurationValidationException($"Settings service returned no job payload for '{jobId}'.");
        return ToJobDocumentEntry(saved);
    }

    private async Task<bool> DeleteRemoteJobAsync(string agentId, string jobId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.DeleteAsync(
            BuildSettingsUrl($"/api/settings/jobs/{Uri.EscapeDataString(agentId)}/{Uri.EscapeDataString(jobId)}"),
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return true;
    }

    private Task<IReadOnlyList<SettingsJobRecord>> ListRemoteSettingsJobsAsync(string agentId, CancellationToken cancellationToken)
        => ListRemoteSettingsJobsAsync(agentId, creatorUserId: null, cancellationToken);

    private async Task<IReadOnlyList<SettingsJobRecord>> ListRemoteSettingsJobsAsync(string? agentId, string? creatorUserId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(agentId))
        {
            query.Add($"agentId={Uri.EscapeDataString(agentId)}");
        }

        if (!string.IsNullOrWhiteSpace(creatorUserId))
        {
            query.Add($"creatorUserId={Uri.EscapeDataString(creatorUserId)}");
        }

        var path = query.Count == 0
            ? "/api/settings/jobs"
            : $"/api/settings/jobs?{string.Join("&", query)}";

        var response = await client.GetAsync(BuildSettingsUrl(path), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<IReadOnlyList<SettingsJobRecord>>(JsonOptions, cancellationToken) ?? [];
    }

    private async Task<IReadOnlyList<SettingsJobRecord>> UpsertRemoteSettingsJobsAsync(string agentId, IReadOnlyList<AgentJobDocumentEntry> jobs, string? creatorUserId, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var savedJobs = new List<SettingsJobRecord>(jobs.Count);

        foreach (var job in jobs)
        {
            var response = await client.PutAsJsonAsync(
                BuildSettingsUrl($"/api/settings/jobs/{Uri.EscapeDataString(agentId)}/{Uri.EscapeDataString(job.JobId)}"),
                new SettingsJobUpsert(
                    job.Name,
                    job.Description,
                    job.Schedule,
                    job.Message,
                    job.Enabled,
                    job.TimeZone,
                    creatorUserId ?? job.CreatorUserId,
                    job.ExecutionMode,
                    job.DelegationTemplateId),
                JsonOptions,
                cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
            var savedJob = await response.Content.ReadFromJsonAsync<SettingsJobRecord>(JsonOptions, cancellationToken)
                ?? throw new AgentConfigurationValidationException($"Settings service returned no job payload for '{job.JobId}'.");
            savedJobs.Add(savedJob);
        }

        return savedJobs;
    }

    private static AgentJobDocumentEntry ToJobDocumentEntry(SettingsJobRecord job)
        => new(job.JobId, job.Name, job.Description, job.Schedule, job.Message, job.Enabled, job.TimeZone, job.CreatorUserId, job.ExecutionMode, job.DelegationTemplateId);

    private async Task<AgentDocumentRecord?> GetRemoteDocumentAsync(string agentId, AgentDocumentType documentType, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/agents/{Uri.EscapeDataString(agentId)}/documents/{documentType}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AgentDocumentRecord>(JsonOptions, cancellationToken);
    }

    private async Task<AgentDocumentRecord?> UpsertRemoteDocumentAsync(string agentId, AgentDocumentType documentType, AgentDocumentUpsert request, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.PutAsJsonAsync(BuildSettingsUrl($"/api/settings/agents/{Uri.EscapeDataString(agentId)}/documents/{documentType}"), request, JsonOptions, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AgentDocumentRecord>(JsonOptions, cancellationToken);
    }

    private async Task<SkillRecord?> GetRemoteSkillAsync(string skillName, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl($"/api/settings/skills/{Uri.EscapeDataString(skillName)}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<SkillRecord>(JsonOptions, cancellationToken);
    }

    private async Task<IReadOnlyList<SkillRecord>> ListRemoteSkillsForUserAsync(string userId, bool isAdmin, CancellationToken cancellationToken)
    {
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl("/api/settings/skills"), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var skills = await response.Content.ReadFromJsonAsync<IReadOnlyList<SkillRecord>>(JsonOptions, cancellationToken) ?? [];
        if (isAdmin)
        {
            return skills;
        }

        var visibleAgentIds = (await ListForUserAsync(userId, cancellationToken))
            .Select(agent => agent.AgentId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return skills
            .Where(skill => IsSkillVisibleToUser(skill, userId, visibleAgentIds))
            .OrderBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task<SkillRecord?> GetRemoteSkillForUserAsync(string userId, bool isAdmin, string name, CancellationToken cancellationToken)
    {
        var skill = await GetRemoteSkillAsync(name, cancellationToken);
        if (skill is null || isAdmin)
        {
            return skill;
        }

        var visibleAgentIds = (await ListForUserAsync(userId, cancellationToken))
            .Select(agent => agent.AgentId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return IsSkillVisibleToUser(skill, userId, visibleAgentIds) ? skill : null;
    }

    private async Task<SkillRecord> CreateRemoteSkillForUserAsync(string userId, bool isAdmin, SkillCreate request, CancellationToken cancellationToken)
    {
        var createRequest = isAdmin
            ? request
            : request with { OwnerAgentId = null, OwnerUserId = userId, ShortName = null };
        using var client = CreateSettingsClient();
        var response = await client.PostAsJsonAsync(BuildSettingsUrl("/api/settings/skills"), createRequest, JsonOptions, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<SkillRecord>(JsonOptions, cancellationToken)
            ?? throw new AgentConfigurationValidationException("Settings service returned an empty skill payload.");
    }

    private async Task<SkillRecord?> UpdateRemoteSkillForUserAsync(string userId, bool isAdmin, string name, SkillUpsert request, CancellationToken cancellationToken)
    {
        var existing = await GetRemoteSkillForUserAsync(userId, isAdmin, name, cancellationToken);
        if (existing is null)
        {
            return null;
        }

        var isOwner = string.Equals(existing.OwnerUserId, userId, StringComparison.Ordinal);
        if (!isAdmin && !isOwner)
        {
            if (existing.Availability != SkillAvailability.Global || existing.Editability != SkillEditability.Global)
            {
                throw new AgentSettingsAccessException("Only creator-owned or globally editable skills can be edited by non-admin users.");
            }
        }

        var updateRequest = isAdmin
            ? request
            : isOwner
                ? request with { OwnerAgentId = null, OwnerUserId = existing.OwnerUserId, ShortName = null }
                : request with
                {
                    OwnerAgentId = null,
                    OwnerUserId = existing.OwnerUserId,
                    ShortName = null,
                    Synonyms = null,
                    Availability = null,
                    Editability = null,
                    AgentAllowance = null,
                    SkillType = null
                };
        using var client = CreateSettingsClient();
        var response = await client.PutAsJsonAsync(BuildSettingsUrl($"/api/settings/skills/{Uri.EscapeDataString(existing.Name)}"), updateRequest, JsonOptions, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<SkillRecord>(JsonOptions, cancellationToken)
            ?? throw new AgentConfigurationValidationException("Settings service returned an empty skill payload.");
    }

    private async Task<bool> DeleteRemoteSkillForUserAsync(string userId, bool isAdmin, string name, CancellationToken cancellationToken)
    {
        var existing = await GetRemoteSkillForUserAsync(userId, isAdmin, name, cancellationToken);
        if (existing is null)
        {
            return false;
        }

        if (!isAdmin && !string.Equals(existing.OwnerUserId, userId, StringComparison.Ordinal))
        {
            throw new AgentSettingsAccessException("Only a skill's owner or an administrator can delete it.");
        }

        using var client = CreateSettingsClient();
        var response = await client.DeleteAsync(BuildSettingsUrl($"/api/settings/skills/{Uri.EscapeDataString(existing.Name)}"), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return true;
    }

    private async Task<DeletionImpact?> GetRemoteDeletionImpactAsync(string path, CancellationToken cancellationToken)
    {
        EnsureSettingsServiceConfigured();
        using var client = CreateSettingsClient();
        var response = await client.GetAsync(BuildSettingsUrl(path), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<DeletionImpact>(JsonOptions, cancellationToken)
            ?? throw new AgentConfigurationValidationException("Settings service returned an empty deletion-impact payload.");
    }

    private static bool IsSkillVisibleToUser(SkillRecord skill, string userId, ISet<string> visibleAgentIds)
    {
        if (skill.Availability == SkillAvailability.Global)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(skill.OwnerUserId))
        {
            return string.Equals(skill.OwnerUserId, userId, StringComparison.Ordinal);
        }

        return !string.IsNullOrWhiteSpace(skill.OwnerAgentId) && visibleAgentIds.Contains(skill.OwnerAgentId);
    }

    private async Task<T> GetRequiredSettingsResourceAsync<T>(string path, CancellationToken cancellationToken)
    {
        EnsureSettingsServiceConfigured();
        using var client = CreateSettingsClient();
        using var response = await client.GetAsync(BuildSettingsUrl(path), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken))
            ?? throw new AgentConfigurationValidationException($"Settings service returned an empty payload for '{path}'.");
    }

    private async Task<T?> GetOptionalSettingsResourceAsync<T>(string path, CancellationToken cancellationToken)
    {
        EnsureSettingsServiceConfigured();
        using var client = CreateSettingsClient();
        using var response = await client.GetAsync(BuildSettingsUrl(path), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
    }

    private async Task<TResponse> WriteSettingsResourceAsync<TRequest, TResponse>(
        HttpMethod method,
        string path,
        TRequest request,
        CancellationToken cancellationToken)
    {
        var response = await SendSettingsResourceAsync(method, path, request, cancellationToken);
        using (response)
        {
            await EnsureSuccessAsync(response, cancellationToken);
            return (await response.Content.ReadFromJsonAsync<TResponse>(JsonOptions, cancellationToken))
                ?? throw new AgentConfigurationValidationException($"Settings service returned an empty payload for '{path}'.");
        }
    }

    private async Task<TResponse?> WriteOptionalSettingsResourceAsync<TRequest, TResponse>(
        HttpMethod method,
        string path,
        TRequest request,
        CancellationToken cancellationToken)
    {
        var response = await SendSettingsResourceAsync(method, path, request, cancellationToken);
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return default;
            }

            await EnsureSuccessAsync(response, cancellationToken);
            return await response.Content.ReadFromJsonAsync<TResponse>(JsonOptions, cancellationToken);
        }
    }

    private async Task<bool> WriteSettingsNoContentAsync<TRequest>(
        HttpMethod method,
        string path,
        TRequest request,
        CancellationToken cancellationToken)
    {
        var response = await SendSettingsResourceAsync(method, path, request, cancellationToken);
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }

            await EnsureSuccessAsync(response, cancellationToken);
            return true;
        }
    }

    private async Task<HttpResponseMessage> SendSettingsResourceAsync<TRequest>(
        HttpMethod method,
        string path,
        TRequest request,
        CancellationToken cancellationToken)
    {
        EnsureSettingsServiceConfigured();
        using var client = CreateSettingsClient();
        using var message = new HttpRequestMessage(method, BuildSettingsUrl(path))
        {
            Content = JsonContent.Create(request, options: JsonOptions)
        };
        return await client.SendAsync(message, cancellationToken);
    }

    private async Task<bool> DeleteSettingsResourceAsync(string path, CancellationToken cancellationToken)
    {
        EnsureSettingsServiceConfigured();
        using var client = CreateSettingsClient();
        using var response = await client.DeleteAsync(BuildSettingsUrl(path), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return true;
    }

    private HttpClient CreateSettingsClient()
    {
        return httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
    }

    private string BuildSettingsUrl(string relativePath)
    {
        var baseUrl = config["OpenParrot:SettingsBaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new AgentConfigurationValidationException("Settings service is required to manage agents.");
        }

        return $"{baseUrl.TrimEnd('/')}{relativePath}";
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var error = await ExtractErrorAsync(response, cancellationToken);
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            throw new AgentConfigurationValidationException(error);
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new AgentSettingsAccessException(error);
        }

        response.EnsureSuccessStatusCode();
    }

    private static bool IsAmbiguousPublishFailure(Exception exception)
        => exception is HttpRequestException
            or IOException
            or JsonException
            or NotSupportedException
            or TaskCanceledException;

    private static bool IsConclusivePublishRejection(HttpStatusCode statusCode)
        => (int)statusCode is >= 400 and < 500
            && statusCode is not HttpStatusCode.RequestTimeout
            && statusCode is not HttpStatusCode.TooManyRequests;

    private static UserWorkspaceCreateRequest ToPersonalVaultCreateRequest(UserVaultProfileUpsert request)
        => new(
            Name: "Personal Vault",
            Enabled: request.Enabled,
            IsRuntimePersonalVault: request.Enabled,
            AccessMode: request.AccessMode,
            InstructionsMarkdown: request.InstructionsMarkdown,
            DefaultInboxFolder: request.DefaultInboxFolder,
            TemplatesFolder: request.TemplatesFolder,
            AllowedWriteFolders: request.AllowedWriteFolders,
            DeniedFolders: request.DeniedFolders,
            LinkStyle: request.LinkStyle,
            ConflictPolicy: request.ConflictPolicy);

    private static UserWorkspaceUpdateRequest ToPersonalVaultUpdateRequest(UserVaultProfileUpsert request)
        => new(
            Enabled: request.Enabled,
            IsRuntimePersonalVault: request.Enabled,
            AccessMode: request.AccessMode,
            InstructionsMarkdown: request.InstructionsMarkdown,
            DefaultInboxFolder: request.DefaultInboxFolder,
            TemplatesFolder: request.TemplatesFolder,
            AllowedWriteFolders: request.AllowedWriteFolders,
            DeniedFolders: request.DeniedFolders,
            LinkStyle: request.LinkStyle,
            ConflictPolicy: request.ConflictPolicy);

    private static UserVaultProfile ToUserVaultProfile(UserWorkspaceProfile profile)
        => new(
            profile.UserId,
            profile.WorkspaceId,
            profile.DisplayName,
            profile.IsRuntimePersonalVault,
            profile.Enabled,
            profile.AccessMode,
            profile.InstructionsMarkdown,
            profile.DefaultInboxFolder,
            profile.TemplatesFolder,
            profile.AllowedWriteFolders,
            profile.DeniedFolders,
            profile.LinkStyle,
            profile.ConflictPolicy,
            profile.UpdatedAt,
            profile.AgentAccessMode);

    private static bool IsRecoveredStagedWorkspaceSemanticallyCompatible(
        UserWorkspaceProfile profile,
        string userId,
        string workspaceId,
        UserWorkspaceCreateRequest request)
    {
        if (!Guid.TryParse(workspaceId, out var expectedWorkspaceId)
            || !Guid.TryParse(profile.WorkspaceId, out var actualWorkspaceId))
        {
            return false;
        }

        var runtimeSelectionMatches = request.Enabled
            ? !request.IsRuntimePersonalVault || profile.IsRuntimePersonalVault
            : !profile.IsRuntimePersonalVault;
        return actualWorkspaceId == expectedWorkspaceId
            && string.Equals(profile.UserId, userId.Trim(), StringComparison.Ordinal)
            && string.Equals(profile.DisplayName, request.Name?.Trim(), StringComparison.Ordinal)
            && profile.Enabled == request.Enabled
            && runtimeSelectionMatches
            && string.Equals(profile.AccessMode, NormalizeRecoveryEnum(
                request.AccessMode,
                "readOnly",
                ["readOnly", "readWrite"]), StringComparison.Ordinal)
            && string.Equals(profile.InstructionsMarkdown, request.InstructionsMarkdown?.Trim() ?? string.Empty, StringComparison.Ordinal)
            && string.Equals(profile.DefaultInboxFolder, NormalizeRecoveryFolder(request.DefaultInboxFolder), StringComparison.Ordinal)
            && string.Equals(profile.TemplatesFolder, NormalizeRecoveryFolder(request.TemplatesFolder), StringComparison.Ordinal)
            && (profile.AllowedWriteFolders ?? []).SequenceEqual(
                NormalizeRecoveryFolders(request.AllowedWriteFolders),
                StringComparer.Ordinal)
            && (profile.DeniedFolders ?? []).SequenceEqual(
                NormalizeRecoveryFolders(request.DeniedFolders),
                StringComparer.Ordinal)
            && string.Equals(profile.LinkStyle, NormalizeRecoveryEnum(
                request.LinkStyle,
                "wikilink",
                ["wikilink", "markdown"]), StringComparison.Ordinal)
            && string.Equals(profile.ConflictPolicy, NormalizeRecoveryEnum(
                request.ConflictPolicy,
                "append",
                ["append", "createNewNote", "requireConfirmation"]), StringComparison.Ordinal);
    }

    private static string NormalizeRecoveryEnum(string? value, string fallback, IReadOnlyList<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var normalized = value.Trim();
        return allowed.FirstOrDefault(candidate => string.Equals(candidate, normalized, StringComparison.OrdinalIgnoreCase))
            ?? normalized;
    }

    private static IReadOnlyList<string> NormalizeRecoveryFolders(IReadOnlyList<string>? folders)
        => (folders ?? [])
            .Select(NormalizeRecoveryFolder)
            .Where(static folder => !string.IsNullOrWhiteSpace(folder))
            .Select(static folder => folder!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static folder => folder, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string? NormalizeRecoveryFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        var normalized = folder.Trim().Replace('\\', '/').Trim('/');
        return normalized.Length == 0 ? null : normalized;
    }

    private static async Task<Exception> CreateStagedWorkspacePublishFailureAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        string error;
        try
        {
            error = await ExtractErrorAsync(response, cancellationToken);
        }
        catch
        {
            error = $"Settings service returned status {(int)response.StatusCode}.";
        }

        return response.StatusCode switch
        {
            HttpStatusCode.BadRequest => new AgentConfigurationValidationException(error),
            HttpStatusCode.Forbidden => new AgentSettingsAccessException(error),
            HttpStatusCode.Conflict => new AgentConfigurationConflictException(error),
            _ => new HttpRequestException(error, inner: null, response.StatusCode)
        };
    }

    private async Task TryDeleteStagingAsync(string userId, string workspaceId, Exception originalError)
    {
        try
        {
            await workspaces.DeleteStagingAsync(userId, workspaceId, CancellationToken.None);
        }
        catch (Exception cleanupError)
        {
            logger.LogWarning(
                cleanupError,
                "Failed to remove staged workspace {WorkspaceId} for user {UserId} after {FailureType}.",
                workspaceId,
                userId,
                originalError.GetType().Name);
        }
    }

    private static async Task<string> ExtractErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var raw = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return $"Settings service returned status {(int)response.StatusCode}.";
        }

        try
        {
            var payload = JsonSerializer.Deserialize<ErrorPayload>(raw, JsonOptions);
            return string.IsNullOrWhiteSpace(payload?.Error) ? raw : payload.Error;
        }
        catch
        {
            return raw;
        }
    }

    private static string AppendMemoryContent(string existingContent, string incomingContent)
    {
        if (string.IsNullOrWhiteSpace(existingContent))
        {
            return incomingContent;
        }

        if (string.IsNullOrWhiteSpace(incomingContent))
        {
            return existingContent;
        }

        return string.Concat(existingContent.TrimEnd(), Environment.NewLine, Environment.NewLine, incomingContent);
    }

    private static string NormalizeAgentId(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId))
        {
            throw new AgentConfigurationValidationException("agentId is required.");
        }

        var trimmed = agentId.Trim();
        var invalidChars = Path.GetInvalidFileNameChars();
        if (trimmed.Any(invalidChars.Contains))
        {
            throw new AgentConfigurationValidationException("agentId contains invalid path characters.");
        }

        return trimmed;
    }

    private static string NormalizeRequiredValue(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new AgentConfigurationValidationException($"{parameterName} is required.");
        }

        return value.Trim();
    }

    private static string NormalizeMarkdown(string? markdown)
    {
        var trimmed = markdown?.Trim() ?? string.Empty;
        if (!trimmed.StartsWith("---", StringComparison.Ordinal))
        {
            return trimmed;
        }

        if (SkillDocumentSerializer.TryParse(trimmed, out var parsed, out _)
            && parsed is not null)
        {
            return parsed.Markdown;
        }

        return trimmed;
    }

    private sealed record ErrorPayload(string? Error);

    private sealed class StagedWorkspacePublishRejectedException(Exception failure)
        : Exception("Settings explicitly rejected staged workspace publication.", failure)
    {
        public Exception Failure { get; } = failure;
    }
}
