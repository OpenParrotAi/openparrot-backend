using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

internal sealed class MonitoringSettingsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/monitoring", GetAsync)
            .RequireSettingsCapability(OpenParrotCapabilities.MonitoringSettingsRead, adminOnly: true)
            .WithName("GetMonitoringSettings")
            .WithOpenParrot(m => { m.Summary = "Get compute monitoring settings"; m.Tags = ["monitoring", "settings"]; m.RequiredScopes.Add(OpenParrotCapabilities.MonitoringSettingsRead); });

        routes.MapPut("/api/settings/monitoring", PutAsync)
            .RequireSettingsCapability(OpenParrotCapabilities.MonitoringSettingsWrite, adminOnly: true)
            .WithName("PutMonitoringSettings")
            .WithOpenParrot(m => { m.Summary = "Update compute monitoring settings"; m.Tags = ["monitoring", "settings"]; m.RequiredScopes.Add(OpenParrotCapabilities.MonitoringSettingsWrite); });

        routes.MapGet("/api/settings/runtime/monitoring", GetAsync)
            .RequireSettingsCapability(
                OpenParrotCapabilities.MonitoringRuntimeRead,
                allowedInternalServices: [OpenParrotServicePrincipals.Session, OpenParrotServicePrincipals.Monitor])
            .WithName("GetRuntimeMonitoringSettings")
            .WithOpenParrot(m => { m.Summary = "Get runtime compute monitoring settings"; m.Tags = ["monitoring", "runtime", "internal"]; m.RequiredScopes.Add(OpenParrotCapabilities.MonitoringRuntimeRead); });
    }

    private static async Task<IResult> GetAsync(SettingsStore store, CancellationToken cancellationToken)
        => Results.Ok(await store.GetMonitoringSettingsAsync(cancellationToken));

    private static async Task<IResult> PutAsync(MonitoringSettingsUpsert request, SettingsStore store, CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await store.UpsertMonitoringSettingsAsync(request, cancellationToken));
        }
        catch (SettingsValidationException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }
}
