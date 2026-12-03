using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;

namespace OpenParrot.Settings.Services;

/// <summary>
/// Admits provider origins locally and delegates all outbound discovery to the
/// purpose-scoped Egress service. Settings never opens a provider connection.
/// </summary>
public sealed class ProviderModelDiscoveryService(
    IHttpClientFactory httpClientFactory,
    ILogger<ProviderModelDiscoveryService> logger,
    IConfiguration config)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public sealed record DiscoveredProviderModel(
        string Name,
        decimal? InputPricePerMillionTokens,
        decimal? OutputPricePerMillionTokens)
    {
        public string CurrencyCode { get; init; } = "USD";
    }

    public async Task<IReadOnlyList<string>> DiscoverModelsAsync(
        LlmProviderKind provider,
        string? apiKey,
        string? configuredBaseUrl,
        CancellationToken cancellationToken)
    {
        var catalog = await DiscoverModelCatalogAsync(provider, apiKey, configuredBaseUrl, cancellationToken);
        return catalog.Select(model => model.Name).ToArray();
    }

    public async Task<IReadOnlyList<DiscoveredProviderModel>> DiscoverModelCatalogAsync(
        LlmProviderKind provider,
        string? apiKey,
        string? configuredBaseUrl,
        CancellationToken cancellationToken)
    {
        EnsureBaseUrlAllowed(provider, configuredBaseUrl);
        var egressBaseUrl = config["OpenParrot:EgressBaseUrl"];
        if (string.IsNullOrWhiteSpace(egressBaseUrl))
        {
            throw new SettingsValidationException("Provider model discovery is unavailable because the outbound broker is not configured.");
        }

        try
        {
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            using var response = await client.PostAsJsonAsync(
                $"{egressBaseUrl.TrimEnd('/')}/api/egress/providers/discovery",
                new EgressProviderDiscoveryRequest(provider, apiKey, configuredBaseUrl),
                JsonOptions,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new SettingsValidationException($"Could not load models for provider '{provider}'.");
            }

            var result = await response.Content.ReadFromJsonAsync<EgressProviderDiscoveryResponse>(JsonOptions, cancellationToken);
            if (result?.Failure is { } failure)
            {
                throw new SettingsValidationException(failure.Message);
            }
            if (result is null)
            {
                throw new SettingsValidationException($"Could not load models for provider '{provider}'.");
            }

            return result.Models
                .Select(model => new DiscoveredProviderModel(
                    model.Name,
                    model.InputPricePerMillionTokens,
                    model.OutputPricePerMillionTokens) { CurrencyCode = model.CurrencyCode })
                .ToArray();
        }
        catch (SettingsValidationException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            logger.LogWarning("Provider model discovery through Egress failed for {Provider}.", provider);
            throw new SettingsValidationException($"Could not load models for provider '{provider}'.");
        }
    }

    internal static bool OriginsMatch(
        LlmProviderKind provider,
        string? leftBaseUrl,
        string? rightBaseUrl) =>
        ProviderOriginPolicy.OriginsMatch(provider, leftBaseUrl, rightBaseUrl);

    internal void EnsureBaseUrlAllowed(LlmProviderKind provider, string? configuredBaseUrl)
    {
        try
        {
            if (!ProviderOriginPolicy.IsProviderOriginApproved(provider, configuredBaseUrl, config))
            {
                var effective = ProviderOriginPolicy.ResolveEffectiveBaseUrl(provider, configuredBaseUrl, config);
                throw new SettingsValidationException(
                    $"Provider origin '{ProviderOriginPolicy.GetCanonicalOrigin(effective)}' is not in the administrator allowlist '{ProviderOriginPolicy.AllowedOriginsConfigurationKey}'.");
            }
        }
        catch (ProviderOriginPolicyException ex)
        {
            throw new SettingsValidationException(ex.Message);
        }
    }
}
