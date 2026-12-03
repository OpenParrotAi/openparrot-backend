using OpenParrot.Shared.Contracts;

namespace OpenParrot.Connect.Services.Helpers;

/// <summary>
/// Detects the user-driven <c>/new</c> session-reset command and the
/// confirmation text emitted in response.
/// </summary>
internal static class SessionResetHelpers
{
    public static bool IsSessionResetCommand(string? text) =>
        string.Equals(text?.Trim(), "/new", StringComparison.Ordinal);

    public static string BuildSessionResetConfirmationText() =>
        "Session cleared. The next message starts fresh with the latest system prompt, tools, and skills.";

    public static async Task<bool> IsUserAssignedToAgentAsync(
        AgentSettingsGateway settingsGateway,
        string userId,
        string agentId,
        CancellationToken cancellationToken)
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

    public static async Task QueueTelegramResetConfirmationAsync(
        TelegramDeliveryQueue deliveryQueue,
        string agentId,
        long chatId,
        string? parseMode,
        CancellationToken cancellationToken)
    {
        await deliveryQueue.QueueAsync(
            new QueuedTelegramDelivery(
                Guid.NewGuid().ToString("N"),
                new TelegramOutboundMessage(agentId, chatId, BuildSessionResetConfirmationText(), parseMode ?? "Markdown"),
                DateTimeOffset.UtcNow),
            cancellationToken);
    }
}
