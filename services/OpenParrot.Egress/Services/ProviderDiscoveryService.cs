using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using OpenParrot.Egress.Llm;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;

namespace OpenParrot.Egress.Services;

public sealed class ProviderDiscoveryService(
    IOutboundHttpClientFactory clients,
    IConfiguration configuration,
    EgressPolicyOptions policy)
{
    public async Task<IReadOnlyList<EgressDiscoveredProviderModel>> DiscoverAsync(
        EgressProviderDiscoveryRequest request,
        CancellationToken cancellationToken)
    {
        var effectiveBaseUrl = ValidateProviderTarget(
            request.Provider,
            request.BaseUrl,
            request.ApiKey,
            configuration);

        if (!ProviderOriginPolicy.SupportsOptionalCredentials(request.Provider)
            && string.IsNullOrWhiteSpace(request.ApiKey))
        {
            return FallbackModels(request.Provider);
        }

        var target = new Uri(ResolveModelsUrl(request.Provider, effectiveBaseUrl), UriKind.Absolute);
        var origin = ProviderOriginPolicy.GetCanonicalOrigin(effectiveBaseUrl);
        if (!string.Equals(ProviderOriginPolicy.GetCanonicalOrigin(target.ToString()), origin, StringComparison.Ordinal))
        {
            throw EgressFailures.Policy(
                "provider_origin_escape",
                "The provider discovery request attempted to leave its approved origin.");
        }

        var allowSpecial = AllowsSpecialProviderAddress(
            request.Provider,
            origin,
            request.ApiKey,
            configuration);
        using var client = clients.Create(
            target,
            allowSpecial,
            TimeSpan.FromSeconds(30),
            policy.DiscoveryBodyBytes,
            useProviderCaBundle: true);
        using var httpRequest = BuildRequest(request.Provider, request.ApiKey, target);

        try
        {
            using var response = await client.SendAsync(
                httpRequest,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw EgressFailures.Response(
                    "provider_discovery_rejected",
                    "The provider rejected model discovery.",
                    (int)response.StatusCode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var parsed = ParseModelCatalog(request.Provider, document.RootElement);
            return parsed.Count == 0 ? FallbackModels(request.Provider) : parsed;
        }
        catch (EgressOperationException)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw EgressFailures.Availability(
                "provider_discovery_timeout",
                "Provider model discovery timed out.",
                ex);
        }
        catch (JsonException ex)
        {
            throw EgressFailures.Response(
                "provider_discovery_malformed",
                "The provider returned a malformed model catalog.",
                exception: ex);
        }
        catch (UpstreamResponseLimitException ex)
        {
            var statusCode = ex.StatusCode ?? HttpStatusCode.OK;
            if (EgressFailures.IsAvailabilityStatus(statusCode))
            {
                throw EgressFailures.Availability(
                    "provider_discovery_unavailable",
                    "Provider model discovery is temporarily unavailable.",
                    ex,
                    (int)statusCode);
            }
            if (!statusCode.IsSuccessStatusCode())
            {
                throw EgressFailures.Response(
                    "provider_discovery_rejected",
                    "The provider rejected model discovery.",
                    (int)statusCode,
                    ex);
            }

            throw EgressFailures.Response(
                "provider_discovery_response_too_large",
                "The provider returned a model catalog that exceeded the permitted size.",
                (int)statusCode,
                ex);
        }
        catch (ProviderOriginPolicyException ex)
        {
            throw EgressFailures.Policy(
                "provider_destination_denied",
                "The provider destination was denied by outbound policy.",
                ex);
        }
        catch (Exception ex) when (EgressFailures.ContainsProviderOriginPolicyException(ex))
        {
            throw EgressFailures.Policy(
                "provider_destination_denied",
                "The provider destination was denied by outbound policy.",
                ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw EgressFailures.Availability(
                "provider_discovery_unavailable",
                "Provider model discovery could not reach an approved destination.",
                ex);
        }
    }

    public static string ValidateProviderTarget(
        LlmProviderKind provider,
        string? configuredBaseUrl,
        string? apiKey,
        IConfiguration configuration)
    {
        try
        {
            var effective = ProviderOriginPolicy.ResolveEffectiveBaseUrl(provider, configuredBaseUrl, configuration);
            if (!ProviderOriginPolicy.IsProviderOriginApproved(provider, configuredBaseUrl, configuration))
            {
                throw new ProviderOriginPolicyException(
                    $"Provider origin '{ProviderOriginPolicy.GetCanonicalOrigin(effective)}' is not in the administrator allowlist '{ProviderOriginPolicy.AllowedOriginsConfigurationKey}'.");
            }

            ProviderOriginPolicy.EnsureCredentialTransport(
                provider,
                effective,
                !string.IsNullOrWhiteSpace(apiKey),
                configuration);
            return effective;
        }
        catch (ProviderOriginPolicyException ex)
        {
            throw EgressFailures.Policy(
                "provider_origin_denied",
                "The provider destination or credential transport was denied by outbound policy.",
                ex);
        }
    }

    internal static bool AllowsSpecialProviderAddress(
        LlmProviderKind provider,
        string canonicalOrigin,
        string? apiKey,
        IConfiguration configuration)
    {
        var explicitlyAllowed = ProviderOriginPolicy.ReadAllowedOrigins(configuration).Contains(canonicalOrigin);
        var defaultOrigin = ProviderOriginPolicy.GetCanonicalOrigin(
            ProviderOriginPolicy.GetBuiltInDefaultBaseUrl(provider));
        return explicitlyAllowed
            || (ProviderOriginPolicy.SupportsOptionalCredentials(provider)
                && string.IsNullOrWhiteSpace(apiKey)
                && string.Equals(canonicalOrigin, defaultOrigin, StringComparison.Ordinal));
    }

    private static HttpRequestMessage BuildRequest(
        LlmProviderKind provider,
        string? apiKey,
        Uri target)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, target);
        switch (provider)
        {
            case LlmProviderKind.OpenAI:
            case LlmProviderKind.OpenRouter:
            case LlmProviderKind.LMStudio:
            case LlmProviderKind.Ollama:
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }
                break;
            case LlmProviderKind.Claude:
                request.Headers.Add("x-api-key", apiKey);
                request.Headers.Add("anthropic-version", "2023-06-01");
                break;
            case LlmProviderKind.Gemini:
                request.Headers.Add("x-goog-api-key", apiKey);
                break;
        }
        return request;
    }

    private static string ResolveModelsUrl(LlmProviderKind provider, string baseUrl) => provider switch
    {
        LlmProviderKind.OpenAI => ReplaceSuffix(baseUrl, "/chat/completions", "/models"),
        LlmProviderKind.Claude => ReplaceSuffix(baseUrl, "/messages", "/models"),
        LlmProviderKind.Gemini => ReplaceGeminiModelsUrl(baseUrl),
        LlmProviderKind.LMStudio => LocalProviderEndpointResolver.ResolveLmStudioModels(baseUrl),
        LlmProviderKind.Ollama => LocalProviderEndpointResolver.ResolveOllamaModels(baseUrl),
        LlmProviderKind.OpenRouter => ReplaceSuffix(baseUrl, "/chat/completions", "/models"),
        _ => baseUrl
    };

    private static string ReplaceSuffix(string url, string suffix, string replacement)
    {
        var trimmed = url.TrimEnd('/');
        return trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? string.Concat(trimmed.AsSpan(0, trimmed.Length - suffix.Length), replacement)
            : $"{trimmed}{replacement}";
    }

    private static string ReplaceGeminiModelsUrl(string url)
    {
        var trimmed = url.TrimEnd('/');
        var markerIndex = trimmed.IndexOf("/models/", StringComparison.OrdinalIgnoreCase);
        if (markerIndex >= 0)
        {
            return $"{trimmed[..markerIndex]}/models";
        }
        return trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"{trimmed}/models";
    }

    private static IReadOnlyList<EgressDiscoveredProviderModel> ParseModelCatalog(
        LlmProviderKind provider,
        JsonElement root)
    {
        var values = provider switch
        {
            LlmProviderKind.OpenAI or LlmProviderKind.Claude or LlmProviderKind.LMStudio => ReadModels(root, "data", "id"),
            LlmProviderKind.OpenRouter => ReadOpenRouterModels(root),
            LlmProviderKind.Gemini => ReadGeminiModels(root),
            LlmProviderKind.Ollama => ReadModels(root, "models", "name"),
            _ => []
        };
        return values
            .Where(value => !string.IsNullOrWhiteSpace(value.Name))
            .GroupBy(value => value.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(value => value.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<EgressDiscoveredProviderModel> ReadModels(
        JsonElement root,
        string collectionProperty,
        string valueProperty)
    {
        if (!root.TryGetProperty(collectionProperty, out var collection)
            || collection.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        return collection.EnumerateArray()
            .Select(item => item.TryGetProperty(valueProperty, out var value) ? value.GetString() : null)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => new EgressDiscoveredProviderModel(value!, null, null))
            .ToArray();
    }

    private static IReadOnlyList<EgressDiscoveredProviderModel> ReadGeminiModels(JsonElement root) =>
        ReadModels(root, "models", "name")
            .Select(value => value.Name.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                ? value with { Name = value.Name[7..] }
                : value)
            .ToArray();

    private static IReadOnlyList<EgressDiscoveredProviderModel> ReadOpenRouterModels(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var collection)
            || collection.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        return collection.EnumerateArray()
            .Select(item =>
            {
                var name = item.TryGetProperty("id", out var id) ? id.GetString() : null;
                if (string.IsNullOrWhiteSpace(name))
                {
                    return null;
                }
                decimal? input = null;
                decimal? output = null;
                if (item.TryGetProperty("pricing", out var pricing) && pricing.ValueKind == JsonValueKind.Object)
                {
                    input = TryParseOpenRouterPricePerMillion(pricing, "prompt");
                    output = TryParseOpenRouterPricePerMillion(pricing, "completion");
                }
                // OpenRouter defines prompt/completion prices in USD per token.
                return new EgressDiscoveredProviderModel(name.Trim(), input, output) { CurrencyCode = "USD" };
            })
            .Where(model => model is not null)
            .Cast<EgressDiscoveredProviderModel>()
            .ToArray();
    }

    private static decimal? TryParseOpenRouterPricePerMillion(JsonElement pricing, string propertyName)
    {
        if (!pricing.TryGetProperty(propertyName, out var property))
        {
            return null;
        }
        decimal? value = property.ValueKind switch
        {
            JsonValueKind.Number when property.TryGetDecimal(out var numeric) => numeric,
            JsonValueKind.String when decimal.TryParse(
                property.GetString(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => null
        };
        return !value.HasValue || value.Value < 0
            ? null
            : decimal.Round(value.Value * 1_000_000m, 6, MidpointRounding.AwayFromZero);
    }

    private static IReadOnlyList<EgressDiscoveredProviderModel> FallbackModels(LlmProviderKind provider) =>
        LlmProviderCatalog.GetModels(provider)
            .Select(name => new EgressDiscoveredProviderModel(name, null, null))
            .ToArray();
}
