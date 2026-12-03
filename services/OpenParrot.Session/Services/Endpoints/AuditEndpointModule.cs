using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Session.Services.Endpoints;

/// <summary>
/// Owns the <c>POST /api/audit/events</c> route. Stores one audit event
/// per request; the <c>Details</c> payload is sanitised server-side via
/// <see cref="OpenParrot.Session.Services.AuditEventDetailsSanitizer"/>.
/// </summary>
internal sealed class AuditEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/audit/events", async (
            AuditEvent auditEvent,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(auditEvent.Service) || string.IsNullOrWhiteSpace(auditEvent.Scope) || string.IsNullOrWhiteSpace(auditEvent.Action))
            {
                return Results.BadRequest("service, scope and action are required.");
            }

            var stored = await store.AddAuditEventAsync(auditEvent, cancellationToken);
            return Results.Created($"/api/audit/events/{stored.EventId}", stored);
        })
        .RequireScope(OpenParrotSecurity.ScopeAuditWrite, OpenParrotCapabilities.SessionAuditAppend)
        .WithName("StoreAuditEvent")
        .WithOpenParrot(m =>
        {
            m.Summary = "Append an audit event";
            m.Description = "Persists a single audit event. The `Details` payload is sanitised server-side " +
                            "to redact secrets and PII before storage.";
            m.Tags = new List<string> { "audit" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAuditWrite);
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionAuditAppend);
        });
    }
}
