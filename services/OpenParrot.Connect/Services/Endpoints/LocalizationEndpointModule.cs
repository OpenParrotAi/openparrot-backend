using OpenParrot.Shared.Swagger;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed class LocalizationEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/users/me/localization", async (
            HttpContext context, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.UserProfileRead);
            if (denied is not null) return denied;
            var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(context);
            if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(403);
            var value = await gateway.GetLocalizationAsync(userId, ct);
            return value is null ? Results.Text("null", "application/json") : Results.Ok(value);
        }).WithName("GetOwnLocalization").WithOpenParrot(m => { m.Summary = "GetOwnLocalization"; m.RequiredScopes.Add(OpenParrotCapabilities.UserProfileRead); });

        routes.MapPut("/api/users/me/localization", async (
            HttpContext context, LocalizationPreferences request, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = OpenParrotSecurity.Authorize(context, config, OpenParrotCapabilities.UserProfileWrite);
            if (denied is not null) return denied;
            var userId = PrincipalHelpers.ResolveCurrentPrincipalUserId(context);
            if (string.IsNullOrWhiteSpace(userId)) return Results.StatusCode(403);
            if (!request.IsValid()) return Results.BadRequest(new { code = "invalid_localization" });
            try { return Results.Ok(await gateway.SaveLocalizationAsync(userId, request, context.Request.Query["initializeOnly"] == "true", ct)); }
            catch (AgentConfigurationConflictException) { return Results.Conflict(new { code = "account_erased" }); }
        }).WithName("SaveOwnLocalization").WithOpenParrot(m => { m.Summary = "SaveOwnLocalization"; m.RequiredScopes.Add(OpenParrotCapabilities.UserProfileWrite); });
    }
}
