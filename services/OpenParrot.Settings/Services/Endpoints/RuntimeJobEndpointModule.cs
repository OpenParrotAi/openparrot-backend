using OpenParrot.Settings.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Route-only job management for an authenticated agent run. The user id in
/// the path is asserted by Route from the queued run and is always used as the
/// job owner, regardless of model-supplied job metadata.
/// </summary>
internal sealed class RuntimeJobEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        ConfigureRead(routes.MapGet("/api/settings/runtime/users/{userId}/agents/{agentId}/jobs", (
            HttpContext context,
            string userId,
            string agentId,
            SettingsStore store,
            CancellationToken ct) =>
            ReadAsync(context, userId, agentId, store, ct)), "runtime.ListUserAgentJobs");

        ConfigureWrite(routes.MapPut("/api/settings/runtime/users/{userId}/agents/{agentId}/jobs/{jobId}", (
            HttpContext context,
            string userId,
            string agentId,
            string jobId,
            SettingsJobUpsert request,
            SettingsStore store,
            CancellationToken ct) =>
            MutateAsync(context, userId, agentId, store, ct, async () =>
            {
                var existing = await store.GetJobAsync(agentId, jobId, ct);
                if (existing is not null && string.IsNullOrWhiteSpace(existing.CreatorUserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
                if (existing is not null && !string.Equals(existing.CreatorUserId, userId, StringComparison.Ordinal))
                {
                    return Results.NotFound();
                }

                var saved = await store.UpsertJobAsync(
                    agentId,
                    jobId,
                    request with { CreatorUserId = userId },
                    ct);
                return saved is null ? Results.NotFound() : Results.Ok(saved);
            })), "runtime.UpsertUserAgentJob");

        ConfigureWrite(routes.MapDelete("/api/settings/runtime/users/{userId}/agents/{agentId}/jobs/{jobId}", (
            HttpContext context,
            string userId,
            string agentId,
            string jobId,
            SettingsStore store,
            CancellationToken ct) =>
            MutateAsync(context, userId, agentId, store, ct, async () =>
            {
                var existing = await store.GetJobAsync(agentId, jobId, ct);
                if (existing is null)
                {
                    return Results.NotFound();
                }
                if (string.IsNullOrWhiteSpace(existing.CreatorUserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
                if (!string.Equals(existing.CreatorUserId, userId, StringComparison.Ordinal))
                {
                    return Results.NotFound();
                }

                return await store.DeleteJobAsync(agentId, jobId, ct)
                    ? Results.NoContent()
                    : Results.NotFound();
            })), "runtime.DeleteUserAgentJob");
    }

    private static async Task<IResult> ReadAsync(
        HttpContext context,
        string userId,
        string agentId,
        SettingsStore store,
        CancellationToken cancellationToken)
    {
        if (!SettingsInternalServiceHelpers.IsNamedServiceCall(context, OpenParrotServicePrincipals.Route))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        try
        {
            if (!await IsAssignedAsync(store, userId, agentId, cancellationToken))
            {
                return Results.Json(
                    new { error = "The acting user is not assigned to the requested agent." },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            return Results.Ok(await store.ListJobsAsync(agentId, userId, cancellationToken));
        }
        catch (SettingsValidationException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> MutateAsync(
        HttpContext context,
        string userId,
        string agentId,
        SettingsStore store,
        CancellationToken cancellationToken,
        Func<Task<IResult>> mutate)
    {
        if (!SettingsInternalServiceHelpers.IsNamedServiceCall(context, OpenParrotServicePrincipals.Route))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        try
        {
            if (!await IsAssignedAsync(store, userId, agentId, cancellationToken))
            {
                return Results.Json(
                    new { error = "The acting user is not assigned to the requested agent." },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            return await mutate();
        }
        catch (SettingsForbiddenException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (SettingsConflictException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
        catch (SettingsValidationException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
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

    private static void ConfigureRead(RouteHandlerBuilder endpoint, string name)
    {
        endpoint.RequireSettingsCapability(
                OpenParrotCapabilities.JobsRuntimeRead,
                allowedInternalServices: [OpenParrotServicePrincipals.Route])
            .WithName(name)
            .WithOpenParrot(metadata =>
            {
                metadata.Summary = "List jobs as the user of a Route run";
                metadata.Internal = true;
                metadata.Tags = new List<string> { "runtime", "jobs" };
                metadata.RequiredScopes.Add(OpenParrotCapabilities.JobsRuntimeRead);
            });
    }

    private static void ConfigureWrite(RouteHandlerBuilder endpoint, string name)
    {
        endpoint.RequireSettingsCapability(
                OpenParrotCapabilities.JobsRuntimeWrite,
                allowedInternalServices: [OpenParrotServicePrincipals.Route])
            .WithName(name)
            .WithOpenParrot(metadata =>
            {
                metadata.Summary = "Mutate a job as the user of a Route run";
                metadata.Internal = true;
                metadata.Tags = new List<string> { "runtime", "jobs" };
                metadata.RequiredScopes.Add(OpenParrotCapabilities.JobsRuntimeWrite);
            });
    }
}
