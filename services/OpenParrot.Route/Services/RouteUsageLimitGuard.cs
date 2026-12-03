using System.Net.Http.Json;
using OpenParrot.Route.Services.Tools.Infrastructure;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services;

public sealed class RouteUsageLimitGuard(IHttpClientFactory httpClientFactory, IConfiguration config)
{
    public async Task<UserUsageLimitStatus> GetStatusAsync(string userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidOperationException("userId is required to evaluate usage limits.");
        }

        var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        var sessionBaseUrl = (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/');
        using var response = await client.GetAsync(
            $"{sessionBaseUrl}/api/usage-limits/users/{Uri.EscapeDataString(userId)}",
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var details = await HttpFailureSanitizer.DescribeAsync(response, cancellationToken);
            throw new InvalidOperationException($"Usage-limit status lookup failed: {details}");
        }

        return await response.Content.ReadFromJsonAsync<UserUsageLimitStatus>(JsonOptionsSource.Web, cancellationToken)
            ?? throw new InvalidOperationException("Usage-limit status lookup returned an empty response.");
    }

    public async Task EnsureNotExceededAsync(AgentRequest request, CancellationToken cancellationToken)
    {
        await EnsureNotExceededAsync(request.UserId, cancellationToken);
    }

    public async Task EnsureNotExceededAsync(string userId, CancellationToken cancellationToken)
    {
        var status = await GetStatusAsync(userId, cancellationToken);
        if (status.State == UserUsageLimitState.Exceeded)
        {
            throw new UsageLimitExceededException(status);
        }
    }
}
