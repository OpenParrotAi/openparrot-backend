using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Swagger;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ChatActivityOpenApiTests
{
    [Fact]
    public async Task SessionActivity_UsesTheCommittedStatusContractWithoutStartingPostgres()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddOpenParrotSwagger("OpenParrot.Session");
        builder.Services.AddScoped<SessionStore>();
        builder.Services.AddScoped<StatisticsService>();
        var module = typeof(SessionStore).Assembly.GetType("OpenParrot.Session.Services.Endpoints.ChatSessionEndpointModule", throwOnError: true)!;
        builder.Services.AddTransient(typeof(IEndpointModule), module);

        await using var app = builder.Build();
        app.UseSwagger(options => options.RouteTemplate = "openapi/{documentName}.json");
        app.MapEndpointModules();
        await app.StartAsync();
        using var response = await app.GetTestClient().GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var live = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var snapshotPath = Path.Combine(AppContext.BaseDirectory, "../../../../../docs/openapi/OpenParrot.Session.openapi.json");
        var snapshot = JsonNode.Parse(File.ReadAllText(snapshotPath))!;
        const string path = "/api/agents/{agentId}/chat-sessions/{chatSessionId}/activity";
        // The minimal in-process host is named testhost; production tags use the Session service name.
        live["paths"]![path]!["get"]!["tags"] = new JsonArray("OpenParrot.Session");
        Assert.True(JsonNode.DeepEquals(snapshot["paths"]![path], live["paths"]![path]));
        Assert.True(JsonNode.DeepEquals(snapshot["components"]!["schemas"]!["ChatActivityStatus"],
            live["components"]!["schemas"]!["ChatActivityStatus"]));
    }
}
