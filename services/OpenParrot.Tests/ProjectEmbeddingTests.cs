using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using OpenParrot.Egress.Llm;
using OpenParrot.Egress.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ProjectEmbeddingTests
{
    [Theory]
    [InlineData(LlmProviderKind.LMStudio, "/v1/embeddings")]
    [InlineData(LlmProviderKind.Ollama, "/api/embed")]
    public async Task UsesApprovedLocalAdapterAndSeparatePrefixes(LlmProviderKind provider, string suffix)
    {
        var harness = new Harness(provider);
        var service = harness.Create();
        var result = await service.EmbedAsync(new(["Kosten", "costs"]), default);
        Assert.Equal("generation-one", result.Generation);
        Assert.Equal(2, result.Vectors.Count);
        Assert.EndsWith(suffix, harness.Target);
        using var body = JsonDocument.Parse(harness.Body!);
        Assert.False(body.RootElement.GetProperty("truncate").GetBoolean());
        Assert.Equal("document: Kosten", body.RootElement.GetProperty("input")[0].GetString());
        await service.EmbedAsync(new(["query"], Query: true), default);
        using var query = JsonDocument.Parse(harness.Body!);
        Assert.Equal("query: query", query.RootElement.GetProperty("input")[0].GetString());
    }

    [Theory]
    [InlineData("zero")]
    [InlineData("dimensions")]
    public async Task RejectsInvalidVectors(string failure)
    {
        var harness = new Harness(LlmProviderKind.Ollama) { Failure = failure };
        var error = await Assert.ThrowsAsync<BadHttpRequestException>(() => harness.Create().EmbedAsync(new(["one", "two"]), default));
        Assert.Equal(502, error.StatusCode);
    }

    [Fact]
    public async Task CloudModelsAreRejectedBeforeOutboundRequest()
    {
        var harness = new Harness(LlmProviderKind.Ollama) { Model = "model:cloud" };
        Assert.Equal(403, (await Assert.ThrowsAsync<BadHttpRequestException>(() => harness.Create().EmbedAsync(new(["private knowledge"]), default))).StatusCode);
        Assert.Null(harness.Target);
    }

    [Fact]
    public async Task ContextLimitIsReportedForSubdivisionWithoutTruncation()
    {
        var harness = new Harness(LlmProviderKind.LMStudio) { Failure = "length" };
        Assert.Equal(422, (await Assert.ThrowsAsync<BadHttpRequestException>(() => harness.Create().EmbedAsync(new(["too long"]), default))).StatusCode);
    }

    private sealed class Harness(LlmProviderKind provider) : IHttpClientFactory, IProviderOutboundClientFactory, ISettingsRuntimeClient
    {
        public string? Target { get; private set; }
        public string? Body { get; private set; }
        public string? Failure { get; init; }
        public string Model { get; init; } = "installed-model";
        public ProjectEmbeddingService Create()
        {
            var scope = new ProviderConnectionScope(); var config = new ConfigurationBuilder().Build();
            return new(this, config, this, new(this, scope, [], config), this, scope);
        }
        public HttpClient CreateClient(string name) => new(new Handler(async (_, _) =>
        {
            await Task.CompletedTask;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ProjectEmbeddingConfiguration(provider.ToString(), Model, "v1", "document: ", "query: ", "generation-one", ProjectText.ConnectionVersion(ProviderOriginPolicy.GetBuiltInDefaultBaseUrl(provider), null))) };
        }));
        public HttpClient CreateClient(LlmProviderKind selected, string targetUrl)
        {
            Assert.Equal(provider, selected); Target = targetUrl;
            return new(new Handler(async (request, ct) =>
            {
                Body = await request.Content!.ReadAsStringAsync(ct);
                if (Failure == "length") return new(HttpStatusCode.BadRequest);
                using var json = JsonDocument.Parse(Body);
                var count = json.RootElement.GetProperty("input").GetArrayLength();
                var vectors = Enumerable.Range(0, count).Select(i => Failure == "zero" ? new float[] { 0, 0 } : Failure == "dimensions" && i == 1 ? [1f] : [1f, 0f]).ToArray();
                return new(HttpStatusCode.OK) { Content = provider == LlmProviderKind.Ollama ? JsonContent.Create(new { embeddings = vectors })
                    : JsonContent.Create(new { data = vectors.Select((v, i) => new { index = i, embedding = v }).Reverse() }) };
            }));
        }
        public Task<ProviderRuntimeConnectionRecord> GetProviderConnectionAsync(LlmProviderKind selected, CancellationToken ct)
        {
            Assert.Equal(provider, selected);
            var url = ProviderOriginPolicy.GetBuiltInDefaultBaseUrl(provider);
            return Task.FromResult(new ProviderRuntimeConnectionRecord(provider, url, ProviderOriginPolicy.GetCanonicalOrigin(url), null, ProviderCredentialState.Missing, null));
        }
        public Task<WebSearchRuntimeConnectionRecord> GetSearchConnectionAsync(CancellationToken ct) => throw new NotSupportedException();
        private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
        }
    }
}
