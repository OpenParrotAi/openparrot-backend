using OpenParrot.Shared.Contracts;

namespace OpenParrot.Session.Services.Helpers;

/// <summary>
/// Shared predicate helpers used by the Session message / task endpoints.
/// Lifted out of <c>Program.cs</c>.
/// </summary>
internal static class MessageContentHelpers
{
    /// <summary>
    /// Returns <c>true</c> if the message has either a non-blank content
    /// string or at least one attachment. Used by the inbound message
    /// validator.
    /// </summary>
    public static bool HasMessageContent(string? content, IReadOnlyList<MessageAttachment>? attachments) =>
        !string.IsNullOrWhiteSpace(content) || attachments is { Count: > 0 };
}
