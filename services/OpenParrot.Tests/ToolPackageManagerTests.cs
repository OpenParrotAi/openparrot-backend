using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using OpenParrot.Settings.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ToolPackageManagerTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task SignedPackage_InstallsDisabled_EnforcesRestrictionsAndRevocation()
    {
        using var fixture = new Fixture();
        var preview = await fixture.Manager.StageAsync(
            new ToolPackageUpload("echo.zip", Convert.ToBase64String(fixture.CreateArchive())), CancellationToken.None);
        Assert.False(preview.IsUpdate);
        var installed = await fixture.Manager.InstallAsync(new ToolPackageInstall(preview.UploadId), CancellationToken.None);
        Assert.False(installed.Enabled);
        var catalog = SignedToolBundle.Load(fixture.Configuration, fixture.Environment);
        Assert.NotNull(catalog.Find("managed_echo"));
        Assert.False(catalog.IsExecutable("managed_echo"));

        var restrictions = new SignedToolBundle.ToolOperatorConstraints(
            TimeoutMs: 500, NetworkAccess: ExternalToolNetworkAccess.None,
            AllowedAgents: ["helper"], AllowedChannels: [ChannelKind.App]);
        await fixture.Manager.SetConfigurationAsync("managed_echo",
            new ToolConfigurationUpdate(true, installed.Revision, restrictions), CancellationToken.None);
        Assert.True(catalog.IsExecutable("managed_echo"));
        Assert.Equal(ExternalToolNetworkAccess.None, catalog.GetConstraints("managed_echo")!.NetworkAccess);
        var definition = catalog.Find("managed_echo")!;
        catalog.VerifyDefinition(definition, ToolRunnerDefinitionDigest.Compute(definition));

        await fixture.Manager.RevokeSignerAsync(preview.SignerFingerprint, CancellationToken.None);
        Assert.False(catalog.IsExecutable("managed_echo"));
        Assert.Throws<InvalidOperationException>(() =>
            catalog.VerifyDefinition(definition, ToolRunnerDefinitionDigest.Compute(definition)));
    }

    [Fact]
    public async Task Upload_RejectsUnsignedFileAndDamagedSignature()
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Manager.StageAsync(
            new ToolPackageUpload("extra.zip", Convert.ToBase64String(fixture.CreateArchive(extraFile: true))),
            CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Manager.StageAsync(
            new ToolPackageUpload("invalid.zip", Convert.ToBase64String(fixture.CreateArchive(badSignature: true))),
            CancellationToken.None));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(fixture.Root, "packages", "uploads")));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("revoked")]
    [InlineData("expired")]
    public async Task Upload_RequiresACurrentTrustedSigner(string state)
    {
        using var fixture = new Fixture();
        var signer = Assert.Single(await fixture.Manager.ListSignersAsync(CancellationToken.None));
        var signersPath = Path.Combine(fixture.Root, "packages", "signers.json");
        using var untrustedKey = RSA.Create(2048);
        if (state == "revoked")
            await fixture.Manager.RevokeSignerAsync(signer.Fingerprint, CancellationToken.None);
        else if (state == "expired")
            File.WriteAllBytes(signersPath, JsonSerializer.SerializeToUtf8Bytes(
                new[] { signer with { NotAfter = DateTimeOffset.UtcNow.AddMinutes(-1) } },
                JsonOptions));

        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Manager.StageBytesAsync(
            "echo.zip", fixture.CreateArchive(signingKey: state == "unknown" ? untrustedKey : null), CancellationToken.None));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(fixture.Root, "packages", "uploads")));
    }

    [Fact]
    public async Task Configuration_CannotExpandSignedTimeoutOrNetwork()
    {
        using var fixture = new Fixture();
        var preview = await fixture.Manager.StageAsync(
            new ToolPackageUpload("echo.zip", Convert.ToBase64String(fixture.CreateArchive())), CancellationToken.None);
        var installed = await fixture.Manager.InstallAsync(new ToolPackageInstall(preview.UploadId), CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.SetConfigurationAsync(
            "managed_echo", new ToolConfigurationUpdate(true, installed.Revision,
                new SignedToolBundle.ToolOperatorConstraints(TimeoutMs: 2000)), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.SetConfigurationAsync(
            "managed_echo", new ToolConfigurationUpdate(true, installed.Revision,
                new SignedToolBundle.ToolOperatorConstraints(NetworkAccess: ExternalToolNetworkAccess.Allow)),
            CancellationToken.None));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("traversal")]
    [InlineData("symlink")]
    [InlineData("tampered")]
    public async Task Upload_RejectsUnsafeOrChangedArchive(string defect)
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Manager.StageBytesAsync(
            "unsafe.zip", fixture.CreateArchive(defect: defect), CancellationToken.None));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(fixture.Root, "packages", "uploads")));
    }

    [Fact]
    public async Task ManagedCatalog_RejectsRevisionMismatch_ButKeepsExpiredSignerVisible()
    {
        using var fixture = new Fixture();
        var preview = await fixture.Manager.StageBytesAsync("echo.zip", fixture.CreateArchive(), CancellationToken.None);
        var installed = await fixture.Manager.InstallAsync(new ToolPackageInstall(preview.UploadId), CancellationToken.None);
        await fixture.Manager.SetEnabledAsync("managed_echo", true, installed.Revision, CancellationToken.None);
        var catalog = SignedToolBundle.Load(fixture.Configuration, fixture.Environment);
        Assert.True(catalog.IsExecutable("managed_echo"));
        var signersPath = Path.Combine(fixture.Root, "packages", "signers.json");
        using (var document = JsonDocument.Parse(File.ReadAllText(signersPath)))
        {
            var signer = document.RootElement[0].Deserialize<ToolSignerRecord>(JsonOptions)!;
            File.WriteAllBytes(signersPath, JsonSerializer.SerializeToUtf8Bytes(
                new[] { signer with { NotAfter = DateTimeOffset.UtcNow.AddMinutes(-1) } }, JsonOptions));
        }
        Assert.NotNull(catalog.Find("managed_echo"));
        Assert.False(catalog.IsExecutable("managed_echo"));
        var manifestPath = Path.Combine(fixture.Root, "packages", "revisions", installed.Revision, "manifest.json");
        var original = File.ReadAllBytes(manifestPath);
        File.WriteAllBytes(manifestPath, original.Concat(new byte[] { (byte)' ' }).ToArray());
        Assert.Throws<InvalidOperationException>(() => catalog.Find("managed_echo"));
    }

    [Fact]
    public async Task Update_RequiresRightsReview_AndKeepsOldRevisionOnRejection()
    {
        using var fixture = new Fixture();
        var first = await fixture.Manager.StageBytesAsync("echo.zip", fixture.CreateArchive(), CancellationToken.None);
        var installed = await fixture.Manager.InstallAsync(new ToolPackageInstall(first.UploadId), CancellationToken.None);
        await fixture.Manager.SetEnabledAsync("managed_echo", true, installed.Revision, CancellationToken.None);
        var identical = await fixture.Manager.StageBytesAsync("echo.zip", fixture.CreateArchive(), CancellationToken.None);
        Assert.Equal(installed.Revision,
            (await fixture.Manager.InstallAsync(new ToolPackageInstall(identical.UploadId), CancellationToken.None)).Revision);

        var update = await fixture.Manager.StageBytesAsync("echo.zip",
            fixture.CreateArchive(timeoutMs: 2000), CancellationToken.None);
        Assert.True(update.IsUpdate);
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Manager.InstallAsync(
            new ToolPackageInstall(update.UploadId), CancellationToken.None));
        var catalog = SignedToolBundle.Load(fixture.Configuration, fixture.Environment);
        Assert.Equal(installed.Revision, catalog.GetManagedRevision("managed_echo"));
        Assert.True(catalog.IsExecutable("managed_echo"));
        var replaced = await fixture.Manager.InstallAsync(
            new ToolPackageInstall(update.UploadId, AcceptRightsExpansion: true), CancellationToken.None);
        Assert.Equal(update.Revision, replaced.Revision);
        Assert.False(replaced.Enabled);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly RSA _rsa = RSA.Create(2048);
        private readonly X509Certificate2 _certificate;
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "openparrot-package-test-" + Guid.NewGuid().ToString("N"));
        public IConfiguration Configuration { get; }
        public IHostEnvironment Environment { get; } = new DevelopmentEnvironment();
        public ToolPackageManager Manager { get; }

        public Fixture()
        {
            Directory.CreateDirectory(Root);
            var request = new CertificateRequest("CN=OpenParrot Package Test", _rsa,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            _certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var certPath = Path.Combine(Root, "signer.crt");
            File.WriteAllBytes(certPath, _certificate.Export(X509ContentType.Cert));
            Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Tools:PackageRoot"] = Path.Combine(Root, "packages"),
                ["OpenParrot:Tools:SigningCertificatePath"] = certPath
            }).Build();
            Manager = new ToolPackageManager(Configuration, Environment);
        }

        public byte[] CreateArchive(bool extraFile = false, bool badSignature = false, string? defect = null,
            int timeoutMs = 1000, RSA? signingKey = null)
        {
            var executable = Encoding.UTF8.GetBytes("#!/bin/sh\nprintf 'ok'\n");
            var definition = new ToolDefinition("managed_echo", "Test echo.", null, "external", timeoutMs,
                Command: new ExternalToolCommand("files/echo.sh", "{\"type\":\"object\"}",
                    Runner: "sh", Sandbox: ExternalToolSandboxMode.GVisor));
            var definitionBytes = JsonSerializer.SerializeToUtf8Bytes(definition, JsonOptions);
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1,
                tools = new[] { new { definitionPath = "definitions/echo.json", sha256 = Digest(definitionBytes) } },
                files = new[] { new { path = "files/echo.sh", sha256 = Digest(executable) } }
            });
            var signature = (signingKey ?? _rsa).SignData(manifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            if (badSignature) signature[0] ^= 0xff;
            using var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                Add(archive, "manifest.json", manifest);
                Add(archive, "manifest.sig", Encoding.UTF8.GetBytes(Convert.ToBase64String(signature)));
                Add(archive, "definitions/echo.json", definitionBytes);
                Add(archive, "files/echo.sh", defect == "tampered" ? Encoding.UTF8.GetBytes("changed") : executable);
                if (extraFile) Add(archive, "files/unsigned.txt", Encoding.UTF8.GetBytes("unsigned"));
                if (defect == "duplicate") Add(archive, "files/echo.sh", executable);
                if (defect == "traversal") Add(archive, "../escape", executable);
                if (defect == "symlink")
                {
                    var link = archive.CreateEntry("files/link");
                    link.ExternalAttributes = 0xA000 << 16;
                    using var writer = link.Open();
                    writer.Write(Encoding.UTF8.GetBytes("/etc/passwd"));
                }
            }
            return stream.ToArray();
        }
        private static void Add(ZipArchive archive, string path, byte[] bytes)
        {
            using var output = archive.CreateEntry(path).Open();
            output.Write(bytes);
        }
        private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        public void Dispose()
        {
            _certificate.Dispose();
            _rsa.Dispose();
            Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class DevelopmentEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "OpenParrot.Tests";
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
