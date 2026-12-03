using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Archive;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Delegation;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Search;
using OpenParrot.Route.Services.Tools.Workspace;
using OpenParrot.Route.Services.Tools.Workspace.Tools;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Tools.Search;
using Xunit;

namespace OpenParrot.Tests;

public sealed class DelegationPlanValidatorTests
{
    [Fact]
    public void EmptyPlan_IsRejected()
    {
        var error = DelegationPlanValidator.Validate(new DelegationPlanSubmission([]), "jarvis", ["scribe"]);
        Assert.NotNull(error);
    }

    [Fact]
    public void DuplicateNodeId_IsRejected()
    {
        var sub = new DelegationPlanSubmission([
            new("research", "scribe", "task one"),
            new("research", "scribe", "task two"),
        ]);
        var error = DelegationPlanValidator.Validate(sub, "jarvis", ["scribe"]);
        Assert.Equal(WorkflowNodeNameValidator.DuplicateError, error);
    }

    [Fact]
    public void NodeNames_AreUniqueIgnoringCase()
    {
        var sub = new DelegationPlanSubmission([
            new("research", "scribe", "task one"),
            new("Research", "scribe", "task two"),
        ]);
        var error = DelegationPlanValidator.Validate(sub, "jarvis", ["scribe"]);
        Assert.Equal(WorkflowNodeNameValidator.DuplicateError, error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Research")]
    [InlineData("research_notes")]
    [InlineData("research notes")]
    [InlineData("research\n")]
    [InlineData("research--notes")]
    [InlineData("-research")]
    [InlineData("research-")]
    [InlineData("research.notes")]
    public void NonCanonicalNodeName_IsRejected(string nodeName)
    {
        var sub = new DelegationPlanSubmission([new(nodeName, "scribe", "task")]);
        var error = DelegationPlanValidator.Validate(sub, "jarvis", ["scribe"]);
        Assert.Equal(WorkflowNodeNameValidator.FormatError, error);
    }

    [Fact]
    public void NodeNameLongerThan64Characters_IsRejected()
    {
        var sub = new DelegationPlanSubmission([new(new string('a', 65), "scribe", "task")]);
        var error = DelegationPlanValidator.Validate(sub, "jarvis", ["scribe"]);
        Assert.Equal(WorkflowNodeNameValidator.FormatError, error);
    }

    [Fact]
    public void TargetNotInAllowlist_IsRejected()
    {
        var sub = new DelegationPlanSubmission([new("research", "stranger", "task")]);
        var error = DelegationPlanValidator.Validate(sub, "jarvis", ["scribe"]);
        Assert.Contains("not in the delegation allowlist", error);
    }

    [Fact]
    public void SelfDelegation_IsRejected()
    {
        var sub = new DelegationPlanSubmission([new("research", "jarvis", "task")]);
        var error = DelegationPlanValidator.Validate(sub, "jarvis", ["jarvis"]);
        Assert.Contains("Self-delegation", error);
    }

    [Fact]
    public void UnknownDependency_IsRejected()
    {
        var sub = new DelegationPlanSubmission([
            new("research", "scribe", "task", DependsOn: ["missing"]),
        ]);
        var error = DelegationPlanValidator.Validate(sub, "jarvis", ["scribe"]);
        Assert.Contains("unknown node 'missing'", error);
    }

    [Fact]
    public void Cycle_IsRejected()
    {
        var sub = new DelegationPlanSubmission([
            new("research", "scribe", "t", DependsOn: ["summary"]),
            new("summary", "scribe", "t", DependsOn: ["research"]),
        ]);
        var error = DelegationPlanValidator.Validate(sub, "jarvis", ["scribe"]);
        Assert.Contains("cycle", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidDag_IsAccepted()
    {
        var sub = new DelegationPlanSubmission([
            new("concept", "scribe", "concept"),
            new("research", "researcher", "tech"),
            new("synthesis", "synthesizer", "expose", DependsOn: ["concept", "research"]),
        ], FinalNodeId: "synthesis");
        var error = DelegationPlanValidator.Validate(sub, "jarvis", ["scribe", "researcher", "synthesizer"]);
        Assert.Null(error);
    }

    [Fact]
    public void UnknownFinalNodeId_IsRejected()
    {
        var sub = new DelegationPlanSubmission([new("research", "scribe", "t")], FinalNodeId: "missing");
        var error = DelegationPlanValidator.Validate(sub, "jarvis", ["scribe"]);
        Assert.Contains("finalNodeId", error);
    }

    [Fact]
    public void MultipleOutputNodes_AreAcceptedAndCanonicalizedInNodeOrder()
    {
        var nodes = new DelegationPlanNodeSubmission[]
        {
            new("research", "scribe", "t"),
            new("analysis", "scribe", "t"),
            new("notes", "scribe", "t"),
        };
        var resolution = DelegationPlanTemplateValidator.ResolveOutputNodes(
            null,
            ["notes", "research"],
            nodes);

        Assert.True(resolution.IsValid);
        Assert.Equal(["research", "notes"], resolution.OutputNodeIds);
        Assert.Null(DelegationPlanValidator.Validate(
            new DelegationPlanSubmission(nodes, OutputNodeIds: ["notes", "research"]),
            "jarvis",
            ["scribe"]));
    }

    [Fact]
    public void OmittedOutputSelection_InfersEveryDagSink()
    {
        var nodes = new DelegationPlanNodeSubmission[]
        {
            new("source", "scribe", "t"),
            new("report", "scribe", "t", DependsOn: ["source"]),
            new("dataset", "scribe", "t", DependsOn: ["source"]),
        };

        var resolution = DelegationPlanTemplateValidator.ResolveOutputNodes(null, null, nodes);

        Assert.True(resolution.IsValid);
        Assert.Equal(["report", "dataset"], resolution.OutputNodeIds);
    }

    [Fact]
    public void InvalidOutputSelections_AreRejected()
    {
        var nodes = new DelegationPlanNodeSubmission[]
        {
            new("research", "scribe", "t"),
            new("report", "scribe", "t"),
        };

        Assert.Equal(DelegationPlanTemplateValidator.EmptyOutputNodesError,
            DelegationPlanTemplateValidator.ResolveOutputNodes(null, [], nodes).Error);
        Assert.Equal(DelegationPlanTemplateValidator.DuplicateOutputNodeError,
            DelegationPlanTemplateValidator.ResolveOutputNodes(null, ["research", "research"], nodes).Error);
        Assert.Equal(DelegationPlanTemplateValidator.UnknownOutputNodeError,
            DelegationPlanTemplateValidator.ResolveOutputNodes(null, ["missing"], nodes).Error);
        Assert.Equal(DelegationPlanTemplateValidator.ConflictingOutputNodesError,
            DelegationPlanTemplateValidator.ResolveOutputNodes("research", ["research", "report"], nodes).Error);
    }
}

public sealed class DelegationPlanTemplateValidatorNodeTargetTests
{
    [Fact]
    public void SelfDelegation_IsRejected()
    {
        var error = DelegationPlanTemplateValidator.GetNodeTargetValidationError(
            "jarvis", [new("B", "jarvis", "task")], ["jarvis"]);
        Assert.Contains("Self-delegation is not allowed.", error);
    }

    [Fact]
    public void TargetNotInAllowlist_IsRejected()
    {
        var error = DelegationPlanTemplateValidator.GetNodeTargetValidationError(
            "jarvis", [new("B", "stranger", "task")], ["scribe"]);
        Assert.Contains("not in the delegation allowlist", error);
    }

    [Fact]
    public void EmptyAllowlist_RejectsEveryTarget()
    {
        var error = DelegationPlanTemplateValidator.GetNodeTargetValidationError(
            "jarvis", [new("B", "scribe", "task")], []);
        Assert.Contains("not in the delegation allowlist", error);
    }

    [Fact]
    public void AllowlistMatch_IsCaseInsensitive()
    {
        var error = DelegationPlanTemplateValidator.GetNodeTargetValidationError(
            "jarvis", [new("B", "Scribe", "task")], ["scribe"]);
        Assert.Null(error);
    }

    [Fact]
    public void AllowlistedTargets_AreAccepted()
    {
        var error = DelegationPlanTemplateValidator.GetNodeTargetValidationError(
            "jarvis",
            [new("B", "scribe", "task"), new("C", "researcher", "task")],
            ["scribe", "researcher"]);
        Assert.Null(error);
    }

    [Fact]
    public void NullOrEmptyNodes_AreAccepted()
    {
        Assert.Null(DelegationPlanTemplateValidator.GetNodeTargetValidationError("jarvis", null, ["scribe"]));
        Assert.Null(DelegationPlanTemplateValidator.GetNodeTargetValidationError("jarvis", [], ["scribe"]));
    }
}

[Collection("postgres")]
public sealed class PlanSchedulerFanoutFanInTests(PostgresFixture postgres)
{
    private const string FinalUserResponseStartMarker = "<<OPENPARROT_FINAL_USER_RESPONSE>>";
    private const string FinalUserResponseEndMarker = "<<END_OPENPARROT_FINAL_USER_RESPONSE>>";

    [Fact]
    public async Task AgentDelegate_Standalone_QueuesWithoutPlanStateOrArtifacts()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("plan");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-plan-placeholder-workspace-{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        AddWorkflowArtifactServices(services, workspaceRoot);
        services.AddScoped<RouteQueue>();
        services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
        services.AddSingleton<IRunCompletedNotifier, RunCompletedNotifier>();
        services.AddSingleton<PlanScheduler>();

        await using var provider = services.BuildServiceProvider();
        try
        {
            using (var scope = provider.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
            }

            var httpClientFactory = new RecordingDelegationHttpClientFactory();
            var tool = CreateAgentDelegateTool(provider, httpClientFactory);
            var context = CreateAgentDelegateContext(
                """
                {
                  "targetAgentId": "synthesizer",
                  "task": "Synthesize the repository summary."
                }
                """);

            var resultJson = await tool.ExecuteAsync(context, CancellationToken.None);

            using var resultDocument = JsonDocument.Parse(resultJson);
            var result = resultDocument.RootElement;
            var delegationId = result.GetProperty("delegationId").GetString();
            Assert.True(Guid.TryParseExact(delegationId, "N", out _));
            Assert.Equal("completed", result.GetProperty("status").GetString());
            Assert.True(!result.TryGetProperty("planId", out var resultPlanId) || resultPlanId.ValueKind == JsonValueKind.Null);
            Assert.True(!result.TryGetProperty("nodeId", out var resultNodeId) || resultNodeId.ValueKind == JsonValueKind.Null);

            using var verificationScope = provider.CreateScope();
            var db = verificationScope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.Empty(await db.DelegationPlans.AsNoTracking().ToListAsync());
            Assert.Empty(await db.DelegationNodes.AsNoTracking().ToListAsync());
            Assert.Empty(await db.QueueItems.AsNoTracking().ToListAsync());
            Assert.False(Directory.Exists(Path.Combine(workspaceRoot, "data", "route", "workflow-runs")));
            Assert.Single(httpClientFactory.Requests, request =>
                request.Method == HttpMethod.Post && request.Path == "/api/route");
        }
        finally
        {            if (Directory.Exists(workspaceRoot))
            {
                Directory.Delete(workspaceRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AgentDelegationPlan_OneNode_CreatesPersistedStateAndWorkflowArtifacts()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("plan");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-one-node-plan-workspace-{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        AddWorkflowArtifactServices(services, workspaceRoot);
        services.AddScoped<RouteQueue>();
        services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
        services.AddSingleton<IRunCompletedNotifier, RunCompletedNotifier>();
        services.AddSingleton<PlanScheduler>();

        await using var provider = services.BuildServiceProvider();
        try
        {
            using (var scope = provider.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
            }

            var httpClientFactory = new RecordingDelegationHttpClientFactory();
            var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
            var tool = new AgentDelegationPlanTool(
                httpClientFactory,
                provider.GetRequiredService<IConfiguration>(),
                new DelegationPlanDocumentBuilder(
                    scopeFactory,
                    provider.GetRequiredService<IWorkflowArtifactStore>()),
                scopeFactory,
                provider.GetRequiredService<PlanScheduler>());
            var invalidContext = CreateAgentDelegationPlanContext(
                """
                {
                  "nodes": [
                    {
                      "nodeId": "Summary Result",
                      "targetAgentId": "synthesizer",
                      "task": "Synthesize the repository summary."
                    }
                  ],
                  "finalNodeId": "Summary Result"
                }
                """);
            var invalidError = await Assert.ThrowsAsync<InvalidOperationException>(
                () => tool.ExecuteAsync(invalidContext, CancellationToken.None));
            Assert.Equal(WorkflowNodeNameValidator.FormatError, invalidError.Message);

            var context = CreateAgentDelegationPlanContext(
                """
                {
                  "nodes": [
                    {
                      "nodeId": "summary",
                      "targetAgentId": "synthesizer",
                      "task": "Synthesize the repository summary."
                    }
                  ],
                  "finalNodeId": "summary"
                }
                """) with { DelegationOwnerAgentId = "jarvis" };

            var resultJson = await tool.ExecuteAsync(context, CancellationToken.None);

            using var resultDocument = JsonDocument.Parse(resultJson);
            var planId = resultDocument.RootElement.GetProperty("planId").GetString();
            Assert.True(Guid.TryParseExact(planId, "N", out _));

            using var verificationScope = provider.CreateScope();
            var db = verificationScope.ServiceProvider.GetRequiredService<RouteDbContext>();
            var plan = Assert.Single(await db.DelegationPlans.AsNoTracking().ToListAsync());
            var node = Assert.Single(await db.DelegationNodes.AsNoTracking().ToListAsync());
            var queued = Assert.Single(await db.QueueItems.AsNoTracking().ToListAsync());
            Assert.Equal(planId, plan.PlanId);
            Assert.Equal("researcher", plan.OwnerAgentId);
            Assert.Equal("jarvis", plan.DelegationOwnerAgentId);
            Assert.Equal(planId, node.PlanId);
            Assert.Equal(DelegationNodeStatus.Queued.ToString(), node.Status);
            Assert.Equal(planId, queued.WorkflowPlanId);
            Assert.Equal("summary", queued.WorkflowNodeId);
            Assert.Equal("jarvis", queued.DelegationOwnerAgentId);

            var planArtifactRoot = Path.Combine(workspaceRoot, "data", "route", "workflow-runs", planId!);
            Assert.True(File.Exists(Path.Combine(planArtifactRoot, "manifest.json")));
            Assert.True(File.Exists(Path.Combine(planArtifactRoot, "nodes", "summary", "input-manifest.json")));
            Assert.True(Directory.Exists(Path.Combine(planArtifactRoot, "nodes", "summary", "outputs")));
            Assert.False(File.Exists(Path.Combine(planArtifactRoot, "nodes", "summary", "result.json")));
        }
        finally
        {            if (Directory.Exists(workspaceRoot))
            {
                Directory.Delete(workspaceRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AgentDelegationPlanAppend_UnknownWellFormedPlanId_FailsClosedWithoutSideEffects()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("plan");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-plan-missing-workspace-{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        AddWorkflowArtifactServices(services, workspaceRoot);
        services.AddScoped<RouteQueue>();
        services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
        services.AddSingleton<IRunCompletedNotifier, RunCompletedNotifier>();
        services.AddSingleton<PlanScheduler>();

        await using var provider = services.BuildServiceProvider();
        try
        {
            using (var scope = provider.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
            }

            var missingPlanId = Guid.NewGuid().ToString("N");
            var tool = CreateAgentDelegationPlanAppendTool(provider);
            var context = CreateAgentDelegationPlanAppendContext(
                $$"""
                  {
                    "targetAgentId": "synthesizer",
                    "task": "Synthesize the repository summary.",
                    "planId": "{{missingPlanId}}",
                    "nodeId": "summary"
                  }
                  """);

            var error = await Assert.ThrowsAsync<ToolUsageException>(
                () => tool.ExecuteAsync(context, CancellationToken.None));

            Assert.Equal("delegation_plan_unavailable", error.Code);
            Assert.DoesNotContain(missingPlanId, error.Message, StringComparison.Ordinal);
            Assert.Contains("exact opaque 32-character ID", error.RecoveryHint, StringComparison.Ordinal);
            Assert.Contains("agent_delegate for standalone work", error.RecoveryHint, StringComparison.Ordinal);
            using var verificationScope = provider.CreateScope();
            var db = verificationScope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.Empty(await db.DelegationPlans.AsNoTracking().ToListAsync());
            Assert.Empty(await db.DelegationNodes.AsNoTracking().ToListAsync());
            Assert.Empty(await db.QueueItems.AsNoTracking().ToListAsync());
        }
        finally
        {            if (Directory.Exists(workspaceRoot))
            {
                Directory.Delete(workspaceRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AgentDelegationPlanAppend_ExactExistingPlanId_AppendsAndSchedulesChainNode()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("plan");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-plan-append-workspace-{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<RouteDbContext>(options => options.UseNpgsql(databaseConnection));
        AddWorkflowArtifactServices(services, workspaceRoot);
        services.AddScoped<RouteQueue>();
        services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
        services.AddSingleton<IRunCompletedNotifier, RunCompletedNotifier>();
        services.AddSingleton<PlanScheduler>();

        await using var provider = services.BuildServiceProvider();
        try
        {
            using (var scope = provider.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
            }

            var planId = Guid.NewGuid().ToString("N");
            using (var scope = provider.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
                await store.CreatePlanAsync(
                    new DelegationPlanEntity
                    {
                        PlanId = planId,
                        OwnerAgentId = "jarvis",
                        OwnerUserId = "u-1",
                        Channel = (int)ChannelKind.App,
                        Status = DelegationPlanStatus.Running.ToString(),
                        FinalNodeId = "C",
                        UserPromptSnapshot = "Summarize the repository.",
                        CreatedAt = DateTimeOffset.UtcNow
                    },
                    [
                        new DelegationNodeEntity
                        {
                            PlanId = planId,
                            NodeId = "C",
                            TargetAgentId = "researcher",
                            Task = "Research the repository.",
                            DependsOnJson = DelegationPlanStore.SerializeDependencies([]),
                            ContinueOnFailure = false,
                            Status = DelegationNodeStatus.Running.ToString()
                        }
                    ],
                    CancellationToken.None);
            }

            var tool = CreateAgentDelegationPlanAppendTool(provider);
            var context = CreateAgentDelegationPlanAppendContext(
                $$"""
                  {
                    "targetAgentId": "synthesizer",
                    "task": "Synthesize the repository summary.",
                    "planId": "{{planId}}",
                    "nodeId": "synthesis",
                    "dependsOn": ["C"]
                  }
                  """);

            var resultJson = await tool.ExecuteAsync(context, CancellationToken.None);

            Assert.Contains($"\"planId\":\"{planId}\"", resultJson, StringComparison.Ordinal);
            Assert.Contains("\"nodeId\":\"synthesis\"", resultJson, StringComparison.Ordinal);
            Assert.Contains("\"status\":\"Blocked\"", resultJson, StringComparison.Ordinal);
            var invalidContext = CreateAgentDelegationPlanAppendContext(
                $$"""
                  {
                    "targetAgentId": "synthesizer",
                    "task": "Create another summary.",
                    "planId": "{{planId}}",
                    "nodeId": "Review Notes",
                    "dependsOn": ["C"]
                  }
                  """);
            var invalidError = await Assert.ThrowsAsync<InvalidOperationException>(
                () => tool.ExecuteAsync(invalidContext, CancellationToken.None));
            Assert.Equal(WorkflowNodeNameValidator.FormatError, invalidError.Message);
            var duplicateContext = CreateAgentDelegationPlanAppendContext(
                $$"""
                  {
                    "targetAgentId": "synthesizer",
                    "task": "Create another summary.",
                    "planId": "{{planId}}",
                    "nodeId": "c",
                    "dependsOn": ["C"]
                  }
                  """);
            var duplicateError = await Assert.ThrowsAsync<InvalidOperationException>(
                () => tool.ExecuteAsync(duplicateContext, CancellationToken.None));
            Assert.Contains("already exists", duplicateError.Message, StringComparison.Ordinal);

            using var verificationScope = provider.CreateScope();
            var db = verificationScope.ServiceProvider.GetRequiredService<RouteDbContext>();
            var nodes = await db.DelegationNodes.AsNoTracking().OrderBy(node => node.Id).ToListAsync();
            Assert.Equal(2, nodes.Count);
            var appended = nodes.Single(node => node.NodeId == "synthesis");
            Assert.Equal("synthesizer", appended.TargetAgentId);
            Assert.Equal("[\"C\"]", appended.DependsOnJson);
            Assert.Equal(DelegationNodeStatus.Blocked.ToString(), appended.Status);
            Assert.Empty(await db.QueueItems.AsNoTracking().ToListAsync());
        }
        finally
        {            if (Directory.Exists(workspaceRoot))
            {
                Directory.Delete(workspaceRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PlanFanoutFanIn_EnqueuesNodesInDependencyOrderAndResumesOwner()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("plan");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-plan-workspace-{Guid.NewGuid():N}");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<RouteDbContext>(opt => opt.UseNpgsql(connectionString));
        AddWorkflowArtifactServices(services, workspaceRoot);
        services.AddScoped<RouteQueue>();
        services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
        services.AddSingleton<IRunCompletedNotifier, RunCompletedNotifier>();
        services.AddSingleton<PlanScheduler>();

        await using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();
        }

        var planId = "plan-1";
        var nodes = new[]
        {
            MakeNode(planId, "B", "scribe", "concept", []),
            MakeNode(planId, "C", "researcher", "tech", [], includeConversationHistory: true),
            MakeNode(planId, "D", "synthesizer", "expose", ["B", "C"]),
        };

        using (var scope = provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
            await store.CreatePlanAsync(new DelegationPlanEntity
            {
                PlanId = planId,
                ChatSessionId = "origin-chat",
                OwnerAgentId = "jarvis",
                OwnerUserId = "u-1",
                Channel = (int)ChannelKind.App,
                Status = DelegationPlanStatus.Pending.ToString(),
                FinalNodeId = null,
                OutputNodeIdsJson = DelegationPlanStore.SerializeOutputNodeIds(["B", "D"]),
                UserPromptSnapshot = "build expose",
                Input = "build expose",
                CreatedAt = DateTimeOffset.UtcNow
            }, nodes, CancellationToken.None);
        }

        var scheduler = provider.GetRequiredService<PlanScheduler>();
        var notifier = provider.GetRequiredService<IRunCompletedNotifier>();
        await scheduler.StartAsync(CancellationToken.None);
        try
        {

        // Initial tick: B and C must be enqueued; D must remain blocked.
        await scheduler.TickAsync(planId, CancellationToken.None);
        var (queueAfterFirst, planAfterFirst, nodesAfterFirst) = await SnapshotAsync(provider, planId);
        Assert.Equal(2, queueAfterFirst.Count);
        Assert.Contains(queueAfterFirst, q => q.AgentId == "scribe");
        Assert.Contains(queueAfterFirst, q => q.AgentId == "researcher");
        Assert.All(queueAfterFirst, q => Assert.True(q.SuppressUserVisibleOutput));
        Assert.All(queueAfterFirst, q => Assert.Equal(planId, q.WorkflowArtifactPlanId));
        Assert.All(queueAfterFirst, q => Assert.Equal(q.WorkflowNodeId, q.WorkflowArtifactNodeId));
        var bItem = queueAfterFirst.Single(q => q.AgentId == "scribe");
        Assert.Contains("route-prompts/v2:WorkflowNode", bItem.Message);
        Assert.Contains("## Node task", bItem.Message);
        Assert.Contains("Current node output directory", bItem.Message);
        Assert.Contains("Logical reference: `workflow://plan-1/nodes/B/outputs`", bItem.Message);
        Assert.Contains("Tool path: `data/route/workflow-runs/plan-1/nodes/B/outputs`", bItem.Message);
        Assert.Contains("Optional agent-authored structured output", bItem.Message);
        Assert.Contains("System-managed node result", bItem.Message);
        Assert.DoesNotContain("## Aufgabe", bItem.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Output-Vertrag", bItem.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("path: `data/route/workflow-runs/plan-1/outputs", bItem.Message, StringComparison.Ordinal);
        Assert.False(queueAfterFirst.Single(q => q.AgentId == "scribe").LoadConversationHistory);
        Assert.True(queueAfterFirst.Single(q => q.AgentId == "researcher").LoadConversationHistory);
        Assert.DoesNotContain(queueAfterFirst, q => q.AgentId == "synthesizer");
        Assert.DoesNotContain(queueAfterFirst, q => q.AgentId == "jarvis");
        Assert.Equal(DelegationPlanStatus.Running.ToString(), planAfterFirst.Status);
        Assert.Equal(DelegationNodeStatus.Queued.ToString(), nodesAfterFirst.Single(n => n.NodeId == "B").Status);
        Assert.Equal(DelegationNodeStatus.Blocked.ToString(), nodesAfterFirst.Single(n => n.NodeId == "D").Status);

        // Simulate B and C completing.
        var bDelegationId = nodesAfterFirst.Single(n => n.NodeId == "B").DelegationId!;
        var cDelegationId = nodesAfterFirst.Single(n => n.NodeId == "C").DelegationId!;

        notifier.Publish(new RunCompletedNotification("run-b", "scribe", bDelegationId, RunStatus.Completed, "concept-result", null));
        notifier.Publish(new RunCompletedNotification("run-c", "researcher", cDelegationId, RunStatus.Completed, "tech-result", null));

        await WaitForAsync(async () =>
        {
            var (queue, _, allNodes) = await SnapshotAsync(provider, planId);
            return allNodes.Single(n => n.NodeId == "D").Status == DelegationNodeStatus.Queued.ToString()
                && queue.Any(item => item.AgentId == "synthesizer" && item.WorkflowNodeId == "D");
        });

        var (queueAfterFanin, _, nodesAfterFanin) = await SnapshotAsync(provider, planId);
        Assert.Contains(queueAfterFanin, q => q.AgentId == "synthesizer");
        var dItem = queueAfterFanin.Single(q => q.AgentId == "synthesizer");
        Assert.Equal(planId, dItem.WorkflowPlanId);
        Assert.Equal("D", dItem.WorkflowNodeId);
        Assert.Equal(planId, dItem.WorkflowArtifactPlanId);
        Assert.Equal("D", dItem.WorkflowArtifactNodeId);
        Assert.Contains("concept-result", dItem.Message);
        Assert.Contains("tech-result", dItem.Message);
        Assert.Contains("## Workflow input\nbuild expose", dItem.Message, StringComparison.Ordinal);
        Assert.Contains("workflow://plan-1/nodes/B/outputs/final-response.md", dItem.Message);
        Assert.Contains("data/route/workflow-runs/plan-1/nodes/B/outputs/final-response.md", dItem.Message);
        Assert.Contains("workflow://plan-1/nodes/B/outputs", dItem.Message);
        Assert.Contains("data/route/workflow-runs/plan-1/nodes/B/outputs", dItem.Message);
        Assert.Contains("workflow://plan-1/nodes/C/outputs", dItem.Message);
        Assert.Contains("data/route/workflow-runs/plan-1/nodes/C/outputs", dItem.Message);
        Assert.Contains("Predecessor output directory", dItem.Message);
        Assert.Contains("Access: read-only", dItem.Message);
        var inputManifestPath = Path.Combine(workspaceRoot, "data", "route", "workflow-runs", planId, "nodes", "D", "input-manifest.json");
        var inputManifest = await File.ReadAllTextAsync(inputManifestPath);
        Assert.Contains("nodes/B/outputs", inputManifest);
        Assert.Contains("nodes/C/outputs", inputManifest);

        // Simulate D completing.
        var dDelegationId = nodesAfterFanin.Single(n => n.NodeId == "D").DelegationId!;
        notifier.Publish(new RunCompletedNotification("run-d", "synthesizer", dDelegationId, RunStatus.Completed, "final-expose", null));

        await WaitForAsync(async () =>
        {
            var (queue, plan, _) = await SnapshotAsync(provider, planId);
            return plan.Status == DelegationPlanStatus.Completed.ToString()
                && plan.ResumeEnqueuedAt is not null
                && queue.Any(q => q.AgentId == "jarvis");
        });

        var (queueAfterResume, planAfterResume, _) = await SnapshotAsync(provider, planId);
        Assert.NotNull(planAfterResume.ResumeRunId);
        Assert.Equal(DelegationPlanStatus.Completed.ToString(), planAfterResume.Status);
        Assert.NotNull(planAfterResume.ResumeEnqueuedAt);
        Assert.All(queueAfterResume, item => Assert.Equal("origin-chat", item.ChatSessionId));
        var resumeItem = queueAfterResume.Single(q => q.AgentId == "jarvis");
        Assert.False(resumeItem.SuppressUserVisibleOutput);
        Assert.False(resumeItem.PersistRequestMessageToSession);
        Assert.Contains("route-prompts/v2:WorkflowResume", resumeItem.Message);
        Assert.Contains("Workflow manifest", resumeItem.Message);
        Assert.Contains("## Workflow outputs", resumeItem.Message);
        Assert.Contains("- B [Completed]", resumeItem.Message);
        Assert.Contains("- D [Completed]", resumeItem.Message);
        Assert.Contains("co-primary result", resumeItem.Message);
        Assert.Contains("complete that delivery with the available vault tools", resumeItem.Message, StringComparison.Ordinal);
        Assert.Contains("final-expose", resumeItem.Message);
        Assert.Contains("workflow://plan-1/nodes/D/outputs/final-response.md", resumeItem.Message);
        Assert.DoesNotContain(FinalUserResponseStartMarker, resumeItem.Message);
        Assert.DoesNotContain(FinalUserResponseEndMarker, resumeItem.Message);
        Assert.Equal(planId, resumeItem.CorrelationId);
        Assert.Equal(planId, resumeItem.WorkflowArtifactPlanId);
        Assert.Null(resumeItem.WorkflowArtifactNodeId);
        }
        finally
        {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FailedUpstream_PropagatesAsSkip_AndPlanFailsButResumes()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("plan");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-plan-fail-workspace-{Guid.NewGuid():N}");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<RouteDbContext>(opt => opt.UseNpgsql(connectionString));
        AddWorkflowArtifactServices(services, workspaceRoot);
        services.AddScoped<RouteQueue>();
        services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
        services.AddSingleton<IRunCompletedNotifier, RunCompletedNotifier>();
        services.AddSingleton<PlanScheduler>();
        await using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
        }

        var planId = "plan-fail";
        var nodes = new[]
        {
            MakeNode(planId, "B", "scribe", "task", []),
            MakeNode(planId, "D", "synthesizer", "consume", ["B"]),
        };

        using (var scope = provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
            await store.CreatePlanAsync(new DelegationPlanEntity
            {
                PlanId = planId,
                OwnerAgentId = "jarvis",
                OwnerUserId = "u-1",
                Channel = (int)ChannelKind.App,
                Status = DelegationPlanStatus.Pending.ToString(),
                FinalNodeId = "D",
                UserPromptSnapshot = "snapshot",
                CreatedAt = DateTimeOffset.UtcNow
            }, nodes, CancellationToken.None);
        }

        var scheduler = provider.GetRequiredService<PlanScheduler>();
        var notifier = provider.GetRequiredService<IRunCompletedNotifier>();
        await scheduler.StartAsync(CancellationToken.None);
        try
        {
        await scheduler.TickAsync(planId, CancellationToken.None);

        var (_, _, snap1) = await SnapshotAsync(provider, planId);
        var bId = snap1.Single(n => n.NodeId == "B").DelegationId!;
        notifier.Publish(new RunCompletedNotification("run-b", "scribe", bId, RunStatus.Failed, string.Empty, "boom"));

        await WaitForAsync(async () =>
        {
            var (queue, plan, _) = await SnapshotAsync(provider, planId);
            return plan.Status == DelegationPlanStatus.Failed.ToString() && queue.Any(q => q.AgentId == "jarvis");
        });

        var (q, p, ns) = await SnapshotAsync(provider, planId);
        Assert.Equal(DelegationNodeStatus.Skipped.ToString(), ns.Single(n => n.NodeId == "D").Status);
        Assert.Equal(DelegationPlanStatus.Failed.ToString(), p.Status);
        var resumeItem = Assert.Single(q, item => item.AgentId == "jarvis");
        Assert.False(resumeItem.SuppressUserVisibleOutput);
        Assert.False(resumeItem.PersistRequestMessageToSession);
        Assert.Contains("route-prompts/v2:WorkflowResume", resumeItem.Message, StringComparison.Ordinal);
        Assert.Contains("Status: Failed", resumeItem.Message, StringComparison.Ordinal);
        Assert.Contains("[Failed]", resumeItem.Message, StringComparison.Ordinal);
        Assert.Contains("[Skipped]", resumeItem.Message, StringComparison.Ordinal);
        Assert.Contains("State material failed or skipped work", resumeItem.Message, StringComparison.Ordinal);
        }
        finally
        {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task LargeUpstreamOutput_IsPassedByArtifactReference_NotEmbeddedInNextPrompt()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("plan");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-plan-large-workspace-{Guid.NewGuid():N}");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<RouteDbContext>(opt => opt.UseNpgsql(connectionString));
        AddWorkflowArtifactServices(services, workspaceRoot);
        services.AddScoped<RouteQueue>();
        services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
        services.AddSingleton<IRunCompletedNotifier, RunCompletedNotifier>();
        services.AddSingleton<PlanScheduler>();
        await using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
            await store.CreatePlanAsync(new DelegationPlanEntity
            {
                PlanId = "plan-large",
                OwnerAgentId = "jarvis",
                OwnerUserId = "u-1",
                Channel = (int)ChannelKind.App,
                Status = DelegationPlanStatus.Pending.ToString(),
                FinalNodeId = "D",
                UserPromptSnapshot = "large handoff",
                CreatedAt = DateTimeOffset.UtcNow
            },
            [
                MakeNode("plan-large", "B", "scribe", "produce large output", []),
                MakeNode("plan-large", "D", "synthesizer", "consume output", ["B"]),
            ], CancellationToken.None);
        }

        var scheduler = provider.GetRequiredService<PlanScheduler>();
        var notifier = provider.GetRequiredService<IRunCompletedNotifier>();
        await scheduler.StartAsync(CancellationToken.None);
        try
        {
            await scheduler.TickAsync("plan-large", CancellationToken.None);
            var (_, _, snap1) = await SnapshotAsync(provider, "plan-large");
            var bId = snap1.Single(n => n.NodeId == "B").DelegationId!;
            var largeText = "BEGIN-" + new string('x', 3000) + "-UNIQUE-TAIL";
            notifier.Publish(new RunCompletedNotification("run-b", "scribe", bId, RunStatus.Completed, largeText, null));

            await WaitForAsync(async () =>
            {
                var (queued, _, all) = await SnapshotAsync(provider, "plan-large");
                // The node transition precedes durable queue admission. Wait for
                // the artifact-reference handoff this test actually inspects.
                return all.Single(n => n.NodeId == "D").Status == DelegationNodeStatus.Queued.ToString()
                    && queued.Any(item => item.AgentId == "synthesizer");
            });

            var (queue, _, _) = await SnapshotAsync(provider, "plan-large");
            var dQueued = queue.Single(q => q.AgentId == "synthesizer");
            Assert.Contains("[truncated; read artifacts for full output]", dQueued.Message);
            Assert.DoesNotContain("UNIQUE-TAIL", dQueued.Message);
            Assert.Contains("workflow://plan-large/nodes/B/outputs/final-response.md", dQueued.Message);

            var capturedFinalTextPath = Path.Combine(
                workspaceRoot,
                "data",
                "route",
                "workflow-runs",
                "plan-large",
                "nodes",
                "B",
                "outputs",
                "final-response.md");
            Assert.True(File.Exists(capturedFinalTextPath));
            Assert.Contains("UNIQUE-TAIL", await File.ReadAllTextAsync(capturedFinalTextPath));
        }
        finally
        {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void CanonicalNodeName_IsTheLiteralArtifactFolderSegment()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-workflow-canonical-name-{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        AddWorkflowArtifactServices(services, workspaceRoot);
        using var provider = services.BuildServiceProvider();
        var paths = provider.GetRequiredService<IWorkflowArtifactStore>().GetNodePaths("plan-1", "research-notes");

        Assert.Equal("data/route/workflow-runs/plan-1/nodes/research-notes/outputs", paths.OutputDirectoryWorkspacePath);
        Assert.Equal("workflow://plan-1/nodes/research-notes/outputs", paths.OutputDirectoryRef);
        Assert.Equal("research-notes", WorkflowArtifactStore.SanitizePathSegment("research-notes"));
    }

    [Fact]
    public async Task WorkflowFileWrites_AreLimitedToCurrentNodeOutputDirectory()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-workflow-write-policy-{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        AddWorkflowArtifactServices(services, workspaceRoot);
        await using var provider = services.BuildServiceProvider();
        var guard = provider.GetRequiredService<IWorkspacePathGuard>();
        var artifactStore = provider.GetRequiredService<IWorkflowArtifactStore>();
        var tool = new FileWriteTool(guard, artifactStore);
        var context = new ToolContext(
            AgentId: "scribe",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-1",
            AgentConfig: new AgentRuntimeConfig(LlmProviderKind.OpenAI, "gpt-4o-mini", [], 1, []),
            Tool: new ToolDefinition("file_write", "write", "{}", "builtin", 1000),
            ArgumentsJson: "{}",
            SessionBaseUrl: "http://session",
            ConnectBaseUrl: "http://connect",
            WorkflowPlanId: "plan-parallel",
            WorkflowNodeId: "A",
            WorkflowArtifactPlanId: "plan-parallel",
            WorkflowArtifactNodeId: "A");

        var plan = new DelegationPlanEntity
        {
            PlanId = "plan-parallel",
            OwnerAgentId = "jarvis",
            OwnerUserId = "u-1",
            Status = DelegationPlanStatus.Running.ToString(),
            UserPromptSnapshot = "parallel",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await artifactStore.EnsurePlanInitializedAsync(plan, CancellationToken.None);
        foreach (var node in new[]
                 {
                     MakeNode(plan.PlanId, "A", "scribe", "first", []),
                     MakeNode(plan.PlanId, "B", "scribe", "second", [])
                 })
        {
            await artifactStore.PrepareNodeAsync(plan, node, [], CancellationToken.None);
        }

        var ownOutputPath = "data/route/workflow-runs/plan-parallel/nodes/A/outputs/result.json";
        var ownResult = await tool.ExecuteAsync(context with
        {
            ArgumentsJson = $$"""{"path":"{{ownOutputPath}}","content":"{\"status\":\"draft\"}"}"""
        }, CancellationToken.None);
        Assert.Contains("\"bytesWritten\":18", ownResult);
        await tool.ExecuteAsync(context with
        {
            ArgumentsJson = $$"""{"path":"{{ownOutputPath}}","content":"{\"status\":\"final\"}"}"""
        }, CancellationToken.None);
        Assert.Equal("{\"status\":\"final\"}", await File.ReadAllTextAsync(guard.ResolveWorkspacePath(ownOutputPath)));

        var otherNodePath = "data/route/workflow-runs/plan-parallel/nodes/B/outputs/b.txt";
        var predecessorWriteError = await Assert.ThrowsAsync<ToolUsageException>(() => tool.ExecuteAsync(context with
        {
            ArgumentsJson = $$"""{"path":"{{otherNodePath}}","content":"blocked"}"""
        }, CancellationToken.None));
        Assert.Equal("outside_workflow_write_scope", predecessorWriteError.Code);
        Assert.Equal(ToolExecutionFailureKind.PolicyDenied, predecessorWriteError.Kind);
        Assert.Equal("path", predecessorWriteError.ArgumentPath);
        Assert.DoesNotContain("plan-parallel", predecessorWriteError.SafeMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(otherNodePath, predecessorWriteError.SafeMessage, StringComparison.Ordinal);

        var metadataPath = "data/route/workflow-runs/plan-parallel/nodes/A/result.json";
        var metadataError = await Assert.ThrowsAsync<ToolUsageException>(() => tool.ExecuteAsync(context with
        {
            ArgumentsJson = $$"""{"path":"{{metadataPath}}","content":"blocked"}"""
        }, CancellationToken.None));
        Assert.Equal("outside_workflow_write_scope", metadataError.Code);

        var unpreparedPath = "data/route/workflow-runs/plan-parallel/nodes/C/outputs/c.txt";
        await Assert.ThrowsAsync<ToolUsageException>(() => tool.ExecuteAsync(context with
        {
            ArgumentsJson = $$"""{"path":"{{unpreparedPath}}","content":"blocked"}"""
        }, CancellationToken.None));

        var otherPlanPath = "data/route/workflow-runs/plan-other/nodes/A/outputs/a.txt";
        Directory.CreateDirectory(Path.GetDirectoryName(guard.ResolveWorkspacePath(otherPlanPath))!);
        await Assert.ThrowsAsync<ToolUsageException>(() => tool.ExecuteAsync(context with
        {
            ArgumentsJson = $$"""{"path":"{{otherPlanPath}}","content":"blocked"}"""
        }, CancellationToken.None));

        var nonParticipantError = await Assert.ThrowsAsync<ToolTerminalException>(() => tool.ExecuteAsync(context with
        {
            WorkflowArtifactPlanId = null,
            WorkflowArtifactNodeId = null,
            ArgumentsJson = $$"""{"path":"{{otherNodePath}}","content":"blocked"}"""
        }, CancellationToken.None));
        Assert.Equal("workflow_artifact_write_forbidden", nonParticipantError.Code);
        Assert.Equal(ToolExecutionFailureKind.PolicyDenied, nonParticipantError.Kind);

        var resumeError = await Assert.ThrowsAsync<ToolTerminalException>(() => tool.ExecuteAsync(context with
        {
            WorkflowArtifactNodeId = null,
            ArgumentsJson = $$"""{"path":"{{ownOutputPath}}","content":"blocked"}"""
        }, CancellationToken.None));
        Assert.Equal("workflow_artifacts_read_only", resumeError.Code);
        Assert.Equal(ToolExecutionFailureKind.PolicyDenied, resumeError.Kind);
    }

    [Fact]
    public async Task WorkflowNodePrompt_UsesCanonicalEnglishAndExactToolPaths()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-workflow-prompt-{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        AddWorkflowArtifactServices(services, workspaceRoot);
        await using var provider = services.BuildServiceProvider();
        var artifactStore = provider.GetRequiredService<IWorkflowArtifactStore>();
        var task = "Do research about the user's requirements and propose a functional concept.";
        var input = "I want to create a Tauri 2 game with Rust and a React/TypeScript/Mantine frontend.";
        var plan = new DelegationPlanEntity
        {
            PlanId = "plan-prompt-contract",
            OwnerAgentId = "jarvis",
            OwnerUserId = "u-1",
            Status = DelegationPlanStatus.Running.ToString(),
            UserPromptSnapshot = input,
            Input = input,
            CreatedAt = DateTimeOffset.UtcNow
        };
        var node = MakeNode(plan.PlanId, "node-research", "researcher", task, []);

        try
        {
            var promptBuilder = new WorkflowPromptBuilder(artifactStore, NullLogger<WorkflowPromptBuilder>.Instance);
            var unpreparedPrompt = promptBuilder.RenderNodeMessage(node, [], input);
            Assert.Contains("Workflow artifact metadata is unavailable", unpreparedPrompt);
            Assert.Contains("return the deliverable in your final response", unpreparedPrompt);
            Assert.DoesNotContain("Tool path:", unpreparedPrompt);

            await artifactStore.EnsurePlanInitializedAsync(plan, CancellationToken.None);
            var unpreparedNodePrompt = promptBuilder.RenderNodeMessage(node, [], input);
            Assert.Contains("Workflow artifact metadata is unavailable", unpreparedNodePrompt);
            Assert.DoesNotContain("Tool path:", unpreparedNodePrompt);

            await artifactStore.PrepareNodeAsync(plan, node, [], CancellationToken.None);
            var prompt = new WorkflowPromptBuilder(
                artifactStore,
                NullLogger<WorkflowPromptBuilder>.Instance).RenderNodeMessage(node, [], input);
            var paths = artifactStore.GetNodePaths(plan.PlanId, node.NodeId);

            Assert.Contains("route-prompts/v2:WorkflowNode", prompt, StringComparison.Ordinal);
            Assert.Contains($"## Node task\n{task}", prompt, StringComparison.Ordinal);
            Assert.Contains($"## Workflow input\n{input}", prompt, StringComparison.Ordinal);
            Assert.Contains("## Resources", prompt, StringComparison.Ordinal);
            Assert.Contains("## Execution requirements", prompt, StringComparison.Ordinal);
            Assert.Contains($"Logical reference: `{paths.OutputDirectoryRef}`", prompt, StringComparison.Ordinal);
            Assert.Contains($"Tool path: `{paths.OutputDirectoryWorkspacePath}`", prompt, StringComparison.Ordinal);
            Assert.Contains($"Write new or changed files only beneath `{paths.OutputDirectoryWorkspacePath}`", prompt, StringComparison.Ordinal);
            Assert.Contains("Personal vault tools are unavailable in workflow nodes", prompt, StringComparison.Ordinal);
            Assert.Contains("owner continuation must publish it", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain($"data/route/workflow-runs/{plan.PlanId}/outputs/", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("## Aufgabe", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("Workflow-Eingabe", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("Output-Vertrag", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("Arbeite mit", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("Nutze ausschliesslich", prompt, StringComparison.Ordinal);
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
    public async Task WorkflowArtifactScope_ReadsTwoDirectPredecessors_AndDeniesSiblingAndOtherPlan()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-workflow-read-policy-{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        AddWorkflowArtifactServices(services, workspaceRoot);
        await using var provider = services.BuildServiceProvider();
        var config = provider.GetRequiredService<IConfiguration>();
        var guard = provider.GetRequiredService<IWorkspacePathGuard>();
        var artifactStore = provider.GetRequiredService<IWorkflowArtifactStore>();
        var plan = new DelegationPlanEntity
        {
            PlanId = "plan-fanin",
            OwnerAgentId = "jarvis",
            OwnerUserId = "u-1",
            Status = DelegationPlanStatus.Running.ToString(),
            UserPromptSnapshot = "combine",
            CreatedAt = DateTimeOffset.UtcNow
        };
        var a = MakeNode(plan.PlanId, "A", "researcher-a", "first", []);
        var b = MakeNode(plan.PlanId, "B", "researcher-b", "second", []);
        var c = MakeNode(plan.PlanId, "C", "synthesizer", "combine", ["A", "B"]);
        var sibling = MakeNode(plan.PlanId, "D", "other", "unrelated", []);

        await artifactStore.EnsurePlanInitializedAsync(plan, CancellationToken.None);
        foreach (var node in new[] { a, b, sibling })
        {
            await artifactStore.PrepareNodeAsync(plan, node, [], CancellationToken.None);
        }

        var aFile = $"{artifactStore.GetNodePaths(plan.PlanId, a.NodeId).OutputDirectoryWorkspacePath}/a.txt";
        var bFile = $"{artifactStore.GetNodePaths(plan.PlanId, b.NodeId).OutputDirectoryWorkspacePath}/b.txt";
        var siblingFile = $"{artifactStore.GetNodePaths(plan.PlanId, sibling.NodeId).OutputDirectoryWorkspacePath}/secret.txt";
        await File.WriteAllTextAsync(guard.ResolveWorkspacePath(aFile), "alpha predecessor");
        await File.WriteAllTextAsync(guard.ResolveWorkspacePath(bFile), "beta predecessor");
        await File.WriteAllTextAsync(guard.ResolveWorkspacePath(siblingFile), "unrelated sibling");
        await artifactStore.RecordNodeResultAsync(plan, a, DelegationNodeStatus.Completed, "alpha", null, DateTimeOffset.UtcNow, CancellationToken.None);
        await artifactStore.RecordNodeResultAsync(plan, b, DelegationNodeStatus.Completed, "beta", null, DateTimeOffset.UtcNow, CancellationToken.None);
        await artifactStore.PrepareNodeAsync(plan, c, [a, b], CancellationToken.None);

        var context = new ToolContext(
            AgentId: "synthesizer",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-c",
            ToolCallId: "call-c",
            AgentConfig: new AgentRuntimeConfig(LlmProviderKind.OpenAI, "gpt-4o-mini", [], 1, []),
            Tool: new ToolDefinition("file_read", "read", "{}", "builtin", 1000),
            ArgumentsJson: "{}",
            SessionBaseUrl: "http://session",
            ConnectBaseUrl: "http://connect",
            WorkflowArtifactPlanId: plan.PlanId,
            WorkflowArtifactNodeId: c.NodeId);

        var reader = new FileReadTool(guard, artifactStore);
        var aRead = await reader.ExecuteAsync(context with { ArgumentsJson = $$"""{"path":"{{aFile}}"}""" }, CancellationToken.None);
        var bRead = await reader.ExecuteAsync(context with { ArgumentsJson = $$"""{"path":"{{bFile}}"}""" }, CancellationToken.None);
        Assert.Contains("alpha predecessor", aRead);
        Assert.Contains("beta predecessor", bRead);

        var bOutput = artifactStore.GetNodePaths(plan.PlanId, b.NodeId).OutputDirectoryWorkspacePath;
        var listing = await new FolderViewTool(config, guard, artifactStore).ExecuteAsync(
            context with { ArgumentsJson = $$"""{"path":"{{bOutput}}"}""" }, CancellationToken.None);
        Assert.Contains("b.txt", listing);

        var searchService = new FileSearchService(config);
        var aOutput = artifactStore.GetNodePaths(plan.PlanId, a.NodeId).OutputDirectoryWorkspacePath;
        var glob = await new FileGlobTool(config, guard, artifactStore, searchService).ExecuteAsync(
            context with { ArgumentsJson = $$"""{"path":"{{aOutput}}","pattern":"**/*.txt"}""" }, CancellationToken.None);
        Assert.Contains("a.txt", glob);
        var grep = await new FileGrepTool(config, guard, artifactStore, searchService).ExecuteAsync(
            context with { ArgumentsJson = $$"""{"path":"{{bOutput}}","pattern":"beta predecessor"}""" }, CancellationToken.None);
        Assert.Contains("beta predecessor", grep);

        var archivePath = $"{artifactStore.GetNodePaths(plan.PlanId, c.NodeId).OutputDirectoryWorkspacePath}/predecessors.zip";
        await new ArchiveCompressor(config, guard, artifactStore).CompressAsync(
            context.AgentId,
            $$"""{"sources":["{{aFile}}","{{bFile}}"],"destination":"{{archivePath}}"}""",
            plan.PlanId,
            c.NodeId,
            CancellationToken.None);
        Assert.True(File.Exists(guard.ResolveWorkspacePath(archivePath)));

        Assert.Throws<WorkflowArtifactReadDeniedException>(() => artifactStore.EnsureWorkflowReadAllowed(
            plan.PlanId,
            c.NodeId,
            guard.ResolveWorkspacePath(siblingFile)));

        var deniedRead = await reader.ExecuteAsync(
            context with { ArgumentsJson = $$"""{"path":"{{siblingFile}}"}""" }, CancellationToken.None);
        AssertWorkflowReadSkipped(deniedRead, "content");
        Assert.DoesNotContain("unrelated sibling", deniedRead, StringComparison.Ordinal);
        Assert.DoesNotContain(workspaceRoot, deniedRead, StringComparison.Ordinal);

        var siblingOutput = artifactStore.GetNodePaths(plan.PlanId, sibling.NodeId).OutputDirectoryWorkspacePath;
        var deniedListing = await new FolderViewTool(config, guard, artifactStore).ExecuteAsync(
            context with { ArgumentsJson = $$"""{"path":"{{siblingOutput}}"}""" }, CancellationToken.None);
        AssertWorkflowReadSkipped(deniedListing, "entries");
        Assert.DoesNotContain("secret.txt", deniedListing, StringComparison.Ordinal);

        var deniedGlob = await new FileGlobTool(config, guard, artifactStore, searchService).ExecuteAsync(
            context with { ArgumentsJson = $$"""{"path":"{{siblingOutput}}","pattern":"**/*.txt"}""" }, CancellationToken.None);
        AssertWorkflowReadSkipped(deniedGlob, "results");

        var deniedGrep = await new FileGrepTool(config, guard, artifactStore, searchService).ExecuteAsync(
            context with { ArgumentsJson = $$"""{"path":"{{siblingOutput}}","pattern":"unrelated"}""" }, CancellationToken.None);
        AssertWorkflowReadSkipped(deniedGrep, "matches");

        var otherPlanFile = "data/route/workflow-runs/other-plan/nodes/A/outputs/secret.txt";
        Directory.CreateDirectory(Path.GetDirectoryName(guard.ResolveWorkspacePath(otherPlanFile))!);
        await File.WriteAllTextAsync(guard.ResolveWorkspacePath(otherPlanFile), "other plan");
        var deniedOtherPlan = await reader.ExecuteAsync(
            context with { ArgumentsJson = $$"""{"path":"{{otherPlanFile}}"}""" }, CancellationToken.None);
        AssertWorkflowReadSkipped(deniedOtherPlan, "content");
        Assert.DoesNotContain("other plan", deniedOtherPlan, StringComparison.Ordinal);

        var missingParticipant = await reader.ExecuteAsync(
            context with
            {
                WorkflowArtifactPlanId = null,
                WorkflowArtifactNodeId = null,
                ArgumentsJson = $$"""{"path":"{{siblingFile}}"}"""
            },
            CancellationToken.None);
        AssertWorkflowReadSkipped(missingParticipant, "content");

        var resumeContext = context with { WorkflowArtifactNodeId = null };
        var manifestPath = $"data/route/workflow-runs/{plan.PlanId}/manifest.json";
        var manifestRead = await reader.ExecuteAsync(
            resumeContext with { ArgumentsJson = $$"""{"path":"{{manifestPath}}"}""" }, CancellationToken.None);
        Assert.Contains(plan.PlanId, manifestRead);
        var deniedResumeRead = await reader.ExecuteAsync(
            resumeContext with { ArgumentsJson = $$"""{"path":"{{otherPlanFile}}"}""" }, CancellationToken.None);
        AssertWorkflowReadSkipped(deniedResumeRead, "content");

        var deniedArchiveDestination = $"{artifactStore.GetNodePaths(plan.PlanId, c.NodeId).OutputDirectoryWorkspacePath}/denied.zip";
        var deniedArchiveFullPath = guard.ResolveWorkspacePath(deniedArchiveDestination);
        await File.WriteAllTextAsync(deniedArchiveFullPath, "preserve me");
        var deniedCompression = await new ArchiveCompressor(config, guard, artifactStore).CompressAsync(
            context.AgentId,
            $$"""{"sources":["{{aFile}}","{{siblingFile}}"],"destination":"{{deniedArchiveDestination}}","overwrite":true}""",
            plan.PlanId,
            c.NodeId,
            CancellationToken.None);
        AssertSkippedMutation(deniedCompression);
        Assert.Equal("preserve me", await File.ReadAllTextAsync(deniedArchiveFullPath));

        var deniedExtractDestination = $"{artifactStore.GetNodePaths(plan.PlanId, c.NodeId).OutputDirectoryWorkspacePath}/denied-extract";
        var deniedExtraction = new ArchiveExtractor(config, guard, artifactStore).Extract(
            context.AgentId,
            $$"""{"path":"{{siblingFile}}","destination":"{{deniedExtractDestination}}"}""",
            plan.PlanId,
            c.NodeId);
        AssertSkippedMutation(deniedExtraction);
        Assert.False(Directory.Exists(guard.ResolveWorkspacePath(deniedExtractDestination)));

        var deniedResumeWrite = await Assert.ThrowsAsync<ToolTerminalException>(() => new FileWriteTool(guard, artifactStore).ExecuteAsync(
            resumeContext with { ArgumentsJson = $$"""{"path":"{{archivePath}}","content":"blocked"}""" }, CancellationToken.None));
        Assert.Equal("workflow_artifacts_read_only", deniedResumeWrite.Code);
    }

    private static void AssertWorkflowReadSkipped(string resultJson, string emptyProperty)
    {
        using var document = JsonDocument.Parse(resultJson);
        var result = document.RootElement;
        Assert.True(result.GetProperty("skipped").GetBoolean());
        Assert.Equal("outside_workflow_scope", result.GetProperty("reason").GetString());
        Assert.Equal(1, result.GetProperty("skippedDenied").GetInt32());
        var empty = result.GetProperty(emptyProperty);
        Assert.True(
            empty.ValueKind == JsonValueKind.String && empty.GetString() == string.Empty
            || empty.ValueKind == JsonValueKind.Array && empty.GetArrayLength() == 0);
    }

    private static void AssertSkippedMutation(string resultJson)
    {
        using var document = JsonDocument.Parse(resultJson);
        var result = document.RootElement;
        Assert.True(result.GetProperty("skipped").GetBoolean());
        Assert.Equal("outside_workflow_scope", result.GetProperty("reason").GetString());
        Assert.Equal(1, result.GetProperty("skippedDenied").GetInt32());
        Assert.False(result.GetProperty("mutationApplied").GetBoolean());
    }

    [Fact]
    public async Task ResumeRun_IsClaimedExactlyOnce()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("plan");

        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(opt => opt.UseNpgsql(connectionString));
        services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
        await using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
            await store.CreatePlanAsync(new DelegationPlanEntity
            {
                PlanId = "p1",
                OwnerAgentId = "jarvis",
                OwnerUserId = "u-1",
                Channel = (int)ChannelKind.App,
                Status = DelegationPlanStatus.Running.ToString(),
                UserPromptSnapshot = "x",
                CreatedAt = DateTimeOffset.UtcNow
            }, [], CancellationToken.None);
        }

        bool first, second;
        using (var scope = provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
            first = await store.TryClaimResumeRunAsync("p1", "resume-1", CancellationToken.None);
        }
        using (var scope = provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
            second = await store.TryClaimResumeRunAsync("p1", "resume-2", CancellationToken.None);
        }

        Assert.True(first);
        Assert.False(second);
    }

    [Fact]
    public async Task ChainDelegation_AppendNodeIsScheduledAfterDependencyCompletes()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("plan");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-plan-chain-workspace-{Guid.NewGuid():N}");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<RouteDbContext>(opt => opt.UseNpgsql(connectionString));
        AddWorkflowArtifactServices(services, workspaceRoot);
        services.AddScoped<RouteQueue>();
        services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
        services.AddSingleton<IRunCompletedNotifier, RunCompletedNotifier>();
        services.AddSingleton<PlanScheduler>();
        await using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
        }

        var planId = "plan-chain";
        var initialNodes = new[]
        {
            MakeNode(planId, "C", "researcher", "find techs", []),
        };

        using (var scope = provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
            await store.CreatePlanAsync(new DelegationPlanEntity
            {
                PlanId = planId,
                OwnerAgentId = "jarvis",
                OwnerUserId = "u-1",
                Channel = (int)ChannelKind.App,
                Status = DelegationPlanStatus.Pending.ToString(),
                FinalNodeId = "C",
                UserPromptSnapshot = "snapshot",
                CreatedAt = DateTimeOffset.UtcNow
            }, initialNodes, CancellationToken.None);
        }

        var scheduler = provider.GetRequiredService<PlanScheduler>();
        var notifier = provider.GetRequiredService<IRunCompletedNotifier>();
        await scheduler.StartAsync(CancellationToken.None);
        try
        {
            // Initial tick: C is enqueued.
            await scheduler.TickAsync(planId, CancellationToken.None);
            var (_, _, snap1) = await SnapshotAsync(provider, planId);
            var cId = snap1.Single(n => n.NodeId == "C").DelegationId!;
            Assert.Equal(DelegationNodeStatus.Queued.ToString(), snap1.Single(n => n.NodeId == "C").Status);

            // Researcher (C) appends D (synthesizer) as a chain node depending on C.
            using (var scope = provider.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
                await store.AddNodeAsync(new DelegationNodeEntity
                {
                    PlanId = planId,
                    NodeId = "D",
                    TargetAgentId = "synthesizer",
                    Task = "build expose from upstream",
                    DependsOnJson = DelegationPlanStore.SerializeDependencies(["C"]),
                    ContinueOnFailure = false,
                    Status = DelegationNodeStatus.Blocked.ToString()
                }, CancellationToken.None);
            }
            await scheduler.TickAsync(planId, CancellationToken.None);

            // D must remain Blocked while C is still running.
            var (_, _, snap2) = await SnapshotAsync(provider, planId);
            Assert.Equal(DelegationNodeStatus.Blocked.ToString(), snap2.Single(n => n.NodeId == "D").Status);

            // C completes; scheduler should now enqueue D and pass C's result through.
            notifier.Publish(new RunCompletedNotification("run-c", "researcher", cId, RunStatus.Completed, "tech-result", null));

            await WaitForAsync(async () =>
            {
                var (queued, _, all) = await SnapshotAsync(provider, planId);
                return all.Single(n => n.NodeId == "D").Status == DelegationNodeStatus.Queued.ToString()
                    && queued.Any(item => item.WorkflowNodeId == "D");
            });

            var (queue, _, snap3) = await SnapshotAsync(provider, planId);
            var dQueued = queue.Single(q => q.AgentId == "synthesizer");
            Assert.Equal(planId, dQueued.WorkflowPlanId);
            Assert.Equal("D", dQueued.WorkflowNodeId);
            Assert.Contains("tech-result", dQueued.Message);
            Assert.Contains("workflow://plan-chain/nodes/C/outputs/final-response.md", dQueued.Message);
            Assert.True(dQueued.SuppressUserVisibleOutput);
            Assert.Equal(DelegationNodeStatus.Queued.ToString(), snap3.Single(n => n.NodeId == "D").Status);

            // D completes → plan terminal, owner resume enqueued.
            var dId = snap3.Single(n => n.NodeId == "D").DelegationId!;
            notifier.Publish(new RunCompletedNotification("run-d", "synthesizer", dId, RunStatus.Completed, "final-expose", null));
            await WaitForAsync(async () =>
            {
                var (q, plan, _) = await SnapshotAsync(provider, planId);
                return plan.Status == DelegationPlanStatus.Completed.ToString()
                    && q.Any(item => item.AgentId == "jarvis");
            });
        }
        finally
        {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task QueuedNodeWithoutQueueItem_IsReconciledIdempotently()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("queued-node-recovery");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-plan-recovery-workspace-{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<RouteDbContext>(opt => opt.UseNpgsql(connectionString));
        AddWorkflowArtifactServices(services, workspaceRoot);
        services.AddScoped<RouteQueue>();
        services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
        services.AddSingleton<IRunCompletedNotifier, RunCompletedNotifier>();
        services.AddSingleton<PlanScheduler>();
        await using var provider = services.BuildServiceProvider();

        try
        {
            using (var scope = provider.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
                await scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>().CreatePlanAsync(
                    new DelegationPlanEntity
                    {
                        PlanId = "queued-recovery-plan",
                        OwnerAgentId = "jarvis",
                        OwnerUserId = "u-1",
                        Channel = (int)ChannelKind.App,
                        Status = DelegationPlanStatus.Running.ToString(),
                        FinalNodeId = "B",
                        UserPromptSnapshot = "continue the chain",
                        CreatedAt = DateTimeOffset.UtcNow
                    },
                    [
                        new DelegationNodeEntity
                        {
                            PlanId = "queued-recovery-plan",
                            NodeId = "A",
                            TargetAgentId = "researcher",
                            Task = "research",
                            DependsOnJson = "[]",
                            Status = DelegationNodeStatus.Completed.ToString(),
                            FinalText = "research result",
                            CompletedAt = DateTimeOffset.UtcNow
                        },
                        new DelegationNodeEntity
                        {
                            PlanId = "queued-recovery-plan",
                            NodeId = "B",
                            TargetAgentId = "synthesizer",
                            Task = "synthesize",
                            DependsOnJson = "[\"A\"]",
                            Status = DelegationNodeStatus.Queued.ToString(),
                            DelegationId = "recovered-delegation",
                            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
                        }
                    ],
                    CancellationToken.None);
            }

            var scheduler = provider.GetRequiredService<PlanScheduler>();
            await scheduler.TickAsync("queued-recovery-plan", CancellationToken.None);
            await scheduler.TickAsync("queued-recovery-plan", CancellationToken.None);

            using var verificationScope = provider.CreateScope();
            var db = verificationScope.ServiceProvider.GetRequiredService<RouteDbContext>();
            var queued = Assert.Single(await db.QueueItems.AsNoTracking().ToListAsync());
            Assert.Equal("recovered-delegation", queued.CorrelationId);
            Assert.Equal("B", queued.WorkflowNodeId);
            Assert.Contains("research result", queued.Message, StringComparison.Ordinal);
            Assert.Single(await db.RouteIdempotencyRecords.AsNoTracking().ToListAsync());
        }
        finally
        {
            if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ArtifactFailures_DoNotBlockSuccessorSchedulingOrRunStatus()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("artifact-resilience");
        var services = new ServiceCollection();
        var notificationFactory = new RecordingNotificationHttpClientFactory();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:SessionBaseUrl"] = "http://session.test"
            })
            .Build());
        services.AddSingleton<IHttpClientFactory>(notificationFactory);
        services.AddDbContext<RouteDbContext>(opt => opt.UseNpgsql(connectionString));
        services.AddSingleton<IWorkflowArtifactStore, UnavailableWorkflowArtifactStore>();
        services.AddScoped<RouteQueue>();
        services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
        services.AddSingleton<IRunCompletedNotifier, RunCompletedNotifier>();
        services.AddSingleton<PlanScheduler>();
        await using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>().CreatePlanAsync(
                new DelegationPlanEntity
                {
                    PlanId = "artifact-resilience-plan",
                    OwnerAgentId = "jarvis",
                    OwnerUserId = "u-1",
                    Channel = (int)ChannelKind.App,
                    Status = DelegationPlanStatus.Pending.ToString(),
                    FinalNodeId = "B",
                    UserPromptSnapshot = "run despite artifacts",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                [
                    MakeNode("artifact-resilience-plan", "A", "researcher", "research", []),
                    MakeNode("artifact-resilience-plan", "B", "synthesizer", "synthesize", ["A"])
                ],
                CancellationToken.None);
        }

        var scheduler = provider.GetRequiredService<PlanScheduler>();
        var notifier = provider.GetRequiredService<IRunCompletedNotifier>();
        await scheduler.StartAsync(CancellationToken.None);
        try
        {
            await scheduler.TickAsync("artifact-resilience-plan", CancellationToken.None);
            var (_, _, firstNodes) = await SnapshotAsync(provider, "artifact-resilience-plan");
            var firstDelegationId = firstNodes.Single(node => node.NodeId == "A").DelegationId!;

            notifier.Publish(new RunCompletedNotification(
                "artifact-run-a",
                "researcher",
                firstDelegationId,
                RunStatus.Completed,
                "database result survives",
                null));

            await WaitForAsync(async () =>
            {
                var (queue, _, nodes) = await SnapshotAsync(provider, "artifact-resilience-plan");
                return nodes.Single(node => node.NodeId == "B").Status == DelegationNodeStatus.Queued.ToString()
                    && queue.Any(item => item.WorkflowNodeId == "B");
            });

            var (queuedItems, _, _) = await SnapshotAsync(provider, "artifact-resilience-plan");
            var successorMessage = queuedItems.Single(item => item.WorkflowNodeId == "B").Message;
            Assert.Contains("route-prompts/v2:WorkflowNode", successorMessage, StringComparison.Ordinal);
            Assert.Contains("Workflow artifact metadata is unavailable", successorMessage, StringComparison.Ordinal);
            Assert.Contains("database result survives", successorMessage, StringComparison.Ordinal);

            var builder = new DelegationPlanDocumentBuilder(
                provider.GetRequiredService<IServiceScopeFactory>(),
                provider.GetRequiredService<IWorkflowArtifactStore>());
            var document = await builder.BuildAsync("artifact-resilience-plan", CancellationToken.None);

            Assert.NotNull(document);
            Assert.Equal(DelegationPlanStatus.Running.ToString(), document.Status);
            Assert.Equal(DelegationNodeStatus.Completed.ToString(), document.Nodes.Single(node => node.NodeId == "A").Status);
            Assert.Equal(DelegationNodeStatus.Queued.ToString(), document.Nodes.Single(node => node.NodeId == "B").Status);
            Assert.Null(document.ArtifactManifestRef);

            var (_, _, nodesBeforeFailure) = await SnapshotAsync(provider, "artifact-resilience-plan");
            var secondDelegationId = nodesBeforeFailure.Single(node => node.NodeId == "B").DelegationId!;
            notifier.Publish(new RunCompletedNotification(
                "artifact-run-b",
                "synthesizer",
                secondDelegationId,
                RunStatus.Failed,
                string.Empty,
                "node failed"));

            await WaitForAsync(async () =>
            {
                var (_, plan, _) = await SnapshotAsync(provider, "artifact-resilience-plan");
                return plan.Status == DelegationPlanStatus.Failed.ToString()
                    && notificationFactory.Notifications.Count == 1;
            });
            Assert.Contains("\"severity\":\"error\"", Assert.Single(notificationFactory.Notifications), StringComparison.Ordinal);
        }
        finally
        {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task StragglerRunCompletion_DoesNotResumeCancelledPlan()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("plan");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-plan-workspace-{Guid.NewGuid():N}");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<RouteDbContext>(opt => opt.UseNpgsql(connectionString));
        AddWorkflowArtifactServices(services, workspaceRoot);
        services.AddScoped<RouteQueue>();
        services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
        services.AddSingleton<IRunCompletedNotifier, RunCompletedNotifier>();
        services.AddSingleton<PlanScheduler>();

        await using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();
        }

        var planId = "plan-cancelled";
        using (var scope = provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
            await store.CreatePlanAsync(new DelegationPlanEntity
            {
                PlanId = planId,
                OwnerAgentId = "jarvis",
                OwnerUserId = "u-1",
                Channel = (int)ChannelKind.App,
                Status = DelegationPlanStatus.Pending.ToString(),
                FinalNodeId = "B",
                UserPromptSnapshot = "do a thing",
                CreatedAt = DateTimeOffset.UtcNow
            }, [MakeNode(planId, "B", "scribe", "concept", [])], CancellationToken.None);
        }

        var scheduler = provider.GetRequiredService<PlanScheduler>();
        var notifier = provider.GetRequiredService<IRunCompletedNotifier>();
        await scheduler.StartAsync(CancellationToken.None);
        try
        {
            await scheduler.TickAsync(planId, CancellationToken.None);
            var (_, _, nodesAfterTick) = await SnapshotAsync(provider, planId);
            var delegationId = nodesAfterTick.Single(n => n.NodeId == "B").DelegationId!;

            // Cancel the plan while the node's run is (conceptually) waiting on a
            // user question; the node flips Queued → Skipped.
            using (var scope = provider.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
                await store.CancelPlanAsync(planId, "Cancelled by user.", DateTimeOffset.UtcNow, CancellationToken.None);
            }

            // A straggler completion for the cancelled plan's node must be ignored:
            // no Skipped → Completed ghost flip, no owner resume.
            notifier.Publish(new RunCompletedNotification("run-ghost", "scribe", delegationId, RunStatus.Completed, "late-result", null));
            await Task.Delay(500);

            var (queue, plan, nodes) = await SnapshotAsync(provider, planId);
            Assert.Equal(DelegationPlanStatus.Cancelled.ToString(), plan.Status);
            Assert.Equal(DelegationNodeStatus.Skipped.ToString(), nodes.Single(n => n.NodeId == "B").Status);
            Assert.DoesNotContain(queue, q => q.AgentId == "jarvis");
        }
        finally
        {
            await scheduler.StopAsync(CancellationToken.None);        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MessageEndedRunningNode_QueuesExactlyOneRecoveryContinuation(bool stringEnums)
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("message-recovery");
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-plan-workspace-{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<RouteDbContext>(opt => opt.UseNpgsql(connectionString));
        AddWorkflowArtifactServices(services, workspaceRoot, "http://session.test");
        services.AddSingleton<IHttpClientFactory>(new MessageRecoveryHttpClientFactory(stringEnums));
        services.AddScoped<RouteQueue>();
        services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
        services.AddSingleton<IRunCompletedNotifier, RunCompletedNotifier>();
        services.AddSingleton<PlanScheduler>();
        await using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>().CreatePlanAsync(new DelegationPlanEntity
            {
                PlanId = "message-recovery-plan",
                OwnerAgentId = "jarvis",
                OwnerUserId = "u-1",
                Channel = (int)ChannelKind.App,
                Status = DelegationPlanStatus.Running.ToString(),
                FinalNodeId = "B",
                UserPromptSnapshot = "finish the task",
                CreatedAt = DateTimeOffset.UtcNow
            },
            [new DelegationNodeEntity
            {
                PlanId = "message-recovery-plan",
                NodeId = "B",
                TargetAgentId = "scribe",
                Task = "Produce the deliverable.",
                DependsOnJson = "[]",
                Status = DelegationNodeStatus.Running.ToString(),
                DelegationId = "delegation-b",
                ChildRunId = "child-run-b"
            }], CancellationToken.None);
        }

        try
        {
            var scheduler = provider.GetRequiredService<PlanScheduler>();
            await scheduler.TickAsync("message-recovery-plan", CancellationToken.None);
            await scheduler.TickAsync("message-recovery-plan", CancellationToken.None);

            var (queue, _, nodes) = await SnapshotAsync(provider, "message-recovery-plan");
            var recovery = Assert.Single(queue);
            Assert.Equal("scribe", recovery.AgentId);
            Assert.Equal("delegation-b", recovery.CorrelationId);
            Assert.Contains("route-prompts/v2:WorkflowRecovery", recovery.Message, StringComparison.Ordinal);
            Assert.Contains("## Recovery instruction", recovery.Message, StringComparison.Ordinal);
            Assert.Contains("## Resources", recovery.Message, StringComparison.Ordinal);
            Assert.Contains("## Previous assistant response", recovery.Message, StringComparison.Ordinal);
            var node = Assert.Single(nodes);
            Assert.Equal(1, node.MessageRecoveryAttemptCount);
            Assert.Equal("child-run-b", node.MessageRecoverySourceRunId);
            Assert.Equal(DelegationNodeStatus.Running.ToString(), node.Status);
        }
        finally
        {
            if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    private static DelegationNodeEntity MakeNode(string planId, string nodeId, string target, string task, IReadOnlyList<string> dependsOn, bool includeConversationHistory = false)
        => new()
        {
            PlanId = planId,
            NodeId = nodeId,
            TargetAgentId = target,
            Task = task,
            DependsOnJson = DelegationPlanStore.SerializeDependencies(dependsOn),
            ContinueOnFailure = false,
            IncludeConversationHistory = includeConversationHistory,
            Status = DelegationNodeStatus.Blocked.ToString()
        };

    private static AgentDelegateTool CreateAgentDelegateTool(
        IServiceProvider provider,
        IHttpClientFactory? httpClientFactory = null)
    {
        httpClientFactory ??= new RejectingHttpClientFactory();
        var config = provider.GetRequiredService<IConfiguration>();
        return new AgentDelegateTool(
            httpClientFactory,
            config,
            new DelegationStatusResolver(httpClientFactory, config));
    }

    private static AgentDelegationPlanAppendTool CreateAgentDelegationPlanAppendTool(IServiceProvider provider)
        => new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<PlanScheduler>());

    private static ToolContext CreateAgentDelegateContext(string argumentsJson)
    {
        var tool = BuiltInToolCatalog.All.Single(definition => definition.Name == "agent_delegate");
        return new ToolContext(
            AgentId: "researcher",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-researcher",
            ToolCallId: "call-chain-delegate",
            AgentConfig: new AgentRuntimeConfig(
                LlmProviderKind.OpenAI,
                "gpt-4o-mini",
                ["agent_delegate"],
                3,
                ["medium"])
            {
                DelegationAllowlist = ["synthesizer"]
            },
            Tool: tool,
            ArgumentsJson: argumentsJson,
            SessionBaseUrl: "http://session.test",
            ConnectBaseUrl: "http://connect.test");
    }

    private static ToolContext CreateAgentDelegationPlanAppendContext(string argumentsJson)
    {
        var tool = BuiltInToolCatalog.All.Single(definition => definition.Name == "agent_delegation_plan_append");
        return new ToolContext(
            AgentId: "researcher",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-researcher",
            ToolCallId: "call-chain-delegate",
            AgentConfig: new AgentRuntimeConfig(
                LlmProviderKind.OpenAI,
                "gpt-4o-mini",
                ["agent_delegation_plan_append"],
                3,
                ["medium"])
            {
                DelegationAllowlist = ["synthesizer"]
            },
            Tool: tool,
            ArgumentsJson: argumentsJson,
            SessionBaseUrl: "http://session.test",
            ConnectBaseUrl: "http://connect.test");
    }

    private static ToolContext CreateAgentDelegationPlanContext(string argumentsJson)
    {
        var tool = BuiltInToolCatalog.All.Single(definition => definition.Name == "agent_delegation_plan");
        return new ToolContext(
            AgentId: "researcher",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-researcher",
            ToolCallId: "call-create-plan",
            AgentConfig: new AgentRuntimeConfig(
                LlmProviderKind.OpenAI,
                "gpt-4o-mini",
                ["agent_delegation_plan"],
                3,
                ["medium"])
            {
                DelegationAllowlist = ["synthesizer"]
            },
            Tool: tool,
            ArgumentsJson: argumentsJson,
            SessionBaseUrl: "http://session.test",
            ConnectBaseUrl: "http://connect.test");
    }

    private static void AddWorkflowArtifactServices(IServiceCollection services, string workspaceRoot, string? sessionBaseUrl = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Tools:WorkspaceRoot"] = workspaceRoot,
                ["OpenParrot:SessionBaseUrl"] = sessionBaseUrl
            })
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<IWorkspacePathGuard, WorkspacePathGuard>();
        services.AddSingleton<IWorkflowArtifactStore, WorkflowArtifactStore>();
    }

    private sealed class RejectingHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name = "") => new(new RejectingHttpMessageHandler());
    }

    private sealed class RejectingHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException($"Unexpected HTTP request: {request.Method} {request.RequestUri}");
        }
    }

    private sealed class MessageRecoveryHttpClientFactory(bool stringEnums) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name = "") => new(new MessageRecoveryHandler(stringEnums));

        private sealed class MessageRecoveryHandler(bool stringEnums) : HttpMessageHandler
        {
            private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
            {
                Converters = { new JsonStringEnumConverter() }
            };

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri?.AbsolutePath;
                if (request.Method == HttpMethod.Get && path == "/api/runs/child-run-b")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new Run("child-run-b", "scribe", "u-1", ChannelKind.App, RunStatus.Running, DateTimeOffset.UtcNow), options: stringEnums ? _jsonOptions : null)
                    });
                }

                if (request.Method == HttpMethod.Get && path == "/api/runs/child-run-b/steps")
                {
                    var output = JsonSerializer.Serialize(new { items = new[] { new { type = "text", text = "Could you confirm the required format?" } } });
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new CursorPage<RunStep>([
                            new RunStep("step-b", "child-run-b", 1, RunStepType.ModelResponse, "completed", null, null, output, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(-1))
                        ]), options: stringEnums ? _jsonOptions : null)
                    });
                }

                throw new InvalidOperationException($"Unexpected HTTP request: {request.Method} {request.RequestUri}");
            }
        }
    }

    private sealed class UnavailableWorkflowArtifactStore : IWorkflowArtifactStore
    {
        public WorkflowNodeArtifactPaths GetNodePaths(string planId, string nodeId)
            => throw new IOException("artifact storage is unavailable");

        public WorkflowPlanArtifactSnapshot GetPlanSnapshot(string planId)
            => throw new IOException("artifact storage is unavailable");

        public IReadOnlyList<string> GetPreparedOutputDirectories(string planId) => [];

        public WorkflowArtifactAccessScope GetAccessScope(string planId, string? nodeId)
            => throw new IOException("artifact storage is unavailable");

        public Task EnsurePlanInitializedAsync(DelegationPlanEntity plan, CancellationToken cancellationToken)
            => throw new IOException("artifact storage is unavailable");

        public Task PrepareNodeAsync(
            DelegationPlanEntity plan,
            DelegationNodeEntity node,
            IReadOnlyList<DelegationNodeEntity> dependencies,
            CancellationToken cancellationToken)
            => throw new IOException("artifact storage is unavailable");

        public Task RecordNodeResultAsync(
            DelegationPlanEntity plan,
            DelegationNodeEntity node,
            DelegationNodeStatus status,
            string? finalText,
            string? failureReason,
            DateTimeOffset completedAt,
            CancellationToken cancellationToken)
            => throw new IOException("artifact storage is unavailable");

        public void EnsureWorkflowReadAllowed(string? artifactPlanId, string? artifactNodeId, string fullPath)
            => throw new IOException("artifact storage is unavailable");

        public void EnsureWorkflowWriteAllowed(
            string? artifactPlanId,
            string? artifactNodeId,
            string fullPath,
            bool allowOutputRoot = false,
            string argumentPath = "path")
            => throw new IOException("artifact storage is unavailable");

        public Task<int> DeleteExpiredRunDirectoriesAsync(
            DateTimeOffset cutoff,
            IReadOnlyCollection<string> activePlanIds,
            IReadOnlyCollection<string> expiredTerminalPlanIds,
            CancellationToken cancellationToken)
            => Task.FromResult(0);
    }

    private sealed class RecordingNotificationHttpClientFactory : IHttpClientFactory
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Notifications { get; } = new();

        public HttpClient CreateClient(string name = "") => new(new Handler(this));

        private sealed class Handler(RecordingNotificationHttpClientFactory owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/api/notifications")
                {
                    owner.Notifications.Enqueue(await request.Content!.ReadAsStringAsync(cancellationToken));
                    return new HttpResponseMessage(HttpStatusCode.Created);
                }

                throw new InvalidOperationException($"Unexpected HTTP request: {request.Method} {request.RequestUri}");
            }
        }
    }

    private sealed class RecordingDelegationHttpClientFactory : IHttpClientFactory
    {
        public List<(HttpMethod Method, string Path)> Requests { get; } = [];

        public HttpClient CreateClient(string name = "") => new(new RecordingDelegationHttpMessageHandler(this));

        private sealed class RecordingDelegationHttpMessageHandler(RecordingDelegationHttpClientFactory owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                var path = request.RequestUri?.AbsolutePath ?? string.Empty;
                owner.Requests.Add((request.Method, path));

                if (request.Method == HttpMethod.Get && path == "/api/agents/synthesizer")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new
                        {
                            agentId = "synthesizer",
                            displayName = "Synthesizer",
                            provider = "OpenAI",
                            model = "gpt-4o-mini",
                            updatedAt = DateTimeOffset.UtcNow
                        })
                    });
                }

                if (request.Method == HttpMethod.Post && path == "/api/route")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)
                    {
                        Content = JsonContent.Create(new RoutedRequest(
                            "request-42",
                            "synthesizer",
                            "synthesizer",
                            DateTimeOffset.UtcNow))
                    });
                }

                if (request.Method == HttpMethod.Get && path.StartsWith("/api/runs/by-correlation/", StringComparison.Ordinal))
                {
                    var delegationId = path[(path.LastIndexOf('/') + 1)..];
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new Run(
                            "child-run-42",
                            "synthesizer",
                            "u-1",
                            ChannelKind.App,
                            RunStatus.Completed,
                            DateTimeOffset.UtcNow,
                            CompletedAt: DateTimeOffset.UtcNow,
                            CorrelationId: delegationId))
                    });
                }

                if (request.Method == HttpMethod.Get && path == "/api/runs/child-run-42/steps")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new CursorPage<RunStep>([]))
                    });
                }

                throw new InvalidOperationException($"Unexpected HTTP request: {request.Method} {request.RequestUri}");
            }
        }
    }

    private static async Task<(IReadOnlyList<RouteQueueItem> queue, DelegationPlanEntity plan, IReadOnlyList<DelegationNodeEntity> nodes)> SnapshotAsync(IServiceProvider provider, string planId)
    {
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var queue = await db.QueueItems.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
        var plan = await db.DelegationPlans.AsNoTracking().FirstAsync(p => p.PlanId == planId);
        var nodes = await db.DelegationNodes.AsNoTracking().Where(n => n.PlanId == planId).OrderBy(n => n.Id).ToListAsync();
        return (queue, plan, nodes);
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Condition not met within 5s.");
    }
}

[Collection("postgres")]
public sealed class DelegationPlanTemplateStoreTests(PostgresFixture postgres)
{
    [Fact]
    public async Task UpsertGetListDelete_RoundTripsTemplate()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("template");
        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(opt => opt.UseNpgsql(databaseConnection));
        services.AddScoped<IDelegationPlanTemplateStore, DelegationPlanTemplateStore>();
        await using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
        }

        using (var scope = provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanTemplateStore>();
            await store.UpsertAsync(new DelegationPlanTemplateEntity
            {
                TemplateId = "t-1",
                OwnerUserId = "u-1",
                OwnerAgentId = "jarvis",
                Name = "Expose pipeline",
                Description = "Concept + tech => expose",
                FinalNodeId = "D",
                NodesJson = DelegationPlanTemplateStore.SerializeNodes(new List<DelegationPlanNodeSubmission>
                {
                    new("B", "scribe", "concept"),
                    new("C", "researcher", "tech"),
                    new("D", "synthesizer", "combine", DependsOn: ["B", "C"], IncludeConversationHistory: true),
                }),
                LayoutJson = DelegationPlanTemplateStore.SerializeLayout(new List<DelegationPlanTemplateNodeLayout>
                {
                    new("B", 100, 100),
                    new("C", 100, 250),
                    new("D", 350, 175),
                }),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            }, CancellationToken.None);
        }

        using (var scope = provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanTemplateStore>();
            var list = await store.ListAsync("u-1", CancellationToken.None);
            Assert.Single(list);
            Assert.Equal("Expose pipeline", list[0].Name);
            var nodes = DelegationPlanTemplateStore.DeserializeNodes(list[0].NodesJson);
            Assert.Equal(3, nodes.Count);
            Assert.Contains(nodes, n => n.NodeId == "D" && n.DependsOn != null && n.DependsOn.Count == 2);
            Assert.Contains(nodes, n => n.NodeId == "D" && n.IncludeConversationHistory);

            var byId = await store.GetAsync("t-1", CancellationToken.None);
            Assert.NotNull(byId);
            var layout = DelegationPlanTemplateStore.DeserializeLayout(byId!.LayoutJson);
            Assert.Equal(3, layout.Count);
        }

        using (var scope = provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanTemplateStore>();
            var deleted = await store.DeleteAsync("t-1", "u-1", CancellationToken.None);
            Assert.True(deleted);
            Assert.Empty(await store.ListAsync("u-1", CancellationToken.None));
        }
    }

    [Fact]
    public async Task ListRunsAsync_ReturnsMostRecentFirst()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("template");
        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(opt => opt.UseNpgsql(databaseConnection));
        services.AddScoped<IDelegationPlanTemplateStore, DelegationPlanTemplateStore>();
        services.AddScoped<IDelegationPlanStore, DelegationPlanStore>();
        await using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
            var planStore = scope.ServiceProvider.GetRequiredService<IDelegationPlanStore>();
            for (var i = 0; i < 5; i++)
            {
                await planStore.CreatePlanAsync(new DelegationPlanEntity
                {
                    PlanId = $"plan-{i}",
                    OwnerAgentId = "jarvis",
                    OwnerUserId = "u-1",
                    Channel = (int)ChannelKind.App,
                    Status = DelegationPlanStatus.Completed.ToString(),
                    UserPromptSnapshot = "x",
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(i),
                    TemplateId = "t-1"
                }, [], CancellationToken.None);
            }
        }

        using (var scope = provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDelegationPlanTemplateStore>();
            var runs = await store.ListRunsAsync("t-1", limit: 3, CancellationToken.None);
            Assert.Equal(3, runs.Count);
            Assert.Equal("plan-4", runs[0].PlanId);
            Assert.Equal("plan-3", runs[1].PlanId);
            Assert.Equal("plan-2", runs[2].PlanId);
        }
    }
}
