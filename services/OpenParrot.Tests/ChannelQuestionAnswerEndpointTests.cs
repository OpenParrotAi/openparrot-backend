using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Connect.Services;
using OpenParrot.Connect.Services.Endpoints;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ChannelQuestionAnswerEndpointTests
{

    [Fact]
    public async Task AnswerEndpoint_ResolvesPendingQuestion_OnPost()
    {
        await using var factory = new ChannelFactory();
        var cache = factory.Services.GetRequiredService<IConnectQuestionContextCache>();
        cache.Put(new PendingChannelQuestion(
            QuestionId: "abc",
            RunId: "run-9",
            AgentId: "jarvis",
            UserId: "u1",
            Channel: ChannelKind.App,
            Headers: ["Confirm"],
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)));

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        var response = await client.PostAsJsonAsync(
            "/api/channels/app/questions/abc/answer",
            new ChannelQuestionAnswerRequest("run-9", ["Yes"], null));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Theory]
    [InlineData("answer")]
    [InlineData("dismiss")]
    [InlineData("cancel-run")]
    public async Task ClientEndpoints_RejectOwnerlessCachedQuestion_WhenDurableOwnerIsUnavailable(string action)
    {
        await using var factory = new ChannelFactory();
        PutOwnerlessLegacyQuestion(factory);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        using var response = await PostLegacyQuestionActionAsync(client, action);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("question_owner_unverified", body.RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain(factory.RecordedRouteRequests, request =>
            request.Method == HttpMethod.Post
            && request.RequestUri?.AbsolutePath.Contains("/questions/legacy-question/", StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData("answer")]
    [InlineData("dismiss")]
    [InlineData("cancel-run")]
    public async Task ClientEndpoints_RejectOwnerlessCachedQuestion_WhenDurableOwnerDoesNotMatch(string action)
    {
        await using var factory = new ChannelFactory(CreateDurableLegacyQuestion("another-user"));
        PutOwnerlessLegacyQuestion(factory);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        using var response = await PostLegacyQuestionActionAsync(client, action);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("question_owner_mismatch", body.RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain(factory.RecordedRouteRequests, request =>
            request.Method == HttpMethod.Post
            && request.RequestUri?.AbsolutePath.Contains("/questions/legacy-question/", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task AnswerEndpoint_AdminBearerTokenCanResolvePendingQuestion()
    {
        await using var factory = new ChannelFactory();
        var cache = factory.Services.GetRequiredService<IConnectQuestionContextCache>();
        cache.Put(new PendingChannelQuestion(
            QuestionId: "abc",
            RunId: "run-9",
            AgentId: "jarvis",
            UserId: "admin-user",
            Channel: ChannelKind.App,
            Headers: ["Confirm"],
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)));

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            IssueJwt("admin-user", UserRole.Admin));

        var response = await client.PostAsJsonAsync(
            "/api/channels/app/questions/abc/answer",
            new ChannelQuestionAnswerRequest("run-9", ["Yes"], null));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Theory]
    [InlineData("answer")]
    [InlineData("dismiss")]
    [InlineData("cancel-run")]
    public async Task AppEndpoint_NormalUserCanResolveWebTaskQuestion(string action)
    {
        await using var factory = new ChannelFactory();
        var cache = factory.Services.GetRequiredService<IConnectQuestionContextCache>();
        cache.Put(new PendingChannelQuestion(
            QuestionId: "task-question",
            RunId: "task-run",
            AgentId: "jarvis",
            UserId: "user-alice",
            Channel: ChannelKind.Web,
            Headers: ["Confirm"],
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)));

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            IssueJwt("user-alice", UserRole.User));
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/channels/app/questions/task-question/{action}")
        {
            Content = action == "answer"
                ? JsonContent.Create(new ChannelQuestionAnswerRequest("task-run", ["Yes"], null))
                : JsonContent.Create(new ChannelQuestionControlRequest("task-run"))
        };

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Contains(factory.RecordedRouteRequests, routeRequest =>
            routeRequest.RequestUri!.AbsolutePath == $"/api/route/runs/task-run/questions/task-question/{action}");
    }

    [Fact]
    public async Task AppEndpoint_RejectsWebTaskQuestionOwnedByAnotherUser()
    {
        await using var factory = new ChannelFactory();
        var cache = factory.Services.GetRequiredService<IConnectQuestionContextCache>();
        cache.Put(new PendingChannelQuestion(
            QuestionId: "task-question",
            RunId: "task-run",
            AgentId: "jarvis",
            UserId: "user-alice",
            Channel: ChannelKind.Web,
            Headers: ["Confirm"],
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)));

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            IssueJwt("user-bob", UserRole.User));

        var response = await client.PostAsJsonAsync(
            "/api/channels/app/questions/task-question/cancel-run",
            new ChannelQuestionControlRequest("task-run"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain(factory.RecordedRouteRequests, routeRequest =>
            routeRequest.RequestUri!.AbsolutePath.Contains("/api/route/runs/task-run/questions/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppEndpoint_RejectsUnrelatedWebQuestion()
    {
        await using var factory = new ChannelFactory();
        var cache = factory.Services.GetRequiredService<IConnectQuestionContextCache>();
        cache.Put(new PendingChannelQuestion(
            QuestionId: "web-chat-question",
            RunId: "web-chat-run",
            AgentId: "jarvis",
            UserId: "user-alice",
            Channel: ChannelKind.Web,
            Headers: ["Confirm"],
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)));

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            IssueJwt("user-alice", UserRole.User));

        var response = await client.PostAsJsonAsync(
            "/api/channels/app/questions/web-chat-question/cancel-run",
            new ChannelQuestionControlRequest("web-chat-run"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.DoesNotContain(factory.RecordedRouteRequests, routeRequest =>
            routeRequest.Method == HttpMethod.Post
            && routeRequest.RequestUri?.AbsolutePath.Contains("/questions/web-chat-question/", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task AnswerEndpoint_ForwardsStructuredAnswers()
    {
        await using var factory = new ChannelFactory();
        var cache = factory.Services.GetRequiredService<IConnectQuestionContextCache>();
        cache.Put(new PendingChannelQuestion(
            QuestionId: "abc",
            RunId: "run-9",
            AgentId: "jarvis",
            UserId: "u1",
            Channel: ChannelKind.App,
            Headers: ["Tags"],
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)));

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        var response = await client.PostAsJsonAsync(
            "/api/channels/app/questions/abc/answer",
            new ChannelQuestionAnswerRequest("run-9", null, null, [
                new QuestionAnswerSubmission(0, ["A", "B"], "custom")
            ]));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var request = Assert.Single(factory.RecordedRouteRequests, r => r.Method == HttpMethod.Post);
        var body = await request.Content!.ReadFromJsonAsync<TelegramQuestionAnswerRequest>();
        Assert.NotNull(body);
        Assert.NotNull(body!.Answers);
        var answer = Assert.Single(body.Answers!);
        Assert.Equal(0, answer.QuestionIndex);
        Assert.Equal(["A", "B"], answer.SelectedLabels);
        Assert.Equal("custom", answer.CustomText);
    }

    [Fact]
    public async Task AnswerEndpoint_AcceptsLegacyMessagesWriteScope()
    {
        await using var factory = new ChannelFactory();
        factory.DisableQuestionsWriteScope();
        var cache = factory.Services.GetRequiredService<IConnectQuestionContextCache>();
        cache.Put(new PendingChannelQuestion(
            QuestionId: "abc",
            RunId: "run-9",
            AgentId: "jarvis",
            UserId: "u1",
            Channel: ChannelKind.App,
            Headers: ["Confirm"],
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)));

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        var response = await client.PostAsJsonAsync(
            "/api/channels/app/questions/abc/answer",
            new ChannelQuestionAnswerRequest("run-9", ["Yes"], null));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public void AnswerEndpoint_RejectsUnreviewedAgentReadClientScopeAtStartup()
    {
        using var factory = new ChannelFactory();
        factory.UseAgentReadOnlyClientScope();
        Assert.Throws<InvalidOperationException>(() => _ = factory.Services);
    }

    [Fact]
    public async Task AnswerEndpoint_Returns404_WhenQuestionIdUnknown()
    {
        await using var factory = new ChannelFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        var response = await client.PostAsJsonAsync(
            "/api/channels/app/questions/unknown/answer",
            new ChannelQuestionAnswerRequest("any-run", ["Yes"], null));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AnswerEndpoint_Returns409_WhenRunIdMismatches()
    {
        await using var factory = new ChannelFactory();
        var cache = factory.Services.GetRequiredService<IConnectQuestionContextCache>();
        cache.Put(new PendingChannelQuestion(
            QuestionId: "abc",
            RunId: "run-A",
            AgentId: "jarvis",
            UserId: "u1",
            Channel: ChannelKind.App,
            Headers: ["Confirm"],
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)));

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        var response = await client.PostAsJsonAsync(
            "/api/channels/app/questions/abc/answer",
            new ChannelQuestionAnswerRequest("run-B", ["Yes"], null));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task AnswerEndpoint_Returns409_WhenChannelMismatches()
    {
        await using var factory = new ChannelFactory();
        var cache = factory.Services.GetRequiredService<IConnectQuestionContextCache>();
        cache.Put(new PendingChannelQuestion(
            QuestionId: "abc",
            RunId: "run-A",
            AgentId: "jarvis",
            UserId: "u1",
            Channel: ChannelKind.App,
            Headers: ["Confirm"],
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)));

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        var response = await client.PostAsJsonAsync(
            "/api/channels/web/questions/abc/answer",
            new ChannelQuestionAnswerRequest("run-A", ["Yes"], null));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task AnswerEndpoint_Returns400_ForTelegramChannel()
    {
        await using var factory = new ChannelFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        var response = await client.PostAsJsonAsync(
            "/api/channels/telegram/questions/anything/answer",
            new ChannelQuestionAnswerRequest("any-run", ["Yes"], null));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AnswerEndpoint_Returns400_ForScheduleChannel()
    {
        await using var factory = new ChannelFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        var response = await client.PostAsJsonAsync(
            "/api/channels/schedule/questions/anything/answer",
            new ChannelQuestionAnswerRequest("any-run", ["Yes"], null));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AnswerEndpoint_Returns403_WithoutQuestionsWriteScope()
    {
        await using var factory = new ChannelFactory();
        factory.DisableQuestionsAndMessagesWriteScopes();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        var response = await client.PostAsJsonAsync(
            "/api/channels/app/questions/anything/answer",
            new ChannelQuestionAnswerRequest("any-run", ["Yes"], null));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(response.Headers.Contains("X-OpenParrot-Question-Answer-Auth"));
    }

    [Fact]
    public async Task AnswerEndpoint_RequiresRunId()
    {
        await using var factory = new ChannelFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");
        var response = await client.PostAsJsonAsync(
            "/api/channels/app/questions/anything/answer",
            new ChannelQuestionAnswerRequest("", ["Yes"], null));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static void PutOwnerlessLegacyQuestion(ChannelFactory factory)
    {
        var cache = factory.Services.GetRequiredService<IConnectQuestionContextCache>();
        cache.Put(new PendingChannelQuestion(
            QuestionId: "legacy-question",
            RunId: "legacy-run",
            AgentId: "jarvis",
            UserId: string.Empty,
            Channel: ChannelKind.App,
            Headers: ["Confirm"],
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)));
    }

    private static PendingQuestionRecord CreateDurableLegacyQuestion(string userId) =>
        new(
            QuestionId: "legacy-question",
            RunId: "legacy-run",
            ToolCallId: "legacy-tool-call",
            AgentId: "jarvis",
            UserId: userId,
            Channel: ChannelKind.App,
            Questions: [new QuestionDescriptor("Confirm", "Continue?", "single", [], false)],
            State: PendingQuestionState.Pending,
            CreatedAt: DateTimeOffset.UtcNow,
            CorrelationId: null);

    private static Task<HttpResponseMessage> PostLegacyQuestionActionAsync(HttpClient client, string action)
    {
        var content = action == "answer"
            ? JsonContent.Create(new ChannelQuestionAnswerRequest("legacy-run", ["Yes"], null))
            : JsonContent.Create(new ChannelQuestionControlRequest("legacy-run"));
        return client.PostAsync($"/api/channels/app/questions/legacy-question/{action}", content);
    }

    private sealed class ChannelFactory : WebApplicationFactory<OpenParrot.Connect.ConnectEntryPoint>
    {
        private readonly Dictionary<string, string?> _extra = new();
        private readonly List<HttpRequestMessage> _recordedRouteRequests = new();
        private readonly PendingQuestionRecord? _durableQuestion;

        public ChannelFactory(PendingQuestionRecord? durableQuestion = null)
        {
            _durableQuestion = durableQuestion;
        }

        public List<HttpRequestMessage> RecordedRouteRequests => _recordedRouteRequests;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("OpenParrot:OpenApi:Enabled", "true");
            builder.UseSetting("OpenParrot:Security:ClientApiKey", "unit-test-client-api-key-7f9d2b4c8a6e1f35");
            builder.UseSetting("OpenParrot:Security:ClientApiKeyEnabled", "true");
            builder.UseSetting("OpenParrot:Security:ClientUserId", "u1");
            builder.UseSetting("OpenParrot:Security:ClientAllowedAgentIds", "jarvis,agent-1,shared-helper,alice-agent,bob-agent");
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            builder.UseSetting("OpenParrot:IdentityBaseUrl", "http://127.0.0.1:5095");
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", OpenParrotJwt.DefaultIssuer);
            builder.UseSetting("OpenParrot:SessionBaseUrl", "http://127.0.0.1:5093");
            builder.UseSetting("OpenParrot:SettingsBaseUrl", "http://127.0.0.1:5094");
            builder.UseSetting("OpenParrot:RouteBaseUrl", "http://127.0.0.1:5092");
            foreach (var pair in _extra)
            {
                builder.UseSetting(pair.Key, pair.Value);
            }

            builder.ConfigureTestServices(services =>
            {
                TestAccessTokenLiveState.Add(services);
                // Replace the internal HttpClient used to call Route with a stub that
                // records the request and returns 202.
                var routeHandler = new RecordingHandler(_recordedRouteRequests, HttpStatusCode.Accepted, _durableQuestion);
                services.AddHttpClient(OpenParrotSecurity.InternalClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => routeHandler);
            });
        }

        public void DisableQuestionsWriteScope()
        {
            _extra["OpenParrot:Security:ClientScopes"] = "messages:write,telegram:inbound";
        }

        public void DisableQuestionsAndMessagesWriteScopes()
        {
            _extra["OpenParrot:Security:ClientScopes"] = "telegram:inbound";
        }

        public void UseAgentReadOnlyClientScope()
        {
            _extra["OpenParrot:Security:ClientScopes"] = "agents:read";
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly List<HttpRequestMessage> _recorded;
        private readonly HttpStatusCode _statusCode;
        private readonly PendingQuestionRecord? _durableQuestion;

        public RecordingHandler(
            List<HttpRequestMessage> recorded,
            HttpStatusCode statusCode,
            PendingQuestionRecord? durableQuestion)
        {
            _recorded = recorded;
            _statusCode = statusCode;
            _durableQuestion = durableQuestion;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Buffer the body so the test can inspect it after the call returns.
            if (request.Content is not null)
            {
                await request.Content.LoadIntoBufferAsync(cancellationToken);
            }
            _recorded.Add(request);
            if (request.Method == HttpMethod.Get
                && _durableQuestion is not null
                && request.RequestUri!.AbsolutePath == $"/api/route/questions/{Uri.EscapeDataString(_durableQuestion.QuestionId)}")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(_durableQuestion)
                };
            }
            if (request.Method == HttpMethod.Get
                && request.RequestUri!.AbsolutePath == "/api/route/questions/task-question")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new PendingQuestionRecord(
                        QuestionId: "task-question",
                        RunId: "task-run",
                        ToolCallId: "tool-call",
                        AgentId: "jarvis",
                        UserId: "user-alice",
                        Channel: ChannelKind.Web,
                        Questions: [new QuestionDescriptor("Confirm", "Continue?", "single", [], false)],
                        State: PendingQuestionState.Pending,
                        CreatedAt: DateTimeOffset.UtcNow,
                        CorrelationId: AgentTaskCorrelation.Build("task-123")))
                };
            }
            return new HttpResponseMessage(_statusCode);
        }
    }

    private static string IssueJwt(string userId, UserRole role) =>
        TestJwt.IssueAccessToken(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = TestJwtKeys.VerificationKeySetPath,
                    ["OpenParrot:Identity:Jwt:Issuer"] = OpenParrotJwt.DefaultIssuer,
                })
                .Build(),
            userId,
            $"{userId}@example.com",
            userId,
            role);
}
