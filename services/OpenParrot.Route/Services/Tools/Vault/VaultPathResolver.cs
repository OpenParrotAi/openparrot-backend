using System.Net;
using System.Net.Http.Json;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services.Tools.Vault;

public sealed class VaultPathResolver(
    RouteSettingsClient settingsClient,
    IHttpClientFactory clients,
    IConfiguration configuration,
    ProjectRuntime? projectRuntime = null) : IVaultPathResolver
{
    public async Task<string> ExecuteAsync(ToolContext context, string operation, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.UserId))
            throw new ToolTerminalException("vault_user_context_required", ToolExecutionFailureKind.AuthenticationRequired, "Vault tool calls require an authenticated user context.");

        var profile = await settingsClient.GetUserVaultProfileAsync(context.UserId, cancellationToken);
        if (profile is null)
            throw new ToolTerminalException("vault_not_configured", ToolExecutionFailureKind.Configuration, "No vault profile is configured for the current user.");
        if (!profile.Enabled)
            throw new ToolTerminalException("vault_disabled", ToolExecutionFailureKind.Configuration, "The current user's vault profile is disabled.");
        if (PersonalVaultAccess.EffectiveAgentMode(profile) == "none")
            throw new ToolTerminalException("vault_agent_access_denied", ToolExecutionFailureKind.PolicyDenied, "Agent access to the personal vault is disabled.");
        if (!Guid.TryParseExact(profile.WorkspaceId, "D", out var workspaceId))
            throw new ToolTerminalException("vault_workspace_invalid", ToolExecutionFailureKind.Configuration, "The configured vault does not have an immutable workspace ID.");

        var baseUrl = configuration["OpenParrot:WorkspaceBaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new ToolTerminalException("workspace_unavailable", ToolExecutionFailureKind.Configuration, "The Workspace service is not configured.");

        var url = $"{baseUrl.TrimEnd('/')}/api/workspace/users/{Uri.EscapeDataString(context.UserId)}/workspaces/{workspaceId:D}/vault-tools/{Uri.EscapeDataString(operation)}?runId={Uri.EscapeDataString(context.RunId)}&agentId={Uri.EscapeDataString(context.AgentId)}";
        using var client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
        var creates = operation is "vault_create_note" or "vault_write_file" or "vault_create_folder";
        var projectFolder = projectRuntime is not null && (creates || operation == "vault_info")
            ? await projectRuntime.VaultFolderAsync(context, creates, cancellationToken) : null;
        using var response = await client.PostAsJsonAsync(url, new WorkspaceVaultToolRequest(context.ArgumentsJson, projectFolder), cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var correctableFailure = response.StatusCode switch
            {
                HttpStatusCode.BadRequest => new ToolUsageException(
                    "workspace_vault_arguments_invalid",
                    ToolExecutionFailureKind.InvalidArguments,
                    "Workspace rejected the vault tool arguments."),
                HttpStatusCode.NotFound => new ToolUsageException(
                    "workspace_vault_resource_unavailable",
                    ToolExecutionFailureKind.InvalidResource,
                    "The requested vault resource is unavailable.",
                    recoveryHint: "Use vault_list_folder or vault_search to discover an available vault-relative path."),
                HttpStatusCode.Conflict => new ToolUsageException(
                    "workspace_vault_conflict",
                    ToolExecutionFailureKind.Conflict,
                    "The requested vault operation conflicts with an existing resource.",
                    recoveryHint: "Choose another vault-relative destination or use the matching append operation when updating an existing note."),
                _ => null
            };
            if (correctableFailure is not null)
            {
                throw correctableFailure;
            }

            var (code, kind, message) = response.StatusCode switch
            {
                HttpStatusCode.Forbidden => (
                    "workspace_vault_policy_denied",
                    ToolExecutionFailureKind.PolicyDenied,
                    "Workspace policy denied the vault operation."),
                _ => (
                    "workspace_vault_operation_failed",
                    ToolExecutionFailureKind.Internal,
                    "Workspace rejected the vault operation.")
            };
            throw new ToolTerminalException(code, kind, message);
        }

        var result = await response.Content.ReadFromJsonAsync<WorkspaceVaultToolResponse>(cancellationToken: cancellationToken);
        return result?.ResultJson ?? throw new ToolTerminalException("workspace_vault_empty_response", ToolExecutionFailureKind.Internal, "Workspace returned an empty vault response.");
    }
}
