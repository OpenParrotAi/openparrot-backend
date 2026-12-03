using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.TestHost;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Route.Services.Tools.Question;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class RouteQuestionEndpointTests(PostgresFixture postgres) : IAsyncLifetime
{
    private string _connectionString = null!;

    public async Task InitializeAsync() => _connectionString = await postgres.CreateDatabaseConnectionStringAsync("route-q");

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task AnswerEndpoint_ResolvesPendingQuestion_OnPost()
    {
        await using var factory = new RouteFactory(_connectionString);
        var registry = factory.Services.GetRequiredService<IPendingQuestionRegistry>();
        var entry = new PendingQuestionEntry
        {
            QuestionId = "abc",
            RunId = "run-9",
            ToolCallId = "tc-9",
            AgentId = "jarvis",
            UserId = "u1",
            Channel = ChannelKind.Telegram,
            Questions = [new QuestionDescriptor("Confirm", "Proceed?", "single", [new QuestionOption("Yes", null), new QuestionOption("No", null)], false)],
            CreatedAt = DateTimeOffset.UtcNow
        };
        registry.Register(entry);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var response = await client.PostAsJsonAsync(
            "/api/route/runs/run-9/questions/abc/answer",
            new TelegramQuestionAnswerRequest(["Yes"], null));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var resolution = await entry.Completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UserQuestionStatus.Answered, resolution.Status);
        Assert.Single(resolution.Answers);
        Assert.Equal("Yes", resolution.Answers[0].SelectedLabels.Single());
    }

    [Fact]
    public async Task AnswerEndpoint_AcceptsRouteWriteScope()
    {
        await using var factory = new RouteFactory(_connectionString);
        factory.UseInternalScopes(OpenParrotSecurity.ScopeRouteWrite);
        var registry = factory.Services.GetRequiredService<IPendingQuestionRegistry>();
        var entry = new PendingQuestionEntry
        {
            QuestionId = "abc",
            RunId = "run-9",
            ToolCallId = "tc-9",
            AgentId = "jarvis",
            UserId = "u1",
            Channel = ChannelKind.App,
            Questions = [new QuestionDescriptor("Confirm", "Proceed?", "single", [new QuestionOption("Yes", null), new QuestionOption("No", null)], false)],
            CreatedAt = DateTimeOffset.UtcNow
        };
        registry.Register(entry);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var response = await client.PostAsJsonAsync(
            "/api/route/runs/run-9/questions/abc/answer",
            new TelegramQuestionAnswerRequest(["Yes"], null));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task AnswerEndpoint_StillAcceptsTelegramOutboundScope()
    {
        await using var factory = new RouteFactory(_connectionString);
        factory.UseInternalScopes(OpenParrotSecurity.ScopeTelegramOutbound);
        var registry = factory.Services.GetRequiredService<IPendingQuestionRegistry>();
        var entry = new PendingQuestionEntry
        {
            QuestionId = "abc",
            RunId = "run-9",
            ToolCallId = "tc-9",
            AgentId = "jarvis",
            UserId = "u1",
            Channel = ChannelKind.Telegram,
            Questions = [new QuestionDescriptor("Confirm", "Proceed?", "single", [new QuestionOption("Yes", null), new QuestionOption("No", null)], false)],
            CreatedAt = DateTimeOffset.UtcNow
        };
        registry.Register(entry);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var response = await client.PostAsJsonAsync(
            "/api/route/runs/run-9/questions/abc/answer",
            new TelegramQuestionAnswerRequest(["Yes"], null));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task AnswerEndpoint_Returns403_WithoutRouteOrTelegramScope()
    {
        await using var factory = new RouteFactory(_connectionString);
        factory.UseInternalScopes(OpenParrotSecurity.ScopeQuestionsWrite);
        var registry = factory.Services.GetRequiredService<IPendingQuestionRegistry>();
        var entry = new PendingQuestionEntry
        {
            QuestionId = "abc",
            RunId = "run-9",
            ToolCallId = "tc-9",
            AgentId = "jarvis",
            UserId = "u1",
            Channel = ChannelKind.App,
            Questions = [new QuestionDescriptor("Confirm", "Proceed?", "single", [new QuestionOption("Yes", null), new QuestionOption("No", null)], false)],
            CreatedAt = DateTimeOffset.UtcNow
        };
        registry.Register(entry);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var response = await client.PostAsJsonAsync(
            "/api/route/runs/run-9/questions/abc/answer",
            new TelegramQuestionAnswerRequest(["Yes"], null));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AnswerEndpoint_Returns404_WhenQuestionIdUnknown()
    {
        await using var factory = new RouteFactory(_connectionString);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var response = await client.PostAsJsonAsync(
            "/api/route/runs/any-run/questions/unknown/answer",
            new TelegramQuestionAnswerRequest(["Yes"], null));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AnswerEndpoint_ResolvesStructuredMultipleChoiceAnswers()
    {
        await using var factory = new RouteFactory(_connectionString);
        var registry = factory.Services.GetRequiredService<IPendingQuestionRegistry>();
        var entry = new PendingQuestionEntry
        {
            QuestionId = "abc",
            RunId = "run-9",
            ToolCallId = "tc-9",
            AgentId = "jarvis",
            UserId = "u1",
            Channel = ChannelKind.App,
            Questions =
            [
                new QuestionDescriptor("Tags", "Pick tags", "multiple", [new QuestionOption("A", null), new QuestionOption("B", null), new QuestionOption("C", null)], false),
                new QuestionDescriptor("Notes", "Anything else?", "open", null, false)
            ],
            CreatedAt = DateTimeOffset.UtcNow
        };
        registry.Register(entry);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var response = await client.PostAsJsonAsync(
            "/api/route/runs/run-9/questions/abc/answer",
            new TelegramQuestionAnswerRequest(null, null, [
                new QuestionAnswerSubmission(0, ["A", "B", "Invalid"], null),
                new QuestionAnswerSubmission(1, null, "Looks good")
            ]));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var resolution = await entry.Completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UserQuestionStatus.Answered, resolution.Status);
        Assert.Equal(["A", "B"], resolution.Answers[0].SelectedLabels);
        Assert.Equal("Looks good", resolution.Answers[1].CustomText);
    }

    [Fact]
    public async Task AnswerEndpoint_StillSupportsLegacySelectedLabels()
    {
        await using var factory = new RouteFactory(_connectionString);
        var registry = factory.Services.GetRequiredService<IPendingQuestionRegistry>();
        var entry = new PendingQuestionEntry
        {
            QuestionId = "abc",
            RunId = "run-9",
            ToolCallId = "tc-9",
            AgentId = "jarvis",
            UserId = "u1",
            Channel = ChannelKind.Telegram,
            Questions =
            [
                new QuestionDescriptor("Tags", "Pick tags", "multiple", [new QuestionOption("A", null), new QuestionOption("B", null), new QuestionOption("C", null)], false)
            ],
            CreatedAt = DateTimeOffset.UtcNow
        };
        registry.Register(entry);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var response = await client.PostAsJsonAsync(
            "/api/route/runs/run-9/questions/abc/answer",
            new TelegramQuestionAnswerRequest(["A, B"], null));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var resolution = await entry.Completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["A", "B"], resolution.Answers[0].SelectedLabels);
    }

    [Fact]
    public async Task AnswerEndpoint_Returns404_WhenRunIdMismatches()
    {
        await using var factory = new RouteFactory(_connectionString);
        var registry = factory.Services.GetRequiredService<IPendingQuestionRegistry>();
        var entry = new PendingQuestionEntry
        {
            QuestionId = "abc",
            RunId = "run-A",
            ToolCallId = "tc",
            AgentId = "jarvis",
            UserId = "u1",
            Channel = ChannelKind.Telegram,
            Questions = [new QuestionDescriptor("Confirm", "Proceed?", "single", [new QuestionOption("Yes", null)], false)],
            CreatedAt = DateTimeOffset.UtcNow
        };
        registry.Register(entry);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var response = await client.PostAsJsonAsync(
            "/api/route/runs/run-B/questions/abc/answer",
            new TelegramQuestionAnswerRequest(["Yes"], null));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private sealed class RouteFactory(string connectionString) : WebApplicationFactory<OpenParrot.Route.Data.RouteDbContext>
    {
        private readonly Dictionary<string, string?> _extra = new();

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
            TestJwtKeys.Configure(builder);
            foreach (var pair in _extra)
            {
                builder.UseSetting(pair.Key, pair.Value);
            }
        }

        public void UseInternalScopes(params string[] scopes)
        {
            _extra["OpenParrot:Security:InternalScopes"] = string.Join(',', scopes);
        }
    }
}
