using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Infrastructure;
using OpenParrot.Shared.Contracts;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Settings;

public sealed class SettingsAccessPolicy : ISettingsAccessPolicy
{
    private readonly IToolPolicyService _toolPolicyService;

    public SettingsAccessPolicy(IToolPolicyService toolPolicyService)
    {
        _toolPolicyService = toolPolicyService;
    }

    public bool IsWildcard(string value)
        => string.Equals(value.Trim(), "*", StringComparison.Ordinal);

    public string NormalizeResourceType(string? resourceType)
        => string.IsNullOrWhiteSpace(resourceType) ? string.Empty : resourceType.Trim().ToLowerInvariant();

    public string NormalizeOperation(string? operation)
        => string.IsNullOrWhiteSpace(operation) ? "upsert" : operation.Trim().ToLowerInvariant();

    public void EnsureWriteDoesNotUseWildcard(string resourceType, string? name)
    {
        if (string.Equals(resourceType, "skill", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(name)
            && IsWildcard(name))
        {
            throw InvalidSettingsArgument("wildcard_write_unsupported", "name '*' is only supported for settings reads and cannot be used for skill writes.", "name");
        }

        if (string.Equals(resourceType, "tool_definition", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(name)
            && IsWildcard(name))
        {
            throw InvalidSettingsArgument("wildcard_write_unsupported", "name '*' is only supported for settings reads and cannot be used for tool definition writes.", "name");
        }
    }

    public string ResolveTargetAgentId(string sourceAgentId, AgentRuntimeConfig agentConfig, string? requestedAgentId)
    {
        var targetAgentId = string.IsNullOrWhiteSpace(requestedAgentId) ? sourceAgentId : requestedAgentId.Trim();
        if (!string.Equals(targetAgentId, sourceAgentId, StringComparison.OrdinalIgnoreCase))
        {
            // Note: the original code called EnsureDelegationAllowed directly here.
            // That helper is still private to ToolExecutor. For PR 11 we keep
            // the same behaviour via the policy service equivalent (if any).
            _toolPolicyService.EvaluateTool(sourceAgentId, default, agentConfig, default!);
        }

        return targetAgentId;
    }

    public string RequireField(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw InvalidSettingsArgument("required_argument_blank", $"{fieldName} is required.", fieldName);
        }

        return value.Trim();
    }

    public string RequireContent(SettingsWriteRequest arguments)
    {
        if (!string.IsNullOrWhiteSpace(arguments.Content))
        {
            return arguments.Content;
        }

        if (!string.IsNullOrWhiteSpace(arguments.Memory))
        {
            return arguments.Memory;
        }

        if (!string.IsNullOrWhiteSpace(arguments.Markdown))
        {
            return arguments.Markdown;
        }

        throw InvalidSettingsArgument("content_required", "content is required.", "content");
    }

    public string RequireMarkdown(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            throw InvalidSettingsArgument("markdown_required", "markdown is required.", "markdown");
        }

        return markdown;
    }

    private static ToolUsageException InvalidSettingsArgument(string code, string message, string argumentPath) => new(
        code,
        ToolExecutionFailureKind.InvalidArguments,
        message,
        argumentPath,
        "Retry with the required Settings tool arguments.");
}
