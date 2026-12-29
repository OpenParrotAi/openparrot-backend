using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class MeshCertificateRenewalTests
{
    [Fact]
    public async Task ExistingClientAndServer_UseNewPairsAcrossAnIntermediate_AndCanRollBack()
    {
        if (OperatingSystem.IsWindows()) return; // The deployment uses Unix directory links.
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var root = Authority("root", null);
            using var issuer = Authority("issuer", root);
            string first = WriteGeneration(directory, root, issuer, 'a');
            string second = WriteGeneration(directory, root, issuer, 'b');
            var current = Path.Combine(directory.FullName, "current");
            void Activate(char id)
            {
                if (Directory.Exists(current)) Directory.Delete(current);
                Directory.CreateSymbolicLink(current, "g-" + new string(id, 24));
            }

            Activate('a');
            var builder = WebApplication.CreateBuilder();
            const string mesh = "OpenParrot:Security:InternalMesh:";
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPNETCORE_URLS"] = "https://localhost:0",
                [mesh + "Enabled"] = "true",
                [mesh + "TrustedCaCertificatePath"] = Path.Combine(current, "trust.pem"),
                [mesh + "ServerCertificatePath"] = Path.Combine(current, "connect.crt"),
                [mesh + "ClientCertificatePath"] = Path.Combine(current, "connect.crt")
            });
            OpenParrotInternalMeshTls.ConfigureServer(builder);
            await using var app = builder.Build();
            app.MapGet("/", (HttpContext context) => context.Connection.ClientCertificate!.Thumbprint);
            await app.StartAsync();
            using var client = new HttpClient(OpenParrotInternalMeshTls.CreatePrimaryHandler(app.Configuration));
            var url = "https://localhost:" + new Uri(app.Urls.Single()).Port;
            await AssertServerCertificateAsync(url, current, first);
            Assert.Equal(first, await client.GetStringAsync(url));
            Activate('b');
            await AssertServerCertificateAsync(url, current, second);
            Assert.Equal(second, await client.GetStringAsync(url));
            Activate('a');
            await AssertServerCertificateAsync(url, current, first);
            Assert.Equal(first, await client.GetStringAsync(url));
            await app.StopAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task AssertServerCertificateAsync(string url, string current, string expected)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("localhost", new Uri(url).Port);
        using var certificate = X509Certificate2.CreateFromPemFile(
            Path.Combine(current, "connect.crt"), Path.Combine(current, "connect.key"));
        using var tls = new SslStream(client.GetStream(), false,
            (_, peer, _, _) => peer?.GetCertHashString() == expected);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            ClientCertificates = [certificate],
            AllowTlsResume = false
        });
        Assert.Equal(expected, tls.RemoteCertificate?.GetCertHashString());
    }

    [Fact]
    public void IntermediateCannotBecomeAnIndependentTrustAnchor()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var root = Authority("trusted", null);
            using var unrelated = Authority("untrusted", null);
            WriteGeneration(directory, root, unrelated, 'a');
            var current = Path.Combine(directory.FullName, "current");
            Directory.CreateSymbolicLink(current, "g-" + new string('a', 24));
            using var leaf = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(current, "connect.crt"));
            var config = new ConfigurationManager
            {
                ["OpenParrot:Security:InternalMesh:Enabled"] = "true",
                ["OpenParrot:Security:InternalMesh:TrustedCaCertificatePath"] = Path.Combine(current, "trust.pem")
            };
            var context = new DefaultHttpContext();
            context.Connection.ClientCertificate = leaf;
            Assert.False(OpenParrotInternalMeshTls.ValidateCallerCertificate(context, config, "connect", out var error));
            Assert.Contains("not trusted", error);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static X509Certificate2 Authority(string name, X509Certificate2? root)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, root is null ? 1 : 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        if (root is null) return request.CreateSelfSigned(now.AddDays(-2), now.AddDays(10));
        using var signed = request.Create(root, now.AddDays(-1), now.AddDays(5), RandomNumberGenerator.GetBytes(16));
        return signed.CopyWithPrivateKey(key);
    }

    private static string WriteGeneration(DirectoryInfo directory, X509Certificate2 root, X509Certificate2 issuer, char id)
    {
        var path = directory.CreateSubdirectory("g-" + new string(id, 24)).FullName;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=openparrotai-connect", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddDnsName("openparrotai-connect");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1"), new("1.3.6.1.5.5.7.3.2") }, false));
        var now = DateTimeOffset.UtcNow;
        using var leaf = request.Create(issuer, now.AddHours(-1), now.AddDays(1), RandomNumberGenerator.GetBytes(16));
        File.WriteAllText(Path.Combine(path, "trust.pem"), root.ExportCertificatePem() + "\n" + issuer.ExportCertificatePem());
        File.WriteAllText(Path.Combine(path, "connect.crt"), leaf.ExportCertificatePem());
        File.WriteAllText(Path.Combine(path, "connect.key"), key.ExportPkcs8PrivateKeyPem());
        return leaf.Thumbprint;
    }
}
