using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;

namespace OpenParrot.Settings.Services.Endpoints;

internal sealed class LocalizationEndpointModule : IEndpointModule
{
    private static bool CanAccess(HttpContext context, string userId)
    {
        var principal = OpenParrotPrincipal.From(context);
        if (principal?.Kind != OpenParrotPrincipalKind.Internal)
            return principal is not null && string.Equals(principal.UserId, userId, StringComparison.Ordinal);

        var config = context.RequestServices.GetRequiredService<IConfiguration>();
        var environment = context.RequestServices.GetService<IHostEnvironment>();
        return string.Equals(principal.PrincipalName, OpenParrotServicePrincipals.LegacyInternal, StringComparison.OrdinalIgnoreCase)
            && OpenParrotSecurity.AllowLegacyInternalApiKeyForDevelopmentWithoutMesh(config, environment);
    }

    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/users/{userId}/localization", async (
            HttpContext context, string userId, SettingsStore store, CancellationToken ct) =>
        {
            if (!CanAccess(context, userId)) return Results.StatusCode(403);
            var value = await store.GetLocalizationAsync(userId, ct);
            return value is null ? Results.Text("null", "application/json") : Results.Ok(value);
        }).RequireSettingsCapability(OpenParrotCapabilities.UserProfileRead).WithName("GetUserLocalization").WithOpenParrot(m => { m.Summary = "GetUserLocalization"; m.RequiredScopes.Add(OpenParrotCapabilities.UserProfileRead); });

        routes.MapPut("/api/settings/users/{userId}/localization", async (
            HttpContext context, string userId, LocalizationPreferences request, SettingsStore store, CancellationToken ct) =>
        {
            if (!CanAccess(context, userId)) return Results.StatusCode(403);
            try { return Results.Ok(await store.SaveLocalizationAsync(userId, request, context.Request.Query["initializeOnly"] == "true", ct)); }
            catch (SettingsValidationException) { return Results.BadRequest(new { code = "invalid_localization" }); }
            catch (SettingsConflictException) { return Results.Conflict(new { code = "account_erased" }); }
        }).RequireSettingsCapability(OpenParrotCapabilities.UserProfileWrite).WithName("SaveUserLocalization").WithOpenParrot(m => { m.Summary = "SaveUserLocalization"; m.RequiredScopes.Add(OpenParrotCapabilities.UserProfileWrite); });
    }
}
