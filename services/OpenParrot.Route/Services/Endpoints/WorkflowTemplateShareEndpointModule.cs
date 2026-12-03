using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Route.Services.Endpoints;

internal sealed class WorkflowTemplateShareEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/route/plan-templates/{templateId}/shares", async (HttpContext context, string templateId, string ownerUserId, RouteDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            var denied = OpenParrotSecurity.AuthorizeGatewayCapability(context, config, OpenParrotCapabilities.WorkflowsShare); if (denied is not null) return denied;
            var principal = OpenParrotPrincipal.From(context);
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                var template = await db.DelegationPlanTemplates.AsNoTracking().FirstOrDefaultAsync(x => x.TemplateId == templateId, ct);
                if (template is null || (!principal.IsAdmin && template.OwnerUserId != principal.UserId)) return Results.NotFound();
                ownerUserId = template.OwnerUserId;
            }
            if (!await IsOwnerAsync(db, templateId, ownerUserId, ct)) return Results.NotFound();
            var grants = await db.DelegationPlanTemplateShares.AsNoTracking().Where(x => x.TemplateId == templateId).OrderBy(x => x.CreatedAt)
                .Select(x => new WorkflowShareGrant(x.GranteeUserId, x.CreatedAt)).ToArrayAsync(ct);
            return Results.Ok(grants);
        }).WithName("ListWorkflowTemplateShares").WithOpenParrot(m => { m.Summary = "List workflow template shares"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsShare); });

        routes.MapPost("/api/route/plan-templates/{templateId}/shares", async (HttpContext context, string templateId, WorkflowTemplateGrantRequest request, RouteDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            var denied = OpenParrotSecurity.AuthorizeGatewayCapability(context, config, OpenParrotCapabilities.WorkflowsShare); if (denied is not null) return denied;
            var principal = OpenParrotPrincipal.From(context);
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                var template = await db.DelegationPlanTemplates.AsNoTracking().FirstOrDefaultAsync(x => x.TemplateId == templateId, ct);
                if (template is null || (!principal.IsAdmin && template.OwnerUserId != principal.UserId)) return Results.NotFound();
                request = request with { OwnerUserId = template.OwnerUserId };
            }
            if (request.OwnerUserId == request.GranteeUserId || !await IsOwnerAsync(db, templateId, request.OwnerUserId, ct)) return Results.NotFound();
            if (!await db.DelegationPlanTemplateShares.AnyAsync(x => x.TemplateId == templateId && x.GranteeUserId == request.GranteeUserId, ct))
            {
                db.DelegationPlanTemplateShares.Add(new DelegationPlanTemplateShareEntity { TemplateId = templateId, GranteeUserId = request.GranteeUserId, CreatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync(ct);
            }
            return Results.NoContent();
        }).WithName("GrantWorkflowTemplateShare").WithOpenParrot(m => { m.Summary = "Grant workflow template run access"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsShare); });

        routes.MapDelete("/api/route/plan-templates/{templateId}/shares/{granteeUserId}", async (HttpContext context, string templateId, string granteeUserId, string ownerUserId, RouteDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            var denied = OpenParrotSecurity.AuthorizeGatewayCapability(context, config, OpenParrotCapabilities.WorkflowsShare); if (denied is not null) return denied;
            var principal = OpenParrotPrincipal.From(context);
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                var template = await db.DelegationPlanTemplates.AsNoTracking().FirstOrDefaultAsync(x => x.TemplateId == templateId, ct);
                if (template is null || (!principal.IsAdmin && template.OwnerUserId != principal.UserId)) return Results.NotFound();
                ownerUserId = template.OwnerUserId;
            }
            if (!await IsOwnerAsync(db, templateId, ownerUserId, ct)) return Results.NotFound();
            var grant = await db.DelegationPlanTemplateShares.FirstOrDefaultAsync(x => x.TemplateId == templateId && x.GranteeUserId == granteeUserId, ct);
            if (grant is null) return Results.NotFound();
            db.Remove(grant); await db.SaveChangesAsync(ct); return Results.NoContent();
        }).WithName("RevokeWorkflowTemplateShare").WithOpenParrot(m => { m.Summary = "Revoke workflow template access"; m.RequiredScopes.Add(OpenParrotCapabilities.WorkflowsShare); });
    }

    private static Task<bool> IsOwnerAsync(RouteDbContext db, string templateId, string ownerUserId, CancellationToken ct)
        => db.DelegationPlanTemplates.AnyAsync(x => x.TemplateId == templateId && x.OwnerUserId == ownerUserId, ct);
}
