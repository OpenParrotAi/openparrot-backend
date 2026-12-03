using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class InternalMeshTlsTests
{
    [Fact]
    public void Authorize_RejectsInternalBearerWithoutClientCertificate_WhenInternalMeshTlsIsEnabled()
    {
        using var fixture = CertificateFixture.Create(OpenParrotServicePrincipals.Connect);
        var config = CreateConfig(fixture.RootCertificatePath);
        var token = TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Connect, OpenParrotSecurity.ScopeIdentityRead);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Authorization = $"Bearer {token}";

        var result = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityRead);

        var statusResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, statusResult.StatusCode);
    }

    [Fact]
    public void Authorize_AcceptsMatchingTrustedClientCertificate_ForInternalBearer()
    {
        using var fixture = CertificateFixture.Create(OpenParrotServicePrincipals.Connect);
        var config = CreateConfig(fixture.RootCertificatePath);
        var token = TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Connect, OpenParrotSecurity.ScopeIdentityRead);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Authorization = $"Bearer {token}";
        httpContext.Connection.ClientCertificate = fixture.LeafCertificate;
        httpContext.Items[OpenParrotInternalMeshTls.ClientCertificatePrincipalItemKey] = OpenParrotServicePrincipals.Connect;

        var result = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityRead);

        Assert.Null(result);
        var principal = OpenParrotPrincipal.From(httpContext);
        Assert.NotNull(principal);
        Assert.Equal(OpenParrotPrincipalKind.Internal, principal!.Kind);
        Assert.Equal(OpenParrotServicePrincipals.Connect, principal.PrincipalName);
    }

    [Fact]
    public void Authorize_RejectsMismatchedClientCertificateIdentity_ForInternalBearer()
    {
        using var fixture = CertificateFixture.Create(OpenParrotServicePrincipals.Route);
        var config = CreateConfig(fixture.RootCertificatePath);
        var token = TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Connect, OpenParrotSecurity.ScopeIdentityRead);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Authorization = $"Bearer {token}";
        httpContext.Connection.ClientCertificate = fixture.LeafCertificate;
        httpContext.Items[OpenParrotInternalMeshTls.ClientCertificatePrincipalItemKey] = OpenParrotServicePrincipals.Route;

        var result = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeIdentityRead);

        var statusResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, statusResult.StatusCode);
    }

    [Fact]
    public void ResolveServicePrincipal_UsesPresentedCertificateWithoutReExporting()
    {
        using var fixture = CertificateFixture.Create(OpenParrotServicePrincipals.Identity);

        var principalName = OpenParrotInternalMeshTls.ResolveServicePrincipal(fixture.LeafCertificate);

        Assert.Equal(OpenParrotServicePrincipals.Identity, principalName);
    }

    [Fact]
    public void ResolveFromCertificateName_AcceptsOpenParrotAiPrefixedCertificateNames()
    {
        var principalName = OpenParrotServicePrincipals.ResolveFromCertificateName("openparrotai-route");

        Assert.Equal(OpenParrotServicePrincipals.Route, principalName);
    }

    [Fact]
    public void ResolveServicePrincipal_AcceptsDockerPkiCertificateNames()
    {
        using var certificate = CreateServiceCertificate("openparrotai-route", ["openparrotai-route", "route"]);

        var principalName = OpenParrotInternalMeshTls.ResolveServicePrincipal(certificate);

        Assert.Equal(OpenParrotServicePrincipals.Route, principalName);
    }

    [Fact]
    public void ResolveServicePrincipal_AcceptsRoutePemCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=openparrotai-route", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("openparrotai-route");
        names.AddDnsName("route");
        request.CertificateExtensions.Add(names.Build());
        using var issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var root = Path.Combine(Path.GetTempPath(), "openparrot-route-pem-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var certificatePath = Path.Combine(root, "route.crt");
            var privateKeyPath = Path.Combine(root, "route.key");
            File.WriteAllText(certificatePath, issued.ExportCertificatePem());
            File.WriteAllText(privateKeyPath, key.ExportPkcs8PrivateKeyPem());

            using var certificate = X509Certificate2.CreateFromPemFile(certificatePath, privateKeyPath);
            Assert.Equal(OpenParrotServicePrincipals.Route,
                OpenParrotInternalMeshTls.ResolveServicePrincipal(certificate));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ResolveServicePrincipal_UsesKnownCertificateThumbprintMap_WhenConfiguredCertificatesExist()
    {
        using var fixture = CertificateFixture.Create(OpenParrotServicePrincipals.Identity);
        var config = CreateConfig(fixture.RootCertificatePath);

        var principalName = OpenParrotInternalMeshTls.ResolveServicePrincipal(fixture.LeafCertificate, config);

        Assert.Equal(OpenParrotServicePrincipals.Identity, principalName);
    }

    [Fact]
    public void ResolveServicePrincipal_UsesKnownTraefikFingerprint_ForLegacyCertificateWithoutSan()
    {
        using var fixture = CertificateFixture.Create(
            OpenParrotServicePrincipals.Traefik,
            includeSubjectAlternativeName: false);
        var config = CreateConfig(fixture.RootCertificatePath);

        Assert.Null(OpenParrotInternalMeshTls.ResolveServicePrincipal(fixture.LeafCertificate));
        Assert.Equal(
            OpenParrotServicePrincipals.Traefik,
            OpenParrotInternalMeshTls.ResolveServicePrincipal(fixture.LeafCertificate, config));
    }

    [Fact]
    public void TryResolveCallerServicePrincipal_UsesTrustedClientCertificateIdentity()
    {
        using var fixture = CertificateFixture.Create(OpenParrotServicePrincipals.Connect);
        var config = CreateConfig(fixture.RootCertificatePath);
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.ClientCertificate = fixture.LeafCertificate;

        var resolved = OpenParrotInternalMeshTls.TryResolveCallerServicePrincipal(httpContext, config, out var principalName, out var error);

        Assert.True(resolved, error);
        Assert.Equal(OpenParrotServicePrincipals.Connect, principalName);
        Assert.Null(error);
    }

    [Fact]
    public void TryResolveCallerServicePrincipal_RejectsMissingClientCertificate()
    {
        using var fixture = CertificateFixture.Create(OpenParrotServicePrincipals.Connect);
        var config = CreateConfig(fixture.RootCertificatePath);
        var httpContext = new DefaultHttpContext();

        var resolved = OpenParrotInternalMeshTls.TryResolveCallerServicePrincipal(httpContext, config, out var principalName, out var error);

        Assert.False(resolved);
        Assert.Null(principalName);
        Assert.Equal("A trusted client certificate is required for internal service authentication.", error);
    }

    [Fact]
    public void TryResolveCallerServicePrincipal_IncludesPresentedIdentities_WhenCertificateIsUnknown()
    {
        using var fixture = CertificateFixture.Create("mystery-service");
        var config = CreateConfig(fixture.RootCertificatePath);
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.ClientCertificate = fixture.LeafCertificate;

        var resolved = OpenParrotInternalMeshTls.TryResolveCallerServicePrincipal(httpContext, config, out var principalName, out var error);

        Assert.False(resolved);
        Assert.Null(principalName);
        Assert.Equal("The presented client certificate does not identify exactly one known internal service principal. Presented identities: openparrot-mystery-service.", error);
    }

    [Fact]
    public void ValidateCallerCertificate_RejectsUnknownIdentity_WhenNoExpectedPrincipalWasSupplied()
    {
        using var fixture = CertificateFixture.Create("mystery-service");
        var config = CreateConfig(fixture.RootCertificatePath);
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.ClientCertificate = fixture.LeafCertificate;

        var valid = OpenParrotInternalMeshTls.ValidateCallerCertificate(
            httpContext,
            config,
            expectedPrincipalName: null,
            out var error);

        Assert.False(valid);
        Assert.Contains("exactly one known internal service principal", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryResolveCallerServicePrincipal_RejectsCertificateWithoutClientAuthenticationEku()
    {
        using var fixture = CertificateFixture.Create(
            OpenParrotServicePrincipals.Connect,
            includeClientAuthenticationEku: false);
        var config = CreateConfig(fixture.RootCertificatePath);
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.ClientCertificate = fixture.LeafCertificate;

        var resolved = OpenParrotInternalMeshTls.TryResolveCallerServicePrincipal(
            httpContext,
            config,
            out var principalName,
            out var error);

        Assert.False(resolved);
        Assert.Null(principalName);
        Assert.Equal("The presented client certificate is not valid for TLS client authentication.", error);
    }

    [Fact]
    public void TryResolveCallerServicePrincipal_RejectsExpiredCertificate()
    {
        using var fixture = CertificateFixture.Create(
            OpenParrotServicePrincipals.Connect,
            notBefore: DateTimeOffset.UtcNow.AddDays(-30),
            notAfter: DateTimeOffset.UtcNow.AddDays(-1));
        var config = CreateConfig(fixture.RootCertificatePath);
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.ClientCertificate = fixture.LeafCertificate;

        var resolved = OpenParrotInternalMeshTls.TryResolveCallerServicePrincipal(
            httpContext,
            config,
            out var principalName,
            out var error);

        Assert.False(resolved);
        Assert.Null(principalName);
        Assert.Equal("The presented client certificate is expired or not yet valid.", error);
    }

    [Fact]
    public void TryResolveCallerServicePrincipal_RejectsConfiguredRevokedThumbprint()
    {
        using var fixture = CertificateFixture.Create(OpenParrotServicePrincipals.Connect);
        var config = CreateConfig(fixture.RootCertificatePath);
        config["OpenParrot:Security:InternalMesh:RevokedCertificateThumbprints"] =
            Convert.ToHexString(SHA256.HashData(fixture.LeafCertificate.RawData));
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.ClientCertificate = fixture.LeafCertificate;

        var resolved = OpenParrotInternalMeshTls.TryResolveCallerServicePrincipal(
            httpContext,
            config,
            out var principalName,
            out var error);

        Assert.False(resolved);
        Assert.Null(principalName);
        Assert.Equal("The presented client certificate has been revoked.", error);
    }

    [Fact]
    public void TryResolveCallerServicePrincipal_RejectsCertificateMappingToMultipleServices()
    {
        using var fixture = CertificateFixture.Create(
            OpenParrotServicePrincipals.Connect,
            dnsNames: ["openparrot-connect", "openparrot-route"]);
        var config = CreateConfig(fixture.RootCertificatePath);
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.ClientCertificate = fixture.LeafCertificate;

        var resolved = OpenParrotInternalMeshTls.TryResolveCallerServicePrincipal(
            httpContext,
            config,
            out var principalName,
            out var error);

        Assert.False(resolved);
        Assert.Null(principalName);
        Assert.Contains("exactly one known internal service principal", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TlsHandshakeCallback_RejectsUnknownCaValidServiceCertificate()
    {
        using var fixture = CertificateFixture.Create("mystery-service");
        var config = CreateConfig(fixture.RootCertificatePath);
        using var connectionClosed = new CancellationTokenSource();
        var trustedRoots = new X509Certificate2Collection(fixture.RootCertificate);
        var method = typeof(OpenParrotInternalMeshTls).GetMethod(
            "CreateServerAuthenticationOptions",
            BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Internal TLS server options factory was not found.");
        var options = Assert.IsType<SslServerAuthenticationOptions>(method.Invoke(
            null,
            ["unknown-certificate-handshake", connectionClosed.Token, fixture.LeafCertificate, trustedRoots, config]));

        var accepted = options.RemoteCertificateValidationCallback!(
            new object(),
            fixture.LeafCertificate,
            null,
            SslPolicyErrors.None);

        Assert.False(accepted);
    }

    [Fact]
    public async Task InternalServiceToken_RejectsRequestSelectedIdentity_ForUnknownCaValidCertificate()
    {
        using var fixture = CertificateFixture.Create("mystery-service");
        await using var app = await CreateServiceTokenApplicationAsync(fixture);
        using var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            "/api/identity/internal/token",
            new InternalServiceTokenRequest(OpenParrotServicePrincipals.Connect));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task InternalServiceToken_RequestSelectsAudience_NotCallerIdentity()
    {
        using var fixture = CertificateFixture.Create(OpenParrotServicePrincipals.Connect);
        await using var app = await CreateServiceTokenApplicationAsync(fixture);
        using var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            "/api/identity/internal/token",
            new InternalServiceTokenRequest(OpenParrotServicePrincipals.Route));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var token = await response.Content.ReadFromJsonAsync<InternalServiceTokenResponse>();
        Assert.NotNull(token);
        Assert.Equal(OpenParrotServicePrincipals.Connect, token!.PrincipalName);
        Assert.Equal(OpenParrotServicePrincipals.Route, token.Audience);
    }

    [Fact]
    public async Task InternalServiceToken_RequiresDestinationAudience()
    {
        using var fixture = CertificateFixture.Create(OpenParrotServicePrincipals.Connect);
        await using var app = await CreateServiceTokenApplicationAsync(fixture);
        using var client = app.GetTestClient();

        using var response = await client.PostAsync(
            "/api/identity/internal/token",
            content: null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task InternalServiceToken_RejectsCertificateOnlyTraefikPrincipal()
    {
        using var fixture = CertificateFixture.Create(
            OpenParrotServicePrincipals.Traefik,
            includeSubjectAlternativeName: false);
        await using var app = await CreateServiceTokenApplicationAsync(fixture);
        using var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            "/api/identity/internal/token",
            new InternalServiceTokenRequest(OpenParrotServicePrincipals.Connect));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task InternalServiceAuthorizationHandler_AddsLegacyApiKey_WhenInternalMeshIsDisabled()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Security:InternalMesh:Enabled"] = "false",
                ["OpenParrot:Security:AllowLegacyInternalApiKey"] = "true",
                ["OpenParrot:Security:InternalApiKey"] = "unit-test-internal-api-key-6c8a1e4f9b2d7530"
            })
            .Build();

        using var handler = new InternalServiceAuthorizationHandler(config, new TestHostEnvironment())
        {
            InnerHandler = new TestMessageHandler(request =>
            {
                Assert.False(request.Headers.Contains("Authorization"));
                Assert.True(request.Headers.Contains(OpenParrotSecurity.ApiKeyHeader));
                Assert.Equal("unit-test-internal-api-key-6c8a1e4f9b2d7530", request.Headers.GetValues(OpenParrotSecurity.ApiKeyHeader).Single());
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
            })
        };

        using var invoker = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost/test");

        using var response = await invoker.SendAsync(request, CancellationToken.None);

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("answer")]
    [InlineData("dismiss")]
    [InlineData("cancel-run")]
    public async Task InternalServiceAuthorizationHandler_UsesServiceToken_ForValidatedQuestionResolution(string action)
    {
        var config = CreateDelegationConfig();
        var (context, _) = CreateAuthorizedHumanContext(config, OpenParrotSecurity.ScopeQuestionsWrite);
        context.Request.Path = $"/api/channels/app/questions/question-1/{action}";
        var identityCalls = 0;
        using var handler = new InternalServiceAuthorizationHandler(config, new TestHostEnvironment(),
            new HttpContextAccessor { HttpContext = context })
        {
            InnerHandler = new TestMessageHandler(request =>
            {
                Assert.Equal("question-service-token", request.Headers.Authorization?.Parameter);
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.False(request.Headers.Contains(OpenParrotSecurity.ApiKeyHeader));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
            })
        };
        using var identityClient = ReplaceIdentityClient(handler, new TestMessageHandler(async request =>
        {
            identityCalls++;
            Assert.Equal("/api/identity/internal/token", request.RequestUri?.AbsolutePath);
            var tokenRequest = await request.Content!.ReadFromJsonAsync<InternalServiceTokenRequest>();
            Assert.Equal(OpenParrotServicePrincipals.Route, tokenRequest!.Audience);
            Assert.Contains(OpenParrotSecurity.ScopeRouteWrite,
                OpenParrotServicePrincipals.Scopes(config, OpenParrotServicePrincipals.Connect).Split(','));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new InternalServiceTokenResponse(
                    "question-service-token", DateTimeOffset.UtcNow.AddMinutes(5),
                    OpenParrotServicePrincipals.Connect, OpenParrotSecurity.ScopeRouteWrite,
                    OpenParrotServicePrincipals.Route))
            };
        }));
        config["OpenParrot:Security:InternalMesh:Enabled"] = "true";

        using var invoker = new HttpMessageInvoker(handler);
        using var response = await invoker.SendAsync(new HttpRequestMessage(HttpMethod.Post,
            $"https://route.internal/api/route/runs/run-1/questions/question-1/{action}"), CancellationToken.None);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(1, identityCalls);
    }

    [Fact]
    public async Task InternalServiceAuthorizationHandler_CachesPerConfiguredOrigin_AndRejectsUnknownOrigins()
    {
        var config = CreateDelegationConfig();
        var identityAudiences = new List<string>();
        var presentedTokens = new List<string?>();

        using var handler = new InternalServiceAuthorizationHandler(config, new TestHostEnvironment())
        {
            InnerHandler = new TestMessageHandler(request =>
            {
                presentedTokens.Add(request.Headers.Authorization?.Parameter);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            })
        };
        using var identityClient = ReplaceIdentityClient(handler, new TestMessageHandler(async request =>
        {
            var tokenRequest = await request.Content!.ReadFromJsonAsync<InternalServiceTokenRequest>();
            Assert.NotNull(tokenRequest);
            identityAudiences.Add(tokenRequest!.Audience);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new InternalServiceTokenResponse(
                    $"token-for-{tokenRequest.Audience}",
                    DateTimeOffset.UtcNow.AddMinutes(5),
                    OpenParrotServicePrincipals.Connect,
                    string.Empty,
                    tokenRequest.Audience))
            };
        }));
        config["OpenParrot:Security:InternalMesh:Enabled"] = "true";

        using var invoker = new HttpMessageInvoker(handler);
        using var settingsOne = await invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "https://settings.internal/api/settings/agents/one"),
            CancellationToken.None);
        using var settingsTwo = await invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "https://settings.internal/api/settings/agents/two"),
            CancellationToken.None);
        using var route = await invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "https://route.internal/api/route/health"),
            CancellationToken.None);

        Assert.Equal(
            [OpenParrotServicePrincipals.Settings, OpenParrotServicePrincipals.Route],
            identityAudiences);
        Assert.Equal(
            ["token-for-settings", "token-for-settings", "token-for-route"],
            presentedTokens);

        await Assert.ThrowsAsync<InvalidOperationException>(() => invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "https://unknown.internal/api/test"),
            CancellationToken.None));
        Assert.Equal(3, presentedTokens.Count);
    }

    [Theory]
    [InlineData("https://settings.internal/api/settings/agents/agent-42/channels/Telegram", "GET",
        OpenParrotServicePrincipals.Settings, OpenParrotCapabilities.AgentsRead, "agent-42", null)]
    [InlineData("https://settings.internal/api/settings/agents/agent-42/channels/Email", "PUT",
        OpenParrotServicePrincipals.Settings, OpenParrotCapabilities.AgentsWrite, "agent-42", null)]
    [InlineData("https://settings.internal/api/settings/agents/agent-42/channels/Telegram", "DELETE",
        OpenParrotServicePrincipals.Settings, OpenParrotCapabilities.AgentsWrite, "agent-42", null)]
    [InlineData(
        "https://settings.internal/api/settings/agents/agent-42",
        "GET",
        OpenParrotServicePrincipals.Settings,
        OpenParrotCapabilities.AgentsRead,
        "agent-42",
        null)]
    [InlineData(
        "https://route.internal/api/route/runs/run-42",
        "GET",
        OpenParrotServicePrincipals.Route,
        OpenParrotCapabilities.RunsRead,
        null,
        "run-42")]
    [InlineData(
        "https://settings.internal/api/settings/channels/email/mail-main",
        "GET",
        OpenParrotServicePrincipals.Settings,
        OpenParrotCapabilities.EmailSettingsRead,
        null,
        null)]
    [InlineData(
        "https://settings.internal/api/settings/channels/email/mail-main/rules/rule-1",
        "PUT",
        OpenParrotServicePrincipals.Settings,
        OpenParrotCapabilities.EmailSettingsWrite,
        null,
        null)]
    [InlineData("https://workspace.internal/api/workspace/users/other%40example.com/workspaces/1805571B-1AC7-4D0D-892F-D7DD781E8930", "PUT",
        OpenParrotServicePrincipals.Workspace, OpenParrotCapabilities.WorkspaceStorageWrite, null, null,
        "other@example.com", "1805571b-1ac7-4d0d-892f-d7dd781e8930", UserRole.Admin)]
    [InlineData("https://workspace.internal/api/workspace/users/human-user/workspaces/1805571b-1ac7-4d0d-892f-d7dd781e8930", "PUT",
        OpenParrotServicePrincipals.Workspace, OpenParrotCapabilities.WorkspaceStorageWrite, null, null,
        "human-user", "1805571b-1ac7-4d0d-892f-d7dd781e8930", UserRole.User)]
    public async Task InternalServiceAuthorizationHandler_ExchangesInboundHumanToken_ForDelegatedTarget(
        string targetUri,
        string method,
        string expectedAudience,
        string expectedCapability,
        string? expectedAgentId,
        string? expectedRunId,
        string? expectedUserId = null,
        string? expectedWorkspaceId = null,
        UserRole role = UserRole.User)
    {
        var config = CreateDelegationConfig();
        var inboundCapability = expectedAudience == OpenParrotServicePrincipals.Workspace
            ? OpenParrotCapabilities.WorkspacesWrite
            : expectedCapability;
        var (context, subjectToken) = CreateAuthorizedHumanContext(config, inboundCapability, role);
        var identityCalls = 0;
        var targetCalls = 0;

        using var handler = new InternalServiceAuthorizationHandler(
            config,
            new TestHostEnvironment(),
            new HttpContextAccessor { HttpContext = context })
        {
            InnerHandler = new TestMessageHandler(request =>
            {
                targetCalls++;
                Assert.Equal("delegated-token", request.Headers.Authorization?.Parameter);
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.False(request.Headers.Contains(OpenParrotSecurity.ApiKeyHeader));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            })
        };
        using var identityClient = ReplaceIdentityClient(handler, new TestMessageHandler(async request =>
        {
            identityCalls++;
            Assert.Equal("/api/identity/internal/token-exchange", request.RequestUri?.AbsolutePath);
            var exchange = await request.Content!.ReadFromJsonAsync<InternalTokenExchangeRequest>();
            Assert.NotNull(exchange);
            Assert.Equal(subjectToken, exchange!.SubjectToken);
            Assert.Equal(expectedAudience, exchange.TargetAudience);
            Assert.Equal([expectedCapability], exchange.RequestedCapabilities);
            Assert.Equal(expectedUserId, exchange.UserId);
            Assert.Equal(expectedWorkspaceId, exchange.WorkspaceId);
            Assert.Equal(expectedAgentId, exchange.AgentId);
            Assert.Equal(expectedRunId, exchange.RunId);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new InternalTokenExchangeResponse(
                    "delegated-token",
                    DateTimeOffset.UtcNow.AddMinutes(1),
                    "human-user",
                    role,
                    OpenParrotServicePrincipals.Connect,
                    expectedAudience,
                    [expectedCapability],
                    ["user:human-user"]), options: new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    {
                        // Match Identity's HTTP JSON configuration: roles are strings on the wire.
                        Converters = { new JsonStringEnumConverter() }
                    })
            };
        }));
        config["OpenParrot:Security:InternalMesh:Enabled"] = "true";

        using var invoker = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(new HttpMethod(method), targetUri);
        using var response = await invoker.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, identityCalls);
        Assert.Equal(1, targetCalls);
    }

    [Fact]
    public async Task InternalServiceAuthorizationHandler_DoesNotFallbackAfterDelegatedExchangeDenial()
    {
        var config = CreateDelegationConfig();
        var (context, _) = CreateAuthorizedHumanContext(config, OpenParrotCapabilities.AgentsRead);
        var identityCalls = 0;
        var targetCalls = 0;

        using var handler = new InternalServiceAuthorizationHandler(
            config,
            new TestHostEnvironment(),
            new HttpContextAccessor { HttpContext = context })
        {
            InnerHandler = new TestMessageHandler(_ =>
            {
                targetCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            })
        };
        using var identityClient = ReplaceIdentityClient(handler, new TestMessageHandler(request =>
        {
            identityCalls++;
            Assert.Equal("/api/identity/internal/token-exchange", request.RequestUri?.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("{\"error\":\"capability denied\"}", Encoding.UTF8, "application/json")
            });
        }));
        config["OpenParrot:Security:InternalMesh:Enabled"] = "true";

        using var invoker = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://settings.internal/api/settings/agents/agent-42");
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => invoker.SendAsync(request, CancellationToken.None));

        Assert.Contains("status 403", exception.Message, StringComparison.Ordinal);
        Assert.Contains("capability denied", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, identityCalls);
        Assert.Equal(0, targetCalls);
        Assert.Null(request.Headers.Authorization);
        Assert.False(request.Headers.Contains(OpenParrotSecurity.ApiKeyHeader));
    }

    [Fact]
    public async Task InternalTokenExchange_IntersectsCallerCapabilities_AndDeniesEmptyIntersection()
    {
        using var fixture = CertificateFixture.Create(OpenParrotServicePrincipals.Connect);
        await using var app = await CreateTokenExchangeApplicationAsync(fixture);
        using var client = app.GetTestClient();
        var subjectToken = TestJwt.IssueAccessToken(
            app.Configuration,
            "subject-user",
            "subject@example.com",
            "Subject User",
            UserRole.User);

        using var allowedResponse = await client.PostAsJsonAsync(
            "/api/identity/internal/token-exchange",
            new InternalTokenExchangeRequest(
                subjectToken,
                OpenParrotServicePrincipals.Settings,
                [OpenParrotCapabilities.AgentRuntimeRead, OpenParrotCapabilities.AgentsRead, "unknown:capability"],
                UserId: "other-user",
                AgentId: "agent-7"));

        Assert.Equal(HttpStatusCode.OK, allowedResponse.StatusCode);
        var exchange = await allowedResponse.Content.ReadFromJsonAsync<InternalTokenExchangeResponse>();
        Assert.NotNull(exchange);
        Assert.Equal([OpenParrotCapabilities.AgentsRead], exchange!.Capabilities);
        Assert.Equal(["user:subject-user", "agent:agent-7"], exchange.Resources);
        Assert.Equal(OpenParrotServicePrincipals.Connect, exchange.AuthorizedParty);
        Assert.True(OpenParrotJwt.TryValidateDelegated(
            exchange.AccessToken,
            app.Configuration,
            OpenParrotServicePrincipals.Settings,
            out var delegatedPrincipal));
        Assert.Equal(OpenParrotCapabilities.AgentsRead, delegatedPrincipal!.FindFirst(OpenParrotJwt.ClaimScopes)?.Value);

        using var deniedResponse = await client.PostAsJsonAsync(
            "/api/identity/internal/token-exchange",
            new InternalTokenExchangeRequest(
                subjectToken,
                OpenParrotServicePrincipals.Settings,
                [OpenParrotCapabilities.AgentRuntimeRead, "unknown:capability"]));

        Assert.Equal(HttpStatusCode.Forbidden, deniedResponse.StatusCode);
    }

    [Theory]
    [InlineData(UserRole.Admin, "other-user", true)]
    [InlineData(UserRole.User, "other-user", false)]
    [InlineData(UserRole.User, "subject-user", true)]
    public async Task InternalTokenExchange_WorkspaceTargetUser_RequiresAdminForOtherUsers(
        UserRole role, string targetUserId, bool expectedAccess)
    {
        using var fixture = CertificateFixture.Create(OpenParrotServicePrincipals.Connect);
        await using var app = await CreateTokenExchangeApplicationAsync(fixture);
        using var client = app.GetTestClient();
        var subjectToken = TestJwt.IssueAccessToken(
            app.Configuration, "subject-user", "subject@example.com", "Subject User", role);
        const string workspaceId = "1805571b-1ac7-4d0d-892f-d7dd781e8930";

        using var response = await client.PostAsJsonAsync(
            "/api/identity/internal/token-exchange",
            new InternalTokenExchangeRequest(
                subjectToken, OpenParrotServicePrincipals.Workspace,
                [OpenParrotCapabilities.WorkspaceStorageWrite],
                UserId: targetUserId, WorkspaceId: workspaceId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var exchange = await response.Content.ReadFromJsonAsync<InternalTokenExchangeResponse>();
        Assert.NotNull(exchange);
        Assert.Equal("subject-user", exchange.Subject);
        Assert.True(OpenParrotJwt.TryValidateDelegated(
            exchange.AccessToken, app.Configuration, OpenParrotServicePrincipals.Workspace,
            out var principal));
        var resources = principal!.FindAll(OpenParrotJwt.ClaimResource).Select(claim => claim.Value).ToArray();
        Assert.Contains("user:subject-user", resources);
        Assert.Contains($"workspace:{workspaceId}", resources);
        Assert.Equal(expectedAccess, resources.Contains($"user:{targetUserId}"));
    }

    private static IConfiguration CreateDelegationConfig()
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = TestJwtKeys.VerificationKeySetPath,
                ["OpenParrot:Identity:Jwt:Issuer"] = OpenParrotJwt.DefaultIssuer,
                ["OpenParrot:IdentityBaseUrl"] = "https://identity.internal",
                ["OpenParrot:SettingsBaseUrl"] = "https://settings.internal",
                ["OpenParrot:RouteBaseUrl"] = "https://route.internal",
                ["OpenParrot:WorkspaceBaseUrl"] = "https://workspace.internal",
                ["OpenParrot:Security:InternalMesh:Enabled"] = "false",
                ["OpenParrot:Security:InternalMesh:ServiceName"] = OpenParrotServicePrincipals.Connect,
                ["OpenParrot:Security:AllowLegacyInternalApiKey"] = "true",
                ["OpenParrot:Security:InternalApiKey"] = "unit-test-internal-api-key-6c8a1e4f9b2d7530"
            })
            .Build();
    }

    private static (DefaultHttpContext Context, string SubjectToken) CreateAuthorizedHumanContext(
        IConfiguration config,
        string requiredCapability,
        UserRole role = UserRole.User)
    {
        var subjectToken = TestJwt.IssueAccessToken(
            config,
            "human-user",
            "human@example.com",
            "Human User",
            role);
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton(config)
                .BuildServiceProvider()
        };
        context.Request.Headers.Authorization = $"Bearer {subjectToken}";
        Assert.Null(OpenParrotSecurity.Authorize(context, config, requiredCapability));
        return (context, subjectToken);
    }

    private static HttpClient ReplaceIdentityClient(
        InternalServiceAuthorizationHandler handler,
        HttpMessageHandler replacementHandler)
    {
        var field = typeof(InternalServiceAuthorizationHandler).GetField(
            "_identityClient",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Internal identity client field was not found.");
        var original = Assert.IsType<HttpClient>(field.GetValue(handler));
        var replacement = new HttpClient(replacementHandler);
        field.SetValue(handler, replacement);
        original.Dispose();
        return replacement;
    }

    private static async Task<WebApplication> CreateServiceTokenApplicationAsync(CertificateFixture fixture)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = TestJwtKeys.VerificationKeySetPath,
            ["OpenParrot:Identity:Jwt:Issuer"] = OpenParrotJwt.DefaultIssuer,
            ["OpenParrot:Security:InternalMesh:Enabled"] = "true",
            ["OpenParrot:Security:InternalMesh:TrustedCaCertificatePath"] = fixture.RootCertificatePath,
            ["OpenParrot:Security:InternalServiceTokenLifetimeSeconds"] = "60"
        });
        builder.Services.AddSingleton(new OpenParrot.Identity.Services.JwtTokenIssuer(
            TestJwtKeys.WithKeys(builder.Configuration)));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.ClientCertificate = fixture.LeafCertificate;
            await next();
        });

        var moduleType = typeof(OpenParrot.Identity.Data.IdentityDbContext).Assembly.GetType(
            "OpenParrot.Identity.Services.Endpoints.InternalServiceTokenEndpointModule",
            throwOnError: true)!;
        var module = Assert.IsAssignableFrom<IEndpointModule>(Activator.CreateInstance(moduleType, nonPublic: true));
        module.MapEndpoints(app);
        await app.StartAsync();
        return app;
    }

    private sealed class ActiveAccessTokenState : OpenParrot.Identity.Services.IAccessTokenStateService
    {
        public Task<AccessTokenIntrospectionResponse> IntrospectAsync(
            AccessTokenIntrospectionRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new AccessTokenIntrospectionResponse(true));

        public Task<bool> RevokeAsync(string expectedUserId, string accessToken, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private static async Task<WebApplication> CreateTokenExchangeApplicationAsync(CertificateFixture fixture)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = TestJwtKeys.VerificationKeySetPath,
            ["OpenParrot:Identity:Jwt:Issuer"] = OpenParrotJwt.DefaultIssuer,
            ["OpenParrot:Security:InternalMesh:Enabled"] = "true",
            ["OpenParrot:Security:InternalMesh:TrustedCaCertificatePath"] = fixture.RootCertificatePath,
            ["OpenParrot:Security:InternalServiceTokenLifetimeSeconds"] = "60"
        });
        builder.Services.AddSingleton(new OpenParrot.Identity.Services.JwtTokenIssuer(
            TestJwtKeys.WithKeys(builder.Configuration)));
        builder.Services.AddSingleton<OpenParrot.Identity.Services.IAccessTokenStateService, ActiveAccessTokenState>();

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.Id = $"token-exchange-test-{Guid.NewGuid():N}";
            context.Connection.ClientCertificate = fixture.LeafCertificate;
            context.Items[OpenParrotInternalMeshTls.ClientCertificatePrincipalItemKey] = OpenParrotServicePrincipals.Connect;
            using var connectionClosed = new CancellationTokenSource();
            RememberTrustedClientCertificate(context.Connection.Id, connectionClosed.Token);
            try
            {
                await next();
            }
            finally
            {
                await connectionClosed.CancelAsync();
            }
        });

        var moduleType = typeof(OpenParrot.Identity.Data.IdentityDbContext).Assembly.GetType(
            "OpenParrot.Identity.Services.Endpoints.InternalTokenExchangeEndpointModule",
            throwOnError: true)!;
        var module = Assert.IsAssignableFrom<IEndpointModule>(Activator.CreateInstance(moduleType, nonPublic: true));
        module.MapEndpoints(app);
        await app.StartAsync();
        return app;
    }

    private static void RememberTrustedClientCertificate(string connectionId, CancellationToken connectionClosed)
    {
        var method = typeof(OpenParrotInternalMeshTls).GetMethod(
            "RememberTrustedClientCertificate",
            BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Internal mTLS trust marker was not found.");
        method.Invoke(null, [connectionId, connectionClosed]);
    }

    private static IConfiguration CreateConfig(string trustedCaCertificatePath)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = TestJwtKeys.VerificationKeySetPath,
                ["OpenParrot:Identity:Jwt:Issuer"] = OpenParrotJwt.DefaultIssuer,
                ["OpenParrot:Security:InternalMesh:Enabled"] = "true",
                ["OpenParrot:Security:InternalMesh:ServiceName"] = OpenParrotServicePrincipals.Identity,
                ["OpenParrot:Security:InternalMesh:TrustedCaCertificatePath"] = trustedCaCertificatePath
            })
            .Build();
    }

    private sealed class CertificateFixture : IDisposable
    {
        private readonly string _certificateDirectory;
        private readonly string _rootCertPath;

        private CertificateFixture(X509Certificate2 rootCertificate, X509Certificate2 leafCertificate, string rootCertPath, string certificateDirectory)
        {
            RootCertificate = rootCertificate;
            LeafCertificate = leafCertificate;
            _rootCertPath = rootCertPath;
            _certificateDirectory = certificateDirectory;
        }

        public X509Certificate2 RootCertificate { get; }
        public X509Certificate2 LeafCertificate { get; }
        public string RootCertificatePath => _rootCertPath;

        public static CertificateFixture Create(
            string servicePrincipalName,
            bool includeClientAuthenticationEku = true,
            DateTimeOffset? notBefore = null,
            DateTimeOffset? notAfter = null,
            IReadOnlyList<string>? dnsNames = null,
            bool includeSubjectAlternativeName = true)
        {
            using var rootKey = RSA.Create(2048);
            var rootRequest = new CertificateRequest("CN=OpenParrot Test Root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            rootRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(rootRequest.PublicKey, false));
            using var rootCertificate = rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-2), DateTimeOffset.UtcNow.AddYears(2));

            using var leafKey = RSA.Create(2048);
            var leafRequest = new CertificateRequest($"CN=openparrot-{servicePrincipalName}", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
            var enhancedKeyUsages = new OidCollection
            {
                new("1.3.6.1.5.5.7.3.1")
            };
            if (includeClientAuthenticationEku)
            {
                enhancedKeyUsages.Add(new Oid("1.3.6.1.5.5.7.3.2"));
            }
            leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(enhancedKeyUsages, critical: true));
            leafRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(leafRequest.PublicKey, false));
            if (includeSubjectAlternativeName)
            {
                var sanBuilder = new SubjectAlternativeNameBuilder();
                foreach (var dnsName in dnsNames ?? [$"openparrot-{servicePrincipalName}"])
                {
                    sanBuilder.AddDnsName(dnsName);
                }
                leafRequest.CertificateExtensions.Add(sanBuilder.Build());
            }

            var serial = RandomNumberGenerator.GetBytes(16);
            using var issuedLeaf = leafRequest.Create(
                rootCertificate,
                notBefore ?? DateTimeOffset.UtcNow.AddDays(-1),
                notAfter ?? DateTimeOffset.UtcNow.AddDays(30),
                serial);
            using var leafCertificateWithKey = issuedLeaf.CopyWithPrivateKey(leafKey);

            var certificateDirectory = Path.Combine(Path.GetTempPath(), $"openparrot-test-certs-{Guid.NewGuid():N}");
            Directory.CreateDirectory(certificateDirectory);

            var rootCertPath = Path.Combine(certificateDirectory, "internal-ca.crt");
            File.WriteAllBytes(rootCertPath, rootCertificate.Export(X509ContentType.Cert));
            File.WriteAllBytes(
                Path.Combine(
                    certificateDirectory,
                    $"{OpenParrotServicePrincipals.CertificateFileName(servicePrincipalName)}.crt"),
                leafCertificateWithKey.Export(X509ContentType.Cert));

            return new CertificateFixture(
                X509CertificateLoader.LoadPkcs12(rootCertificate.Export(X509ContentType.Pfx), password: null),
                X509CertificateLoader.LoadPkcs12(leafCertificateWithKey.Export(X509ContentType.Pfx), password: null),
                rootCertPath,
                certificateDirectory);
        }

        public void Dispose()
        {
            RootCertificate.Dispose();
            LeafCertificate.Dispose();
            if (Directory.Exists(_certificateDirectory))
            {
                try
                {
                    Directory.Delete(_certificateDirectory, recursive: true);
                }
                catch
                {
                }
            }
        }
    }

    private sealed class TestMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return handler(request);
        }
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "OpenParrot.Connect";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static X509Certificate2 CreateServiceCertificate(string commonName, IReadOnlyList<string> dnsNames)
    {
        using var rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest("CN=OpenParrot Test Root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(rootRequest.PublicKey, false));
        using var rootCertificate = rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));

        using var leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest($"CN={commonName}", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        var enhancedKeyUsages = new OidCollection
        {
            new("1.3.6.1.5.5.7.3.1"),
            new("1.3.6.1.5.5.7.3.2")
        };
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(enhancedKeyUsages, critical: true));
        leafRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(leafRequest.PublicKey, false));

        var sanBuilder = new SubjectAlternativeNameBuilder();
        foreach (var dnsName in dnsNames)
        {
            sanBuilder.AddDnsName(dnsName);
        }

        leafRequest.CertificateExtensions.Add(sanBuilder.Build());
        var serial = RandomNumberGenerator.GetBytes(16);
        using var issuedLeaf = leafRequest.Create(rootCertificate, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30), serial);
        using var certificateWithKey = issuedLeaf.CopyWithPrivateKey(leafKey);
        return X509CertificateLoader.LoadPkcs12(certificateWithKey.Export(X509ContentType.Pfx), password: null);
    }

    private static string GetRepositoryRoot()
    {
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
    }
}
