using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Llm;

public sealed class RouteEgressClient(
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory)
{
    public const string HttpClientName = "OpenParrot.Route.Egress";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<LlmTurnResult> CompleteAsync(
        LlmTurnRequest turn,
        CancellationToken cancellationToken)
    {
        var response = await PostAsync<EgressProviderCompletionRequest, EgressProviderCompletionResponse>(
            "/api/egress/providers/complete",
            new EgressProviderCompletionRequest(turn),
            cancellationToken);
        if (response.Result is { } result && response.Failure is null)
        {
            return result;
        }

        throw ToProviderException(
            turn.Provider,
            turn.Model,
            response.Failure ?? new EgressFailure(
                "provider_response_empty",
                EgressFailureKind.Response,
                "The outbound broker returned an empty provider response."));
    }

    public Task<EgressWebFetchResponse> FetchAsync(
        EgressWebFetchRequest request,
        CancellationToken cancellationToken) =>
        PostAsync<EgressWebFetchRequest, EgressWebFetchResponse>(
            "/api/egress/web/fetch",
            request,
            cancellationToken);

    public Task<EgressWebSearchResponse> SearchAsync(
        EgressWebSearchRequest request,
        CancellationToken cancellationToken) =>
        PostAsync<EgressWebSearchRequest, EgressWebSearchResponse>(
            "/api/egress/search",
            request,
            cancellationToken);

    public Task<McpCallResponse> CallMcpAsync(McpCallRequest request, CancellationToken ct) =>
        PostAsync<McpCallRequest, McpCallResponse>("/api/egress/mcp/call", request, ct);

    private async Task<TResponse> PostAsync<TRequest, TResponse>(
        string path,
        TRequest request,
        CancellationToken cancellationToken)
    {
        var baseUrl = configuration["OpenParrot:EgressBaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new HttpRequestException("The outbound broker is not configured.");
        }

        var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.PostAsJsonAsync(
            $"{baseUrl.TrimEnd('/')}{path}",
            request,
            JsonOptions,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                "The outbound broker rejected the internal request.",
                inner: null,
                response.StatusCode);
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<TResponse>(JsonOptions, cancellationToken)
                ?? throw new HttpRequestException("The outbound broker returned an empty response.");
        }
        catch (JsonException ex)
        {
            throw new HttpRequestException("The outbound broker returned a malformed response.", ex);
        }
    }

    private static LlmProviderCallException ToProviderException(
        LlmProviderKind provider,
        string model,
        EgressFailure failure)
    {
        var kind = failure.Kind switch
        {
            EgressFailureKind.Availability => LlmProviderFailureKind.Availability,
            EgressFailureKind.Configuration => LlmProviderFailureKind.Configuration,
            EgressFailureKind.Request or EgressFailureKind.Policy => LlmProviderFailureKind.Request,
            _ => LlmProviderFailureKind.Response
        };
        HttpStatusCode? statusCode = failure.StatusCode is >= 100 and <= 599
            ? (HttpStatusCode)failure.StatusCode.Value
            : null;
        return new LlmProviderCallException(
            provider,
            model,
            kind,
            failure.Message,
            statusCode);
    }
}

internal static class RouteEgressHttpClientRegistration
{
    public static IHttpClientBuilder AddRouteEgressHttpClient(this IServiceCollection services) =>
        services.AddHttpClient(RouteEgressClient.HttpClientName, client =>
            {
                // Provider completion is bounded inside Egress by the configured
                // provider timeout (up to one hour). Keep the control-plane hop
                // from preempting that budget with HttpClient's 100-second default;
                // allow one minute for mesh overhead, with an explicit final deadline.
                client.Timeout = TimeSpan.FromSeconds(3660);
            })
            .ConfigurePrimaryHttpMessageHandler(serviceProvider =>
                OpenParrotInternalMeshTls.CreatePrimaryHandler(
                    serviceProvider.GetRequiredService<IConfiguration>()))
            .AddHttpMessageHandler<InternalServiceAuthorizationHandler>();
}

public sealed class EgressProviderClient(
    LlmProviderKind provider,
    RouteEgressClient egress) : ILlmProviderClient
{
    public LlmProviderKind Provider { get; } = provider;

    public Task<LlmTurnResult> CompleteTurnAsync(
        LlmTurnRequest request,
        CancellationToken cancellationToken) =>
        egress.CompleteAsync(request with { Provider = Provider }, cancellationToken);
}
