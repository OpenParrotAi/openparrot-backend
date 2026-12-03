using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Settings.Services;
using OpenParrot.Settings.Data;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using Xunit;

namespace OpenParrot.Tests;

public sealed class SettingsEndpointPolicyInventoryTests
{
    [Fact]
    public async Task ProviderPricingEndpoint_DeclaresOnlySessionPricingAuthority()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddEndpointModules(typeof(SettingsStore).Assembly);
        builder.Services.AddSingleton<SettingsStore>(_ => null!);
        builder.Services.AddSingleton<ToolPackageManager>(_ => null!);
        builder.Services.AddSingleton(SignedToolBundle.DevelopmentEmpty);
        builder.Services.AddSingleton<UserErasureHandler>(_ => null!);
        builder.Services.AddSingleton<SettingsDbContext>(_ => null!);
        builder.Services.AddSingleton(new OpenParrotAuditOutboxPolicyOptions(1, 1, 1, 2, 2, 1, 300, 3600, 1000, 1000000));
        builder.Services.AddSingleton(TimeProvider.System);
        await using var app = builder.Build();
        app.MapEndpointModules();
        var endpoint = Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(x => x.Endpoints).OfType<RouteEndpoint>(),
            x => x.RoutePattern.RawText == "/api/settings/runtime/provider-pricing");
        var policy = Assert.Single(endpoint.Metadata.GetOrderedMetadata<OpenParrotExecutableAuthorizationPolicy>());
        Assert.Equal([OpenParrotServicePrincipals.Session], policy.AllowedInternalServices);
        Assert.Equal([OpenParrotCapabilities.ProviderPricingRead], policy.RequiredCapabilities);
        var declaration = Assert.Single(endpoint.Metadata.GetOrderedMetadata<OpenParrotDeclaredEndpointPolicy>());
        Assert.Equal(policy.RequiredCapabilities, declaration.RequiredCapabilities);
    }

    [Fact]
    public async Task McpEndpoints_DeclareAdminAndEgressAuthority()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddEndpointModules(typeof(SettingsStore).Assembly);
        builder.Services.AddSingleton<SettingsStore>(_ => null!);
        builder.Services.AddSingleton<ToolPackageManager>(_ => null!);
        builder.Services.AddSingleton(SignedToolBundle.DevelopmentEmpty);
        builder.Services.AddSingleton<UserErasureHandler>(_ => null!);
        builder.Services.AddSingleton<SettingsDbContext>(_ => null!);
        builder.Services.AddSingleton(new OpenParrotAuditOutboxPolicyOptions(1, 1, 1, 2, 2, 1, 300, 3600, 1000, 1000000));
        builder.Services.AddSingleton(TimeProvider.System);
        await using var app = builder.Build();
        app.MapEndpointModules();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(x => x.Endpoints).OfType<RouteEndpoint>()
            .Where(x => x.RoutePattern.RawText?.Contains("/mcp-servers/", StringComparison.Ordinal) == true).ToArray();
        Assert.Contains(endpoints, x => x.RoutePattern.RawText!.EndsWith("/discover", StringComparison.Ordinal));
        foreach (var endpoint in endpoints)
        {
            var policy = Assert.Single(endpoint.Metadata.GetOrderedMetadata<OpenParrotExecutableAuthorizationPolicy>());
            Assert.Single(endpoint.Metadata.GetOrderedMetadata<OpenParrotDeclaredEndpointPolicy>());
            if (endpoint.RoutePattern.RawText!.Contains("/runtime/", StringComparison.Ordinal))
            {
                Assert.Equal([OpenParrotServicePrincipals.Egress], policy.AllowedInternalServices);
                Assert.Equal([OpenParrotCapabilities.McpRuntimeUse], policy.RequiredCapabilities);
            }
            else Assert.Empty(policy.AllowedInternalServices);
        }
    }

    [Fact]
    public async Task EveryNonHealthSettingsEndpoint_HasOneConsistentExecutableResourcePolicy()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development",
            ApplicationName = typeof(SettingsStore).Assembly.GetName().Name
        });
        builder.Services.AddEndpointModules(typeof(SettingsStore).Assembly);
        // Endpoint materialization only needs the type registered so minimal
        // APIs infer it as a service; no handler is invoked in this inventory.
        builder.Services.AddSingleton<SettingsStore>(_ => null!);
        builder.Services.AddSingleton<ToolPackageManager>(_ => null!);
        builder.Services.AddSingleton(SignedToolBundle.DevelopmentEmpty);
        builder.Services.AddSingleton<UserErasureHandler>(_ => null!);
        builder.Services.AddSingleton<SettingsDbContext>(_ => null!);
        builder.Services.AddSingleton(new OpenParrotAuditOutboxPolicyOptions(1, 1, 1, 2, 2, 1, 300, 3600, 1000, 1000000));
        builder.Services.AddSingleton(TimeProvider.System);

        await using var app = builder.Build();
        app.MapEndpointModules();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/api/settings", StringComparison.Ordinal) == true)
            .Where(endpoint => endpoint.RoutePattern.RawText?.EndsWith("/health", StringComparison.Ordinal) != true)
            .ToArray();

        Assert.NotEmpty(endpoints);
        foreach (var (method, path, capability, services) in new[]
        {
            (HttpMethods.Get, "/api/settings/runtime/tools", OpenParrotCapabilities.ToolsRuntimeRead, new[] { OpenParrotServicePrincipals.Route }),
            (HttpMethods.Get, "/api/settings/runtime/agents/{agentId}/channels/telegram/summary", OpenParrotCapabilities.AgentRuntimeRead, new[] { OpenParrotServicePrincipals.Route }),
            (HttpMethods.Get, "/api/settings/runtime/agents/{agentId}/channels/telegram", OpenParrotCapabilities.TelegramRuntimeSend, new[] { OpenParrotServicePrincipals.Egress }),
            (HttpMethods.Get, "/api/settings/users/{userId}/vault", OpenParrotCapabilities.VaultRead, new[] { OpenParrotServicePrincipals.Route, OpenParrotServicePrincipals.Workspace }),
            (HttpMethods.Put, "/api/settings/users/{userId}/workspaces/{workspaceId}/staged", OpenParrotCapabilities.WorkspacesWrite, Array.Empty<string>()),
            (HttpMethods.Get, "/api/settings/users/{userId}/agents", OpenParrotCapabilities.AgentAssignmentsRead, new[] { OpenParrotServicePrincipals.Workspace }),
            (HttpMethods.Get, "/api/settings/runtime/agents/{agentId}/configuration", OpenParrotCapabilities.AgentRuntimeRead, new[] { OpenParrotServicePrincipals.Route }),
            (HttpMethods.Put, "/api/settings/runtime/agents/{agentId}/configuration", OpenParrotCapabilities.AgentRuntimeWrite, new[] { OpenParrotServicePrincipals.Route }),
            (HttpMethods.Get, "/api/settings/runtime/agents/{agentId}/instructions", OpenParrotCapabilities.AgentRuntimeRead, new[] { OpenParrotServicePrincipals.Route }),
            (HttpMethods.Put, "/api/settings/runtime/agents/{agentId}/instructions", OpenParrotCapabilities.AgentRuntimeWrite, new[] { OpenParrotServicePrincipals.Route }),
            (HttpMethods.Post, "/api/settings/runtime/users/{userId}/agents/{agentId}/skills", OpenParrotCapabilities.SkillsRuntimeWrite, new[] { OpenParrotServicePrincipals.Route }),
            (HttpMethods.Put, "/api/settings/runtime/users/{userId}/agents/{agentId}/skills/{name}", OpenParrotCapabilities.SkillsRuntimeWrite, new[] { OpenParrotServicePrincipals.Route }),
            (HttpMethods.Delete, "/api/settings/runtime/users/{userId}/agents/{agentId}/skills/{name}", OpenParrotCapabilities.SkillsRuntimeWrite, new[] { OpenParrotServicePrincipals.Route })
        })
        {
            var endpoint = Assert.Single(endpoints, endpoint =>
                endpoint.RoutePattern.RawText == path
                && endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(method, StringComparer.OrdinalIgnoreCase) == true);
            var policy = endpoint.Metadata.GetMetadata<OpenParrotExecutableAuthorizationPolicy>()!;
            Assert.Equal(capability, Assert.Single(policy.RequiredCapabilities));
            Assert.Equal(services, policy.AllowedInternalServices);
        }

        foreach (var endpoint in endpoints)
        {
            var policies = endpoint.Metadata.GetOrderedMetadata<OpenParrotExecutableAuthorizationPolicy>();
            Assert.True(policies.Count == 1, $"Missing or duplicated executable policy for {endpoint.RoutePattern.RawText}");
            var policy = Assert.Single(policies);
            var declaredPolicy = Assert.Single(endpoint.Metadata.GetOrderedMetadata<OpenParrotDeclaredEndpointPolicy>());
            Assert.StartsWith("settings-capability", policy.PolicyKind, StringComparison.Ordinal);
            if (endpoint.Metadata.GetMetadata<OpenParrotOperationMetadata>()?.Internal == true)
                Assert.Equal(OpenParrotEndpointPolicyKind.DelegatedUserOrInternalService, declaredPolicy.Kind);
            Assert.NotEmpty(policy.RequiredCapabilities);
            Assert.Equal(
                policy.RequiredCapabilities.Order(StringComparer.Ordinal),
                declaredPolicy.RequiredCapabilities.Order(StringComparer.Ordinal));
            Assert.DoesNotContain(OpenParrotSecurity.ScopeSettingsRead, policy.RequiredCapabilities, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(OpenParrotSecurity.ScopeSettingsWrite, policy.RequiredCapabilities, StringComparer.OrdinalIgnoreCase);
        }

        var personalVaultProvisioningEndpoint = Assert.Single(
            ((IEndpointRouteBuilder)app).DataSources
                .SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>(),
            endpoint => endpoint.RoutePattern.RawText == "/api/internal/users/{userId}/personal-vault"
                && endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(
                    HttpMethods.Put,
                    StringComparer.OrdinalIgnoreCase) == true);
        var provisioningPolicy = Assert.Single(
            personalVaultProvisioningEndpoint.Metadata.GetOrderedMetadata<OpenParrotExecutableAuthorizationPolicy>());
        Assert.Equal("scope", provisioningPolicy.PolicyKind);
        Assert.Equal(OpenParrotSecurity.ScopeSettingsWrite, Assert.Single(provisioningPolicy.RequiredCapabilities));

        var provisioningDeclaration = Assert.Single(
            personalVaultProvisioningEndpoint.Metadata.GetOrderedMetadata<OpenParrotDeclaredEndpointPolicy>());
        Assert.Equal(OpenParrotEndpointPolicyKind.NamedInternalService, provisioningDeclaration.Kind);
        Assert.Equal(
            [OpenParrotServicePrincipals.Identity],
            provisioningDeclaration.AllowedInternalServices);

        var provisioningMetadata = Assert.IsType<OpenParrotOperationMetadata>(
            personalVaultProvisioningEndpoint.Metadata.GetMetadata<OpenParrotOperationMetadata>());
        Assert.True(provisioningMetadata.Internal);
        Assert.Equal(
            [OpenParrotServicePrincipals.Identity],
            provisioningMetadata.AllowedInternalServices);
    }
}
