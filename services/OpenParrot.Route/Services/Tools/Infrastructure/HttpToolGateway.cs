using System.Net.Http.Json;
using System.Text.Json;

namespace OpenParrot.Route.Services.Tools.Infrastructure;

/// <summary>
/// Centralised wrapper for outbound HTTP requests made by built-in tools.
/// Replaces the 24-times-duplicated
/// <c>if (!response.IsSuccessStatusCode) { var details = await HttpFailureSanitizer.DescribeAsync(...); throw new InvalidOperationException(...); }</c>
/// block. Failures throw with a sanitized message; the original response is disposed.
/// </summary>
public sealed class HttpToolGateway
{
    private readonly IHttpClientFactory _httpClientFactory;

    public HttpToolGateway(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>Creates a named "internal" HTTP client (the one used for cross-service calls).</summary>
    public HttpClient CreateInternalClient() =>
        _httpClientFactory.CreateClient(OpenParrot.Shared.Security.OpenParrotSecurity.InternalClientName);

    /// <summary>Sends a request and validates the status code, throwing on non-success.</summary>
    public async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        string operationLabel,
        CancellationToken cancellationToken)
    {
        using var client = CreateInternalClient();
        var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"{operationLabel} failed: {details}");
        }

        return response;
    }

    /// <summary>Sends a request, validates the status code, and deserialises the JSON body.</summary>
    public async Task<T> SendForJsonAsync<T>(
        HttpRequestMessage request,
        string operationLabel,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(request, operationLabel, cancellationToken);
        var payload = await response.Content.ReadFromJsonAsync<T>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException($"{operationLabel} response was empty.");
        return payload;
    }

    /// <summary>Sends a request and returns a success-only response, throwing with the raw body when not 2xx.</summary>
    public async Task<HttpResponseMessage> SendExpectingSuccessAsync(
        HttpRequestMessage request,
        string operationLabel,
        CancellationToken cancellationToken)
    {
        using var client = CreateInternalClient();
        var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"{operationLabel} failed: {details}");
        }

        return response;
    }
}
