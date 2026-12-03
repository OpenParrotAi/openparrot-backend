using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Settings.Data;
using OpenParrot.Session.Services;
using OpenParrot.Settings.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class DelegatedEndpointPolicyTests(PostgresFixture postgres)
{
    private const string InternalApiKey = "unit-test-internal-api-key-6c8a1e4f9b2d7530";

    [Fact]
    public async Task NamedInternalService_RequiresExplicitLegacyPrincipalAllowlist()
    {
        var builder = CreateBuilder(OpenParrotServicePrincipals.Route);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Security:AllowLegacyInternalApiKey"] = "true",
            ["OpenParrot:Security:InternalApiKey"] = InternalApiKey,
            ["OpenParrot:Security:InternalScopes"] = OpenParrotSecurity.ScopeRouteRead
        });
        await using var app = builder.Build();
        app.UseOpenParrotEndpointPolicyEnforcement();
        MapProbe("/api/route/legacy-allowed", allowLegacy: true);
        MapProbe("/api/route/legacy-denied", allowLegacy: false);
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, InternalApiKey);

        using var allowed = await client.GetAsync("/api/route/legacy-allowed");
        using var denied = await client.GetAsync("/api/route/legacy-denied");

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        void MapProbe(string path, bool allowLegacy)
        {
            app.MapGet(path, () => Results.Ok())
                .RequireScope(OpenParrotSecurity.ScopeRouteRead)
                .WithOpenParrot(m =>
                {
                    m.Internal = true;
                    m.RequiredScopes.Add(OpenParrotSecurity.ScopeRouteRead);
                    m.AllowedInternalServices.Add(OpenParrotServicePrincipals.Connect);
                    if (allowLegacy) m.AllowedInternalServices.Add(OpenParrotServicePrincipals.LegacyInternal);
                });
        }
    }

    [Theory]
    [InlineData("TaskEndpointModule", "/api/tasks?userId=user-1&cursor=invalid", OpenParrotCapabilities.SessionTasksRead)]
    [InlineData("QuestionEndpointModule", "/api/questions?userId=user-1&cursor=invalid", OpenParrotCapabilities.SessionQuestionsRead)]
    [InlineData("NotificationEndpointModule", "/api/notifications?userId=user-1&cursor=invalid", OpenParrotCapabilities.SessionNotificationsRead)]
    public async Task SessionListEndpoints_AcceptConnectCapability_AndReachRequestValidation(
        string moduleName, string path, string capability)
    {
        var builder = CreateBuilder(OpenParrotServicePrincipals.Session);
        builder.Configuration.AddInMemoryCollection(P2PolicyTestValues.ExamplePolicySettings());
        // Invalid cursors exercise the actual endpoint pipeline without accessing storage.
        builder.Services.AddSingleton(new SessionStore(null!));
        builder.Services.AddSingleton<SessionPolicyOptions>();
        await using var app = builder.Build();
        app.UseOpenParrotEndpointPolicyEnforcement();
        var moduleType = typeof(SessionStore).Assembly.GetType($"OpenParrot.Session.Services.Endpoints.{moduleName}", true)!;
        ((IEndpointModule)Activator.CreateInstance(moduleType, nonPublic: true)!).MapEndpoints(app);
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            DelegatedToken(app.Configuration, UserRole.User, OpenParrotServicePrincipals.Connect,
                OpenParrotServicePrincipals.Session, capability));

        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("pagination_cursor_invalid", await response.Content.ReadAsStringAsync());

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            DelegatedToken(app.Configuration, UserRole.User, OpenParrotServicePrincipals.Connect,
                OpenParrotServicePrincipals.Session, OpenParrotCapabilities.VaultRead));
        using var denied = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Theory]
    [InlineData("delegated", UserRole.User, false, "connect", "skills:read", HttpStatusCode.OK)]
    [InlineData("delegated", UserRole.Admin, false, "connect", "skills:read", HttpStatusCode.OK)]
    [InlineData("delegated", UserRole.Admin, true, "connect", "skills:read", HttpStatusCode.OK)]
    [InlineData("delegated", UserRole.User, true, "connect", "skills:read", HttpStatusCode.Forbidden)]
    [InlineData("delegated", UserRole.Admin, false, "route", "skills:read", HttpStatusCode.Forbidden)]
    [InlineData("delegated", UserRole.Admin, false, "connect", "vaults:read", HttpStatusCode.Forbidden)]
    [InlineData("service", UserRole.User, false, "route", "skills-runtime:read", HttpStatusCode.OK)]
    [InlineData("service", UserRole.User, false, "connect", "skills-runtime:read", HttpStatusCode.Forbidden)]
    [InlineData("user", UserRole.Admin, false, "connect", "skills:read", HttpStatusCode.Unauthorized)]
    public async Task InternalSettingsDeclaration_PreservesResourceActorPolicy(
        string tokenKind, UserRole role, bool adminOnly, string caller, string capability, HttpStatusCode expected)
    {
        var builder = CreateBuilder(OpenParrotServicePrincipals.Settings);
        await using var app = builder.Build();
        app.UseOpenParrotEndpointPolicyEnforcement();
        app.MapGet("/api/settings/skills", () => Results.Ok())
            .RequireSettingsCapabilityOrRuntime(OpenParrotCapabilities.SkillsRead,
                OpenParrotCapabilities.SkillsRuntimeRead, adminOnly, OpenParrotServicePrincipals.Route)
            .WithOpenParrot(m =>
            {
                m.Internal = true;
                m.RequiredScopes.Add(OpenParrotCapabilities.SkillsRead);
                m.RequiredScopes.Add(OpenParrotCapabilities.SkillsRuntimeRead);
            });
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            tokenKind switch
            {
                "delegated" => DelegatedToken(app.Configuration, role, caller, OpenParrotServicePrincipals.Settings, capability),
                "service" => TestJwt.IssueInternalServiceToken(app.Configuration, caller, capability),
                _ => TestJwt.IssueAccessToken(app.Configuration, "user-1", "user@example.com", "User", role)
            });

        using var response = await client.GetAsync("/api/settings/skills");
        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData(OpenParrotCapabilities.WorkspacesWrite, false, UserRole.User, HttpStatusCode.OK)]
    [InlineData(OpenParrotCapabilities.WorkspaceSettingsRead, true, UserRole.Admin, HttpStatusCode.OK)]
    [InlineData(OpenParrotCapabilities.WorkspaceSettingsRead, true, UserRole.User, HttpStatusCode.Forbidden)]
    public async Task InternalSettingsDeclaration_PreservesSingleCapabilityPolicy(
        string capability, bool adminOnly, UserRole role, HttpStatusCode expected)
    {
        var builder = CreateBuilder(OpenParrotServicePrincipals.Settings);
        await using var app = builder.Build();
        app.MapPost("/api/settings/workspace-probe", () => Results.Ok())
            .RequireSettingsCapability(capability, adminOnly)
            .WithOpenParrot(m => { m.Internal = true; m.RequiredScopes.Add(capability); });
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            DelegatedToken(app.Configuration, role, OpenParrotServicePrincipals.Connect,
                OpenParrotServicePrincipals.Settings, capability));

        using var response = await client.PostAsync("/api/settings/workspace-probe", null);
        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData(OpenParrotCapabilities.SessionTasksRead, HttpStatusCode.OK)]
    [InlineData(OpenParrotSecurity.ScopeSessionsRead, HttpStatusCode.OK)]
    [InlineData(OpenParrotCapabilities.SessionNotificationsRead, HttpStatusCode.Forbidden)]
    public async Task ScopeAlternatives_AcceptMatchingDelegation_AndRejectUnrelatedCapability(
        string capability, HttpStatusCode expected)
    {
        var builder = CreateBuilder(OpenParrotServicePrincipals.Session);
        await using var app = builder.Build();
        app.MapGet("/api/tasks", () => Results.Ok())
            .RequireScope(OpenParrotCapabilities.SessionTasksRead, OpenParrotSecurity.ScopeSessionsRead)
            .WithOpenParrot(m =>
            {
                m.RequiredScopes.Add(OpenParrotCapabilities.SessionTasksRead);
                m.RequiredScopes.Add(OpenParrotSecurity.ScopeSessionsRead);
            });
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            DelegatedToken(app.Configuration, UserRole.User, OpenParrotServicePrincipals.Connect,
                OpenParrotServicePrincipals.Session, capability));

        using var response = await client.GetAsync("/api/tasks");
        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData("route", "tools-runtime:read", false, HttpStatusCode.OK)]
    [InlineData("route", "tools:read", false, HttpStatusCode.Forbidden)]
    [InlineData("egress", "tools-runtime:read", false, HttpStatusCode.Forbidden)]
    [InlineData("connect", "tools-runtime:read", true, HttpStatusCode.Forbidden)]
    public async Task RuntimeTools_AllowOnlyRouteWithRuntimeCapability(
        string caller, string capability, bool delegated, HttpStatusCode expected)
    {
        var builder = CreateBuilder(OpenParrotServicePrincipals.Settings);
        var connection = await postgres.CreateDatabaseConnectionStringAsync("runtime-tools-policy");
        await using var db = new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseNpgsql(connection).Options);
        await db.Database.MigrateAsync();
        builder.Services.AddSingleton(new SettingsStore(db, null!, null!, builder.Configuration, SignedToolBundle.DevelopmentEmpty));
        await using var app = builder.Build();
        app.UseOpenParrotEndpointPolicyEnforcement();
        var moduleType = typeof(SettingsStore).Assembly.GetType("OpenParrot.Settings.Services.Endpoints.ToolEndpointModule", true)!;
        ((IEndpointModule)Activator.CreateInstance(moduleType, nonPublic: true)!).MapEndpoints(app);
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            delegated
                ? DelegatedToken(app.Configuration, UserRole.Admin, caller, OpenParrotServicePrincipals.Settings, capability)
                : TestJwt.IssueInternalServiceToken(app.Configuration, caller, capability));

        using var response = await client.GetAsync("/api/settings/runtime/tools");
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            Assert.Contains("\"jsonSchema\"", await response.Content.ReadAsStringAsync());
            using var adminResponse = await client.GetAsync("/api/settings/tools");
            Assert.Equal(HttpStatusCode.Forbidden, adminResponse.StatusCode);
        }
    }

    [Theory]
    [InlineData("settings", false, HttpStatusCode.BadRequest)]
    [InlineData("identity", false, HttpStatusCode.BadRequest)]
    [InlineData("connect", false, HttpStatusCode.BadRequest)]
    [InlineData("route", false, HttpStatusCode.BadRequest)]
    [InlineData("settings", true, HttpStatusCode.BadRequest)]
    [InlineData("egress", false, HttpStatusCode.Forbidden)]
    public async Task AuditEndpoint_AcceptsProducerServiceScopes(string service, bool legacyScope, HttpStatusCode expected)
    {
        var builder = CreateBuilder(OpenParrotServicePrincipals.Session);
        builder.Services.AddSingleton(new SessionStore(null!));
        await using var app = builder.Build();
        app.UseOpenParrotEndpointPolicyEnforcement();
        var moduleType = typeof(SessionStore).Assembly.GetType("OpenParrot.Session.Services.Endpoints.AuditEndpointModule", true)!;
        ((IEndpointModule)Activator.CreateInstance(moduleType, nonPublic: true)!).MapEndpoints(app);
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            TestJwt.IssueInternalServiceToken(app.Configuration, service, legacyScope
                ? OpenParrotSecurity.ScopeAuditWrite : OpenParrotServicePrincipals.Scopes(app.Configuration, service)));
        using var response = await client.PostAsync("/api/audit/events",
            new StringContent("{\"service\":\"\",\"scope\":\"test\",\"action\":\"test\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.BadRequest)
            Assert.Contains("service, scope and action are required", await response.Content.ReadAsStringAsync());
    }

    private static WebApplicationBuilder CreateBuilder(string service)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = TestJwtKeys.VerificationKeySetPath,
            ["OpenParrot:Identity:Jwt:Issuer"] = OpenParrotJwt.DefaultIssuer,
            ["OpenParrot:Security:InternalMesh:Enabled"] = "false",
            ["OpenParrot:Security:InternalMesh:ServiceName"] = service
        });
        return builder;
    }

    private static string DelegatedToken(IConfiguration config, UserRole role, string caller, string audience, string capability)
        => TestJwt.IssueDelegatedToken(config, "user-1", role, caller, audience,
            [capability], ["user:user-1"], "test-certificate-binding");
}
