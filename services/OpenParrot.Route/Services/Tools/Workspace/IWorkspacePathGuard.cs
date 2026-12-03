namespace OpenParrot.Route.Services.Tools.Workspace;

using OpenParrot.Shared.Filesystem;

/// <summary>
/// Owns the rules that govern which paths built-in tools may read from / write to
/// within the configured agent workspace root. Replaces the static
/// <c>Resolve*Workspace* / Ensure*Workspace*</c> helpers previously embedded in
/// <c>ToolExecutor</c>.
/// </summary>
public interface IWorkspacePathGuard
{
    string ResolveWorkspaceRoot();

    string ResolveCommandsRoot();

    string ResolveWorkspacePath(string? requestedPath);

    string ResolveWorkspaceRelativePath(string? requestedPath, bool allowRoot = false);

    IRootedFileSystemSession OpenWorkspace();

    string NormalizeWorkspaceAlias(string requestedPath);

    bool IsVirtualWorkspaceAbsolutePath(string requestedPath);

    void EnsureReadableWorkspacePath(string? requestedPath);

    string? DescribeSettingsBackedFileReadViolation(string? requestedPath);

    void EnsureWritableWorkspacePath(string agentId, string? requestedPath);

    string? DescribeSettingsBackedFileWriteViolation(string? requestedPath);

    void EnsureWritableWorkspacePathResolved(string agentId, string fullPath);

    void EnsurePathDoesNotTargetWorkspaceRoot(string fullPath);

    void EnsureParentDirectory(string path);

    string ResolveRelativePath(string root, string? relativePath, string label, bool allowMissing);

    string ResolveSandboxScratchRoot(string workspaceRoot);
}
