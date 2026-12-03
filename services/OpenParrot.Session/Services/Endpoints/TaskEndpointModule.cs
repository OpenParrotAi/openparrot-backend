using OpenParrot.Session.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Session.Services.Endpoints;

/// <summary>
/// Owns the task CRUD routes:
/// <list type="bullet">
///   <item><c>GET    /api/tasks</c> — list</item>
///   <item><c>GET    /api/tasks/{taskId}</c></item>
///   <item><c>POST   /api/tasks</c></item>
///   <item><c>PUT    /api/tasks/{taskId}</c></item>
///   <item><c>POST   /api/tasks/{taskId}/dispatch</c></item>
///   <item><c>POST   /api/tasks/{taskId}/revert-dispatch</c></item>
///   <item><c>POST   /api/tasks/by-correlation/{correlationId}/fail</c></item>
///   <item><c>DELETE /api/tasks/{taskId}</c></item>
/// </list>
/// </summary>
internal sealed class TaskEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/tasks", async (
            string userId,
            SessionStore store,
            string? agentId,
            AgentTaskStatus? status,
            int? limit,
            string? cursor,
            SessionPolicyOptions policy,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Results.BadRequest("userId is required.");
            }

            if (!string.IsNullOrWhiteSpace(cursor) && !OpaqueSessionCursor.TryDecode(cursor, out _))
            {
                return Results.BadRequest(new { code = "pagination_cursor_invalid" });
            }
            var tasks = await store.ListTasksPageAsync(
                userId, agentId, status,
                Math.Clamp(limit ?? policy.DefaultPageSize, 1, policy.MaximumPageSize),
                cursor, cancellationToken);
            return Results.Ok(tasks);
        })
        .RequireScope(OpenParrotCapabilities.SessionTasksRead, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("ListTasks")
        .WithOpenParrot(m =>
        {
            m.Summary = "List tasks for a user (optionally filtered by agent/status)";
            m.Description = "Returns a bounded task page for the given user, optionally narrowed by `?agentId` and `?status`; continue with the opaque `nextCursor`.";
            m.Tags = new List<string> { "tasks" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionTasksRead);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapGet("/api/tasks/{taskId}", async (
            string taskId,
            string userId,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Results.BadRequest("userId is required.");
            }

            var task = await store.GetTaskAsync(taskId, userId, cancellationToken);
            return task is null ? Results.NotFound() : Results.Ok(task);
        })
        .RequireScope(OpenParrotCapabilities.SessionTasksRead, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetTask")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get a task by id";
            m.Description = "Returns 404 if the task does not exist or is not owned by the given userId.";
            m.Tags = new List<string> { "tasks" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionTasksRead);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapPost("/api/tasks", async (
            AgentTaskCreate request,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var validationError = TaskValidationHelpers.ValidateTaskUpsert(request.UserId, request.AgentId, request.Title, request.Description);
            if (validationError is not null)
            {
                return Results.BadRequest(validationError);
            }

            var created = await store.AddTaskAsync(request, cancellationToken);
            return Results.Created($"/api/tasks/{created.TaskId}?userId={Uri.EscapeDataString(created.UserId)}", created);
        })
        .RequireScope(OpenParrotCapabilities.SessionTasksWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("CreateTask")
        .WithOpenParrot(m =>
        {
            m.Summary = "Create a task";
            m.Description = "Validates and persists a new task in the backlog state.";
            m.Tags = new List<string> { "tasks" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionTasksWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapPut("/api/tasks/{taskId}", async (
            string taskId,
            AgentTaskBacklogUpdate request,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var validationError = TaskValidationHelpers.ValidateTaskUpsert(request.UserId, request.AgentId, request.Title, request.Description);
            if (validationError is not null)
            {
                return Results.BadRequest(validationError);
            }

            try
            {
                var updated = await store.UpdateBacklogTaskAsync(taskId, request, cancellationToken);
                return updated is null ? Results.NotFound() : Results.Ok(updated);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .RequireScope(OpenParrotCapabilities.SessionTasksWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("UpdateTask")
        .WithOpenParrot(m =>
        {
            m.Summary = "Update a backlog task";
            m.Description = "Replaces a task's title/description/configured-artifacts while it is still in the backlog state. " +
                            "Returns 404 if the task is not in the backlog.";
            m.Tags = new List<string> { "tasks" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionTasksWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapPost("/api/tasks/{taskId}/dispatch", async (
            string taskId,
            AgentTaskDispatchRequest request,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.UserId))
            {
                return Results.BadRequest("userId is required.");
            }

            try
            {
                var task = await store.MarkTaskDispatchedAsync(taskId, request.UserId, cancellationToken);
                return task is null ? Results.NotFound() : Results.Ok(task);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .RequireScope(OpenParrotCapabilities.SessionTasksWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("DispatchTask")
        .WithOpenParrot(m =>
        {
            m.Summary = "Mark a task as dispatched";
            m.Description = "Transitions a backlog task to the dispatched state, ready for the Route worker to pick up. " +
                            "Returns 404 if the task is not in the backlog.";
            m.Tags = new List<string> { "tasks" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionTasksWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapPost("/api/tasks/{taskId}/revert-dispatch", async (
            string taskId,
            AgentTaskDispatchRequest request,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.UserId))
            {
                return Results.BadRequest("userId is required.");
            }

            var task = await store.RevertTaskDispatchAsync(taskId, request.UserId, cancellationToken);
            return task is null ? Results.NotFound() : Results.Ok(task);
        })
        .RequireScope(OpenParrotCapabilities.SessionTasksWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("RevertTaskDispatch")
        .WithOpenParrot(m =>
        {
            m.Summary = "Revert a dispatched task back to the backlog";
            m.Description = "Used when dispatch needs to be undone (e.g. the Route worker rejected the task). " +
                            "Returns 404 if the task is not in the dispatched state.";
            m.Tags = new List<string> { "tasks" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionTasksWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapPost("/api/tasks/by-correlation/{correlationId}/fail", async (
            string correlationId,
            AgentTaskFailureRequest request,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(correlationId))
            {
                return Results.BadRequest("correlationId is required.");
            }

            var task = await store.MarkTaskFailedByCorrelationAsync(correlationId, request.FailureReason, cancellationToken);
            return task is null ? Results.NotFound() : Results.Ok(task);
        })
        .RequireScope(OpenParrotCapabilities.SessionTasksWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("FailTaskByCorrelation")
        .WithOpenParrot(m =>
        {
            m.Summary = "Mark the task matching a correlationId as failed";
            m.Description = "Looks up a task by its correlation id (set during dispatch) and transitions it to the failed state. " +
                            "Returns 404 if no task matches.";
            m.Tags = new List<string> { "tasks" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionTasksWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapDelete("/api/tasks/{taskId}", async (
            string taskId,
            string userId,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Results.BadRequest("userId is required.");
            }

            try
            {
                var deleted = await store.DeleteTaskAsync(taskId, userId, cancellationToken);
                return deleted ? Results.NoContent() : Results.NotFound();
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .RequireScope(OpenParrotCapabilities.SessionTasksWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("DeleteTask")
        .WithOpenParrot(m =>
        {
            m.Summary = "Delete a task";
            m.Description = "Returns 204 on success, 404 if not found, 400 if the task has reached a terminal state.";
            m.Tags = new List<string> { "tasks" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionTasksWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });
    }
}
