using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Pricing;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed partial class SettingsApiTests
{
    [Fact]
    public async Task ProviderPricingEndpoint_IsSessionOnly_ExposesOnlyStoredPricing_AndMatchesRuntime()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"openai/gpt-6-luna","pricing":{"prompt":"0.0000001","completion":"0.0000005"}}]}""",
                System.Text.Encoding.UTF8, "application/json")
        }));
        await using var factory = new SettingsApiFactory(_connectionString, new StubHttpClientFactory(new HttpClient(handler)));
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var saved = await admin.PutAsJsonAsync("/api/settings/providers/OpenRouter", new ProviderSettingsUpsert(
            ApiKey: "test-secret-must-not-be-returned", EnabledModels: ["openai/gpt-6-luna"],
            ModelPricing: [new("openai/gpt-6-luna", 0.1m, 0.5m)]), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var config = factory.Services.GetRequiredService<IConfiguration>();
        const string endpoint = "/api/settings/runtime/provider-pricing";

        foreach (var caller in new[] { OpenParrotServicePrincipals.Route, OpenParrotServicePrincipals.Connect, OpenParrotServicePrincipals.Egress })
        {
            using var denied = factory.CreateClient();
            denied.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                TestJwt.IssueInternalServiceToken(config, caller, OpenParrotCapabilities.ProviderPricingRead));
            Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync(endpoint)).StatusCode);
        }
        using var missingScope = factory.CreateClient();
        missingScope.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Session, OpenParrotCapabilities.MonitoringRuntimeRead));
        Assert.Equal(HttpStatusCode.Forbidden, (await missingScope.GetAsync(endpoint)).StatusCode);
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(endpoint)).StatusCode);
        using var external = factory.CreateClient();
        external.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        Assert.Equal(HttpStatusCode.Unauthorized, (await external.GetAsync(endpoint)).StatusCode);

        using var delegatedAdmin = factory.CreateClient();
        delegatedAdmin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            TestJwt.IssueDelegatedToken(config, "admin-1", UserRole.Admin, OpenParrotServicePrincipals.Connect,
                OpenParrotServicePrincipals.Settings, [OpenParrotCapabilities.ProviderPricingRead], ["user:admin-1"], "test-binding"));
        Assert.Equal(HttpStatusCode.Forbidden, (await delegatedAdmin.GetAsync(endpoint)).StatusCode);

        using var session = factory.CreateClient();
        session.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Session, OpenParrotCapabilities.ProviderPricingRead));
        var response = await session.GetAsync(endpoint);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var row = Assert.Single(json.RootElement.EnumerateArray());
        Assert.Equal(new[] { "currencyCode", "modelPricing", "provider", "updatedAt" }, row.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.DoesNotContain("test-secret-must-not-be-returned", row.GetRawText());
        var prices = (await response.Content.ReadFromJsonAsync<ProviderPricingSnapshot[]>(JsonOptions))!;
        var snapshot = Assert.Single(prices);
        Assert.Equal("OpenRouter", snapshot.Provider);
        Assert.NotNull(snapshot.UpdatedAt);
        Assert.Equal(0.1m, Assert.Single(snapshot.ModelPricing).InputPricePerMillionTokens);

        using var route = factory.CreateClient();
        route.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Route, OpenParrotCapabilities.ProviderRuntimeRead));
        var runtime = await route.GetFromJsonAsync<ProviderRuntimeSettingsRecord>("/api/settings/runtime/providers/OpenRouter", JsonOptions);
        Assert.Equal(snapshot.ModelPricing, runtime!.ModelPricing);
        Assert.Equal(0.205396m, ProviderRateCard.EstimateCost("OpenRouter", "openai/gpt-6-luna", 1_867_964, 37_200,
            modelPricing: runtime.ModelPricing));
    }
}
