using OpenParrot.Route.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Route.Services.Endpoints;

/// <summary>
/// Owns the route-queue routes:
/// <list type="bullet">
///   <item><c>POST /api/route</c> \u2014 enqueue an agent request (idempotent).</item>
///   <item><c>GET /api/route/{agentId}/next</c> \u2014 retired internal dequeue contract (409).</item>
/// </list>
/// </summary>
internal sealed class RouteQueueEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/route/chat-activity", async (ChatSessionActivityRequest request, RouteQueue queue, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.UserId) || request.ChatSessionIds is null || request.ChatSessionIds.Count > 100) return Results.BadRequest();
            return Results.Ok(await queue.GetActiveChatIdsAsync(request.UserId, request.ChatSessionIds, ct));
        })
            .RequireScope(OpenParrotSecurity.ScopeRouteRead).WithName("GetChatActivity")
            .WithOpenParrot(m => { m.Summary = "List active chat IDs for a user"; m.Internal = true; m.RequiredScopes.Add(OpenParrotSecurity.ScopeRouteRead); m.AllowedInternalServices.Add(OpenParrotServicePrincipals.Connect); m.AllowedInternalServices.Add(OpenParrotServicePrincipals.LegacyInternal); });

        routes.MapPost("/api/route", async (
            HttpContext httpContext,
            AgentRequest request,
            RouteQueue queue,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeRouteWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.IsNullOrWhiteSpace(request.AgentId) || string.IsNullOrWhiteSpace(request.UserId) || !MessageContentHelpers.HasMessageContent(request.Message, request.Attachments))
            {
                return Results.BadRequest("agentId, userId and either message or attachments are required.");
            }

            var idempotencyKey = OpenParrotSecurity.NormalizeIdempotencyKey(httpContext.Request.Headers[OpenParrotSecurity.IdempotencyKeyHeader].ToString())
                ?? OpenParrotSecurity.NormalizeIdempotencyKey(request.CorrelationId);

            RouteEnqueueResult enqueueResult;
            try
            {
                enqueueResult = await queue.EnqueueAsync(request, idempotencyKey, cancellationToken);
            }
            catch (UsageLimitExceededException ex)
            {
                return UsageLimitExceededException.ToProblemResult(ex.Status);
            }
            catch (RouteIdempotencyConflictException)
            {
                return Results.Conflict("Idempotency key was already used for a different route request.");
            }
            catch (InvalidStandaloneDelegationContextException ex)
            {
                return Results.BadRequest(ex.Message);
            }
            catch (RouteScopeLockedException ex)
            {
                return Results.Problem(
                    title: "Conversation is locked",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status409Conflict,
                    extensions: new Dictionary<string, object?> { ["code"] = ex.Code });
            }

            var routed = enqueueResult.Request;

            var sessionBaseUrl = config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093";
            var auditEvent = new AuditEvent(
                EventId: Guid.NewGuid().ToString("N"),
                Service: "OpenParrot.Route",
                Scope: OpenParrotSecurity.ScopeRouteWrite,
                Action: "Enqueue",
                AgentId: request.AgentId,
                UserId: request.UserId,
                Status: enqueueResult.IsDuplicate ? "duplicate" : "success",
                Details: enqueueResult.IsDuplicate ? $"requestId={routed.RequestId}; idempotency=duplicate" : $"requestId={routed.RequestId}",
                Timestamp: DateTimeOffset.UtcNow);
            await AuditEventHelpers.EmitAuditEventAsync(httpClientFactory, config, sessionBaseUrl, auditEvent, cancellationToken);

            return Results.Accepted($"/api/route/{routed.AgentId}/next", routed);
        })
        .WithName("RouteRequest")
        .WithOpenParrot(m =>
        {
            m.Summary = "Enqueue a new agent request";
            m.Description = "Internal Connect-to-Route queue ingress. Idempotent via the `Idempotency-Key` header or `correlationId` " +
                            "in the body. Returns 202 with the routed request; 409 on idempotency-key reuse " +
                            "with a different payload.";
            m.Tags = new List<string> { "route" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeRouteWrite);
            m.Internal = true;
        });

        routes.MapPost("/api/route/history-compression-gates", async (
            HttpContext httpContext,
            HistoryCompressionGateRequest request,
            RouteQueue queue,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeRouteWrite);
            if (authResult is not null) return authResult;
            if (request.Channel != ChannelKind.App || string.IsNullOrWhiteSpace(request.OperationId))
            {
                return Results.BadRequest("An App scope and operationId are required.");
            }
            try
            {
                await queue.AcquireCompressionGateAsync(request, cancellationToken);
                return Results.NoContent();
            }
            catch (RouteScopeLockedException ex)
            {
                return Results.Problem(detail: ex.Message, statusCode: 409,
                    extensions: new Dictionary<string, object?> { ["code"] = ex.Code });
            }
        }).WithTags("route", "internal").WithOpenParrot(m =>
        {
            m.Summary = "Acquire a history-compression run gate";
            m.Internal = true;
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeRouteWrite);
            m.AllowedInternalServices.Add(OpenParrotServicePrincipals.Connect);
            m.AllowedInternalServices.Add(OpenParrotServicePrincipals.LegacyInternal);
        });

        routes.MapDelete("/api/route/history-compression-gates/{operationId}", async (
            HttpContext httpContext,
            string operationId,
            RouteQueue queue,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeRouteWrite);
            if (authResult is not null) return authResult;
            await queue.ReleaseCompressionGateAsync(operationId, cancellationToken);
            return Results.NoContent();
        }).WithTags("route", "internal").WithOpenParrot(m =>
        {
            m.Summary = "Release a history-compression run gate";
            m.Internal = true;
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeRouteWrite);
            m.AllowedInternalServices.Add(OpenParrotServicePrincipals.Connect);
            m.AllowedInternalServices.Add(OpenParrotServicePrincipals.Route);
            m.AllowedInternalServices.Add(OpenParrotServicePrincipals.LegacyInternal);
        });

        routes.MapGet("/api/route/{agentId}/next", (
            HttpContext httpContext,
            string agentId,
            IConfiguration config) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeRouteRead);
            if (authResult is not null) return authResult;

            return Results.Problem(
                title: "Internal dequeue endpoint retired",
                detail: "Route processes queued requests with durable claims and acknowledgement. This endpoint no longer retrieves work.",
                statusCode: StatusCodes.Status409Conflict,
                extensions: new Dictionary<string, object?> { ["code"] = "route_dequeue_retired" });
        })
        .WithName("DequeueNextRequest")
        .ProducesProblem(StatusCodes.Status409Conflict)
        .WithOpenParrot(m =>
        {
            m.Summary = "Retired internal dequeue endpoint";
            m.Description = "Authenticated calls return 409 with code route_dequeue_retired without reading or modifying queue items or activity. " +
                            "RouteWorker claims and acknowledges work directly in PostgreSQL. The legacy queue Location is not a status endpoint.";
            m.Tags = new List<string> { "route" };
            m.Internal = true;
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeRouteRead);
        });

    }
}
