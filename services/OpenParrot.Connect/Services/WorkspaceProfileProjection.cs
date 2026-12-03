using OpenParrot.Shared.Contracts;

namespace OpenParrot.Connect.Services;

internal static class WorkspaceProfileProjection
{
    public static IReadOnlyList<WorkspaceProfile> From(IReadOnlyList<UserWorkspaceProfile> profiles)
        => profiles
            .Where(static profile => profile.Enabled && profile.IsRuntimePersonalVault)
            .Select(static profile => new WorkspaceProfile(
                profile.WorkspaceId,
                profile.DisplayName,
                profile.UserId,
                profile.AccessMode,
                "vault",
                !string.Equals(profile.AccessMode, "readWrite", StringComparison.OrdinalIgnoreCase),
                profile.UpdatedAt,
                profile.IsRuntimePersonalVault,
                CanDelete: false,
                CanShare: false))
            .ToArray();
}
