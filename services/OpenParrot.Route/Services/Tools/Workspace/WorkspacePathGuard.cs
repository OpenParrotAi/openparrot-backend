using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Shared.Filesystem;

namespace OpenParrot.Route.Services.Tools.Workspace;

/// <summary>
/// Owns the rules that govern which paths built-in tools may read from / write to
/// within the configured agent workspace root. Replaces the static
/// <c>Resolve*Workspace* / Ensure*Workspace*</c> helpers previously embedded in
/// <c>ToolExecutor</c>.
/// </summary>
public sealed class WorkspacePathGuard : IWorkspacePathGuard
{
    private readonly IConfiguration _config;
    private readonly IRootedFileSystem _fileSystem;

    public WorkspacePathGuard(IConfiguration config)
        : this(config, new RootedFileSystem())
    {
    }

    public WorkspacePathGuard(IConfiguration config, IRootedFileSystem fileSystem)
    {
        _config = config;
        _fileSystem = fileSystem;
    }

    public string ResolveWorkspaceRoot()
    {
        var configured = _config["OpenParrot:Tools:WorkspaceRoot"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        if (Directory.Exists("/workspace"))
        {
            return "/workspace";
        }

        for (var directory = new DirectoryInfo(Directory.GetCurrentDirectory()); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "docker", "workspace");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return Directory.GetCurrentDirectory();
    }

    public string ResolveCommandsRoot()
    {
        var configured = _config["OpenParrot:Tools:CommandsRoot"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        if (Directory.Exists("/workspace/tools"))
        {
            return "/workspace/tools";
        }

        return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "docker", "workspace", "tools"));
    }

    public string ResolveWorkspacePath(string? requestedPath)
    {
        var relative = ResolveWorkspaceRelativePath(requestedPath, allowRoot: true);
        return relative.Length == 0
            ? Path.GetFullPath(ResolveWorkspaceRoot())
            : Path.GetFullPath(Path.Combine(ResolveWorkspaceRoot(), relative.Replace('/', Path.DirectorySeparatorChar)));
    }

    public string ResolveWorkspaceRelativePath(string? requestedPath, bool allowRoot = false)
    {
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            throw new ToolUsageException(
                "path_blank",
                ToolExecutionFailureKind.InvalidArguments,
                "The path argument must not be blank.",
                argumentPath: "path",
                recoveryHint: "Provide a normalized workspace-relative path. Use '.' when the tool supports the workspace root.");
        }
        var virtualWorkspaceAlias = IsVirtualWorkspaceAbsolutePath(requestedPath);
        if (Path.IsPathRooted(requestedPath) && !virtualWorkspaceAlias)
        {
            throw new ToolTerminalException(
                "path_outside_workspace",
                ToolExecutionFailureKind.PolicyDenied,
                "The requested file path must stay within the configured workspace root.");
        }

        var requested = (virtualWorkspaceAlias ? NormalizeWorkspaceAlias(requestedPath) : requestedPath).Trim().Replace('\\', '/');
        if (requested != "." && requested.Split('/').Any(segment => segment.Length == 0 || segment is "." or ".."))
        {
            throw new ToolTerminalException(
                "workspace_path_not_normalized",
                ToolExecutionFailureKind.PolicyDenied,
                "Workspace paths must be normalized and cannot contain empty, current-directory, or parent-directory segments.");
        }

        var aliased = NormalizeWorkspaceAlias(requested);
        if (aliased == ".")
        {
            if (allowRoot) return string.Empty;
            throw new ToolUsageException("workspace_root_not_mutable", ToolExecutionFailureKind.UnsupportedOperation,
                "The workspace root cannot be modified by this tool.", "path");
        }

        using var workspace = OpenWorkspace();
        return workspace.NormalizeRelativePath(aliased, allowRoot);
    }

    public IRootedFileSystemSession OpenWorkspace()
    {
        var root = Path.GetFullPath(ResolveWorkspaceRoot());
        // The configured root is administrator-managed. Creating that trusted anchor is
        // distinct from operating on an untrusted user-relative path beneath it.
        Directory.CreateDirectory(root);
        var rootSession = _fileSystem.OpenRoot(root);
        var partitions = new List<(string RelativePath, IRootedFileSystemSession Session)>();
        try
        {
            foreach (var partition in _config.GetSection("OpenParrot:Tools:WorkspacePartitions").GetChildren())
            {
                var relativePath = rootSession.NormalizeRelativePath(partition["RelativePath"]);
                var absoluteRoot = partition["Root"];
                if (string.IsNullOrWhiteSpace(absoluteRoot) || !Path.IsPathFullyQualified(absoluteRoot))
                {
                    throw new InvalidOperationException($"Workspace partition '{relativePath}' must have an absolute root.");
                }
                if (partitions.Any(existing => string.Equals(existing.RelativePath, relativePath, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException($"Workspace partition '{relativePath}' is configured more than once.");
                }
                partitions.Add((relativePath, _fileSystem.OpenRoot(Path.GetFullPath(absoluteRoot))));
            }
            return partitions.Count == 0
                ? rootSession
                : new PartitionedRootedFileSystemSession(rootSession, partitions);
        }
        catch
        {
            foreach (var partition in partitions)
            {
                partition.Session.Dispose();
            }
            rootSession.Dispose();
            throw;
        }
    }

    public string NormalizeWorkspaceAlias(string requestedPath)
    {
        var normalizedPath = requestedPath
            .Replace('\\', '/')
            .TrimStart('/');
        var usedWorkspaceRootAlias = false;

        if (normalizedPath.Length == 0)
        {
            return ".";
        }

        if (normalizedPath.Equals("workspace", StringComparison.OrdinalIgnoreCase))
        {
            return ".";
        }

        if (normalizedPath.StartsWith("workspace/", StringComparison.OrdinalIgnoreCase))
        {
            normalizedPath = normalizedPath["workspace/".Length..];
            usedWorkspaceRootAlias = true;
        }

        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 4
            && string.Equals(segments[0], "agents", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[2], "skills", StringComparison.OrdinalIgnoreCase))
        {
            return string.Join('/', ["skills", .. segments[3..]]);
        }

        return usedWorkspaceRootAlias ? normalizedPath : requestedPath;
    }

    public bool IsVirtualWorkspaceAbsolutePath(string requestedPath)
    {
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            return false;
        }

        var normalizedPath = requestedPath.Replace('\\', '/');
        return normalizedPath.Equals("/workspace", StringComparison.OrdinalIgnoreCase)
            || normalizedPath.StartsWith("/workspace/", StringComparison.OrdinalIgnoreCase);
    }

    public void EnsureReadableWorkspacePath(string? requestedPath)
    {
        var violation = DescribeSettingsBackedFileReadViolation(requestedPath);
        if (violation is not null)
        {
            var dedicatedTool = FindMentionedSettingsTool(violation, "settings_read");
            throw new ToolUsageException(
                "wrong_tool_for_resource",
                ToolExecutionFailureKind.UnsupportedOperation,
                $"This resource must be read with {dedicatedTool} instead of file_read.",
                argumentPath: "path",
                recoveryHint: $"Use {dedicatedTool} instead of a workspace file tool.");
        }
    }

    public string? DescribeSettingsBackedFileReadViolation(string? requestedPath)
    {
        if (!IsSettingsEnabled() || string.IsNullOrWhiteSpace(requestedPath))
        {
            return null;
        }

        var normalizedPath = NormalizeWorkspaceAlias(requestedPath).Replace('\\', '/');
        if (TryResolveSettingsResourceTypeFromPath(normalizedPath, out var resourceType))
        {
            return $"'{requestedPath}' is a Settings-backed runtime-owned artifact. Use {GetDedicatedSettingsReadToolName(resourceType)} instead of file_read.";
        }

        if (normalizedPath.StartsWith("skills/", StringComparison.OrdinalIgnoreCase)
            && normalizedPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            return $"'{requestedPath}' is a Settings-backed skill. Use settings_skill_read instead of file_read.";
        }

        return null;
    }

    public void EnsureWritableWorkspacePath(string agentId, string? requestedPath)
    {
        var violation = DescribeSettingsBackedFileWriteViolation(requestedPath);
        if (violation is not null)
        {
            var dedicatedTool = FindMentionedSettingsTool(violation, "settings_write");
            throw new ToolUsageException(
                "wrong_tool_for_resource",
                ToolExecutionFailureKind.UnsupportedOperation,
                $"This resource must be changed with {dedicatedTool} instead of a workspace file tool.",
                argumentPath: "path",
                recoveryHint: $"Use {dedicatedTool} instead of a workspace file tool.");
        }

        var fullPath = ResolveWorkspacePath(requestedPath);
        EnsureWritableWorkspacePathResolved(agentId, fullPath);
    }

    public string? DescribeSettingsBackedFileWriteViolation(string? requestedPath)
    {
        if (!IsSettingsEnabled() || string.IsNullOrWhiteSpace(requestedPath))
        {
            return null;
        }

        var normalizedPath = NormalizeWorkspaceAlias(requestedPath).Replace('\\', '/');
        if (TryResolveSettingsResourceTypeFromPath(normalizedPath, out var resourceType))
        {
            return $"'{requestedPath}' is a Settings-backed runtime-owned artifact. Use {GetDedicatedSettingsWriteToolName(resourceType)} instead of file_write, file_attach, or file_delete.";
        }

        if (normalizedPath.StartsWith("skills/", StringComparison.OrdinalIgnoreCase))
        {
            return $"'{requestedPath}' is not writable through file_write, file_attach, or file_delete. Use settings_skill_write for Settings-backed skills.";
        }

        return null;
    }

    public void EnsureWritableWorkspacePathResolved(string agentId, string fullPath)
    {
        var workspaceRoot = Path.TrimEndingDirectorySeparator(ResolveWorkspaceRoot());
        var normalizedFullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
        var protectedRoots = new[]
        {
            Path.Combine(workspaceRoot, "skills"),
            Path.Combine(workspaceRoot, "agents")
        };

        var agentWorkspaceRoot = Path.Combine(workspaceRoot, "agents", agentId);
        var allowedAgentPaths = (IsSettingsEnabled()
            ? []
            : new[]
            {
                Path.Combine(agentWorkspaceRoot, "MEMORY.md")
            })
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .ToArray();

        foreach (var protectedRoot in protectedRoots.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))))
        {
            if (!string.Equals(normalizedFullPath, protectedRoot, StringComparison.OrdinalIgnoreCase)
                && !normalizedFullPath.StartsWith(protectedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isAllowedAgentPath = allowedAgentPaths.Contains(normalizedFullPath, StringComparer.OrdinalIgnoreCase);
            if (!isAllowedAgentPath)
            {
                throw new ToolTerminalException(
                    "protected_path",
                    ToolExecutionFailureKind.PolicyDenied,
                    "Writing to protected workspace paths is not allowed.");
            }

            return;
        }
    }

    public void EnsurePathDoesNotTargetWorkspaceRoot(string fullPath)
    {
        var workspaceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ResolveWorkspaceRoot()));
        var normalizedFullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
        if (string.Equals(workspaceRoot, normalizedFullPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new ToolUsageException(
                "workspace_root_not_mutable",
                ToolExecutionFailureKind.UnsupportedOperation,
                "The workspace root cannot be modified by this tool.",
                argumentPath: "path",
                recoveryHint: "Choose a concrete child path inside the workspace.");
        }
    }

    public void EnsureParentDirectory(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    public string ResolveRelativePath(string root, string? relativePath, string label, bool allowMissing)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ToolUsageException(
                "relative_path_blank",
                ToolExecutionFailureKind.InvalidArguments,
                $"The {label} must not be blank.");
        }

        if (Path.IsPathRooted(relativePath))
        {
            throw new ToolUsageException(
                "relative_path_required",
                ToolExecutionFailureKind.InvalidArguments,
                $"The {label} must be relative.");
        }

        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var candidate = Path.GetFullPath(Path.Combine(normalizedRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!string.Equals(candidate, normalizedRoot, StringComparison.OrdinalIgnoreCase)
            && !candidate.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new ToolTerminalException(
                "path_outside_allowed_root",
                ToolExecutionFailureKind.PolicyDenied,
                $"The {label} must stay within the allowed root.");
        }

        if (!allowMissing && !File.Exists(candidate) && !Directory.Exists(candidate))
        {
            throw new ToolUsageException(
                "resource_unavailable",
                ToolExecutionFailureKind.InvalidResource,
                $"The requested {label} is unavailable.",
                recoveryHint: "Inspect the allowed parent directory or provide another known path.");
        }

        return candidate;
    }

    public string ResolveSandboxScratchRoot(string workspaceRoot)
    {
        var configured = _config["OpenParrot:Tools:Sandbox:ScratchRoot"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = ".tool-scratch";
        }

        return ResolveRelativePath(workspaceRoot, configured, "sandbox scratch root", allowMissing: true);
    }

    private bool IsSettingsEnabled() => !string.IsNullOrWhiteSpace(_config["OpenParrot:SettingsBaseUrl"]);

    private static string FindMentionedSettingsTool(string violation, string fallback) =>
        new[]
        {
            "settings_agent_config_read",
            "settings_agent_instructions_read",
            "settings_memory_read",
            "settings_job_read",
            "settings_skill_read",
            "settings_tool_definition_read",
            "settings_agent_config_write",
            "settings_agent_instructions_write",
            "settings_memory_write",
            "settings_job_write",
            "settings_skill_write",
            "settings_tool_definition_write"
        }.FirstOrDefault(tool => violation.Contains(tool, StringComparison.OrdinalIgnoreCase)) ?? fallback;

    private static bool TryResolveSettingsResourceTypeFromPath(string normalizedPath, out string resourceType)
    {
        resourceType = string.Empty;
        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 3 || !string.Equals(segments[0], "agents", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        resourceType = segments[2].ToLowerInvariant() switch
        {
            "agent.json" => "agent_config",
            "agent.md" => "agent_markdown",
            "memory.md" => "memory",
            _ => string.Empty
        };

        return !string.IsNullOrWhiteSpace(resourceType);
    }

    private static string GetDedicatedSettingsReadToolName(string resourceType) => resourceType switch
    {
        "agent_config" => "settings_agent_config_read",
        "agent_markdown" => "settings_agent_instructions_read",
        "memory" => "settings_memory_read",
        "job" => "settings_job_read",
        "skill" => "settings_skill_read",
        "tool_definition" => "settings_tool_definition_read",
        _ => throw new InvalidOperationException($"Unknown settings resource type '{resourceType}'.")
    };

    private static string GetDedicatedSettingsWriteToolName(string resourceType) => resourceType switch
    {
        "agent_config" => "settings_agent_config_write",
        "agent_markdown" => "settings_agent_instructions_write",
        "memory" => "settings_memory_write",
        "job" => "settings_job_write",
        "skill" => "settings_skill_write",
        "tool_definition" => "settings_tool_definition_write",
        _ => throw new InvalidOperationException($"Unknown settings resource type '{resourceType}'.")
    };
}
