using System.Net;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace OpenParrot.Tests;

/// <summary>
/// Snapshot test for the OpenAPI artifacts under <c>docs/openapi/*.openapi.json</c>.
///
/// Each test:
///   1. Spins up the service in-process via <see cref="WebApplicationFactory{TEntryPoint}"/>
///      with <c>OpenParrot:OpenApi:Enabled=true</c>.
///   2. Fetches the live <c>/openapi/v1.json</c>.
///   3. Compares it (after stripping ephemeral fields) to the committed JSON.
///
/// Regenerate with <c>OPENPARROT_UPDATE_OPENAPI_SNAPSHOTS=1 dotnet test
/// services/OpenParrot.Tests/OpenParrot.Tests.csproj --filter OpenParrotOpenApiSnapshotTests</c>.
/// Run this test in CI to catch drift between the endpoints and the docs.
/// </summary>
[Collection("postgres")]
public sealed class OpenParrotOpenApiSnapshotTests(PostgresFixture postgres)
{
    private const string DocsRoot = "../../../../../docs/openapi";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    [Fact]
    public async Task Identity_OpenApiSnapshot_MatchesCommitted()
    {
        await using var factory = new IdentityFactory(await postgres.CreateDatabaseConnectionStringAsync("identity"));
        await AssertSnapshotAsync(factory, "OpenParrot.Identity", async c => await c.GetAsync("/openapi/v1.json"));
    }

    [Fact]
    public async Task Settings_OpenApiSnapshot_MatchesCommitted()
    {
        await using var factory = new SettingsFactory(await postgres.CreateDatabaseConnectionStringAsync("settings"));
        await AssertSnapshotAsync(factory, "OpenParrot.Settings", async c => await c.GetAsync("/openapi/v1.json"));
    }

    [Fact]
    public async Task Session_OpenApiSnapshot_MatchesCommitted()
    {
        await using var factory = new SessionFactory(await postgres.CreateDatabaseConnectionStringAsync("session"));
        await AssertSnapshotAsync(factory, "OpenParrot.Session", async c => await c.GetAsync("/openapi/v1.json"));
    }

    [Fact]
    public async Task Route_OpenApiSnapshot_MatchesCommitted()
    {
        await using var factory = new RouteFactory(await postgres.CreateDatabaseConnectionStringAsync("route"));
        await AssertSnapshotAsync(factory, "OpenParrot.Route", async c => await c.GetAsync("/openapi/v1.json"));
    }

    [Fact]
    public async Task Connect_OpenApiSnapshot_MatchesCommitted()
    {
        await using var factory = new ConnectFactory();
        await AssertSnapshotAsync(factory, "OpenParrot.Connect", async c => await c.GetAsync("/openapi/v1.json"));
    }

    [Fact]
    public async Task Egress_OpenApiSnapshot_MatchesCommitted()
    {
        await using var factory = new EgressFactory();
        await AssertSnapshotAsync(factory, "OpenParrot.Egress", async c => await c.GetAsync("/openapi/v1.json"));
    }

    [Fact]
    public async Task ToolRunner_DoesNotExposeOpenApi()
    {
        await using var factory = new ToolRunnerFactory();
        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("external_tools_disabled", error.Message);
    }

    // ---- Helpers -------------------------------------------------------

    private static async Task AssertSnapshotAsync<TEntry>(
        WebApplicationFactory<TEntry> factory,
        string serviceName,
        Func<HttpClient, Task<HttpResponseMessage>> fetch)
        where TEntry : class
    {
        using var client = factory.CreateClient();

        var response = await fetch(client);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var live = await response.Content.ReadFromJsonAsync<JsonObject>(JsonOptions);
        Assert.NotNull(live);

        // Strip ephemeral fields that vary between environments.
        Normalize(live!);

        var snapshotPath = Path.Combine(
            AppContext.BaseDirectory,
            DocsRoot,
            $"{serviceName}.openapi.json");
        if (string.Equals(Environment.GetEnvironmentVariable("OPENPARROT_UPDATE_OPENAPI_SNAPSHOTS"), "1", StringComparison.OrdinalIgnoreCase))
        {
            File.WriteAllText(snapshotPath, live!.ToJsonString(JsonOptions) + Environment.NewLine);
        }
        else
        {
            Assert.True(File.Exists(snapshotPath),
                $"Snapshot file not found: {snapshotPath}. Run OPENPARROT_UPDATE_OPENAPI_SNAPSHOTS=1 " +
                "dotnet test services/OpenParrot.Tests/OpenParrot.Tests.csproj --filter OpenParrotOpenApiSnapshotTests.");
        }

        var committed = JsonNode.Parse(File.ReadAllText(snapshotPath))!.AsObject();
        Normalize(committed);

        Assert.Equal(committed.ToJsonString(JsonOptions), live!.ToJsonString(JsonOptions));
    }

    /// <summary>
    /// Remove fields that vary between runs (server URLs in `servers`,
    /// timestamps, etc.) so the snapshot comparison is stable.
    /// </summary>
    private static void Normalize(JsonObject root)
    {
        if (root["servers"] is JsonArray servers)
        {
            root["servers"] = new JsonArray();
        }
    }

    // ---- Per-service factories ----------------------------------------

    private sealed class IdentityFactory(string connectionString) : WebApplicationFactory<OpenParrot.Identity.Data.IdentityDbContext>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("OpenParrot:OpenApi:Enabled", "true");
            builder.UseSetting("OpenParrot:IdentityConnectionString", connectionString);
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            builder.UseSetting("OpenParrot:Security:InternalScopes",
                $"{OpenParrot.Shared.Security.OpenParrotSecurity.ScopeIdentityRead},{OpenParrot.Shared.Security.OpenParrotSecurity.ScopeIdentityWrite}");
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", "openparrot.identity");
            builder.UseSetting("OpenParrot:Identity:Bootstrap:AdminEmail", "admin@openparrot.local");
            builder.UseSetting("OpenParrot:Identity:Bootstrap:AdminPassword", "changeme-on-first-login");
            builder.UseSetting("OpenParrot:Identity:Bootstrap:AdminDisplayName", "Administrator");
        }
    }

    private sealed class SettingsFactory(string connectionString) : WebApplicationFactory<OpenParrot.Settings.Data.SettingsDbContext>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("OpenParrot:OpenApi:Enabled", "true");
            builder.UseSetting("OpenParrot:SettingsConnectionString", connectionString);
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            builder.UseSetting("OpenParrot:Security:ClientApiKey", "unit-test-client-api-key-7f9d2b4c8a6e1f35");
            builder.UseSetting("OpenParrot:Security:ClientApiKeyEnabled", "true");
            builder.UseSetting("OpenParrot:Security:ClientUserId", "integration-user");
            builder.UseSetting("OpenParrot:Security:ClientAllowedAgentIds", "jarvis,agent-1,shared-helper,alice-agent,bob-agent");
            TestJwtKeys.Configure(builder);
        }
    }

    private sealed class SessionFactory(string connectionString) : WebApplicationFactory<OpenParrot.Session.Data.SessionDbContext>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("OpenParrot:OpenApi:Enabled", "true");
            builder.UseSetting("OpenParrot:SessionConnectionString", connectionString);
            TestJwtKeys.Configure(builder);
        }
    }

    private sealed class RouteFactory(string connectionString) : WebApplicationFactory<OpenParrot.Route.Data.RouteDbContext>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("OpenParrot:OpenApi:Enabled", "true");
            builder.UseSetting("OpenParrot:RouteConnectionString", connectionString);
            TestJwtKeys.Configure(builder);
        }
    }

    private sealed class ConnectFactory : WebApplicationFactory<OpenParrot.Connect.ConnectEntryPoint>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("OpenParrot:OpenApi:Enabled", "true");
            builder.UseSetting("OpenParrot:Security:ClientApiKey", "unit-test-client-api-key-7f9d2b4c8a6e1f35");
            builder.UseSetting("OpenParrot:Security:ClientApiKeyEnabled", "true");
            builder.UseSetting("OpenParrot:Security:ClientUserId", "integration-user");
            builder.UseSetting("OpenParrot:Security:ClientAllowedAgentIds", "jarvis,agent-1,shared-helper,alice-agent,bob-agent");
            builder.UseSetting("OpenParrot:IdentityBaseUrl", "http://127.0.0.1:5095");
            builder.UseSetting("OpenParrot:SessionBaseUrl", "http://127.0.0.1:5093");
            builder.UseSetting("OpenParrot:SettingsBaseUrl", "http://127.0.0.1:5094");
            TestJwtKeys.Configure(builder);
        }
    }

    private sealed class EgressFactory : WebApplicationFactory<OpenParrot.Egress.Services.WebFetchService>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            ConfigureInternalBroker(builder, OpenParrot.Shared.Security.OpenParrotServicePrincipals.Egress);
        }
    }

    private sealed class ToolRunnerFactory : WebApplicationFactory<OpenParrot.ToolRunner.ToolRunnerExecutionCoordinator>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            ConfigureInternalBroker(builder, OpenParrot.Shared.Security.OpenParrotServicePrincipals.ToolRunner);
            builder.UseSetting("OpenParrot:ToolRunner:Role", "controller");
        }
    }

    private static void ConfigureInternalBroker(IWebHostBuilder builder, string serviceName)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("OpenParrot:OpenApi:Enabled", "true");
        builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
        builder.UseSetting("OpenParrot:Security:InternalMesh:Enabled", "false");
        builder.UseSetting("OpenParrot:Security:InternalMesh:ServiceName", serviceName);
        TestJwtKeys.Configure(builder);
        builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", "openparrotai.identity");
    }
}
