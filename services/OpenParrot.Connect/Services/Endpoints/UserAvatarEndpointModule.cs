using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the <c>/api/users/me/avatar</c> route. Thin reverse-proxy to the
/// Identity service's avatar endpoint for the authenticated user.
/// </summary>
internal sealed class UserAvatarEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/users/me/avatar", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.UserProfileRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Get,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users/{Uri.EscapeDataString(userId)}/avatar",
                forwardBody: false,
                requireInternalKey: true,
                ct: cancellationToken);
        })
        .WithName("GetOwnUserAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "List me avatar";
            m.Tags = new List<string>
            {
                "me",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.UserProfileRead);
        });

        routes.MapPut("/api/users/me/avatar", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.UserProfileWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Put,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users/{Uri.EscapeDataString(userId)}/avatar",
                forwardBody: true,
                requireInternalKey: true,
                ct: cancellationToken);
        })
        .WithName("UpsertOwnUserAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "Upload own avatar";
            m.Tags = new List<string> { "me" };
            m.RequiredScopes.Add(OpenParrotCapabilities.UserProfileWrite);
        });

        routes.MapDelete("/api/users/me/avatar", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.UserProfileWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(httpContext);
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return await ProxyHelpers.ProxyAsync(
                httpContext,
                httpClientFactory,
                config,
                HttpMethod.Delete,
                $"{UrlHelpers.ResolveIdentityBaseUrl(config)}/api/identity/users/{Uri.EscapeDataString(userId)}/avatar",
                forwardBody: false,
                requireInternalKey: true,
                ct: cancellationToken);
        })
        .WithName("DeleteOwnUserAvatar")
        .WithOpenParrot(m =>
        {
            m.Summary = "Delete own avatar";
            m.Tags = new List<string> { "me" };
            m.RequiredScopes.Add(OpenParrotCapabilities.UserProfileWrite);
        });
    }
}
