using Microsoft.EntityFrameworkCore;
using OpenParrot.Identity.Data;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Identity.Services.Endpoints;

internal sealed class AuditOutboxHealthEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/identity/internal/audit-outbox/health", async (
            IdentityDbContext db, IdentitySecurityPolicyOptions policy, TimeProvider timeProvider, CancellationToken ct) =>
        {
            var now = timeProvider.GetUtcNow();
            var pending = db.SecurityAuditOutbox.AsNoTracking().Where(x => x.DeliveredAt == null && x.DeadLetteredAt == null);
            var count = await pending.CountAsync(ct);
            var oldest = await pending.MinAsync(x => (DateTimeOffset?)x.CreatedAt, ct);
            var estimatedBytes = await pending.SumAsync(x => (long)x.Details.Length, ct);
            var ageSeconds = oldest is null ? 0 : Math.Max(0, (long)(now - oldest.Value).TotalSeconds);
            var status = count > policy.AuditOutbox.MaximumRows || estimatedBytes > policy.AuditOutbox.MaximumBytes
                || ageSeconds >= policy.AuditOutbox.UnhealthyAgeSeconds ? "unhealthy"
                : ageSeconds >= policy.AuditOutbox.WarningAgeSeconds ? "warning" : "healthy";
            var body = new { status, pendingCount = count, oldestAgeSeconds = ageSeconds, estimatedPayloadBytes = estimatedBytes };
            return status == "unhealthy" ? Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable) : Results.Ok(body);
        })
        .RequireScope(OpenParrotSecurity.ScopeIdentityRead)
        .WithName("GetIdentityAuditOutboxHealth")
        .WithOpenParrot(m =>
        {
            m.Summary = "Report durable security-audit delivery health";
            m.Tags = new List<string> { "audit", "health" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeIdentityRead);
        });
    }
}
