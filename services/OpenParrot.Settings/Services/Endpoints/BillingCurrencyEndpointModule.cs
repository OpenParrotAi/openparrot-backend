using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Settings.Services.Helpers;

namespace OpenParrot.Settings.Services.Endpoints;

internal sealed class BillingCurrencyEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/billing-currency", async (SettingsStore store, CancellationToken ct) =>
            Results.Ok(await store.GetBillingCurrencyAsync(ct)))
            .RequireSettingsCapability(OpenParrotCapabilities.ProviderSettingsRead, adminOnly: true).WithName("GetBillingCurrency").WithOpenParrot(m => { m.Summary = "GetBillingCurrency"; m.RequiredScopes.Add(OpenParrotCapabilities.ProviderSettingsRead); });
        routes.MapPut("/api/settings/billing-currency", async (BillingCurrencyChange request, SettingsStore store, CancellationToken ct) =>
        {
            try { return Results.Ok(await store.ChangeBillingCurrencyAsync(request, ct)); }
            catch (SettingsValidationException ex) { return Results.BadRequest(new { code = "invalid_currency", error = ex.Message }); }
            catch (SettingsConflictException ex) { return Results.Conflict(new { code = "currency_locked", error = ex.Message }); }
        }).RequireSettingsCapability(OpenParrotCapabilities.ProviderSettingsWrite, adminOnly: true).WithName("ChangeBillingCurrency").WithOpenParrot(m => { m.Summary = "ChangeBillingCurrency"; m.RequiredScopes.Add(OpenParrotCapabilities.ProviderSettingsWrite); });
        routes.MapGet("/api/settings/runtime/billing-currency", async (HttpContext context, SettingsStore store, CancellationToken ct) =>
            SettingsInternalServiceHelpers.IsInternalServiceCall(context) ? Results.Ok(await store.GetBillingCurrencyAsync(ct)) : Results.StatusCode(403))
            .RequireSettingsCapability(OpenParrotCapabilities.ProviderPricingRead, allowedInternalServices: [OpenParrotServicePrincipals.Session]).WithName("ReadRuntimeBillingCurrency").WithOpenParrot(m => { m.Summary = "ReadRuntimeBillingCurrency"; m.RequiredScopes.Add(OpenParrotCapabilities.ProviderPricingRead); m.Internal = true; });
        routes.MapPost("/api/settings/runtime/billing-currency/lock", async (HttpContext context, SettingsStore store, string? currencyCode, CancellationToken ct) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(context)) return Results.StatusCode(403);
            try { return Results.Ok(await store.LockBillingCurrencyAsync(ct, currencyCode)); }
            catch (SettingsConflictException ex) { return Results.Conflict(new { code = "provider_currency_changed", error = ex.Message }); }
        })
            .RequireSettingsCapability(OpenParrotCapabilities.BillingCurrencyLock, allowedInternalServices: [OpenParrotServicePrincipals.Session, OpenParrotServicePrincipals.Route]).WithName("LockBillingCurrency").WithOpenParrot(m => { m.Summary = "LockBillingCurrency"; m.RequiredScopes.Add(OpenParrotCapabilities.BillingCurrencyLock); m.Internal = true; });
    }
}
