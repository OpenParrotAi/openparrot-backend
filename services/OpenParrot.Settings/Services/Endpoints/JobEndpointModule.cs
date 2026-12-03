using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the agent job CRUD routes:
/// <list type="bullet">
///   <item><c>GET    /api/settings/jobs</c></item>
///   <item><c>GET    /api/settings/jobs/{agentId}/{jobId}</c></item>
///   <item><c>POST   /api/settings/jobs</c></item>
///   <item><c>PUT    /api/settings/jobs/{agentId}/{jobId}</c></item>
///   <item><c>DELETE /api/settings/jobs/{agentId}/{jobId}</c></item>
/// </list>
/// </summary>
internal sealed class JobEndpointModule : IEndpointModule
{
    private const string DefaultJobCreatorUserId = "local-admin";

    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/jobs", async (
            HttpContext httpContext,
            string? agentId,
            string? creatorUserId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                if (string.IsNullOrEmpty(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                creatorUserId = principal.UserId;
                var jobs = await store.ListJobsAsync(agentId, creatorUserId, cancellationToken);
                var assignments = await store.GetUserAgentAssignmentsAsync(principal.UserId, cancellationToken);
                var assignedAgentIds = assignments.AgentIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
                return Results.Ok(jobs.Where(job => assignedAgentIds.Contains(job.AgentId)).ToArray());
            }

            return Results.Ok(await store.ListJobsAsync(agentId, creatorUserId, cancellationToken));
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.JobsRead,
            OpenParrotCapabilities.JobsRuntimeRead,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.GetJobs")
        .WithOpenParrot(m =>
        {
            m.Summary = "List jobs";
            m.Tags = new List<string> { "jobs" };
            m.RequiredScopes.Add(OpenParrotCapabilities.JobsRead);
            m.RequiredScopes.Add(OpenParrotCapabilities.JobsRuntimeRead);
        });

        routes.MapGet("/api/settings/jobs/{agentId}/{jobId}", async (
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
                if (string.IsNullOrEmpty(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                if (!string.Equals(job.CreatorUserId, principal.UserId, StringComparison.Ordinal))
                {
                    return Results.NotFound();
                }
                if (!await IsAssignedAsync(store, principal.UserId, agentId, cancellationToken))
                {
                    return Results.NotFound();
                }
            }

            return Results.Ok(job);
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.JobsRead,
            OpenParrotCapabilities.JobsRuntimeRead,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.GetJobsBy_agentIdBy_jobId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get jobs agentId jobId";
            m.Tags = new List<string> { "jobs" };
            m.RequiredScopes.Add(OpenParrotCapabilities.JobsRead);
            m.RequiredScopes.Add(OpenParrotCapabilities.JobsRuntimeRead);
        });

        routes.MapPost("/api/settings/jobs", async (
            HttpContext httpContext,
            SettingsJobCreate request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                if (string.IsNullOrEmpty(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                request = request with { CreatorUserId = principal.UserId };
                if (!await IsAssignedAsync(store, principal.UserId, request.AgentId, cancellationToken))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
            }
            else if (string.IsNullOrWhiteSpace(request.CreatorUserId))
            {
                request = request with { CreatorUserId = DefaultJobCreatorUserId };
            }

            try
            {
                var created = await store.CreateJobAsync(request, cancellationToken);
                return Results.Created($"/api/settings/jobs/{created.AgentId}/{created.JobId}", created);
            }
            catch (SettingsConflictException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.JobsWrite,
            OpenParrotCapabilities.JobsRuntimeWrite,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.PostJobs")
        .WithOpenParrot(m =>
        {
            m.Summary = "List jobs";
            m.Tags = new List<string> { "jobs" };
            m.RequiredScopes.Add(OpenParrotCapabilities.JobsWrite);
            m.RequiredScopes.Add(OpenParrotCapabilities.JobsRuntimeWrite);
        });

        routes.MapPut("/api/settings/jobs/{agentId}/{jobId}", async (
            HttpContext httpContext,
            string agentId,
            string jobId,
            SettingsJobUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var principal = OpenParrotPrincipal.From(httpContext);
            var existing = await store.GetJobAsync(agentId, jobId, cancellationToken);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                if (string.IsNullOrEmpty(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                if (existing is not null && string.IsNullOrEmpty(existing.CreatorUserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                if (existing is not null && !string.Equals(existing.CreatorUserId, principal.UserId, StringComparison.Ordinal))
                {
                    return Results.NotFound();
                }

                if (!await IsAssignedAsync(store, principal.UserId, agentId, cancellationToken))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                request = request with { CreatorUserId = principal.UserId };
            }
            else if (existing is null && string.IsNullOrWhiteSpace(request.CreatorUserId))
            {
                request = request with { CreatorUserId = DefaultJobCreatorUserId };
            }

            try
            {
                var updated = await store.UpsertJobAsync(agentId, jobId, request, cancellationToken);
                return updated is null ? Results.NotFound() : Results.Ok(updated);
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.JobsWrite,
            OpenParrotCapabilities.JobsRuntimeWrite,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.PutJobsBy_agentIdBy_jobId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get jobs agentId jobId";
            m.Tags = new List<string> { "jobs" };
            m.RequiredScopes.Add(OpenParrotCapabilities.JobsWrite);
            m.RequiredScopes.Add(OpenParrotCapabilities.JobsRuntimeWrite);
        });

        routes.MapDelete("/api/settings/jobs/{agentId}/{jobId}", async (
            HttpContext httpContext,
            string agentId,
            string jobId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                if (string.IsNullOrEmpty(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                var existing = await store.GetJobAsync(agentId, jobId, cancellationToken);
                if (existing is null)
                {
                    return Results.NotFound();
                }

                if (string.IsNullOrEmpty(existing.CreatorUserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                if (!string.Equals(existing.CreatorUserId, principal.UserId, StringComparison.Ordinal))
                {
                    return Results.NotFound();
                }

                if (!await IsAssignedAsync(store, principal.UserId, agentId, cancellationToken))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
            }

            return await store.DeleteJobAsync(agentId, jobId, cancellationToken) ? Results.NoContent() : Results.NotFound();
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.JobsWrite,
            OpenParrotCapabilities.JobsRuntimeWrite,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.DeleteJobsBy_agentIdBy_jobId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get jobs agentId jobId";
            m.Tags = new List<string> { "jobs" };
            m.RequiredScopes.Add(OpenParrotCapabilities.JobsWrite);
            m.RequiredScopes.Add(OpenParrotCapabilities.JobsRuntimeWrite);
        });
    }

    private static async Task<bool> IsAssignedAsync(
        SettingsStore store,
        string userId,
        string agentId,
        CancellationToken cancellationToken)
    {
        var assignments = await store.GetUserAgentAssignmentsAsync(userId, cancellationToken);
        return assignments.AgentIds.Contains(agentId, StringComparer.OrdinalIgnoreCase);
    }
}
