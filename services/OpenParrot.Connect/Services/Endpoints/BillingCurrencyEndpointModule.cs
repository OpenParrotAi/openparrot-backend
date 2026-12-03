using OpenParrot.Shared.Swagger;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed class BillingCurrencyEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/settings/billing-currency", async (HttpContext context, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AdminAuthorizationHelpers.Authorize(context, config, OpenParrotCapabilities.ProviderSettingsRead);
            return denied ?? Results.Ok(await gateway.GetBillingCurrencyAsync(ct));
        }).WithName("GetAdminBillingCurrency").WithOpenParrot(m => { m.Summary = "GetAdminBillingCurrency"; m.RequiredScopes.Add(OpenParrotCapabilities.ProviderSettingsRead); });
        routes.MapPut("/api/admin/settings/billing-currency", async (HttpContext context, BillingCurrencyChange request, AgentSettingsGateway gateway, IConfiguration config, CancellationToken ct) =>
        {
            var denied = AdminAuthorizationHelpers.Authorize(context, config, OpenParrotCapabilities.ProviderSettingsWrite);
            if (denied is not null) return denied;
            try { return Results.Ok(await gateway.ChangeBillingCurrencyAsync(request, ct)); }
            catch (AgentConfigurationValidationException ex) { return Results.BadRequest(new { code = "invalid_currency", error = ex.Message }); }
            catch (AgentConfigurationConflictException ex) { return Results.Conflict(new { code = "currency_locked", error = ex.Message }); }
        }).WithName("ChangeAdminBillingCurrency").WithOpenParrot(m => { m.Summary = "ChangeAdminBillingCurrency"; m.RequiredScopes.Add(OpenParrotCapabilities.ProviderSettingsWrite); });
    }
}
