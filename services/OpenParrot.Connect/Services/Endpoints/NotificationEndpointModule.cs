using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the <c>/api/notifications</c> routes. Connect is a thin proxy to
/// the Session service for user notifications; handlers here resolve the
/// effective user id and forward the request.
/// </summary>
internal sealed class NotificationEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/notifications", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            string? userId,
            int? limit,
            string? cursor,
            bool? unreadOnly,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                return (IResult)authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            userId = PrincipalHelpers.ResolveEffectiveTaskUserId(principal, userId);
            if (string.IsNullOrWhiteSpace(userId))
            {
                return (IResult)Results.BadRequest("userId is required.");
            }

            var query = new List<string>
            {
                $"userId={Uri.EscapeDataString(userId)}",
                $"unreadOnly={(unreadOnly == true).ToString().ToLowerInvariant()}"
            };
            if (limit.HasValue) query.Add($"limit={limit.Value}");
            if (!string.IsNullOrWhiteSpace(cursor)) query.Add($"cursor={Uri.EscapeDataString(cursor)}");
            var url = $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/notifications?{string.Join('&', query)}";
            return (IResult)await ForwardingHelpers.ForwardSessionGetAsync<UserNotificationListResponse>(httpClientFactory, config, url, cancellationToken);
        })
        .WithName("ListNotificationsViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "List api notifications";
            m.Tags = new List<string>
            {
                "api",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapPost("/api/notifications/{notificationId}/read", async (
            HttpContext httpContext,
            string notificationId,
            string? userId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return (IResult)authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            userId = PrincipalHelpers.ResolveEffectiveTaskUserId(principal, userId);
            if (string.IsNullOrWhiteSpace(userId))
            {
                return (IResult)Results.BadRequest("userId is required.");
            }

            return (IResult)await ForwardingHelpers.ForwardSessionWriteAsync<object, UserNotificationRecord>(
                httpClientFactory,
                config,
                HttpMethod.Post,
                $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/notifications/{Uri.EscapeDataString(notificationId)}/read?userId={Uri.EscapeDataString(userId)}",
                new { },
                cancellationToken);
        })
        .WithName("MarkNotificationReadViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get notificationId read";
            m.Tags = new List<string>
            {
                "{notificationId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        routes.MapPost("/api/notifications/read-all", async (
            HttpContext httpContext,
            UserNotificationMarkAllReadRequest request,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return (IResult)authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            var userId = PrincipalHelpers.ResolveEffectiveTaskUserId(principal, request.UserId);
            if (string.IsNullOrWhiteSpace(userId))
            {
                return (IResult)Results.BadRequest("userId is required.");
            }

            return (IResult)await ForwardingHelpers.ForwardSessionWriteAsync<UserNotificationMarkAllReadRequest, Dictionary<string, int>>(
                httpClientFactory,
                config,
                HttpMethod.Post,
                $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/notifications/read-all",
                request with { UserId = userId },
                cancellationToken);
        })
        .WithName("MarkAllNotificationsReadViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "List read-all";
            m.Tags = new List<string>
            {
                "read-all",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });
    }
}
