using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class OpenParrotSecurityTests
{
    private const string ClientApiKey = "unit-test-client-api-key-7f9d2b4c8a6e1f35";
    private const string InternalApiKey = "unit-test-internal-api-key-6c8a1e4f9b2d7530";

    [Fact]
    public void MonitorServiceDefaultScopes_AreIngestionOnlyPlusMonitoringProjection()
    {
        var scopes = OpenParrotServicePrincipals.Scopes(BuildConfig(), OpenParrotServicePrincipals.Monitor)
            .Split(',', StringSplitOptions.RemoveEmptyEntries);

        Assert.Contains(OpenParrotSecurity.ScopeMonitoringWrite, scopes);
        Assert.Contains(OpenParrotCapabilities.MonitoringRuntimeRead, scopes);
        Assert.DoesNotContain(OpenParrotSecurity.ScopeSettingsRead, scopes);
        Assert.DoesNotContain(OpenParrotSecurity.ScopeSessionsRead, scopes);
        Assert.DoesNotContain(OpenParrotSecurity.ScopeSessionsWrite, scopes);
        Assert.Equal(OpenParrotServicePrincipals.Monitor, OpenParrotServicePrincipals.ResolveFromCertificateName("openparrotai-monitor"));
    }

    [Fact]
    public void ConnectServiceDefaultScopes_CanReadButNotMutateChannelSettings()
    {
        var scopes = OpenParrotServicePrincipals.Scopes(BuildConfig(), OpenParrotServicePrincipals.Connect)
            .Split(',', StringSplitOptions.RemoveEmptyEntries);

        Assert.Contains(OpenParrotCapabilities.TelegramSettingsRead, scopes);
        Assert.DoesNotContain(OpenParrotCapabilities.TelegramSettingsWrite, scopes);
        Assert.Contains(OpenParrotCapabilities.EmailSettingsRead, scopes);
        Assert.DoesNotContain(OpenParrotCapabilities.EmailSettingsWrite, scopes);
    }

    [Fact]
    public void Authorize_AllowsClientOnMessagesWrite()
    {
        var config = BuildConfig();
        var context = new DefaultHttpContext();
        context.Request.Headers[OpenParrotSecurity.ApiKeyHeader] = ClientApiKey;

        var result = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeMessagesWrite);

        Assert.Null(result);
        Assert.Equal("integration:integration-user", context.User.Claims.First(x => x.Type == "principal").Value);
        var principal = Assert.IsType<OpenParrotPrincipal>(OpenParrotPrincipal.From(context));
        Assert.Equal("integration-user", principal.UserId);
        Assert.Contains("agent:jarvis", principal.Resources);
    }

    [Fact]
    public void Authorize_RejectsClientOnRouteWrite()
    {
        var config = BuildConfig();
        var context = new DefaultHttpContext();
        context.Request.Headers[OpenParrotSecurity.ApiKeyHeader] = ClientApiKey;

        var result = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeRouteWrite);

        Assert.NotNull(result);
    }

    [Fact]
    public void Authorize_RejectsMissingKey()
    {
        var config = BuildConfig();
        var context = new DefaultHttpContext();

        var result = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeMessagesWrite);

        Assert.NotNull(result);
    }

    [Fact]
    public void Authorize_RejectsEmptyApiKeyHeader()
    {
        var config = BuildConfig();
        var context = new DefaultHttpContext();
        context.Request.Headers[OpenParrotSecurity.ApiKeyHeader] = string.Empty;

        var result = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeMessagesWrite);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, status.StatusCode);
    }

    [Fact]
    public void Authorize_RejectsConfiguredClientKey_WhenModeIsNotEnabled()
    {
        var config = BuildConfig(extraValues: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:ClientApiKeyEnabled"] = null
        });
        var context = new DefaultHttpContext();
        context.Request.Headers[OpenParrotSecurity.ApiKeyHeader] = ClientApiKey;

        var result = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeMessagesWrite);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, status.StatusCode);
    }

    [Fact]
    public void Authorize_RejectsConfiguredInternalKey_WhenLegacyModeIsNotEnabled()
    {
        var config = BuildConfig(extraValues: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:AllowLegacyInternalApiKey"] = null,
            ["ASPNETCORE_ENVIRONMENT"] = "Development"
        });
        var context = new DefaultHttpContext();
        context.Request.Headers[OpenParrotSecurity.ApiKeyHeader] = InternalApiKey;

        var result = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeRouteWrite);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, status.StatusCode);
    }

    [Fact]
    public void Authorize_AllowsLegacyDotDelimitedClientScope()
    {
        var config = BuildConfig(clientScopes: "messages.write,telegram.inbound");
        var context = new DefaultHttpContext();
        context.Request.Headers[OpenParrotSecurity.ApiKeyHeader] = ClientApiKey;

        var result = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeMessagesWrite);

        Assert.Null(result);
    }

    [Fact]
    public void Authorize_AllowsLegacyDotDelimitedInternalScope()
    {
        var config = BuildConfig(internalScopes: "route.write,route.read,sessions.write,sessions.read,audit.write,telegram.outbound");
        var context = new DefaultHttpContext();
        context.Request.Headers[OpenParrotSecurity.ApiKeyHeader] = InternalApiKey;

        var result = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeRouteWrite);

        Assert.Null(result);
    }

    [Fact]
    public void RouteServiceDefaultScopes_AuthorizeRouteWrite()
    {
        var config = BuildConfig();
        var scopes = OpenParrotServicePrincipals.Scopes(config, OpenParrotServicePrincipals.Route);
        var token = TestJwt.IssueInternalServiceToken(
            config,
            OpenParrotServicePrincipals.Route,
            scopes);
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {token}";

        var result = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeRouteWrite);

        Assert.Contains(OpenParrotSecurity.ScopeRouteWrite, scopes.Split(','), StringComparer.OrdinalIgnoreCase);
        Assert.Null(result);
        var principal = OpenParrotPrincipal.From(context);
        Assert.NotNull(principal);
        Assert.Equal(OpenParrotServicePrincipals.Route, principal!.PrincipalName);
    }

    [Fact]
    public void RouteServiceConfiguredScopes_WithoutRouteWrite_RemainForbidden()
    {
        var config = BuildConfig(extraValues: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:Services:route:Scopes"] = OpenParrotSecurity.ScopeSessionsRead
        });
        var scopes = OpenParrotServicePrincipals.Scopes(config, OpenParrotServicePrincipals.Route);
        var token = TestJwt.IssueInternalServiceToken(
            config,
            OpenParrotServicePrincipals.Route,
            scopes);
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {token}";

        var result = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeRouteWrite);

        Assert.Equal(OpenParrotSecurity.ScopeSessionsRead, scopes);
        var statusResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, statusResult.StatusCode);
    }

    [Fact]
    public void AllowLegacyInternalApiKey_BlankSettingDefaultsOff()
    {
        var config = BuildConfig(extraValues: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:AllowLegacyInternalApiKey"] = string.Empty,
            ["ASPNETCORE_ENVIRONMENT"] = "Production"
        });

        var allowed = OpenParrotSecurity.AllowLegacyInternalApiKey(config);

        Assert.False(allowed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Development")]
    [InlineData("Production")]
    public void AllowLegacyInternalApiKey_DefaultsOff_InEveryEnvironment(string? environment)
    {
        var config = BuildConfig(extraValues: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:AllowLegacyInternalApiKey"] = null,
            ["ASPNETCORE_ENVIRONMENT"] = environment
        });

        Assert.False(OpenParrotSecurity.AllowLegacyInternalApiKey(config));
    }

    [Fact]
    public void AllowLegacyInternalApiKey_ExplicitSettingOverridesEnvironment()
    {
        var config = BuildConfig(extraValues: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:AllowLegacyInternalApiKey"] = "true",
            ["ASPNETCORE_ENVIRONMENT"] = "Production"
        });

        var allowed = OpenParrotSecurity.AllowLegacyInternalApiKey(config);

        Assert.True(allowed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short-api-key")]
    [InlineData("dev-client-key")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void ValidateApiKeyConfiguration_RejectsInvalidEnabledClientKey(string? key)
    {
        var config = BuildConfig(extraValues: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:ClientApiKey"] = key
        });

        Assert.Throws<InvalidOperationException>(() => OpenParrotSecurity.ValidateApiKeyConfiguration(config));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short-internal-key")]
    [InlineData("dev-internal-key")]
    [InlineData("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    public void ValidateApiKeyConfiguration_RejectsInvalidEnabledLegacyInternalKey(string? key)
    {
        var config = BuildConfig(extraValues: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:InternalApiKey"] = key
        });

        Assert.Throws<InvalidOperationException>(() => OpenParrotSecurity.ValidateApiKeyConfiguration(config));
    }

    [Theory]
    [InlineData("OpenParrot:Security:ClientUserId", null)]
    [InlineData("OpenParrot:Security:ClientUserId", "")]
    [InlineData("OpenParrot:Security:ClientAllowedAgentIds", null)]
    [InlineData("OpenParrot:Security:ClientAllowedAgentIds", "*")]
    public void ValidateApiKeyConfiguration_RejectsIncompleteClientBinding(string setting, string? value)
    {
        var config = BuildConfig(extraValues: new Dictionary<string, string?> { [setting] = value });

        Assert.Throws<InvalidOperationException>(() => OpenParrotSecurity.ValidateApiKeyConfiguration(config));
    }

    [Theory]
    [InlineData("agents:read")]
    [InlineData("*")]
    [InlineData("messages:write,route:write")]
    public void ValidateApiKeyConfiguration_RejectsUnreviewedClientScopes(string scopes)
    {
        var config = BuildConfig(clientScopes: scopes);

        var error = Assert.Throws<InvalidOperationException>(
            () => OpenParrotSecurity.ValidateApiKeyConfiguration(config));

        Assert.Contains("reviewed Client integration scopes", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateApiKeyConfiguration_AcceptsOnlyReviewedClientScopes()
    {
        var config = BuildConfig(clientScopes: string.Join(',',
            OpenParrotSecurity.ScopeMessagesWrite,
            OpenParrotSecurity.ScopeTelegramInbound,
            OpenParrotSecurity.ScopeQuestionsWrite,
            OpenParrotCapabilities.RunsRead));

        OpenParrotSecurity.ValidateApiKeyConfiguration(config);
    }

    [Fact]
    public void ValidateApiKeyConfiguration_AllowsDisabledModesWithoutKeys()
    {
        var config = BuildConfig(extraValues: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:ClientApiKeyEnabled"] = "false",
            ["OpenParrot:Security:ClientApiKey"] = null,
            ["OpenParrot:Security:AllowLegacyInternalApiKey"] = "false",
            ["OpenParrot:Security:InternalApiKey"] = null
        });

        OpenParrotSecurity.ValidateApiKeyConfiguration(config);
    }

    [Fact]
    public void Authorize_AllowsAdminUserFromBearerToken()
    {
        var config = BuildConfig(extraValues: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:InternalMesh:ServiceName"] = OpenParrotServicePrincipals.Connect
        });
        var token = TestJwt.IssueAccessToken(config, "admin-user", "admin@example.com", "Admin User", UserRole.Admin);
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {token}";

        var result = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeIdentityWrite);

        Assert.Null(result);
        var principal = OpenParrotPrincipal.From(context);
        Assert.NotNull(principal);
        Assert.Equal(OpenParrotPrincipalKind.User, principal!.Kind);
        Assert.Equal("admin-user", principal.UserId);
        Assert.True(principal.IsAdmin);
    }

    [Fact]
    public void Authorize_AllowsAdminUserToWriteQuestions()
    {
        var config = BuildConfig(extraValues: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:InternalMesh:ServiceName"] = OpenParrotServicePrincipals.Connect
        });
        var token = TestJwt.IssueAccessToken(config, "admin-user", "admin@example.com", "Admin User", UserRole.Admin);
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {token}";

        var result = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeQuestionsWrite);

        Assert.Null(result);
    }

    [Fact]
    public void Authorize_RejectsUserBearerWhenScopeIsAdminOnly()
    {
        var config = BuildConfig(extraValues: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:InternalMesh:ServiceName"] = OpenParrotServicePrincipals.Connect
        });
        var token = TestJwt.IssueAccessToken(config, "regular-user", "user@example.com", "Regular User", UserRole.User);
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {token}";

        var result = OpenParrotSecurity.Authorize(context, config, OpenParrotSecurity.ScopeIdentityWrite);

        Assert.NotNull(result);
    }

    [Theory]
    [InlineData(UserRole.User)]
    [InlineData(UserRole.Admin)]
    public void AuthorizeGatewayCapability_RejectsDirectUserTokens(UserRole role)
    {
        var config = BuildConfig();
        var token = TestJwt.IssueAccessToken(config, "direct-user", "user@example.com", "Direct User", role);
        var context = BuildBearerContext(token);

        var result = OpenParrotSecurity.AuthorizeGatewayCapability(
            context,
            config,
            OpenParrotCapabilities.AgentsRead);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, status.StatusCode);
    }

    [Fact]
    public void AuthorizeGatewayCapability_AllowsConnectDelegatedOwner()
    {
        var config = BuildConfig();
        var token = TestJwt.IssueDelegatedToken(
            config,
            "owner-user",
            UserRole.User,
            OpenParrotServicePrincipals.Connect,
            OpenParrotServicePrincipals.Settings,
            [OpenParrotCapabilities.AgentsRead],
            ["user:owner-user", "agent:agent-1"],
            "test-certificate-binding");
        var context = BuildBearerContext(token);

        var result = OpenParrotSecurity.AuthorizeGatewayCapability(
            context,
            config,
            OpenParrotCapabilities.AgentsRead);

        Assert.Null(result);
        var principal = Assert.IsType<OpenParrotPrincipal>(OpenParrotPrincipal.From(context));
        Assert.True(principal.IsDelegated);
        Assert.Equal("owner-user", principal.UserId);
        Assert.Equal(OpenParrotServicePrincipals.Connect, principal.AuthorizedParty);
        Assert.Contains("agent:agent-1", principal.Resources);
    }

    [Fact]
    public void AuthorizeGatewayCapability_RejectsDelegationFromRouteAtClientBoundary()
    {
        var config = BuildConfig();
        var token = TestJwt.IssueDelegatedToken(
            config,
            "owner-user",
            UserRole.User,
            OpenParrotServicePrincipals.Route,
            OpenParrotServicePrincipals.Settings,
            [OpenParrotCapabilities.AgentsRead],
            ["agent:agent-1"],
            "test-certificate-binding");
        var context = BuildBearerContext(token);

        var result = OpenParrotSecurity.AuthorizeGatewayCapability(
            context,
            config,
            OpenParrotCapabilities.AgentsRead);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, status.StatusCode);
    }

    [Fact]
    public void AuthorizeGatewayCapability_RejectsBareConnectServiceToken()
    {
        var config = BuildConfig();
        var token = TestJwt.IssueInternalServiceToken(
            config,
            OpenParrotServicePrincipals.Connect,
            OpenParrotCapabilities.AgentsRead);
        var context = BuildBearerContext(token);

        var result = OpenParrotSecurity.AuthorizeGatewayCapability(
            context,
            config,
            OpenParrotCapabilities.AgentsRead);

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, status.StatusCode);
    }

    [Theory]
    [InlineData(OpenParrotServicePrincipals.Route, OpenParrotCapabilities.AgentRuntimeRead, true)]
    [InlineData(OpenParrotServicePrincipals.Session, OpenParrotCapabilities.MonitoringRuntimeRead, true)]
    [InlineData(OpenParrotServicePrincipals.Monitor, OpenParrotCapabilities.MonitoringRuntimeRead, false)]
    [InlineData(OpenParrotServicePrincipals.Identity, OpenParrotCapabilities.AgentRuntimeRead, false)]
    public void AuthorizeGatewayCapability_EnforcesExactNamedRuntimeService(
        string caller,
        string capability,
        bool expectedAllowed)
    {
        var config = BuildConfig();
        var token = TestJwt.IssueInternalServiceToken(config, caller, capability);
        var context = BuildBearerContext(token);

        var allowedServices = capability == OpenParrotCapabilities.MonitoringRuntimeRead
            ? new[] { OpenParrotServicePrincipals.Session }
            : new[] { OpenParrotServicePrincipals.Route };
        var result = OpenParrotSecurity.AuthorizeGatewayCapability(
            context,
            config,
            capability,
            false,
            allowedServices);

        if (expectedAllowed)
        {
            Assert.Null(result);
        }
        else
        {
            var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
            Assert.Equal(StatusCodes.Status403Forbidden, status.StatusCode);
        }
    }

    [Fact]
    public void DelegatedJwt_BindsAudienceAuthorizedPartyCapabilitiesResourcesAndExpiry()
    {
        var config = BuildConfig();
        var issuedAt = DateTimeOffset.UtcNow;
        var token = TestJwt.IssueDelegatedToken(
            config,
            "user-7",
            UserRole.User,
            OpenParrotServicePrincipals.Connect,
            " SETTINGS ",
            ["workspaces.write", OpenParrotCapabilities.AgentsRead, OpenParrotCapabilities.AgentsRead],
            ["user:user-7", "agent:agent-7", "user:user-7"],
            "certificate-binding",
            issuedAt,
            lifetimeSeconds: 75);

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);

        Assert.Equal(OpenParrotJwt.DelegatedAudience(OpenParrotServicePrincipals.Settings), Assert.Single(jwt.Audiences));
        Assert.Equal("user-7", jwt.Claims.Single(claim => claim.Type == OpenParrotJwt.ClaimUserId).Value);
        Assert.Equal(OpenParrotServicePrincipals.Connect, jwt.Claims.Single(claim => claim.Type == OpenParrotJwt.ClaimAuthorizedParty).Value);
        Assert.Equal(OpenParrotServicePrincipals.Settings, jwt.Claims.Single(claim => claim.Type == OpenParrotJwt.ClaimTargetAudience).Value);
        Assert.Equal("agents:read,workspaces:write", jwt.Claims.Single(claim => claim.Type == OpenParrotJwt.ClaimScopes).Value);
        Assert.Equal(
            ["agent:agent-7", "user:user-7"],
            jwt.Claims.Where(claim => claim.Type == OpenParrotJwt.ClaimResource).Select(claim => claim.Value).ToArray());
        Assert.Equal("certificate-binding", jwt.Claims.Single(claim => claim.Type == OpenParrotJwt.ClaimCertificateBinding).Value);
        Assert.InRange(
            new DateTimeOffset(jwt.ValidTo, TimeSpan.Zero),
            issuedAt.AddSeconds(74),
            issuedAt.AddSeconds(76));
        Assert.True(OpenParrotJwt.TryValidateDelegated(token, config, OpenParrotServicePrincipals.Settings, out _));
        Assert.False(OpenParrotJwt.TryValidateDelegated(token, config, OpenParrotServicePrincipals.Route, out _));
    }

    [Fact]
    public void DelegatedJwt_RejectsExpiredToken()
    {
        var config = BuildConfig();
        var token = TestJwt.IssueDelegatedToken(
            config,
            "expired-user",
            UserRole.User,
            OpenParrotServicePrincipals.Connect,
            OpenParrotServicePrincipals.Settings,
            [OpenParrotCapabilities.AgentsRead],
            ["user:expired-user"],
            "certificate-binding",
            DateTimeOffset.UtcNow.AddMinutes(-3),
            lifetimeSeconds: 30);

        Assert.False(OpenParrotJwt.TryValidateDelegated(token, config, OpenParrotServicePrincipals.Settings, out var principal));
        Assert.Null(principal);
    }

    private static DefaultHttpContext BuildBearerContext(string token)
    {
        var context = new DefaultHttpContext();
        context.RequestServices = new ServiceCollection()
            .AddSingleton(BuildConfig())
            .BuildServiceProvider();
        context.Request.Headers.Authorization = $"Bearer {token}";
        return context;
    }

    private static IConfiguration BuildConfig(
        string? clientScopes = null,
        string? internalScopes = null,
        IReadOnlyDictionary<string, string?>? extraValues = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["OpenParrot:Security:ClientApiKeyEnabled"] = "true",
            ["OpenParrot:Security:ClientApiKey"] = ClientApiKey,
            ["OpenParrot:Security:ClientUserId"] = "integration-user",
            ["OpenParrot:Security:ClientAllowedAgentIds"] = "jarvis,agent-1",
            ["OpenParrot:Security:AllowLegacyInternalApiKey"] = "true",
            ["OpenParrot:Security:InternalApiKey"] = InternalApiKey,
            ["OpenParrot:Security:ClientScopes"] = clientScopes ?? string.Join(',', OpenParrotSecurity.ScopeMessagesWrite, OpenParrotSecurity.ScopeTelegramInbound),
            ["OpenParrot:Security:InternalScopes"] = internalScopes ?? string.Join(',', OpenParrotSecurity.ScopeRouteWrite, OpenParrotSecurity.ScopeRouteRead, OpenParrotSecurity.ScopeSessionsWrite, OpenParrotSecurity.ScopeSessionsRead, OpenParrotSecurity.ScopeAuditWrite, OpenParrotSecurity.ScopeTelegramOutbound),
            ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = TestJwtKeys.VerificationKeySetPath,
            ["OpenParrot:Identity:Jwt:Issuer"] = OpenParrotJwt.DefaultIssuer,
            ["OpenParrot:Security:InternalMesh:ServiceName"] = OpenParrotServicePrincipals.Settings
        };

        if (extraValues is not null)
        {
            foreach (var (key, value) in extraValues)
            {
                values[key] = value;
            }
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }
}
