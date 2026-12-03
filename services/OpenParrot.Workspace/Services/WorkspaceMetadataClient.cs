using System.Net;
using System.Net.Http.Json;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Workspace.Services;

internal sealed class WorkspaceMetadataClient(IConfiguration configuration, IHttpClientFactory clients)
{
    public async Task<bool> VerifyRouteAssignmentAsync(string userId, Guid workspaceId, string agentId, CancellationToken cancellationToken, bool requireWrite = false)
    {
        var baseUrl = ResolveBaseUrl();
        using var client = clients.CreateClient(OpenParrot.Shared.Security.OpenParrotSecurity.InternalClientName);
        using var vaultResponse = await client.GetAsync($"{baseUrl}/api/settings/users/{Uri.EscapeDataString(userId)}/vault", cancellationToken);
        if (!vaultResponse.IsSuccessStatusCode) return false;
        var vault = await vaultResponse.Content.ReadFromJsonAsync<UserVaultProfile>(cancellationToken: cancellationToken);
        if (vault is not { Enabled: true } || PersonalVaultAccess.EffectiveAgentMode(vault) == "none" || !Guid.TryParse(vault.WorkspaceId, out var activeId) || activeId != workspaceId) return false;
        if (requireWrite && PersonalVaultAccess.EffectiveAgentMode(vault) != "readWrite") return false;
        using var assignmentResponse = await client.GetAsync($"{baseUrl}/api/settings/users/{Uri.EscapeDataString(userId)}/agents", cancellationToken);
        if (!assignmentResponse.IsSuccessStatusCode) return false;
        var assignments = await assignmentResponse.Content.ReadFromJsonAsync<UserAgentAssignmentsRecord>(cancellationToken: cancellationToken);
        return assignments?.AgentIds.Contains(agentId, StringComparer.OrdinalIgnoreCase) == true;
    }

    public async Task<UserVaultProfile?> GetAsync(
        string userId,
        Guid workspaceId,
        CancellationToken cancellationToken)
    {
        var baseUrl = ResolveBaseUrl();
        using var client = clients.CreateClient(OpenParrot.Shared.Security.OpenParrotSecurity.InternalClientName);
        using var response = await client.GetAsync(
            $"{baseUrl}/api/settings/users/{Uri.EscapeDataString(userId)}/workspaces/{workspaceId:D}",
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        response.EnsureSuccessStatusCode();
        var profile = await response.Content.ReadFromJsonAsync<UserWorkspaceProfile>(cancellationToken: cancellationToken);
        if (profile is null || !profile.Enabled || !profile.IsRuntimePersonalVault || !Guid.TryParse(profile.WorkspaceId, out var returnedId) || returnedId != workspaceId)
        {
            return null;
        }

        return new UserVaultProfile(
            profile.UserId,
            profile.WorkspaceId,
            profile.DisplayName,
            profile.IsRuntimePersonalVault,
            profile.Enabled,
            profile.AccessMode,
            profile.InstructionsMarkdown,
            profile.DefaultInboxFolder,
            profile.TemplatesFolder,
            profile.AllowedWriteFolders,
            profile.DeniedFolders,
            profile.LinkStyle,
            profile.ConflictPolicy,
            profile.UpdatedAt,
            profile.AgentAccessMode);
    }

    private string ResolveBaseUrl() => (configuration["OpenParrot:SettingsBaseUrl"]
        ?? throw new InvalidOperationException("OpenParrot:SettingsBaseUrl is required.")).TrimEnd('/');
}
