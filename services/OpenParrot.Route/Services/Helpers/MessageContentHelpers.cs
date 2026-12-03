using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services.Helpers;

/// <summary>
/// Lightweight request-shape validation helpers used by the route queue
/// endpoint. Kept as a pure static helper so the queue module can call
/// it without pulling in the broader <c>MessageValidationHelpers</c>
/// surface used by Connect.
/// </summary>
internal static class MessageContentHelpers
{
    public static bool HasMessageContent(string? message, IReadOnlyList<MessageAttachment>? attachments)
    {
        return !string.IsNullOrWhiteSpace(message) || attachments is { Count: > 0 };
    }
}
