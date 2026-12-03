using OpenParrot.Session.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Session.Services.Endpoints;

/// <summary>
/// Owns the user-notification routes:
/// <list type="bullet">
///   <item><c>GET    /api/notifications</c></item>
///   <item><c>POST   /api/notifications</c></item>
///   <item><c>POST   /api/notifications/{notificationId}/read</c></item>
///   <item><c>POST   /api/notifications/read-all</c></item>
/// </list>
/// </summary>
internal sealed class NotificationEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/notifications", async (
            HttpContext httpContext,
            string? userId,
            int? limit,
            string? cursor,
            bool? unreadOnly,
            SessionPolicyOptions policy,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var scopedUserIdResult = SessionPrincipalHelpers.ResolveScopedUserId(httpContext, userId);
            if (scopedUserIdResult.ErrorResult is not null)
            {
                return scopedUserIdResult.ErrorResult;
            }
            if (!string.IsNullOrWhiteSpace(cursor) && !OpaqueSessionCursor.TryDecode(cursor, out _))
            {
                return Results.BadRequest(new { code = "pagination_cursor_invalid" });
            }

            var response = await store.ListNotificationsAsync(
                scopedUserIdResult.UserId!,
                Math.Clamp(limit ?? policy.DefaultPageSize, 1, policy.MaximumPageSize),
                cursor,
                unreadOnly == true,
                cancellationToken);
            return Results.Ok(response);
        })
        .RequireScope(OpenParrotCapabilities.SessionNotificationsRead, OpenParrotSecurity.ScopeSessionsRead)
        .WithName("ListUserNotifications")
        .WithOpenParrot(m =>
        {
            m.Summary = "List user notifications";
            m.Description = "Returns the most recent notifications for the calling user (or the userId passed " +
                            "by an internal service). The configured query policy bounds `?limit`; `?cursor` continues an opaque page and `?unreadOnly=true` filters read rows.";
            m.Tags = new List<string> { "notifications" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionNotificationsRead);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        });

        routes.MapPost("/api/notifications", async (
            UserNotificationCreate request,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.UserId)
                || string.IsNullOrWhiteSpace(request.Source)
                || string.IsNullOrWhiteSpace(request.Severity)
                || string.IsNullOrWhiteSpace(request.Title)
                || string.IsNullOrWhiteSpace(request.Message))
            {
                return Results.BadRequest("userId, source, severity, title, and message are required.");
            }

            var stored = await store.AddNotificationAsync(request, cancellationToken);
            return Results.Created($"/api/notifications/{stored.NotificationId}", stored);
        })
        .RequireScope(OpenParrotCapabilities.SessionNotificationsWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("CreateUserNotification")
        .WithOpenParrot(m =>
        {
            m.Summary = "Create a user notification";
            m.Description = "Persists a notification destined for a user. Connect polls/queries this to display " +
                            "inboxes in the Tauri desktop and mobile apps.";
            m.Tags = new List<string> { "notifications" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionNotificationsWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapPost("/api/notifications/{notificationId}/read", async (
            HttpContext httpContext,
            string notificationId,
            string? userId,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var scopedUserIdResult = SessionPrincipalHelpers.ResolveScopedUserId(httpContext, userId);
            if (scopedUserIdResult.ErrorResult is not null)
            {
                return scopedUserIdResult.ErrorResult;
            }

            var updated = await store.MarkNotificationReadAsync(scopedUserIdResult.UserId!, notificationId, cancellationToken);
            return updated is null ? Results.NotFound() : Results.Ok(updated);
        })
        .RequireScope(OpenParrotCapabilities.SessionNotificationsWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("MarkUserNotificationRead")
        .WithOpenParrot(m =>
        {
            m.Summary = "Mark a single notification as read";
            m.Description = "Returns 404 if the notification does not exist or is not owned by the user.";
            m.Tags = new List<string> { "notifications" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionNotificationsWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });

        routes.MapPost("/api/notifications/read-all", async (
            HttpContext httpContext,
            UserNotificationMarkAllReadRequest request,
            SessionStore store,
            CancellationToken cancellationToken) =>
        {
            var scopedUserIdResult = SessionPrincipalHelpers.ResolveScopedUserId(httpContext, request.UserId);
            if (scopedUserIdResult.ErrorResult is not null)
            {
                return scopedUserIdResult.ErrorResult;
            }

            var updatedCount = await store.MarkAllNotificationsReadAsync(scopedUserIdResult.UserId!, cancellationToken);
            return Results.Ok(new { updatedCount });
        })
        .RequireScope(OpenParrotCapabilities.SessionNotificationsWrite, OpenParrotSecurity.ScopeSessionsWrite)
        .WithName("MarkAllUserNotificationsRead")
        .WithOpenParrot(m =>
        {
            m.Summary = "Mark every unread notification for a user as read";
            m.Description = "Returns the count of notifications that transitioned to read.";
            m.Tags = new List<string> { "notifications" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SessionNotificationsWrite);
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsWrite);
        });
    }
}
