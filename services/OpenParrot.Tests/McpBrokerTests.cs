using System.ComponentModel;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
using OpenParrot.Egress.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

public sealed class McpBrokerTests
{
    [Fact]
    public async Task Broker_UsesRealMcpDiscoveryAndCalls_RechecksApprovalAndDefinition()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddMcpServer().WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless).WithTools<DemoTools>();
        await using var app = builder.Build();
        app.MapMcp("/mcp");
        await app.StartAsync();
        var settings = new McpSettings();
        var outbound = new TestOutbound(() => app.GetTestClient());
        var broker = new McpBroker(settings, outbound, Config());
        var discovery = await broker.DiscoverAsync(new("demo-shop"), default);
        Assert.Null(discovery.Failure);
        var tool = Assert.Single(discovery.Tools);
        Assert.Equal("mcp_demo_shop_get_order_status", tool.ModelName);
        Assert.False(tool.Approved);
        var binding = new McpToolBinding("demo-shop", tool.Name, tool.Revision);
        var request = new McpCallRequest(binding, """{"order_id":"OP-1042"}""", "low");
        Assert.Equal(EgressFailureKind.Policy, (await broker.CallAsync(request, default)).Failure?.Kind);
        settings.Connection = settings.Connection with { Tools = [tool with { Approved = true, RiskLevel = "low" }] };
        var result = await broker.CallAsync(request, default);
        Assert.Null(result.Failure);
        Assert.False(result.IsError);
        Assert.Contains("shipped", result.ResultJson);
        Assert.True(outbound.AllowPrivate);

        var unknown = await broker.CallAsync(request with { ArgumentsJson = """{"order_id":"OP-9999"}""" }, default);
        Assert.Null(unknown.Failure);
        Assert.True(unknown.IsError);
        Assert.Contains("Order not found", unknown.ResultJson);

        settings.Connection = settings.Connection with { Enabled = false };
        Assert.Equal(EgressFailureKind.Policy, (await broker.CallAsync(request, default)).Failure?.Kind);
        settings.Connection = settings.Connection with { Enabled = true, Tools = [tool with { Approved = true, RiskLevel = "high" }] };
        Assert.Equal(EgressFailureKind.Policy, (await broker.CallAsync(request, default)).Failure?.Kind);
        settings.Connection = settings.Connection with { Tools = [tool with { Approved = true, RiskLevel = "low", Revision = "changed" }] };
        var changed = await broker.CallAsync(request with { Binding = binding with { Revision = "changed" } }, default);
        Assert.Equal(EgressFailureKind.Policy, changed.Failure?.Kind);
    }

    [Theory]
    [InlineData("http://demo-shop:8080/mcp-other")]
    [InlineData("http://127.0.0.1:8080/mcp")]
    [InlineData("https://user:password@example.com/mcp")]
    [InlineData("https://example.com/mcp?token=secret")]
    [InlineData("https://example.com/mcp#fragment")]
    public void EndpointPolicy_RejectsUnapprovedHttpAndEmbeddedCredentials(string url) =>
        Assert.Throws<McpPolicyException>(() => McpBroker.ValidateTarget(url, Config()));

    [Fact]
    public void PublicHttps_DoesNotPermitPrivateAddresses()
    {
        var target = McpBroker.ValidateTarget("https://example.com/mcp", Config());
        Assert.False(target.AllowPrivate);
    }

    [Theory]
    [InlineData(302, false)]
    [InlineData(200, true)]
    public async Task RedirectAndOversizedStreamingResponse_AreRejected(int statusCode, bool oversized)
    {
        var outbound = new TestOutbound(() => new HttpClient(new ResponseHandler(() =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)statusCode);
            response.Headers.Location = new Uri("http://169.254.169.254/");
            response.Content = new UnknownLengthContent(oversized ? new string(' ', 1024 * 1024 + 1) + "{}" : "");
            response.Content.Headers.ContentType = new("application/json");
            return response;
        })));
        var result = await new McpBroker(new McpSettings(), outbound, Config()).DiscoverAsync(new("demo-shop"), default);
        Assert.NotNull(result.Failure);
        Assert.Empty(result.Tools);
    }

    [Fact]
    public async Task UpstreamTimeout_IsBoundedAndReportedWithoutDetails()
    {
        var broker = new McpBroker(new McpSettings(), new TestOutbound(() => new HttpClient(new WaitingHandler())), Config());
        var result = await broker.DiscoverAsync(new("demo-shop"), default).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("mcp_timeout", result.Failure?.Code);
    }

    [Fact]
    public async Task CallerCancellation_IsPropagated()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var settings = new McpSettings();
        var broker = new McpBroker(settings, new TestOutbound(() => new HttpClient()), Config());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => broker.DiscoverAsync(new("demo-shop"), cancelled.Token));
    }

    internal static IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    { ["OpenParrot:Mcp:AllowedPrivateEndpoints:0"] = "http://demo-shop:8080/mcp" }).Build();

    public sealed class DemoTools
    {
        [McpServerTool(Name = "get_order_status", ReadOnly = true)]
        [Description("Read a fictional order.")]
        public string GetOrderStatus(string order_id) => order_id == "OP-1042" ? "shipped" : throw new McpException("Order not found.");
    }

    internal sealed class McpSettings : ISettingsRuntimeClient
    {
        public McpRuntimeConnection Connection { get; set; } = new("demo-shop", true, "streamableHttp", "http://demo-shop:8080/mcp", [], false);
        public Task<McpRuntimeConnection> GetMcpConnectionAsync(string id, CancellationToken ct)
        { ct.ThrowIfCancellationRequested(); return Task.FromResult(Connection); }
        public Task<ProviderRuntimeConnectionRecord> GetProviderConnectionAsync(LlmProviderKind provider, CancellationToken ct) => throw new NotSupportedException();
        public Task<WebSearchRuntimeConnectionRecord> GetSearchConnectionAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    internal sealed class TestOutbound(Func<HttpClient> create) : IOutboundHttpClientFactory
    {
        public bool AllowPrivate { get; private set; }
        public HttpClient Create(Uri target, bool allowSpecialAddresses, TimeSpan timeout, int? successfulBodyLimitBytes = null, bool useProviderCaBundle = false)
        { AllowPrivate = allowSpecialAddresses; return create(); }
    }
    private sealed class ResponseHandler(Func<HttpResponseMessage> response) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(response()); }

    private sealed class WaitingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return new(HttpStatusCode.OK); }
    }

    private sealed class UnknownLengthContent(string value) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(value)));
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(value));
    }
}
