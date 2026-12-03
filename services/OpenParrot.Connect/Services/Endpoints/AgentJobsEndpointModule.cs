using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the per-agent jobs routes (<c>/api/agents/{agentId}/jobs</c> and
/// <c>/api/agents/{agentId}/jobs/{jobId}</c>). Read/write access is scoped to
/// users assigned to the agent.
/// </summary>
internal sealed class AgentJobsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/agents/{agentId}/jobs", async (
            HttpContext httpContext,
            string agentId,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var accessResult = await AgentAccessHelpers.EnsureUserAgentAccessAsync(httpContext, store, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            try
            {
                var jobs = await store.GetJobsAsync(agentId, cancellationToken);
                return jobs is null ? Results.NotFound() : Results.Ok(jobs);
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("GetAgentJobs")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId jobs";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapPut("/api/agents/{agentId}/jobs", async (
            HttpContext httpContext,
            string agentId,
            AgentJobsStructuredUpsert request,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var accessResult = await AgentAccessHelpers.EnsureUserAgentAccessAsync(httpContext, store, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);

            try
            {
                var jobs = await store.UpsertJobsAsync(agentId, request, principal?.UserId, cancellationToken);
                return jobs is null ? Results.NotFound() : Results.Ok(jobs);
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("UpsertAgentJobs")
        .WithOpenParrot(m =>
        {
            m.Summary = "Upsert the listed jobs for one agent (upsert-only, no auto-delete).";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        routes.MapGet("/api/agents/{agentId}/jobs/{jobId}", async (
            HttpContext httpContext,
            string agentId,
            string jobId,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var accessResult = await AgentAccessHelpers.EnsureUserAgentAccessAsync(httpContext, store, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            try
            {
                var job = await store.GetJobAsync(agentId, jobId, cancellationToken);
                return job is null ? Results.NotFound() : Results.Ok(job);
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("GetAgentJob")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId job by jobId";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapPut("/api/agents/{agentId}/jobs/{jobId}", async (
            HttpContext httpContext,
            string agentId,
            string jobId,
            AgentJobDocumentEntry request,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var accessResult = await AgentAccessHelpers.EnsureUserAgentAccessAsync(httpContext, store, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);

            try
            {
                var entry = request with { JobId = jobId };
                var job = await store.UpsertJobAsync(agentId, jobId, entry, principal?.UserId, cancellationToken);
                return job is null ? Results.NotFound() : Results.Ok(job);
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("UpsertAgentJob")
        .WithOpenParrot(m =>
        {
            m.Summary = "Upsert agentId job by jobId";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        routes.MapGet("/api/agents/{agentId}/jobs/{jobId}/deletion-impact", async (
            HttpContext httpContext,
            string agentId,
            string jobId,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var accessResult = await AgentAccessHelpers.EnsureUserAgentAccessAsync(httpContext, store, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            httpContext.Response.Headers.CacheControl = "no-store";
            var impact = await store.GetJobDeletionImpactAsync(agentId, jobId, cancellationToken);
            return impact is null ? Results.NotFound() : Results.Ok(impact);
        })
        .WithName("GetAgentJobDeletionImpact")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get live references to a scheduled job before deletion";
            m.Tags = new List<string> { "jobs", "deletion-impact" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        routes.MapDelete("/api/agents/{agentId}/jobs/{jobId}", async (
            HttpContext httpContext,
            string agentId,
            string jobId,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var accessResult = await AgentAccessHelpers.EnsureUserAgentAccessAsync(httpContext, store, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            return await store.DeleteJobAsync(agentId, jobId, cancellationToken) ? Results.NoContent() : Results.NotFound();
        })
        .WithName("DeleteAgentJob")
        .WithOpenParrot(m =>
        {
            m.Summary = "Delete agentId job by jobId";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });
    }
}
