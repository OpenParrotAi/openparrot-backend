using System.Net;
using OpenParrot.Shared.Security;

namespace OpenParrot.Workspace.Services;

internal sealed class SessionRunAuthorityClient(IConfiguration configuration, IHttpClientFactory clients)
{
    public async Task<bool> VerifyAsync(string runId, string userId, string agentId, CancellationToken cancellationToken)
    {
        var baseUrl = configuration["OpenParrot:SessionBaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException("OpenParrot:SessionBaseUrl is required.");
        }
        using var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
        var path = $"/api/internal/run-authority/{Uri.EscapeDataString(runId)}" +
                   $"?userId={Uri.EscapeDataString(userId)}&agentId={Uri.EscapeDataString(agentId)}";
        using var response = await client.GetAsync($"{baseUrl.TrimEnd('/')}{path}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }
}
