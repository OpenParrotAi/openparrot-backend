using OpenParrot.Shared.Contracts;

namespace OpenParrot.Connect.Services.Helpers;

/// <summary>
/// Telegram-flow side-effect helpers (typing indicators). Best-effort by
/// design — must never fail the surrounding endpoint flow. The reset
/// confirmation queue helper lives in <see cref="SessionResetHelpers"/>
/// alongside the reset-detection logic.
/// </summary>
internal static class TelegramFlowHelpers
{
    public static async Task StartTelegramTypingAsync(
        TelegramDeliveryService telegramDeliveryService,
        string agentId,
        long chatId,
        string operationId,
        CancellationToken cancellationToken)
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
            // Typing is best effort and must not block Telegram routing.
        }
    }

    public static async Task StopTelegramTypingAsync(
        TelegramDeliveryService telegramDeliveryService,
        string operationId,
        CancellationToken cancellationToken)
    {
        try
        {
            await telegramDeliveryService.StopChatActionAsync(operationId, cancellationToken);
        }
        catch
        {
            // Typing stop is best effort and must not block Telegram routing.
        }
    }
}
