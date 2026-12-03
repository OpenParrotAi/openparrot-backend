using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

/// <summary>
/// End-to-end verification for the Route SSE stream endpoint. The hub is hit directly after
/// the HTTP connection is open; frames are read line-by-line and asserted against the shape
/// web and Tauri app clients depend on (<c>event:</c> + <c>data:</c>).
/// </summary>
[Collection("postgres")]
public sealed class RouteSseStreamTests(PostgresFixture postgres)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task RouteStream_ReturnsSseFrames_AndTerminatesOnCompleted()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("route-sse");
        try
        {
            await using var factory = new RouteSseFactory(connectionString);
            var hub = factory.Services.GetRequiredService<IRunEventHub>();
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            var runId = "run-sse-test";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var streamRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/route/runs/{runId}/stream");
            streamRequest.Headers.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            var response = await client.SendAsync(streamRequest, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

            // Publish events once the subscription is open \u2014 small delay to let the endpoint register.
            _ = Task.Run(async () =>
            {
                await Task.Delay(100, cts.Token);
                hub.Publish(runId, new RunEvent("run.started", new { runId, status = "Running" }, DateTimeOffset.UtcNow));
                await Task.Delay(20, cts.Token);
                hub.Publish(runId, new RunEvent("run.step", new { stepOrder = 1 }, DateTimeOffset.UtcNow));
                await Task.Delay(20, cts.Token);
                hub.Publish(runId, new RunEvent("run.completed", new { runId, status = "Completed" }, DateTimeOffset.UtcNow));
            }, cts.Token);

            await using var bodyStream = await response.Content.ReadAsStreamAsync(cts.Token);
            using var reader = new StreamReader(bodyStream);

            var eventKinds = new List<string>();
            string? line;
            while ((line = await reader.ReadLineAsync(cts.Token)) is not null)
            {
                if (line.StartsWith("event: ", StringComparison.Ordinal))
                {
                    eventKinds.Add(line["event: ".Length..]);
                    if (eventKinds[^1] == "run.completed") break;
                }
            }

            Assert.Contains("run.started", eventKinds);
            Assert.Contains("run.step", eventKinds);
            Assert.Contains("run.completed", eventKinds);
        }
        finally
        {
            // The per-test database is dropped with the shared Postgres container.
        }
    }

    [Fact]
    public async Task Readiness_RejectsPendingRecovery_WhileLivenessStaysHealthy()
    {
        await using var factory = new RouteSseFactory(await postgres.CreateDatabaseConnectionStringAsync("route-readiness"), workers: false);
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/readyz")).StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var queue = new RouteQueue(db);
        await queue.EnqueueAsync(new AgentRequest("agent", "user", "pending", ChannelKind.Web, DateTimeOffset.UtcNow), CancellationToken.None);
        var claim = (await queue.DequeueNextAnyAsync(CancellationToken.None))!;
        var row = await db.QueueItems.FindAsync(claim.QueueItemId);
        row!.ProcessGeneration = "previous-process";
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/readyz")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
    }

    [Theory]
    [InlineData(RunStatus.Completed, "run.completed")]
    [InlineData(RunStatus.Failed, "run.failed")]
    [InlineData(RunStatus.WaitingForInput, "run.suspended")]
    public async Task LateSubscription_EmitsPersistedTerminalState_AndCloses(RunStatus status, string kind)
    {
        await using var factory = new RouteSseFactory(await postgres.CreateDatabaseConnectionStringAsync("route-sse-late"), status);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await client.GetAsync("/api/route/runs/late/stream", budget.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var frames = await response.Content.ReadAsStringAsync(budget.Token);
        Assert.Contains($"event: {kind}", frames);
        Assert.Contains("\"runId\":\"late\"", frames);
    }

    [Fact]
    public async Task MissingTerminalEvent_IsRecoveredFromPersistedSessionState()
    {
        await using var factory = new RouteSseFactory(await postgres.CreateDatabaseConnectionStringAsync("route-sse-missing"));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/route/runs/missed/stream");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        factory.CurrentStatus = RunStatus.Completed;
        var frames = await response.Content.ReadAsStringAsync(budget.Token);
        Assert.Contains("event: run.completed", frames);
        Assert.Contains("\"runId\":\"missed\"", frames);
    }

    [Fact]
    public async Task RouteStream_Without_InternalKey_Returns401()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("route-sse");
        try
        {
            await using var factory = new RouteSseFactory(connectionString);
            var client = factory.CreateClient();
            var response = await client.GetAsync("/api/route/runs/abc/stream");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        finally
        {
            // The per-test database is dropped with the shared Postgres container.
        }
    }

    private sealed class SessionFactory(Func<RunStatus> status) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new SessionHandler(status));
    }
    private sealed class SessionHandler(Func<RunStatus> status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/api/runs/"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new Run(request.RequestUri.Segments.Last(), "agent", "user", ChannelKind.App,
                        status(), DateTimeOffset.UtcNow), options: JsonOptions)
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = true }) });
        }
    }

    private sealed class RouteSseFactory(string connectionString, RunStatus status = RunStatus.Running, bool workers = true) : WebApplicationFactory<RouteDbContext>
    {
        public RunStatus CurrentStatus { get; set; } = status;
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<OpenParrot.Shared.Security.IUserLifecycleClient>();
                services.AddSingleton<OpenParrot.Shared.Security.IUserLifecycleClient>(new TestUserLifecycle());
            });
            builder.UseSetting("OpenParrot:RouteConnectionString", connectionString);
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            builder.UseSetting("OpenParrot:SessionBaseUrl", "http://openparrot-session");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IHttpClientFactory>(new SessionFactory(() => CurrentStatus));
                if (!workers) services.RemoveAll<IHostedService>();
            });
            TestJwtKeys.Configure(builder);
        }
    }
}
