using Microsoft.Extensions.Configuration;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Workspace;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

public sealed class WorkflowArtifactStoreTests
{
    [Fact]
    public async Task Erasure_RemovesOnlyOwnedPlan_AndRejectsLateArtifactWrites()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-artifact-erasure-{Guid.NewGuid():N}");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenParrot:Tools:WorkspaceRoot"] = root }).Build();
        var store = new WorkflowArtifactStore(new WorkspacePathGuard(config));
        var own = new DelegationPlanEntity { PlanId = "private-plan", OwnerUserId = "private-user", OwnerAgentId = "agent", Status = "Running", UserPromptSnapshot = "private" };
        var other = new DelegationPlanEntity { PlanId = "other-plan", OwnerUserId = "other-user", OwnerAgentId = "agent", Status = "Running", UserPromptSnapshot = "keep" };
        try
        {
            await store.EnsurePlanInitializedAsync(own, CancellationToken.None);
            await store.EnsurePlanInitializedAsync(other, CancellationToken.None);
            var ownPath = store.GetNodePaths(own.PlanId, "node").OutputDirectoryWorkspacePath;
            Directory.CreateDirectory(Path.Combine(root, ownPath));
            await File.WriteAllTextAsync(Path.Combine(root, ownPath, "private.txt"), "private content");
            await store.ErasePlanAsync(own.PlanId, CancellationToken.None);
            await store.ErasePlanAsync(own.PlanId, CancellationToken.None);
            Assert.False(Directory.Exists(Path.Combine(root, ownPath)));
            Assert.NotNull(store.GetPlanSnapshot(other.PlanId));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.EnsurePlanInitializedAsync(own, CancellationToken.None));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("result.json", "{}")]
    [InlineData("nested/result.json", "{}")]
    [InlineData("result.json", "{\"nodeId\":\"fake-node\",\"artifacts\":[]}")]
    public async Task RebuildManifest_TreatsWorkerResultJsonAsOutput_NotNodeMetadata(string outputPath, string content)
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-artifact-test-{Guid.NewGuid():N}");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Tools:WorkspaceRoot"] = workspaceRoot
        }).Build();
        var store = new WorkflowArtifactStore(new WorkspacePathGuard(config));
        var plan = new DelegationPlanEntity
        {
            PlanId = "plan-1", OwnerAgentId = "owner", OwnerUserId = "user-1",
            Status = DelegationPlanStatus.Running.ToString(), UserPromptSnapshot = "Create JSON"
        };
        var node = new DelegationNodeEntity
        {
            PlanId = plan.PlanId, NodeId = "node-1", TargetAgentId = "worker", Task = "Create JSON",
            DependsOnJson = "[]", Status = DelegationNodeStatus.Running.ToString()
        };

        try
        {
            await store.EnsurePlanInitializedAsync(plan, CancellationToken.None);
            await store.PrepareNodeAsync(plan, node, [], CancellationToken.None);
            var paths = store.GetNodePaths(plan.PlanId, node.NodeId);
            var output = Path.Combine(workspaceRoot, paths.OutputDirectoryWorkspacePath, outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            await File.WriteAllTextAsync(output, content);

            // Scheduler initialization must work even before the node completes.
            await store.EnsurePlanInitializedAsync(plan, CancellationToken.None);
            Assert.Empty(store.GetPlanSnapshot(plan.PlanId).Nodes);

            await store.RecordNodeResultAsync(plan, node, DelegationNodeStatus.Completed,
                null, null, DateTimeOffset.UtcNow, CancellationToken.None);
            await store.EnsurePlanInitializedAsync(plan, CancellationToken.None);

            var snapshot = store.GetPlanSnapshot(plan.PlanId);
            Assert.Equal(node.NodeId, Assert.Single(snapshot.Nodes).Key);
            Assert.Single(snapshot.Artifacts);
            Assert.Single(snapshot.Nodes[node.NodeId].Artifacts);
            Assert.Equal(content, await File.ReadAllTextAsync(output));
        }
        finally
        {
            if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, recursive: true);
        }
    }
}
