using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Egress.Services;

/// <summary>Sole owner of Telegram Bot API credentials and connections.</summary>
public sealed class TelegramChannelBroker(
    SettingsRuntimeClient settings,
    IOutboundHttpClientFactory outbound,
    EgressPolicyOptions policy,
    ILogger<TelegramChannelBroker> logger)
{
    private static readonly Uri Origin = new("https://api.telegram.org");
    private const int MaxText = 4096;

    public async Task<EgressTelegramSendResult> SendAsync(EgressTelegramSendRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var binding = await ResolveAsync(request.AgentId, request.ChannelId, cancellationToken);
            if (!IsAllowed(binding.AllowedUsers, request.ChatId)) return new(false, 0, 0, ErrorCode: "telegram_chat_denied", SafeMessage: "The Telegram chat is not authorized.");
            var chunks = Split(request.Text);
            var fallback = 0;
            long? lastId = null;
            for (var index = 0; index < chunks.Count; index++)
            {
                var mode = string.IsNullOrWhiteSpace(request.ParseMode) ? binding.ParseMode : request.ParseMode;
                object? markup = null;
                if (index == chunks.Count - 1 && !string.IsNullOrWhiteSpace(request.ReplyMarkupJson)) markup = JsonSerializer.Deserialize<JsonElement>(request.ReplyMarkupJson);
                var payload = new Dictionary<string, object?> { ["chat_id"] = request.ChatId, ["text"] = chunks[index], ["parse_mode"] = mode };
                if (markup is not null) payload["reply_markup"] = markup;
                var result = await PostAsync(binding.BotToken, "sendMessage", payload, cancellationToken);
                if (!result.Success && !string.IsNullOrWhiteSpace(mode))
                {
                    payload.Remove("parse_mode");
                    result = await PostAsync(binding.BotToken, "sendMessage", payload, cancellationToken);
                    if (result.Success) fallback++;
                }
                if (!result.Success) return new(false, chunks.Count, fallback, ErrorCode: "telegram_send_failed", SafeMessage: "Telegram could not deliver the message.");
                lastId = ReadMessageId(result.Body);
            }
            return new(true, chunks.Count, fallback, lastId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning("Telegram send failed with {ExceptionType}.", ex.GetType().Name);
            return new(false, 0, 0, ErrorCode: "telegram_send_failed", SafeMessage: "Telegram could not complete the operation.");
        }
    }

    public async Task<EgressTelegramPollResult> PollAsync(EgressTelegramPollRequest request, CancellationToken cancellationToken)
    {
        var binding = await settings.GetTelegramAgentAsync(request.AgentId, cancellationToken);
        if (!binding.Enabled || !binding.PollingEnabled) return new(binding.AgentId, binding.ChannelId, "{\"ok\":true,\"result\":[]}", binding.AllowedUsers ?? [], binding.ParseMode, false);
        var client = CreateClient();
        using var response = await client.GetAsync($"/bot{binding.BotToken}/getUpdates?timeout={Math.Clamp(request.TimeoutSeconds, 0, 25)}&offset={Math.Max(0, request.Offset)}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict) return new(binding.AgentId, binding.ChannelId, "{\"ok\":false,\"result\":[]}", binding.AllowedUsers ?? [], binding.ParseMode, true, true);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (body.Length > policy.TelegramApiBodyBytes) throw new InvalidDataException();
        using var _ = JsonDocument.Parse(body);
        return new(binding.AgentId, binding.ChannelId, body, binding.AllowedUsers ?? [], binding.ParseMode, true);
    }

    public async Task<EgressTelegramOperationResult> ActionAsync(EgressTelegramActionRequest request, CancellationToken cancellationToken)
    {
        var binding = await settings.GetTelegramAgentAsync(request.AgentId, cancellationToken);
        if (!IsAllowed(binding.AllowedUsers, request.ChatId)) return new(false, "telegram_chat_denied", "The Telegram chat is not authorized.");
        var result = await PostAsync(binding.BotToken, "sendChatAction", new { chat_id = request.ChatId, action = request.Action }, cancellationToken);
        return result.Success ? new(true) : new(false, "telegram_action_failed", "Telegram could not update the chat action.");
    }

    public async Task<EgressTelegramOperationResult> CallbackAsync(EgressTelegramCallbackRequest request, CancellationToken cancellationToken)
    {
        var binding = await settings.GetTelegramAgentAsync(request.AgentId, cancellationToken);
        var result = await PostAsync(binding.BotToken, "answerCallbackQuery", new { callback_query_id = request.CallbackQueryId, text = request.Text, show_alert = request.ShowAlert }, cancellationToken);
        return result.Success ? new(true) : new(false, "telegram_callback_failed", "Telegram could not answer the callback.");
    }

    public async Task<EgressTelegramOperationResult> EditAsync(EgressTelegramEditRequest request, CancellationToken cancellationToken)
    {
        var binding = await settings.GetTelegramAgentAsync(request.AgentId, cancellationToken);
        if (!IsAllowed(binding.AllowedUsers, request.ChatId)) return new(false, "telegram_chat_denied", "The Telegram chat is not authorized.");
        object payload;
        string operation;
        if (request.Text is not null) { operation = "editMessageText"; payload = new { chat_id = request.ChatId, message_id = request.MessageId, text = request.Text }; }
        else
        {
            operation = "editMessageReplyMarkup";
            object markup = new { inline_keyboard = Array.Empty<object>() };
            if (!string.IsNullOrWhiteSpace(request.ReplyMarkupJson)) markup = JsonSerializer.Deserialize<JsonElement>(request.ReplyMarkupJson);
            payload = new { chat_id = request.ChatId, message_id = request.MessageId, reply_markup = markup };
        }
        var result = await PostAsync(binding.BotToken, operation, payload, cancellationToken);
        return result.Success ? new(true) : new(false, "telegram_edit_failed", "Telegram could not edit the message.");
    }

    public async Task<EgressTelegramFileResult> DownloadAsync(EgressTelegramFileRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var binding = await settings.GetTelegramAgentAsync(request.AgentId, cancellationToken);
            var metadata = await PostAsync(binding.BotToken, "getFile", new { file_id = request.FileId }, cancellationToken);
            if (!metadata.Success || metadata.Body is null) return new(false, null, null, null, 0, "telegram_file_unavailable");
            using var document = JsonDocument.Parse(metadata.Body);
            var filePath = document.RootElement.GetProperty("result").GetProperty("file_path").GetString();
            if (string.IsNullOrWhiteSpace(filePath) || filePath.Contains("..", StringComparison.Ordinal)) return new(false, null, null, null, 0, "telegram_file_invalid");
            var client = CreateClient(policy.TelegramFileBodyBytes);
            using var response = await client.GetAsync($"/file/bot{binding.BotToken}/{filePath}", cancellationToken);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (bytes.Length > policy.TelegramAttachmentBytes) throw new InvalidDataException();
            return new(true, Path.GetFileName(filePath), response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream", Convert.ToBase64String(bytes), bytes.Length);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning("Telegram download failed with {ExceptionType}.", ex.GetType().Name);
            return new(false, null, null, null, 0, "telegram_file_unavailable");
        }
    }

    private async Task<TelegramRuntime> ResolveAsync(string agentId, string? channelId, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(channelId))
        {
            var channel = await settings.GetTelegramChannelAsync(channelId, cancellationToken);
            return new(channel.BotToken, channel.AllowedUsers ?? [], channel.ParseMode);
        }
        var agent = await settings.GetTelegramAgentAsync(agentId, cancellationToken);
        return new(agent.BotToken, agent.AllowedUsers ?? [], agent.ParseMode);
    }

    private HttpClient CreateClient(int? bodyLimit = null)
    {
        var client = outbound.Create(Origin, false, TimeSpan.FromSeconds(35), bodyLimit ?? policy.TelegramApiBodyBytes);
        client.BaseAddress = Origin;
        return client;
    }

    private async Task<TelegramResponse> PostAsync(string token, string operation, object payload, CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        using var response = await client.PostAsJsonAsync($"/bot{token}/{operation}", payload, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return new(response.IsSuccessStatusCode, body);
    }

    private static bool IsAllowed(IReadOnlyList<TelegramChannelAllowedUserRecord>? users, long chatId) => users?.Any(x => x.ChatId == chatId && !string.IsNullOrWhiteSpace(x.UserId)) == true;
    private static long? ReadMessageId(string? body)
    {
        try { using var document = JsonDocument.Parse(body ?? "{}"); return document.RootElement.GetProperty("result").GetProperty("message_id").GetInt64(); }
        catch { return null; }
    }
    private static IReadOnlyList<string> Split(string text)
    {
        if (string.IsNullOrEmpty(text)) return [string.Empty];
        var result = new List<string>();
        for (var offset = 0; offset < text.Length; offset += MaxText) result.Add(text.Substring(offset, Math.Min(MaxText, text.Length - offset)));
        return result;
    }
    private sealed record TelegramRuntime(string BotToken, IReadOnlyList<TelegramChannelAllowedUserRecord> AllowedUsers, string ParseMode);
    private sealed record TelegramResponse(bool Success, string? Body);
}
