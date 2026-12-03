using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class SignedToolBundleTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public void StageVerifiedFiles_CopiesOnlyHashVerifiedBundleFiles()
    {
        var fixture = CreateBundle();
        try
        {
            var bundle = SignedToolBundle.Load(fixture.Configuration, ProductionEnvironment.Instance);
            var stage = bundle.StageVerifiedFiles(fixture.WorkspaceRoot);

            Assert.NotNull(stage);
            Assert.Equal(fixture.CommandBytes, File.ReadAllBytes(Path.Combine(stage!, "bin", "echo.sh")));
            Assert.True(File.Exists(Path.Combine(stage, "definitions", "echo.json")));

            SignedToolBundle.CleanupStage(stage);
            Assert.False(Directory.Exists(stage));
        }
        finally
        {
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    [Fact]
    public void StageVerifiedFiles_RejectsReplacementAfterStartupVerification()
    {
        var fixture = CreateBundle();
        try
        {
            var bundle = SignedToolBundle.Load(fixture.Configuration, ProductionEnvironment.Instance);
            File.WriteAllText(fixture.CommandPath, "#!/bin/sh\nprintf 'tampered'\n");

            Assert.Throws<InvalidOperationException>(() => bundle.StageVerifiedFiles(fixture.WorkspaceRoot));
            var stageParent = Path.Combine(fixture.WorkspaceRoot, ".tool-bundle-stage");
            Assert.Empty(Directory.EnumerateDirectories(stageParent));
        }
        finally
        {
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    [Fact]
    public void Load_RejectsAlteredManifestSignature()
    {
        var fixture = CreateBundle();
        try
        {
            File.AppendAllText(Path.Combine(fixture.BundleRoot, "manifest.json"), " ");
            Assert.Throws<InvalidOperationException>(() =>
                SignedToolBundle.Load(fixture.Configuration, ProductionEnvironment.Instance));
        }
        finally
        {
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    private static BundleFixture CreateBundle()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-signed-tools-{Guid.NewGuid():N}");
        var bundleRoot = Path.Combine(root, "bundle");
        var workspaceRoot = Path.Combine(root, "workspace");
        Directory.CreateDirectory(Path.Combine(bundleRoot, "bin"));
        Directory.CreateDirectory(Path.Combine(bundleRoot, "definitions"));
        Directory.CreateDirectory(workspaceRoot);

        var commandBytes = Encoding.UTF8.GetBytes("#!/bin/sh\nprintf 'ok'\n");
        var commandPath = Path.Combine(bundleRoot, "bin", "echo.sh");
        File.WriteAllBytes(commandPath, commandBytes);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(commandPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }

        var definition = new ToolDefinition(
            "signed_echo",
            "Signed echo fixture.",
            null,
            "external",
            1000,
            Command: new ExternalToolCommand(
                "bin/echo.sh",
                "{\"type\":\"object\"}",
                Runner: "sh",
                Sandbox: ExternalToolSandboxMode.GVisor));
        var definitionBytes = JsonSerializer.SerializeToUtf8Bytes(definition, JsonOptions);
        var definitionPath = Path.Combine(bundleRoot, "definitions", "echo.json");
        File.WriteAllBytes(definitionPath, definitionBytes);

        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            tools = new[]
            {
                new { definitionPath = "definitions/echo.json", sha256 = Digest(definitionBytes) }
            },
            files = new[]
            {
                new { path = "bin/echo.sh", sha256 = Digest(commandBytes) }
            }
        });
        File.WriteAllBytes(Path.Combine(bundleRoot, "manifest.json"), manifestBytes);

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=OpenParrot Tool Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var certificatePath = Path.Combine(root, "tool-signing.cer");
        File.WriteAllBytes(certificatePath, certificate.Export(X509ContentType.Cert));
        var signature = rsa.SignData(manifestBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        File.WriteAllText(Path.Combine(bundleRoot, "manifest.sig"), Convert.ToBase64String(signature));

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Tools:SignedBundleRoot"] = bundleRoot,
            ["OpenParrot:Tools:SigningCertificatePath"] = certificatePath
        }).Build();
        return new BundleFixture(root, bundleRoot, workspaceRoot, commandPath, commandBytes, configuration);
    }

    private static string Digest(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed record BundleFixture(
        string Root,
        string BundleRoot,
        string WorkspaceRoot,
        string CommandPath,
        byte[] CommandBytes,
        IConfiguration Configuration);

    private sealed class ProductionEnvironment : IHostEnvironment
    {
        public static ProductionEnvironment Instance { get; } = new();
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "OpenParrot.Tests";
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
