using System.Net.Http.Json;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the <c>/api/tasks</c> and <c>/api/sessions/{agentId}/...</c> routes.
/// Tasks are proxied to the Session service after agent-access checks;
/// session messages / runtime-info are also proxied to Session.
/// </summary>
internal sealed class TaskEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/tasks", async (
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            AgentSettingsGateway store,
            string? userId,
            string? agentId,
            AgentTaskStatus? status,
            int? limit,
            string? cursor,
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

            if (!string.IsNullOrWhiteSpace(agentId))
            {
                var targetAccessResult = await AgentAccessHelpers.EnsureUserAgentAccessForTaskUserAsync(httpContext, store, agentId, userId, cancellationToken);
                if (targetAccessResult is not null)
                {
                    return principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin
                        ? (IResult)Results.Ok(new CursorPage<AgentTask>([]))
                        : (IResult)targetAccessResult;
                }
            }

            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                var allowedAgentIds = await AgentAccessHelpers.GetAllowedUserAgentIdsAsync(store, userId, cancellationToken);
                if (!string.IsNullOrWhiteSpace(agentId) && !allowedAgentIds.Contains(agentId))
                {
                    return (IResult)Results.Ok(new CursorPage<AgentTask>([]));
                }

                var client = ForwardingHelpers.CreateInternalClient(httpClientFactory, config);
                var response = await client.GetAsync(
                    ForwardingHelpers.BuildTaskListUrl(config, userId, agentId, status, limit, cursor),
                    cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    return (IResult)await ForwardingHelpers.ToForwardedResponseAsync(response, cancellationToken);
                }

                var tasks = await response.Content.ReadFromJsonAsync<CursorPage<AgentTask>>(ForwardingHelpers.CreateSessionJsonOptions(), cancellationToken);
                return (IResult)Results.Ok(new CursorPage<AgentTask>(
                    tasks?.Items.Where(task => allowedAgentIds.Contains(task.AgentId)).ToArray() ?? [],
                    tasks?.NextCursor));
            }

            return (IResult)await ForwardingHelpers.ForwardSessionGetAsync<CursorPage<AgentTask>>(
                httpClientFactory,
                config,
                ForwardingHelpers.BuildTaskListUrl(config, userId, agentId, status, limit, cursor),
                cancellationToken);
        })
        .WithName("ListTasksViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "List api tasks";
            m.Tags = new List<string>
            {
                "api",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapGet("/api/tasks/{taskId}", async (
            HttpContext httpContext,
            string taskId,
            string? userId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            AgentSettingsGateway store,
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

            var task = await ForwardingHelpers.GetSessionTaskAsync(httpClientFactory, config, taskId, userId, cancellationToken);
            if (task is null)
            {
                return (IResult)Results.NotFound();
            }

            var accessResult = await AgentAccessHelpers.EnsureUserAgentAccessForTaskUserAsync(httpContext, store, task.AgentId, userId, cancellationToken);
            if (accessResult is not null)
            {
                return (IResult)accessResult;
            }

            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                return (IResult)Results.Ok(task);
            }

            return (IResult)Results.Ok(task);
        })
        .WithName("GetTaskViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get taskId";
            m.Tags = new List<string>
            {
                "{taskId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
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
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            AgentSettingsGateway store,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                return (IResult)authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            userId = string.IsNullOrWhiteSpace(chatSessionId) ? PrincipalHelpers.ResolveEffectiveTaskUserId(principal, userId) : principal?.UserId;

            if (string.IsNullOrWhiteSpace(userId))
            {
                return (IResult)Results.BadRequest("userId is required.");
            }

            var accessResult = string.IsNullOrWhiteSpace(chatSessionId)
                ? await AgentAccessHelpers.EnsureUserAgentAccessAsync(httpContext, store, agentId, cancellationToken)
                : await AgentAccessHelpers.EnsureChatSessionAgentAccessAsync(httpContext, store, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return (IResult)accessResult;
            }

            var url = $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/sessions/{Uri.EscapeDataString(agentId)}/messages?userId={Uri.EscapeDataString(userId)}{ChatSessionQuery.For(chatSessionId)}";
            if (channel is not null)
            {
                url += $"&channel={Uri.EscapeDataString(channel.Value.ToString())}";
            }

            if (limit is not null && limit.Value > 0)
            {
                url += $"&limit={limit.Value}";
            }

            if (afterSequence is > 0)
            {
                url += $"&afterSequence={afterSequence.Value}";
            }
            if (!string.IsNullOrWhiteSpace(cursor))
            {
                url += $"&cursor={Uri.EscapeDataString(cursor)}";
            }

            return (IResult)await ForwardingHelpers.ForwardSessionGetAsync<CursorPage<SessionMessage>>(
                httpClientFactory,
                config,
                url,
                cancellationToken);
        })
        .WithName("GetSessionMessagesViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId messages";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapDelete("/api/sessions/{agentId}/messages", async (
            HttpContext httpContext,
            string agentId,
            string? chatSessionId,
            string? userId,
            ChannelKind channel,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            AgentSettingsGateway store,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return (IResult)authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            userId = string.IsNullOrWhiteSpace(chatSessionId) ? PrincipalHelpers.ResolveEffectiveTaskUserId(principal, userId) : principal?.UserId;

            if (string.IsNullOrWhiteSpace(userId))
            {
                return (IResult)Results.BadRequest("userId is required.");
            }

            var accessResult = string.IsNullOrWhiteSpace(chatSessionId)
                ? await AgentAccessHelpers.EnsureUserAgentAccessAsync(httpContext, store, agentId, cancellationToken)
                : await AgentAccessHelpers.EnsureChatSessionAgentAccessAsync(httpContext, store, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return (IResult)accessResult;
            }

            var client = ForwardingHelpers.CreateInternalClient(httpClientFactory, config);
            using var response = await client.DeleteAsync(
                $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/sessions/{Uri.EscapeDataString(agentId)}/messages?userId={Uri.EscapeDataString(userId)}&channel={Uri.EscapeDataString(channel.ToString())}{ChatSessionQuery.For(chatSessionId)}",
                cancellationToken);

            return (IResult)await ForwardingHelpers.ToForwardedResultAsync<SessionClearResult>(response, cancellationToken);
        })
        .WithName("ClearSessionMessagesViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId messages";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        routes.MapDelete("/api/sessions/{agentId}/messages/{messageId}/pair", async (
            HttpContext httpContext,
            string agentId,
            string messageId,
            string? chatSessionId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            AgentSettingsGateway agents,
            CancellationToken cancellationToken) =>
        {
            var denied = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (denied is not null) return denied;
            var userId = OpenParrotPrincipal.From(httpContext)?.UserId;
            if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(chatSessionId) || string.IsNullOrWhiteSpace(messageId))
                return Results.BadRequest("chatSessionId and messageId are required.");
            denied = await AgentAccessHelpers.EnsureChatSessionAgentAccessAsync(httpContext, agents, agentId, cancellationToken);
            if (denied is not null) return denied;

            var client = ForwardingHelpers.CreateInternalClient(httpClientFactory, config);
            var sessionBase = UrlHelpers.ResolveSessionBaseUrl(config);
            var routeBase = (config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092").TrimEnd('/');
            // Resolve ownership before taking the Route gate so a foreign chat cannot be locked.
            using var resolved = await client.PostAsJsonAsync(
                $"{sessionBase}/api/agents/{Uri.EscapeDataString(agentId)}/chat-sessions/resolve",
                new ChatSessionResolve(userId, ChannelKind.App, chatSessionId), cancellationToken);
            if (!resolved.IsSuccessStatusCode)
                return await ForwardingHelpers.ToForwardedResponseAsync(resolved, cancellationToken);

            var gate = "pair-delete-" + Guid.NewGuid().ToString("N");
            using var locked = await client.PostAsJsonAsync(
                $"{routeBase}/api/route/history-compression-gates",
                new HistoryCompressionGateRequest(agentId, userId, ChannelKind.App, gate, chatSessionId), cancellationToken);
            if (!locked.IsSuccessStatusCode)
                return await ForwardingHelpers.ToForwardedResponseAsync(locked, cancellationToken);

            // An unknown transport outcome retains the bounded gate for operator inspection.
            using var response = await client.DeleteAsync(
                $"{sessionBase}/api/sessions/{Uri.EscapeDataString(agentId)}/messages/{Uri.EscapeDataString(messageId)}/pair?userId={Uri.EscapeDataString(userId)}&chatSessionId={Uri.EscapeDataString(chatSessionId)}",
                cancellationToken);
            using var release = await client.DeleteAsync(
                $"{routeBase}/api/route/history-compression-gates/{Uri.EscapeDataString(gate)}", CancellationToken.None);
            release.EnsureSuccessStatusCode();
            return await ForwardingHelpers.ToForwardedResponseAsync(response, cancellationToken);
        })
        .Produces(204).Produces(400).Produces(403).Produces(404).Produces(409)
        .WithName("DeleteSessionMessagePairViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Delete a complete question-and-answer pair from an owned App chat";
            m.Tags = new List<string> { "sessions", "messages" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        routes.MapGet("/api/sessions/{agentId}/runtime-info", async (
            HttpContext httpContext,
            string agentId,
            string? chatSessionId,
            string? userId,
            ChannelKind channel,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            AgentSettingsGateway store,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                return (IResult)authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            userId = string.IsNullOrWhiteSpace(chatSessionId) ? PrincipalHelpers.ResolveEffectiveTaskUserId(principal, userId) : principal?.UserId;

            if (string.IsNullOrWhiteSpace(userId))
            {
                return (IResult)Results.BadRequest("userId is required.");
            }

            var accessResult = string.IsNullOrWhiteSpace(chatSessionId)
                ? await AgentAccessHelpers.EnsureUserAgentAccessAsync(httpContext, store, agentId, cancellationToken)
                : await AgentAccessHelpers.EnsureChatSessionAgentAccessAsync(httpContext, store, agentId, cancellationToken);
            if (accessResult is not null)
            {
                return (IResult)accessResult;
            }

            var client = ForwardingHelpers.CreateInternalClient(httpClientFactory, config);
            using var response = await client.GetAsync(
                $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/sessions/{Uri.EscapeDataString(agentId)}/runtime-info?userId={Uri.EscapeDataString(userId)}&channel={Uri.EscapeDataString(channel.ToString())}{ChatSessionQuery.For(chatSessionId)}",
                cancellationToken);

            return (IResult)await ForwardingHelpers.ToForwardedResultAsync<SessionRuntimeInfo>(response, cancellationToken);
        })
        .WithName("GetSessionRuntimeInfoViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get agentId runtime-info";
            m.Tags = new List<string>
            {
                "{agentId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapPost("/api/tasks", async (
            HttpContext httpContext,
            AgentTaskCreate request,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            AgentSettingsGateway store,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return (IResult)authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            var effectiveTaskUserId = PrincipalHelpers.ResolveEffectiveTaskUserId(principal, request.UserId);
            request = request with { UserId = effectiveTaskUserId };

            if (string.IsNullOrWhiteSpace(request.UserId) || string.IsNullOrWhiteSpace(request.AgentId))
            {
                return (IResult)Results.BadRequest("userId and agentId are required.");
            }

            var accessResult = await AgentAccessHelpers.EnsureUserAgentAccessForTaskUserAsync(httpContext, store, request.AgentId, request.UserId, cancellationToken);
            if (accessResult is not null)
            {
                return (IResult)accessResult;
            }

            return (IResult)await ForwardingHelpers.ForwardSessionWriteAsync<AgentTaskCreate, AgentTask>(
                httpClientFactory,
                config,
                HttpMethod.Post,
                $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/tasks",
                request,
                cancellationToken,
                createdLocation: task => $"/api/tasks/{task.TaskId}?userId={Uri.EscapeDataString(task.UserId)}");
        })
        .WithName("CreateTaskViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "List api tasks";
            m.Tags = new List<string>
            {
                "api",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        routes.MapPut("/api/tasks/{taskId}", async (
            HttpContext httpContext,
            string taskId,
            AgentTaskBacklogUpdate request,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            AgentSettingsGateway store,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return (IResult)authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            var effectiveTaskUserId = PrincipalHelpers.ResolveEffectiveTaskUserId(principal, request.UserId);
            request = request with { UserId = effectiveTaskUserId };

            if (string.IsNullOrWhiteSpace(request.UserId) || string.IsNullOrWhiteSpace(request.AgentId))
            {
                return (IResult)Results.BadRequest("userId and agentId are required.");
            }

            var existingTask = await ForwardingHelpers.GetSessionTaskAsync(httpClientFactory, config, taskId, request.UserId, cancellationToken);
            if (existingTask is null)
            {
                return (IResult)Results.NotFound();
            }

            var currentAccessResult = await AgentAccessHelpers.EnsureUserAgentAccessForTaskUserAsync(httpContext, store, existingTask.AgentId, request.UserId, cancellationToken);
            if (currentAccessResult is not null)
            {
                return (IResult)currentAccessResult;
            }

            var targetAccessResult = await AgentAccessHelpers.EnsureUserAgentAccessForTaskUserAsync(httpContext, store, request.AgentId, request.UserId, cancellationToken);
            if (targetAccessResult is not null)
            {
                return (IResult)targetAccessResult;
            }

            return (IResult)await ForwardingHelpers.ForwardSessionWriteAsync<AgentTaskBacklogUpdate, AgentTask>(
                httpClientFactory,
                config,
                HttpMethod.Put,
                $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/tasks/{Uri.EscapeDataString(taskId)}",
                request,
                cancellationToken);
        })
        .WithName("UpdateTaskViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get taskId";
            m.Tags = new List<string>
            {
                "{taskId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        routes.MapDelete("/api/tasks/{taskId}", async (
            HttpContext httpContext,
            string taskId,
            string? userId,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            AgentSettingsGateway store,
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

            var task = await ForwardingHelpers.GetSessionTaskAsync(httpClientFactory, config, taskId, userId, cancellationToken);
            if (task is null)
            {
                return (IResult)Results.NotFound();
            }

            var accessResult = await AgentAccessHelpers.EnsureUserAgentAccessForTaskUserAsync(httpContext, store, task.AgentId, userId, cancellationToken);
            if (accessResult is not null)
            {
                return (IResult)accessResult;
            }

            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                // Keep the same immediate-not-found semantics for non-admin users after the target-user check above.
            }

            return (IResult)await ForwardingHelpers.ForwardSessionDeleteAsync(
                httpClientFactory,
                config,
                $"{UrlHelpers.ResolveSessionBaseUrl(config)}/api/tasks/{Uri.EscapeDataString(taskId)}?userId={Uri.EscapeDataString(userId)}",
                cancellationToken);
        })
        .WithName("DeleteTaskViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get taskId";
            m.Tags = new List<string>
            {
                "{taskId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        routes.MapPost("/api/tasks/{taskId}/dispatch", async (
            HttpContext httpContext,
            string taskId,
            AgentTaskDispatchRequest request,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            AgentSettingsGateway store,
            ConnectIngressRateLimiter ingressRateLimiter,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return (IResult)authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            var effectiveTaskUserId = PrincipalHelpers.ResolveEffectiveTaskUserId(principal, request.UserId);
            request = request with { UserId = effectiveTaskUserId };

            if (string.IsNullOrWhiteSpace(request.UserId))
            {
                return (IResult)Results.BadRequest("userId is required.");
            }

            var existingTask = await ForwardingHelpers.GetSessionTaskAsync(httpClientFactory, config, taskId, request.UserId, cancellationToken);
            if (existingTask is null)
            {
                return (IResult)Results.NotFound();
            }

            var dispatchRateLimit = await IngressRateLimitHelpers.EnforceHttpIngressRateLimitAsync(
                httpContext,
                ingressRateLimiter,
                httpClientFactory,
                config,
                ConnectIngressRateLimitPolicies.TaskDispatch,
                $"task-dispatch:{request.UserId}:{existingTask.AgentId}",
                "user",
                "web",
                "TaskDispatchRateLimited",
                existingTask.AgentId,
                request.UserId,
                cancellationToken);
            if (dispatchRateLimit is not null)
            {
                return (IResult)dispatchRateLimit;
            }

            var accessResult = await AgentAccessHelpers.EnsureUserAgentAccessForTaskUserAsync(httpContext, store, existingTask.AgentId, request.UserId, cancellationToken);
            if (accessResult is not null)
            {
                return (IResult)accessResult;
            }

            var internalClient = ForwardingHelpers.CreateInternalClient(httpClientFactory, config);
            var sessionBaseUrl = UrlHelpers.ResolveSessionBaseUrl(config);
            var routeBaseUrl = config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092";

            var dispatchResponse = await internalClient.PostAsJsonAsync(
                $"{sessionBaseUrl}/api/tasks/{Uri.EscapeDataString(taskId)}/dispatch",
                request,
                cancellationToken);
            if (!dispatchResponse.IsSuccessStatusCode)
            {
                return (IResult)await ForwardingHelpers.ToForwardedResponseAsync(dispatchResponse, cancellationToken);
            }

            var task = await dispatchResponse.Content.ReadFromJsonAsync<AgentTask>(ForwardingHelpers.CreateSessionJsonOptions(), cancellationToken);
            if (task is null)
            {
                return (IResult)Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Task dispatch failed", detail: "Session returned an empty dispatch payload.");
            }

            var routeResponse = await internalClient.PostAsJsonAsync(
                $"{routeBaseUrl.TrimEnd('/')}/api/route",
                new AgentRequest(
                    AgentId: task.AgentId,
                    UserId: task.UserId,
                    Message: ForwardingHelpers.BuildTaskPrompt(task),
                    Channel: ChannelKind.Web,
                    RequestedAt: DateTimeOffset.UtcNow,
                    CorrelationId: AgentTaskCorrelation.Build(task.TaskId)),
                cancellationToken);

            if (!routeResponse.IsSuccessStatusCode)
            {
                await internalClient.PostAsJsonAsync(
                    $"{sessionBaseUrl}/api/tasks/{Uri.EscapeDataString(taskId)}/revert-dispatch",
                    request,
                    cancellationToken);

                if (routeResponse.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                {
                    return (IResult)await ForwardingHelpers.ToForwardedResponseAsync(routeResponse, cancellationToken);
                }

                return (IResult)Results.Problem(
                    detail: $"Routing failed with status {(int)routeResponse.StatusCode}.",
                    statusCode: StatusCodes.Status502BadGateway,
                    title: "Unable to dispatch task");
            }

            return (IResult)Results.Ok(task);
        })
        .WithName("DispatchTaskViaConnect")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get taskId dispatch";
            m.Tags = new List<string>
            {
                "{taskId}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });
    }
}
