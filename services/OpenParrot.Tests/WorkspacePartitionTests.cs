using Microsoft.Extensions.Configuration;
using OpenParrot.Route.Services.Tools.Workspace;
using OpenParrot.Shared.Filesystem;
using Xunit;

namespace OpenParrot.Tests;

public sealed class WorkspacePartitionTests : IDisposable
{
    private readonly string _workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-workspace-root-{Guid.NewGuid():N}");
    private readonly string _routeRoot = Path.Combine(Path.GetTempPath(), $"openparrot-route-root-{Guid.NewGuid():N}");

    public WorkspacePartitionTests()
    {
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "data"));
        Directory.CreateDirectory(_routeRoot);
    }

    [Fact]
    public void ConfiguredPartition_PreservesLogicalPathsAndBlocksCrossPartitionMoves()
    {
        if (OperatingSystem.IsWindows()) return;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Tools:WorkspaceRoot"] = _workspaceRoot,
                ["OpenParrot:Tools:WorkspacePartitions:0:RelativePath"] = "data/route",
                ["OpenParrot:Tools:WorkspacePartitions:0:Root"] = _routeRoot
            })
            .Build();
        var guard = new WorkspacePathGuard(configuration);

        using var workspace = guard.OpenWorkspace();
        workspace.WriteAllText("data/route/workflow-runs/plan-1/result.md", "result", overwrite: false);
        workspace.WriteAllText("ordinary.md", "ordinary", overwrite: false);

        Assert.Equal("result", File.ReadAllText(Path.Combine(_routeRoot, "workflow-runs", "plan-1", "result.md")));
        Assert.Equal(
            "data/route/workflow-runs/plan-1/result.md",
            workspace.GetEntry("data/route/workflow-runs/plan-1/result.md").RelativePath);
        Assert.Contains(
            workspace.Enumerate("data", recursive: true),
            entry => entry.RelativePath == "data/route/workflow-runs/plan-1/result.md");

        var moveError = Assert.Throws<RootedFileSystemException>(() =>
            workspace.Move("ordinary.md", "data/route/ordinary.md"));
        Assert.Equal(RootedFileSystemFailure.PolicyDenied, moveError.Failure);
        var deleteError = Assert.Throws<RootedFileSystemException>(() =>
            workspace.Delete("data/route", recursive: true));
        Assert.Equal(RootedFileSystemFailure.PolicyDenied, deleteError.Failure);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceRoot)) Directory.Delete(_workspaceRoot, recursive: true);
        if (Directory.Exists(_routeRoot)) Directory.Delete(_routeRoot, recursive: true);
    }
}
