using System.Security.Cryptography;

namespace OpenParrot.Identity.Services;

/// <summary>
/// PBKDF2-HMAC-SHA256 password hasher. Format: v1$iterations$saltBase64$hashBase64.
/// </summary>
public sealed class PasswordHasher
{
    private const int Iterations = 210_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const string Scheme = "v1";
    private readonly string dummyHash;

    public PasswordHasher()
    {
        var dummyPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        dummyHash = Hash(dummyPassword);
    }

    public string Hash(string password)
    {
        IdentityInputPolicy.ValidatePassword(password);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        return $"{Scheme}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public bool Verify(string password, string encoded)
    {
        if (!IdentityInputPolicy.IsPasswordInputBounded(password) || string.IsNullOrEmpty(encoded))
        {
            return false;
        }
        var parts = encoded.Split('$');
        if (parts.Length != 4 || parts[0] != Scheme || !int.TryParse(parts[1], out var iterations))
        {
            return false;
        }
        byte[] salt, expected;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expected = Convert.FromBase64String(parts[3]);
        }
        catch
        {
            return false;
        }
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public bool VerifyForLogin(OpenParrot.Identity.Data.UserEntity? entity, string password)
    {
        var verified = Verify(password, entity?.PasswordHash ?? dummyHash);
        return entity is not null && !entity.Disabled && verified;
    }
}
