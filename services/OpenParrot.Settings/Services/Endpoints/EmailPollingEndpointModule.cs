using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Settings.Services.Helpers;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the per-account email polling routes:
/// <list type="bullet">
///   <item><c>GET /api/settings/channels/email/{accountId}/polling</c></item>
///   <item><c>PUT /api/settings/channels/email/{accountId}/polling</c></item>
/// </list>
/// </summary>
internal sealed class EmailPollingEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/channels/email/{accountId}/polling", async (
            HttpContext httpContext,
            string accountId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!await SettingsResourceAuthorization.CanAccessEmailAccountAsync(httpContext, store, accountId, cancellationToken))
            {
                return Results.NotFound();
            }
            var polling = await store.GetEmailAccountPollingAsync(accountId, cancellationToken);
            return polling is null ? Results.NotFound() : Results.Ok(polling);
        })
        .RequireSettingsCapability(OpenParrotCapabilities.EmailSettingsRead)
        .WithName("app.GetChannelsEmailBy_accountIdPolling")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels email accountId polling";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsRead);
        });

        routes.MapPut("/api/settings/channels/email/{accountId}/polling", async (
            HttpContext httpContext,
            string accountId,
            EmailAccountPollingUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!await SettingsResourceAuthorization.CanAccessEmailAccountAsync(httpContext, store, accountId, cancellationToken))
            {
                return Results.NotFound();
            }
            try
            {
                var polling = await store.UpsertEmailAccountPollingAsync(accountId, request, cancellationToken);
                return polling is null ? Results.NotFound() : Results.Ok(polling);
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.EmailSettingsWrite)
        .WithName("app.PutChannelsEmailBy_accountIdPolling")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels email accountId polling";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsWrite);
        });
    }
}
