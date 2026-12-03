using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;

namespace OpenParrot.ToolRunner;

internal sealed class WorkerPathPolicy(IConfiguration configuration)
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    public string WorkspaceRoot => ResolveConfiguredRoot(
        "OpenParrot:ToolRunner:WorkspaceRoot",
        "OpenParrot:Tools:WorkspaceRoot",
        "/workspace");

    public string CommandsRoot => ResolveConfiguredRoot(
        "OpenParrot:ToolRunner:CommandsRoot",
        "OpenParrot:Tools:CommandsRoot",
        "/workspace/tools");

    public string ResolveCommand(string relativePath)
        => ResolveExistingRelativePath(CommandsRoot, relativePath, fileRequired: true, "command path");

    public string ResolveCommand(string relativePath, string root)
        => ResolveExistingRelativePath(root, relativePath, fileRequired: true, "command path");

    public string? ResolveWorkingDirectory(
        ToolRunnerExecutionRequest request,
        string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        var directory = ResolveExistingRelativePath(WorkspaceRoot, relativePath, fileRequired: false, "working directory");
        if (string.Equals(
                Path.TrimEndingDirectorySeparator(directory),
                Path.TrimEndingDirectorySeparator(WorkspaceRoot),
                PathComparison))
        {
            throw new WorkerPolicyException("path_too_broad",
                "The external tool working directory must not expose the workspace root.");
        }

        EnsureProtectedReadAllowed(request, directory, "working directory");
        return directory;
    }

    public string ResolveWritableDirectory(
        ToolRunnerExecutionRequest request,
        ExternalToolCommand command)
    {
        var artifactPlanId = request.Context.WorkflowArtifactPlanId ?? request.Context.WorkflowPlanId;
        var artifactNodeId = request.Context.WorkflowArtifactNodeId ?? request.Context.WorkflowNodeId;
        var outputRoot = ResolveRelativePath(WorkspaceRoot, ".tool-outputs", "tool output root");
        var path = ResolveRelativePath(outputRoot, ScratchSegment(request.ExecutionId), "execution output directory");

        if (!string.IsNullOrWhiteSpace(artifactPlanId))
        {
            if (string.IsNullOrWhiteSpace(artifactNodeId))
            {
                throw new WorkerPolicyException(
                    "workflow_artifacts_read_only",
                    "This workflow continuation has read-only artifact access.");
            }

            // Workflow output is transported as a bounded archive. The worker never
            // mounts Route's artifact tree and writes only to this execution stage.
        }
        else
        {
            if (string.Equals(
                    Path.TrimEndingDirectorySeparator(path),
                    Path.TrimEndingDirectorySeparator(WorkspaceRoot),
                    PathComparison))
            {
                throw new WorkerPolicyException("path_too_broad",
                    "The external tool writable directory must not be the workspace root.");
            }
            EnsureNotInside(path, WorkflowArtifactRoot,
                "Workflow artifacts can be changed only by an active workflow node.");
            EnsureNotInside(path, CommandsRoot, "External tools cannot write to the command directory.");
            EnsureNotInside(path, Path.Combine(WorkspaceRoot, "agents"),
                "External tools cannot write to protected agent data.");
            EnsureNotInside(path, Path.Combine(WorkspaceRoot, "skills"),
                "External tools cannot write to protected skill data.");
            EnsureNotInside(path, Path.Combine(WorkspaceRoot, "data"),
                "External tools cannot write to protected service data.");
        }

        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute);
        EnsureExistingPathInside(path, WorkspaceRoot, "writable directory");
        return path;
    }

    public IReadOnlyList<string> ResolveReadOnlyDirectories(
        ToolRunnerExecutionRequest request,
        ExternalToolCommand command)
    {
        var directories = (command.ReadOnlyDirectories ?? [])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => ResolveExistingRelativePath(WorkspaceRoot, path, fileRequired: false, "read-only directory"))
            .ToList();

        if (directories.Any(path => string.Equals(
                Path.TrimEndingDirectorySeparator(path),
                Path.TrimEndingDirectorySeparator(WorkspaceRoot),
                PathComparison)))
        {
            throw new WorkerPolicyException("path_too_broad",
                "An external tool read-only directory must not expose the workspace root.");
        }
        foreach (var directory in directories)
        {
            EnsureProtectedReadAllowed(request, directory, "read-only directory");
        }

        return directories.Distinct(PathComparison == StringComparison.Ordinal
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private void EnsureProtectedReadAllowed(
        ToolRunnerExecutionRequest request,
        string path,
        string label)
    {
        var protectedRoots = new[]
        {
            Path.Combine(WorkspaceRoot, "agents"),
            Path.Combine(WorkspaceRoot, "skills"),
            Path.Combine(WorkspaceRoot, "data")
        };
        if (!protectedRoots.Any(root => IsSameOrInside(path, root)))
        {
            return;
        }

        var planId = request.Context.WorkflowArtifactPlanId ?? request.Context.WorkflowPlanId;
        var nodeId = request.Context.WorkflowArtifactNodeId ?? request.Context.WorkflowNodeId;
        var scope = ResolveWorkflowScope(planId, nodeId);
        if (scope is not null
            && (scope.ReadOnlyPaths.Any(allowed => IsSameOrInside(path, allowed))
                || scope.WritableOutputDirectory is not null && IsSameOrInside(path, scope.WritableOutputDirectory)))
        {
            return;
        }

        throw new WorkerPolicyException("protected_path", $"The external tool {label} exposes protected workspace data.");
    }

    public WorkerWorkflowScope? ResolveWorkflowScope(string? planId, string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(planId))
        {
            return null;
        }

        var planRoot = ResolveRelativePath(WorkflowArtifactRoot, SanitizeSegment(planId), "workflow plan");
        if (!File.Exists(Path.Combine(planRoot, "manifest.json")))
        {
            throw new WorkerPolicyException("workflow_not_prepared", "The workflow artifacts are not prepared for execution.");
        }

        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return new WorkerWorkflowScope(WorkflowArtifactRoot, planRoot, null, [planRoot]);
        }

        var nodeRoot = ResolveRelativePath(
            planRoot,
            Path.Combine("nodes", SanitizeSegment(nodeId)),
            "workflow node");
        var inputManifest = Path.Combine(nodeRoot, "input-manifest.json");
        var output = Path.Combine(nodeRoot, "outputs");
        if (!File.Exists(inputManifest) || !Directory.Exists(output))
        {
            throw new WorkerPolicyException("workflow_not_prepared", "The workflow node artifacts are not prepared for execution.");
        }

        var readOnly = new List<string> { inputManifest };
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(inputManifest));
            if (document.RootElement.TryGetProperty("dependencies", out var dependencies)
                && dependencies.ValueKind == JsonValueKind.Array)
            {
                foreach (var dependency in dependencies.EnumerateArray())
                {
                    AddWorkspaceArtifactPath(dependency, "resultWorkspacePath", planRoot, readOnly);
                    AddWorkspaceArtifactPath(dependency, "outputDirectoryWorkspacePath", planRoot, readOnly);
                }
            }

            if (document.RootElement.TryGetProperty("workflowResultInput", out var workflowResultInput)
                && workflowResultInput.ValueKind == JsonValueKind.Object)
            {
                AddWorkspaceArtifactPath(workflowResultInput, "workspacePath", planRoot, readOnly);
            }
        }
        catch (JsonException)
        {
            throw new WorkerPolicyException("workflow_not_prepared", "The workflow node artifact manifest is invalid.");
        }

        return new WorkerWorkflowScope(
            WorkflowArtifactRoot,
            planRoot,
            output,
            readOnly.Distinct(StringComparer.Ordinal).ToArray());
    }

    private string WorkflowArtifactRoot => ResolveRelativePath(
        WorkspaceRoot,
        Path.Combine("data", "route", "workflow-runs"),
        "workflow artifact root");

    private string GetWorkflowOutputDirectory(string planId, string nodeId)
        => ResolveRelativePath(
            WorkflowArtifactRoot,
            Path.Combine(SanitizeSegment(planId), "nodes", SanitizeSegment(nodeId), "outputs"),
            "workflow output directory");

    private void AddWorkspaceArtifactPath(
        JsonElement owner,
        string propertyName,
        string planRoot,
        ICollection<string> result)
    {
        if (!owner.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(property.GetString()))
        {
            return;
        }

        var path = ResolveRelativePath(WorkspaceRoot, property.GetString()!, "workflow artifact path");
        EnsureSameOrInside(path, planRoot, "A workflow artifact path escaped the active plan.");
        result.Add(path);
    }

    private string ResolveConfiguredRoot(string primaryKey, string legacyKey, string fallback)
    {
        var path = Path.GetFullPath(configuration[primaryKey] ?? configuration[legacyKey] ?? fallback);
        if (!Directory.Exists(path))
        {
            throw new WorkerPolicyException("workspace_unavailable", "The external tool workspace is unavailable.");
        }

        return path;
    }

    private string ResolveExistingRelativePath(string root, string? relativePath, bool fileRequired, string label)
    {
        var candidate = ResolveRelativePath(root, relativePath, label);
        if (fileRequired ? !File.Exists(candidate) : !Directory.Exists(candidate))
        {
            throw new WorkerPolicyException("resource_unavailable", $"The requested {label} is unavailable.");
        }

        EnsureExistingPathInside(candidate, root, label);
        return candidate;
    }

    private static string ResolveRelativePath(string root, string? relativePath, string label)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            throw new WorkerPolicyException("relative_path_required", $"The {label} must be a non-empty relative path.");
        }

        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var candidate = Path.GetFullPath(Path.Combine(normalizedRoot, relativePath));
        EnsureSameOrInside(candidate, normalizedRoot, $"The {label} must stay within its allowed root.");
        return candidate;
    }

    private static void EnsureExistingPathInside(string path, string root, string label)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var relative = Path.GetRelativePath(normalizedRoot, path);
        var current = normalizedRoot;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists || string.IsNullOrWhiteSpace(info.LinkTarget))
            {
                continue;
            }

            var target = info.ResolveLinkTarget(returnFinalTarget: true)
                ?? throw new WorkerPolicyException("resource_unavailable", $"The requested {label} is unavailable.");
            current = Path.GetFullPath(target.FullName);
            EnsureSameOrInside(current, normalizedRoot, $"The {label} resolves outside its allowed root.");
        }

        EnsureSameOrInside(current, normalizedRoot, $"The {label} resolves outside its allowed root.");
    }

    private static void EnsureSameOrInside(string path, string root, string message)
    {
        if (!IsSameOrInside(path, root))
        {
            throw new WorkerPolicyException("path_outside_allowed_root", message);
        }
    }

    private static void EnsureNotInside(string path, string root, string message)
    {
        if (IsSameOrInside(path, root))
        {
            throw new WorkerPolicyException("workflow_artifact_write_forbidden", message);
        }
    }

    private static bool IsSameOrInside(string path, string root)
    {
        var normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return string.Equals(normalizedPath, normalizedRoot, PathComparison)
            || normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, PathComparison);
    }

    internal static string SanitizeSegment(string value)
    {
        var chars = value.Trim().Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_').ToArray();
        var sanitized = new string(chars).Trim('.');
        if (sanitized.Length > 0 && sanitized is not "." and not "..")
        {
            return sanitized;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        return $"item-{hash[..12]}";
    }

    internal static string ScratchSegment(string value)
    {
        var stem = SanitizeSegment(value);
        if (stem.Length > 48)
        {
            stem = stem[..48].TrimEnd('.');
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        return $"{stem}-{hash}";
    }
}

internal sealed record WorkerWorkflowScope(
    string ArtifactRoot,
    string PlanRoot,
    string? WritableOutputDirectory,
    IReadOnlyList<string> ReadOnlyPaths);

internal sealed class WorkerPolicyException(string code, string safeMessage) : Exception(safeMessage)
{
    public string Code { get; } = code;
    public string SafeMessage { get; } = safeMessage;
}
