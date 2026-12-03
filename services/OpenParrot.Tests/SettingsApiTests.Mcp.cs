using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Settings.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed partial class SettingsApiTests
{
    [Fact]
    public async Task McpTools_DiscoveryApprovalChangedRevisionAndRevocation_Work()
    {
        var discovered = new McpToolRecord("get_order_status", "mcp_demo_shop_get_order_status", "Read order status",
            """{"type":"object","properties":{"order_id":{"type":"string"}},"required":["order_id"]}""", "revision-1");
        var clientFactory = new McpDiscoveryFactory(() => new([discovered]));
        await using var factory = new SettingsApiFactory(_connectionString, clientFactory);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var server = new McpServerUpsert("Demo Shop", "Fictional orders", true, "streamableHttp", Url: "http://demo-shop:8080/mcp");
        (await client.PutAsJsonAsync("/api/settings/mcp-servers/demo-shop", server)).EnsureSuccessStatusCode();
        var discoveryResponse = await client.PostAsJsonAsync("/api/settings/mcp-servers/demo-shop/discover", new { });
        discoveryResponse.EnsureSuccessStatusCode();
        var tools = await discoveryResponse.Content.ReadFromJsonAsync<McpToolRecord[]>();
        Assert.False(Assert.Single(tools!).Approved);
        Assert.DoesNotContain((await client.GetFromJsonAsync<ToolRecord[]>("/api/settings/tools", JsonOptions))!, x => x.Source == "mcp");

        var approval = new McpToolApproval(discovered.Name, discovered.Revision, true, "low");
        (await client.PutAsJsonAsync("/api/settings/mcp-servers/demo-shop/tools/approval", approval)).EnsureSuccessStatusCode();
        var registered = Assert.Single((await client.GetFromJsonAsync<ToolRecord[]>("/api/settings/tools", JsonOptions))!, x => x.Source == "mcp");
        Assert.Equal("mcp", registered.Definition.ExecutionKind);
        Assert.Equal("revision-1", registered.Definition.Mcp?.Revision);

        (await client.PostAsJsonAsync("/api/settings/mcp-servers/demo-shop/discover", new { })).EnsureSuccessStatusCode();
        Assert.True(Assert.Single((await client.GetFromJsonAsync<McpToolRecord[]>("/api/settings/mcp-servers/demo-shop/tools"))!).Approved);
        discovered = discovered with { Revision = "revision-2", Description = "Changed definition" };
        (await client.PostAsJsonAsync("/api/settings/mcp-servers/demo-shop/discover", new { })).EnsureSuccessStatusCode();
        Assert.False(Assert.Single((await client.GetFromJsonAsync<McpToolRecord[]>("/api/settings/mcp-servers/demo-shop/tools"))!).Approved);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/settings/mcp-servers/demo-shop/tools/approval", approval)).StatusCode);
        approval = approval with { Revision = "revision-2" };
        (await client.PutAsJsonAsync("/api/settings/mcp-servers/demo-shop/tools/approval", approval)).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync("/api/settings/mcp-servers/demo-shop/tools/approval", approval with { Approved = false })).EnsureSuccessStatusCode();
        Assert.DoesNotContain((await client.GetFromJsonAsync<ToolRecord[]>("/api/settings/tools", JsonOptions))!, x => x.Source == "mcp");
        (await client.PutAsJsonAsync("/api/settings/mcp-servers/demo-shop/tools/approval", approval)).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync("/api/settings/mcp-servers/demo-shop", server with { Enabled = false })).EnsureSuccessStatusCode();
        Assert.DoesNotContain((await client.GetFromJsonAsync<ToolRecord[]>("/api/settings/tools", JsonOptions))!, x => x.Source == "mcp");
        (await client.PutAsJsonAsync("/api/settings/mcp-servers/demo-shop", server with { Url = "https://other.example/mcp" })).EnsureSuccessStatusCode();
        Assert.Empty((await client.GetFromJsonAsync<McpToolRecord[]>("/api/settings/mcp-servers/demo-shop/tools"))!);
        (await client.DeleteAsync("/api/settings/mcp-servers/demo-shop")).EnsureSuccessStatusCode();
        using var scope = factory.Services.CreateScope();
        Assert.Null(await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetMcpRuntimeConnectionAsync("demo-shop", default));
    }

    private sealed class McpDiscoveryFactory(Func<McpDiscoverResponse> result) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new RecordingHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result(), options: JsonOptions) })));
    }
}
