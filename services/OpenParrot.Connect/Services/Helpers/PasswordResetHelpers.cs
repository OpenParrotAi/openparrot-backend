using System.Net;

namespace OpenParrot.Connect.Services.Helpers;

internal static class PasswordResetHelpers
{
    public const string SystemEmailAccountId = "system-password-reset";

    public static string BuildText(string displayName, string token, DateTimeOffset expiresAt) =>
        $"Hello {displayName},\n\nA password reset was requested for your OpenParrot account. " +
        $"Open the Tauri desktop app, choose Reset password, and enter this token before {expiresAt:O}:\n\n" +
        $"{token}\n\nIf you did not expect this message, ignore it.";

    public static string BuildHtml(string displayName, string token, DateTimeOffset expiresAt)
    {
        var encodedName = WebUtility.HtmlEncode(displayName);
        var encodedToken = WebUtility.HtmlEncode(token);
        var encodedExpires = WebUtility.HtmlEncode(expiresAt.ToString("O"));
        return $"<p>Hello {encodedName},</p>" +
            "<p>A password reset was requested for your OpenParrot account.</p>" +
            "<p>Open the Tauri desktop app, choose <strong>Reset password</strong>, and enter this token:</p>" +
            $"<p><code>{encodedToken}</code></p>" +
            $"<p>This token expires at {encodedExpires}.</p>" +
            "<p>If you did not expect this message, ignore it.</p>";
    }
}
