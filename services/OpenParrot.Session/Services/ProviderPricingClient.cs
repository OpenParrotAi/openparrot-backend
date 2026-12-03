using System.Net.Http.Json;
using System.Text.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Session.Services;

/// <summary>Fetches one current pricing snapshot per statistics request, without changing usage.</summary>
public sealed class ProviderPricingClient(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    ILogger<ProviderPricingClient> logger)
{
    public async Task<IReadOnlyList<ProviderPricingSnapshot>> GetAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var baseUrl = (configuration["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5080").TrimEnd('/');
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            return await client.GetFromJsonAsync<ProviderPricingSnapshot[]>(
                $"{baseUrl}/api/settings/runtime/provider-pricing", timeout.Token) ?? [];
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Statistics pricing request timed out; missing costs remain unavailable.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            // Do not log response bodies or internal authentication details.
            logger.LogWarning("Statistics pricing request failed ({FailureType}); missing costs remain unavailable.", ex.GetType().Name);
        }

        return [];
    }
}
