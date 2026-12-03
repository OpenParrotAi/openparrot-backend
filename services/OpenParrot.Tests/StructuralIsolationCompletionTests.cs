using System.Formats.Tar;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Settings.Services;
using OpenParrot.ToolRunner;
using Xunit;

namespace OpenParrot.Tests;

public sealed class StructuralIsolationCompletionTests
{
    [Fact]
    public void SettingsWrapperRotation_RewrapsSessionKeyForNewCertificate()
    {
        using var oldCertificate = CreateCertificate("old-wrapper");
        using var newCertificate = CreateCertificate("new-wrapper");
        var sessionKey = RandomNumberGenerator.GetBytes(32);
        using var oldPublic = oldCertificate.GetRSAPublicKey()!;
        var wrapped = oldPublic.Encrypt(sessionKey, RSAEncryptionPadding.OaepSHA1);
        var secret = XElement.Parse($"""
            <encryptedSecret>
              <EncryptedData xmlns="http://www.w3.org/2001/04/xmlenc#">
                <KeyInfo xmlns="http://www.w3.org/2000/09/xmldsig#">
                  <EncryptedKey xmlns="http://www.w3.org/2001/04/xmlenc#">
                    <EncryptionMethod Algorithm="http://www.w3.org/2001/04/xmlenc#rsa-oaep-mgf1p" />
                    <KeyInfo xmlns="http://www.w3.org/2000/09/xmldsig#"><X509Data><X509Certificate>{Convert.ToBase64String(oldCertificate.RawData)}</X509Certificate></X509Data></KeyInfo>
                    <CipherData><CipherValue>{Convert.ToBase64String(wrapped)}</CipherValue></CipherData>
                  </EncryptedKey>
                </KeyInfo>
              </EncryptedData>
            </encryptedSecret>
            """);

        SettingsKeyWrapping.RewrapEncryptedSessionKey(secret, oldCertificate, newCertificate);

        var encryptedKey = secret.Descendants().Single(element => element.Name.LocalName == "EncryptedKey");
        var cipher = Convert.FromBase64String(encryptedKey.Descendants().Single(element => element.Name.LocalName == "CipherValue").Value);
        using var newPrivate = newCertificate.GetRSAPrivateKey()!;
        Assert.Equal(sessionKey, newPrivate.Decrypt(cipher, RSAEncryptionPadding.OaepSHA1));
        Assert.Equal(Convert.ToBase64String(newCertificate.RawData), encryptedKey.Descendants().Single(element => element.Name.LocalName == "X509Certificate").Value);
    }

    [Fact]
    public void SettingsWrapperRotation_AcceptsActualDotNetCertificateXml_AndUpgradesLegacyTransport()
    {
        using var oldCertificate = CreateCertificate("legacy-wrapper");
        using var newCertificate = CreateCertificate("replacement-wrapper");
        var encryptor = new CertificateXmlEncryptor(oldCertificate, NullLoggerFactory.Instance);
        var encrypted = encryptor.Encrypt(new XElement("secret", "test-only-payload"));
        var secret = new XElement("encryptedSecret", encrypted.EncryptedElement);
        var key = secret.Descendants().Single(e => e.Name.LocalName == "EncryptedKey");
        var method = key.Elements().Single(e => e.Name.LocalName == "EncryptionMethod");
        Assert.Equal("http://www.w3.org/2001/04/xmlenc#rsa-1_5", method.Attribute("Algorithm")?.Value);
        var cipher = key.Descendants().Single(e => e.Name.LocalName == "CipherValue");
        using var oldRsa = oldCertificate.GetRSAPrivateKey()!;
        var expected = oldRsa.Decrypt(Convert.FromBase64String(cipher.Value), RSAEncryptionPadding.Pkcs1);

        SettingsKeyWrapping.RewrapEncryptedSessionKey(secret, oldCertificate, newCertificate);

        Assert.Equal("http://www.w3.org/2001/04/xmlenc#rsa-oaep-mgf1p", method.Attribute("Algorithm")?.Value);
        using var newRsa = newCertificate.GetRSAPrivateKey()!;
        Assert.Equal(expected, newRsa.Decrypt(Convert.FromBase64String(cipher.Value), RSAEncryptionPadding.OaepSHA1));
        Assert.ThrowsAny<CryptographicException>(() => oldRsa.Decrypt(Convert.FromBase64String(cipher.Value), RSAEncryptionPadding.OaepSHA1));
        CryptographicOperations.ZeroMemory(expected);
    }

    [Fact]
    public void SettingsEmergencyRekey_ReadsEnvelopeAndRepositoryKeyIds()
    {
        var keyDirectory = Directory.CreateTempSubdirectory("openparrot-key-id-");
        try
        {
            var provider = DataProtectionProvider.Create(keyDirectory);
            var protectedValue = provider.CreateProtector("test").Protect("secret");
            var keyId = SettingsStore.ReadDataProtectionKeyId(protectedValue);
            var repositoryXml = $"<repository><key id=\"{keyId:D}\" version=\"1\" /></repository>";

            Assert.NotEqual(Guid.Empty, keyId);
            Assert.Equal(keyId, SettingsKeyWrapping.ReadKeyId(repositoryXml));
        }
        finally
        {
            keyDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void CertificateWrappedKeyRing_ReopensSecretsAndRejectsWrongPurpose()
    {
        var keyDirectory = Directory.CreateTempSubdirectory("openparrot-wrapped-key-ring-");
        using var certificate = CreateCertificate("settings-wrapper");
        try
        {
            var provider = DataProtectionProvider.Create(keyDirectory,
                builder => builder.ProtectKeysWithCertificate(certificate));
            var protectedValue = provider.CreateProtector("settings-secret").Protect("test-secret");
            var keyXml = XElement.Load(Assert.Single(keyDirectory.GetFiles("key-*.xml")).FullName);
            Assert.Contains(keyXml.Descendants(), element => element.Name.LocalName == "EncryptedData");

            var reopened = DataProtectionProvider.Create(keyDirectory,
                builder => builder.ProtectKeysWithCertificate(certificate));
            Assert.Equal("test-secret", reopened.CreateProtector("settings-secret").Unprotect(protectedValue));
            Assert.Throws<CryptographicException>(() =>
                reopened.CreateProtector("other-purpose").Unprotect(protectedValue));
        }
        finally
        {
            keyDirectory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("not-base64")]
    [InlineData("AAECAwQFBgcICQ")]
    public void SettingsEmergencyRekey_RejectsInvalidProtectedEnvelope(string value)
    {
        Assert.Throws<InvalidOperationException>(() => SettingsStore.ReadDataProtectionKeyId(value));
    }

    [Fact]
    public void ToolRunnerOutputArchive_IsManifestBackedAndCleanupIsBoundedToExecutionRoot()
    {
        var parent = Directory.CreateTempSubdirectory("openparrot-output-parent-").FullName;
        var execution = Path.Combine(parent, "execution-1");
        Directory.CreateDirectory(Path.Combine(execution, "nested"));
        File.WriteAllText(Path.Combine(execution, "nested", "result.txt"), "result");
        File.WriteAllText(Path.Combine(parent, "must-remain.txt"), "sentinel");
        try
        {
            var archive = BoundedToolOutputArchive.Create(execution, P2PolicyTestValues.ToolRunnerPolicy());
            Assert.NotNull(archive);
            var bytes = Convert.FromBase64String(archive!.Value.Base64);
            Assert.Equal(archive.Value.Sha256, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
            using var reader = new TarReader(new MemoryStream(bytes, false));
            var names = new List<string>();
            TarEntry? entry;
            while ((entry = reader.GetNextEntry()) is not null) names.Add(entry.Name);
            Assert.Contains(".openparrot-output-manifest.json", names);
            Assert.Contains("nested/result.txt", names);

            BoundedToolOutputArchive.Cleanup(execution);
            Assert.False(Directory.Exists(execution));
            Assert.True(File.Exists(Path.Combine(parent, "must-remain.txt")));
        }
        finally
        {
            Directory.Delete(parent, true);
        }
    }

    [Fact]
    public void ToolRunnerOutputArchive_RejectsReservedManifestPath()
    {
        var execution = Directory.CreateTempSubdirectory("openparrot-output-reserved-").FullName;
        File.WriteAllText(Path.Combine(execution, ".openparrot-output-manifest.json"), "untrusted");
        try
        {
            var error = Assert.Throws<WorkerPolicyException>(() =>
                BoundedToolOutputArchive.Create(execution, P2PolicyTestValues.ToolRunnerPolicy()));
            Assert.Equal("output_archive_reserved_path", error.Code);
        }
        finally
        {
            Directory.Delete(execution, true);
        }
    }

    private static X509Certificate2 CreateCertificate(string commonName)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={commonName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
