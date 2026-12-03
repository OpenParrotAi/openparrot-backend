using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenParrot.Settings.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed partial class SettingsApiTests
{
    [Theory]
    [InlineData(UserRole.User)]
    [InlineData(UserRole.Admin)]
    public async Task Localization_IsOwned_InitializesOnce_AndRejectsUnknownValues(UserRole role)
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        using var client = factory.CreateClient();
        var config = factory.Services.GetRequiredService<IConfiguration>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            TestJwt.IssueDelegatedToken(config, "alice", role, OpenParrotServicePrincipals.Connect,
                OpenParrotServicePrincipals.Settings, [OpenParrotCapabilities.UserProfileRead, OpenParrotCapabilities.UserProfileWrite], ["user:alice"], "test-binding"));
        const string path = "/api/settings/users/alice/localization";
        var preferences = new LocalizationPreferences("en", "DD.MM.YYYY", "de-DE", "h23", "Europe/Berlin");
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(path, preferences)).StatusCode);
        Assert.Equal(preferences, await client.GetFromJsonAsync<LocalizationPreferences>(path));
        var initialize = await client.PutAsJsonAsync(path + "?initializeOnly=true", preferences with { Language = "de" });
        Assert.Equal(preferences, await initialize.Content.ReadFromJsonAsync<LocalizationPreferences>());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path, preferences with { Language = "fr" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/settings/users/bob/localization")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/settings/users/bob/localization", preferences)).StatusCode);
    }

    [Fact]
    public async Task Localization_LegacyDevelopmentBridge_ReadsSavesAndInitializesOnlyOnce()
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        const string path = "/api/settings/users/alice/localization";
        var preferences = new LocalizationPreferences("en", "DD.MM.YYYY", "de-DE", "h23", "Europe/Berlin");

        Assert.Null(await client.GetFromJsonAsync<LocalizationPreferences>(path));
        using var initialized = await client.PutAsJsonAsync(path + "?initializeOnly=true", preferences);
        Assert.Equal(HttpStatusCode.OK, initialized.StatusCode);
        Assert.Equal(preferences, await initialized.Content.ReadFromJsonAsync<LocalizationPreferences>());
        using var repeated = await client.PutAsJsonAsync(path + "?initializeOnly=true", preferences with { Language = "de" });
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(preferences, await repeated.Content.ReadFromJsonAsync<LocalizationPreferences>());
        var updated = preferences with { Language = "de" };
        using var saved = await client.PutAsJsonAsync(path, updated);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(updated, await client.GetFromJsonAsync<LocalizationPreferences>(path));
        Assert.Null(await client.GetFromJsonAsync<LocalizationPreferences>("/api/settings/users/bob/localization"));
    }

    [Theory]
    [InlineData("Development", false, true, "wrong-internal-api-key-6c8a1e4f9b2d7530", HttpStatusCode.Unauthorized)]
    [InlineData("Development", false, true, null, HttpStatusCode.Unauthorized)]
    [InlineData("Development", false, false, "unit-test-internal-api-key-6c8a1e4f9b2d7530", HttpStatusCode.Unauthorized)]
    [InlineData("Development", true, true, "unit-test-internal-api-key-6c8a1e4f9b2d7530", HttpStatusCode.Unauthorized)]
    [InlineData("Staging", false, true, "unit-test-internal-api-key-6c8a1e4f9b2d7530", HttpStatusCode.Forbidden)]
    [InlineData("Production", false, true, "unit-test-internal-api-key-6c8a1e4f9b2d7530", HttpStatusCode.Forbidden)]
    public async Task Localization_LegacyBridge_RejectsInvalidCredentialsAndUnsupportedModes(
        string environmentName, bool meshEnabled, bool legacyEnabled, string? apiKey, HttpStatusCode expected)
    {
        await using var factory = new SettingsApiFactory(_connectionString, extraSettings: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:AllowLegacyInternalApiKey"] = legacyEnabled.ToString()
        });
        await using var authorizationFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IHostEnvironment>(
                new LocalizationAuthorizationHostEnvironment { EnvironmentName = environmentName })));
        using var client = authorizationFactory.CreateClient();
        // Enable mesh authorization after startup to avoid unrelated Kestrel certificate setup in TestServer.
        authorizationFactory.Services.GetRequiredService<IConfiguration>()["OpenParrot:Security:InternalMesh:Enabled"] = meshEnabled.ToString();
        if (apiKey is not null) client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, apiKey);

        const string path = "/api/settings/users/alice/localization";
        var preferences = new LocalizationPreferences("en", "DD.MM.YYYY", "de-DE", "h23", "Europe/Berlin");
        using var read = await client.GetAsync(path);
        using var save = await client.PutAsJsonAsync(path, preferences);
        Assert.Equal(expected, read.StatusCode);
        Assert.Equal(expected, save.StatusCode);
        await using var scope = authorizationFactory.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<SettingsDbContext>().UserLocalizations.ToListAsync());
    }

    [Theory]
    [InlineData(OpenParrotCapabilities.UserProfileRead, HttpStatusCode.OK, HttpStatusCode.Forbidden)]
    [InlineData(OpenParrotCapabilities.UserProfileWrite, HttpStatusCode.Forbidden, HttpStatusCode.OK)]
    [InlineData(OpenParrotCapabilities.AgentsRead, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    public async Task Localization_LegacyBridge_RequiresTheOperationCapability(
        string scopes, HttpStatusCode readStatus, HttpStatusCode writeStatus)
    {
        await using var factory = new SettingsApiFactory(_connectionString, extraSettings: new Dictionary<string, string?>
        {
            ["OpenParrot:Security:InternalScopes"] = scopes
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        const string path = "/api/settings/users/alice/localization";
        using var read = await client.GetAsync(path);
        using var save = await client.PutAsJsonAsync(path,
            new LocalizationPreferences("en", "DD.MM.YYYY", "de-DE", "h23", "Europe/Berlin"));
        Assert.Equal(readStatus, read.StatusCode);
        Assert.Equal(writeStatus, save.StatusCode);
    }

    [Theory]
    [InlineData(OpenParrotServicePrincipals.Connect)]
    [InlineData(OpenParrotServicePrincipals.Route)]
    public async Task Localization_RejectsNamedServicesEvenWithProfileCapabilities(string service)
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        using var client = factory.CreateClient();
        var config = factory.Services.GetRequiredService<IConfiguration>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            TestJwt.IssueInternalServiceToken(config, service,
                OpenParrotCapabilities.UserProfileRead + "," + OpenParrotCapabilities.UserProfileWrite));
        const string path = "/api/settings/users/alice/localization";
        using var read = await client.GetAsync(path);
        using var save = await client.PutAsJsonAsync(path,
            new LocalizationPreferences("en", "DD.MM.YYYY", "de-DE", "h23", "Europe/Berlin"));
        Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, save.StatusCode);
    }

    private sealed class LocalizationAuthorizationHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "OpenParrot.Settings";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; }
            = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    [Fact]
    public async Task BillingCurrency_RequiresConfirmation_PreservesAmounts_AndCannotBeUnlocked()
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SettingsDbContext>();
            db.ProviderSettings.Add(new ProviderSettingsEntity { Provider = "OpenAI", CurrencyCode = "USD", ModelPricingJson = """[{"model":"gpt-4o","inputPricePerMillionTokens":2,"outputPricePerMillionTokens":8,"currencyCode":"USD"}]""" });
            await db.SaveChangesAsync();
        }
        const string path = "/api/settings/billing-currency";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path, new BillingCurrencyChange("EUR", false))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path, new BillingCurrencyChange("GBP", true))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(path, new BillingCurrencyChange("EUR", true))).StatusCode);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SettingsDbContext>();
            var provider = await db.ProviderSettings.SingleAsync();
            Assert.Equal("EUR", provider.CurrencyCode);
            Assert.Contains("\"inputPricePerMillionTokens\":2", provider.ModelPricingJson);
            Assert.Contains("\"outputPricePerMillionTokens\":8", provider.ModelPricingJson);
        }
        var locked = await client.PostAsync("/api/settings/runtime/billing-currency/lock", null);
        Assert.Equal(HttpStatusCode.OK, locked.StatusCode);
        Assert.Equal(new BillingCurrency("EUR", true), await locked.Content.ReadFromJsonAsync<BillingCurrency>());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path, new BillingCurrencyChange("USD", true))).StatusCode);
        await client.DeleteAsync("/api/settings/providers/OpenAI");
        Assert.Equal(new BillingCurrency("EUR", true), await client.GetFromJsonAsync<BillingCurrency>(path));
    }
    [Fact]
    public async Task CurrencyChangeAndFirstUsage_AreSerialized_AndStalePricesAreRejected()
    {
        await using var factory = new SettingsApiFactory(_connectionString);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync("/api/settings/runtime/billing-currency/lock?currencyCode=EUR", null)).StatusCode);
        Assert.False((await client.GetFromJsonAsync<BillingCurrency>("/api/settings/billing-currency"))!.Locked);
        var change = client.PutAsJsonAsync("/api/settings/billing-currency", new BillingCurrencyChange("EUR", true));
        var firstUsage = client.PostAsync("/api/settings/runtime/billing-currency/lock", null);
        await Task.WhenAll(change, firstUsage);
        var lockResponse = await firstUsage;
        var changeResponse = await change;
        var locked = await lockResponse.Content.ReadFromJsonAsync<BillingCurrency>();
        Assert.True(locked!.Locked);
        Assert.Equal(locked, await client.GetFromJsonAsync<BillingCurrency>("/api/settings/billing-currency"));
        Assert.Equal(locked.CurrencyCode == "EUR" ? HttpStatusCode.OK : HttpStatusCode.Conflict, changeResponse.StatusCode);
        var stale = new ProviderSettingsUpsert() { CurrencyCode = locked.CurrencyCode == "EUR" ? "USD" : "EUR" };
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync("/api/settings/providers/OpenAI", stale, JsonOptions)).StatusCode);
    }

    [Fact]
    public async Task MismatchingImports_AreVisibleForReview_AndPreserveManualEuroPrices()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"openai/gpt-6-luna","pricing":{"prompt":"0.0000001","completion":"0.0000005"}}]}""", System.Text.Encoding.UTF8, "application/json")
        }));
        await using var factory = new SettingsApiFactory(_connectionString, new StubHttpClientFactory(new HttpClient(handler)));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        (await client.PutAsJsonAsync("/api/settings/billing-currency", new BillingCurrencyChange("EUR", true))).EnsureSuccessStatusCode();
        var saved = await client.PutAsJsonAsync("/api/settings/providers/OpenRouter", new ProviderSettingsUpsert(ApiKey: "test-key", EnabledModels: ["openai/gpt-6-luna"],
            ModelPricing: [new("openai/gpt-6-luna", 2.123456m, 8m) { CurrencyCode = "EUR", PriceSource = "manual" }]) { CurrencyCode = "EUR" }, JsonOptions);
        saved.EnsureSuccessStatusCode();
        var refreshed = await client.PostAsync("/api/settings/providers/OpenRouter/refresh-models", null);
        refreshed.EnsureSuccessStatusCode();
        var record = (await refreshed.Content.ReadFromJsonAsync<ProviderSettingsRecord>(JsonOptions))!;
        Assert.Equal("EUR", record.CurrencyCode);
        Assert.Equal(2.123456m, Assert.Single(record.ModelPricing).InputPricePerMillionTokens);
        var imported = Assert.Single(record.ImportedModelPricing);
        Assert.Equal("USD", imported.CurrencyCode);
        Assert.Equal("provider", imported.PriceSource);
        Assert.Equal(0.1m, imported.InputPricePerMillionTokens);
        var unconfigured = await client.GetFromJsonAsync<ProviderSettingsRecord>("/api/settings/providers/Claude", JsonOptions);
        Assert.Equal("EUR", unconfigured!.CurrencyCode);
    }

}
