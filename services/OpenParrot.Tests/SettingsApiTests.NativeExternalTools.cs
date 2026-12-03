using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Settings.Data;
using OpenParrot.Settings.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed partial class SettingsApiTests
{
    [Fact]
    public async Task NativeReleaseLock_IgnoresEnableFlagAndMissingAssets_AndRemovesEndpoints()
    {
        await using var factory = new SettingsApiFactory(_connectionString, extraSettings: new Dictionary<string, string?>
        {
            ["OpenParrot:Tools:AllowSettingsExternalTools"] = "true",
            ["OpenParrot:Tools:SignedBundleRoot"] = "/missing/native-bundle",
            ["OpenParrot:Tools:PackageRoot"] = "/missing/native-packages",
            ["OpenParrot:Tools:SigningCertificatePath"] = "/missing/native-signer.crt"
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        using var scope = factory.Services.CreateScope();
        Assert.Null(scope.ServiceProvider.GetService<ToolPackageManager>());
        var db = scope.ServiceProvider.GetRequiredService<SettingsDbContext>();
        db.Tools.Add(new ToolEntity { Name = "legacy_native", DefinitionJson = JsonSerializer.Serialize(
            new ToolDefinition("legacy_native", "Legacy", null, "external", 1000), JsonOptions), UpdatedAt = DateTimeOffset.UtcNow });
        db.ExternalToolRuntimeConfigs.Add(new ExternalToolRuntimeConfigEntity
        {
            ToolName = "legacy_native", ValuesJson = "{\"region\":\"EU\"}",
            SecretValuesCiphertext = "preserved-opaque-ciphertext", UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        var tools = await client.GetFromJsonAsync<ToolRecord[]>("/api/settings/tools", JsonOptions);
        Assert.Contains(tools!, tool => tool.Name == "clock");
        Assert.DoesNotContain(tools!, tool => tool.Definition.IsExternal());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/settings/tools/legacy_native")).StatusCode);
        foreach (var path in new[] { "/tool-packages/uploads", "/tool-packages/installations", "/tool-signers",
            "/tool-signers/fingerprint/revoke", "/tools/legacy_native/configuration", "/tools/legacy_native/runtime-config",
            "/tools/legacy_native/dependencies", "/runtime/tools/execution-bundle" })
        {
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete })
            {
                using var response = await client.SendAsync(new HttpRequestMessage(method, "/api/settings" + path));
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }
        }
        var openapi = await client.GetStringAsync("/openapi/v1.json");
        Assert.DoesNotContain("/tool-packages", openapi);
        Assert.DoesNotContain("/tool-signers", openapi);
        Assert.DoesNotContain("/runtime/tools/execution-bundle", openapi);
        Assert.True(await db.Tools.AnyAsync(x => x.Name == "legacy_native"));
        Assert.Equal("preserved-opaque-ciphertext", (await db.ExternalToolRuntimeConfigs.SingleAsync()).SecretValuesCiphertext);
    }

    [Theory]
    [InlineData("ExternalTool")]
    [InlineData("externaltool")]
    [InlineData("3")]
    public async Task NativeSearchConfiguration_IsProjectedDisabledWithoutChangingStoredData(string savedProvider)
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SettingsDbContext>();
        db.WebSearchSettings.Add(new WebSearchSettingsEntity { Provider = savedProvider, ExternalToolName = "legacy_native", UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var admin = await store.GetWebSearchSettingsAsync(default);
        var runtime = await store.GetWebSearchRuntimeSettingsAsync(default);
        var connection = await store.GetWebSearchRuntimeConnectionAsync(default);
        Assert.Equal(WebSearchProviderKind.Disabled, admin.Provider);
        Assert.Equal(WebSearchProviderKind.Disabled, runtime.Provider);
        Assert.Equal(WebSearchProviderKind.Disabled, connection.Provider);
        Assert.Null(admin.ExternalToolName);
        Assert.Null(runtime.ExternalToolName);
        Assert.Null(connection.ExternalToolName);
        using var rejected = await client.PutAsJsonAsync("/api/settings/search", new { provider = "ExternalTool", externalToolName = "legacy_native" });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var stored = await db.WebSearchSettings.AsNoTracking().SingleAsync();
        Assert.Equal(savedProvider, stored.Provider);
        Assert.Equal("legacy_native", stored.ExternalToolName);
    }

    [Fact]
    public async Task UpdatingAgent_PreservesDormantToolReferencesWithoutGrantingExecution()
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var db = scope.ServiceProvider.GetRequiredService<SettingsDbContext>();
        var request = new AgentConfigurationUpsert(DisplayName: "Test", Description: "Test", Provider: LlmProviderKind.OpenAI,
            Model: "gpt-5.4-mini", ToolAllowlist: ["clock"]);
        await store.UpsertAgentAsync("native-preservation", request, default);
        var agent = await db.Agents.SingleAsync(x => x.AgentId == "native-preservation");
        agent.ToolAllowlistJson = "[\"clock\",\"legacy_native\"]";
        await db.SaveChangesAsync();
        await store.UpsertAgentAsync("native-preservation", request with { Description = "Changed" }, default);
        await db.Entry(agent).ReloadAsync();
        Assert.Contains("legacy_native", agent.ToolAllowlistJson);
        Assert.DoesNotContain(await store.ResolveAllowedToolsAsync(["*", "legacy_native"], default), t => t.Definition.IsExternal());
    }
}
