using System.IdentityModel.Tokens.Jwt;
using System.Diagnostics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace OpenParrot.Tests;

public sealed class AuthorityIsolationTests
{
    private static readonly string RepositoryRoot = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "../../../../../"));

    [Fact]
    public void JwtContract_PinsTypeAudienceAlgorithmAndKid()
    {
        var config = Configuration(TestJwtKeys.VerificationKeySetPath);
        var user = TestJwt.IssueAccessToken(config, "user-1", "user@example.com", "User", UserRole.User);
        var service = TestJwt.IssueInternalServiceToken(
            Configuration(TestJwtKeys.VerificationKeySetPath, OpenParrotServicePrincipals.Route),
            OpenParrotServicePrincipals.Connect,
            OpenParrotSecurity.ScopeRouteRead);

        var parsedUser = new JwtSecurityTokenHandler().ReadJwtToken(user);
        Assert.Equal(SecurityAlgorithms.RsaSha256, parsedUser.Header.Alg);
        Assert.Equal(OpenParrotJwt.UserTokenType, parsedUser.Header.Typ);
        Assert.Equal(TestJwtKeys.KeyId, parsedUser.Header.Kid);
        Assert.Equal(OpenParrotJwt.UserAudience, Assert.Single(parsedUser.Audiences));
        Assert.True(OpenParrotJwt.TryValidateUser(user, config, out _));
        Assert.False(OpenParrotJwt.TryValidateService(user, config, OpenParrotServicePrincipals.Connect, out _));
        Assert.True(OpenParrotJwt.TryValidateService(service, config, OpenParrotServicePrincipals.Route, out _));
        Assert.False(OpenParrotJwt.TryValidateService(service, config, OpenParrotServicePrincipals.Session, out _));

        Assert.False(OpenParrotJwt.TryValidateUser(
            SignUserToken(TestJwtKeys.PrivateKeyPath, kid: null, SecurityAlgorithms.RsaSha256), config, out _));
        Assert.False(OpenParrotJwt.TryValidateUser(
            SignUserToken(TestJwtKeys.PrivateKeyPath, "unknown-kid", SecurityAlgorithms.RsaSha256), config, out _));

        var symmetricKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(
            "test-only-hs256-key-long-enough-for-validation-123456789")) { KeyId = TestJwtKeys.KeyId };
        Assert.False(OpenParrotJwt.TryValidateUser(
            SignUserToken(symmetricKey, SecurityAlgorithms.HmacSha256), config, out _));
    }

    [Fact]
    public void JwtConfiguration_RejectsLegacySecretAndPrivateJwksMaterial()
    {
        var legacy = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:Jwt:SigningKey"] = "legacy-shared-secret",
            ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = TestJwtKeys.VerificationKeySetPath
        }).Build();
        Assert.Throws<InvalidOperationException>(() => OpenParrotJwt.ValidateVerificationConfiguration(legacy));

        var root = Path.Combine(Path.GetTempPath(), $"openparrot-private-jwks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            foreach (var privateMember in new[] { "d", "p", "q", "dp", "dq", "qi", "oth" })
            {
                var jwks = JsonNode.Parse(File.ReadAllText(TestJwtKeys.VerificationKeySetPath))!.AsObject();
                jwks["keys"]!.AsArray()[0]!.AsObject()[privateMember] = "AQAB";
                var path = Path.Combine(root, $"jwks-{privateMember}.json");
                File.WriteAllText(path, jwks.ToJsonString());
                Assert.Throws<InvalidOperationException>(() =>
                    OpenParrotJwt.ValidateVerificationConfiguration(Configuration(path)));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void JwtRotation_AcceptsOverlapAndRejectsRetiredKid()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-jwt-rotation-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var nextRsa = RSA.Create(3072);
            var nextPrivate = Path.Combine(root, "next.pem");
            File.WriteAllText(nextPrivate, nextRsa.ExportRSAPrivateKeyPem());
            var oldJwk = JsonNode.Parse(File.ReadAllText(TestJwtKeys.VerificationKeySetPath))!["keys"]![0]!.DeepClone();
            var nextParameters = nextRsa.ExportParameters(false);
            var nextJwk = new JsonObject
            {
                ["kty"] = "RSA", ["use"] = "sig", ["alg"] = "RS256", ["kid"] = "next",
                ["n"] = Base64UrlEncoder.Encode(nextParameters.Modulus),
                ["e"] = Base64UrlEncoder.Encode(nextParameters.Exponent)
            };
            var overlapPath = Path.Combine(root, "overlap.json");
            File.WriteAllText(overlapPath, new JsonObject
            {
                ["keys"] = new JsonArray(oldJwk, nextJwk.DeepClone())
            }.ToJsonString());

            var oldToken = TestJwt.IssueAccessToken(Configuration(overlapPath), "old", "old@example.com", "Old", UserRole.User);
            var nextToken = SignUserToken(nextPrivate, "next", SecurityAlgorithms.RsaSha256);
            var overlap = Configuration(overlapPath);
            Assert.True(OpenParrotJwt.TryValidateUser(oldToken, overlap, out _));
            Assert.True(OpenParrotJwt.TryValidateUser(nextToken, overlap, out _));

            var retiredPath = Path.Combine(root, "retired.json");
            File.WriteAllText(retiredPath, new JsonObject
            {
                ["keys"] = new JsonArray(nextJwk.DeepClone())
            }.ToJsonString());
            var retired = Configuration(retiredPath);
            Assert.False(OpenParrotJwt.TryValidateUser(oldToken, retired, out _));
            Assert.True(OpenParrotJwt.TryValidateUser(nextToken, retired, out _));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task JwtRotationCommands_PrepareActivateAndRetire_WithProtectedPrivateMaterial()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-jwt-command-rotation-{Guid.NewGuid():N}");
        try
        {
            var script = Path.Combine(RepositoryRoot, "deployments/common/scripts/manage-jwt-keys.sh");
            Assert.Equal(0, (await RunScriptAsync(script, "prepare", root, "old")).ExitCode);
            Assert.Equal(0, (await RunScriptAsync(script, "prepare", root, "next")).ExitCode);
            Assert.Equal("old", File.ReadAllText(Path.Combine(root, "active-kid")).Trim());

            var overlap = File.ReadAllText(Path.Combine(root, "public", "jwks.json"));
            OpenParrotJwt.ValidateVerificationConfiguration(Configuration(Path.Combine(root, "public", "jwks.json")));
            var overlapKeys = new JsonWebKeySet(overlap).Keys;
            Assert.Equal(2, overlapKeys.Count);
            Assert.All(overlapKeys, key => Assert.True(Base64UrlEncoder.DecodeBytes(key.N).Length >= 384));
            Assert.Contains("\"kid\":\"old\"", overlap, StringComparison.Ordinal);
            Assert.Contains("\"kid\":\"next\"", overlap, StringComparison.Ordinal);
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(Path.Combine(root, "private", "old.pem")));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(Path.Combine(root, "active-kid")));

            var provisionedPrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
            var provisionedActiveMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
            File.SetUnixFileMode(Path.Combine(root, "private"), provisionedPrivateMode);
            File.SetUnixFileMode(Path.Combine(root, "active-kid"), provisionedActiveMode);

            Assert.Equal(0, (await RunScriptAsync(script, "activate", root, "next", zeroRetirementWindow: true)).ExitCode);
            Assert.Equal(provisionedPrivateMode, File.GetUnixFileMode(Path.Combine(root, "private")));
            Assert.Equal(provisionedActiveMode, File.GetUnixFileMode(Path.Combine(root, "active-kid")));
            Assert.Equal(0, (await RunScriptAsync(script, "retire", root, "old", zeroRetirementWindow: true)).ExitCode);
            Assert.Equal(provisionedPrivateMode, File.GetUnixFileMode(Path.Combine(root, "private")));
            Assert.False(File.Exists(Path.Combine(root, "private", "old.pem")));
            var retired = File.ReadAllText(Path.Combine(root, "public", "jwks.json"));
            OpenParrotJwt.ValidateVerificationConfiguration(Configuration(Path.Combine(root, "public", "jwks.json")));
            Assert.Single(new JsonWebKeySet(retired).Keys);
            Assert.DoesNotContain("\"kid\":\"old\"", retired, StringComparison.Ordinal);
            Assert.Contains("\"kid\":\"next\"", retired, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ComposeVariants_EnforceCredentialAndMountMatrix()
    {
        var paths = new[]
        {
            "docker/compose.local-source.yml",
            "deployments/local-images/compose.yml",
            "deployments/common/compose/secure.yml"
        };

        foreach (var relativePath in paths)
        {
            var source = File.ReadAllText(Path.Combine(RepositoryRoot, relativePath));
            Assert.DoesNotContain("SessionReadConnectionString", source, StringComparison.Ordinal);
            Assert.DoesNotContain("RouteReadConnectionString", source, StringComparison.Ordinal);
            Assert.DoesNotContain("Username=${POSTGRES_USER}", source, StringComparison.Ordinal);
            Assert.DoesNotContain("OPENPARROT_POSTGRES_PASSWORD:-openparrot", source, StringComparison.Ordinal);

            var services = Mapping(ParseYaml(source), "services");
            Assert.DoesNotContain("openparrotai-tool-runner", ServiceNames(services));
            Assert.DoesNotContain("openparrotai-tool-worker", ServiceNames(services));
            foreach (var service in ServiceNames(services))
            {
                Assert.DoesNotContain(Volumes(services, service), value =>
                    value.Contains("tool-scratch", StringComparison.Ordinal)
                    || value.Contains("/workspace/tools", StringComparison.Ordinal)
                    || value.Contains("/opt/openparrot/tool-bundle", StringComparison.Ordinal)
                    || value.Contains("tool-signing", StringComparison.Ordinal));
                var serviceNode = Mapping(services, service);
                if (!serviceNode.Children.TryGetValue(new YamlScalarNode("environment"), out var environmentNode)) continue;
                var environment = Assert.IsType<YamlMappingNode>(environmentNode);
                foreach (var retiredSetting in new[] { "OPENPARROT__ToolRunnerBaseUrl", "OPENPARROT__Tools__SignedBundleRoot",
                    "OPENPARROT__Tools__PackageRoot", "OPENPARROT__Tools__SigningCertificatePath" })
                    Assert.False(environment.Children.ContainsKey(new YamlScalarNode(retiredSetting)), $"{relativePath}:{service}:{retiredSetting}");
                if (environment.Children.TryGetValue(
                    new YamlScalarNode("OPENPARROT__Identity__Jwt__SigningKey"),
                    out var legacySigningKey))
                {
                    Assert.True(
                        string.IsNullOrEmpty(Scalar(legacySigningKey)),
                        $"{relativePath}:{service} must not inject a non-empty legacy JWT signing key");
                }
            }
            AssertDatabaseAuthority(services, "openparrotai-route", "RouteConnectionString", "openparrot_route", "OPENPARROT_ROUTE_POSTGRES_PASSWORD");
            AssertDatabaseAuthority(services, "openparrotai-session", "SessionConnectionString", "openparrot_session", "OPENPARROT_SESSION_POSTGRES_PASSWORD");
            AssertDatabaseAuthority(services, "openparrotai-settings", "SettingsConnectionString", "openparrot_settings", "OPENPARROT_SETTINGS_POSTGRES_PASSWORD");
            AssertDatabaseAuthority(services, "openparrotai-identity", "IdentityConnectionString", "openparrot_identity", "OPENPARROT_IDENTITY_POSTGRES_PASSWORD");
            Assert.Contains(
                "openparrotai-session",
                Scalar(Node(Mapping(Mapping(services, "openparrotai-settings"), "environment"), "OPENPARROT__SessionBaseUrl")),
                StringComparison.Ordinal);
            Assert.Contains(
                "openparrotai-identity",
                Scalar(Node(Mapping(Mapping(services, "openparrotai-session"), "environment"), "OPENPARROT__IdentityBaseUrl")),
                StringComparison.Ordinal);
            var sessionDependencies = Mapping(Mapping(services, "openparrotai-session"), "depends_on");
            Assert.Equal(
                "service_healthy",
                Scalar(Node(Mapping(sessionDependencies, "openparrotai-identity"), "condition")));
            Assert.Equal(
                "service_healthy",
                Scalar(Node(Mapping(sessionDependencies, "openparrotai-settings"), "condition")));
            foreach (var service in ServiceNames(services).Where(name => name != "openparrotai-postgres"))
            {
                var serviceNode = Mapping(services, service);
                if (!serviceNode.Children.TryGetValue(new YamlScalarNode("environment"), out var environmentNode)) continue;
                var environmentText = string.Join('\n', Assert.IsType<YamlMappingNode>(environmentNode).Children
                    .Select(pair => $"{Scalar(pair.Key)}={Scalar(pair.Value)}"));
                Assert.DoesNotContain("${OPENPARROT_POSTGRES_PASSWORD", environmentText, StringComparison.Ordinal);
            }

            var connect = Volumes(services, "openparrotai-connect");
            Assert.Contains("./data/attachments:/data/attachments", connect);
            Assert.Contains("./data/connect:/data/connect", connect);
            Assert.DoesNotContain(connect, value => value.Contains(":/workspace", StringComparison.Ordinal)
                || value.Contains("agent-workspaces", StringComparison.Ordinal)
                || value.Contains("route-data", StringComparison.Ordinal));

            var route = Volumes(services, "openparrotai-route");
            Assert.Contains("./agent-workspaces:/workspace/agents", route);
            Assert.Contains("./route-data:/workspace/data/route", route);
            Assert.DoesNotContain(route, value => value.StartsWith("./workspace:", StringComparison.Ordinal)
                || value.Contains("attachments", StringComparison.Ordinal));
            var routeEnvironment = Mapping(Mapping(services, "openparrotai-route"), "environment");
            Assert.Equal("agents", Scalar(Node(routeEnvironment, "OPENPARROT__Tools__WorkspacePartitions__0__RelativePath")));
            Assert.Equal("/workspace/agents", Scalar(Node(routeEnvironment, "OPENPARROT__Tools__WorkspacePartitions__0__Root")));
            Assert.Equal("data/route", Scalar(Node(routeEnvironment, "OPENPARROT__Tools__WorkspacePartitions__1__RelativePath")));
            Assert.Equal("/workspace/data/route", Scalar(Node(routeEnvironment, "OPENPARROT__Tools__WorkspacePartitions__1__Root")));
            Assert.DoesNotContain(routeEnvironment.Children.Keys, key => Scalar(key).StartsWith(
                "OPENPARROT__Tools__WorkspacePartitions__2__", StringComparison.Ordinal));

            var workspace = Volumes(services, "openparrotai-workspace");
            Assert.Contains("./data/workspaces:/data/workspaces", workspace);
            Assert.Contains("./data/workspace-quarantine:/data/workspace-quarantine", workspace);
            foreach (var service in ServiceNames(services).Where(name => name != "openparrotai-workspace"))
            {
                Assert.DoesNotContain(Volumes(services, service), value =>
                    value.Contains(":/data/workspaces", StringComparison.Ordinal)
                    || value.Contains(":/data/workspace-quarantine", StringComparison.Ordinal));
            }

            foreach (var service in new[] { "openparrotai-session", "openparrotai-settings" })
            {
                Assert.DoesNotContain(Volumes(services, service), value =>
                    value.Contains(":/workspace", StringComparison.Ordinal)
                    || value.Contains(":/data", StringComparison.Ordinal));
            }

            var identity = Volumes(services, "openparrotai-identity");
            Assert.Contains("./jwt/private:/jwt/private:ro", identity);
            Assert.Contains("./jwt/active-kid:/jwt/active-kid:ro", identity);
            foreach (var service in new[]
            {
                "openparrotai-connect", "openparrotai-route", "openparrotai-session",
                "openparrotai-settings", "openparrotai-egress",
                "openparrotai-monitor", "openparrotai-identity", "openparrotai-workspace"
            })
            {
                Assert.Contains("./jwt/public:/jwt/public:ro", Volumes(services, service));
            }
            foreach (var service in ServiceNames(services).Where(name => name != "openparrotai-identity"))
            {
                Assert.DoesNotContain(Volumes(services, service), value =>
                    value.Contains("/jwt/private", StringComparison.Ordinal)
                    || value.Contains("/jwt/active-kid", StringComparison.Ordinal));
            }

        }
    }

    private static IConfiguration Configuration(string jwksPath, string service = OpenParrotServicePrincipals.Connect) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = jwksPath,
            ["OpenParrot:Identity:Jwt:Issuer"] = OpenParrotJwt.DefaultIssuer,
            ["OpenParrot:Security:InternalMesh:ServiceName"] = service
        }).Build();

    private static async Task<(int ExitCode, string StandardError)> RunScriptAsync(
        string script,
        string action,
        string root,
        string keyId,
        bool zeroRetirementWindow = false)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(action);
        start.ArgumentList.Add(root);
        start.ArgumentList.Add(keyId);
        if (zeroRetirementWindow)
        {
            start.Environment["OPENPARROT_JWT_MAX_TOKEN_LIFETIME_SECONDS"] = "0";
            start.Environment["OPENPARROT_JWT_CLOCK_SKEW_SECONDS"] = "0";
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start JWT rotation command.");
        var standardError = process.StandardError.ReadToEndAsync();
        _ = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await standardError);
    }

    private static string SignUserToken(string privateKeyPath, string? kid, string algorithm)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(File.ReadAllText(privateKeyPath));
        return SignUserToken(new RsaSecurityKey(rsa)
        {
            KeyId = kid,
            CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false }
        }, algorithm);
    }

    private static string SignUserToken(SecurityKey key, string algorithm)
    {
        var now = DateTime.UtcNow;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = OpenParrotJwt.DefaultIssuer,
            Audience = OpenParrotJwt.UserAudience,
            TokenType = OpenParrotJwt.UserTokenType,
            NotBefore = now.AddSeconds(-1),
            IssuedAt = now,
            Expires = now.AddMinutes(5),
            SigningCredentials = new SigningCredentials(key, algorithm),
            Subject = new ClaimsIdentity(new[]
            {
                new Claim(OpenParrotJwt.ClaimUserId, "matrix-user"),
                new Claim(OpenParrotJwt.ClaimRole, UserRole.User.ToString()),
                new Claim(OpenParrotJwt.ClaimPrincipalKind, OpenParrotPrincipalKind.User.ToString()),
                new Claim(OpenParrotJwt.ClaimTokenUse, OpenParrotJwt.UserTokenUse)
            })
        };
        return new JwtSecurityTokenHandler().CreateEncodedJwt(descriptor);
    }

    private static void AssertDatabaseAuthority(YamlMappingNode services, string serviceName, string setting, string role, string passwordVariable)
    {
        var environment = Mapping(Mapping(services, serviceName), "environment");
        var value = Scalar(Node(environment, $"OPENPARROT__{setting}"));
        Assert.Contains($"Database={role}", value, StringComparison.Ordinal);
        Assert.Contains($"Username={role}", value, StringComparison.Ordinal);
        Assert.Contains($"${{{passwordVariable}:?", value, StringComparison.Ordinal);
    }

    private static string[] Volumes(YamlMappingNode services, string serviceName)
    {
        var service = Mapping(services, serviceName);
        return service.Children.TryGetValue(new YamlScalarNode("volumes"), out var node)
            ? Assert.IsType<YamlSequenceNode>(node).Children.Select(entry => entry is YamlScalarNode scalar
                ? scalar.Value ?? string.Empty
                : entry is YamlMappingNode mapping
                    ? $"{Scalar(Node(mapping, "source"))}:{Scalar(Node(mapping, "target"))}"
                    : throw new InvalidOperationException("Unexpected Compose volume shape.")).ToArray()
            : [];
    }

    private static IEnumerable<string> ServiceNames(YamlMappingNode services) => services.Children.Keys.Select(Scalar);

    private static YamlMappingNode ParseYaml(string value)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(value));
        return Assert.IsType<YamlMappingNode>(Assert.Single(stream.Documents).RootNode);
    }

    private static YamlMappingNode Mapping(YamlMappingNode parent, string key) =>
        Assert.IsType<YamlMappingNode>(Node(parent, key));

    private static YamlNode Node(YamlMappingNode parent, string key) =>
        parent.Children.Single(pair => Scalar(pair.Key) == key).Value;

    private static string Scalar(YamlNode node) => Assert.IsType<YamlScalarNode>(node).Value ?? string.Empty;
}
