using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Settings.Data;

namespace OpenParrot.Settings.Services;

internal static class SettingsKeyWrapping
{
    private const string CertificatePathKey = "OpenParrot:Settings:WrappingCertificatePath";
    private const string CertificatePasswordKey = "OpenParrot:Settings:WrappingCertificatePassword";
    private const string NewCertificatePathKey = "OpenParrot:Settings:NewWrappingCertificatePath";
    private const string NewCertificatePasswordKey = "OpenParrot:Settings:NewWrappingCertificatePassword";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static X509Certificate2? LoadCertificate(IConfiguration configuration, IHostEnvironment environment)
        => LoadCertificate(configuration[CertificatePathKey], configuration[CertificatePasswordKey], environment.IsProduction(), CertificatePathKey);

    private static X509Certificate2? LoadCertificate(string? path, string? password, bool required, string settingName)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            if (required) throw new InvalidOperationException($"{settingName} is required.");
            return null;
        }
        var certificate = X509CertificateLoader.LoadPkcs12FromFile(Path.GetFullPath(path), password, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
        if (!certificate.HasPrivateKey) { certificate.Dispose(); throw new InvalidOperationException("The Settings wrapping certificate must contain its private key."); }
        var now = DateTimeOffset.UtcNow;
        if (certificate.NotBefore.ToUniversalTime() > now || certificate.NotAfter.ToUniversalTime() <= now) { certificate.Dispose(); throw new InvalidOperationException("The Settings wrapping certificate is not currently valid."); }
        return certificate;
    }

    public static async Task ValidateKeyRingAsync(SettingsDbContext db, bool certificateRequired, CancellationToken cancellationToken)
    {
        if (!certificateRequired) return;
        var keys = await db.DataProtectionKeys.AsNoTracking().Select(static key => key.Xml).ToListAsync(cancellationToken);
        var unwrapped = keys.Count(static xml => string.IsNullOrWhiteSpace(xml) || !xml.Contains("encryptedSecret", StringComparison.OrdinalIgnoreCase));
        if (unwrapped > 0) throw new InvalidOperationException($"Settings contains {unwrapped} unwrapped Data Protection key row(s). Run migrate-structural-isolation with services stopped and a verified backup before startup.");
    }

    public static async Task<bool> RunMaintenanceAsync(
        string[] args,
        IConfiguration configuration,
        SettingsDbContext db,
        IServiceProvider services,
        X509Certificate2? currentCertificate,
        CancellationToken cancellationToken)
    {
        var command = args.FirstOrDefault()?.ToLowerInvariant();
        if (command is not ("settings-wrapper-diagnose" or "settings-wrapper-backup" or "settings-wrapper-restore" or "settings-wrapper-rotate" or "settings-emergency-rekey")) return false;
        if (currentCertificate is null) throw new InvalidOperationException("Settings wrapper maintenance requires the current wrapping certificate.");

        if (command == "settings-wrapper-diagnose")
        {
            await ValidateKeyRingAsync(db, true, cancellationToken);
            var keys = services.GetRequiredService<IKeyManager>().GetAllKeys();
            var protector = services.GetRequiredService<IDataProtectionProvider>().CreateProtector("OpenParrot.Settings.WrapperDiagnostic.v1");
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            if (!string.Equals(nonce, protector.Unprotect(protector.Protect(nonce)), StringComparison.Ordinal)) throw new InvalidOperationException("Settings Data Protection round-trip failed.");
            Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", keyCount = keys.Count, wrapperThumbprint = currentCertificate.Thumbprint, decryptable = true }));
            return true;
        }

        var backupPath = configuration["OpenParrot:Settings:WrapperBackupPath"] ?? args.ElementAtOrDefault(1);
        if (string.IsNullOrWhiteSpace(backupPath)) throw new InvalidOperationException("A wrapper backup path is required.");
        backupPath = Path.GetFullPath(backupPath);

        if (command == "settings-wrapper-backup")
        {
            await WriteBackupAsync(db, currentCertificate, backupPath, cancellationToken);
            Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", operation = "backup", path = backupPath, plaintextSecretsIncluded = false }));
            return true;
        }

        if (command == "settings-wrapper-restore")
        {
            if (await db.DataProtectionKeys.AnyAsync(cancellationToken)) throw new InvalidOperationException("Restore requires an empty DataProtectionKeys table; replacement is intentionally denied.");
            var backup = await ReadBackupAsync(backupPath, currentCertificate, cancellationToken);
            if (!string.Equals(backup.WrapperThumbprint, currentCertificate.Thumbprint, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The backup belongs to a different wrapping certificate.");
            foreach (var key in backup.Keys) db.DataProtectionKeys.Add(new DataProtectionKey { FriendlyName = key.FriendlyName, Xml = key.Xml });
            await db.SaveChangesAsync(cancellationToken);
            await ValidateKeyRingAsync(db, true, cancellationToken);
            _ = services.GetRequiredService<IKeyManager>().GetAllKeys();
            Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", operation = "restore", keyCount = backup.Keys.Count }));
            return true;
        }

        if (command == "settings-emergency-rekey")
        {
            if (!File.Exists(backupPath))
                throw new InvalidOperationException("Emergency re-key requires a verified wrapper backup created before the operation.");
            var verifiedBackup = await ReadBackupAsync(backupPath, currentCertificate, cancellationToken);
            if (!string.Equals(verifiedBackup.WrapperThumbprint, currentCertificate.Thumbprint, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The verified backup does not match the active wrapping certificate.");

            var selector = configuration["OpenParrot:Settings:CompromisedDataProtectionKeyIds"]
                ?? args.ElementAtOrDefault(2);
            if (!string.Equals(selector?.Trim(), "all", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Emergency re-key requires OpenParrot:Settings:CompromisedDataProtectionKeyIds=all; partial retirement is intentionally unsupported.");

            var keyManager = services.GetRequiredService<IKeyManager>();
            var oldKeyIds = keyManager.GetAllKeys().Select(static key => key.KeyId).ToHashSet();
            var now = DateTimeOffset.UtcNow;
            var newKey = keyManager.CreateNewKey(now.AddMinutes(-1), now.AddDays(90));
            if (oldKeyIds.Contains(newKey.KeyId))
                throw new InvalidOperationException("The emergency Data Protection key was not unique.");

            var store = services.GetRequiredService<SettingsStore>();
            await using var rekeyTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var report = await store.ReprotectAllSecretsForStructuralIsolationAsync(cancellationToken, newKey.KeyId);
            if (report.KeyIds.Any(keyId => keyId != newKey.KeyId))
                throw new InvalidOperationException("Not every Settings secret was protected by the emergency replacement key; old keys were retained.");

            var rows = await db.DataProtectionKeys.ToListAsync(cancellationToken);
            var retired = 0;
            foreach (var row in rows)
            {
                var keyId = ReadKeyId(row.Xml);
                if (keyId == newKey.KeyId) continue;
                db.DataProtectionKeys.Remove(row);
                retired++;
            }
            if (retired == 0)
                throw new InvalidOperationException("Emergency re-key found no prior Data Protection keys to retire.");
            await db.SaveChangesAsync(cancellationToken);
            await ValidateKeyRingAsync(db, true, cancellationToken);
            await rekeyTransaction.CommitAsync(cancellationToken);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = "ok",
                operation = "emergency-rekey",
                protectedValueCount = report.ProtectedValueCount,
                retiredKeyCount = retired,
                activeKeyId = newKey.KeyId
            }));
            return true;
        }

        if (!File.Exists(backupPath)) throw new InvalidOperationException("Rotation requires a verified wrapper backup created before the operation.");
        var rotationBackup = await ReadBackupAsync(backupPath, currentCertificate, cancellationToken);
        if (!string.Equals(rotationBackup.WrapperThumbprint, currentCertificate.Thumbprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The verified backup does not match the active wrapping certificate.");
        using var newCertificate = LoadCertificate(configuration[NewCertificatePathKey], configuration[NewCertificatePasswordKey], true, NewCertificatePathKey)!;
        await RotateAsync(db, currentCertificate, newCertificate, cancellationToken);
        Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", operation = "rotate", oldThumbprint = currentCertificate.Thumbprint, newThumbprint = newCertificate.Thumbprint }));
        return true;
    }

    private static async Task RotateAsync(SettingsDbContext db, X509Certificate2 oldCertificate, X509Certificate2 newCertificate, CancellationToken cancellationToken)
    {
        var rows = await db.DataProtectionKeys.ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            var document = XElement.Parse(row.Xml ?? throw new InvalidOperationException("Data Protection key XML is missing."), LoadOptions.PreserveWhitespace);
            var encryptedSecret = document.Descendants().SingleOrDefault(element => element.Name.LocalName == "encryptedSecret")
                ?? throw new InvalidOperationException("Data Protection key is not certificate-wrapped.");
            RewrapEncryptedSessionKey(encryptedSecret, oldCertificate, newCertificate);
            row.Xml = document.ToString(SaveOptions.DisableFormatting);
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    internal static Guid ReadKeyId(string? xml)
    {
        var document = XElement.Parse(
            xml ?? throw new InvalidOperationException("Data Protection key XML is missing."),
            LoadOptions.PreserveWhitespace);
        var value = document.Attribute("id")?.Value
            ?? document.DescendantsAndSelf().FirstOrDefault(element => element.Name.LocalName == "key")?.Attribute("id")?.Value;
        return Guid.TryParse(value, out var keyId)
            ? keyId
            : throw new InvalidOperationException("Data Protection key XML has no valid key id.");
    }

    internal static void RewrapEncryptedSessionKey(XElement encryptedSecret, X509Certificate2 oldCertificate, X509Certificate2 newCertificate) // gitleaks:allow -- parameter types, not a credential
    {
        var encryptedKey = encryptedSecret.Descendants().SingleOrDefault(element => element.Name.LocalName == "EncryptedKey")
            ?? throw new InvalidOperationException("Wrapped Data Protection key does not contain an encrypted session key.");
        var encryptionMethod = encryptedKey.Elements().Single(element => element.Name.LocalName == "EncryptionMethod");
        var algorithm = encryptionMethod.Attribute("Algorithm")?.Value;
        var padding = algorithm switch
        {
            "http://www.w3.org/2001/04/xmlenc#rsa-1_5" => RSAEncryptionPadding.Pkcs1,
            "http://www.w3.org/2001/04/xmlenc#rsa-oaep-mgf1p" => RSAEncryptionPadding.OaepSHA1,
            "http://www.w3.org/2009/xmlenc11#rsa-oaep" => ResolveXmlEncryption11Padding(encryptionMethod),
            _ => throw new InvalidOperationException("The wrapped key uses an unsupported RSA encryption algorithm.")
        };
        var cipherValue = encryptedKey.Descendants().Single(element => element.Name.LocalName == "CipherValue");
        using var oldRsa = oldCertificate.GetRSAPrivateKey() ?? throw new InvalidOperationException("The old wrapper has no RSA private key.");
        using var newRsa = newCertificate.GetRSAPublicKey() ?? throw new InvalidOperationException("The new wrapper has no RSA public key.");
        var sessionKey = oldRsa.Decrypt(Convert.FromBase64String(cipherValue.Value), padding);
        try
        {
            // .NET's certificate XML encryptor can produce the legacy PKCS#1 transport.
            // Read it only in this offline maintenance path and upgrade the replacement
            // to OAEP, which the standard Data Protection decryptor supports.
            var replacementPadding = padding == RSAEncryptionPadding.Pkcs1 ? RSAEncryptionPadding.OaepSHA1 : padding;
            cipherValue.Value = Convert.ToBase64String(newRsa.Encrypt(sessionKey, replacementPadding));
            if (padding == RSAEncryptionPadding.Pkcs1)
                encryptionMethod.SetAttributeValue("Algorithm", "http://www.w3.org/2001/04/xmlenc#rsa-oaep-mgf1p");
        }
        finally { CryptographicOperations.ZeroMemory(sessionKey); }
        var certificateElement = encryptedKey.Descendants().SingleOrDefault(element => element.Name.LocalName == "X509Certificate")
            ?? throw new InvalidOperationException("Wrapped Data Protection key does not identify its certificate.");
        certificateElement.Value = Convert.ToBase64String(newCertificate.RawData);
    }

    private static RSAEncryptionPadding ResolveXmlEncryption11Padding(XElement encryptionMethod)
    {
        var digest = encryptionMethod.Descendants().SingleOrDefault(element => element.Name.LocalName == "DigestMethod")?.Attribute("Algorithm")?.Value
            ?? "http://www.w3.org/2001/04/xmlenc#sha256";
        return digest switch
        {
            "http://www.w3.org/2000/09/xmldsig#sha1" => RSAEncryptionPadding.OaepSHA1,
            "http://www.w3.org/2001/04/xmlenc#sha256" => RSAEncryptionPadding.OaepSHA256,
            "http://www.w3.org/2001/04/xmldsig-more#sha384" => RSAEncryptionPadding.OaepSHA384,
            "http://www.w3.org/2001/04/xmlenc#sha512" => RSAEncryptionPadding.OaepSHA512,
            _ => throw new InvalidOperationException("The wrapped key uses an unsupported OAEP digest algorithm.")
        };
    }

    private static async Task WriteBackupAsync(SettingsDbContext db, X509Certificate2 certificate, string path, CancellationToken cancellationToken)
    {
        var keys = await db.DataProtectionKeys.AsNoTracking().OrderBy(key => key.Id).Select(key => new WrappedKeyBackupRow(key.FriendlyName, key.Xml!)).ToListAsync(cancellationToken);
        var payload = new WrappedKeyBackupPayload(1, DateTimeOffset.UtcNow, certificate.Thumbprint, keys);
        var payloadBytes = SerializePayload(payload);
        using var signer = certificate.GetRSAPrivateKey() ?? throw new InvalidOperationException("The Settings wrapping certificate must contain an RSA private key.");
        var backup = new WrappedKeyBackup(
            payload.Version,
            payload.ExportedAt,
            payload.WrapperThumbprint,
            Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant(),
            Convert.ToBase64String(signer.SignData(payloadBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)),
            payload.Keys);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException("Backup path must have a parent directory."));
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(backup, JsonOptions), new UTF8Encoding(false), cancellationToken);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static async Task<WrappedKeyBackup> ReadBackupAsync(string path, X509Certificate2 certificate, CancellationToken cancellationToken)
    {
        var backup = JsonSerializer.Deserialize<WrappedKeyBackup>(await File.ReadAllTextAsync(path, cancellationToken), JsonOptions)
            ?? throw new InvalidOperationException("Wrapper backup is invalid.");
        if (backup.Version != 1 || backup.Keys.Count == 0) throw new InvalidOperationException("Wrapper backup is invalid.");
        var payloadBytes = SerializePayload(new WrappedKeyBackupPayload(backup.Version, backup.ExportedAt, backup.WrapperThumbprint, backup.Keys));
        var digest = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();
        byte[] signature;
        try { signature = Convert.FromBase64String(backup.Signature); }
        catch (FormatException ex) { throw new InvalidOperationException("Wrapper backup signature is invalid.", ex); }
        using var verifier = certificate.GetRSAPublicKey() ?? throw new InvalidOperationException("The Settings wrapping certificate must contain an RSA public key.");
        if (!string.Equals(backup.Sha256, digest, StringComparison.OrdinalIgnoreCase)
            || !verifier.VerifyData(payloadBytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new InvalidOperationException("Wrapper backup failed integrity and authenticity validation.");
        return backup;
    }

    private static byte[] SerializePayload(WrappedKeyBackupPayload payload)
        => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOptions));

    private sealed record WrappedKeyBackup(int Version, DateTimeOffset ExportedAt, string WrapperThumbprint, string Sha256, string Signature, IReadOnlyList<WrappedKeyBackupRow> Keys);
    private sealed record WrappedKeyBackupPayload(int Version, DateTimeOffset ExportedAt, string WrapperThumbprint, IReadOnlyList<WrappedKeyBackupRow> Keys);
    private sealed record WrappedKeyBackupRow(string? FriendlyName, string Xml);
}
