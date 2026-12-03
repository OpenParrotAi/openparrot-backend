using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;

namespace OpenParrot.Egress.Services;

public sealed class WebSearchService(
    ISettingsRuntimeClient settings,
    IOutboundHttpClientFactory clients,
    IConfiguration configuration,
    EgressPolicyOptions policy)
{
    private static readonly Uri GoogleOrigin = new("https://generativelanguage.googleapis.com");
    private static readonly Uri TavilyEndpoint = new("https://api.tavily.com/search");

    public async Task<EgressWebSearchResponse> SearchAsync(
        EgressWebSearchRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.Query))
            {
                throw EgressFailures.Configuration("query_blank", "The search query must not be blank.");
            }

            var runtime = await settings.GetSearchConnectionAsync(cancellationToken);
            return runtime.Provider switch
            {
                WebSearchProviderKind.Google => await SearchGoogleAsync(request, cancellationToken),
                WebSearchProviderKind.Tavily => await SearchTavilyAsync(runtime, request, cancellationToken),
                WebSearchProviderKind.Disabled => throw EgressFailures.Configuration(
                    "web_search_not_configured",
                    "Web search is not configured."),
                _ => throw EgressFailures.Configuration(
                    "web_search_provider_unsupported",
                    "The configured search provider is not handled by the egress broker.")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (EgressOperationException ex)
        {
            return new EgressWebSearchResponse(null, ex.Failure);
        }
        catch (OperationCanceledException)
        {
            return Failure("web_search_timeout", EgressFailureKind.Availability, "The search request timed out.");
        }
        catch (UpstreamResponseLimitException ex)
        {
            var statusCode = ex.StatusCode ?? HttpStatusCode.OK;
            if (EgressFailures.IsAvailabilityStatus(statusCode))
            {
                return Failure(
                    "web_search_unavailable",
                    EgressFailureKind.Availability,
                    "The search provider is temporarily unavailable.",
                    (int)statusCode);
            }
            if (!statusCode.IsSuccessStatusCode())
            {
                return Failure(
                    "web_search_rejected",
                    EgressFailureKind.Response,
                    "The search provider rejected the request.",
                    (int)statusCode);
            }

            return Failure(
                "web_search_response_too_large",
                EgressFailureKind.Response,
                "The search provider returned a response that exceeded the permitted size.",
                (int)statusCode);
        }
        catch (Exception ex) when (EgressFailures.ContainsProviderOriginPolicyException(ex))
        {
            return Failure("web_search_destination_denied", EgressFailureKind.Policy, "The search destination was denied by outbound policy.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            return Failure("web_search_unavailable", EgressFailureKind.Availability, "The search provider could not be reached or returned an invalid response.");
        }
    }

    private async Task<EgressWebSearchResponse> SearchGoogleAsync(
        EgressWebSearchRequest request,
        CancellationToken cancellationToken)
    {
        var providerConnection = await settings.GetProviderConnectionAsync(LlmProviderKind.Gemini, cancellationToken);
        var googleOrigin = ProviderOriginPolicy.GetCanonicalOrigin(GoogleOrigin.ToString());
        var apiKey = IsCredentialBoundToGoogle(providerConnection, googleOrigin)
            ? providerConnection.ApiKey
            : null;
        apiKey ??= configuration["OpenParrot:Tools:GeminiSearch:ApiKey"]
            ?? configuration["GEMINI_API_KEY"];
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw EgressFailures.Configuration(
                "web_search_credentials_missing",
                "Google search credentials are not configured for the fixed Google origin.");
        }

        var model = configuration["OpenParrot:Tools:GeminiSearch:Model"] ?? "gemini-2.0-flash";
        var target = new Uri(GoogleOrigin, $"/v1beta/models/{Uri.EscapeDataString(model)}:generateContent");
        var payload = new
        {
            contents = new[] { new { parts = new[] { new { text = request.Query.Trim() } } } },
            tools = new[] { new { googleSearch = new { } } }
        };

        using var client = clients.Create(
            target,
            allowSpecialAddresses: false,
            TimeSpan.FromSeconds(30),
            policy.DiscoveryBodyBytes);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, target)
        {
            Content = JsonContent.Create(payload)
        };
        httpRequest.Headers.Add("x-goog-api-key", apiKey);
        using var response = await client.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw EgressFailures.Response(
                "web_search_rejected",
                "The Google search provider rejected the request.",
                (int)response.StatusCode);
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var candidate = document.RootElement.TryGetProperty("candidates", out var candidates)
            && candidates.ValueKind == JsonValueKind.Array
            && candidates.GetArrayLength() > 0
                ? candidates[0]
                : default;
        var result = JsonSerializer.Serialize(new
        {
            provider = "google",
            query = request.Query.Trim(),
            model,
            text = ExtractGeminiText(candidate),
            searchQueries = ExtractGeminiStringArray(candidate, "groundingMetadata", "webSearchQueries"),
            sources = ExtractGeminiSources(candidate)
        });
        return new EgressWebSearchResponse(result);
    }

    private static bool IsCredentialBoundToGoogle(
        ProviderRuntimeConnectionRecord connection,
        string googleOrigin)
    {
        if (connection.Provider != LlmProviderKind.Gemini
            || connection.ApiKeyState != ProviderCredentialState.Present
            || string.IsNullOrWhiteSpace(connection.ApiKey)
            || !string.Equals(connection.CredentialOrigin, googleOrigin, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            return string.Equals(
                ProviderOriginPolicy.GetCanonicalOrigin(connection.BaseUrl),
                googleOrigin,
                StringComparison.Ordinal);
        }
        catch (ProviderOriginPolicyException)
        {
            return false;
        }
    }

    private async Task<EgressWebSearchResponse> SearchTavilyAsync(
        WebSearchRuntimeConnectionRecord runtime,
        EgressWebSearchRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(runtime.TavilyApiKey))
        {
            throw EgressFailures.Configuration(
                "web_search_credentials_missing",
                "Tavily search credentials are not configured.");
        }

        var maxResults = request.MaxResults ?? runtime.MaxResults;
        var searchDepth = request.SearchDepth ?? runtime.SearchDepth;
        var includeAnswer = request.IncludeAnswer ?? runtime.IncludeAnswer;
        var payload = new
        {
            query = request.Query.Trim(),
            search_depth = searchDepth,
            max_results = Math.Clamp(maxResults, 1, 20),
            include_answer = includeAnswer,
            include_raw_content = false,
            include_images = false,
            include_usage = true
        };

        using var client = clients.Create(
            TavilyEndpoint,
            allowSpecialAddresses: false,
            TimeSpan.FromSeconds(30),
            policy.DiscoveryBodyBytes);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, TavilyEndpoint)
        {
            Content = JsonContent.Create(payload)
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", runtime.TavilyApiKey);
        using var response = await client.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw EgressFailures.Response(
                "web_search_rejected",
                "The Tavily search provider rejected the request.",
                (int)response.StatusCode);
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var root = document.RootElement;
        var results = root.TryGetProperty("results", out var resultsElement)
            && resultsElement.ValueKind == JsonValueKind.Array
                ? resultsElement.EnumerateArray().Select(result => new
                {
                    title = result.TryGetProperty("title", out var title) ? title.GetString() : null,
                    url = result.TryGetProperty("url", out var url) ? url.GetString() : null,
                    content = result.TryGetProperty("content", out var content) ? content.GetString() : null,
                    score = result.TryGetProperty("score", out var score) && score.TryGetDouble(out var parsedScore)
                        ? parsedScore
                        : (double?)null
                }).ToArray()
                : [];
        JsonElement? usage = root.TryGetProperty("usage", out var usageElement)
            ? usageElement.Clone()
            : null;
        var resultJson = JsonSerializer.Serialize(new
        {
            provider = "tavily",
            query = root.TryGetProperty("query", out var queryElement) ? queryElement.GetString() : request.Query.Trim(),
            answer = root.TryGetProperty("answer", out var answerElement) ? answerElement.GetString() : null,
            responseTime = root.TryGetProperty("response_time", out var responseTime)
                ? ReadJsonScalarAsString(responseTime)
                : null,
            results,
            sources = results.Select(item => new { item.title, item.url })
                .Where(source => !string.IsNullOrWhiteSpace(source.url))
                .ToArray(),
            usage
        });
        return new EgressWebSearchResponse(resultJson);
    }

    private static string ExtractGeminiText(JsonElement candidate)
    {
        if (candidate.ValueKind != JsonValueKind.Object
            || !candidate.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.Object
            || !content.TryGetProperty("parts", out var parts)
            || parts.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }
        var combined = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object
                && part.TryGetProperty("text", out var text)
                && text.ValueKind == JsonValueKind.String)
            {
                combined.Append(text.GetString());
            }
        }
        return combined.ToString();
    }

    private static string[] ExtractGeminiStringArray(
        JsonElement element,
        string propertyName,
        string childPropertyName)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(propertyName, out var container)
            || container.ValueKind != JsonValueKind.Object
            || !container.TryGetProperty(childPropertyName, out var array)
            || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        return array.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToArray();
    }

    private static object[] ExtractGeminiSources(JsonElement candidate)
    {
        if (candidate.ValueKind != JsonValueKind.Object
            || !candidate.TryGetProperty("groundingMetadata", out var grounding)
            || grounding.ValueKind != JsonValueKind.Object
            || !grounding.TryGetProperty("groundingChunks", out var chunks)
            || chunks.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        return chunks.EnumerateArray()
            .Where(chunk => chunk.ValueKind == JsonValueKind.Object
                && chunk.TryGetProperty("web", out var web)
                && web.ValueKind == JsonValueKind.Object)
            .Select(chunk => chunk.GetProperty("web"))
            .Select(web => new
            {
                title = web.TryGetProperty("title", out var title) ? title.GetString() : null,
                url = web.TryGetProperty("uri", out var uri) ? uri.GetString() : null
            })
            .Where(source => !string.IsNullOrWhiteSpace(source.url))
            .Cast<object>()
            .ToArray();
    }

    private static string? ReadJsonScalarAsString(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.GetRawText(),
        JsonValueKind.True => bool.TrueString,
        JsonValueKind.False => bool.FalseString,
        _ => null
    };

    private static EgressWebSearchResponse Failure(
        string code,
        EgressFailureKind kind,
        string message,
        int? statusCode = null) =>
        new(null, new EgressFailure(code, kind, message, statusCode));
}
