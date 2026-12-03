using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed class ComputeMonitoringSettingsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/settings/monitoring", async (HttpContext context, IHttpClientFactory clients, IConfiguration config, CancellationToken ct) =>
        {
            var auth = Authorize(context, config, OpenParrotCapabilities.MonitoringSettingsRead);
            return auth ?? await ProxyHelpers.ProxyAsync(context, clients, config, HttpMethod.Get,
                $"{UrlHelpers.ResolveSettingsBaseUrl(config)}/api/settings/monitoring", false, true, ct: ct);
        }).WithName("ProxyGetMonitoringSettings").WithOpenParrot(operation =>
        {
            operation.Summary = "Get compute monitoring settings"; operation.Tags = ["monitoring", "settings"]; operation.RequiredScopes.Add(OpenParrotCapabilities.MonitoringSettingsRead);
        });

        routes.MapPut("/api/admin/settings/monitoring", async (HttpContext context, IHttpClientFactory clients, IConfiguration config, CancellationToken ct) =>
        {
            var auth = Authorize(context, config, OpenParrotCapabilities.MonitoringSettingsWrite);
            return auth ?? await ProxyHelpers.ProxyAsync(context, clients, config, HttpMethod.Put,
                $"{UrlHelpers.ResolveSettingsBaseUrl(config)}/api/settings/monitoring", true, true, ct: ct);
        }).WithName("ProxyPutMonitoringSettings").WithOpenParrot(operation =>
        {
            operation.Summary = "Update compute monitoring settings"; operation.Tags = ["monitoring", "settings"]; operation.RequiredScopes.Add(OpenParrotCapabilities.MonitoringSettingsWrite);
        });
    }

    private static IResult? Authorize(HttpContext context, IConfiguration config, string scope)
    {
        var result = OpenParrotSecurity.Authorize(context, config, scope);
        if (result is not null) return result;
        var principal = OpenParrotPrincipal.From(context);
        return principal is null || principal.Kind != OpenParrotPrincipalKind.User || !principal.IsAdmin ? Results.StatusCode(StatusCodes.Status403Forbidden) : null;
    }
}
