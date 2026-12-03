using Microsoft.EntityFrameworkCore;
using OpenParrot.Settings.Data;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

internal sealed class AuditOutboxHealthEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/internal/audit-outbox/health", async (
            SettingsDbContext db, OpenParrotAuditOutboxPolicyOptions policy, TimeProvider clock, CancellationToken ct) =>
        {
            var pending = db.SecurityAuditOutbox.AsNoTracking().Where(row => row.DeliveredAt == null && row.DeadLetteredAt == null);
            var count = await pending.CountAsync(ct);
            var oldest = await pending.MinAsync(row => (DateTimeOffset?)row.CreatedAt, ct);
            var bytes = await pending.SumAsync(row => (long)row.Details.Length, ct);
            var age = oldest is null ? 0 : Math.Max(0, (long)(clock.GetUtcNow() - oldest.Value).TotalSeconds);
            var status = OpenParrotAuditOutboxHealth.Evaluate(count, bytes, age, policy);
            var body = new { status, pendingCount = count, oldestAgeSeconds = age, estimatedPayloadBytes = bytes };
            return status == "unhealthy" ? Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable) : Results.Ok(body);
        })
        .RequireScope(OpenParrotSecurity.ScopeSettingsRead)
        .WithName("GetSettingsAuditOutboxHealth")
        .WithOpenParrot(metadata =>
        {
            metadata.Summary = "Report Settings durable security-audit delivery health";
            metadata.Tags = ["audit", "health"];
            metadata.RequiredScopes.Add(OpenParrotSecurity.ScopeSettingsRead);
        });
    }
}
