using System.Net.Http.Json;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services.Helpers;

/// <summary>
/// Generic Session-service GET forwarder used by the run-proxy
/// endpoints. Maps upstream transport failures and non-success responses
/// to a <c>502 Bad Gateway</c> so callers can distinguish "Session
/// unreachable" from a normal 404.
/// </summary>
internal static class RouteForwardingHelpers
{
    public static async Task<IResult> ForwardSessionGetAsync<T>(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        string url,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);

            var response = await client.GetAsync(url, cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return Results.NotFound();
            }

            if (!response.IsSuccessStatusCode)
            {
                var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
                return Results.Problem(
                    detail: $"Session request failed: {details}",
                    statusCode: StatusCodes.Status502BadGateway,
                    title: "Session request failed");
            }

            var payload = await response.Content.ReadFromJsonAsync<T>(RouteJsonOptions.CreateRouteJsonOptions(), cancellationToken);
            if (payload is null)
            {
                return Results.Problem(
                    detail: "Session returned an empty response.",
                    statusCode: StatusCodes.Status502BadGateway,
                    title: "Session response was empty");
            }

            return Results.Ok(payload);
        }
        catch (Exception ex)
        {
            return Results.Problem(
                detail: ex.Message,
                statusCode: StatusCodes.Status502BadGateway,
                title: "Session request failed");
        }
    }
}
