using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Skills;

namespace OpenParrot.Route.Services;

public sealed class RouteSettingsClient(IConfiguration config, IHttpClientFactory httpClientFactory, ILogger<RouteSettingsClient> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly Lock _sync = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    public bool IsEnabled => !string.IsNullOrWhiteSpace(config["OpenParrot:SettingsBaseUrl"]);

    public AgentRuntimeSettingsDocument? GetRuntime(string agentId)
    {
        if (!IsEnabled)
        {
            return null;
        }

        return GetCachedOptional($"runtime:{agentId}", () => FetchAsync<AgentRuntimeSettingsDocument>($"/api/settings/agents/{Uri.EscapeDataString(agentId)}/runtime"));
    }

    public TelegramChannelSettingsRecord? GetTelegramRuntimeBinding(string agentId)
    {
        if (!IsEnabled)
        {
            return null;
        }

        return GetCachedOptional(
            $"telegram-runtime-summary:{agentId}",
            () => FetchAsync<TelegramChannelSettingsRecord>(
                $"/api/settings/runtime/agents/{Uri.EscapeDataString(agentId)}/channels/telegram/summary"));
    }

    public AgentChannelBindingRecord? GetAgentChannelBinding(string agentId, SettingsChannelKind channelKind)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(agentId))
        {
            return null;
        }

        return GetCachedOptional(
            $"agent-channel-binding:{agentId}:{channelKind}",
            () => FetchAsync<AgentChannelBindingRecord>($"/api/settings/agents/{Uri.EscapeDataString(agentId)}/channels/{Uri.EscapeDataString(channelKind.ToString())}"));
    }

    public IReadOnlyList<ScheduledTelegramDeliveryTargetRecord> ListScheduledTelegramDeliveryTargets(string userId)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(userId))
        {
            return [];
        }

        return GetCachedValue(
            $"schedule-telegram-targets:{userId}",
            () => FetchListAsync<ScheduledTelegramDeliveryTargetRecord>($"/api/settings/runtime/users/{Uri.EscapeDataString(userId)}/channels/telegram"));
    }

    public IReadOnlyList<ScheduledEmailDeliveryTargetRecord> ListScheduledEmailDeliveryTargets(string userId)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(userId))
        {
            return [];
        }

        return GetCachedValue(
            $"schedule-email-targets:{userId}",
            () => FetchListAsync<ScheduledEmailDeliveryTargetRecord>($"/api/settings/runtime/users/{Uri.EscapeDataString(userId)}/channels/email/accounts"));
    }

    public IReadOnlyList<AgentEmailAccountSummary> ListAgentEmailAccounts(string agentId)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(agentId))
        {
            return Array.Empty<AgentEmailAccountSummary>();
        }

        return GetCachedValue(
            $"email-accounts-for-agent:{agentId}",
            () => FetchListAsync<AgentEmailAccountSummary>($"/api/settings/agents/{Uri.EscapeDataString(agentId)}/channels/email/accounts"));
    }

    public ProviderRuntimeSettingsRecord? GetProviderRuntime(LlmProviderKind provider)
    {
        if (!IsEnabled)
        {
            return null;
        }

        return GetCachedOptional($"runtime-provider:{provider}", () => FetchAsync<ProviderRuntimeSettingsRecord>($"/api/settings/runtime/providers/{Uri.EscapeDataString(provider.ToString())}"));
    }

    public WebSearchRuntimeSettingsRecord? GetWebSearchRuntime()
    {
        if (!IsEnabled)
        {
            return null;
        }

        return GetCachedOptional("runtime-web-search", () => FetchAsync<WebSearchRuntimeSettingsRecord>("/api/settings/runtime/search"));
    }

    public ChatHistorySettingsRecord? GetChatHistoryRuntime()
    {
        if (!IsEnabled)
        {
            return null;
        }

        return GetCachedOptional("runtime-chat-history", () => FetchAsync<ChatHistorySettingsRecord>("/api/settings/runtime/chat-history"));
    }

    public IReadOnlyList<SkillRecord> ListSkills()
    {
        if (!IsEnabled)
        {
            return [];
        }

        return GetCachedValue("skills", () => FetchListAsync<SkillRecord>("/api/settings/skills"));
    }

    public IReadOnlyList<SettingsJobRecord> ListJobs()
    {
        if (!IsEnabled)
        {
            return [];
        }

        return GetCachedValue("jobs", () => FetchListAsync<SettingsJobRecord>("/api/settings/jobs"));
    }

    public IReadOnlyList<ToolRecord> ListTools()
    {
        if (!IsEnabled)
        {
            return [];
        }

        return GetCachedValue("tools", () => FetchListAsync<ToolRecord>("/api/settings/runtime/tools"));
    }

    private T GetCachedValue<T>(string key, Func<Task<T>> loader) where T : class
    {
        var ttlSeconds = ParseCacheSeconds();
        lock (_sync)
        {
            if (_cache.TryGetValue(key, out var existing)
                && existing.ExpiresAt > DateTimeOffset.UtcNow
                && existing.Value is T cached)
            {
                return cached;
            }
        }

        var loaded = loader().GetAwaiter().GetResult();
        lock (_sync)
        {
            _cache[key] = new CacheEntry(loaded, DateTimeOffset.UtcNow.AddSeconds(ttlSeconds));
        }

        return loaded;
    }

    private T? GetCachedOptional<T>(string key, Func<Task<T?>> loader) where T : class
    {
        var ttlSeconds = ParseCacheSeconds();
        lock (_sync)
        {
            if (_cache.TryGetValue(key, out var existing)
                && existing.ExpiresAt > DateTimeOffset.UtcNow
                && existing.Value is T cached)
            {
                return cached;
            }
        }

        var loaded = loader().GetAwaiter().GetResult();
        lock (_sync)
        {
            _cache[key] = new CacheEntry(loaded, DateTimeOffset.UtcNow.AddSeconds(ttlSeconds));
        }

        return loaded;
    }

    private int ParseCacheSeconds()
    {
        return int.TryParse(config["OpenParrot:SettingsCacheSeconds"], out var parsed) && parsed > 0
            ? parsed
            : 2;
    }

    private async Task<T?> FetchAsync<T>(string relativePath)
    {
        var client = CreateClient();
        var response = await client.GetAsync(BuildUrl(relativePath));
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync();
            logger.LogWarning("Settings request {Path} failed with status {StatusCode}: {Body}", relativePath, (int)response.StatusCode, body);
            return default;
        }

        return await response.Content.ReadFromJsonAsync<T>(JsonOptions);
    }

    /// <summary>
    /// Per-(user, agent) memory document. Always uncached — runtime injection must reflect the latest write and must
    /// not leak across users via the agent-level cache.
    /// </summary>
    public async Task<AgentMemoryDocument?> GetUserAgentMemoryAsync(string userId, string agentId, CancellationToken cancellationToken)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(agentId))
        {
            return null;
        }

        var path = $"/api/settings/users/{Uri.EscapeDataString(userId)}/agents/{Uri.EscapeDataString(agentId)}/memory";
        var client = CreateClient();
        var response = await client.GetAsync(BuildUrl(path), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            logger.LogWarning("Settings request {Path} failed with status {StatusCode}: {Body}", path, (int)response.StatusCode, body);
            return null;
        }

        return await response.Content.ReadFromJsonAsync<AgentMemoryDocument>(JsonOptions, cancellationToken);
    }

    public async Task<UserVaultProfile?> GetUserVaultProfileAsync(string userId, CancellationToken cancellationToken)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        var path = $"/api/settings/users/{Uri.EscapeDataString(userId)}/vault";
        var client = CreateClient();
        var response = await client.GetAsync(BuildUrl(path), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            logger.LogWarning("Settings request {Path} failed with status {StatusCode}: {Body}", path, (int)response.StatusCode, body);
            return null;
        }

        return await response.Content.ReadFromJsonAsync<UserVaultProfile>(JsonOptions, cancellationToken);
    }

    private async Task<IReadOnlyList<T>> FetchListAsync<T>(string relativePath)
    {
        var result = await FetchAsync<IReadOnlyList<T>>(relativePath);
        return result ?? [];
    }

    private HttpClient CreateClient()
    {
        return httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
    }

    private string BuildUrl(string relativePath)
    {
        var baseUrl = config["OpenParrot:SettingsBaseUrl"] ?? throw new InvalidOperationException("OpenParrot:SettingsBaseUrl is not configured.");
        return $"{baseUrl.TrimEnd('/')}{relativePath}";
    }

    private sealed record CacheEntry(object? Value, DateTimeOffset ExpiresAt);
}
