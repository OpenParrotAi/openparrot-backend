using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Question;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

/// <summary>
/// Plan-cancel question cleanup: cancelling a delegation plan must resolve its
/// waiting questions and finalize the suspended runs, so a late answer cannot
/// ghost-resume the cancelled plan.
/// </summary>
[Collection("postgres")]
public sealed class DurableQuestionCoordinatorTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string PlanId = "plan-1";

    private RouteDbContext _dbContext = null!;

    public async Task InitializeAsync()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("durable-question");
        var options = new DbContextOptionsBuilder<RouteDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        _dbContext = new RouteDbContext(options);
        await _dbContext.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await _dbContext.DisposeAsync();
    }

    private static string PendingListJson(string questionId, string runId) => $$"""
        {
          "items": [
            {
              "questionId": "{{questionId}}",
              "runId": "{{runId}}",
              "toolCallId": "tc-1",
              "agentId": "jarvis",
              "userId": "u-1",
              "channel": "App",
              "questions": [
                { "header": "Confirm", "question": "Proceed?", "type": "open", "options": null, "allowCustom": false }
              ],
              "state": "Pending",
              "createdAt": "2026-07-18T10:00:00Z",
              "workflowPlanId": "plan-1"
            }
          ]
        }
        """;

    private (DurableQuestionCoordinator Coordinator, PendingQuestionRegistry Registry, List<HttpRequestMessage> Recorded) Build(
        HttpStatusCode resolveStatus = HttpStatusCode.OK,
        string questionId = "q-1",
        string runId = "run-1")
    {
        var recorded = new List<HttpRequestMessage>();
        var handler = new RecordingHandler(request =>
        {
            recorded.Add(request);
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/api/questions")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(PendingListJson(questionId, runId), System.Text.Encoding.UTF8, "application/json")
                };
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/resolve", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(resolveStatus)
                {
                    Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            };
        });
        var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5093") };

        var registry = new PendingQuestionRegistry(NullLogger<PendingQuestionRegistry>.Instance);
        var coordinator = new DurableQuestionCoordinator(
            new RouteQueue(_dbContext),
            new SingleClientFactory(client),
            new ConfigurationBuilder().Build(),
            runEventHub: null,
            registry,
            NullLogger<DurableQuestionCoordinator>.Instance);
        return (coordinator, registry, recorded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkflowQuestionContinuation_RestoresNodeContextAndArtifactScope(bool skip)
    {
        var suffix = skip ? "skip" : "answer";
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-question-workflow-{Guid.NewGuid():N}");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Tools:WorkspaceRoot"] = workspaceRoot
            })
            .Build();
        var workspaceGuard = new OpenParrot.Route.Services.Tools.Workspace.WorkspacePathGuard(config);
        var artifactStore = new WorkflowArtifactStore(workspaceGuard);
        var store = new DelegationPlanStore(_dbContext);
        var plan = new DelegationPlanEntity
        {
            PlanId = $"plan-question-context-{suffix}",
            OwnerAgentId = "jarvis",
            OwnerUserId = "u-1",
            Channel = (int)ChannelKind.App,
            Status = DelegationPlanStatus.Running.ToString(),
            UserPromptSnapshot = "Bitte analysieren.",
            Input = "Deutsch beibehalten.",
            CreatedAt = DateTimeOffset.UtcNow
        };
        var node = new DelegationNodeEntity
        {
            PlanId = plan.PlanId,
            NodeId = "node-current",
            TargetAgentId = "jarvis",
            Task = "Erstelle die Analyse.",
            DependsOnJson = "[]",
            Status = DelegationNodeStatus.WaitingForInput.ToString()
        };

        try
        {
            await store.CreatePlanAsync(plan, [node], CancellationToken.None);
            await artifactStore.EnsurePlanInitializedAsync(plan, CancellationToken.None);
            await artifactStore.PrepareNodeAsync(plan, node, [], CancellationToken.None);
            var services = new ServiceCollection();
            services.AddSingleton<IDelegationPlanStore>(store);
            await using var provider = services.BuildServiceProvider();
            var registry = new PendingQuestionRegistry(NullLogger<PendingQuestionRegistry>.Instance);
            var coordinator = new DurableQuestionCoordinator(
                new RouteQueue(_dbContext),
                new SingleClientFactory(new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)))),
                config,
                runEventHub: null,
                registry,
                NullLogger<DurableQuestionCoordinator>.Instance,
                provider.GetRequiredService<IServiceScopeFactory>(),
                artifactStore);
            var question = new PendingQuestionRecord(
                $"q-workflow-{suffix}",
                $"run-workflow-{suffix}",
                "call-question",
                "jarvis",
                "u-1",
                ChannelKind.App,
                [new QuestionDescriptor("Format", "Welches Format?", "open", null, false)],
                skip ? PendingQuestionState.Dismissed : PendingQuestionState.Answered,
                DateTimeOffset.UtcNow,
                Answers: skip ? null : [new UserQuestionAnswer("Format", [], "Markdown")],
                WorkflowPlanId: plan.PlanId,
                WorkflowNodeId: node.NodeId,
                OwnerAgentId: "jarvis");

            var enqueued = await coordinator.EnqueueContinuationAsync(
                question,
                skip
                    ? UserQuestionContinuationMessageBuilder.BuildDismissed(question)
                    : UserQuestionContinuationMessageBuilder.BuildAnswered(question, question.Answers!),
                $"question-workflow-resume-{suffix}",
                CancellationToken.None);

            Assert.True(enqueued);
            var queued = await _dbContext.QueueItems.AsNoTracking()
                .SingleAsync(item => item.WorkflowPlanId == plan.PlanId);
            Assert.Equal(plan.PlanId, queued.WorkflowArtifactPlanId);
            Assert.Equal(node.NodeId, queued.WorkflowArtifactNodeId);
            Assert.Contains(
                skip ? "route-prompts/v2:QuestionSkipped" : "route-prompts/v2:QuestionAnswered",
                queued.Message,
                StringComparison.Ordinal);
            Assert.Contains("## Original workflow-node context", queued.Message, StringComparison.Ordinal);
            Assert.Contains("Erstelle die Analyse.", queued.Message, StringComparison.Ordinal);
            Assert.Contains("Deutsch beibehalten.", queued.Message, StringComparison.Ordinal);
            Assert.Contains("Current node output directory", queued.Message, StringComparison.Ordinal);
            Assert.Contains(
                skip ? "reasonable assumptions" : "Markdown",
                queued.Message,
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(workspaceRoot))
            {
                Directory.Delete(workspaceRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CancelPlanQuestions_FinalizesSuspendedRun_OnDurablePath()
    {
        var (coordinator, _, recorded) = Build();

        var cancelled = await coordinator.CancelPlanQuestionsAsync(PlanId, CancellationToken.None);

        Assert.Equal(1, cancelled);
        Assert.Contains(recorded, r =>
            r.Method == HttpMethod.Get
            && r.RequestUri!.PathAndQuery.Contains($"workflowPlanId={PlanId}", StringComparison.Ordinal));
        Assert.Contains(recorded, r =>
            r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/api/questions/q-1/resolve");
        Assert.Contains(recorded, r =>
            r.Method == HttpMethod.Put && r.RequestUri!.AbsolutePath == "/api/runs/run-1");
    }

    [Fact]
    public async Task CancelPlanQuestions_UnblocksInWindowRun_OnFastPath()
    {
        var (coordinator, registry, recorded) = Build();
        var entry = new PendingQuestionEntry
        {
            QuestionId = "q-1",
            RunId = "run-1",
            ToolCallId = "tc-1",
            AgentId = "jarvis",
            UserId = "u-1",
            Channel = ChannelKind.App,
            Questions = [],
            CreatedAt = DateTimeOffset.UtcNow
        };
        registry.Register(entry);

        var cancelled = await coordinator.CancelPlanQuestionsAsync(PlanId, CancellationToken.None);

        Assert.Equal(1, cancelled);
        // The blocked tool gets the Cancelled resolution and the orchestrator
        // finalizes the run itself — no direct run update happens here.
        var resolution = await entry.Completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UserQuestionStatus.Cancelled, resolution.Status);
        Assert.DoesNotContain(recorded, r => r.Method == HttpMethod.Put && r.RequestUri!.AbsolutePath.StartsWith("/api/runs/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancelPlanQuestions_SkipsQuestion_WhenConcurrentResolutionWon()
    {
        var (coordinator, _, recorded) = Build(resolveStatus: HttpStatusCode.Conflict);

        var cancelled = await coordinator.CancelPlanQuestionsAsync(PlanId, CancellationToken.None);

        Assert.Equal(0, cancelled);
        Assert.DoesNotContain(recorded, r => r.Method == HttpMethod.Put && r.RequestUri!.AbsolutePath.StartsWith("/api/runs/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DurableAnswer_WritesToOwnerSession_AndContinuesOnlyAskingChild()
    {
        var (coordinator, _, recorded) = Build();
        var record = new PendingQuestionRecord(
            QuestionId: "q-owner",
            RunId: "run-child",
            ToolCallId: "tc-owner",
            AgentId: "researcher",
            UserId: "u-1",
            Channel: ChannelKind.Telegram,
            Questions: [new QuestionDescriptor("Confirm", "Proceed?", "open", null, true)],
            State: PendingQuestionState.Pending,
            CreatedAt: DateTimeOffset.UtcNow,
            CorrelationId: "delegation-1",
            WorkflowPlanId: "plan-owner",
            WorkflowNodeId: "node-child",
            JobId: "job-1",
            OwnerAgentId: "jarvis");
        var answers = new[] { new UserQuestionAnswer("Confirm", [], "yes") };

        await coordinator.PersistUserAnswerMessageAsync(record, "answered", answers, CancellationToken.None);
        Assert.True(await coordinator.EnqueueContinuationAsync(record, "continue child", "uq-resume-q-owner", CancellationToken.None));
        Assert.True(await coordinator.EnqueueContinuationAsync(record, "continue child", "uq-resume-q-owner", CancellationToken.None));

        Assert.Contains(recorded, request => request.RequestUri!.AbsolutePath == "/api/sessions/jarvis/messages");
        var queued = Assert.Single(await _dbContext.QueueItems.AsNoTracking().ToListAsync());
        Assert.Equal("researcher", queued.AgentId);
        Assert.Equal("jarvis", queued.DelegationOwnerAgentId);
        Assert.Equal("delegation-1", queued.CorrelationId);
        Assert.Equal("plan-owner", queued.WorkflowPlanId);
        Assert.Equal("node-child", queued.WorkflowNodeId);
        Assert.Equal("job-1", queued.JobId);
        Assert.Equal((int)ChannelKind.Telegram, queued.Channel);
        Assert.False(queued.PersistRequestMessageToSession);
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
}
