using OpenParrot.Settings.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the provider configuration routes:
/// <list type="bullet">
///   <item><c>GET    /api/settings/providers</c></item>
///   <item><c>GET    /api/settings/providers/{provider}</c></item>
///   <item><c>PUT    /api/settings/providers/{provider}</c></item>
///   <item><c>POST   /api/settings/providers/{provider}/refresh-models</c></item>
///   <item><c>DELETE /api/settings/providers/{provider}</c></item>
/// </list>
/// </summary>
internal sealed class ProviderSettingsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/providers", async (
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await store.ListProviderSettingsAsync(cancellationToken));
            }
            catch (SettingsConflictException ex)
            {
                return Results.Conflict(new { code = "provider_currency_changed", error = ex.Message });
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.ProviderSettingsRead, adminOnly: true)
        .WithName("app.GetProviders")
        .WithOpenParrot(m =>
        {
            m.Summary = "List providers";
            m.Tags = new List<string> { "providers" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ProviderSettingsRead);
        });

        routes.MapGet("/api/settings/providers/{provider}", async (
            string provider,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return ProviderParsingHelpers.TryParseProvider(provider, out var parsedProvider)
                    ? Results.Ok(await store.GetProviderSettingsAsync(parsedProvider, cancellationToken))
                    : Results.BadRequest(new { error = $"Unknown provider '{provider}'." });
            }
            catch (SettingsConflictException ex)
            {
                return Results.Conflict(new { code = "provider_currency_changed", error = ex.Message });
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.ProviderSettingsRead, adminOnly: true)
        .WithName("app.GetProvidersBy_provider")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get providers provider";
            m.Tags = new List<string> { "providers" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ProviderSettingsRead);
        });

        routes.MapPut("/api/settings/providers/{provider}", async (
            string provider,
            ProviderSettingsUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return ProviderParsingHelpers.TryParseProvider(provider, out var parsedProvider)
                    ? Results.Ok(await store.UpsertProviderSettingsAsync(parsedProvider, request, cancellationToken))
                    : Results.BadRequest(new { error = $"Unknown provider '{provider}'." });
            }
            catch (SettingsConflictException ex)
            {
                return Results.Conflict(new { code = "provider_currency_changed", error = ex.Message });
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.ProviderSettingsWrite, adminOnly: true)
        .WithName("app.PutProvidersBy_provider")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get providers provider";
            m.Tags = new List<string> { "providers" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ProviderSettingsWrite);
        });

        routes.MapPost("/api/settings/providers/{provider}/refresh-models", async (
            string provider,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return ProviderParsingHelpers.TryParseProvider(provider, out var parsedProvider)
                    ? Results.Ok(await store.RefreshProviderSettingsModelsAsync(parsedProvider, cancellationToken))
                    : Results.BadRequest(new { error = $"Unknown provider '{provider}'." });
            }
            catch (SettingsConflictException ex)
            {
                return Results.Conflict(new { code = "provider_currency_changed", error = ex.Message });
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.ProviderSettingsRefresh, adminOnly: true)
        .WithName("app.PostProvidersBy_providerRefreshmodels")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get providers provider refresh-models";
            m.Tags = new List<string> { "providers" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ProviderSettingsRefresh);
        });

        routes.MapDelete("/api/settings/providers/{provider}", async (
            string provider,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!ProviderParsingHelpers.TryParseProvider(provider, out var parsedProvider))
            {
                return Results.BadRequest(new { error = $"Unknown provider '{provider}'." });
            }

            return await store.DeleteProviderSettingsAsync(parsedProvider, cancellationToken) ? Results.NoContent() : Results.NotFound();
        })
        .RequireSettingsCapability(OpenParrotCapabilities.ProviderSettingsWrite, adminOnly: true)
        .WithName("app.DeleteProvidersBy_provider")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get providers provider";
            m.Tags = new List<string> { "providers" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ProviderSettingsWrite);
        });
    }
}
