using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services.Tools.Settings;

/// <summary>
/// Owns the per-tool policy decisions for the <c>settings_*</c> tool family:
/// wildcard handling, target-agent delegation checks, required-field
/// validation. Replaces the static helpers previously embedded in
/// <c>ToolExecutor</c>:
/// <c>TryResolveSettingsResourceTypeFromPath / NormalizeSettingsResourceType /
/// GetDedicatedSettingsReadToolName / GetDedicatedSettingsWriteToolName /
/// NormalizeSettingsOperation / IsSettingsWildcard /
/// EnsureSettingsWriteDoesNotUseWildcard / ResolveSettingsTargetAgentId /
/// RequireSettingsField / RequireSettingsContent / RequireSettingsMarkdown</c>.
/// </summary>
public interface ISettingsAccessPolicy
{
    bool IsWildcard(string value);

    string NormalizeResourceType(string? resourceType);

    string NormalizeOperation(string? operation);

    void EnsureWriteDoesNotUseWildcard(string resourceType, string? name);

    string ResolveTargetAgentId(string sourceAgentId, AgentRuntimeConfig agentConfig, string? requestedAgentId);

    string RequireField(string? value, string fieldName);

    string RequireContent(SettingsWriteRequest arguments);

    string RequireMarkdown(string? markdown);
}
