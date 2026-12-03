namespace OpenParrot.Session.Services.Helpers;

/// <summary>
/// Validation helpers for task upsert payloads. Lifted out of
/// <c>Program.cs</c> so the route handlers stay focused on HTTP plumbing.
/// </summary>
internal static class TaskValidationHelpers
{
    /// <summary>
    /// Validates a task create / update payload. Returns <c>null</c> on
    /// success or a human-readable error string on failure.
    /// </summary>
    public static string? ValidateTaskUpsert(string userId, string agentId, string title, string description)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return "userId is required.";
        }

        if (string.IsNullOrWhiteSpace(agentId))
        {
            return "agentId is required.";
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return "title is required.";
        }

        if (title.Trim().Length > 255)
        {
            return "title must be 255 characters or less.";
        }

        if (string.IsNullOrWhiteSpace(description))
        {
            return "description is required.";
        }

        if (description.Trim().Length > 1000)
        {
            return "description must be 1000 characters or less.";
        }

        return null;
    }
}
