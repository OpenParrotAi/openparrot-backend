using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the <c>/api/channels/telegram/*</c> routes. Connect is the Telegram
/// integration point: receives inbound messages from internal channels,
/// queues outbound messages, drives chat-action indicators, and (for legacy
/// callers) returns 400 on the deprecated webhook routes.
/// </summary>
internal sealed class TelegramChannelEndpointModule : IEndpointModule
{
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/channels/telegram/inbound", async (
            HttpContext httpContext,
            TelegramInboundMessage inbound,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            TelegramAgentCatalog telegramAgentCatalog,
            AgentSettingsGateway settingsGateway,
            TelegramDeliveryQueue deliveryQueue,
            TelegramDeliveryService telegramDeliveryService,
            AttachmentFileStore attachmentFileStore,
            OpenParrotCapacityPolicyOptions capacityPolicy,
            ConnectIngressRateLimiter ingressRateLimiter,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeTelegramInbound);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.IsNullOrWhiteSpace(inbound.AgentId) || !MessageValidationHelpers.HasMessageContent(inbound.Text, inbound.Attachments))
            {
                return Results.BadRequest("agentId and either text or attachments are required.");
            }

            var telegramInboundRateLimit = await IngressRateLimitHelpers.EnforceHttpIngressRateLimitAsync(
                httpContext,
                ingressRateLimiter,
                httpClientFactory,
                config,
                ConnectIngressRateLimitPolicies.TelegramInboundChat,
                $"telegram-inbound:{inbound.AgentId}:{inbound.ChatId}",
                "chat",
                "telegram",
                "TelegramInboundRateLimited",
                inbound.AgentId,
                inbound.ChatId.ToString(),
                cancellationToken);
            if (telegramInboundRateLimit is not null)
            {
                return telegramInboundRateLimit;
            }

            var attachmentValidationError = MessageValidationHelpers.ValidateAttachments(inbound.Attachments, capacityPolicy);
            if (attachmentValidationError is not null)
            {
                return Results.BadRequest(attachmentValidationError);
            }

            var binding = await telegramAgentCatalog.GetAsync(inbound.AgentId, cancellationToken);
            if (binding is null)
            {
                return Results.BadRequest("agentId is not configured for Telegram inbound.");
            }

            var resolvedUserId = binding.ResolveUserId(inbound.ChatId);
            if (string.IsNullOrWhiteSpace(resolvedUserId))
            {
                return Results.BadRequest("chatId is not allowed for the agent Telegram binding.");
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.Client
                && (!OpenParrotSecurity.ClientCanActForUser(principal, resolvedUserId)
                    || !OpenParrotSecurity.ClientCanAccessAgent(principal, inbound.AgentId)))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!await SessionResetHelpers.IsUserAssignedToAgentAsync(settingsGateway, resolvedUserId, inbound.AgentId, cancellationToken))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var typingOperationId = Guid.NewGuid().ToString("N");
            var normalizedAttachments = await attachmentFileStore.PersistAsync(inbound.AgentId, inbound.Attachments, cancellationToken, resolvedUserId);
            var request = new AgentRequest(
                AgentId: inbound.AgentId,
                UserId: resolvedUserId,
                Message: inbound.Text ?? string.Empty,
                Channel: ChannelKind.Telegram,
                RequestedAt: DateTimeOffset.UtcNow,
                CorrelationId: typingOperationId,
                Attachments: normalizedAttachments);

            var routeBaseUrl = config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092";
            var sessionBaseUrl = config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093";
            var routeUrl = $"{routeBaseUrl.TrimEnd('/')}/api/route";

            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);

            if (SessionResetHelpers.IsSessionResetCommand(inbound.Text))
            {
                var cleared = await ForwardingHelpers.ClearSessionAsync(client, sessionBaseUrl, inbound.AgentId, resolvedUserId, ChannelKind.Telegram, cancellationToken);
                await SessionResetHelpers.QueueTelegramResetConfirmationAsync(deliveryQueue, inbound.AgentId, inbound.ChatId, binding?.ParseMode, cancellationToken);
                await ForwardingHelpers.EmitAuditEventAsync(client, sessionBaseUrl, new AuditEvent(
                    EventId: Guid.NewGuid().ToString("N"),
                    Service: "OpenParrot.Connect",
                    Scope: OpenParrotSecurity.ScopeTelegramInbound,
                    Action: "TelegramSessionReset",
                    AgentId: inbound.AgentId,
                    UserId: resolvedUserId,
                    Status: "success",
                    Details: $"chatId={inbound.ChatId}; deletedMessages={cleared.DeletedMessageCount}",
                    Timestamp: DateTimeOffset.UtcNow), cancellationToken);

                return Results.Ok(new { ok = true, reset = true, cleared.DeletedMessageCount, cleared.ClearedAt });
            }

            await TelegramFlowHelpers.StartTelegramTypingAsync(telegramDeliveryService, inbound.AgentId, inbound.ChatId, typingOperationId, cancellationToken);

            var routeResponse = await ForwardingHelpers.PostRouteRequestAsync(client, routeUrl, request, cancellationToken);
            if (!routeResponse.IsSuccessStatusCode)
            {
                await TelegramFlowHelpers.StopTelegramTypingAsync(telegramDeliveryService, typingOperationId, cancellationToken);
                await ForwardingHelpers.EmitAuditEventAsync(client, sessionBaseUrl, new AuditEvent(
                    EventId: Guid.NewGuid().ToString("N"),
                    Service: "OpenParrot.Connect",
                    Scope: OpenParrotSecurity.ScopeTelegramInbound,
                    Action: "TelegramInbound",
                    AgentId: inbound.AgentId,
                    UserId: resolvedUserId,
                    Status: "failed",
                    Details: $"chatId={inbound.ChatId}; Route status={(int)routeResponse.StatusCode}",
                    Timestamp: DateTimeOffset.UtcNow), cancellationToken);

                return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Unable to route telegram message");
            }

            var payload = await routeResponse.Content.ReadFromJsonAsync<RoutedRequest>(cancellationToken);
            await ForwardingHelpers.EmitAuditEventAsync(client, sessionBaseUrl, new AuditEvent(
                EventId: Guid.NewGuid().ToString("N"),
                Service: "OpenParrot.Connect",
                Scope: OpenParrotSecurity.ScopeTelegramInbound,
                Action: "TelegramInbound",
                AgentId: inbound.AgentId,
                UserId: resolvedUserId,
                Status: "success",
                Details: $"chatId={inbound.ChatId}; requestId={payload?.RequestId ?? "unknown"}",
                Timestamp: DateTimeOffset.UtcNow), cancellationToken);

            return Results.Accepted($"/api/messages/{payload?.RequestId ?? "unknown"}", payload);
        })
        .WithName("ReceiveTelegramInbound")
        .WithOpenParrot(m =>
        {
            m.Summary = "List telegram inbound";
            m.Tags = new List<string>
            {
                "telegram",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeTelegramInbound);
        });

        routes.MapPost("/api/channels/telegram/outbound", async (
            HttpContext httpContext,
            TelegramOutboundMessage outbound,
            IHttpClientFactory httpClientFactory,
            IConfiguration config,
            TelegramDeliveryQueue deliveryQueue,
            TelegramAgentCatalog telegramAgentCatalog,
            ConnectIngressRateLimiter ingressRateLimiter,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeTelegramOutbound);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.IsNullOrWhiteSpace(outbound.AgentId) || outbound.ChatId == 0 || string.IsNullOrWhiteSpace(outbound.Text))
            {
                return Results.BadRequest("agentId, chatId and text are required.");
            }

            var telegramOutboundRateLimit = await IngressRateLimitHelpers.EnforceHttpIngressRateLimitAsync(
                httpContext,
                ingressRateLimiter,
                httpClientFactory,
                config,
                ConnectIngressRateLimitPolicies.TelegramOutboundChat,
                $"telegram-outbound:{outbound.AgentId}:{outbound.ChatId}:{outbound.ChannelId ?? string.Empty}",
                "chat",
                "telegram",
                "TelegramOutboundRateLimited",
                outbound.AgentId,
                outbound.ChatId.ToString(),
                cancellationToken);
            if (telegramOutboundRateLimit is not null)
            {
                return telegramOutboundRateLimit;
            }

            var sessionBaseUrl = config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093";
            var deliveryId = Guid.NewGuid().ToString("N");
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            var binding = !string.IsNullOrWhiteSpace(outbound.ChannelId)
                ? await telegramAgentCatalog.GetChannelAsync(outbound.ChannelId, cancellationToken)
                : await telegramAgentCatalog.GetAsync(outbound.AgentId, cancellationToken);

            if (binding is not null && string.IsNullOrWhiteSpace(binding.ResolveUserId(outbound.ChatId)))
            {
                return Results.BadRequest(string.IsNullOrWhiteSpace(outbound.ChannelId)
                    ? "chatId is not allowed for the agent Telegram binding."
                    : "chatId is not allowed for the specified Telegram channel.");
            }

            try { await deliveryQueue.QueueAsync(new QueuedTelegramDelivery(deliveryId, outbound, DateTimeOffset.UtcNow), cancellationToken); }
            catch (DeliveryQueueFullException) { return DeliveryCapacityHelpers.Rejected(httpContext); }

            await ForwardingHelpers.EmitAuditEventAsync(client, sessionBaseUrl, new AuditEvent(
                EventId: Guid.NewGuid().ToString("N"),
                Service: "OpenParrot.Connect",
                Scope: OpenParrotSecurity.ScopeTelegramOutbound,
                Action: "TelegramOutboundQueued",
                AgentId: outbound.AgentId,
                UserId: outbound.ChatId.ToString(),
                Status: binding is null ? "queued-unconfigured" : "queued",
                Details: $"deliveryId={deliveryId}",
                Timestamp: DateTimeOffset.UtcNow), cancellationToken);

            return Results.Accepted($"/api/channels/telegram/outbound/{deliveryId}", new TelegramDeliveryResponse(true, deliveryId, "telegram", null));
        })
        .WithName("SendTelegramOutbound")
        .Produces<TelegramDeliveryResponse>(StatusCodes.Status202Accepted)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
        .WithOpenParrot(m =>
        {
            m.Summary = "Queue a best-effort Telegram delivery";
            m.Description = "202 confirms in-memory queue admission, not delivery. Queue saturation returns 503 with code delivery_queue_full and Retry-After. No automatic resend; queued deliveries are lost on restart.";
            m.Tags = new List<string>
            {
                "telegram",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeTelegramOutbound);
        });

        routes.MapPost("/api/channels/telegram/chat-actions", async (
            HttpContext httpContext,
            TelegramChatActionRequest request,
            IConfiguration config,
            TelegramAgentCatalog telegramAgentCatalog,
            TelegramDeliveryService telegramDeliveryService,
            ConnectIngressRateLimiter ingressRateLimiter,
            IHttpClientFactory httpClientFactory,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeTelegramOutbound);
            if (authResult is not null)
            {
                return authResult;
            }

            if (string.IsNullOrWhiteSpace(request.OperationId))
            {
                return Results.BadRequest("operationId is required.");
            }

            if (!request.Enabled)
            {
                await telegramDeliveryService.StopChatActionAsync(request.OperationId, cancellationToken);
                return Results.Accepted($"/api/channels/telegram/chat-actions/{request.OperationId}", new TelegramChatActionResponse(true, request.OperationId, "telegram", null));
            }

            if (string.IsNullOrWhiteSpace(request.AgentId) || request.ChatId == 0 || string.IsNullOrWhiteSpace(request.Action))
            {
                return Results.BadRequest("operationId, agentId, chatId and action are required when enabling a Telegram chat action.");
            }

            var telegramChatActionRateLimit = await IngressRateLimitHelpers.EnforceHttpIngressRateLimitAsync(
                httpContext,
                ingressRateLimiter,
                httpClientFactory,
                config,
                ConnectIngressRateLimitPolicies.TelegramChatAction,
                $"telegram-chat-action:{request.AgentId}:{request.ChatId}",
                "chat",
                "telegram",
                "TelegramChatActionRateLimited",
                request.AgentId,
                request.ChatId.ToString(),
                cancellationToken);
            if (telegramChatActionRateLimit is not null)
            {
                return telegramChatActionRateLimit;
            }

            var binding = await telegramAgentCatalog.GetAsync(request.AgentId, cancellationToken);
            if (binding is null)
            {
                return Results.BadRequest("agentId is not configured for Telegram delivery.");
            }

            if (string.IsNullOrWhiteSpace(binding.ResolveUserId(request.ChatId)))
            {
                return Results.BadRequest("chatId is not allowed for the agent Telegram binding.");
            }

            await telegramDeliveryService.StartChatActionAsync(request, cancellationToken);
            return Results.Accepted($"/api/channels/telegram/chat-actions/{request.OperationId}", new TelegramChatActionResponse(true, request.OperationId, "telegram", null));
        })
        .WithName("SetTelegramChatAction")
        .WithOpenParrot(m =>
        {
            m.Summary = "List telegram chat-actions";
            m.Tags = new List<string>
            {
                "telegram",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeTelegramOutbound);
        });

        routes.MapPost("/api/channels/{channelKind}/questions", async (
            HttpContext httpContext,
            string channelKind,
            ChannelQuestionDeliveryRequest request,
            IConfiguration config,
            TelegramAgentCatalog telegramAgentCatalog,
            TelegramDeliveryService telegramDeliveryService,
            ITelegramPendingQuestionCache telegramQuestionCache,
            IConnectQuestionContextCache channelQuestionCache,
            ConnectIngressRateLimiter ingressRateLimiter,
            IHttpClientFactory httpClientFactory,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeTelegramOutbound);
            if (authResult is not null)
            {
                return authResult;
            }

            if (!Enum.TryParse<ChannelKind>(channelKind, ignoreCase: true, out var parsedChannel))
            {
                return Results.BadRequest($"Unsupported channelKind '{channelKind}'.");
            }
            if (parsedChannel != request.Channel)
            {
                return Results.BadRequest($"Body channel '{request.Channel}' does not match path channelKind '{parsedChannel}'.");
            }
            if (parsedChannel == ChannelKind.Schedule || parsedChannel == ChannelKind.Email)
            {
                return Results.BadRequest($"user_question delivery is not supported for channel '{parsedChannel}'.");
            }

            if (string.IsNullOrWhiteSpace(request.AgentId) || string.IsNullOrWhiteSpace(request.Text) || string.IsNullOrWhiteSpace(request.QuestionId) || string.IsNullOrWhiteSpace(request.RunId))
            {
                return Results.BadRequest("agentId, runId, text and questionId are required.");
            }

            var headers = request.Questions.Select(q => q.Header).ToArray();

            // Always populate the channel-agnostic cache so the client-facing answer endpoint
            // can find the runId and validate the request.
            channelQuestionCache.Put(new PendingChannelQuestion(
                QuestionId: request.QuestionId,
                RunId: request.RunId,
                AgentId: request.AgentId,
                UserId: request.UserId ?? string.Empty,
                Channel: parsedChannel,
                Headers: headers,
                ExpiresAt: DateTimeOffset.UtcNow.Add(ConnectQuestionContextCache.ResolveTtl(config))));

            // For non-Telegram channels the question is consumed by the client via the SSE
            // agent.question event; the cache population above is enough.
            if (parsedChannel != ChannelKind.Telegram)
            {
                return Results.Accepted($"/api/channels/{channelKind}/questions/{request.QuestionId}", new
                {
                    ok = true,
                    questionId = request.QuestionId,
                    runId = request.RunId,
                    channel = parsedChannel.ToString()
                });
            }

            if (request.ChatId == 0)
            {
                return Results.BadRequest("chatId is required for the Telegram channel.");
            }

            var telegramQuestionRateLimit = await IngressRateLimitHelpers.EnforceHttpIngressRateLimitAsync(
                httpContext,
                ingressRateLimiter,
                httpClientFactory,
                config,
                ConnectIngressRateLimitPolicies.TelegramOutboundChat,
                $"telegram-question:{request.AgentId}:{request.ChatId}:{request.ChannelId ?? string.Empty}",
                "chat",
                "telegram",
                "TelegramQuestionRateLimited",
                request.AgentId,
                request.ChatId.ToString(),
                cancellationToken);
            if (telegramQuestionRateLimit is not null)
            {
                return telegramQuestionRateLimit;
            }

            var binding = !string.IsNullOrWhiteSpace(request.ChannelId)
                ? await telegramAgentCatalog.GetChannelAsync(request.ChannelId, cancellationToken)
                : await telegramAgentCatalog.GetAsync(request.AgentId, cancellationToken);
            if (binding is not null && string.IsNullOrWhiteSpace(binding.ResolveUserId(request.ChatId)))
            {
                return Results.BadRequest("chatId is not allowed for the agent Telegram binding.");
            }

            object? replyMarkup = null;
            if (request.ReplyMarkup is not null)
            {
                // Re-serialize to a JsonElement so the delivery service's PostAsJsonAsync produces
                // a JSON object on the wire (vs. a base64 string, which is what happens when we
                // hand a Dictionary directly to a strongly-typed payload).
                replyMarkup = JsonSerializer.SerializeToElement(request.ReplyMarkup, WebOptions);
            }

            var sentMessageId = await telegramDeliveryService.SendQuestionMessageAsync(
                request.AgentId,
                request.ChannelId,
                request.ChatId,
                request.Text,
                replyMarkup,
                cancellationToken);

            if (sentMessageId is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Telegram sendMessage failed for user_question delivery");
            }

            telegramQuestionCache.Put(new PendingTelegramQuestion(
                QuestionId: request.QuestionId,
                RunId: request.RunId,
                AgentId: request.AgentId,
                ChatId: request.ChatId,
                MessageId: sentMessageId.Value,
                Questions: request.Questions,
                Selected: [],
                AwaitingFreeTextForIndex: null,
                ExpiresAt: DateTimeOffset.UtcNow.Add(ConnectQuestionContextCache.ResolveTtl(config))));

            return Results.Accepted($"/api/channels/telegram/questions/{request.QuestionId}", new
            {
                ok = true,
                questionId = request.QuestionId,
                runId = request.RunId,
                messageId = sentMessageId.Value
            });
        })
        .WithName("SendChannelQuestion")
        .WithOpenParrot(m =>
        {
            m.Summary = "Send a channel-agnostic interactive question (user_question tool delivery)";
            m.Tags = new List<string> { "telegram", "channel" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeTelegramOutbound);
        });

        routes.MapPost("/api/channels/telegram/webhook/{agentId}", (HttpContext httpContext, string agentId) =>
            Results.BadRequest($"Telegram webhook delivery is no longer supported for agent '{agentId}'. Use polling-enabled channel profiles instead."))
        .WithName("ReceiveTelegramWebhook")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get telegram webhook agentId";
            m.Public = true;
            m.Tags = new List<string>
            {
                "telegram",
            };
        });

        routes.MapPost("/api/channels/telegram/webhook", () => Results.BadRequest("Telegram webhook delivery is no longer supported. Use polling-enabled channel profiles instead."))
        .WithName("app.PostTelegramWebhook")
        .WithOpenParrot(m =>
        {
            m.Summary = "List telegram webhook";
            m.Public = true;
            m.Tags = new List<string>
            {
                "telegram",
            };
        });
    }
}

internal sealed record TelegramWebhookUpdate(
    [property: JsonPropertyName("update_id")] long UpdateId,
    [property: JsonPropertyName("message")] TelegramWebhookMessage? Message
);

internal sealed record TelegramWebhookMessage(
    [property: JsonPropertyName("message_id")] long MessageId,
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("caption")] string? Caption,
    [property: JsonPropertyName("photo")] List<TelegramPhotoSize>? Photo,
    [property: JsonPropertyName("document")] TelegramFileAttachment? Document,
    [property: JsonPropertyName("audio")] TelegramFileAttachment? Audio,
    [property: JsonPropertyName("voice")] TelegramFileAttachment? Voice,
    [property: JsonPropertyName("video")] TelegramFileAttachment? Video,
    [property: JsonPropertyName("chat")] TelegramWebhookChat Chat
);

internal sealed record TelegramWebhookChat(
    [property: JsonPropertyName("id")] long Id
);
