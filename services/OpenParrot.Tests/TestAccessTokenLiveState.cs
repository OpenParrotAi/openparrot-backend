using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenParrot.Connect.Services;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Tests;

internal sealed class TestAccessTokenLiveStateClient : IAccessTokenLiveStateClient
{
    public Task<AccessTokenIntrospectionResponse?> IntrospectAsync(
        AccessTokenIntrospectionRequest request,
        CancellationToken cancellationToken) =>
        Task.FromResult<AccessTokenIntrospectionResponse?>(new(true, "active"));
}

internal static class TestAccessTokenLiveState
{
    public static void Add(IServiceCollection services)
    {
        services.RemoveAll<IAccessTokenLiveStateClient>();
        services.AddSingleton<IAccessTokenLiveStateClient, TestAccessTokenLiveStateClient>();
    }
}
