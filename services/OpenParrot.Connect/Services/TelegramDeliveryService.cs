using System.Collections.Concurrent;
using System.Text.Json;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Connect.Services;

/// <summary>Queues and refreshes Telegram operations through the Egress broker.</summary>
public sealed class TelegramDeliveryService(
    TelegramDeliveryQueue deliveryQueue,
    EgressChannelClient egress,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    IHostApplicationLifetime lifetime,
    ILogger<TelegramDeliveryService> logger) : BackgroundService
{
    private const int TelegramMessageTextLimit = 4096;
    private readonly ConcurrentDictionary<string, ActiveAction> _actions = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var delivery in deliveryQueue.ReadAllAsync(stoppingToken))
        {
            try
            {
                var result = await egress.SendTelegramAsync(new(
                    delivery.Message.AgentId,
                    delivery.Message.ChatId,
                    delivery.Message.Text,
                    delivery.Message.ChannelId,
                    delivery.Message.ParseMode,
                    delivery.Message.ReplyMarkup is null ? null : JsonSerializer.Serialize(delivery.Message.ReplyMarkup)), stoppingToken);
                DeliveryMetrics.Record("telegram", result.Success);
                if (!result.Success) logger.LogWarning("Telegram delivery {DeliveryId} failed with {FailureCode}.", delivery.DeliveryId, result.ErrorCode);
                await EmitDeliveryAuditAsync(delivery, result, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { DeliveryMetrics.Record("telegram", false); logger.LogWarning("Telegram delivery failed with {ExceptionType}.", ex.GetType().Name); }
        }
    }

    private async Task EmitDeliveryAuditAsync(
        QueuedTelegramDelivery delivery,
        EgressTelegramSendResult result,
        CancellationToken cancellationToken)
    {
        var sessionBaseUrl = configuration["OpenParrot:SessionBaseUrl"] ?? "http://localhost:5093";
        var client = httpClientFactory.CreateClient(OpenParrot.Shared.Security.OpenParrotSecurity.InternalClientName);
        await Helpers.ForwardingHelpers.EmitAuditEventAsync(client, sessionBaseUrl, new AuditEvent(
            Guid.NewGuid().ToString("N"),
            "OpenParrot.Connect",
            OpenParrot.Shared.Security.OpenParrotSecurity.ScopeTelegramOutbound,
            "TelegramOutboundDelivery",
            delivery.Message.AgentId,
            delivery.Message.ChatId.ToString(),
            result.Success ? "success" : "failed",
            $"deliveryId={delivery.DeliveryId}; telegramErrorCode={result.ErrorCode ?? "none"}; chunks={result.ChunkCount}",
            DateTimeOffset.UtcNow), cancellationToken);
    }

    public async Task StartChatActionAsync(TelegramChatActionRequest request, CancellationToken cancellationToken)
    {
        if (!request.Enabled) throw new InvalidOperationException("Chat actions can only be started with enabled=true.");
        if (_actions.TryRemove(request.OperationId, out var existing)) { existing.Cancellation.Cancel(); await AwaitAsync(existing); }
        var source = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        var task = RunActionAsync(request, source.Token);
        _actions[request.OperationId] = new(source, task);
        var first = await egress.TelegramActionAsync(new(request.AgentId, request.ChatId, request.Action), cancellationToken);
        if (!first.Success) throw new InvalidOperationException(first.SafeMessage ?? "Telegram action failed.");
    }

    public async Task<bool> StopChatActionAsync(string operationId, CancellationToken cancellationToken)
    {
        if (!_actions.TryRemove(operationId, out var active)) return false;
        active.Cancellation.Cancel();
        await AwaitAsync(active);
        return true;
    }

    private async Task RunActionAsync(TelegramChatActionRequest request, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(request.MaxDurationSeconds ?? 60, 1, 300));
            while (DateTimeOffset.UtcNow < deadline && await timer.WaitForNextTickAsync(cancellationToken))
            {
                await egress.TelegramActionAsync(new(request.AgentId, request.ChatId, request.Action), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally { _actions.TryRemove(request.OperationId, out _); }
    }

    public async Task<long?> SendQuestionMessageAsync(
        string agentId, string? channelId, long chatId, string text, object? replyMarkup, CancellationToken cancellationToken)
    {
        try
        {
            var result = await egress.SendTelegramAsync(new(agentId, chatId, text, channelId, ReplyMarkupJson: replyMarkup is null ? null : JsonSerializer.Serialize(replyMarkup)), cancellationToken);
            return result.Success ? result.MessageId : null;
        }
        catch (Exception ex) { logger.LogWarning("Telegram question send failed with {ExceptionType}.", ex.GetType().Name); return null; }
    }

    public async Task<bool> AnswerCallbackQueryAsync(string agentId, string callbackQueryId, string? text, bool showAlert, CancellationToken cancellationToken)
        => (await egress.TelegramCallbackAsync(new(agentId, callbackQueryId, text, showAlert), cancellationToken)).Success;

    public async Task<bool> EditMessageReplyMarkupAsync(string agentId, long chatId, long messageId, object? replyMarkup, CancellationToken cancellationToken)
        => (await egress.TelegramEditAsync(new(agentId, chatId, messageId, ReplyMarkupJson: replyMarkup is null ? null : JsonSerializer.Serialize(replyMarkup)), cancellationToken)).Success;

    public async Task<bool> EditMessageTextAsync(string agentId, long chatId, long messageId, string text, CancellationToken cancellationToken)
        => (await egress.TelegramEditAsync(new(agentId, chatId, messageId, Text: text), cancellationToken)).Success;

    internal static IReadOnlyList<string> SplitTextIntoTelegramChunks(string text)
    {
        if (string.IsNullOrEmpty(text)) return [string.Empty];
        var chunks = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var paragraph in text.Split("\n\n", StringSplitOptions.None))
        {
            if (current.Length > 0 && current.Length + 2 + paragraph.Length > TelegramMessageTextLimit)
            {
                chunks.Add(current.ToString());
                current.Clear();
            }
            if (paragraph.Length <= TelegramMessageTextLimit)
            {
                if (current.Length > 0) current.Append("\n\n");
                current.Append(paragraph);
                continue;
            }
            if (current.Length > 0) { chunks.Add(current.ToString()); current.Clear(); }
            for (var offset = 0; offset < paragraph.Length; offset += TelegramMessageTextLimit)
                chunks.Add(paragraph.Substring(offset, Math.Min(TelegramMessageTextLimit, paragraph.Length - offset)));
        }
        if (current.Length > 0) chunks.Add(current.ToString());
        return chunks;
    }

    private static async Task AwaitAsync(ActiveAction action)
    {
        try { await action.Task; } catch { } finally { action.Cancellation.Dispose(); }
    }
    private sealed record ActiveAction(CancellationTokenSource Cancellation, Task Task);
}
