using OpenParrot.Connect.Services.Helpers;
using Xunit;

namespace OpenParrot.Tests;

public sealed class PasswordResetHelpersTests
{
    [Fact]
    public void ResetEmail_ContainsManualTokenAndExpiry_WithoutUrl()
    {
        var expiresAt = new DateTimeOffset(2026, 8, 14, 12, 0, 0, TimeSpan.Zero);

        var text = PasswordResetHelpers.BuildText("Alice", "reset-token-1", expiresAt);
        var html = PasswordResetHelpers.BuildHtml("Alice", "reset-token-1", expiresAt);

        Assert.Contains("reset-token-1", text, StringComparison.Ordinal);
        Assert.Contains(expiresAt.ToString("O"), text, StringComparison.Ordinal);
        Assert.Contains("Tauri desktop app", text, StringComparison.Ordinal);
        Assert.DoesNotContain("http", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("reset-token-1", html, StringComparison.Ordinal);
        Assert.Contains(expiresAt.ToString("O"), html, StringComparison.Ordinal);
        Assert.DoesNotContain("href", html, StringComparison.OrdinalIgnoreCase);
    }
}
