using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed class UserUsageLimitEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/users/me/usage-limit", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeSessionsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind != OpenParrotPrincipalKind.User || string.IsNullOrWhiteSpace(principal.UserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var url = $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/usage-limits/users/{Uri.EscapeDataString(principal.UserId)}";
            return await ForwardingHelpers.ForwardSessionGetAsync<UserUsageLimitStatus>(
                httpClientFactory,
                config,
                url,
                cancellationToken);
        })
        .WithName("GetCurrentUserUsageLimit")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get current user usage limit";
            m.Tags = new List<string> { "users", "usage-limits" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });
    }
}
