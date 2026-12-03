using OpenParrot.Session.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Session.Services.Endpoints;

/// <summary>
/// Owns the per-session message routes:
/// <list type="bullet">
///   <item><c>POST   /api/sessions/{agentId}/messages</c> — store</item>
///   <item><c>GET    /api/sessions/{agentId}/messages</c> — list</item>
///   <item><c>DELETE /api/sessions/{agentId}/messages</c> — clear</item>
///   <item><c>DELETE /api/sessions/{agentId}/messages/{messageId}/pair</c> — remove one App turn</item>
///   <item><c>GET    /api/sessions/{agentId}/runtime-info</c></item>
/// </list>
/// All four scope the user id via
/// <see cref="SessionPrincipalHelpers.ResolveScopedUserId"/>.
/// </summary>
internal sealed class SessionMessageEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/sessions/{agentId}/messages", async (
            string agentId,
            SessionMessage message,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(message.UserId) || !MessageContentHelpers.HasMessageContent(message.Content, message.Attachments))
            {
                return Results.BadRequest("agentId, userId and either content or attachments are required.");
            }

            var stored = await store.AddMessageAsync(agentId, message, cancellationToken);
            return Results.Created($"/api/sessions/{agentId}/messages/{stored.MessageId}", stored);
        })
        .RequireScope(OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("StoreSessionMessage")
        .WithOpenParrot(m =>
        {
            m.Summary = "Append a message to a session";
            m.Description = "Stores a single message in the per-(agent, user, channel) session log. " +
                            "Returns the persisted record including its assigned `MessageId` and `Sequence`.";
            m.Tags = new List<string> { "sessions", "messages" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapGet("/api/sessions/{agentId}/messages", async (
            HttpContext httpContext,
            string agentId,
            string? chatSessionId,
            string? userId,
            ChannelKind? channel,
            int? limit,
            long? afterSequence,
            string? cursor,
            SessionPolicyOptions policy,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var scopedUserIdResult = SessionPrincipalHelpers.ResolveScopedUserId(httpContext, userId);
            if (scopedUserIdResult.ErrorResult is not null)
            {
                return scopedUserIdResult.ErrorResult;
            }

            if (!string.IsNullOrWhiteSpace(cursor) && !OpaqueSessionCursor.TryDecodeSequence(cursor, out _, out _))
                return Results.BadRequest(new { code = "pagination_cursor_invalid" });
            if (afterSequence is > 0 && !string.IsNullOrWhiteSpace(cursor))
                return Results.BadRequest(new { code = "pagination_parameters_conflict" });
            var boundedLimit = Math.Clamp(limit ?? policy.DefaultPageSize, 1, policy.MaximumPageSize);
            var messages = afterSequence is > 0
                ? new CursorPage<SessionMessage>(await store.GetMessagesAsync(agentId, scopedUserIdResult.UserId, channel, boundedLimit, afterSequence, cancellationToken, chatSessionId))
                : await store.GetMessagesPageAsync(agentId, scopedUserIdResult.UserId, channel, boundedLimit, cursor, cancellationToken, chatSessionId);
            return Results.Ok(messages);
        })
        .RequireScope(OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetSessionMessages")
        .WithOpenParrot(m =>
        {
            m.Summary = "List messages from a session";
            m.Description = "Returns a bounded message page in sequence order. Continue older pages with opaque `?cursor`; " +
                            "the `userId` is forced to the caller's id for non-admin User principals.";
            m.Tags = new List<string> { "sessions", "messages" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapDelete("/api/sessions/{agentId}/messages", async (
            HttpContext httpContext,
            string agentId,
            string? chatSessionId,
            string? userId,
            ChannelKind channel,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var scopedUserIdResult = SessionPrincipalHelpers.ResolveScopedUserId(httpContext, userId);
            if (scopedUserIdResult.ErrorResult is not null)
            {
                return scopedUserIdResult.ErrorResult;
            }

            if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(scopedUserIdResult.UserId))
            {
                return Results.BadRequest("agentId and userId are required.");
            }

            var result = await store.ClearMessagesAsync(agentId, scopedUserIdResult.UserId, channel, cancellationToken, chatSessionId);
            return Results.Ok(result);
        })
        .RequireScope(OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("ClearSessionMessages")
        .WithOpenParrot(m =>
        {
            m.Summary = "Clear all messages from a session";
            m.Description = "Removes every message in the (agent, user, channel) session log. " +
                            "Returns a count of deleted messages.";
            m.Tags = new List<string> { "sessions", "messages" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapDelete("/api/sessions/{agentId}/messages/{messageId}/pair", async (
            HttpContext httpContext,
            string agentId,
            string messageId,
            string? chatSessionId,
            string? userId,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var scope = SessionPrincipalHelpers.ResolveScopedUserId(httpContext, userId);
            if (scope.ErrorResult is not null) return scope.ErrorResult;
            if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(chatSessionId)
                || string.IsNullOrWhiteSpace(messageId))
                return Results.BadRequest("agentId, chatSessionId and messageId are required.");
            await store.DeleteMessagePairAsync(agentId, scope.UserId!, chatSessionId, messageId, cancellationToken);
            return Results.NoContent();
        })
        .Produces(204).Produces(400).Produces(404).Produces(409)
        .RequireScope(OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("DeleteSessionMessagePair")
        .WithOpenParrot(m =>
        {
            m.Summary = "Delete one complete App question-and-answer pair";
            m.Description = "Deletes exactly one user question and one assistant answer belonging to the same completed run in an owned chat. Returns 409 for incomplete or complex runs and active chats.";
            m.Tags = new List<string> { "sessions", "messages" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapPost("/api/sessions/{agentId}/history-metrics", async (
            string agentId,
            SessionHistoryMetricsUpdate update,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(update.UserId))
            {
                return Results.BadRequest("agentId and userId are required.");
            }

            if (update.InputTokens < 0 || update.WarningThreshold <= 0)
            {
                return Results.BadRequest("inputTokens must be non-negative and warningThreshold must be positive.");
            }

            var stored = await store.UpsertHistoryMetricsAsync(agentId, update, cancellationToken);
            return Results.Ok(stored);
        })
        .RequireScope(OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("UpsertSessionHistoryMetrics")
        .WithOpenParrot(m =>
        {
            m.Summary = "Update session history token metrics";
            m.Description = "Stores the latest observed prompt input-token count for a user-visible chat and creates an idempotent warning notification when requested.";
            m.Tags = new List<string> { "sessions", "messages" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
            m.Internal = true;
        });

        routes.MapGet("/api/sessions/{agentId}/runtime-info", async (
            HttpContext httpContext,
            string agentId,
            string? chatSessionId,
            string? userId,
            ChannelKind channel,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var scopedUserIdResult = SessionPrincipalHelpers.ResolveScopedUserId(httpContext, userId);
            if (scopedUserIdResult.ErrorResult is not null)
            {
                return scopedUserIdResult.ErrorResult;
            }

            if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(scopedUserIdResult.UserId))
            {
                return Results.BadRequest("agentId and userId are required.");
            }

            var runtimeInfo = await store.GetLatestRuntimeInfoAsync(agentId, scopedUserIdResult.UserId, channel, cancellationToken, chatSessionId);
            return runtimeInfo is null ? Results.NotFound() : Results.Ok(runtimeInfo);
        })
        .RequireScope(OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetSessionRuntimeInfo")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get the most recent runtime info for a session";
            m.Description = "Returns the latest persisted runtime snapshot (model, provider, status, tokens, etc.) " +
                            "for the (agent, user, channel) tuple.";
            m.Tags = new List<string> { "sessions", "runtime" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapPost("/api/sessions/{agentId}/history-compressions", async (
            string agentId,
            HistoryCompressionStartRequest request,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(request.UserId) || string.IsNullOrWhiteSpace(request.OperationId))
            {
                return Results.BadRequest("agentId, userId and operationId are required.");
            }
            try
            {
                return Results.Accepted(
                    $"/api/sessions/{Uri.EscapeDataString(agentId)}/history-compressions/current",
                    await store.BeginHistoryCompressionAsync(agentId, request, cancellationToken));
            }
            catch (HistoryCompressionConflictException ex)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Chat history cannot be compressed",
                    detail: ex.Message,
                    extensions: new Dictionary<string, object?> { ["code"] = ex.Code });
            }
        })
        .RequireScope(OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("BeginSessionHistoryCompression")
        .WithOpenParrot(m =>
        {
            m.Summary = "Begin chat history compression";
            m.Description = "Creates a durable compression operation for one session scope. Internal callers supply the already-authorized user and channel.";
            m.Tags = new List<string> { "sessions", "compression" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
            m.Internal = true;
        });

        routes.MapGet("/api/sessions/{agentId}/history-compressions/current", async (
            string agentId,
            string? chatSessionId,
            string userId,
            ChannelKind channel,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var operation = await store.GetCurrentHistoryCompressionAsync(agentId, userId, channel, cancellationToken, chatSessionId);
            return operation is null ? Results.NoContent() : Results.Ok(operation);
        })
        .RequireScope(OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetCurrentSessionHistoryCompression")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get current chat history compression";
            m.Tags = new List<string> { "sessions", "compression" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
            m.Internal = true;
        });

        routes.MapGet("/api/history-compressions/{operationId}/source", async (
            string operationId,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var source = await store.GetHistoryCompressionSourceAsync(operationId, cancellationToken);
            return source is null ? Results.NotFound() : Results.Ok(source);
        })
        .RequireScope(OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetHistoryCompressionSource")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get the immutable source snapshot for a compression operation";
            m.Tags = new List<string> { "sessions", "compression" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
            m.Internal = true;
        });

        routes.MapPost("/api/history-compressions/{operationId}/running", async (
            string operationId,
            HistoryCompressionRunningUpdate update,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var operation = await store.MarkHistoryCompressionRunningAsync(operationId, update, cancellationToken);
            return operation is null ? Results.Conflict() : Results.Ok(operation);
        })
        .RequireScope(OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("MarkHistoryCompressionRunning")
        .WithOpenParrot(m =>
        {
            m.Summary = "Mark a compression operation as running";
            m.Tags = new List<string> { "sessions", "compression" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
            m.Internal = true;
        });

        routes.MapPost("/api/history-compressions/{operationId}/complete", async (
            string operationId,
            HistoryCompressionCompleteRequest request,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Summary))
            {
                return Results.BadRequest("summary is required.");
            }
            var operation = await store.CompleteHistoryCompressionAsync(operationId, request, cancellationToken);
            return operation is null ? Results.Conflict() : Results.Ok(operation);
        })
        .RequireScope(OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("CompleteHistoryCompression")
        .WithOpenParrot(m =>
        {
            m.Summary = "Commit a successful compression checkpoint";
            m.Tags = new List<string> { "sessions", "compression" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
            m.Internal = true;
        });

        routes.MapPost("/api/history-compressions/{operationId}/fail", async (
            string operationId,
            HistoryCompressionFailureRequest request,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var operation = await store.FailHistoryCompressionAsync(operationId, request, cancellationToken);
            return operation is null ? Results.Conflict() : Results.Ok(operation);
        })
        .RequireScope(OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("FailHistoryCompression")
        .WithOpenParrot(m =>
        {
            m.Summary = "Fail or cancel a compression operation";
            m.Tags = new List<string> { "sessions", "compression" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
            m.Internal = true;
        });

        routes.MapGet("/api/sessions/{agentId}/model-context", async (
            string agentId,
            string? chatSessionId,
            string userId,
            ChannelKind channel,
            int? limit,
            SessionPolicyOptions policy,
            SessionStore store,
            CancellationToken cancellationToken) =>
            Results.Ok(await store.GetModelContextAsync(agentId, userId, channel,
                Math.Clamp(limit ?? policy.DefaultPageSize, 1, policy.MaximumPageSize), cancellationToken, chatSessionId)))
        .RequireScope(OpenParrotSecurity.ScopeSessionsRead)
        .WithName("GetSessionModelContext")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get checkpoint summary and uncompacted messages for an LLM request";
            m.Tags = new List<string> { "sessions", "compression" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
            m.Internal = true;
        });
    }
}
