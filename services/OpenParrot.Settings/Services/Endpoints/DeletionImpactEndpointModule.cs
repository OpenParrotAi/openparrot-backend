using OpenParrot.Settings.Services.Helpers;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>Internal structured-reference checks used before destructive app actions.</summary>
internal sealed class DeletionImpactEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/skills/{name}/deletion-impact", async (
            HttpContext httpContext,
            string name,
            string? viewerUserId,
            bool? viewerIsAdmin,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                viewerUserId = principal.UserId;
                viewerIsAdmin = principal.IsAdmin;
            }

            var impact = await store.GetSkillDeletionImpactAsync(name, viewerUserId, viewerIsAdmin == true, cancellationToken);
            return impact is null ? Results.NotFound() : Results.Ok(impact);
        })
        .RequireSettingsCapability(OpenParrotCapabilities.DeletionImpactRead)
        .WithName("GetSkillDeletionImpactInternal")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get live references to a skill before deletion";
            m.Tags = new List<string> { "skills", "deletion-impact" };
            m.RequiredScopes.Add(OpenParrotCapabilities.DeletionImpactRead);
            m.Internal = true;
        });

        routes.MapGet("/api/settings/jobs/{agentId}/{jobId}/deletion-impact", async (
            HttpContext httpContext,
            string agentId,
            string jobId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var job = await store.GetJobAsync(agentId, jobId, cancellationToken);
            if (job is null)
            {
                return Results.NotFound();
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                if (string.IsNullOrWhiteSpace(principal.UserId)
                    || !string.Equals(job.CreatorUserId, principal.UserId, StringComparison.Ordinal)
                    || await store.GetAgentForUserAsync(principal.UserId, agentId, cancellationToken) is null)
                {
                    return Results.NotFound();
                }
            }

            return Results.Ok(await store.GetJobDeletionImpactAsync(agentId, jobId, cancellationToken));
        })
        .RequireSettingsCapability(OpenParrotCapabilities.DeletionImpactRead)
        .WithName("GetJobDeletionImpactInternal")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get live references to a scheduled job before deletion";
            m.Tags = new List<string> { "jobs", "deletion-impact" };
            m.RequiredScopes.Add(OpenParrotCapabilities.DeletionImpactRead);
            m.Internal = true;
        });

        routes.MapGet("/api/settings/plan-templates/{templateId}/deletion-impact", async (
            HttpContext httpContext,
            string templateId,
            string? viewerUserId,
            bool? viewerIsAdmin,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User)
            {
                viewerUserId = principal.UserId;
                viewerIsAdmin = principal.IsAdmin;
            }

            return Results.Ok(await store.GetWorkflowDeletionImpactAsync(templateId, viewerUserId, viewerIsAdmin == true, cancellationToken));
        })
        .RequireSettingsCapability(OpenParrotCapabilities.DeletionImpactRead)
        .WithName("GetWorkflowDeletionImpactInternal")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get scheduled jobs referencing a workflow before deletion";
            m.Tags = new List<string> { "delegations", "plan-templates", "deletion-impact" };
            m.RequiredScopes.Add(OpenParrotCapabilities.DeletionImpactRead);
            m.Internal = true;
        });
    }
}
