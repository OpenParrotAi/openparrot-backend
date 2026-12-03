using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Egress.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class EgressAuthorizationTests
{
    private const string InternalApiKey = "unit-test-internal-api-key-6c8a1e4f9b2d7530";

    [Theory]
    [InlineData("/api/egress/mcp/discover", OpenParrotCapabilities.EgressMcpDiscover, OpenParrotServicePrincipals.Settings)]
    [InlineData("/api/egress/mcp/call", OpenParrotCapabilities.EgressMcpCall, OpenParrotServicePrincipals.Route)]
    [InlineData(
        "/api/egress/providers/discovery",
        OpenParrotCapabilities.EgressProviderDiscover,
        OpenParrotServicePrincipals.Settings)]
    [InlineData(
        "/api/egress/providers/complete",
        OpenParrotCapabilities.EgressProviderComplete,
        OpenParrotServicePrincipals.Route)]
    [InlineData(
        "/api/egress/web/fetch",
        OpenParrotCapabilities.EgressWebFetch,
        OpenParrotServicePrincipals.Route)]
    [InlineData(
        "/api/egress/search",
        OpenParrotCapabilities.EgressWebSearch,
        OpenParrotServicePrincipals.Route)]
    public async Task Endpoint_AllowsOnlyItsNamedService(
        string path,
        string capability,
        string allowedService)
    {
        await using var factory = new EgressAuthorizationFactory();
        var configuration = factory.Services.GetRequiredService<IConfiguration>();

        foreach (var caller in Callers)
        {
            using var client = factory.CreateClient();
            ConfigureCaller(client, configuration, caller, capability);

            using var response = await client.PostAsync(path, CreateRequestContent(path));
            var expected = caller.Kind switch
            {
                CallerKind.Anonymous => HttpStatusCode.Unauthorized,
                CallerKind.DirectUser => HttpStatusCode.Unauthorized,
                CallerKind.Service when string.Equals(
                    caller.ServiceName,
                    allowedService,
                    StringComparison.OrdinalIgnoreCase) => HttpStatusCode.OK,
                _ => HttpStatusCode.Forbidden
            };

            Assert.True(
                response.StatusCode == expected,
                $"{caller.Name} calling {path} returned {(int)response.StatusCode} " +
                $"({response.StatusCode}); expected {(int)expected} ({expected}).");
        }
    }

    [Theory]
    [InlineData("Development", true, true, true, HttpStatusCode.OK)]
    [InlineData("Production", true, true, true, HttpStatusCode.Forbidden)]
    [InlineData("Staging", true, true, true, HttpStatusCode.Forbidden)]
    [InlineData("Development", false, true, true, HttpStatusCode.Unauthorized)]
    [InlineData("Development", true, false, true, HttpStatusCode.Unauthorized)]
    [InlineData("Development", true, true, false, HttpStatusCode.Forbidden)]
    public async Task ProviderDiscovery_LegacyCompatibilityRequiresDevelopmentOptInValidKeyAndScope(
        string environment, bool enabled, bool validKey, bool hasScope, HttpStatusCode expected)
    {
        await using var factory = new EgressAuthorizationFactory(environment, enabled, hasScope);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, validKey ? InternalApiKey : new string('x', 40));
        using var response = await client.PostAsync("/api/egress/providers/discovery", CreateRequestContent("/api/egress/providers/discovery"));
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            var result = await response.Content.ReadFromJsonAsync<EgressProviderDiscoveryResponse>();
            Assert.NotNull(result);
            Assert.Null(result.Failure);
            Assert.NotEmpty(result.Models);
        }
    }

    private static readonly CallerCase[] Callers =
    [
        new("anonymous", CallerKind.Anonymous),
        new("direct user", CallerKind.DirectUser),
        new("delegated user", CallerKind.DelegatedUser),
        new("unrelated Connect service", CallerKind.Service, OpenParrotServicePrincipals.Connect),
        new("Route service", CallerKind.Service, OpenParrotServicePrincipals.Route),
        new("Settings service", CallerKind.Service, OpenParrotServicePrincipals.Settings),
        new("Egress service", CallerKind.Service, OpenParrotServicePrincipals.Egress),
        new("ToolRunner service", CallerKind.Service, OpenParrotServicePrincipals.ToolRunner),
        new("legacy internal API key", CallerKind.LegacyInternalApiKey)
    ];

    private static void ConfigureCaller(
        HttpClient client,
        IConfiguration configuration,
        CallerCase caller,
        string capability)
    {
        switch (caller.Kind)
        {
            case CallerKind.Anonymous:
                return;
            case CallerKind.DirectUser:
                client.DefaultRequestHeaders.Authorization = Bearer(TestJwt.IssueAccessToken(
                    configuration,
                    "direct-user",
                    "direct-user@example.com",
                    "Direct User",
                    UserRole.User));
                return;
            case CallerKind.DelegatedUser:
                client.DefaultRequestHeaders.Authorization = Bearer(TestJwt.IssueDelegatedToken(
                    configuration,
                    "delegated-user",
                    UserRole.User,
                    OpenParrotServicePrincipals.Connect,
                    OpenParrotServicePrincipals.Egress,
                    [capability],
                    ["user:delegated-user"],
                    "test-certificate-binding"));
                return;
            case CallerKind.Service:
                client.DefaultRequestHeaders.Authorization = Bearer(TestJwt.IssueInternalServiceToken(
                    configuration,
                    caller.ServiceName!,
                    capability));
                return;
            case CallerKind.LegacyInternalApiKey:
                client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, InternalApiKey);
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(caller));
        }
    }

    private static AuthenticationHeaderValue Bearer(string token) => new("Bearer", token);

    private static HttpContent CreateRequestContent(string path) => path switch
    {
        "/api/egress/mcp/discover" => JsonContent.Create(new McpDiscoverRequest("demo-shop")),
        "/api/egress/mcp/call" => JsonContent.Create(new McpCallRequest(new("demo-shop", "get_order_status", "v1"), "{}", "low")),
        "/api/egress/providers/discovery" => JsonContent.Create(new EgressProviderDiscoveryRequest(
            LlmProviderKind.OpenAI,
            ApiKey: null,
            BaseUrl: null)),
        "/api/egress/providers/complete" => JsonContent.Create(new EgressProviderCompletionRequest(
            new LlmTurnRequest(
                AgentId: "authorization-test",
                Provider: LlmProviderKind.OpenAI,
                Model: "gpt-test",
                SystemPrompt: string.Empty,
                Messages: [new LlmMessage(LlmMessageRole.User, "hello")],
                Tools: [],
                MaxToolIterations: 1))),
        "/api/egress/web/fetch" => JsonContent.Create(new EgressWebFetchRequest(
            "ftp://invalid.example/resource",
            1024)),
        "/api/egress/search" => JsonContent.Create(new EgressWebSearchRequest(
            string.Empty,
            MaxResults: null,
            SearchDepth: null,
            IncludeAnswer: null)),
        _ => throw new ArgumentOutOfRangeException(nameof(path), path, "Unknown Egress endpoint.")
    };

    private sealed class EgressAuthorizationFactory(string environment = "Production", bool legacyEnabled = true, bool hasScope = true) : WebApplicationFactory<WebFetchService>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            var contentRoot = builder.GetSetting(WebHostDefaults.ContentRootKey)!;
            var policy = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(Path.Combine(contentRoot,
                "..", "..", "deployments", "common", "operations", "openparrot-policy.example.json"))).Build();
            foreach (var setting in policy.AsEnumerable().Where(item => item.Value is not null))
                builder.UseSetting(setting.Key, setting.Value);
            builder.UseSetting("OpenParrot:OpenApi:Enabled", "false");
            builder.UseSetting("OpenParrot:Security:InternalMesh:Enabled", "false");
            builder.UseSetting(
                "OpenParrot:Security:InternalMesh:ServiceName",
                OpenParrotServicePrincipals.Egress);
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", OpenParrotJwt.DefaultIssuer);
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", legacyEnabled.ToString());
            builder.UseSetting("OpenParrot:Security:InternalApiKey", InternalApiKey);
            builder.UseSetting(
                "OpenParrot:Security:InternalScopes",
                hasScope ? string.Join(',',
                    OpenParrotCapabilities.EgressProviderDiscover,
                    OpenParrotCapabilities.EgressProviderComplete,
                    OpenParrotCapabilities.EgressWebFetch,
                    OpenParrotCapabilities.EgressWebSearch) : OpenParrotSecurity.ScopeAuditWrite);
        }
    }

    private enum CallerKind
    {
        Anonymous,
        DirectUser,
        DelegatedUser,
        Service,
        LegacyInternalApiKey
    }

    private sealed record CallerCase(
        string Name,
        CallerKind Kind,
        string? ServiceName = null);
}
