using System.Collections.Concurrent;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using System.Text;

namespace OpenParrot.Settings.Services;

public sealed class SettingsSecretProtector(IDataProtectionProvider provider, ILogger<SettingsSecretProtector> logger)
{
    private readonly ConcurrentDictionary<string, byte> loggedDecryptFailures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IDataProtector> purposeProtectors = new(StringComparer.Ordinal);
    private readonly IDataProtector protector = provider.CreateProtector("OpenParrot.Settings.Secrets.v1");

    public string Protect(string value, string? purpose = null)
    {
        return string.IsNullOrWhiteSpace(purpose)
            ? protector.Protect(value)
            : GetPurposeProtector(purpose).Protect(value);
    }

    public string? Unprotect(string? protectedValue, string? purpose = null)
    {
        return UnprotectCore(
            protectedValue,
            string.IsNullOrWhiteSpace(purpose) ? protector : GetPurposeProtector(purpose));
    }

    private IDataProtector GetPurposeProtector(string purpose) =>
        purposeProtectors.GetOrAdd(
            purpose,
            static (value, dataProtectionProvider) =>
                dataProtectionProvider.CreateProtector("OpenParrot.Settings.Secrets.v2", value),
            provider);

    private string? UnprotectCore(string? protectedValue, IDataProtector selectedProtector)
    {
        if (string.IsNullOrWhiteSpace(protectedValue))
        {
            return null;
        }

        try
        {
            return selectedProtector.Unprotect(protectedValue);
        }
        catch (CryptographicException)
        {
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(protectedValue)));
            if (loggedDecryptFailures.TryAdd(fingerprint, 0))
            {
                logger.LogWarning(
                    "Stored settings secret could not be decrypted with the current data-protection key ring. The secret remains unavailable until it is saved again. Fingerprint: {SecretFingerprint}",
                    fingerprint[..12]);
            }

            return null;
        }
    }
}
