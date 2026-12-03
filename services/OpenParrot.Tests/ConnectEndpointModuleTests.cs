using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ConnectEndpointModuleTests
{
    [Fact]
    public void AddEndpointModules_RegistersNothing_WhenNoModulesExist()
    {
        // Regression test for A.1: the discovery contract. With no
        // IEndpointModule implementations shipped yet, the discovery must
        // produce an empty sequence without throwing.
        var services = new ServiceCollection();
        services.AddEndpointModules(typeof(IEndpointModule).Assembly);

        var sp = services.BuildServiceProvider();
        var modules = sp.GetServices<IEndpointModule>().ToArray();

        Assert.Empty(modules);
    }

    [Fact]
    public async Task MapEndpointModules_CallsEveryDiscoveredModule()
    {
        // The sentinel is registered by type so it sits inside the test
        // assembly, not the production assembly. The discovery iterates
        // the caller's assembly at runtime, so we register this
        // sentinel explicitly via DI to prove the MapEndpointModules
        // loop works end-to-end.
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        var modules = new List<string>();
        var sentinel = new SentinelModule(() => modules.Add("sentinel"));
        builder.Services.AddSingleton<IEndpointModule>(sentinel);

        var app = builder.Build();
        app.MapEndpointModules();
        await app.StartAsync();

        Assert.Equal(new[] { "sentinel" }, modules);

        await app.StopAsync();
    }

    [Fact]
    public async Task RequireScope_ShortCircuits_ForgedBearerToken()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();

        var app = builder.Build();
        app.MapGet("/probe", () => Results.Ok("ok"))
            .RequireScope(OpenParrotSecurity.ScopeAgentsRead);

        await app.StartAsync();

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-jwt");

        var response = await client.GetAsync("/probe");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        await app.StopAsync();
    }

    [Fact]
    public async Task RequireScope_ShortCircuits_InsufficientApiKeyScope()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["OpenParrot:Security:ClientApiKeyEnabled"] = "true";
        builder.Configuration["OpenParrot:Security:ClientApiKey"] = "unit-test-client-api-key-7f9d2b4c8a6e1f35";
        builder.Configuration["OpenParrot:Security:ClientUserId"] = "integration-user";
        builder.Configuration["OpenParrot:Security:ClientAllowedAgentIds"] = "agent-1";
        builder.Configuration["OpenParrot:Security:ClientScopes"] = OpenParrotSecurity.ScopeMessagesWrite;
        builder.Services.AddRouting();

        var app = builder.Build();
        app.MapPost("/probe", () => Results.Ok("ok"))
            .RequireScope(OpenParrotSecurity.ScopeAuditWrite);

        await app.StartAsync();

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, OpenParrotSecurity.ClientApiKey(app.Configuration));

        var response = await client.PostAsync("/probe", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        await app.StopAsync();
    }

    private sealed class SentinelModule(Action onMap) : IEndpointModule
    {
        public void MapEndpoints(IEndpointRouteBuilder routes) => onMap();
    }
}
