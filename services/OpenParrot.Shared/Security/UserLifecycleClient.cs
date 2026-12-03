using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;

namespace OpenParrot.Shared.Security;

public sealed record UserLifecycleResponse(bool Active);

public interface IUserLifecycleClient
{
    Task<bool> IsActiveAsync(string userId, CancellationToken ct);
}

public sealed class UserLifecycleClient(IHttpClientFactory clients, IConfiguration config) : IUserLifecycleClient
{
    public async Task<bool> IsActiveAsync(string userId, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var response = await clients.CreateClient(OpenParrotSecurity.InternalClientName).GetAsync(
            $"{OpenParrotSecurity.ResolveIdentityBaseUrl(config)}/api/identity/internal/user-lifecycle/{Uri.EscapeDataString(userId)}", timeout.Token);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<UserLifecycleResponse>(cancellationToken: timeout.Token))?.Active == true;
    }
}
