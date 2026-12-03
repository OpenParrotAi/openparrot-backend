using OpenParrot.Settings.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the web search configuration routes:
/// <list type="bullet">
///   <item><c>GET /api/settings/search</c></item>
///   <item><c>PUT /api/settings/search</c></item>
///   <item><c>GET /api/settings/runtime/search</c></item>
///   <item><c>GET /api/settings/runtime/search/connection</c></item>
/// </list>
/// </summary>
internal sealed class SearchEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/search", async (
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await store.GetWebSearchSettingsAsync(cancellationToken));
        })
        .RequireSettingsCapability(OpenParrotCapabilities.SearchSettingsRead, adminOnly: true)
        .WithName("app.GetSearch")
        .WithOpenParrot(m =>
        {
            m.Summary = "List search";
            m.Tags = new List<string> { "search" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SearchSettingsRead);
        });

        routes.MapPut("/api/settings/search", async (
            WebSearchSettingsUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await store.UpsertWebSearchSettingsAsync(request, cancellationToken));
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.SearchSettingsWrite, adminOnly: true)
        .WithName("app.PutSearch")
        .WithOpenParrot(m =>
        {
            m.Summary = "List search";
            m.Tags = new List<string> { "search" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SearchSettingsWrite);
        });

        routes.MapGet("/api/settings/runtime/search", async (
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await store.GetWebSearchRuntimeSettingsAsync(cancellationToken));
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.SearchRuntimeRead,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.GetRuntimeSearch")
        .WithOpenParrot(m =>
        {
            m.Summary = "List runtime search";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SearchRuntimeRead);
        });

        routes.MapGet("/api/settings/runtime/search/connection", async (
            HttpContext httpContext,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(httpContext))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return Results.Ok(await store.GetWebSearchRuntimeConnectionAsync(cancellationToken));
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.SearchRuntimeUse,
            allowedInternalServices: [OpenParrotServicePrincipals.Egress])
        .WithName("app.GetRuntimeSearchConnection")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get atomic built-in search connection configuration";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SearchRuntimeUse);
            m.Internal = true;
        });
    }
}
