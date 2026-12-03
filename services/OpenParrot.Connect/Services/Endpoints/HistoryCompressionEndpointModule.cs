using System.Net.Http.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed class HistoryCompressionEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/sessions/{agentId}/history-compressions", async (
            string agentId,
            string? chatSessionId,
            string? userId,
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeMessagesWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var effectiveUserId = string.IsNullOrWhiteSpace(chatSessionId) ? ResolveUserId(httpContext, userId) : OpenParrotPrincipal.From(httpContext)?.UserId;
            if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(effectiveUserId))
            {
                return Results.BadRequest("agentId and userId are required.");
            }

            var gateway = httpContext.RequestServices.GetRequiredService<AgentSettingsGateway>();
            var accessResult = string.IsNullOrWhiteSpace(chatSessionId)
                ? await AgentAccessHelpers.EnsureUserAgentAccessAsync(httpContext, gateway, agentId, cancellationToken, forbiddenWhenUnassigned: true)
                : await AgentAccessHelpers.EnsureChatSessionAgentAccessAsync(httpContext, gateway, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            var sessionBaseUrl = (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/');
            var routeBaseUrl = (config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092").TrimEnd('/');
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            var operationId = Guid.NewGuid().ToString("N");
            var startResponse = await client.PostAsJsonAsync(
                $"{sessionBaseUrl}/api/sessions/{Uri.EscapeDataString(agentId)}/history-compressions",
                new HistoryCompressionStartRequest(effectiveUserId, ChannelKind.App, operationId, DateTimeOffset.UtcNow, ChatSessionId: chatSessionId),
                cancellationToken);
            if (!startResponse.IsSuccessStatusCode)
            {
                return await ForwardingHelpers.ToForwardedResponseAsync(startResponse, cancellationToken);
            }

            var operation = await startResponse.Content.ReadFromJsonAsync<HistoryCompressionOperation>(
                ForwardingHelpers.CreateSessionJsonOptions(), cancellationToken);
            if (operation is null)
            {
                return Results.Problem("Session returned an invalid compression operation.", statusCode: 502);
            }

            var gateResponse = await client.PostAsJsonAsync(
                $"{routeBaseUrl}/api/route/history-compression-gates",
                new HistoryCompressionGateRequest(agentId, effectiveUserId, ChannelKind.App, operation.OperationId, ChatSessionId: operation.ChatSessionId),
                cancellationToken);
            if (!gateResponse.IsSuccessStatusCode)
            {
                if (string.Equals(operation.OperationId, operationId, StringComparison.Ordinal))
                {
                    await client.PostAsJsonAsync(
                        $"{sessionBaseUrl}/api/history-compressions/{operationId}/fail",
                        new HistoryCompressionFailureRequest(
                            "chat_not_idle", "Wait for queued agent activity to finish before compressing chat history.", DateTimeOffset.UtcNow),
                        CancellationToken.None);
                }
                return await ForwardingHelpers.ToForwardedResponseAsync(gateResponse, cancellationToken);
            }

            if (string.Equals(operation.OperationId, operationId, StringComparison.Ordinal))
            {
                var work = new AgentRequest(
                    agentId,
                    effectiveUserId,
                    "Compress chat history",
                    ChannelKind.App,
                    DateTimeOffset.UtcNow,
                    CorrelationId: operationId,
                    SuppressUserVisibleOutput: true,
                    PersistRequestMessageToSession: false,
                    LoadConversationHistory: false,
                    Purpose: AgentRequestPurpose.HistoryCompression,
                    HistoryCompressionOperationId: operationId, ChatSessionId: operation.ChatSessionId);
                var routeResponse = await ForwardingHelpers.PostRouteRequestAsync(
                    client, $"{routeBaseUrl}/api/route", work, cancellationToken,
                    preserveInternalRequestFields: true);
                if (!routeResponse.IsSuccessStatusCode)
                {
                    await client.DeleteAsync(
                        $"{routeBaseUrl}/api/route/history-compression-gates/{Uri.EscapeDataString(operationId)}",
                        CancellationToken.None);
                    await client.PostAsJsonAsync(
                        $"{sessionBaseUrl}/api/history-compressions/{operationId}/fail",
                        new HistoryCompressionFailureRequest(
                            "enqueue_failed", "Compression could not be queued. Chat history was not changed.", DateTimeOffset.UtcNow),
                        CancellationToken.None);
                    return Results.Problem("Compression could not be queued.", statusCode: 502);
                }
            }

            return Results.Json(operation, statusCode: StatusCodes.Status202Accepted);
        })
        .WithTags("Session history compression")
        .WithOpenParrot(m =>
        {
            m.Summary = "Start history compression for an owned session";
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeMessagesWrite);
        })
        .Produces<HistoryCompressionOperation>(StatusCodes.Status202Accepted)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status409Conflict);

        routes.MapGet("/api/sessions/{agentId}/history-compressions/current", async (
            string agentId,
            string? chatSessionId,
            string? userId,
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeSessionsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var effectiveUserId = string.IsNullOrWhiteSpace(chatSessionId) ? ResolveUserId(httpContext, userId) : OpenParrotPrincipal.From(httpContext)?.UserId;
            if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(effectiveUserId))
            {
                return Results.BadRequest("agentId and userId are required.");
            }

            var gateway = httpContext.RequestServices.GetRequiredService<AgentSettingsGateway>();
            var accessResult = string.IsNullOrWhiteSpace(chatSessionId)
                ? await AgentAccessHelpers.EnsureUserAgentAccessAsync(httpContext, gateway, agentId, cancellationToken, forbiddenWhenUnassigned: true)
                : await AgentAccessHelpers.EnsureChatSessionAgentAccessAsync(httpContext, gateway, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return accessResult;
            }

            var sessionBaseUrl = (config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093").TrimEnd('/');
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            var response = await client.GetAsync(
                $"{sessionBaseUrl}/api/sessions/{Uri.EscapeDataString(agentId)}/history-compressions/current?userId={Uri.EscapeDataString(effectiveUserId)}&channel=App{ChatSessionQuery.For(chatSessionId)}",
                cancellationToken);
            return await ForwardingHelpers.ToForwardedResponseAsync(response, cancellationToken);
        })
        .WithTags("Session history compression")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get current history compression for an owned session";
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
        })
        .Produces<HistoryCompressionOperation>()
        .Produces(StatusCodes.Status204NoContent);
    }

    private static string? ResolveUserId(HttpContext context, string? requestedUserId)
    {
        var principal = OpenParrotPrincipal.From(context);
        return PrincipalHelpers.ResolveEffectiveTaskUserId(principal, requestedUserId);
    }
}
