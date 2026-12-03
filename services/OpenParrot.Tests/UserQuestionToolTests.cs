using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Question;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Tools;
using Xunit;

namespace OpenParrot.Tests;

public sealed class UserQuestionToolTests
{
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task ExecuteAsync_ReturnsUnsupportedChannel_OnSchedule()
    {
        var tool = BuildTool(out _);
        var context = BuildContext(ChannelKind.Schedule, agentId: "jarvis", userId: "u1");

        var resultJson = await tool.ExecuteAsync(context, CancellationToken.None);
        var result = JsonSerializer.Deserialize<UserQuestionResult>(resultJson, WebOptions);

        Assert.Equal("unsupported_channel", result!.Status);
        Assert.Empty(result.Answers);
    }

    [Fact]
    public async Task ExecuteAsync_ResolvesFromRegistryAndEmitsEvents_OnAnswer()
    {
        var tool = BuildTool(out var harness);
        var context = BuildContext(ChannelKind.App, agentId: "jarvis", userId: "u1");

        var toolTask = tool.ExecuteAsync(context, CancellationToken.None);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (harness.Publisher.Questions.Count == 0 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        Assert.NotEmpty(harness.Publisher.Questions);
        var publishedQuestion = harness.Publisher.Questions[0];
        Assert.Equal("jarvis", publishedQuestion.AgentId);
        Assert.Equal("Jarvis", publishedQuestion.AskingAgentDisplayName);
        Assert.Equal("Jarvis", Assert.Single(harness.Publisher.Notifications).AskingAgentDisplayName);
        var questionId = publishedQuestion.QuestionId;

        var resolved = harness.Registry.Resolve(questionId, new UserQuestionResolution(
            UserQuestionStatus.Answered,
            [new UserQuestionAnswer("Confirm", ["Yes"], null)]));
        Assert.True(resolved);

        var resultJson = await toolTask;
        var result = JsonSerializer.Deserialize<UserQuestionResult>(resultJson, WebOptions);

        Assert.Equal("answered", result!.Status);
        Assert.Single(result.Answers);
        Assert.Equal("Yes", result.Answers[0].SelectedLabels.Single());
        Assert.Empty(harness.Registry.SnapshotForCounting());
    }

    [Fact]
    public async Task ExecuteAsync_DelegatedQuestion_PresentsThroughOwnerAndKeepsChildRun()
    {
        var tool = BuildDurableTool(out var harness, out var recorded, interactiveWaitMs: 60_000);
        var context = BuildContext(ChannelKind.Telegram, agentId: "researcher", userId: "u1") with
        {
            DelegationOwnerAgentId = "jarvis"
        };

        var toolTask = tool.ExecuteAsync(context, CancellationToken.None);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while ((harness.Publisher.Questions.Count == 0 ||
                !recorded.Any(r => r.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))) &&
               DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        var question = Assert.Single(harness.Publisher.Questions);
        Assert.Equal("researcher", question.AgentId);
        Assert.Equal("Researcher", question.AskingAgentDisplayName);
        Assert.Equal("jarvis", question.OwnerAgentId);
        Assert.Equal("run-1", question.RunId);
        var notification = Assert.Single(harness.Publisher.Notifications);
        Assert.Equal("researcher", notification.AgentId);
        Assert.Equal("Researcher", notification.AskingAgentDisplayName);
        Assert.Equal("jarvis", notification.OwnerAgentId);

        var pending = Assert.Single(harness.Registry.SnapshotForCounting());
        Assert.Equal("researcher", pending.AgentId);
        Assert.Equal("Researcher", pending.AskingAgentDisplayName);
        Assert.Equal("jarvis", pending.OwnerAgentId);
        Assert.Contains("jarvis", harness.Dispatcher.ResolvedAgentIds);
        Assert.Contains(harness.Dispatcher.Calls, call => call.AgentId == "jarvis" && call.RunId == "run-1");
        Assert.Contains(recorded, request => request.RequestUri!.AbsolutePath == "/api/sessions/jarvis/messages");

        var durableCreate = Assert.Single(recorded, request => request.RequestUri!.AbsolutePath == "/api/questions");
        var createBody = await durableCreate.Content!.ReadAsStringAsync();
        Assert.Contains("\"agentId\":\"researcher\"", createBody);
        Assert.Contains("\"ownerAgentId\":\"jarvis\"", createBody);
        Assert.Contains("\"askingAgentDisplayName\":\"Researcher\"", createBody);

        var messageRequest = Assert.Single(recorded, request => request.RequestUri!.AbsolutePath == "/api/sessions/jarvis/messages");
        var messageBody = await messageRequest.Content!.ReadAsStringAsync();
        var sessionMessage = JsonSerializer.Deserialize<SessionMessage>(messageBody, WebOptions);
        Assert.NotNull(sessionMessage);
        Assert.Contains("\"askingAgentId\":\"researcher\"", sessionMessage.Content);
        Assert.Contains("\"askingAgentDisplayName\":\"Researcher\"", sessionMessage.Content);
        Assert.Contains("\"ownerAgentId\":\"jarvis\"", sessionMessage.Content);

        Assert.True(harness.Registry.Resolve(question.QuestionId, new UserQuestionResolution(
            UserQuestionStatus.Answered,
            [new UserQuestionAnswer("Confirm", ["Yes"], null)])));
        var result = JsonSerializer.Deserialize<UserQuestionResult>(await toolTask, WebOptions);
        Assert.Equal("answered", result!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsTimeout_WhenWindowElapsesAndDurablePersistenceFailed()
    {
        // The harness HTTP client answers 404 to the durable POST /api/questions,
        // so the tool degrades to the legacy in-window timeout for this call.
        var tool = BuildTool(out _, config: new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:UserQuestion:InteractiveWaitMs"] = "200"
            })
            .Build());

        var context = BuildContext(ChannelKind.App, agentId: "jarvis", userId: "u1");
        var resultJson = await tool.ExecuteAsync(context, CancellationToken.None);
        var result = JsonSerializer.Deserialize<UserQuestionResult>(resultJson, WebOptions);

        Assert.Equal("timeout", result!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_HonorsLegacyTimeoutMsAsWindowFallback()
    {
        var tool = BuildTool(out _, config: new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:UserQuestion:TimeoutMs"] = "200"
            })
            .Build());

        var context = BuildContext(ChannelKind.App, agentId: "jarvis", userId: "u1");
        var resultJson = await tool.ExecuteAsync(context, CancellationToken.None);
        var result = JsonSerializer.Deserialize<UserQuestionResult>(resultJson, WebOptions);

        Assert.Equal("timeout", result!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_ThrowsSuspension_WhenWindowElapsesAndQuestionIsDurable()
    {
        var tool = BuildDurableTool(out _, out var recorded, interactiveWaitMs: 200);
        var context = BuildContext(ChannelKind.App, agentId: "jarvis", userId: "u1");

        var ex = await Assert.ThrowsAsync<RunSuspendedForUserInputException>(
            async () => await tool.ExecuteAsync(context, CancellationToken.None));

        Assert.Equal("call-1", ex.ToolCallId);
        Assert.Equal("user_question", ex.ToolName);
        // Durable create, then the suspend marker.
        Assert.Contains(recorded, r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/api/questions");
        Assert.Contains(recorded, r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith($"/api/questions/{ex.QuestionId}/suspend", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_ThrowsSuspension_OnShutdown_WhenDurable()
    {
        var tool = BuildDurableTool(out _, out _, interactiveWaitMs: 60_000);
        var context = BuildContext(ChannelKind.App, agentId: "jarvis", userId: "u1");

        using var shutdownCts = new CancellationTokenSource();
        var toolTask = Assert.ThrowsAsync<RunSuspendedForUserInputException>(
            async () => await tool.ExecuteAsync(context, shutdownCts.Token));
        await Task.Delay(100);
        shutdownCts.Cancel();

        var ex = await toolTask;
        Assert.NotNull(ex.QuestionId);
    }

    [Fact]
    public async Task ExecuteAsync_Schedule_SuspendsImmediately_WhenFlagOnAndDurable()
    {
        var tool = BuildDurableTool(out var harness, out var recorded, interactiveWaitMs: 60_000, extraConfig: new Dictionary<string, string?>
        {
            ["OpenParrot:UserQuestion:EnableScheduleQuestions"] = "true"
        });
        var context = BuildContext(ChannelKind.Schedule, agentId: "jarvis", userId: "u1");

        var ex = await Assert.ThrowsAsync<RunSuspendedForUserInputException>(
            async () => await tool.ExecuteAsync(context, CancellationToken.None));

        // Durable row, question message on Schedule + App mirror, suspend marker.
        Assert.Contains(recorded, r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/api/questions");
        Assert.Equal(2, recorded.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)));
        Assert.Contains(recorded, r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith($"/api/questions/{ex.QuestionId}/suspend", StringComparison.Ordinal));
        // No in-process wait: nothing is registered.
        Assert.Empty(harness.Registry.SnapshotForCounting());
        Assert.Single(harness.Publisher.Questions);
    }

    [Fact]
    public async Task ExecuteAsync_Schedule_FallsBackToUnsupportedChannel_WhenDurablePersistenceFails()
    {
        // BuildTool's HTTP handler answers 404, so the durable create fails and
        // the flagged Schedule path must degrade to the legacy soft no-op.
        var tool = BuildTool(out _, config: new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:UserQuestion:EnableScheduleQuestions"] = "true"
            })
            .Build());
        var context = BuildContext(ChannelKind.Schedule, agentId: "jarvis", userId: "u1");

        var resultJson = await tool.ExecuteAsync(context, CancellationToken.None);
        var result = JsonSerializer.Deserialize<UserQuestionResult>(resultJson, WebOptions);

        Assert.Equal("unsupported_channel", result!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_ThrowsCancelled_WhenUserStopsTheRun()
    {
        var tool = BuildDurableTool(out var harness, out _, interactiveWaitMs: 60_000);
        var context = BuildContext(ChannelKind.App, agentId: "jarvis", userId: "u1");

        var toolTask = Assert.ThrowsAsync<RunCancelledByUserException>(
            async () => await tool.ExecuteAsync(context, CancellationToken.None));

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (harness.Registry.SnapshotForCounting().Count == 0 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        var entry = harness.Registry.SnapshotForCounting().Single();
        harness.Registry.Resolve(entry.QuestionId, new UserQuestionResolution(UserQuestionStatus.Cancelled, []));

        var ex = await toolTask;
        Assert.Equal(entry.QuestionId, ex.QuestionId);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsTooManyQuestions()
    {
        var tool = BuildTool(out _);
        var context = BuildContext(ChannelKind.App, agentId: "jarvis", userId: "u1");
        var args = JsonSerializer.Serialize(new
        {
            questions = Enumerable.Range(0, 9).Select(i => new { header = $"H{i}", question = $"Q{i}?", type = "open" }).ToArray()
        });
        context = context with { ArgumentsJson = args };

        await Assert.ThrowsAsync<ToolUsageException>(async () => await tool.ExecuteAsync(context, CancellationToken.None));
    }

    [Fact]
    public async Task ExecuteAsync_RejectsSingleSelectWithEmptyOptions()
    {
        var tool = BuildTool(out _);
        var context = BuildContext(ChannelKind.App, agentId: "jarvis", userId: "u1");
        var args = JsonSerializer.Serialize(new
        {
            questions = new[] { new { header = "Pick", question = "Which?", type = "single", options = Array.Empty<object>() } }
        });
        context = context with { ArgumentsJson = args };

        await Assert.ThrowsAsync<ToolUsageException>(async () => await tool.ExecuteAsync(context, CancellationToken.None));
    }

    [Fact]
    public async Task ExecuteAsync_HonorsConfiguredMaxQuestionsPerCall()
    {
        var tool = BuildTool(out _, config: new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:UserQuestion:MaxQuestionsPerCall"] = "2"
            })
            .Build());
        var context = BuildContext(ChannelKind.App, agentId: "jarvis", userId: "u1");
        var args = JsonSerializer.Serialize(new
        {
            questions = Enumerable.Range(0, 3).Select(i => new { header = $"H{i}", question = $"Q{i}?", type = "open" }).ToArray()
        });
        context = context with { ArgumentsJson = args };

        var ex = await Assert.ThrowsAsync<ToolUsageException>(async () => await tool.ExecuteAsync(context, CancellationToken.None));
        Assert.Contains("supports at most 2 questions per call", ex.Message);
    }

    [Fact]
    public async Task ExecuteAsync_HonorsConfiguredMaxOptionsPerQuestion()
    {
        var tool = BuildTool(out _, config: new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:UserQuestion:MaxOptionsPerQuestion"] = "1"
            })
            .Build());
        var context = BuildContext(ChannelKind.App, agentId: "jarvis", userId: "u1");
        var args = JsonSerializer.Serialize(new
        {
            questions = new[] { new { header = "Pick", question = "Which?", type = "single", options = new[] { new { label = "Yes" }, new { label = "No" } } } }
        });
        context = context with { ArgumentsJson = args };

        var ex = await Assert.ThrowsAsync<ToolUsageException>(async () => await tool.ExecuteAsync(context, CancellationToken.None));
        Assert.Contains("supports at most 1 options per question", ex.Message);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsWhenMaxPendingPerRunExceeded()
    {
        var tool = BuildTool(out var harness, config: new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:UserQuestion:MaxPendingPerRun"] = "1"
            })
            .Build());
        var context = BuildContext(ChannelKind.App, agentId: "jarvis", userId: "u1");

        // First call: registers the first pending entry (under the cap).
        var firstTask = tool.ExecuteAsync(context, CancellationToken.None);
        var firstDeadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (harness.Registry.SnapshotForCounting().Count == 0 && DateTimeOffset.UtcNow < firstDeadline)
        {
            await Task.Delay(20);
        }
        Assert.Single(harness.Registry.SnapshotForCounting());

        // Second call on the same run: should throw because the cap is 1.
        var args = JsonSerializer.Serialize(new
        {
            questions = new[] { new { header = "Second", question = "Again?", type = "open" } }
        });
        var secondContext = context with { ToolCallId = "call-2", ArgumentsJson = args };

        var ex = await Assert.ThrowsAsync<ToolUsageException>(async () => await tool.ExecuteAsync(secondContext, CancellationToken.None));
        Assert.Contains("already pending", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secondContext.RunId, ex.Message, StringComparison.Ordinal);

        // Cleanup: resolve the first one so the harness doesn't leak.
        var first = harness.Registry.SnapshotForCounting().Single();
        harness.Registry.Resolve(first.QuestionId, new UserQuestionResolution(UserQuestionStatus.Answered, []));
        var firstResult = await firstTask;
        Assert.Equal("answered", JsonSerializer.Deserialize<UserQuestionResult>(firstResult, WebOptions)!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_ResolveLimitsFallsBackToDefaults()
    {
        var tool = BuildTool(out _);
        // Default config (no UserQuestion keys) → 8, 10, 4, 600_000.
        var context = BuildContext(ChannelKind.App, agentId: "jarvis", userId: "u1");
        var nineQuestions = JsonSerializer.Serialize(new
        {
            questions = Enumerable.Range(0, 9).Select(i => new { header = $"H{i}", question = $"Q{i}?", type = "open" }).ToArray()
        });
        var contextNine = context with { ArgumentsJson = nineQuestions };
        var ex = await Assert.ThrowsAsync<ToolUsageException>(() => tool.ExecuteAsync(contextNine, CancellationToken.None));
        Assert.Contains("supports at most 8 questions per call", ex.Message);
    }

    [Fact]
    public void ChannelQuestionDispatcher_BuildsInlineKeyboardForSingleChoice()
    {
        var questions = new List<QuestionDescriptor>
        {
            new("Confirm", "Proceed?", "single", [
                new QuestionOption("Yes", null),
                new QuestionOption("No", null)
            ], false)
        };
        var (text, _) = ChannelQuestionDispatcher.BuildTelegramPayload(questions, "q1");
        Assert.Contains("1. Confirm", text);
        Assert.Contains("Proceed?", text);
        Assert.Contains("Yes", text);
    }

    [Fact]
    public void ChannelQuestionDispatcher_AddsDoneRowForMultipleChoice()
    {
        var questions = new List<QuestionDescriptor>
        {
            new("Tags", "Pick tags", "multiple", [
                new QuestionOption("A", null),
                new QuestionOption("B", null)
            ], true)
        };
        var (_, markup) = ChannelQuestionDispatcher.BuildTelegramPayload(questions, "q1");
        var json = JsonSerializer.Serialize(markup);
        Assert.Contains("Done", json);
        Assert.Contains("Type your own answer", json);
    }

    private sealed record Harness(PendingQuestionRegistry Registry, RecordingPublisher Publisher, RecordingDispatcher Dispatcher);

    private static UserQuestionTool BuildTool(out Harness harness, IConfiguration? config = null)
    {
        var registry = new PendingQuestionRegistry(NullLogger<PendingQuestionRegistry>.Instance);
        var publisher = new RecordingPublisher();
        var dispatcher = new RecordingDispatcher();
        var (httpClient, _) = BuildHttpClient(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var tool = new UserQuestionTool(
            registry,
            publisher,
            dispatcher,
            new SingleClientFactory(httpClient),
            config ?? new ConfigurationBuilder().Build(),
            NullLogger<UserQuestionTool>.Instance);
        harness = new Harness(registry, publisher, dispatcher);
        return tool;
    }

    /// <summary>
    /// Tool whose Session HTTP calls succeed, so the durable question row
    /// "persists" and window elapse suspends instead of timing out.
    /// </summary>
    private static UserQuestionTool BuildDurableTool(
        out Harness harness,
        out List<HttpRequestMessage> recorded,
        int interactiveWaitMs,
        IDictionary<string, string?>? extraConfig = null)
    {
        var registry = new PendingQuestionRegistry(NullLogger<PendingQuestionRegistry>.Instance);
        var publisher = new RecordingPublisher();
        var dispatcher = new RecordingDispatcher();
        var (httpClient, requests) = BuildHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
        });
        var settings = new Dictionary<string, string?>
        {
            ["OpenParrot:UserQuestion:InteractiveWaitMs"] = interactiveWaitMs.ToString()
        };
        if (extraConfig is not null)
        {
            foreach (var pair in extraConfig)
            {
                settings[pair.Key] = pair.Value;
            }
        }
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
        var tool = new UserQuestionTool(
            registry,
            publisher,
            dispatcher,
            new SingleClientFactory(httpClient),
            config,
            NullLogger<UserQuestionTool>.Instance);
        harness = new Harness(registry, publisher, dispatcher);
        recorded = requests;
        return tool;
    }

    private static ToolContext BuildContext(ChannelKind channel, string agentId, string userId)
    {
        var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.All.First(t => t.Name == "user_question");
        return new ToolContext(
            AgentId: agentId,
            UserId: userId,
            Channel: channel,
            RunId: "run-1",
            ToolCallId: "call-1",
            AgentConfig: new AgentRuntimeConfig(
                Provider: LlmProviderKind.OpenAI,
                Model: "gpt-4o-mini",
                ToolAllowlist: [],
                MaxToolIterations: 3,
                AllowedToolRiskLevels: [])
            {
                DisplayName = agentId == "researcher" ? "Researcher" : "Jarvis"
            },
            Tool: tool,
            ArgumentsJson: JsonSerializer.Serialize(new
            {
                questions = new[]
                {
                    new { header = "Confirm", question = "Proceed?", type = "single", options = new[] { new { label = "Yes" }, new { label = "No" } } }
                }
            }),
            SessionBaseUrl: "http://localhost:5093",
            ConnectBaseUrl: "http://localhost:5091");
    }

    private static (HttpClient, List<HttpRequestMessage> Recorded) BuildHttpClient(Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        var recorded = new List<HttpRequestMessage>();
        var client = new HttpClient(new RecordingHandler(request =>
        {
            recorded.Add(request);
            return handler(request);
        }))
        {
            BaseAddress = new Uri("http://localhost:5093")
        };
        return (client, recorded);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(_handler(request));
    }

    private sealed class SingleClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;
        public SingleClientFactory(HttpClient client) => _client = client;
        public HttpClient CreateClient(string name) => _client;
    }

    private sealed class RecordingPublisher : IQuestionEventPublisher
    {
        public List<AgentQuestionPayload> Questions { get; } = new();
        public List<AgentQuestionNotificationPayload> Notifications { get; } = new();

        public void PublishQuestion(AgentQuestionPayload payload) => Questions.Add(payload);
        public void PublishNotification(AgentQuestionNotificationPayload payload) => Notifications.Add(payload);
    }

    private sealed class RecordingDispatcher : IChannelQuestionDispatcher
    {
        public List<(ChannelKind Channel, string RunId, string AgentId, string QuestionId, IReadOnlyList<QuestionDescriptor> Questions)> Calls { get; } = new();
        public List<string> ResolvedAgentIds { get; } = new();
        public long? ResolveTelegramChatIdForUser(string agentId, string userId)
        {
            ResolvedAgentIds.Add(agentId);
            return 12345L;
        }
        public Task<bool> DispatchAsync(ChannelKind channel, string runId, string agentId, string userId, long chatId, IReadOnlyList<QuestionDescriptor> questions, string questionId, CancellationToken cancellationToken)
        {
            Calls.Add((channel, runId, agentId, questionId, questions));
            return Task.FromResult(true);
        }
    }
}
