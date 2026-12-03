using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using OpenParrot.Route.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class RouteEgressClientTests
{
    [Fact]
    public void PurposeSpecificClient_PreservesProviderBudget_WithExplicitFinalDeadline()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(
            new ConfigurationBuilder().AddInMemoryCollection().Build());
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment());
        OpenParrotInternalMeshTls.AddInternalHttpClient(services);
        services.AddRouteEgressHttpClient();

        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var internalClient = factory.CreateClient(OpenParrotSecurity.InternalClientName);
        using var egressClient = factory.CreateClient(RouteEgressClient.HttpClientName);

        Assert.Equal(TimeSpan.FromSeconds(100), internalClient.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(3660), egressClient.Timeout);
    }

    [Fact]
    public async Task InternalHttpBudget_CancelsAHangingDependency()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["OpenParrot:InternalHttpTimeoutSeconds"] = "1" }).Build());
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment());
        OpenParrotInternalMeshTls.AddInternalHttpClient(services).ConfigurePrimaryHttpMessageHandler(() => new HangingHandler());
        using var provider = services.BuildServiceProvider();
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(OpenParrotSecurity.InternalClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://dependency.invalid/healthz");
        request.Headers.Add(OpenParrotSecurity.ApiKeyHeader, "fixture-credential");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(3)));
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Unreachable");
        }
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "OpenParrot.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
