using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the <c>/api/messages</c> route. The single external ingress for
/// interactive agent requests: app clients post an <see cref="AgentRequest"/>
/// and Connect routes it to the Route service (with Telegram-session
/// reset, attachment validation and per-user rate limiting).
/// </summary>
internal sealed class MessageEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/messages", async (
            HttpContext httpContext,
            AgentRequest request,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            AttachmentFileStore attachmentFileStore,
            IUserLifecycleClient userLifecycle,
            OpenParrotCapacityPolicyOptions capacityPolicy,
            ConnectIngressRateLimiter ingressRateLimiter,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeMessagesWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.Client)
            {
                if (!OpenParrotSecurity.ClientCanActForUser(principal, principal.UserId)
                    || !OpenParrotSecurity.ClientCanAccessAgent(principal, request.AgentId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                request = request with { UserId = principal.UserId! };
            }
            else if (principal?.Kind == OpenParrotPrincipalKind.User && (!principal.IsAdmin || !string.IsNullOrWhiteSpace(request.ChatSessionId)) && !string.IsNullOrEmpty(principal.UserId))
            {
                request = request with { UserId = principal.UserId };
            }

            request = ForwardingHelpers.SanitizeExternalAgentRequest(request);

            if (string.IsNullOrWhiteSpace(request.AgentId) || string.IsNullOrWhiteSpace(request.UserId) || !MessageValidationHelpers.HasMessageContent(request.Message, request.Attachments))
            {
                return Results.BadRequest("agentId, userId and either message or attachments are required.");
            }
            if (!await userLifecycle.IsActiveAsync(request.UserId, cancellationToken))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            var interactiveRateLimit = await IngressRateLimitHelpers.EnforceHttpIngressRateLimitAsync(
                httpContext,
                ingressRateLimiter,
                httpClientFactory,
                config,
                ConnectIngressRateLimitPolicies.InteractiveAgentRequest,
                $"interactive:{request.UserId}:{request.AgentId}",
                "user",
                request.Channel.ToString().ToLowerInvariant(),
                "InteractiveIngressRateLimited",
                request.AgentId,
                request.UserId,
                cancellationToken);
            if (interactiveRateLimit is not null)
            {
                return interactiveRateLimit;
            }

            var gateway = httpContext.RequestServices.GetRequiredService<AgentSettingsGateway>();
            var accessResult = string.IsNullOrWhiteSpace(request.ChatSessionId)
                ? await AgentAccessHelpers.EnsureUserAgentAccessAsync(httpContext, gateway, request.AgentId, cancellationToken, forbiddenWhenUnassigned: true)
                : await AgentAccessHelpers.EnsureChatSessionAgentAccessAsync(httpContext, gateway, request.AgentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            var attachmentValidationError = MessageValidationHelpers.ValidateAttachments(request.Attachments, capacityPolicy);
            if (attachmentValidationError is not null)
            {
                return Results.BadRequest(attachmentValidationError);
            }

            var normalizedRequest = request;

            var routeBaseUrl = config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092";
            var sessionBaseUrl = config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093";
            var routeUrl = $"{routeBaseUrl.TrimEnd('/')}/api/route";

            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);

            if (normalizedRequest.Channel == ChannelKind.App)
            {
                using var resolvedResponse = await client.PostAsJsonAsync(
                    $"{sessionBaseUrl.TrimEnd('/')}/api/agents/{Uri.EscapeDataString(normalizedRequest.AgentId)}/chat-sessions/resolve",
                    new ChatSessionResolve(normalizedRequest.UserId, normalizedRequest.Channel, normalizedRequest.ChatSessionId, true), cancellationToken);
                if (!resolvedResponse.IsSuccessStatusCode) return await ForwardingHelpers.ToForwardedResponseAsync(resolvedResponse, cancellationToken);
                var resolved = await resolvedResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken);
                normalizedRequest = normalizedRequest with { ChatSessionId = resolved.GetProperty("chatSessionId").GetString() };
            }

            if (normalizedRequest.Channel == ChannelKind.App)
            {
                var compressionResponse = await client.GetAsync(
                    $"{sessionBaseUrl.TrimEnd('/')}/api/sessions/{Uri.EscapeDataString(normalizedRequest.AgentId)}/history-compressions/current?userId={Uri.EscapeDataString(normalizedRequest.UserId)}&channel=App{ChatSessionQuery.For(normalizedRequest.ChatSessionId)}",
                    cancellationToken);
                if (compressionResponse.IsSuccessStatusCode)
                {
                    if (await ForwardingHelpers.IsActiveHistoryCompressionResponseAsync(compressionResponse, cancellationToken))
                    {
                        return Results.Problem(
                            title: "Chat history compression in progress",
                            detail: "Wait for chat-history compression to finish before sending another message.",
                            statusCode: StatusCodes.Status409Conflict,
                            extensions: new Dictionary<string, object?> { ["code"] = "chat_history_compression_in_progress" });
                    }
                }
            }

            if (SessionResetHelpers.IsSessionResetCommand(normalizedRequest.Message))
            {
                var cleared = await ForwardingHelpers.ClearSessionAsync(client, sessionBaseUrl, normalizedRequest.AgentId, normalizedRequest.UserId, normalizedRequest.Channel, cancellationToken, normalizedRequest.ChatSessionId);
                await ForwardingHelpers.EmitAuditEventAsync(client, sessionBaseUrl, new AuditEvent(
                    EventId: Guid.NewGuid().ToString("N"),
                    Service: "OpenParrot.Connect",
                    Scope: OpenParrotSecurity.ScopeMessagesWrite,
                    Action: "SessionResetInbound",
                    AgentId: normalizedRequest.AgentId,
                    UserId: normalizedRequest.UserId,
                    Status: "success",
                    Details: $"deletedMessages={cleared.DeletedMessageCount}",
                    Timestamp: DateTimeOffset.UtcNow), cancellationToken);

                return Results.Ok(new
                {
                    reset = true,
                    message = SessionResetHelpers.BuildSessionResetConfirmationText(),
                    cleared.DeletedMessageCount,
                    cleared.ClearedAt
                });
            }

            normalizedRequest = normalizedRequest with
            {
                Attachments = await attachmentFileStore.PersistAsync(request.AgentId, request.Attachments, cancellationToken, request.UserId)
            };
            var routeResponse = await ForwardingHelpers.PostRouteRequestAsync(client, routeUrl, normalizedRequest, cancellationToken);
            if (!routeResponse.IsSuccessStatusCode)
            {
                await ForwardingHelpers.EmitAuditEventAsync(client, sessionBaseUrl, new AuditEvent(
                    EventId: Guid.NewGuid().ToString("N"),
                    Service: "OpenParrot.Connect",
                    Scope: OpenParrotSecurity.ScopeMessagesWrite,
                    Action: "RouteRequest",
                    AgentId: normalizedRequest.AgentId,
                    UserId: normalizedRequest.UserId,
                    Status: "failed",
                    Details: $"Route status={(int)routeResponse.StatusCode}",
                    Timestamp: DateTimeOffset.UtcNow), cancellationToken);

                if (routeResponse.StatusCode is System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.Conflict)
                {
                    return await ForwardingHelpers.ToForwardedResponseAsync(routeResponse, cancellationToken);
                }

                return Results.Problem(
                    detail: $"Routing failed with status {(int)routeResponse.StatusCode}.",
                    statusCode: StatusCodes.Status502BadGateway,
                    title: "Unable to route request");
            }

            var payload = await routeResponse.Content.ReadFromJsonAsync<RoutedRequest>(cancellationToken);
            await ForwardingHelpers.EmitAuditEventAsync(client, sessionBaseUrl, new AuditEvent(
                EventId: Guid.NewGuid().ToString("N"),
                Service: "OpenParrot.Connect",
                Scope: OpenParrotSecurity.ScopeMessagesWrite,
                Action: "RouteRequest",
                AgentId: normalizedRequest.AgentId,
                UserId: normalizedRequest.UserId,
                Status: "success",
                Details: $"requestId={payload?.RequestId ?? "unknown"}",
                Timestamp: DateTimeOffset.UtcNow), cancellationToken);

            return Results.Accepted($"/api/messages/{payload?.RequestId ?? "unknown"}", payload);
        })
        .WithName("ReceiveInboundMessage")
        .WithOpenParrot(m =>
        {
            m.Summary = "List api messages";
            m.Tags = new List<string>
            {
                "api",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeMessagesWrite);
        });
    }
}
