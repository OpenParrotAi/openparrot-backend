using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OpenParrot.Connect.Services;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ClientCompatibilityTests
{
    [Theory]
    [InlineData(null, null, "legacy")]
    [InlineData("0.9.0", "2", "compatible")]
    [InlineData("2.1.0", "2", "compatible")]
    [InlineData("2.5.0", "1,2", "compatible")]
    [InlineData("2.5.0+desktop.1", "2", "compatible")]
    [InlineData("0.8.9", "1", "incompatible")]
    [InlineData("0.9.0-rc.10", "1", "incompatible")]
    [InlineData("3.0.0", "1", "incompatible")]
    [InlineData("0.9.0", null, "invalid")]
    [InlineData("0.9.0", "1,,2", "invalid")]
    [InlineData("2.01.0", "1", "invalid")]
    [InlineData("not-semver", "1", "invalid")]
    public void Evaluate_AppliesThePublishedContract(string? version, string? contracts, string expected)
    {
        Assert.Equal(expected, ClientCompatibility.Evaluate(version, contracts).State);
    }

    [Fact]
    public async Task CompatibilityEndpoint_IsPublicAndReportsRunningRequirements()
    {
        await using var factory = new CompatibilityFactory();
        using var response = await factory.CreateClient().GetAsync("/api/client-compatibility");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, body.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(ClientCompatibility.BackendVersion, body.GetProperty("backendVersion").GetString());
        Assert.Equal(2, body.GetProperty("apiContract").GetInt32());
        Assert.Equal("0.9.0", body.GetProperty("minimumAppVersion").GetString());
    }

    [Fact]
    public async Task Middleware_RejectsKnownIncompatibilityBeforeEndpointExecution()
    {
        await using var factory = new CompatibilityFactory();
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/agents");
        request.Headers.Add(ClientCompatibility.AppVersionHeader, "0.8.9");
        request.Headers.Add(ClientCompatibility.ApiContractsHeader, "2");

        using var response = await factory.CreateClient().SendAsync(request);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("client_incompatible", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Middleware_RejectsIncompleteHeadersButAllowsLegacyClientsToReachAuthorization()
    {
        await using var factory = new CompatibilityFactory();
        var invalid = new HttpRequestMessage(HttpMethod.Get, "/api/agents");
        invalid.Headers.Add(ClientCompatibility.AppVersionHeader, "0.9.0");

        using var invalidResponse = await factory.CreateClient().SendAsync(invalid);
        using var legacyResponse = await factory.CreateClient().GetAsync("/api/agents");

        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, legacyResponse.StatusCode);
    }

    [Fact]
    public async Task Logout_RemainsAvailableForAnIncompatibleClient()
    {
        await using var factory = new CompatibilityFactory();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout")
        {
            Content = JsonContent.Create(new { refreshToken = "expired-token" }),
        };
        request.Headers.Add(ClientCompatibility.AppVersionHeader, "1.0.0");
        request.Headers.Add(ClientCompatibility.ApiContractsHeader, "99");

        using var response = await factory.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private sealed class CompatibilityFactory : WebApplicationFactory<OpenParrot.Connect.ConnectEntryPoint>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            TestJwtKeys.Configure(builder);
            builder.ConfigureTestServices(services =>
            {
                TestAccessTokenLiveState.Add(services);
                services.RemoveAll<IHostedService>();
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory());
            });
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new NoContentHandler(), disposeHandler: true);
    }

    private sealed class NoContentHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
    }
}
