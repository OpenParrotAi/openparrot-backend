using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;

namespace OpenParrot.Egress.Services;

public interface ISettingsRuntimeClient
{
    Task<ProviderRuntimeConnectionRecord> GetProviderConnectionAsync(
        LlmProviderKind provider,
        CancellationToken cancellationToken);

    Task<WebSearchRuntimeConnectionRecord> GetSearchConnectionAsync(CancellationToken cancellationToken);

    Task<McpRuntimeConnection> GetMcpConnectionAsync(string serverId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("MCP runtime connections are not configured.");

}

public sealed class SettingsRuntimeClient(
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory) : ISettingsRuntimeClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<ProviderRuntimeConnectionRecord> GetProviderConnectionAsync(
        LlmProviderKind provider,
        CancellationToken cancellationToken)
    {
        var path = $"/api/settings/runtime/providers/{Uri.EscapeDataString(provider.ToString())}/connection";
        var connection = await GetAsync<ProviderRuntimeConnectionRecord>(path, cancellationToken);
        if (connection.Provider != provider)
        {
            throw EgressFailures.Configuration(
                "provider_connection_mismatch",
                "The provider runtime connection did not match the requested provider.");
        }
        return connection;
    }

    public Task<WebSearchRuntimeConnectionRecord> GetSearchConnectionAsync(CancellationToken cancellationToken) =>
        GetAsync<WebSearchRuntimeConnectionRecord>("/api/settings/runtime/search/connection", cancellationToken);

    public Task<McpRuntimeConnection> GetMcpConnectionAsync(string serverId, CancellationToken cancellationToken) =>
        GetAsync<McpRuntimeConnection>($"/api/settings/runtime/mcp-servers/{Uri.EscapeDataString(serverId)}/connection", cancellationToken);

    public Task<EmailAccountRuntimeRecord> GetEmailAccountAsync(string accountId, CancellationToken cancellationToken) =>
        GetAsync<EmailAccountRuntimeRecord>($"/api/settings/runtime/email/accounts/{Uri.EscapeDataString(accountId)}", cancellationToken);

    public Task<EmailAccountRuntimeRecord> GetEmailAccountForAgentAsync(string agentId, string accountId, CancellationToken cancellationToken) =>
        GetAsync<EmailAccountRuntimeRecord>($"/api/settings/runtime/agents/{Uri.EscapeDataString(agentId)}/email/accounts/{Uri.EscapeDataString(accountId)}", cancellationToken);

    public Task<IReadOnlyList<EmailAccountRuntimeRecord>> ListEmailAccountsAsync(CancellationToken cancellationToken) =>
        GetAsync<IReadOnlyList<EmailAccountRuntimeRecord>>("/api/settings/runtime/email/accounts", cancellationToken);

    public Task<TelegramAgentRuntimeBindingRecord> GetTelegramAgentAsync(string agentId, CancellationToken cancellationToken) =>
        GetAsync<TelegramAgentRuntimeBindingRecord>($"/api/settings/runtime/agents/{Uri.EscapeDataString(agentId)}/channels/telegram", cancellationToken);

    public Task<TelegramChannelRuntimeRecord> GetTelegramChannelAsync(string channelId, CancellationToken cancellationToken) =>
        GetAsync<TelegramChannelRuntimeRecord>($"/api/settings/runtime/channels/telegram/{Uri.EscapeDataString(channelId)}", cancellationToken);

    public async Task AdvanceEmailAccountAsync(string accountId, uint uid, CancellationToken cancellationToken)
    {
        var baseUrl = ResolveBaseUrl();
        var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        using var response = await client.PostAsync(
            $"{baseUrl}/api/settings/runtime/email/accounts/{Uri.EscapeDataString(accountId)}/advance?uid={uid}",
            content: null,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw EgressFailures.Availability(
                "settings_runtime_advance_failed",
                "The email polling cursor could not be advanced.",
                statusCode: (int)response.StatusCode);
        }
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        var baseUrl = ResolveBaseUrl();

        var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        HttpResponseMessage response;
        try
        {
            response = await client.GetAsync($"{baseUrl}{path}", cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw EgressFailures.Availability(
                "settings_runtime_timeout",
                "The Settings runtime configuration request timed out.",
                ex);
        }
        catch (HttpRequestException ex)
        {
            throw EgressFailures.Availability(
                "settings_runtime_unavailable",
                "The Settings runtime configuration could not be loaded.",
                ex);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw EgressFailures.Configuration(
                    "runtime_configuration_missing",
                    "The required runtime configuration is not available.",
                    (int)response.StatusCode);
            }
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw EgressFailures.Policy(
                        "settings_runtime_access_denied",
                        "The Settings runtime configuration request was denied.",
                        statusCode: (int)response.StatusCode);
                }
                if (!EgressFailures.IsAvailabilityStatus(response.StatusCode))
                {
                    throw EgressFailures.Configuration(
                        "settings_runtime_rejected",
                        "The Settings runtime configuration was rejected.",
                        (int)response.StatusCode);
                }

                throw EgressFailures.Availability(
                    "settings_runtime_unavailable",
                    "The Settings runtime configuration could not be loaded.",
                    statusCode: (int)response.StatusCode);
            }

            try
            {
                return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                    ?? throw EgressFailures.Response(
                        "settings_runtime_empty",
                        "The Settings runtime configuration response was empty.");
            }
            catch (JsonException ex)
            {
                throw EgressFailures.Response(
                    "settings_runtime_malformed",
                    "The Settings runtime configuration response was malformed.",
                    exception: ex);
            }
        }
    }

    private string ResolveBaseUrl()
    {
        var baseUrl = configuration["OpenParrot:SettingsBaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw EgressFailures.Configuration(
                "settings_endpoint_missing",
                "The Settings runtime endpoint is not configured.");
        }

        return baseUrl.TrimEnd('/');
    }
}
