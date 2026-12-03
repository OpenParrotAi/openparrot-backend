using OpenParrot.Settings.Services.Helpers;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the internal-mTLS-only runtime provider routes:
/// <list type="bullet">
///   <item><c>GET /api/settings/runtime/providers/{provider}</c></item>
///   <item><c>GET /api/settings/runtime/providers/{provider}/connection</c></item>
/// </list>
/// Only Egress can obtain the atomic connection record containing credentials.
/// </summary>
internal sealed class RuntimeProviderEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/runtime/provider-pricing", async (
            HttpContext httpContext,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(httpContext))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(await store.ListProviderPricingAsync(cancellationToken));
        })
        .Produces<IReadOnlyList<ProviderPricingSnapshot>>()
        .RequireSettingsCapability(
            OpenParrotCapabilities.ProviderPricingRead,
            allowedInternalServices: [OpenParrotServicePrincipals.Session])
        .WithName("GetRuntimeProviderPricing")
        .WithOpenParrot(m =>
        {
            m.Summary = "Read stored model prices for statistics-only estimates";
            m.Tags = ["runtime", "internal"];
            m.RequiredScopes.Add(OpenParrotCapabilities.ProviderPricingRead);
            m.Internal = true;
        });

        routes.MapGet("/api/settings/runtime/providers/{provider}", async (
            string provider,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return ProviderParsingHelpers.TryParseProvider(provider, out var parsedProvider)
                    ? Results.Ok(await store.GetProviderRuntimeSettingsAsync(parsedProvider, cancellationToken))
                    : Results.BadRequest(new { error = $"Unknown provider '{provider}'." });
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.ProviderRuntimeRead,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.GetRuntimeProvidersBy_provider")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get runtime providers provider";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ProviderRuntimeRead);
        });

        routes.MapGet("/api/settings/runtime/providers/{provider}/connection", async (
            HttpContext httpContext,
            string provider,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(httpContext))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                return ProviderParsingHelpers.TryParseProvider(provider, out var parsedProvider)
                    ? Results.Ok(await store.GetProviderRuntimeConnectionAsync(parsedProvider, cancellationToken))
                    : Results.BadRequest(new { error = $"Unknown provider '{provider}'." });
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.ProviderRuntimeUse,
            allowedInternalServices: [OpenParrotServicePrincipals.Egress])
        .WithName("app.GetRuntimeProvidersBy_providerConnection")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get atomic provider connection configuration";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ProviderRuntimeUse);
            m.Internal = true;
        });
    }
}
