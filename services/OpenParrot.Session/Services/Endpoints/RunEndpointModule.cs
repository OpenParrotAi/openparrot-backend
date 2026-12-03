using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Session.Services.Endpoints;

/// <summary>
/// Owns the agent-run CRUD + step routes:
/// <list type="bullet">
///   <item><c>POST /api/runs</c></item>
///   <item><c>GET    /api/runs/{runId}</c></item>
///   <item><c>GET    /api/runs/by-correlation/{correlationId}</c></item>
///   <item><c>GET    /api/runs/by-job/{agentId}/{jobId}</c></item>
///   <item><c>GET    /api/runs/by-agent/{agentId}</c></item>
///   <item><c>PUT    /api/runs/{runId}</c></item>
///   <item><c>POST   /api/runs/{runId}/steps</c></item>
///   <item><c>GET    /api/runs/{runId}/steps</c></item>
/// </list>
/// </summary>
internal sealed class RunEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/internal/run-authority/{runId}", async (
            HttpContext httpContext,
            string runId,
            string userId,
            string agentId,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.Internal
                && string.Equals(principal.PrincipalName, OpenParrotServicePrincipals.LegacyInternal, StringComparison.OrdinalIgnoreCase)
                && !OpenParrotSecurity.AllowLegacyInternalApiKeyForDevelopmentWithoutMesh(
                    httpContext.RequestServices.GetRequiredService<IConfiguration>(),
                    httpContext.RequestServices.GetService<IHostEnvironment>()))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var run = await store.GetRunAsync(runId, cancellationToken);
            return run is not null
                && string.Equals(run.UserId, userId, StringComparison.Ordinal)
                && string.Equals(run.AgentId, agentId, StringComparison.Ordinal)
                    ? Results.Ok(new RunAuthorityRecord(run.RunId, run.UserId, run.AgentId, run.Status))
                    : Results.NotFound();
        })
        .RequireScope(OpenParrotCapabilities.SessionRunAuthorityRead)
        .WithName("ResolveRunAuthority")
        .WithOpenParrot(m =>
        {
            m.Summary = "Verify the immutable user and agent authority of a run";
            m.Internal = true;
            m.AllowedInternalServices.Add(OpenParrotServicePrincipals.Workspace);
            m.AllowedInternalServices.Add(OpenParrotServicePrincipals.LegacyInternal);
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionRunAuthorityRead);
        });

        routes.MapPost("/api/runs", async (
            Run run,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(run.AgentId) || string.IsNullOrWhiteSpace(run.UserId))
            {
                return Results.BadRequest("agentId and userId are required.");
            }

            var stored = await store.AddRunAsync(run, cancellationToken);
            return Results.Created($"/api/runs/{stored.RunId}", stored);
        })
        .RequireScope(OpenParrotCapabilities.SessionRunsWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("StoreRun")
        .WithOpenParrot(m =>
        {
            m.Summary = "Create a new run record";
            m.Description = "Persists a fresh run in the pending state. Called by the Route worker when it " +
                            "dequeues a request.";
            m.Tags = new List<string> { "runs" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionRunsWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapGet("/api/runs/{runId}", async (
            string runId,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var run = await store.GetRunAsync(runId, cancellationToken);
            return run is null ? Results.NotFound() : Results.Ok(run);
        })
        .RequireScope(OpenParrotCapabilities.SessionRunsRead, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetRun")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get a run by id";
            m.Description = "Returns 404 if the run does not exist.";
            m.Tags = new List<string> { "runs" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionRunsRead);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapGet("/api/runs/by-correlation/{correlationId}", async (
            string correlationId,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(correlationId))
            {
                return Results.BadRequest("correlationId is required.");
            }

            var run = await store.GetRunByCorrelationIdAsync(correlationId, cancellationToken);
            return run is null ? Results.NotFound() : Results.Ok(run);
        })
        .RequireScope(OpenParrotCapabilities.SessionRunsRead, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetRunByCorrelation")
        .WithOpenParrot(m =>
        {
            m.Summary = "Look up a run by its correlationId";
            m.Description = "Convenience lookup used by SSE stream proxies to find the run for an inbound correlation.";
            m.Tags = new List<string> { "runs" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionRunsRead);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapGet("/api/runs/by-job/{agentId}/{jobId}", async (
            string agentId,
            string jobId,
            SessionStore store,
            int? limit,
            string? cursor,
            SessionPolicyOptions policy,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(jobId))
            {
                return Results.BadRequest("agentId and jobId are required.");
            }

            if (!string.IsNullOrWhiteSpace(cursor) && !OpaqueSessionCursor.TryDecode(cursor, out _))
                return Results.BadRequest(new { code = "pagination_cursor_invalid" });
            return Results.Ok(await store.GetRecentRunsByJobPageAsync(
                agentId, jobId, Math.Clamp(limit ?? policy.DefaultPageSize, 1, policy.MaximumPageSize), cursor, cancellationToken));
        })
        .RequireScope(OpenParrotCapabilities.SessionRunsRead, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetRunsByJob")
        .WithOpenParrot(m =>
        {
            m.Summary = "List recent runs for a (agent, job) pair";
            m.Description = "Returns the most recent N runs (default 3) in reverse chronological order.";
            m.Tags = new List<string> { "runs" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionRunsRead);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapGet("/api/runs/by-agent/{agentId}", async (
            string agentId,
            SessionStore store,
            int? limit,
            string? cursor,
            SessionPolicyOptions policy,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(agentId))
            {
                return Results.BadRequest("agentId is required.");
            }

            if (!string.IsNullOrWhiteSpace(cursor) && !OpaqueSessionCursor.TryDecode(cursor, out _))
                return Results.BadRequest(new { code = "pagination_cursor_invalid" });
            return Results.Ok(await store.GetRecentRunsByAgentPageAsync(
                agentId, Math.Clamp(limit ?? policy.DefaultPageSize, 1, policy.MaximumPageSize), cursor, cancellationToken));
        })
        .RequireScope(OpenParrotCapabilities.SessionRunsRead, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetRunsByAgent")
        .WithOpenParrot(m =>
        {
            m.Summary = "List recent runs for an agent";
            m.Description = "Returns the most recent N runs (default 10) in reverse chronological order.";
            m.Tags = new List<string> { "runs" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionRunsRead);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapPut("/api/runs/{runId}", async (
            string runId,
            RunUpdate update,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var updated = await store.UpdateRunAsync(runId, update, cancellationToken);
            return updated is null ? Results.NotFound() : Results.Ok(updated);
        })
        .RequireScope(OpenParrotCapabilities.SessionRunsWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("UpdateRun")
        .WithOpenParrot(m =>
        {
            m.Summary = "Update a run's status or failure metadata";
            m.Description = "Used by the Route worker to transition runs through pending → running → " +
                            "completed/failed states. Returns 404 if the run does not exist.";
            m.Tags = new List<string> { "runs" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionRunsWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapPost("/api/runs/{runId}/steps", async (
            string runId,
            RunStep runStep,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(runStep.RunId) || !string.Equals(runId, runStep.RunId, StringComparison.Ordinal))
            {
                return Results.BadRequest("runId in route and payload must match.");
            }

            var run = await store.GetRunAsync(runId, cancellationToken);
            if (run is null)
            {
                return Results.NotFound();
            }

            var stored = await store.AddRunStepAsync(runStep, cancellationToken);
            return Results.Created($"/api/runs/{runId}/steps/{stored.StepId}", stored);
        })
        .RequireScope(OpenParrotCapabilities.SessionRunsWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("StoreRunStep")
        .WithOpenParrot(m =>
        {
            m.Summary = "Append a step to a run";
            m.Description = "Persists a single run step. The route's `runId` must match the step's `RunId`. " +
                            "Returns 404 if the parent run does not exist.";
            m.Tags = new List<string> { "runs", "steps" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionRunsWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapGet("/api/runs/{runId}/steps", async (
            string runId,
            int? limit,
            string? cursor,
            SessionPolicyOptions policy,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (!string.IsNullOrWhiteSpace(cursor) && !OpaqueSessionCursor.TryDecodeSequence(cursor, out _, out _))
                return Results.BadRequest(new { code = "pagination_cursor_invalid" });
            var steps = await store.GetRunStepsPageAsync(
                runId, Math.Clamp(limit ?? policy.DefaultPageSize, 1, policy.MaximumPageSize), cursor, cancellationToken);
            return Results.Ok(steps);
        })
        .RequireScope(OpenParrotCapabilities.SessionRunsRead, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetRunSteps")
        .WithOpenParrot(m =>
        {
            m.Summary = "List a bounded page of steps for a run, in order";
            m.Description = "Returns steps ordered by `StepOrder`; continue with the opaque `nextCursor`.";
            m.Tags = new List<string> { "runs", "steps" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionRunsRead);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });
    }
}
