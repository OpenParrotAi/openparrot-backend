using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Session.Services.Endpoints;

/// <summary>
/// Owns the durable <c>user_question</c> routes:
/// <list type="bullet">
///   <item><c>POST /api/questions</c></item>
///   <item><c>GET  /api/questions/{questionId}</c></item>
///   <item><c>GET  /api/questions</c></item>
///   <item><c>POST /api/questions/{questionId}/resolve</c></item>
///   <item><c>POST /api/questions/{questionId}/suspend</c></item>
/// </list>
/// A pending question has no deadline: it stays <c>Pending</c> until an explicit
/// resolve (answered, dismissed, or cancelled) moves it forward.
/// </summary>
internal sealed class QuestionEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/questions", async (
            PendingQuestionCreate request,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.QuestionId)
                || string.IsNullOrWhiteSpace(request.RunId)
                || string.IsNullOrWhiteSpace(request.AgentId)
                || string.IsNullOrWhiteSpace(request.UserId)
                || request.Questions is not { Count: > 0 })
            {
                return Results.BadRequest("questionId, runId, agentId, userId, and questions are required.");
            }

            var stored = await store.CreatePendingQuestionAsync(request, cancellationToken);
            return Results.Created($"/api/questions/{stored.QuestionId}", stored);
        })
        .RequireScope(OpenParrotCapabilities.SessionQuestionsWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("CreatePendingQuestion")
        .WithOpenParrot(m =>
        {
            m.Summary = "Persist a durable user_question";
            m.Description = "Stores a pending agent question (idempotent on questionId) and creates the linked " +
                            "user_question notification so clients learn about it even when no live stream is open. " +
                            "AgentId identifies the asking agent; optional AskingAgentDisplayName preserves its user-facing label, " +
                            "while OwnerAgentId identifies the selectable workflow owner.";
            m.Tags = new List<string> { "questions" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionQuestionsWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapGet("/api/questions/{questionId}", async (
            string questionId,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var record = await store.GetPendingQuestionAsync(questionId, cancellationToken);
            return record is null ? Results.NotFound() : Results.Ok(record);
        })
        .RequireScope(OpenParrotCapabilities.SessionQuestionsRead, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetPendingQuestion")
        .WithOpenParrot(m =>
        {
            m.Summary = "Fetch a single durable question by id";
            m.Tags = new List<string> { "questions" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionQuestionsRead);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapGet("/api/questions", async (
            string? userId,
            string? agentId,
            string? workflowPlanId,
            PendingQuestionState? state,
            int? limit,
            string? cursor,
            SessionPolicyOptions policy,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(userId) && string.IsNullOrWhiteSpace(workflowPlanId))
            {
                return Results.BadRequest("userId or workflowPlanId is required.");
            }
            if (!string.IsNullOrWhiteSpace(cursor) && !OpaqueSessionCursor.TryDecode(cursor, out _))
            {
                return Results.BadRequest(new { code = "pagination_cursor_invalid" });
            }

            var records = await store.ListPendingQuestionsAsync(
                userId, agentId, state,
                Math.Clamp(limit ?? policy.DefaultPageSize, 1, policy.MaximumPageSize),
                cursor, cancellationToken, workflowPlanId);
            return Results.Ok(records);
        })
        .RequireScope(OpenParrotCapabilities.SessionQuestionsRead, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("ListPendingQuestions")
        .WithOpenParrot(m =>
        {
            m.Summary = "List durable questions for a user or a delegation plan";
            m.Description = "Requires `?userId` or `?workflowPlanId` (plan cancellation resolves a plan's open questions). " +
                            "Supports `?agentId`, `?state` (Pending/Answered/Dismissed/Cancelled), a query-policy-bounded `?limit`, and an opaque `?cursor`. " +
                            "Results are ordered oldest-first so the longest-waiting question surfaces on top.";
            m.Tags = new List<string> { "questions" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionQuestionsRead);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapPost("/api/questions/{questionId}/resolve", async (
            string questionId,
            PendingQuestionResolveRequest request,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (request.State == PendingQuestionState.Pending)
            {
                return Results.BadRequest("state must be a resolved state (Answered, Dismissed, Cancelled, or Superseded).");
            }

            var existing = await store.GetPendingQuestionAsync(questionId, cancellationToken);
            if (existing is null)
            {
                return Results.NotFound();
            }

            var resolved = await store.TryResolvePendingQuestionAsync(questionId, request, cancellationToken);
            return resolved is null
                ? Results.Conflict(new { error = "not_pending", state = existing.State.ToString() })
                : Results.Ok(resolved);
        })
        .RequireScope(OpenParrotCapabilities.SessionQuestionsWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("ResolvePendingQuestion")
        .WithOpenParrot(m =>
        {
            m.Summary = "Resolve a durable question (answered / dismissed / cancelled)";
            m.Description = "Applies a conditional Pending→resolved transition and marks the linked notification read. " +
                            "Returns 409 with `not_pending` when a concurrent resolution already won.";
            m.Tags = new List<string> { "questions" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionQuestionsWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapPost("/api/questions/{questionId}/suspend", async (
            string questionId,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var record = await store.MarkPendingQuestionSuspendedAsync(questionId, cancellationToken);
            return record is null ? Results.NotFound() : Results.Ok(record);
        })
        .RequireScope(OpenParrotCapabilities.SessionQuestionsWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("MarkPendingQuestionSuspended")
        .WithOpenParrot(m =>
        {
            m.Summary = "Record that the asking run suspended while this question stayed pending";
            m.Tags = new List<string> { "questions" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionQuestionsWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });
    }
}
