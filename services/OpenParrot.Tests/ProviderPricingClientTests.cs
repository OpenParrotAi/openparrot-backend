using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Session.Services;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ProviderPricingClientTests
{
    [Theory]
    [InlineData("http")]
    [InlineData("json")]
    [InlineData("timeout")]
    [InlineData("auth")]
    public async Task UnavailableOrInvalidPricing_ReturnsEmptySnapshot(string failure)
    {
        using var http = new HttpClient(new FailingHandler(failure));
        var client = new ProviderPricingClient(new Factory(http), new ConfigurationBuilder().Build(), NullLogger<ProviderPricingClient>.Instance);
        Assert.Empty(await client.GetAsync(default));
    }

    [Fact]
    public async Task CallerCancellation_IsPropagated()
    {
        using var http = new HttpClient(new FailingHandler("timeout"));
        var client = new ProviderPricingClient(new Factory(http), new ConfigurationBuilder().Build(), NullLogger<ProviderPricingClient>.Instance);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync(cancellation.Token));
    }

    private sealed class Factory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class FailingHandler(string failure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => failure switch
        {
            "timeout" => throw new TaskCanceledException(),
            "auth" => throw new InvalidOperationException("Service credentials unavailable"),
            "http" => throw new HttpRequestException(),
            _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") })
        };
    }
}
