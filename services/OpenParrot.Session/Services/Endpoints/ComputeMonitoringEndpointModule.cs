using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Session.Services.Endpoints;

internal sealed class ComputeMonitoringEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/monitoring/sample-batches", async (MonitoringSampleBatchSubmission request, ComputeMonitoringService service, CancellationToken ct) =>
        {
            try
            {
                var result = await service.IngestAsync(request, ct);
                return result.Created ? Results.Created($"/api/monitoring/sample-batches/{result.BatchId}", result) : Results.Ok(result);
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireScope(OpenParrotSecurity.ScopeMonitoringWrite).WithName("IngestMonitoringSampleBatch")
          .WithOpenParrot(m => { m.Summary = "Ingest a compute monitoring sample batch"; m.Tags = ["monitoring", "internal"]; m.RequiredScopes.Add(OpenParrotSecurity.ScopeMonitoringWrite); });

        routes.MapGet("/api/monitoring/overview", async (ComputeMonitoringService service, CancellationToken ct) => Results.Ok(await service.GetOverviewAsync(ct)))
            .RequireScope(OpenParrotCapabilities.SessionMonitoringAdmin, OpenParrotSecurity.ScopeSessionsRead).WithName("GetComputeOverview")
            .WithOpenParrot(m => { m.Summary = "Get current compute overview"; m.Tags = ["monitoring"]; m.RequiredScopes.Add(OpenParrotCapabilities.SessionMonitoringAdmin); m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead); });

        routes.MapGet("/api/monitoring/timeseries", async (DateTimeOffset? from, DateTimeOffset? to, string? serviceKey, ComputeMonitoringService service, CancellationToken ct) =>
            Results.Ok(await service.GetTimeseriesAsync(from ?? default, to ?? default, serviceKey, ct)))
            .RequireScope(OpenParrotCapabilities.SessionMonitoringAdmin, OpenParrotSecurity.ScopeSessionsRead).WithName("GetComputeTimeseries")
            .WithOpenParrot(m => { m.Summary = "Get compute metric time series"; m.Tags = ["monitoring"]; m.RequiredScopes.Add(OpenParrotCapabilities.SessionMonitoringAdmin); m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead); });

        routes.MapGet("/api/monitoring/activity", async (DateTimeOffset? from, DateTimeOffset? to, string? userId, string? agentId, string? channel, string? runId, int? limit, string? cursor, SessionPolicyOptions policy, ComputeMonitoringService service, CancellationToken ct) =>
            Results.Ok(await service.GetActivityPageAsync(from ?? default, to ?? default, userId, agentId, channel, runId,
                Math.Clamp(limit ?? policy.DefaultPageSize, 1, policy.MaximumPageSize), cursor, ct)))
            .RequireScope(OpenParrotCapabilities.SessionMonitoringAdmin, OpenParrotSecurity.ScopeSessionsRead).WithName("GetComputeActivity")
            .WithOpenParrot(m => { m.Summary = "Correlate runs with compute samples"; m.Tags = ["monitoring"]; m.RequiredScopes.Add(OpenParrotCapabilities.SessionMonitoringAdmin); m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead); });

        routes.MapGet("/api/monitoring/alerts", async (string userId, bool? unacknowledgedOnly, int? limit, string? cursor, SessionPolicyOptions policy, ComputeMonitoringService service, CancellationToken ct) =>
            Results.Ok(await service.ListAlertsAsync(userId, unacknowledgedOnly == true,
                Math.Clamp(limit ?? policy.DefaultPageSize, 1, policy.MaximumPageSize), cursor, ct)))
            .RequireScope(OpenParrotCapabilities.SessionMonitoringAdmin, OpenParrotSecurity.ScopeSessionsRead).WithName("ListComputeAlerts")
            .WithOpenParrot(m => { m.Summary = "List administrator compute alerts"; m.Tags = ["monitoring", "alerts"]; m.RequiredScopes.Add(OpenParrotCapabilities.SessionMonitoringAdmin); m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead); });

        routes.MapPost("/api/monitoring/alerts/{eventId}/acknowledge", async (string eventId, ComputeAlertAcknowledgeRequest request, ComputeMonitoringService service, CancellationToken ct) =>
        {
            var result = await service.AcknowledgeAlertAsync(eventId, request.UserId, ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }).RequireScope(OpenParrotCapabilities.SessionMonitoringAdmin, OpenParrotSecurity.ScopeSessionsWrite).WithName("AcknowledgeComputeAlert")
          .WithOpenParrot(m => { m.Summary = "Acknowledge an administrator compute alert"; m.Tags = ["monitoring", "alerts"]; m.RequiredScopes.Add(OpenParrotCapabilities.SessionMonitoringAdmin); m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite); });
    }
}
