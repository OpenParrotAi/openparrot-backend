using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services;

public sealed class TelegramPollingService(
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    ConnectIngressRateLimiter ingressRateLimiter,
    AgentSettingsGateway settingsGateway,
    TelegramAgentCatalog telegramAgentCatalog,
    TelegramInboundOffsetStore offsetStore,
    TelegramDeliveryQueue deliveryQueue,
    TelegramDeliveryService telegramDeliveryService,
    TelegramAttachmentService telegramAttachmentService,
    TelegramPendingQuestionCache pendingQuestionCache,
    TelegramAnswerPoster answerPoster,
    EgressChannelClient egress,
    ILogger<TelegramPollingService> logger) : BackgroundService
{
    private static readonly TimeSpan TelegramPollingConflictBackoff = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TelegramPollingConflictLogInterval = TimeSpan.FromMinutes(1);
    private readonly Dictionary<string, DateTimeOffset> pollingConflictLoggedAt = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var routeBaseUrl = config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092";
        var sessionBaseUrl = config["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093";

        logger.LogInformation("Telegram polling started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var bindings = await telegramAgentCatalog.ListEnabledAsync(stoppingToken);
                var pollingBindings = bindings.Where(binding => binding.PollingEnabled).ToArray();
                if (pollingBindings.Length == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                    continue;
                }

                var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
                foreach (var binding in pollingBindings)
                {
                    var offsetScope = ResolveOffsetScope(binding);
                    var offset = await offsetStore.GetOffsetAsync(offsetScope, stoppingToken);
                    var poll = await egress.PollTelegramAsync(binding.AgentId, offset, stoppingToken);
                    if (poll.PollingConflict)
                    {
                        if (ShouldLogTelegramPollingConflict(pollingConflictLoggedAt, offsetScope, DateTimeOffset.UtcNow))
                        {
                            logger.LogWarning(
                                "Telegram polling conflict for agent {AgentId} channel {ChannelId}. Another getUpdates consumer is active for this bot token; skipping this binding for now.",
                                binding.AgentId,
                                binding.ChannelId ?? binding.AgentId);
                        }

                        await Task.Delay(TelegramPollingConflictBackoff, stoppingToken);
                        continue;
                    }

                    var updatesResponse = JsonSerializer.Deserialize<TelegramGetUpdatesResponse>(poll.UpdatesJson);
                    if (updatesResponse?.Ok != true || updatesResponse.Result.Count == 0)
                    {
                        continue;
                    }

                    foreach (var update in updatesResponse.Result)
                    {
                        await offsetStore.AdvanceOffsetAsync(offsetScope, update.UpdateId + 1, stoppingToken);

                        // Handle callback_query updates (user tapping an inline-keyboard button).
                        if (update.CallbackQuery is not null)
                        {
                            await HandleCallbackQueryAsync(client, sessionBaseUrl, binding, update.CallbackQuery, stoppingToken);
                            continue;
                        }

                        var message = update.Message;
                        if (message is null)
                        {
                            continue;
                        }

                        var messageText = telegramAttachmentService.ResolveText(message.Text, message.Caption);
                        var hasTelegramContent = !string.IsNullOrWhiteSpace(messageText)
                            || message.Photo is { Count: > 0 }
                            || message.Document is not null
                            || message.Audio is not null
                            || message.Voice is not null
                            || message.Video is not null;
                        if (!hasTelegramContent)
                        {
                            continue;
                        }

                        var chatId = message.Chat.Id;
                        var resolvedUserId = binding.ResolveUserId(chatId);
                        if (string.IsNullOrWhiteSpace(resolvedUserId))
                        {
                            await EmitAuditAsync(client, sessionBaseUrl, new AuditEvent(
                                EventId: Guid.NewGuid().ToString("N"),
                                Service: "OpenParrot.Connect.TelegramPolling",
                                Scope: OpenParrotSecurity.ScopeTelegramInbound,
                                Action: "SkipUnregisteredChat",
                                AgentId: binding.AgentId,
                                UserId: chatId.ToString(),
                                Status: "ignored",
                                Details: "Chat is not registered for the agent Telegram binding.",
                                Timestamp: DateTimeOffset.UtcNow), stoppingToken);
                            continue;
                        }

                        if (!await IsUserAssignedToAgentAsync(settingsGateway, resolvedUserId, binding.AgentId, stoppingToken))
                        {
                            await EmitAuditAsync(client, sessionBaseUrl, new AuditEvent(
                                EventId: Guid.NewGuid().ToString("N"),
                                Service: "OpenParrot.Connect.TelegramPolling",
                                Scope: OpenParrotSecurity.ScopeTelegramInbound,
                                Action: "SkipUnauthorizedTelegramUser",
                                AgentId: binding.AgentId,
                                UserId: resolvedUserId,
                                Status: "ignored",
                                Details: $"Telegram chat {chatId} is registered but the user is not assigned to the agent.",
                                Timestamp: DateTimeOffset.UtcNow), stoppingToken);
                            continue;
                        }

                        // Free-text follow-up for a pending user_question: if this chat is in
                        // "awaiting free text" mode, treat the message as the answer.
                        var pending = pendingQuestionCache.ConsumeByAwaitingFreeText(chatId);
                        if (pending is not null && !string.IsNullOrWhiteSpace(messageText))
                        {
                            await answerPoster.PostAsync(
                                pending.RunId,
                                pending.QuestionId,
                                new TelegramQuestionAnswerRequest(null, messageText),
                                stoppingToken);
                            pendingQuestionCache.Remove(pending.QuestionId);
                            await EmitAuditAsync(client, sessionBaseUrl, new AuditEvent(
                                EventId: Guid.NewGuid().ToString("N"),
                                Service: "OpenParrot.Connect.TelegramPolling",
                                Scope: OpenParrotSecurity.ScopeTelegramInbound,
                                Action: "TelegramUserQuestionFreeText",
                                AgentId: binding.AgentId,
                                UserId: resolvedUserId,
                                Status: "received",
                                Details: $"chatId={chatId}; questionId={pending.QuestionId}",
                                Timestamp: DateTimeOffset.UtcNow), stoppingToken);
                            continue;
                        }

                        if (IsSessionResetCommand(messageText))
                        {
                            var cleared = await ClearSessionAsync(client, sessionBaseUrl, binding.AgentId, resolvedUserId, ChannelKind.Telegram, stoppingToken);
                            await deliveryQueue.QueueAsync(new QueuedTelegramDelivery(
                                Guid.NewGuid().ToString("N"),
                                new TelegramOutboundMessage(binding.AgentId, chatId, BuildSessionResetConfirmationText(), binding.ParseMode),
                                DateTimeOffset.UtcNow), stoppingToken);

                            await EmitAuditAsync(client, sessionBaseUrl, new AuditEvent(
                                EventId: Guid.NewGuid().ToString("N"),
                                Service: "OpenParrot.Connect.TelegramPolling",
                                Scope: OpenParrotSecurity.ScopeTelegramInbound,
                                Action: "TelegramSessionReset",
                                AgentId: binding.AgentId,
                                UserId: resolvedUserId,
                                Status: "success",
                                Details: $"chatId={chatId}; deletedMessages={cleared.DeletedMessageCount}",
                                Timestamp: DateTimeOffset.UtcNow), stoppingToken);
                            continue;
                        }

                        var routeCorrelationId = BuildTelegramUpdateCorrelationId(binding.AgentId, update.UpdateId);
                        var typingOperationId = routeCorrelationId;
                        var attachments = await telegramAttachmentService.DownloadAsync(binding.AgentId, message.Photo, message.Document, message.Audio, message.Voice, message.Video, stoppingToken, resolvedUserId);
                        if (string.IsNullOrWhiteSpace(messageText) && attachments is not { Count: > 0 })
                        {
                            continue;
                        }

                        var request = new AgentRequest(
                            AgentId: binding.AgentId,
                            UserId: resolvedUserId,
                            Message: messageText,
                            Channel: ChannelKind.Telegram,
                            RequestedAt: DateTimeOffset.UtcNow,
                            CorrelationId: routeCorrelationId,
                            Attachments: attachments);

                        var lease = ingressRateLimiter.Acquire(
                            ConnectIngressRateLimitPolicies.TelegramPollingChat,
                            $"telegram-polling:{binding.AgentId}:{chatId}",
                            "chat",
                            "telegram");
                        if (!lease.IsAllowed)
                        {
                            await EmitAuditAsync(client, sessionBaseUrl, new AuditEvent(
                                EventId: Guid.NewGuid().ToString("N"),
                                Service: "OpenParrot.Connect.TelegramPolling",
                                Scope: OpenParrotSecurity.ScopeTelegramInbound,
                                Action: "TelegramPollingRateLimited",
                                AgentId: binding.AgentId,
                                UserId: resolvedUserId,
                                Status: "rate_limited",
                                Details: $"chatId={chatId}; policy={lease.PolicyName}; retryAfterSeconds={Math.Max(1, (int)Math.Ceiling(lease.RetryAfter.TotalSeconds))}; partitionKind=chat; summary=rate_limited",
                                Timestamp: DateTimeOffset.UtcNow), stoppingToken);
                            await StopTelegramTypingAsync(telegramDeliveryService, typingOperationId, stoppingToken);
                            continue;
                        }

                        await StartTelegramTypingAsync(telegramDeliveryService, binding.AgentId, chatId, typingOperationId, stoppingToken);

                        var routeUrl = $"{routeBaseUrl.TrimEnd('/')}/api/route";
                        using var routeRequest = new HttpRequestMessage(HttpMethod.Post, routeUrl)
                        {
                            Content = JsonContent.Create(request)
                        };
                        routeRequest.Headers.TryAddWithoutValidation(OpenParrotSecurity.IdempotencyKeyHeader, routeCorrelationId);

                        var routeResult = await client.SendAsync(routeRequest, stoppingToken);
                        var status = routeResult.IsSuccessStatusCode ? "success" : "failed";
                        var details = routeResult.IsSuccessStatusCode
                            ? "Telegram message routed"
                            : $"Route status={(int)routeResult.StatusCode}";

                        if (!routeResult.IsSuccessStatusCode)
                        {
                            await StopTelegramTypingAsync(telegramDeliveryService, typingOperationId, stoppingToken);
                        }

                        await EmitAuditAsync(client, sessionBaseUrl, new AuditEvent(
                            EventId: Guid.NewGuid().ToString("N"),
                            Service: "OpenParrot.Connect.TelegramPolling",
                            Scope: OpenParrotSecurity.ScopeTelegramInbound,
                            Action: "PollAndRouteTelegramMessage",
                            AgentId: binding.AgentId,
                            UserId: resolvedUserId,
                            Status: status,
                            Details: $"chatId={chatId}; {details}",
                            Timestamp: DateTimeOffset.UtcNow), stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Telegram polling iteration failed.");
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }

    private async Task HandleCallbackQueryAsync(
        HttpClient client,
        string sessionBaseUrl,
        TelegramAgentBinding binding,
        TelegramCallbackQuery callback,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(callback.Data))
        {
            await telegramDeliveryService.AnswerCallbackQueryAsync(binding.AgentId, callback.Id, null, false, cancellationToken);
            return;
        }

        var chatId = callback.Message?.Chat?.Id ?? 0;
        var resolvedUserId = chatId != 0 ? binding.ResolveUserId(chatId) : null;

        // Parse the callback_data. Format: q:{questionId}|opt|q:{qi}:{oi} for a single option
        // tap, q:{questionId}|done|q:{qi} for a multi-select done, q:{questionId}|free|q:{qi}
        // for "Type your own answer".
        var parts = callback.Data.Split('|');
        if (parts.Length < 2 || !parts[0].StartsWith("q:", StringComparison.Ordinal))
        {
            await telegramDeliveryService.AnswerCallbackQueryAsync(binding.AgentId, callback.Id, null, false, cancellationToken);
            return;
        }

        var questionId = parts[0].Substring(2);
        var pending = pendingQuestionCache.GetByQuestionId(questionId)
            ?? await TryRehydratePendingQuestionAsync(client, questionId, callback, cancellationToken);
        if (pending is null)
        {
            await telegramDeliveryService.AnswerCallbackQueryAsync(binding.AgentId, callback.Id, "Question no longer pending", true, cancellationToken);
            return;
        }

        var verb = parts[1];
        switch (verb)
        {
            case "opt":
                {
                    if (parts.Length < 3) break;
                    var pair = parts[2].StartsWith("q:", StringComparison.Ordinal) ? parts[2].Substring(2) : parts[2];
                    var qoi = pair.Split(':');
                    if (qoi.Length != 2) break;
                    if (!int.TryParse(qoi[0], out var qi) || !int.TryParse(qoi[1], out var oi)) break;
                    if (qi < 0 || qi >= pending.Questions.Count) break;
                    var q = pending.Questions[qi];

                    if (q.Type == "single")
                    {
                        // Single-select: resolve immediately with the chosen label.
                        var label = (q.Options is not null && oi >= 0 && oi < q.Options.Count) ? q.Options[oi].Label : null;
                        if (label is null) break;
                        var labels = new string[pending.Questions.Count];
                        for (var i = 0; i < labels.Length; i++) labels[i] = string.Empty;
                        labels[qi] = label;
                        await telegramDeliveryService.AnswerCallbackQueryAsync(binding.AgentId, callback.Id, null, false, cancellationToken);
                        await answerPoster.PostAsync(
                            pending.RunId,
                            pending.QuestionId,
                            new TelegramQuestionAnswerRequest(labels, null),
                            cancellationToken);
                        pendingQuestionCache.Remove(pending.QuestionId);
                        if (callback.Message is not null)
                        {
                            await telegramDeliveryService.EditMessageTextAsync(binding.AgentId, callback.Message.Chat.Id, callback.Message.MessageId,
                                AppendAnsweredMarker(callback.Message.Text ?? string.Empty), cancellationToken);
                        }
                    }
                    else if (q.Type == "multiple")
                    {
                        // Multi-select: toggle the option in cache and re-render the keyboard.
                        pendingQuestionCache.ToggleSelection(pending, qi, oi);
                        await telegramDeliveryService.AnswerCallbackQueryAsync(binding.AgentId, callback.Id, null, false, cancellationToken);
                    }
                    break;
                }
            case "done":
                {
                    if (parts.Length < 3) break;
                    var qiPart = parts[2].StartsWith("q:", StringComparison.Ordinal) ? parts[2].Substring(2) : parts[2];
                    if (!int.TryParse(qiPart, out var qi)) break;
                    var labels = pendingQuestionCache.BuildFinalSelections(pending, qi);
                    var allLabels = new string[pending.Questions.Count];
                    for (var i = 0; i < allLabels.Length; i++) allLabels[i] = string.Empty;
                    allLabels[qi] = labels.Count > 0 ? string.Join(", ", labels) : string.Empty;
                    await telegramDeliveryService.AnswerCallbackQueryAsync(binding.AgentId, callback.Id, null, false, cancellationToken);
                    await answerPoster.PostAsync(
                        pending.RunId,
                        pending.QuestionId,
                        new TelegramQuestionAnswerRequest(allLabels, null),
                        cancellationToken);
                    pendingQuestionCache.Remove(pending.QuestionId);
                    if (callback.Message is not null)
                    {
                        await telegramDeliveryService.EditMessageTextAsync(binding.AgentId, callback.Message.Chat.Id, callback.Message.MessageId,
                            AppendAnsweredMarker(callback.Message.Text ?? string.Empty), cancellationToken);
                    }
                    break;
                }
            case "free":
                {
                    if (parts.Length < 3) break;
                    var qiPart = parts[2].StartsWith("q:", StringComparison.Ordinal) ? parts[2].Substring(2) : parts[2];
                    if (!int.TryParse(qiPart, out var qi)) break;
                    pendingQuestionCache.MarkAwaitingFreeText(pending, qi);
                    await telegramDeliveryService.AnswerCallbackQueryAsync(binding.AgentId, callback.Id, "Send your answer as the next message.", false, cancellationToken);
                    break;
                }
            default:
                await telegramDeliveryService.AnswerCallbackQueryAsync(binding.AgentId, callback.Id, null, false, cancellationToken);
                break;
        }

        await EmitAuditAsync(client, sessionBaseUrl, new AuditEvent(
            EventId: Guid.NewGuid().ToString("N"),
            Service: "OpenParrot.Connect.TelegramPolling",
            Scope: OpenParrotSecurity.ScopeTelegramInbound,
            Action: "TelegramCallbackQuery",
            AgentId: binding.AgentId,
            UserId: resolvedUserId ?? chatId.ToString(),
            Status: "received",
            Details: $"chatId={chatId}; data={callback.Data}; verb={verb}",
            Timestamp: DateTimeOffset.UtcNow), cancellationToken);
    }

    /// <summary>
    /// Cache-miss fall-through for inline-keyboard taps: questions are durable
    /// and never expire, so a tap arriving days after the local cache rolled
    /// over rebuilds the entry from Route's persisted record.
    /// </summary>
    private async Task<PendingTelegramQuestion?> TryRehydratePendingQuestionAsync(
        HttpClient client,
        string questionId,
        TelegramCallbackQuery callback,
        CancellationToken cancellationToken)
    {
        var chatId = callback.Message?.Chat?.Id ?? 0;
        var messageId = callback.Message?.MessageId ?? 0;
        if (chatId == 0 || messageId == 0)
        {
            return null;
        }

        try
        {
            var routeBaseUrl = (config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092").TrimEnd('/');
            using var response = await client.GetAsync($"{routeBaseUrl}/api/route/questions/{Uri.EscapeDataString(questionId)}", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var record = await response.Content.ReadFromJsonAsync<PendingQuestionRecord>(SessionJsonOptions, cancellationToken);
            if (record is null || record.State != PendingQuestionState.Pending || record.Channel != ChannelKind.Telegram)
            {
                return null;
            }

            var pending = new PendingTelegramQuestion(
                QuestionId: record.QuestionId,
                RunId: record.RunId,
                AgentId: record.OwnerAgentId ?? record.AgentId,
                ChatId: chatId,
                MessageId: messageId,
                Questions: record.Questions,
                Selected: [],
                AwaitingFreeTextForIndex: null,
                ExpiresAt: DateTimeOffset.UtcNow.Add(ConnectQuestionContextCache.ResolveTtl(config)));
            pendingQuestionCache.Put(pending);
            logger.LogInformation(
                "Rehydrated pending Telegram question {QuestionId} for chat {ChatId} from the durable store.",
                questionId, chatId);
            return pending;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Rehydrating Telegram question {QuestionId} failed.", questionId);
            return null;
        }
    }

    private static string AppendAnsweredMarker(string text)
    {
        if (text.Contains("✓ Answered", StringComparison.Ordinal))
        {
            return text;
        }
        return text + "\n\n✓ Answered";
    }

    private static async Task EmitAuditAsync(HttpClient client, string sessionBaseUrl, AuditEvent auditEvent, CancellationToken cancellationToken)
    {
        var auditUrl = $"{sessionBaseUrl.TrimEnd('/')}/api/audit/events";
        using var request = new HttpRequestMessage(HttpMethod.Post, auditUrl)
        {
            Content = JsonContent.Create(auditEvent)
        };

        try
        {
            await client.SendAsync(request, cancellationToken);
        }
        catch
        {
            // best effort
        }
    }

    private static async Task<bool> IsUserAssignedToAgentAsync(AgentSettingsGateway settingsGateway, string userId, string agentId, CancellationToken cancellationToken)
    {
        try
        {
            var assignments = await settingsGateway.GetUserAgentAssignmentsAsync(userId, cancellationToken);
            return assignments.AgentIds.Any(value => string.Equals(value, agentId, StringComparison.Ordinal));
        }
        catch
        {
            return false;
        }
    }

    private static async Task StartTelegramTypingAsync(TelegramDeliveryService telegramDeliveryService, string agentId, long chatId, string operationId, CancellationToken cancellationToken)
    {
        try
        {
            await telegramDeliveryService.StartChatActionAsync(new TelegramChatActionRequest(
                OperationId: operationId,
                AgentId: agentId,
                ChatId: chatId,
                Action: "typing",
                Enabled: true), cancellationToken);
        }
        catch
        {
            // Typing is best effort and must not block polling.
        }
    }

    private static async Task StopTelegramTypingAsync(TelegramDeliveryService telegramDeliveryService, string operationId, CancellationToken cancellationToken)
    {
        try
        {
            await telegramDeliveryService.StopChatActionAsync(operationId, cancellationToken);
        }
        catch
        {
            // Typing stop is best effort and must not block polling.
        }
    }

    private static bool IsSessionResetCommand(string? text) =>
        string.Equals(text?.Trim(), "/new", StringComparison.Ordinal);

    private static string ResolveOffsetScope(TelegramAgentBinding binding) =>
        string.IsNullOrWhiteSpace(binding.ChannelId) ? binding.AgentId : binding.ChannelId;

    public static string BuildTelegramUpdateCorrelationId(string agentId, long updateId) =>
        $"telegram:{agentId}:{updateId}";

    internal static bool IsTelegramPollingConflict(System.Net.HttpStatusCode statusCode) =>
        statusCode == System.Net.HttpStatusCode.Conflict;

    internal static bool ShouldLogTelegramPollingConflict(IDictionary<string, DateTimeOffset> loggedAtByScope, string scope, DateTimeOffset now)
    {
        if (loggedAtByScope.TryGetValue(scope, out var loggedAt)
            && now - loggedAt < TelegramPollingConflictLogInterval)
        {
            return false;
        }

        loggedAtByScope[scope] = now;
        return true;
    }

    private static string BuildSessionResetConfirmationText() =>
        "Session cleared. The next message starts fresh with the latest system prompt, tools, and skills.";

    private static async Task<SessionClearResult> ClearSessionAsync(HttpClient client, string sessionBaseUrl, string agentId, string userId, ChannelKind channel, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            $"{sessionBaseUrl.TrimEnd('/')}/api/sessions/{Uri.EscapeDataString(agentId)}/messages?userId={Uri.EscapeDataString(userId)}&channel={Uri.EscapeDataString(channel.ToString())}");
        var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Session reset failed with status {(int)response.StatusCode}.");
        }

        return await response.Content.ReadFromJsonAsync<SessionClearResult>(SessionJsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("Session reset response was empty.");
    }

    private static readonly JsonSerializerOptions SessionJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed record TelegramGetUpdatesResponse(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("result")] List<TelegramUpdate> Result
    );

    private sealed record TelegramUpdate(
        [property: JsonPropertyName("update_id")] long UpdateId,
        [property: JsonPropertyName("message")] TelegramMessage? Message,
        [property: JsonPropertyName("callback_query")] TelegramCallbackQuery? CallbackQuery
    );

    private sealed record TelegramMessage(
        [property: JsonPropertyName("message_id")] long MessageId,
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("caption")] string? Caption,
        [property: JsonPropertyName("photo")] List<TelegramPhotoSize>? Photo,
        [property: JsonPropertyName("document")] TelegramFileAttachment? Document,
        [property: JsonPropertyName("audio")] TelegramFileAttachment? Audio,
        [property: JsonPropertyName("voice")] TelegramFileAttachment? Voice,
        [property: JsonPropertyName("video")] TelegramFileAttachment? Video,
        [property: JsonPropertyName("chat")] TelegramChat Chat
    );

    private sealed record TelegramChat(
        [property: JsonPropertyName("id")] long Id
    );

    private sealed record TelegramCallbackQuery(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("data")] string? Data,
        [property: JsonPropertyName("message")] TelegramMessage? Message
    );
}
