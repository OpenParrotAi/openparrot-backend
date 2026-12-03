using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Connect.Services;
using OpenParrot.Egress.Llm;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class AttachmentPipelineTests(PostgresFixture postgres)
{
    private const string JwtIssuer = "openparrot.identity";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task Connect_AttachmentFileStore_PreservesBase64Data_AfterPersist()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-attachments-{Guid.NewGuid():N}");
        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OpenParrot:Attachments:RootPath"] = root
                })
                .Build();

            var store = new AttachmentFileStore(config, P2PolicyTestValues.CapacityPolicy());
            const string originalBase64 = "aGVsbG8=";
            var attachment = new MessageAttachment(
                AttachmentId: "att-1",
                Kind: AttachmentKind.Image,
                MediaType: "image/png",
                Base64Data: originalBase64,
                FileName: "diagram.png",
                SizeBytes: null,
                StoragePath: null);

            var persisted = await store.PersistAsync("jarvis", attachment, CancellationToken.None);

            Assert.Equal(originalBase64, persisted.Base64Data);
            Assert.Equal(5, persisted.SizeBytes);
            Assert.NotNull(persisted.StoragePath);
            Assert.True(File.Exists(persisted.StoragePath!), $"Expected persisted file at {persisted.StoragePath}");
            Assert.Equal(File.ReadAllBytes(persisted.StoragePath!), System.Text.Encoding.UTF8.GetBytes("hello"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Connect_PostMessage_ForwardsBase64Attachments_ToRoute()
    {
        var root = CreateAgentsRoot();
        try
        {
            WriteAgent(root, new AgentConfiguration(
                AgentId: "jarvis",
                DisplayName: "Jarvis",
                Description: "ops",
                Provider: LlmProviderKind.OpenAI,
                Model: "gpt-4o-mini",
                UpdatedAt: DateTimeOffset.UtcNow));

            var httpFactory = new ConnectRecordingHttpClientFactory(request =>
            {
                if (request.RequestUri?.AbsolutePath.EndsWith("/chat-sessions/resolve", StringComparison.Ordinal) == true)
                    return JsonResponse(HttpStatusCode.OK, new { chatSessionId = "attachment-chat" });
                if (request.RequestUri?.AbsolutePath.Contains("/history-compressions/current", StringComparison.Ordinal) == true)
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                if (request.RequestUri?.AbsolutePath == "/api/route")
                {
                    return JsonResponse(HttpStatusCode.Accepted, new RoutedRequest("req-attachment", "jarvis", "jarvis", DateTimeOffset.UtcNow));
                }

                return JsonResponse(HttpStatusCode.OK, new { ok = true });
            });

            await using var factory = new ConnectApiFactory(root, httpFactory);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

            var response = await client.PostAsJsonAsync("/api/messages", new AgentRequest(
                AgentId: "jarvis",
                UserId: "u-1",
                Message: "look at this",
                Channel: ChannelKind.App,
                RequestedAt: DateTimeOffset.UtcNow,
                Attachments:
                [
                    new MessageAttachment("att-1", AttachmentKind.Image, "image/png", "aGVsbG8=", "diagram.png", null, null)
                ]), JsonOptions);

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

            var routeCall = Assert.Single(httpFactory.Requests, x => x.Path == "/api/route");
            Assert.NotNull(routeCall.Body);
            Assert.Contains("\"attachments\":[", routeCall.Body!, StringComparison.Ordinal);
            Assert.Contains("\"attachmentId\":\"att-1\"", routeCall.Body!, StringComparison.Ordinal);
            Assert.Contains("\"mediaType\":\"image/png\"", routeCall.Body!, StringComparison.Ordinal);
            Assert.Contains("\"base64Data\":\"aGVsbG8=\"", routeCall.Body!, StringComparison.Ordinal);
            Assert.Contains("\"storagePath\":", routeCall.Body!, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RouteQueue_RoundTripsBase64Attachment()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("route-attachment");

        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        services.AddScoped<RouteQueue>();

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        await db.Database.MigrateAsync();
        var queue = scope.ServiceProvider.GetRequiredService<RouteQueue>();

        const string base64 = "aGVsbG8gd29ybGQ=";
        var request = new AgentRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Message: "look at this",
            Channel: ChannelKind.App,
            RequestedAt: DateTimeOffset.UtcNow,
            Attachments:
            [
                new MessageAttachment("att-1", AttachmentKind.Image, "image/png", base64, "diagram.png", 12, null)
            ]);

        await queue.EnqueueAsync(request, CancellationToken.None);
        var workItem = await queue.DequeueNextAnyAsync(CancellationToken.None);

        Assert.NotNull(workItem);
        var attachment = Assert.Single(workItem!.Request.Attachments!);
        Assert.Equal(base64, attachment.Base64Data);
        Assert.Equal("image/png", attachment.MediaType);
        Assert.Equal("att-1", attachment.AttachmentId);
        Assert.Equal("diagram.png", attachment.FileName);
        Assert.Null(attachment.StoragePath);
    }

    [Fact]
    public async Task OpenAiProvider_EmitsOmittedNotice_WhenAttachmentCannotBeResolved()
    {
        string? requestBody = null;
        var handler = new RecordingHandler(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"model":"gpt-4o-mini","choices":[{"message":{"content":"fallback"}}],"usage":{"prompt_tokens":1,"completion_tokens":1}}""",
                    System.Text.Encoding.UTF8,
                    "application/json")
            };
        });

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Llm:OpenAI:ApiKey"] = "test-key"
        }).Build();
        var client = new OpenAiProviderClient(
            new StubHttpClientFactory(new HttpClient(handler)),
            config,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OpenAiProviderClient>.Instance,
            ProviderClientTestConnection.Scope(LlmProviderKind.OpenAI),
            P2PolicyTestValues.EgressPolicy());

        await client.CompleteTurnAsync(new LlmTurnRequest(
            AgentId: "jarvis",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            SystemPrompt: "You are Jarvis.",
            Messages:
            [
                new LlmMessage(LlmMessageRole.User, "what is this", Attachments:
                [
                    new MessageAttachment("att-missing", AttachmentKind.Image, "image/png", null, "ghost.png", null, "/nonexistent/path/that/does/not/exist.png")
                ])
            ],
            Tools: [],
            MaxToolIterations: 1), CancellationToken.None);

        Assert.NotNull(requestBody);
        Assert.Contains("Unsupported attachments were omitted", requestBody!, StringComparison.Ordinal);
        Assert.Contains("ghost.png", requestBody!, StringComparison.Ordinal);
        Assert.DoesNotContain("image_url", requestBody!, StringComparison.Ordinal);
    }

    private static string CreateAgentsRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-connect-agents-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void WriteAgent(string root, AgentConfiguration agent)
    {
        var dir = Path.Combine(root, agent.AgentId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "agent.json"), JsonSerializer.Serialize(agent, JsonOptions));
    }

    private static HttpResponseMessage JsonResponse<T>(HttpStatusCode statusCode, T payload)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
        };
    }

    private sealed class ConnectApiFactory(string agentsRoot, IHttpClientFactory httpClientFactory) : WebApplicationFactory<OpenParrot.Connect.ConnectEntryPoint>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("OpenParrot:RouteBaseUrl", "http://openparrot-route");
            builder.UseSetting("OpenParrot:SessionBaseUrl", "http://openparrot-session");
            builder.UseSetting("OpenParrot:Attachments:RootPath", Path.Combine(agentsRoot, "_attachments"));
            builder.UseSetting("OpenParrot:Limits:Storage:GlobalWriteReservePercent", "1");
            builder.UseSetting("OpenParrot:Limits:Storage:GlobalWriteReserveBytes", "1");
            builder.UseSetting("OpenParrot:Security:ClientApiKey", "unit-test-client-api-key-7f9d2b4c8a6e1f35");
            builder.UseSetting("OpenParrot:Security:ClientApiKeyEnabled", "true");
            builder.UseSetting("OpenParrot:Security:ClientUserId", "integration-user");
            builder.UseSetting("OpenParrot:Security:ClientAllowedAgentIds", "jarvis,agent-1,shared-helper,alice-agent,bob-agent");
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", JwtIssuer);
            builder.UseSetting("OpenParrot:Security:ClientScopes", string.Join(',',
                OpenParrotSecurity.ScopeMessagesWrite,
                OpenParrotSecurity.ScopeTelegramInbound,
                OpenParrotSecurity.ScopeQuestionsWrite,
                OpenParrotCapabilities.RunsRead));
            builder.UseSetting("OpenParrot:Security:InternalScopes", string.Join(',',
                OpenParrotSecurity.ScopeRouteWrite,
                OpenParrotSecurity.ScopeRouteRead,
                OpenParrotSecurity.ScopeSessionsWrite,
                OpenParrotSecurity.ScopeSessionsRead,
                OpenParrotSecurity.ScopeAuditWrite,
                OpenParrotSecurity.ScopeTelegramOutbound,
                OpenParrotSecurity.ScopeAgentsRead,
                OpenParrotSecurity.ScopeAgentsWrite,
                OpenParrotSecurity.ScopeSettingsRead,
                OpenParrotSecurity.ScopeSettingsWrite));
            builder.ConfigureTestServices(services =>
            {
                TestAccessTokenLiveState.Add(services);
                services.RemoveAll<IUserLifecycleClient>();
                services.AddSingleton<IUserLifecycleClient>(new TestUserLifecycle());
                services.RemoveAll<IHostedService>();
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton(httpClientFactory);
                services.AddHostedService(static sp => sp.GetRequiredService<OpenParrot.Connect.Services.TelegramDeliveryService>());
                services.AddHostedService(static sp => sp.GetRequiredService<OpenParrot.Connect.Services.EmailDeliveryService>());
            });
        }
    }

    private sealed class ConnectRecordingHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : IHttpClientFactory
    {
        public ConcurrentQueue<(string ClientName, string Path, string Query, string Host, HttpMethod Method, string? Body)> Requests { get; } = [];

        public HttpClient CreateClient(string name)
        {
            return new HttpClient(new RecordingHandler(this, responseFactory, name), disposeHandler: true);
        }

        private sealed class RecordingHandler(ConnectRecordingHttpClientFactory owner, Func<HttpRequestMessage, HttpResponseMessage> responseFactory, string clientName) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
                owner.Requests.Enqueue((clientName, request.RequestUri?.AbsolutePath ?? string.Empty, request.RequestUri?.Query ?? string.Empty, request.RequestUri?.Host ?? string.Empty, request.Method, body));

                if (request.RequestUri?.AbsolutePath == "/api/settings/agents" && string.IsNullOrEmpty(request.RequestUri.Query))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(Array.Empty<AgentConfigurationSummary>(), options: JsonOptions)
                    };
                }

                return responseFactory(request);
            }
        }
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IProviderOutboundClientFactory
    {
        public HttpClient CreateClient(LlmProviderKind provider, string targetUrl) => client;
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return handler(request);
        }
    }
}
