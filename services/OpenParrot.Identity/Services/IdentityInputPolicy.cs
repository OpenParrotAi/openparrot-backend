namespace OpenParrot.Identity.Services;

public static class IdentityInputPolicy
{
    public const int MinimumPasswordLength = 8;
    public const int MaximumPasswordLength = 256;
    public const int MaximumEmailLength = 256;
    public const int MaximumTokenLength = 256;

    public static bool IsPasswordValid(string? password) =>
        !string.IsNullOrWhiteSpace(password)
        && password.Length is >= MinimumPasswordLength and <= MaximumPasswordLength;

    public static bool IsPasswordInputBounded(string? password) =>
        !string.IsNullOrEmpty(password) && password.Length <= MaximumPasswordLength;

    public static void ValidatePassword(string? password)
    {
        if (!IsPasswordValid(password))
        {
            throw new ArgumentException($"Password must be between {MinimumPasswordLength} and {MaximumPasswordLength} characters.");
        }
    }

    public static bool IsEmailBounded(string? email) =>
        !string.IsNullOrWhiteSpace(email) && email.Trim().Length <= MaximumEmailLength;

    public static string NormalizeEmail(string email) =>
        string.IsNullOrWhiteSpace(email) ? string.Empty : email.Trim().ToLowerInvariant();
}
