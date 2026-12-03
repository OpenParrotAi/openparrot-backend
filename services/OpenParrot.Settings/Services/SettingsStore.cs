using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Cronos;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Settings.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Jobs;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Pricing;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Skills;
using OpenParrot.Shared.Tools;

namespace OpenParrot.Settings.Services;

public sealed record SettingsSecretReprotectionReport(
    int ProtectedValueCount,
    IReadOnlySet<Guid> KeyIds);

public sealed partial class SettingsStore(SettingsDbContext db, SettingsSecretProtector secretProtector, ProviderModelDiscoveryService providerModelDiscoveryService, IConfiguration config, SignedToolBundle signedTools, ToolPackageManager? packageManager = null)
{
    private sealed record NormalizedUserWorkspaceCreateRequest(
        string DisplayName,
        string DisplayNameNormalized,
        bool Enabled,
        bool IsRuntimePersonalVault,
        string AccessMode,
        string InstructionsMarkdown,
        string? DefaultInboxFolder,
        string? TemplatesFolder,
        IReadOnlyList<string> AllowedWriteFolders,
        IReadOnlyList<string> DeniedFolders,
        string LinkStyle,
        string ConflictPolicy);

    public async Task<SettingsSecretReprotectionReport> ReprotectAllSecretsForStructuralIsolationAsync(
        CancellationToken cancellationToken,
        Guid? requiredKeyId = null)
    {
        var protectedValues = new List<string>();
        static string Require(string? value, string field) => value
            ?? throw new InvalidOperationException($"Unable to decrypt {field}; restore the matching pre-migration key ring before retrying.");
        string? Reprotect(string? value, string field, string? purpose = null)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var plaintext = Require(secretProtector.Unprotect(value, purpose), field);
            var reprotected = secretProtector.Protect(plaintext, purpose);
            if (!string.Equals(secretProtector.Unprotect(reprotected, purpose), plaintext, StringComparison.Ordinal))
                throw new InvalidOperationException($"Unable to verify the re-protected {field} round trip.");
            protectedValues.Add(reprotected);
            return reprotected;
        }

        var ownsTransaction = db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        foreach (var entity in await db.ProviderSettings.ToListAsync(cancellationToken))
        {
            if (string.IsNullOrWhiteSpace(entity.ApiKeyCiphertext)) continue;
            if (!entity.ApiKeyCiphertext.StartsWith(ProviderCredentialEnvelopePrefix, StringComparison.Ordinal))
                throw new InvalidOperationException($"Provider {entity.Provider} has a legacy credential that requires explicit re-entry.");
            var provider = Enum.Parse<LlmProviderKind>(entity.Provider, true);
            var purpose = GetProviderCredentialPurpose(provider, entity.BaseUrl);
            var payload = entity.ApiKeyCiphertext[ProviderCredentialEnvelopePrefix.Length..];
            entity.ApiKeyCiphertext = ProviderCredentialEnvelopePrefix + Reprotect(payload, $"ProviderSettings.{entity.Provider}.ApiKeyCiphertext", purpose);
        }
        foreach (var entity in await db.WebSearchSettings.ToListAsync(cancellationToken))
            entity.TavilyApiKeyCiphertext = Reprotect(entity.TavilyApiKeyCiphertext, "WebSearchSettings.TavilyApiKeyCiphertext");
        foreach (var entity in await db.TelegramChannels.ToListAsync(cancellationToken))
            entity.BotTokenCiphertext = Reprotect(entity.BotTokenCiphertext, $"TelegramChannels.{entity.ChannelId}.BotTokenCiphertext");
        foreach (var entity in await db.EmailAccounts.ToListAsync(cancellationToken))
        {
            entity.ImapPasswordCiphertext = Reprotect(entity.ImapPasswordCiphertext, $"EmailAccounts.{entity.AccountId}.ImapPasswordCiphertext");
            entity.SmtpPasswordCiphertext = Reprotect(entity.SmtpPasswordCiphertext, $"EmailAccounts.{entity.AccountId}.SmtpPasswordCiphertext");
        }
        foreach (var entity in await db.ExternalToolRuntimeConfigs.ToListAsync(cancellationToken))
            entity.SecretValuesCiphertext = Reprotect(entity.SecretValuesCiphertext, $"ExternalToolRuntimeConfigs.{entity.ToolName}.SecretValuesCiphertext");
        foreach (var entity in await db.McpServers.ToListAsync(cancellationToken))
        {
            entity.SecretValuesCiphertext = Reprotect(entity.SecretValuesCiphertext, $"McpServers.{entity.ServerId}.SecretValuesCiphertext");
            entity.LegacyConfigurationQuarantineCiphertext = Reprotect(entity.LegacyConfigurationQuarantineCiphertext, $"McpServers.{entity.ServerId}.LegacyConfigurationQuarantineCiphertext");
        }
        await db.SaveChangesAsync(cancellationToken);
        var report = new SettingsSecretReprotectionReport(
            protectedValues.Count,
            protectedValues.Select(ReadDataProtectionKeyId).ToHashSet());
        if (requiredKeyId is not null && report.KeyIds.Any(keyId => keyId != requiredKeyId.Value))
            throw new InvalidOperationException("Not every Settings secret was protected by the required replacement key; the re-protection transaction was rolled back.");
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return report;
    }

    internal static Guid ReadDataProtectionKeyId(string protectedValue)
    {
        var padded = protectedValue.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        byte[] payload;
        try { payload = Convert.FromBase64String(padded); }
        catch (FormatException ex) { throw new InvalidOperationException("A re-protected Settings secret has an invalid Data Protection envelope.", ex); }
        if (payload.Length < 20
            || payload[0] != 0x09
            || payload[1] != 0xf0
            || payload[2] != 0xc9
            || payload[3] != 0xf0)
        {
            throw new InvalidOperationException("A re-protected Settings secret has an invalid Data Protection envelope.");
        }
        return new Guid(payload.AsSpan(4, 16));
    }

    private static readonly Regex EnvironmentVariableNameRegex = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private const string WorkspaceSettingsKey = "default";
    private const string ProviderCredentialEnvelopePrefix = "v2:";
    private const int DefaultChatHistoryWarningInputTokenThreshold = 80000;
    private const string WebSearchSettingsKey = "default";
    private const string MonitoringSettingsKey = "default";
    private static readonly HashSet<string> WebSearchDepths = new(StringComparer.OrdinalIgnoreCase)
    {
        "basic",
        "advanced",
        "fast",
        "ultra-fast"
    };
    private static readonly HashSet<string> KnownToolRiskLevels = new(StringComparer.OrdinalIgnoreCase)
    {
        "low",
        "medium",
        "high",
        "critical"
    };
    private static readonly HashSet<string> ReservedExternalToolEnvironmentVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH",
        "HOME",
        "TMPDIR"
    };

    public async Task<IReadOnlyList<AgentConfigurationSummary>> ListAgentsAsync(CancellationToken cancellationToken, AgentKind? agentKind = null)
    {
        var query = db.Agents
            .AsNoTracking()
            .AsQueryable();

        if (agentKind is not null)
        {
            var kind = agentKind.Value.ToString();
            query = query.Where(x => x.Kind == kind);
        }

        var items = await query.OrderBy(x => x.AgentId).ToListAsync(cancellationToken);

        var avatarUpdatedAt = await db.AgentAvatars
            .AsNoTracking()
            .ToDictionaryAsync(x => x.AgentId, x => (DateTimeOffset?)x.UpdatedAt, cancellationToken);

        return items.Select(item => ToSummary(item, avatarUpdatedAt.GetValueOrDefault(item.AgentId))).ToArray();
    }

    /// <summary>
    /// Lists agents visible to a specific user: shared agents (<c>OwnerUserId is null</c>) plus agents owned by the user.
    /// </summary>
    public async Task<IReadOnlyList<AgentConfigurationSummary>> ListAgentsForUserAsync(string userId, CancellationToken cancellationToken, AgentKind? agentKind = null)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return await ListAgentsAsync(cancellationToken, agentKind);
        }

        try
        {
            var normalizedUserId = userId.Trim();
            var query = db.Agents
                .AsNoTracking()
                .Where(x => db.UserAgentAssignments.Any(a => a.UserId == normalizedUserId && a.AgentId == x.AgentId));
            if (agentKind is not null)
            {
                var kind = agentKind.Value.ToString();
                query = query.Where(x => x.Kind == kind);
            }

            var items = await query.OrderBy(x => x.AgentId).ToListAsync(cancellationToken);
            var avatarUpdatedAt = await db.AgentAvatars
                .AsNoTracking()
                .ToDictionaryAsync(x => x.AgentId, x => (DateTimeOffset?)x.UpdatedAt, cancellationToken);
            return items.Select(item => ToSummary(item, avatarUpdatedAt.GetValueOrDefault(item.AgentId))).ToArray();
        }
        catch (PostgresException ex) when (IsMissingUserAgentAssignmentsTable(ex))
        {
            return [];
        }
    }

    public async Task<AgentConfiguration?> GetAgentForUserAsync(string userId, string agentId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return await GetAgentAsync(agentId, cancellationToken);
        }

        try
        {
            var normalizedUserId = userId.Trim();
            var normalizedAgentId = NormalizeAgentId(agentId);
            var entity = await db.Agents
                .AsNoTracking()
                .Where(x => x.AgentId == normalizedAgentId)
                .Where(x => db.UserAgentAssignments.Any(a => a.UserId == normalizedUserId && a.AgentId == x.AgentId))
                .FirstOrDefaultAsync(cancellationToken);

            if (entity is null)
            {
                return null;
            }

            var avatar = await db.AgentAvatars.AsNoTracking().FirstOrDefaultAsync(x => x.AgentId == entity.AgentId, cancellationToken);
            return ToContract(entity, avatar?.UpdatedAt);
        }
        catch (PostgresException ex) when (IsMissingUserAgentAssignmentsTable(ex))
        {
            return null;
        }
    }

    public async Task<UserAgentAssignmentsRecord> GetUserAgentAssignmentsAsync(string userId, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        try
        {
            var assignments = await db.UserAgentAssignments
                .AsNoTracking()
                .Where(x => x.UserId == normalizedUserId)
                .ToListAsync(cancellationToken);

            var agentIds = assignments
                .Select(x => x.AgentId)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();

            var updatedAt = assignments.Count == 0
                ? DateTimeOffset.MinValue
                : assignments.Max(x => x.UpdatedAt);

            return new UserAgentAssignmentsRecord(normalizedUserId, agentIds, updatedAt);
        }
        catch (PostgresException ex) when (IsMissingUserAgentAssignmentsTable(ex))
        {
            return new UserAgentAssignmentsRecord(normalizedUserId, [], DateTimeOffset.MinValue);
        }
    }

    public async Task<UserAgentAssignmentsRecord> ReplaceUserAgentAssignmentsAsync(string userId, IReadOnlyList<string>? agentIds, CancellationToken cancellationToken)
    {
        try
        {
            return await ReplaceUserAgentAssignmentsCoreAsync(userId, agentIds, cancellationToken);
        }
        catch (PostgresException ex) when (IsMissingUserAgentAssignmentsTable(ex))
        {
            await EnsureUserAgentAssignmentsSchemaAsync(cancellationToken);
            return await ReplaceUserAgentAssignmentsCoreAsync(userId, agentIds, cancellationToken);
        }
    }

    private async Task<UserAgentAssignmentsRecord> ReplaceUserAgentAssignmentsCoreAsync(string userId, IReadOnlyList<string>? agentIds, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var normalizedAgentIds = (agentIds ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(NormalizeAgentId)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();

        var existing = await db.UserAgentAssignments
            .Where(x => x.UserId == normalizedUserId)
            .ToListAsync(cancellationToken);
        var existingAgentIds = existing
            .Select(x => x.AgentId)
            .ToHashSet(StringComparer.Ordinal);

        var assignableAgents = normalizedAgentIds.Length == 0
            ? []
            : await db.Agents
                .AsNoTracking()
                .Where(x => normalizedAgentIds.Contains(x.AgentId))
                .Select(x => new { x.AgentId, x.OwnerUserId, x.Kind })
                .ToListAsync(cancellationToken);

        if (assignableAgents.Count != normalizedAgentIds.Length)
        {
            var known = assignableAgents.Select(x => x.AgentId).ToHashSet(StringComparer.Ordinal);
            var missing = normalizedAgentIds.Where(id => !known.Contains(id)).ToArray();
            throw new SettingsValidationException($"Unknown agent assignment target(s): {string.Join(", ", missing)}.");
        }

        var invalidPrivateAgents = assignableAgents
            .Where(x => !string.IsNullOrEmpty(x.OwnerUserId) && !string.Equals(x.OwnerUserId, normalizedUserId, StringComparison.Ordinal))
            .Select(x => x.AgentId)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        if (invalidPrivateAgents.Length > 0)
        {
            throw new SettingsValidationException($"Agent assignment target(s) are privately owned by another user: {string.Join(", ", invalidPrivateAgents)}.");
        }

        var newBackofficeAgents = assignableAgents
            .Where(x => string.Equals(x.Kind, AgentKind.BackofficeAgent.ToString(), StringComparison.OrdinalIgnoreCase)
                && !existingAgentIds.Contains(x.AgentId))
            .Select(x => x.AgentId)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        if (newBackofficeAgents.Length > 0)
        {
            throw new SettingsValidationException($"Backoffice agent assignment target(s) cannot be assigned to users: {string.Join(", ", newBackofficeAgents)}.");
        }

        if (existing.Count > 0)
        {
            db.UserAgentAssignments.RemoveRange(existing);
        }

        // Revoke per-(user, agent) memory for assignments that are no longer present.
        var keptAgentIds = normalizedAgentIds.ToHashSet(StringComparer.Ordinal);
        var revokedAgentIds = existing.Select(x => x.AgentId).Where(id => !keptAgentIds.Contains(id)).ToArray();
        if (revokedAgentIds.Length > 0)
        {
            try
            {
                var staleMemory = await db.UserAgentMemoryDocuments
                    .Where(x => x.UserId == normalizedUserId && revokedAgentIds.Contains(x.AgentId))
                    .ToListAsync(cancellationToken);
                if (staleMemory.Count > 0)
                {
                    db.UserAgentMemoryDocuments.RemoveRange(staleMemory);
                }
            }
            catch (PostgresException ex) when (IsMissingUserAgentMemoryDocumentsTable(ex))
            {
                // Memory table not yet created — nothing to revoke.
            }
        }

        var updatedAt = DateTimeOffset.UtcNow;
        foreach (var agentId in normalizedAgentIds)
        {
            db.UserAgentAssignments.Add(new UserAgentAssignmentEntity
            {
                UserId = normalizedUserId,
                AgentId = agentId,
                UpdatedAt = updatedAt
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        return new UserAgentAssignmentsRecord(normalizedUserId, normalizedAgentIds, normalizedAgentIds.Length == 0 ? DateTimeOffset.MinValue : updatedAt);
    }

    private async Task EnsureUserAgentAssignmentsSchemaAsync(CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync(
            """
CREATE TABLE IF NOT EXISTS "UserAgentAssignments" (
    "UserId" TEXT NOT NULL,
    "AgentId" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    CONSTRAINT "PK_UserAgentAssignments" PRIMARY KEY ("UserId", "AgentId"),
    CONSTRAINT "FK_UserAgentAssignments_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("AgentId") ON DELETE CASCADE
);
""",
            cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS \"IX_UserAgentAssignments_AgentId\" ON \"UserAgentAssignments\" (\"AgentId\");",
            cancellationToken);
    }

    private static bool IsMissingUserAgentAssignmentsTable(PostgresException ex)
        => ex.SqlState == PostgresErrorCodes.UndefinedTable
            && ex.Message.Contains("UserAgentAssignments", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingUserAgentMemoryDocumentsTable(PostgresException ex)
        => ex.SqlState == PostgresErrorCodes.UndefinedTable
            && ex.Message.Contains("UserAgentMemoryDocuments", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingUserVaultProfilesTable(PostgresException ex)
        => ex.SqlState == PostgresErrorCodes.UndefinedTable
            && ex.Message.Contains("UserVaultProfiles", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingUserWorkspaceProfilesTable(PostgresException ex)
        => ex.SqlState == PostgresErrorCodes.UndefinedTable
            && ex.Message.Contains("UserWorkspaceProfiles", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingUserWorkspaceLifecycleTable(PostgresException ex)
        => IsMissingUserWorkspaceProfilesTable(ex)
            || (ex.SqlState == PostgresErrorCodes.UndefinedTable
                && ex.Message.Contains("UserErasureTombstones", StringComparison.OrdinalIgnoreCase));

    public async Task<UserVaultProfile?> GetUserVaultProfileAsync(string userId, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var preferredWorkspace = await FindPreferredRuntimeWorkspaceProfileAsync(normalizedUserId, cancellationToken);
        return preferredWorkspace is null ? null : ToUserVaultProfile(preferredWorkspace);
    }

    public Task<UserVaultProfile?> UpdatePersonalVaultPreferencesAsync(string userId, PersonalVaultPreferences request, CancellationToken cancellationToken)
        => UpdatePersonalVaultAsync(userId, entity =>
        {
            entity.InstructionsMarkdown = request.InstructionsMarkdown?.Trim() ?? string.Empty;
            entity.DefaultInboxFolder = NormalizeOptionalVaultRelativeFolder(request.DefaultInboxFolder);
            entity.TemplatesFolder = NormalizeOptionalVaultRelativeFolder(request.TemplatesFolder);
            entity.LinkStyle = NormalizeVaultLinkStyle(request.LinkStyle);
        }, cancellationToken);

    public Task<UserVaultProfile?> UpdatePersonalVaultPolicyAsync(string userId, PersonalVaultPolicy request, CancellationToken cancellationToken)
        => UpdatePersonalVaultAsync(userId, entity =>
        {
            if (request.AgentAccessMode is not ("none" or "readOnly" or "readWrite"))
                throw new SettingsValidationException("AgentAccessMode must be none, readOnly or readWrite.");
            entity.AgentAccessMode = request.AgentAccessMode;
            entity.AllowedWriteFoldersJson = SerializeList(NormalizeVaultRelativeFolders(request.AllowedWriteFolders));
            entity.DeniedFoldersJson = SerializeList(NormalizeVaultRelativeFolders(request.DeniedFolders));
        }, cancellationToken);

    private async Task<UserVaultProfile?> UpdatePersonalVaultAsync(string userId, Action<UserWorkspaceProfileEntity> update, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var hash = SettingsUserLifecycleFence.HashUserId(normalizedUserId);
        await SettingsUserLifecycleFence.AcquireAsync(db, hash, cancellationToken);
        await ThrowIfUserErasedAsync(hash, cancellationToken);
        var entity = await db.UserWorkspaceProfiles.SingleOrDefaultAsync(
            x => x.UserId == normalizedUserId && x.IsRuntimePersonalVault, cancellationToken);
        if (entity is null) return null;
        update(entity);
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToUserVaultProfile(entity);
    }

    public async Task<UserVaultProfile> UpsertUserVaultProfileAsync(string userId, UserVaultProfileUpsert upsert, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        ValidateVaultProfile(upsert);

        try
        {
            return await UpsertUserVaultProfileCoreAsync(normalizedUserId, upsert, cancellationToken);
        }
        catch (PostgresException ex) when (
            IsMissingUserVaultProfilesTable(ex)
            || IsMissingUserWorkspaceLifecycleTable(ex))
        {
            db.ChangeTracker.Clear();
            await EnsureUserVaultProfileSchemaAsync(cancellationToken);
            await EnsureUserWorkspaceProfileSchemaAsync(cancellationToken);
            return await UpsertUserVaultProfileCoreAsync(normalizedUserId, upsert, cancellationToken);
        }
    }

    private async Task<UserVaultProfile> UpsertUserVaultProfileCoreAsync(string normalizedUserId, UserVaultProfileUpsert upsert, CancellationToken cancellationToken)
    {
        await EnsureUserWorkspaceProfileSchemaAsync(cancellationToken);
        var userIdHash = SettingsUserLifecycleFence.HashUserId(normalizedUserId);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await SettingsUserLifecycleFence.AcquireAsync(db, userIdHash, cancellationToken);
        if (await db.UserErasureTombstones.AnyAsync(
                tombstone => tombstone.UserIdHash == userIdHash,
                cancellationToken))
        {
            throw new SettingsConflictException("Vault profile mutation is blocked after user erasure.");
        }

        var entity = await db.UserWorkspaceProfiles
            .Where(x => x.UserId == normalizedUserId
                && x.IsRuntimePersonalVault)
            .OrderBy(x => x.DisplayNameNormalized)
            .ThenBy(x => x.WorkspaceId)
            .FirstOrDefaultAsync(cancellationToken);
        if (entity is null)
        {
            var workspaceId = Guid.NewGuid().ToString("D");
            entity = new UserWorkspaceProfileEntity
            {
                UserId = normalizedUserId,
                WorkspaceId = workspaceId,
                DisplayName = "Personal Vault",
                DisplayNameNormalized = NormalizeWorkspaceDisplayNameKey("Personal Vault"),
                IsRuntimePersonalVault = true
            };
            db.UserWorkspaceProfiles.Add(entity);
        }

        entity.Enabled = upsert.Enabled;
        entity.IsRuntimePersonalVault = upsert.Enabled;
        entity.AccessMode = NormalizeVaultAccessMode(upsert.AccessMode);
        entity.InstructionsMarkdown = upsert.InstructionsMarkdown?.Trim() ?? string.Empty;
        entity.DefaultInboxFolder = NormalizeOptionalVaultRelativeFolder(upsert.DefaultInboxFolder);
        entity.TemplatesFolder = NormalizeOptionalVaultRelativeFolder(upsert.TemplatesFolder);
        entity.AllowedWriteFoldersJson = SerializeList(NormalizeVaultRelativeFolders(upsert.AllowedWriteFolders));
        entity.DeniedFoldersJson = SerializeList(NormalizeVaultRelativeFolders(upsert.DeniedFolders));
        entity.LinkStyle = NormalizeVaultLinkStyle(upsert.LinkStyle);
        entity.ConflictPolicy = NormalizeVaultConflictPolicy(upsert.ConflictPolicy);
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        await db.SaveChangesAsync(cancellationToken);
        await EnforceRuntimePersonalVaultInvariantAsync(
            normalizedUserId,
            entity.IsRuntimePersonalVault ? entity.WorkspaceId : null,
            cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToUserVaultProfile(entity);
    }

    public async Task<bool> DeleteUserVaultProfileAsync(string userId, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var entity = await FindPreferredRuntimeWorkspaceProfileAsync(normalizedUserId, cancellationToken);
        if (entity is null) return false;
        entity.Enabled = false;
        entity.IsRuntimePersonalVault = false;
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<UserWorkspaceProfile>> ListUserWorkspaceProfilesAsync(string userId, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        try
        {
            return await ListUserWorkspaceProfilesCoreAsync(normalizedUserId, cancellationToken);
        }
        catch (PostgresException ex) when (IsMissingUserWorkspaceProfilesTable(ex))
        {
            await EnsureUserWorkspaceProfileSchemaAsync(cancellationToken);
            return await ListUserWorkspaceProfilesCoreAsync(normalizedUserId, cancellationToken);
        }
    }

    private async Task<IReadOnlyList<UserWorkspaceProfile>> ListUserWorkspaceProfilesCoreAsync(string normalizedUserId, CancellationToken cancellationToken)
    {
        await EnsureLegacyVaultWorkspaceAsync(normalizedUserId, cancellationToken);
        var entities = await db.UserWorkspaceProfiles
            .AsNoTracking()
            .Where(x => x.UserId == normalizedUserId)
            .OrderBy(x => x.DisplayName)
            .ToListAsync(cancellationToken);
        return entities.Select(ToUserWorkspaceProfile).ToArray();
    }

    public async Task<UserWorkspaceProfile?> GetUserWorkspaceProfileAsync(string userId, string workspaceId, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var normalizedWorkspaceId = NormalizeWorkspaceId(workspaceId);
        try
        {
            return await GetUserWorkspaceProfileCoreAsync(normalizedUserId, normalizedWorkspaceId, cancellationToken);
        }
        catch (PostgresException ex) when (IsMissingUserWorkspaceProfilesTable(ex))
        {
            await EnsureUserWorkspaceProfileSchemaAsync(cancellationToken);
            return await GetUserWorkspaceProfileCoreAsync(normalizedUserId, normalizedWorkspaceId, cancellationToken);
        }
    }

    private async Task<UserWorkspaceProfile?> GetUserWorkspaceProfileCoreAsync(string normalizedUserId, string normalizedWorkspaceId, CancellationToken cancellationToken)
    {
        await EnsureLegacyVaultWorkspaceAsync(normalizedUserId, cancellationToken);
        var entity = await db.UserWorkspaceProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == normalizedUserId && x.WorkspaceId == normalizedWorkspaceId, cancellationToken);
        return entity is null ? null : ToUserWorkspaceProfile(entity);
    }

    public async Task<UserWorkspaceProfile> EnsurePersonalVaultAsync(
        string userId,
        string workspaceId,
        CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var normalizedWorkspaceId = NormalizeWorkspaceId(workspaceId);
        try
        {
            return await EnsurePersonalVaultCoreAsync(normalizedUserId, normalizedWorkspaceId, cancellationToken);
        }
        catch (PostgresException ex) when (IsMissingUserWorkspaceLifecycleTable(ex))
        {
            db.ChangeTracker.Clear();
            await EnsureUserWorkspaceProfileSchemaAsync(cancellationToken);
            return await EnsurePersonalVaultCoreAsync(normalizedUserId, normalizedWorkspaceId, cancellationToken);
        }
    }

    private async Task<UserWorkspaceProfile> EnsurePersonalVaultCoreAsync(
        string normalizedUserId,
        string normalizedWorkspaceId,
        CancellationToken cancellationToken)
    {
        var userIdHash = SettingsUserLifecycleFence.HashUserId(normalizedUserId);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Provisioning workers can race after a lease expires or a response is
        // lost. Serialize only this user's decision so every caller observes
        // the same effective runtime vault without blocking other users.
        await SettingsUserLifecycleFence.AcquireAsync(db, userIdHash, cancellationToken);
        if (await db.UserErasureTombstones.AnyAsync(
                tombstone => tombstone.UserIdHash == userIdHash,
                cancellationToken))
        {
            throw new SettingsConflictException("Personal vault provisioning is blocked after user erasure.");
        }

        var existingRuntimeVault = await db.UserWorkspaceProfiles
            .Where(x => x.UserId == normalizedUserId
                && x.IsRuntimePersonalVault)
            .OrderBy(x => x.DisplayNameNormalized)
            .ThenBy(x => x.WorkspaceId)
            .FirstOrDefaultAsync(cancellationToken);
        if (existingRuntimeVault is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return ToUserWorkspaceProfile(existingRuntimeVault);
        }

        var personalVaultName = "Personal Vault";
        var personalVaultNameNormalized = NormalizeWorkspaceDisplayNameKey(personalVaultName);
        // Retain unrelated legacy profiles without colliding with their display names.
        if (await db.UserWorkspaceProfiles.AnyAsync(x => x.UserId == normalizedUserId
            && x.DisplayNameNormalized == personalVaultNameNormalized, cancellationToken))
        {
            personalVaultName = $"Personal Vault ({normalizedWorkspaceId})";
            personalVaultNameNormalized = NormalizeWorkspaceDisplayNameKey(personalVaultName);
        }
        if (await db.UserWorkspaceProfiles.AnyAsync(
                x => x.UserId == normalizedUserId && x.WorkspaceId == normalizedWorkspaceId,
                cancellationToken))
        {
            throw new SettingsConflictException(
                $"Workspace '{normalizedWorkspaceId}' already exists for user '{normalizedUserId}'.");
        }

        var effectiveVault = new UserWorkspaceProfileEntity
        {
            UserId = normalizedUserId,
            WorkspaceId = normalizedWorkspaceId,
            DisplayName = personalVaultName,
            DisplayNameNormalized = personalVaultNameNormalized,
            IsRuntimePersonalVault = true,
            Enabled = true,
            AccessMode = "readWrite",
            AgentAccessMode = "readWrite",
            InstructionsMarkdown = string.Empty,
            DefaultInboxFolder = null,
            TemplatesFolder = null,
            AllowedWriteFoldersJson = "[]",
            DeniedFoldersJson = "[]",
            LinkStyle = "wikilink",
            ConflictPolicy = "append",
            UpdatedAt = DateTimeOffset.UtcNow
        };
        db.UserWorkspaceProfiles.Add(effectiveVault);

        // Persist an Added profile before loading the full workspace set so
        // invariant enforcement includes it in the selection decision. Both
        // saves remain private until this transaction commits.
        await db.SaveChangesAsync(cancellationToken);
        await EnforceRuntimePersonalVaultInvariantAsync(
            normalizedUserId,
            effectiveVault.WorkspaceId,
            cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        // Return the stored PostgreSQL timestamp, including its microsecond precision.
        await db.Entry(effectiveVault).ReloadAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToUserWorkspaceProfile(effectiveVault);
    }

    public async Task<UserWorkspaceProfile> CreateUserWorkspaceProfileAsync(string userId, UserWorkspaceCreateRequest request, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var normalizedRequest = NormalizeWorkspaceCreateRequest(request);
        try
        {
            return await CreateUserWorkspaceProfileCoreAsync(normalizedUserId, normalizedRequest, cancellationToken);
        }
        catch (PostgresException ex) when (IsMissingUserWorkspaceLifecycleTable(ex))
        {
            db.ChangeTracker.Clear();
            await EnsureUserWorkspaceProfileSchemaAsync(cancellationToken);
            return await CreateUserWorkspaceProfileCoreAsync(normalizedUserId, normalizedRequest, cancellationToken);
        }
    }

    private async Task<UserWorkspaceProfile> CreateUserWorkspaceProfileCoreAsync(
        string normalizedUserId,
        NormalizedUserWorkspaceCreateRequest request,
        CancellationToken cancellationToken)
    {
        var userIdHash = SettingsUserLifecycleFence.HashUserId(normalizedUserId);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await SettingsUserLifecycleFence.AcquireAsync(db, userIdHash, cancellationToken);
        await ThrowIfUserErasedAsync(userIdHash, cancellationToken);

        await EnsureLegacyVaultWorkspaceAsync(normalizedUserId, cancellationToken);
        var workspaceId = Guid.NewGuid().ToString("D");

        if (await db.UserWorkspaceProfiles.AnyAsync(
                x => x.UserId == normalizedUserId
                    && x.DisplayNameNormalized == request.DisplayNameNormalized,
                cancellationToken))
        {
            throw new SettingsConflictException($"Workspace '{request.DisplayName}' already exists for user '{normalizedUserId}'.");
        }

        var entity = CreateUserWorkspaceProfileEntity(normalizedUserId, workspaceId, request);

        db.UserWorkspaceProfiles.Add(entity);
        await db.SaveChangesAsync(cancellationToken);
        await EnforceRuntimePersonalVaultInvariantAsync(normalizedUserId, entity.IsRuntimePersonalVault ? entity.WorkspaceId : null, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToUserWorkspaceProfile(entity);
    }

    public async Task<UserWorkspaceProfile> PublishStagedUserWorkspaceProfileAsync(
        string userId,
        string workspaceId,
        UserWorkspaceCreateRequest request,
        CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var normalizedWorkspaceId = NormalizeWorkspaceId(workspaceId);
        var normalizedRequest = NormalizeWorkspaceCreateRequest(request);
        try
        {
            return await PublishStagedUserWorkspaceProfileCoreAsync(
                normalizedUserId,
                normalizedWorkspaceId,
                normalizedRequest,
                cancellationToken);
        }
        catch (PostgresException ex) when (IsMissingUserWorkspaceLifecycleTable(ex))
        {
            db.ChangeTracker.Clear();
            await EnsureUserWorkspaceProfileSchemaAsync(cancellationToken);
            return await PublishStagedUserWorkspaceProfileCoreAsync(
                normalizedUserId,
                normalizedWorkspaceId,
                normalizedRequest,
                cancellationToken);
        }
    }

    private async Task<UserWorkspaceProfile> PublishStagedUserWorkspaceProfileCoreAsync(
        string normalizedUserId,
        string normalizedWorkspaceId,
        NormalizedUserWorkspaceCreateRequest request,
        CancellationToken cancellationToken)
    {
        var userIdHash = SettingsUserLifecycleFence.HashUserId(normalizedUserId);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await SettingsUserLifecycleFence.AcquireAsync(db, userIdHash, cancellationToken);
        await ThrowIfUserErasedAsync(userIdHash, cancellationToken);
        await EnsureLegacyVaultWorkspaceAsync(normalizedUserId, cancellationToken);

        if (!request.Enabled || !request.IsRuntimePersonalVault)
            throw new SettingsConflictException("Only the personal vault may be provisioned.");

        var existing = await db.UserWorkspaceProfiles.FirstOrDefaultAsync(
            x => x.UserId == normalizedUserId && x.WorkspaceId == normalizedWorkspaceId,
            cancellationToken);
        if (existing is not null)
        {
            if (!existing.IsRuntimePersonalVault)
                throw new SettingsConflictException("An unrelated legacy workspace cannot become the personal vault.");
            if (!await IsSemanticallyIdenticalStagedWorkspaceAsync(
                    existing,
                    request,
                    cancellationToken))
            {
                throw new SettingsConflictException(
                    $"Workspace '{normalizedWorkspaceId}' already exists with different settings for user '{normalizedUserId}'.");
            }

            await EnforceRuntimePersonalVaultInvariantAsync(
                normalizedUserId,
                request.Enabled && request.IsRuntimePersonalVault ? normalizedWorkspaceId : null,
                cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ToUserWorkspaceProfile(existing);
        }

        if (await db.UserWorkspaceProfiles.AnyAsync(x => x.UserId == normalizedUserId && x.IsRuntimePersonalVault, cancellationToken))
            throw new SettingsConflictException("Only one fixed personal vault may be provisioned per user.");

        if (await db.UserWorkspaceProfiles.AnyAsync(
                x => x.UserId == normalizedUserId
                    && x.DisplayNameNormalized == request.DisplayNameNormalized,
                cancellationToken))
        {
            throw new SettingsConflictException(
                $"Workspace '{request.DisplayName}' already exists for user '{normalizedUserId}'.");
        }

        var entity = CreateUserWorkspaceProfileEntity(
            normalizedUserId,
            normalizedWorkspaceId,
            request);
        db.UserWorkspaceProfiles.Add(entity);

        // The caller stages storage first. Persisting the exact UUID here is
        // therefore the publication point that makes the workspace visible.
        await db.SaveChangesAsync(cancellationToken);
        await EnforceRuntimePersonalVaultInvariantAsync(
            normalizedUserId,
            entity.IsRuntimePersonalVault ? entity.WorkspaceId : null,
            cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await db.Entry(entity).ReloadAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToUserWorkspaceProfile(entity);
    }

    public async Task<UserWorkspaceProfile?> UpdateUserWorkspaceProfileAsync(string userId, string workspaceId, UserWorkspaceUpdateRequest request, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var normalizedWorkspaceId = NormalizeWorkspaceId(workspaceId);
        ValidateWorkspaceUpdateRequest(request);
        try
        {
            return await UpdateUserWorkspaceProfileCoreAsync(normalizedUserId, normalizedWorkspaceId, request, cancellationToken);
        }
        catch (PostgresException ex) when (IsMissingUserWorkspaceProfilesTable(ex))
        {
            await EnsureUserWorkspaceProfileSchemaAsync(cancellationToken);
            return await UpdateUserWorkspaceProfileCoreAsync(normalizedUserId, normalizedWorkspaceId, request, cancellationToken);
        }
    }

    private async Task<UserWorkspaceProfile?> UpdateUserWorkspaceProfileCoreAsync(string normalizedUserId, string normalizedWorkspaceId, UserWorkspaceUpdateRequest request, CancellationToken cancellationToken)
    {
        await EnsureLegacyVaultWorkspaceAsync(normalizedUserId, cancellationToken);
        var entity = await db.UserWorkspaceProfiles.FirstOrDefaultAsync(x => x.UserId == normalizedUserId && x.WorkspaceId == normalizedWorkspaceId, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        entity.IsRuntimePersonalVault = request.Enabled && request.IsRuntimePersonalVault;
        entity.Enabled = request.Enabled;
        entity.AccessMode = NormalizeVaultAccessMode(request.AccessMode);
        entity.InstructionsMarkdown = request.InstructionsMarkdown?.Trim() ?? string.Empty;
        entity.DefaultInboxFolder = NormalizeOptionalVaultRelativeFolder(request.DefaultInboxFolder);
        entity.TemplatesFolder = NormalizeOptionalVaultRelativeFolder(request.TemplatesFolder);
        entity.AllowedWriteFoldersJson = SerializeList(NormalizeVaultRelativeFolders(request.AllowedWriteFolders));
        entity.DeniedFoldersJson = SerializeList(NormalizeVaultRelativeFolders(request.DeniedFolders));
        entity.LinkStyle = NormalizeVaultLinkStyle(request.LinkStyle);
        entity.ConflictPolicy = NormalizeVaultConflictPolicy(request.ConflictPolicy);
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        await EnforceRuntimePersonalVaultInvariantAsync(normalizedUserId, entity.IsRuntimePersonalVault ? entity.WorkspaceId : null, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return ToUserWorkspaceProfile(entity);
    }

    public async Task<UserWorkspaceProfile?> RenameUserWorkspaceProfileAsync(string userId, string workspaceId, UserWorkspaceRenameRequest request, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var normalizedWorkspaceId = NormalizeWorkspaceId(workspaceId);
        ValidateWorkspacePatchRequest(request);
        try
        {
            return await RenameUserWorkspaceProfileCoreAsync(normalizedUserId, normalizedWorkspaceId, request, cancellationToken);
        }
        catch (PostgresException ex) when (IsMissingUserWorkspaceProfilesTable(ex))
        {
            await EnsureUserWorkspaceProfileSchemaAsync(cancellationToken);
            return await RenameUserWorkspaceProfileCoreAsync(normalizedUserId, normalizedWorkspaceId, request, cancellationToken);
        }
    }

    private async Task<UserWorkspaceProfile?> RenameUserWorkspaceProfileCoreAsync(
        string normalizedUserId,
        string normalizedWorkspaceId,
        UserWorkspaceRenameRequest request,
        CancellationToken cancellationToken)
    {
        await EnsureLegacyVaultWorkspaceAsync(normalizedUserId, cancellationToken);
        var entity = await db.UserWorkspaceProfiles.FirstOrDefaultAsync(x => x.UserId == normalizedUserId && x.WorkspaceId == normalizedWorkspaceId, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        var displayName = request.Name is null
            ? entity.DisplayName
            : NormalizeWorkspaceDisplayName(request.Name);
        var targetDisplayNameNormalized = NormalizeWorkspaceDisplayNameKey(displayName);
        if (!string.Equals(entity.DisplayNameNormalized, targetDisplayNameNormalized, StringComparison.OrdinalIgnoreCase)
            && await db.UserWorkspaceProfiles.AnyAsync(x => x.UserId == normalizedUserId && x.DisplayNameNormalized == targetDisplayNameNormalized, cancellationToken))
        {
            throw new SettingsConflictException($"Workspace '{displayName}' already exists for user '{normalizedUserId}'.");
        }

        var enabled = request.Enabled ?? entity.Enabled;
        entity.DisplayName = displayName;
        entity.DisplayNameNormalized = targetDisplayNameNormalized;
        entity.Enabled = enabled;
        entity.IsRuntimePersonalVault = enabled && entity.IsRuntimePersonalVault;
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        await EnforceRuntimePersonalVaultInvariantAsync(
            normalizedUserId,
            entity.IsRuntimePersonalVault ? entity.WorkspaceId : null,
            cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return ToUserWorkspaceProfile(entity);
    }

    public async Task<bool> DeleteUserWorkspaceProfileAsync(string userId, string workspaceId, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var normalizedWorkspaceId = NormalizeWorkspaceId(workspaceId);
        try
        {
            return await DeleteUserWorkspaceProfileCoreAsync(normalizedUserId, normalizedWorkspaceId, cancellationToken);
        }
        catch (PostgresException ex) when (IsMissingUserWorkspaceProfilesTable(ex))
        {
            await EnsureUserWorkspaceProfileSchemaAsync(cancellationToken);
            return false;
        }
    }

    private async Task<bool> DeleteUserWorkspaceProfileCoreAsync(string normalizedUserId, string normalizedWorkspaceId, CancellationToken cancellationToken)
    {
        await EnsureLegacyVaultWorkspaceAsync(normalizedUserId, cancellationToken);
        var entity = await db.UserWorkspaceProfiles.FirstOrDefaultAsync(x => x.UserId == normalizedUserId && x.WorkspaceId == normalizedWorkspaceId, cancellationToken);
        if (entity is null)
        {
            return false;
        }

        db.UserWorkspaceProfiles.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);
        await EnforceRuntimePersonalVaultInvariantAsync(normalizedUserId, null, cancellationToken);
        return true;
    }

    private async Task EnsureUserVaultProfileSchemaAsync(CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync(
            """
CREATE TABLE IF NOT EXISTS "UserVaultProfiles" (
    "UserId" TEXT NOT NULL CONSTRAINT "PK_UserVaultProfiles" PRIMARY KEY,
    "Enabled" INTEGER NOT NULL,
    "AccessMode" TEXT NOT NULL DEFAULT 'readOnly',
    "InstructionsMarkdown" TEXT NOT NULL DEFAULT '',
    "DefaultInboxFolder" TEXT NULL,
    "TemplatesFolder" TEXT NULL,
    "AllowedWriteFoldersJson" TEXT NOT NULL DEFAULT '[]',
    "DeniedFoldersJson" TEXT NOT NULL DEFAULT '[]',
    "LinkStyle" TEXT NOT NULL DEFAULT 'wikilink',
    "ConflictPolicy" TEXT NOT NULL DEFAULT 'append',
    "UpdatedAt" TEXT NOT NULL
);
""",
            cancellationToken);
    }

    private async Task EnsureUserWorkspaceProfileSchemaAsync(CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync(
            """
CREATE TABLE IF NOT EXISTS "UserWorkspaceProfiles" (
    "UserId" TEXT NOT NULL,
    "WorkspaceId" TEXT NOT NULL,
    "DisplayName" TEXT NOT NULL,
    "DisplayNameNormalized" TEXT NOT NULL,
    "IsRuntimePersonalVault" INTEGER NOT NULL DEFAULT 0,
    "Enabled" INTEGER NOT NULL,
    "AccessMode" TEXT NOT NULL DEFAULT 'readWrite',
    "AgentAccessMode" TEXT NULL,
    "InstructionsMarkdown" TEXT NOT NULL DEFAULT '',
    "DefaultInboxFolder" TEXT NULL,
    "TemplatesFolder" TEXT NULL,
    "AllowedWriteFoldersJson" TEXT NOT NULL DEFAULT '[]',
    "DeniedFoldersJson" TEXT NOT NULL DEFAULT '[]',
    "LinkStyle" TEXT NOT NULL DEFAULT 'wikilink',
    "ConflictPolicy" TEXT NOT NULL DEFAULT 'append',
    "UpdatedAt" TEXT NOT NULL,
    CONSTRAINT "PK_UserWorkspaceProfiles" PRIMARY KEY ("UserId", "WorkspaceId")
);
""",
            cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_UserWorkspaceProfiles_UserId_DisplayNameNormalized\" ON \"UserWorkspaceProfiles\" (\"UserId\", \"DisplayNameNormalized\");",
            cancellationToken);
        await SettingsUserLifecycleFence.EnsureSchemaAsync(db, cancellationToken);
    }

    private async Task EnsureLegacyVaultWorkspaceAsync(string normalizedUserId, CancellationToken cancellationToken)
    {
        // P1 is intentionally breaking: legacy path-addressed vaults remain in
        // quarantine and are never promoted into the UUID workspace namespace.
        await Task.CompletedTask;
    }

    private static UserVaultProfile ToUserVaultProfile(UserWorkspaceProfileEntity entity)
        => new(
            entity.UserId,
            entity.WorkspaceId,
            entity.DisplayName,
            entity.IsRuntimePersonalVault,
            entity.Enabled,
            entity.AccessMode,
            entity.InstructionsMarkdown,
            entity.DefaultInboxFolder,
            entity.TemplatesFolder,
            DeserializeList(entity.AllowedWriteFoldersJson),
            DeserializeList(entity.DeniedFoldersJson),
            entity.LinkStyle,
            entity.ConflictPolicy,
            entity.UpdatedAt,
            entity.AgentAccessMode ?? entity.AccessMode);

    private static UserWorkspaceProfile ToUserWorkspaceProfile(UserWorkspaceProfileEntity entity)
        => new(
            entity.UserId,
            entity.WorkspaceId,
            entity.DisplayName,
            entity.IsRuntimePersonalVault,
            entity.Enabled,
            entity.AccessMode,
            entity.InstructionsMarkdown,
            entity.DefaultInboxFolder,
            entity.TemplatesFolder,
            DeserializeList(entity.AllowedWriteFoldersJson),
            DeserializeList(entity.DeniedFoldersJson),
            entity.LinkStyle,
            entity.ConflictPolicy,
            entity.UpdatedAt,
            entity.AgentAccessMode ?? entity.AccessMode);

    private static NormalizedUserWorkspaceCreateRequest NormalizeWorkspaceCreateRequest(
        UserWorkspaceCreateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var displayName = NormalizeWorkspaceDisplayName(request.Name);
        ValidateRuntimePersonalVaultSelection(request.Enabled, request.IsRuntimePersonalVault);
        return new NormalizedUserWorkspaceCreateRequest(
            displayName,
            NormalizeWorkspaceDisplayNameKey(displayName),
            request.Enabled,
            request.Enabled && request.IsRuntimePersonalVault,
            NormalizeVaultAccessMode(request.AccessMode),
            request.InstructionsMarkdown?.Trim() ?? string.Empty,
            NormalizeOptionalVaultRelativeFolder(request.DefaultInboxFolder),
            NormalizeOptionalVaultRelativeFolder(request.TemplatesFolder),
            NormalizeVaultRelativeFolders(request.AllowedWriteFolders),
            NormalizeVaultRelativeFolders(request.DeniedFolders),
            NormalizeVaultLinkStyle(request.LinkStyle),
            NormalizeVaultConflictPolicy(request.ConflictPolicy));
    }

    private static UserWorkspaceProfileEntity CreateUserWorkspaceProfileEntity(
        string normalizedUserId,
        string normalizedWorkspaceId,
        NormalizedUserWorkspaceCreateRequest request)
        => new()
        {
            UserId = normalizedUserId,
            WorkspaceId = normalizedWorkspaceId,
            DisplayName = request.DisplayName,
            DisplayNameNormalized = request.DisplayNameNormalized,
            IsRuntimePersonalVault = request.IsRuntimePersonalVault,
            Enabled = request.Enabled,
            AccessMode = request.AccessMode,
            InstructionsMarkdown = request.InstructionsMarkdown,
            DefaultInboxFolder = request.DefaultInboxFolder,
            TemplatesFolder = request.TemplatesFolder,
            AllowedWriteFoldersJson = SerializeList(request.AllowedWriteFolders),
            DeniedFoldersJson = SerializeList(request.DeniedFolders),
            LinkStyle = request.LinkStyle,
            ConflictPolicy = request.ConflictPolicy,
            UpdatedAt = DateTimeOffset.UtcNow
        };

    private async Task<bool> IsSemanticallyIdenticalStagedWorkspaceAsync(
        UserWorkspaceProfileEntity existing,
        NormalizedUserWorkspaceCreateRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(existing.DisplayName, request.DisplayName, StringComparison.Ordinal)
            || !string.Equals(existing.DisplayNameNormalized, request.DisplayNameNormalized, StringComparison.Ordinal)
            || existing.Enabled != request.Enabled
            || !string.Equals(existing.AccessMode, request.AccessMode, StringComparison.Ordinal)
            || !string.Equals(existing.InstructionsMarkdown, request.InstructionsMarkdown, StringComparison.Ordinal)
            || !string.Equals(existing.DefaultInboxFolder, request.DefaultInboxFolder, StringComparison.Ordinal)
            || !string.Equals(existing.TemplatesFolder, request.TemplatesFolder, StringComparison.Ordinal)
            || !DeserializeList(existing.AllowedWriteFoldersJson).SequenceEqual(request.AllowedWriteFolders, StringComparer.Ordinal)
            || !DeserializeList(existing.DeniedFoldersJson).SequenceEqual(request.DeniedFolders, StringComparer.Ordinal)
            || !string.Equals(existing.LinkStyle, request.LinkStyle, StringComparison.Ordinal)
            || !string.Equals(existing.ConflictPolicy, request.ConflictPolicy, StringComparison.Ordinal))
        {
            return false;
        }

        var expectedRuntimeSelection = request.IsRuntimePersonalVault;
        if (request.Enabled && !request.IsRuntimePersonalVault)
        {
            // Model the normal invariant with the caller's requested value in
            // place of the persisted one. This treats the automatic promotion
            // of a first enabled workspace as the same semantic request on a
            // response-loss replay, while still detecting later mutations.
            var orderedWorkspaces = await db.UserWorkspaceProfiles
                .AsNoTracking()
                .Where(x => x.UserId == existing.UserId)
                .OrderBy(x => x.DisplayNameNormalized)
                .ThenBy(x => x.WorkspaceId)
                .ToListAsync(cancellationToken);
            var selectedWorkspace = orderedWorkspaces.FirstOrDefault(x =>
                x.Enabled
                && x.IsRuntimePersonalVault
                && !string.Equals(x.WorkspaceId, existing.WorkspaceId, StringComparison.Ordinal));
            selectedWorkspace ??= orderedWorkspaces.FirstOrDefault(x => x.Enabled);
            expectedRuntimeSelection = string.Equals(
                selectedWorkspace?.WorkspaceId,
                existing.WorkspaceId,
                StringComparison.Ordinal);
        }

        return existing.IsRuntimePersonalVault == expectedRuntimeSelection;
    }

    private async Task ThrowIfUserErasedAsync(
        string userIdHash,
        CancellationToken cancellationToken)
    {
        if (await db.UserErasureTombstones.AnyAsync(
                tombstone => tombstone.UserIdHash == userIdHash,
                cancellationToken))
        {
            throw new SettingsConflictException("Workspace metadata mutation is blocked after user erasure.");
        }
    }

    private void ValidateWorkspacePatchRequest(UserWorkspaceRenameRequest request)
    {
        if (request.Name is null && request.Enabled is null)
        {
            throw new SettingsValidationException("At least one workspace property must be provided.");
        }

        if (request.Name is not null)
        {
            _ = NormalizeWorkspaceDisplayName(request.Name);
        }
    }

    private async Task<UserWorkspaceProfileEntity?> FindPreferredRuntimeWorkspaceProfileAsync(string normalizedUserId, CancellationToken cancellationToken)
    {
        try
        {
            return await db.UserWorkspaceProfiles
                .AsNoTracking()
                .Where(x => x.UserId == normalizedUserId
                    && x.IsRuntimePersonalVault)
                .OrderBy(x => x.DisplayNameNormalized)
                .ThenBy(x => x.WorkspaceId)
                .FirstOrDefaultAsync(cancellationToken);
        }
        catch (PostgresException ex) when (IsMissingUserWorkspaceProfilesTable(ex))
        {
            return null;
        }
    }


    private void ValidateWorkspaceUpdateRequest(UserWorkspaceUpdateRequest request)
    {
        ValidateRuntimePersonalVaultSelection(request.Enabled, request.IsRuntimePersonalVault);
        _ = NormalizeVaultAccessMode(request.AccessMode);
        _ = NormalizeVaultLinkStyle(request.LinkStyle);
        _ = NormalizeVaultConflictPolicy(request.ConflictPolicy);
        _ = NormalizeOptionalVaultRelativeFolder(request.DefaultInboxFolder);
        _ = NormalizeOptionalVaultRelativeFolder(request.TemplatesFolder);
        _ = NormalizeVaultRelativeFolders(request.AllowedWriteFolders);
        _ = NormalizeVaultRelativeFolders(request.DeniedFolders);
    }

    private async Task EnforceRuntimePersonalVaultInvariantAsync(string normalizedUserId, string? preferredWorkspaceId, CancellationToken cancellationToken)
    {
        var workspaces = await db.UserWorkspaceProfiles
            .Where(x => x.UserId == normalizedUserId)
            .OrderBy(x => x.DisplayNameNormalized)
            .ThenBy(x => x.WorkspaceId)
            .ToListAsync(cancellationToken);

        foreach (var workspace in workspaces.Where(x => !x.Enabled))
        {
            workspace.IsRuntimePersonalVault = false;
        }

        var enabledWorkspaces = workspaces.Where(x => x.Enabled).ToList();
        if (enabledWorkspaces.Count == 0)
        {
            return;
        }

        var selectedWorkspace = !string.IsNullOrWhiteSpace(preferredWorkspaceId)
            ? enabledWorkspaces.FirstOrDefault(x => string.Equals(x.WorkspaceId, preferredWorkspaceId, StringComparison.Ordinal))
            : null;

        selectedWorkspace ??= enabledWorkspaces
            .Where(x => x.IsRuntimePersonalVault)
            .OrderBy(x => x.DisplayNameNormalized)
            .ThenBy(x => x.WorkspaceId)
            .FirstOrDefault();

        selectedWorkspace ??= enabledWorkspaces[0];

        foreach (var workspace in enabledWorkspaces)
        {
            workspace.IsRuntimePersonalVault = string.Equals(workspace.WorkspaceId, selectedWorkspace.WorkspaceId, StringComparison.Ordinal);
        }
    }

    private static string NormalizeWorkspaceId(string workspaceId)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            throw new SettingsValidationException("WorkspaceId is required.");
        }

        if (!Guid.TryParse(workspaceId.Trim(), out var parsed))
        {
            throw new SettingsValidationException("WorkspaceId must be an immutable UUID.");
        }
        return parsed.ToString("D");
    }

    private static string NormalizeWorkspaceDisplayName(string name)
    {
        var normalized = name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new SettingsValidationException("Workspace name is required.");
        }

        return normalized;
    }

    private static string NormalizeWorkspaceDisplayNameKey(string name)
        => NormalizeWorkspaceDisplayName(name).ToUpperInvariant();

    private static void ValidateRuntimePersonalVaultSelection(bool enabled, bool isRuntimePersonalVault)
    {
        if (!enabled && isRuntimePersonalVault)
        {
            throw new SettingsValidationException("A disabled workspace cannot be the runtime personal vault.");
        }
    }

    private static void ValidateVaultProfile(UserVaultProfileUpsert upsert)
    {
        _ = NormalizeVaultAccessMode(upsert.AccessMode);
        _ = NormalizeVaultLinkStyle(upsert.LinkStyle);
        _ = NormalizeVaultConflictPolicy(upsert.ConflictPolicy);
        _ = NormalizeOptionalVaultRelativeFolder(upsert.DefaultInboxFolder);
        _ = NormalizeOptionalVaultRelativeFolder(upsert.TemplatesFolder);
        _ = NormalizeVaultRelativeFolders(upsert.AllowedWriteFolders);
        _ = NormalizeVaultRelativeFolders(upsert.DeniedFolders);
    }

    private static string NormalizeVaultAccessMode(string? value)
        => NormalizeEnumLike(value, "readOnly", ["readOnly", "readWrite"], "AccessMode");

    private static string NormalizeVaultLinkStyle(string? value)
        => NormalizeEnumLike(value, "wikilink", ["wikilink", "markdown"], "LinkStyle");

    private static string NormalizeVaultConflictPolicy(string? value)
        => NormalizeEnumLike(value, "append", ["append", "createNewNote", "requireConfirmation"], "ConflictPolicy");

    private static string NormalizeEnumLike(string? value, string fallback, IReadOnlyList<string> allowed, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var normalized = value.Trim();
        var match = allowed.FirstOrDefault(candidate => string.Equals(candidate, normalized, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            throw new SettingsValidationException($"{fieldName} must be one of: {string.Join(", ", allowed)}.");
        }

        return match;
    }

    private static IReadOnlyList<string> NormalizeVaultRelativeFolders(IReadOnlyList<string>? folders)
        => (folders ?? [])
            .Select(NormalizeOptionalVaultRelativeFolder)
            .Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Select(folder => folder!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(folder => folder, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string? NormalizeOptionalVaultRelativeFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return null;
        }

        var normalized = folder.Trim().Replace('\\', '/').Trim('/');
        if (normalized.Length == 0)
        {
            return null;
        }

        if (Path.IsPathRooted(normalized) || normalized.Split('/').Any(segment => segment is ".." or "."))
        {
            throw new SettingsValidationException("Vault folder policies must use relative folder paths inside the vault.");
        }

        return normalized;
    }

    /// <summary>
    /// Returns the per-(user, agent) memory document or <c>null</c> when none exists.
    /// </summary>
    public async Task<AgentMemoryDocument?> GetUserAgentMemoryAsync(string userId, string agentId, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var normalizedAgentId = NormalizeAgentId(agentId);
        try
        {
            var entity = await db.UserAgentMemoryDocuments
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.UserId == normalizedUserId && x.AgentId == normalizedAgentId, cancellationToken);
            return entity is null
                ? null
                : new AgentMemoryDocument(normalizedAgentId, entity.ContentText, entity.UpdatedAt, normalizedUserId);
        }
        catch (PostgresException ex) when (IsMissingUserAgentMemoryDocumentsTable(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// Replaces or appends content for the per-(user, agent) memory document.
    /// Returns <c>null</c> when the agent is unknown.
    /// </summary>
    public async Task<AgentMemoryDocument?> UpsertUserAgentMemoryAsync(string userId, string agentId, AgentMemoryUpsert upsert, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var normalizedAgentId = NormalizeAgentId(agentId);
        if (!await db.Agents.AnyAsync(x => x.AgentId == normalizedAgentId, cancellationToken))
        {
            return null;
        }

        try
        {
            return await UpsertUserAgentMemoryCoreAsync(normalizedUserId, normalizedAgentId, upsert, cancellationToken);
        }
        catch (PostgresException ex) when (IsMissingUserAgentMemoryDocumentsTable(ex))
        {
            await EnsureUserAgentMemorySchemaAsync(cancellationToken);
            return await UpsertUserAgentMemoryCoreAsync(normalizedUserId, normalizedAgentId, upsert, cancellationToken);
        }
    }

    private async Task<AgentMemoryDocument?> UpsertUserAgentMemoryCoreAsync(string normalizedUserId, string normalizedAgentId, AgentMemoryUpsert upsert, CancellationToken cancellationToken)
    {
        var entity = await db.UserAgentMemoryDocuments
            .FirstOrDefaultAsync(x => x.UserId == normalizedUserId && x.AgentId == normalizedAgentId, cancellationToken);

        var existingContent = entity?.ContentText ?? string.Empty;
        var incomingContent = upsert.Content?.Trim() ?? string.Empty;
        var mode = string.Equals(upsert.Mode?.Trim(), "replace", StringComparison.OrdinalIgnoreCase) ? "replace" : "append";
        var updatedContent = mode switch
        {
            "replace" => incomingContent,
            _ => AppendMemoryContent(existingContent, incomingContent)
        };

        entity ??= new UserAgentMemoryDocumentEntity
        {
            UserId = normalizedUserId,
            AgentId = normalizedAgentId,
            ContentFormat = "markdown",
            Version = 0
        };

        entity.ContentText = updatedContent;
        entity.ContentFormat = "markdown";
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        entity.Version += 1;
        entity.ETag = CreateETag(entity.ContentText, entity.Version);

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.UserAgentMemoryDocuments.Add(entity);
        }

        await db.SaveChangesAsync(cancellationToken);
        return new AgentMemoryDocument(normalizedAgentId, entity.ContentText, entity.UpdatedAt, normalizedUserId);
    }

    /// <summary>
    /// Removes the per-(user, agent) memory document. Returns <c>true</c> when a row was deleted.
    /// </summary>
    public async Task<bool> DeleteUserAgentMemoryAsync(string userId, string agentId, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var normalizedAgentId = NormalizeAgentId(agentId);
        try
        {
            var entity = await db.UserAgentMemoryDocuments
                .FirstOrDefaultAsync(x => x.UserId == normalizedUserId && x.AgentId == normalizedAgentId, cancellationToken);
            if (entity is null)
            {
                return false;
            }

            db.UserAgentMemoryDocuments.Remove(entity);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (PostgresException ex) when (IsMissingUserAgentMemoryDocumentsTable(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// Lists every (user, agent) memory document summary for an admin view (e.g. "which users have memory for this agent").
    /// </summary>
    public async Task<IReadOnlyList<UserAgentMemorySummary>> ListUserAgentMemorySummariesAsync(string? agentId, string? userId, CancellationToken cancellationToken)
    {
        try
        {
            var query = db.UserAgentMemoryDocuments.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(agentId))
            {
                var normalizedAgentId = NormalizeAgentId(agentId);
                query = query.Where(x => x.AgentId == normalizedAgentId);
            }

            if (!string.IsNullOrWhiteSpace(userId))
            {
                var normalizedUserId = NormalizeUserId(userId);
                query = query.Where(x => x.UserId == normalizedUserId);
            }

            return await query
                .OrderBy(x => x.UserId)
                .ThenBy(x => x.AgentId)
                .Select(x => new UserAgentMemorySummary(x.UserId, x.AgentId, x.UpdatedAt))
                .ToListAsync(cancellationToken);
        }
        catch (PostgresException ex) when (IsMissingUserAgentMemoryDocumentsTable(ex))
        {
            return [];
        }
    }

    private async Task EnsureUserAgentMemorySchemaAsync(CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync(
            """
CREATE TABLE IF NOT EXISTS "UserAgentMemoryDocuments" (
    "UserId" TEXT NOT NULL,
    "AgentId" TEXT NOT NULL,
    "ContentFormat" TEXT NOT NULL DEFAULT 'markdown',
    "ContentText" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    "Version" INTEGER NOT NULL DEFAULT 1,
    "ETag" TEXT NOT NULL DEFAULT '',
    CONSTRAINT "PK_UserAgentMemoryDocuments" PRIMARY KEY ("UserId", "AgentId"),
    CONSTRAINT "FK_UserAgentMemoryDocuments_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("AgentId") ON DELETE CASCADE
);
""",
            cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS \"IX_UserAgentMemoryDocuments_AgentId\" ON \"UserAgentMemoryDocuments\" (\"AgentId\");",
            cancellationToken);
    }

    /// <summary>
    /// One-shot migration of legacy agent-level Memory documents into the per-(user, agent) store.
    /// Owned agents move their Memory to <c>(OwnerUserId, AgentId)</c>; shared/un-owned agent Memory rows are dropped.
    /// Idempotent: a sentinel row in <c>WorkspaceSettings</c> guards repeat runs.
    /// </summary>
    public async Task<int> MigrateLegacyAgentMemoryToUserScopeAsync(CancellationToken cancellationToken)
    {
        const string sentinelKey = "migrations.user_memory_v2";
        var sentinel = await db.WorkspaceSettings.FirstOrDefaultAsync(x => x.Key == sentinelKey, cancellationToken);
        if (sentinel is not null)
        {
            return 0;
        }

        await EnsureUserAgentMemorySchemaAsync(cancellationToken);

        var memoryRows = await db.AgentDocuments
            .Where(x => x.DocumentType == AgentDocumentType.Memory.ToString())
            .ToListAsync(cancellationToken);

        var migrated = 0;
        foreach (var row in memoryRows)
        {
            var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(x => x.AgentId == row.AgentId, cancellationToken);
            db.AgentDocuments.Remove(row);

            if (agent is null || string.IsNullOrWhiteSpace(agent.OwnerUserId))
            {
                continue;
            }

            var ownerUserId = agent.OwnerUserId.Trim();
            var existing = await db.UserAgentMemoryDocuments
                .FirstOrDefaultAsync(x => x.UserId == ownerUserId && x.AgentId == row.AgentId, cancellationToken);
            if (existing is not null)
            {
                continue;
            }

            db.UserAgentMemoryDocuments.Add(new UserAgentMemoryDocumentEntity
            {
                UserId = ownerUserId,
                AgentId = row.AgentId,
                ContentFormat = string.IsNullOrWhiteSpace(row.ContentFormat) ? "markdown" : row.ContentFormat,
                ContentText = row.ContentText,
                UpdatedAt = row.UpdatedAt,
                Version = row.Version > 0 ? row.Version : 1,
                ETag = string.IsNullOrWhiteSpace(row.ETag) ? CreateETag(row.ContentText, row.Version > 0 ? row.Version : 1) : row.ETag
            });
            migrated++;
        }

        db.WorkspaceSettings.Add(new WorkspaceSettingsEntity
        {
            Key = sentinelKey,
            GlobalInstructions = $"migrated={migrated}",
            UpdatedAt = DateTimeOffset.UtcNow
        });

        await db.SaveChangesAsync(cancellationToken);
        return migrated;
    }

    public async Task<AgentConfiguration?> GetAgentAsync(string agentId, CancellationToken cancellationToken)
    {
        var entity = await db.Agents.AsNoTracking().FirstOrDefaultAsync(x => x.AgentId == NormalizeAgentId(agentId), cancellationToken);
        if (entity is null)
        {
            return null;
        }

        var avatar = await db.AgentAvatars.AsNoTracking().FirstOrDefaultAsync(x => x.AgentId == entity.AgentId, cancellationToken);
        return ToContract(entity, avatar?.UpdatedAt);
    }

    public async Task<AgentAvatarEntity?> GetAgentAvatarAsync(string agentId, CancellationToken cancellationToken)
    {
        var normalizedId = NormalizeAgentId(agentId);
        return await db.AgentAvatars.AsNoTracking().FirstOrDefaultAsync(x => x.AgentId == normalizedId, cancellationToken);
    }

    public async Task<AgentConfiguration?> UpsertAgentAvatarAsync(string agentId, string contentType, byte[] content, CancellationToken cancellationToken)
    {
        var normalizedId = NormalizeAgentId(agentId);
        var entity = await db.Agents.FirstOrDefaultAsync(x => x.AgentId == normalizedId, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var avatar = await db.AgentAvatars.FirstOrDefaultAsync(x => x.AgentId == normalizedId, cancellationToken);
        if (avatar is null)
        {
            avatar = new AgentAvatarEntity { AgentId = normalizedId };
            db.AgentAvatars.Add(avatar);
        }

        avatar.ContentType = contentType;
        avatar.Content = content;
        avatar.UpdatedAt = now;
        entity.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        return ToContract(entity, avatar.UpdatedAt);
    }

    public async Task<bool> DeleteAgentAvatarAsync(string agentId, CancellationToken cancellationToken)
    {
        var normalizedId = NormalizeAgentId(agentId);
        var avatar = await db.AgentAvatars.FirstOrDefaultAsync(x => x.AgentId == normalizedId, cancellationToken);
        if (avatar is null)
        {
            return false;
        }

        db.AgentAvatars.Remove(avatar);
        var entity = await db.Agents.FirstOrDefaultAsync(x => x.AgentId == normalizedId, cancellationToken);
        if (entity is not null)
        {
            entity.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<AgentConfiguration> UpsertAgentAsync(string agentId, AgentConfigurationUpsert upsert, CancellationToken cancellationToken, bool createOnly = false)
    {
        var normalizedId = NormalizeAgentId(agentId);
        var previousAgentId = string.IsNullOrWhiteSpace(upsert.PreviousAgentId) ? null : NormalizeAgentId(upsert.PreviousAgentId);
        if (string.IsNullOrWhiteSpace(upsert.Description))
        {
            throw new SettingsValidationException("description is required.");
        }

        var resolvedUpsert = await ValidateAgentReferencesAsync(normalizedId, upsert, cancellationToken);
        await EnsureUniqueAgentDisplayNameAsync(
            string.IsNullOrWhiteSpace(upsert.DisplayName) ? normalizedId : upsert.DisplayName.Trim(),
            [normalizedId, previousAgentId],
            cancellationToken);

        var entity = await db.Agents.FirstOrDefaultAsync(x => x.AgentId == normalizedId, cancellationToken);
        if (createOnly && entity is not null)
        {
            throw new SettingsConflictException($"Agent '{normalizedId}' already exists.");
        }

        if (previousAgentId is not null && !string.Equals(previousAgentId, normalizedId, StringComparison.OrdinalIgnoreCase))
        {
            var previousEntity = await db.Agents.FirstOrDefaultAsync(x => x.AgentId == previousAgentId, cancellationToken);
            if (previousEntity is null)
            {
                throw new SettingsValidationException($"Agent '{previousAgentId}' does not exist.");
            }

            if (entity is not null)
            {
                throw new SettingsConflictException($"Agent '{normalizedId}' already exists.");
            }

            entity = await RenameAgentAsync(previousEntity, normalizedId, resolvedUpsert, cancellationToken);
            return ToContract(entity, avatarUpdatedAt: null);
        }

        entity ??= new AgentEntity { AgentId = normalizedId };

        entity.DisplayName = string.IsNullOrWhiteSpace(upsert.DisplayName) ? normalizedId : upsert.DisplayName.Trim();
        entity.Description = upsert.Description?.Trim() ?? string.Empty;
        entity.Provider = upsert.Provider.ToString();
        var normalizedModel = await NormalizeProviderModelAsync(upsert.Provider, upsert.Model, cancellationToken);
        entity.Model = normalizedModel;
        var secondary = await NormalizeSecondaryProviderModelAsync(
            upsert.Provider,
            normalizedModel,
            upsert.SecondaryProvider,
            upsert.SecondaryModel,
            cancellationToken);
        entity.SecondaryProvider = secondary.Provider?.ToString();
        entity.SecondaryModel = secondary.Model;
        entity.Kind = upsert.Kind.ToString();
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        entity.MaxToolIterations = upsert.MaxToolIterations is > 0 ? upsert.MaxToolIterations : null;
        entity.ToolAllowlistJson = SerializeList(resolvedUpsert.ToolAllowlist);
        entity.SkillAllowlistJson = SerializeList(resolvedUpsert.SkillAllowlist);
        entity.DelegationAllowlistJson = SerializeList(upsert.DelegationAllowlist?.Select(NormalizeAgentId));
        entity.AllowedToolRiskLevelsJson = SerializeList(upsert.AllowedToolRiskLevels);
        if (upsert.OwnerUserIdSpecified)
        {
            entity.OwnerUserId = string.IsNullOrWhiteSpace(upsert.OwnerUserId) ? null : upsert.OwnerUserId.Trim();
        }

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.Agents.Add(entity);
        }

        await db.SaveChangesAsync(cancellationToken);
        return ToContract(entity, avatarUpdatedAt: null);
    }

    private async Task<AgentEntity> RenameAgentAsync(AgentEntity previousEntity, string normalizedId, AgentConfigurationUpsert upsert, CancellationToken cancellationToken)
    {
        var normalizedModel = await NormalizeProviderModelAsync(upsert.Provider, upsert.Model, cancellationToken);
        var secondary = await NormalizeSecondaryProviderModelAsync(
            upsert.Provider,
            normalizedModel,
            upsert.SecondaryProvider,
            upsert.SecondaryModel,
            cancellationToken);
        var resolvedOwner = upsert.OwnerUserIdSpecified
            ? (string.IsNullOrWhiteSpace(upsert.OwnerUserId) ? null : upsert.OwnerUserId.Trim())
            : previousEntity.OwnerUserId;
        var updatedAt = DateTimeOffset.UtcNow;
        var oldAgentId = previousEntity.AgentId;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var renamedEntity = new AgentEntity
        {
            AgentId = normalizedId,
            DisplayName = string.IsNullOrWhiteSpace(upsert.DisplayName) ? normalizedId : upsert.DisplayName.Trim(),
            Description = upsert.Description?.Trim() ?? string.Empty,
            Provider = upsert.Provider.ToString(),
            Model = normalizedModel,
            SecondaryProvider = secondary.Provider?.ToString(),
            SecondaryModel = secondary.Model,
            Kind = upsert.Kind.ToString(),
            UpdatedAt = updatedAt,
            MaxToolIterations = upsert.MaxToolIterations is > 0 ? upsert.MaxToolIterations : null,
            ToolAllowlistJson = SerializeList(upsert.ToolAllowlist),
            SkillAllowlistJson = SerializeList(upsert.SkillAllowlist),
            DelegationAllowlistJson = SerializeList(upsert.DelegationAllowlist?.Select(NormalizeAgentId)),
            AllowedToolRiskLevelsJson = SerializeList(upsert.AllowedToolRiskLevels),
            OwnerUserId = resolvedOwner,
        };

        db.Agents.Add(renamedEntity);
        await db.SaveChangesAsync(cancellationToken);

        await ReassignAgentReferencesAsync(oldAgentId, normalizedId, updatedAt, cancellationToken);

        db.Agents.Remove(previousEntity);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return renamedEntity;
    }

    public async Task<WorkspaceAgentSettingsRecord> GetWorkspaceAgentSettingsAsync(CancellationToken cancellationToken)
    {
        var entity = await db.WorkspaceSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == WorkspaceSettingsKey, cancellationToken);

        return entity is null ? EmptyWorkspaceAgentSettings() : ToContract(entity);
    }

    public async Task<WorkspaceAgentSettingsRecord> UpsertWorkspaceAgentSettingsAsync(WorkspaceAgentSettingsUpsert upsert, CancellationToken cancellationToken)
    {
        var entity = await db.WorkspaceSettings.FirstOrDefaultAsync(x => x.Key == WorkspaceSettingsKey, cancellationToken)
            ?? new WorkspaceSettingsEntity { Key = WorkspaceSettingsKey };

        entity.GlobalInstructions = NormalizeNullable(upsert.GlobalInstructions) ?? string.Empty;
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.WorkspaceSettings.Add(entity);
        }

        await db.SaveChangesAsync(cancellationToken);
        return ToContract(entity);
    }

    public async Task<ChatHistorySettingsRecord> GetChatHistorySettingsAsync(CancellationToken cancellationToken)
    {
        var entity = await db.WorkspaceSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == WorkspaceSettingsKey, cancellationToken);

        return entity is null ? EmptyChatHistorySettings() : ToChatHistoryContract(entity);
    }

    public async Task<MonitoringSettingsRecord> GetMonitoringSettingsAsync(CancellationToken cancellationToken)
    {
        var entity = await db.MonitoringSettings.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Key == MonitoringSettingsKey, cancellationToken);
        return entity is null ? DefaultMonitoringSettings() : ToMonitoringContract(entity);
    }

    public async Task<MonitoringSettingsRecord> UpsertMonitoringSettingsAsync(MonitoringSettingsUpsert upsert, CancellationToken cancellationToken)
    {
        ValidateMonitoringSettings(upsert);
        var entity = await db.MonitoringSettings.SingleOrDefaultAsync(x => x.Key == MonitoringSettingsKey, cancellationToken)
            ?? new MonitoringSettingsEntity { Key = MonitoringSettingsKey };
        entity.Enabled = upsert.Enabled;
        entity.CollectionIntervalSeconds = upsert.CollectionIntervalSeconds;
        entity.ThresholdsJson = JsonSerializer.Serialize(upsert.Thresholds, JsonOptions);
        entity.ServiceOverridesJson = JsonSerializer.Serialize(upsert.ServiceOverrides ?? new Dictionary<string, MonitoringServiceOverride>(), JsonOptions);
        entity.BreachSampleCount = upsert.BreachSampleCount;
        entity.RecoverySampleCount = upsert.RecoverySampleCount;
        entity.HysteresisPercentagePoints = upsert.HysteresisPercentagePoints;
        entity.RestartCount = upsert.RestartCount;
        entity.RestartWindowMinutes = upsert.RestartWindowMinutes;
        entity.NotificationCooldownMinutes = upsert.NotificationCooldownMinutes;
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.MonitoringSettings.Add(entity);
        }
        await db.SaveChangesAsync(cancellationToken);
        return ToMonitoringContract(entity);
    }

    private static MonitoringSettingsRecord DefaultMonitoringSettings() => new(
        true, 60, new MonitoringThresholds(), new Dictionary<string, MonitoringServiceOverride>(StringComparer.OrdinalIgnoreCase),
        3, 3, 5, 3, 10, 30, 48, "02:00", DateTimeOffset.MinValue);

    private static MonitoringSettingsRecord ToMonitoringContract(MonitoringSettingsEntity entity) => new(
        entity.Enabled,
        entity.CollectionIntervalSeconds,
        JsonSerializer.Deserialize<MonitoringThresholds>(entity.ThresholdsJson, JsonOptions) ?? new MonitoringThresholds(),
        new Dictionary<string, MonitoringServiceOverride>(
            JsonSerializer.Deserialize<Dictionary<string, MonitoringServiceOverride>>(entity.ServiceOverridesJson, JsonOptions)
                ?? new Dictionary<string, MonitoringServiceOverride>(),
            StringComparer.OrdinalIgnoreCase),
        entity.BreachSampleCount,
        entity.RecoverySampleCount,
        entity.HysteresisPercentagePoints,
        entity.RestartCount,
        entity.RestartWindowMinutes,
        entity.NotificationCooldownMinutes,
        48,
        "02:00",
        entity.UpdatedAt);

    private static void ValidateMonitoringSettings(MonitoringSettingsUpsert value)
    {
        if (value.CollectionIntervalSeconds is < 15 or > 300)
            throw new SettingsValidationException("Collection interval must be between 15 and 300 seconds.");
        if (value.BreachSampleCount is < 1 or > 10 || value.RecoverySampleCount is < 1 or > 10)
            throw new SettingsValidationException("Breach and recovery sample counts must be between 1 and 10.");
        if (value.HysteresisPercentagePoints is < 0 or > 20)
            throw new SettingsValidationException("Hysteresis must be between 0 and 20 percentage points.");
        if (value.RestartCount is < 1 or > 100 || value.RestartWindowMinutes is < 1 or > 1440)
            throw new SettingsValidationException("Restart policy is outside the supported range.");
        if (value.NotificationCooldownMinutes is < 1 or > 1440)
            throw new SettingsValidationException("Notification cooldown must be between 1 and 1440 minutes.");
        ValidateThresholdPair(value.Thresholds.CpuWarningPercent, value.Thresholds.CpuCriticalPercent, "CPU", 10000);
        ValidateThresholdPair(value.Thresholds.MemoryWarningPercent, value.Thresholds.MemoryCriticalPercent, "Memory", 100);
        ValidateThresholdPair(value.Thresholds.DiskWarningPercent, value.Thresholds.DiskCriticalPercent, "Disk", 100);
        foreach (var (serviceKey, item) in value.ServiceOverrides ?? new Dictionary<string, MonitoringServiceOverride>())
        {
            if (string.IsNullOrWhiteSpace(serviceKey) || serviceKey.Length > 128)
                throw new SettingsValidationException("Service override keys must contain 1-128 characters.");
            if (item.CpuWarningPercent.HasValue || item.CpuCriticalPercent.HasValue)
                ValidateThresholdPair(item.CpuWarningPercent ?? value.Thresholds.CpuWarningPercent, item.CpuCriticalPercent ?? value.Thresholds.CpuCriticalPercent, $"CPU override for {serviceKey}", 10000);
            if (item.MemoryWarningPercent.HasValue || item.MemoryCriticalPercent.HasValue)
                ValidateThresholdPair(item.MemoryWarningPercent ?? value.Thresholds.MemoryWarningPercent, item.MemoryCriticalPercent ?? value.Thresholds.MemoryCriticalPercent, $"Memory override for {serviceKey}", 100);
        }
    }

    private static void ValidateThresholdPair(double warning, double critical, string label, double maximum)
    {
        if (!double.IsFinite(warning) || !double.IsFinite(critical) || warning <= 0 || critical <= warning || critical > maximum)
            throw new SettingsValidationException($"{label} warning must be positive and below its critical threshold.");
    }

    public async Task<ChatHistorySettingsRecord> UpsertChatHistorySettingsAsync(ChatHistorySettingsUpsert upsert, CancellationToken cancellationToken)
    {
        if (upsert.WarningInputTokenThreshold <= 0)
        {
            throw new SettingsValidationException("warningInputTokenThreshold must be positive.");
        }

        var entity = await db.WorkspaceSettings.FirstOrDefaultAsync(x => x.Key == WorkspaceSettingsKey, cancellationToken)
            ?? new WorkspaceSettingsEntity { Key = WorkspaceSettingsKey };

        entity.ChatHistoryWarningEnabled = upsert.WarningEnabled;
        entity.ChatHistoryWarningInputTokenThreshold = upsert.WarningInputTokenThreshold;
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.WorkspaceSettings.Add(entity);
        }

        await db.SaveChangesAsync(cancellationToken);
        return ToChatHistoryContract(entity);
    }

    public async Task<IReadOnlyList<ProviderSettingsRecord>> ListProviderSettingsAsync(CancellationToken cancellationToken)
    {
        var entities = await db.ProviderSettings.AsNoTracking().ToListAsync(cancellationToken);

        // Preflight every persisted row before projecting any result. This keeps an
        // unsafe legacy row from being returned and avoids decrypting credentials
        // from otherwise safe rows before discovering that the result set contains
        // quarantined provider configuration.
        foreach (var entity in entities)
        {
            EnsureStoredProviderSettingsAreTrusted(entity, ParseProvider(entity.Provider));
        }

        var lookup = entities.ToDictionary(x => ParseProvider(x.Provider));
        var billing = await GetBillingCurrencyAsync(cancellationToken);

        return LlmProviderCatalog.Entries
            .Select(entry => ToContract(lookup.GetValueOrDefault(entry.Provider), entry.Provider) with { CurrencyCode = billing.CurrencyCode, CurrencyLocked = billing.Locked })
            .ToArray();
    }

    public async Task<IReadOnlyList<ProviderPricingSnapshot>> ListProviderPricingAsync(CancellationToken cancellationToken)
    {
        // Project only pricing metadata; this path never reads or decrypts credentials.
        var rows = await db.ProviderSettings.AsNoTracking()
            .Select(entity => new { entity.Provider, entity.ModelPricingJson, entity.UpdatedAt, entity.CurrencyCode })
            .ToListAsync(cancellationToken);
        return rows.Select(row => new ProviderPricingSnapshot(
            row.Provider, DeserializeStoredProviderModelPricingRaw(row.ModelPricingJson), row.UpdatedAt) { CurrencyCode = row.CurrencyCode }).ToArray();
    }

    public async Task<ProviderSettingsRecord> GetProviderSettingsAsync(LlmProviderKind provider, CancellationToken cancellationToken)
    {
        var entity = await db.ProviderSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Provider == provider.ToString(), cancellationToken);
        var billing = await GetBillingCurrencyAsync(cancellationToken);
        return ToContract(entity, provider) with { CurrencyCode = billing.CurrencyCode, CurrencyLocked = billing.Locked };
    }

    public async Task<ProviderRuntimeSettingsRecord> GetProviderRuntimeSettingsAsync(LlmProviderKind provider, CancellationToken cancellationToken)
    {
        var entity = await db.ProviderSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Provider == provider.ToString(), cancellationToken);
        EnsureStoredProviderSettingsAreTrusted(entity, provider);
        var availableModels = entity is null
            ? LlmProviderCatalog.GetModels(provider)
            : DeserializeAvailableProviderModels(provider, entity.AvailableModelsJson);
        var enabledModels = entity is null
            ? []
            : DeserializeProviderModels(provider, entity.EnabledModelsJson, availableModels);
        var modelPricing = entity is null
            ? []
            : SelectProviderModelPricing(provider, enabledModels, DeserializeProviderModelPricing(provider, entity.ModelPricingJson, availableModels), availableModels);

        modelPricing = modelPricing.Select(price => price.CurrencyCode == (entity?.CurrencyCode ?? "USD") ? price
            : new ProviderModelPricingRecord(price.Model, null, null) { CurrencyCode = entity?.CurrencyCode ?? "USD" }).ToArray();
        return new ProviderRuntimeSettingsRecord(
            provider,
            GetProviderCredentialState(entity, provider) == ProviderCredentialState.Present,
            enabledModels,
            modelPricing,
            entity?.UpdatedAt) { CurrencyCode = entity?.CurrencyCode ?? "USD" };
    }

    public async Task<ProviderRuntimeConnectionRecord> GetProviderRuntimeConnectionAsync(LlmProviderKind provider, CancellationToken cancellationToken)
    {
        var entity = await db.ProviderSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Provider == provider.ToString(), cancellationToken);
        EnsureStoredProviderSettingsAreTrusted(entity, provider);
        var baseUrl = ProviderOriginPolicy.ResolveEffectiveBaseUrl(provider, entity?.BaseUrl, config);
        var state = GetProviderCredentialState(entity, provider);
        var apiKey = state == ProviderCredentialState.Present
            ? UnprotectBoundProviderCredential(entity!, provider)
            : null;

        EnsureProviderCredentialTransport(provider, entity?.BaseUrl, !string.IsNullOrWhiteSpace(apiKey));

        return new ProviderRuntimeConnectionRecord(
            provider,
            baseUrl,
            ProviderOriginPolicy.GetCanonicalOrigin(baseUrl),
            NormalizeNullable(apiKey),
            state,
            entity?.UpdatedAt);
    }

    public async Task<ProviderSettingsRecord> UpsertProviderSettingsAsync(LlmProviderKind provider, ProviderSettingsUpsert upsert, CancellationToken cancellationToken)
    {
        await using var billingTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AcquireBillingLockAsync(cancellationToken);
        var billing = await db.BillingCurrencies.SingleAsync(cancellationToken);

        if (upsert.CurrencyCode != billing.CurrencyCode)
            throw new SettingsConflictException("Provider currency has changed. Reload before saving.");
        var entity = await db.ProviderSettings.FirstOrDefaultAsync(x => x.Provider == provider.ToString(), cancellationToken)
            ?? new ProviderSettingsEntity { Provider = provider.ToString() };

        var normalizedBaseUrl = NormalizeNullable(upsert.BaseUrl);
        if (normalizedBaseUrl is { Length: > 512 })
        {
            throw new SettingsValidationException("Provider BaseUrl must not exceed 512 characters.");
        }
        providerModelDiscoveryService.EnsureBaseUrlAllowed(provider, normalizedBaseUrl);
        var originChanged = !ProviderOriginPolicy.OriginsMatch(
            provider,
            entity.BaseUrl,
            normalizedBaseUrl,
            config);
        var normalizedApiKey = upsert.ApiKey is null ? null : NormalizeNullable(upsert.ApiKey);
        if (normalizedApiKey is { } candidateApiKey
            && (candidateApiKey.Length > 16 * 1024 || candidateApiKey.Any(char.IsControl)))
        {
            throw new SettingsValidationException("Provider API keys must be at most 16 KiB and must not contain control characters.");
        }
        var existingCredentialState = GetProviderCredentialState(entity, provider);
        var preservesExistingCredential = !upsert.ClearApiKey
            && upsert.ApiKey is null
            && !originChanged
            && existingCredentialState == ProviderCredentialState.Present;
        EnsureProviderCredentialTransport(
            provider,
            normalizedBaseUrl,
            normalizedApiKey is not null || preservesExistingCredential);

        if (upsert.ClearApiKey)
        {
            entity.ApiKeyCiphertext = null;
        }
        else if (upsert.ApiKey is not null)
        {
            entity.ApiKeyCiphertext = normalizedApiKey is null
                ? null
                : ProtectBoundProviderCredential(provider, normalizedBaseUrl, normalizedApiKey);
        }
        else if (originChanged)
        {
            // Secrets are origin-bound. Never carry an existing credential to a
            // different authority when an update omits a replacement key.
            entity.ApiKeyCiphertext = null;
        }

        entity.BaseUrl = normalizedBaseUrl;
        entity.MonthlyMoneyCap = NormalizeBudgetAmount(upsert.MonthlyMoneyCap);
        entity.MonthlyTokenCap = NormalizeBudgetTokens(upsert.MonthlyTokenCap);
        var credentialState = GetProviderCredentialState(entity, provider);
        var credentialWasClearedForOriginChange = originChanged
            && upsert.ApiKey is null
            && existingCredentialState != ProviderCredentialState.Missing;
        var discoverySuppressed = credentialState == ProviderCredentialState.ReentryRequired
            || upsert.ClearApiKey
            || credentialWasClearedForOriginChange;
        var discoveredCatalog = discoverySuppressed
            ? Array.Empty<ProviderModelDiscoveryService.DiscoveredProviderModel>()
            : await providerModelDiscoveryService.DiscoverModelCatalogAsync(
                provider,
                ResolveProviderApiKey(provider, upsert, entity),
                entity.BaseUrl,
                cancellationToken);
        if (upsert.ModelPricing?.Any(price => price.PriceSource == "manual" && (price.InputPricePerMillionTokens.HasValue || price.OutputPricePerMillionTokens.HasValue)) == true)
            billing.SelectionInitialized = true;
        await InitializeImportedCurrencyAsync(billing, discoveredCatalog, cancellationToken);
        var discoveredModels = discoverySuppressed
            ? DeserializeAvailableProviderModels(provider, entity.AvailableModelsJson)
            : discoveredCatalog.Select(model => model.Name).ToArray();
        entity.AvailableModelsJson = JsonSerializer.Serialize(discoveredModels, JsonOptions);
        var enabledModels = upsert.EnabledModels is null
            ? DeserializeProviderModels(provider, entity.EnabledModelsJson, discoveredModels)
            : NormalizeProviderModels(provider, upsert.EnabledModels, discoveredModels);
        entity.EnabledModelsJson = JsonSerializer.Serialize(enabledModels, JsonOptions);
        var discoveredPricing = discoverySuppressed
            ? DeserializeProviderModelPricing(provider, entity.ModelPricingJson, discoveredModels)
            : BuildDiscoveredProviderModelPricing(discoveredCatalog, discoveredModels).Where(price => price.CurrencyCode == billing.CurrencyCode).ToArray();
        var modelPricing = upsert.ModelPricing is null
            ? SelectProviderModelPricing(provider, enabledModels, MergeStoredProviderModelPricing(provider, entity.ModelPricingJson, discoveredPricing, discoveredModels), discoveredModels)
            : SelectProviderModelPricing(provider, enabledModels, NormalizeProviderModelPricing(provider, upsert.ModelPricing, discoveredModels), discoveredModels);
        modelPricing = modelPricing.Select(price => price.CurrencyCode == billing.CurrencyCode ? price
            : new ProviderModelPricingRecord(price.Model, null, null) { CurrencyCode = billing.CurrencyCode }).ToArray();
        entity.ImportedPricingJson = JsonSerializer.Serialize(BuildDiscoveredProviderModelPricing(discoveredCatalog, discoveredModels), JsonOptions);
        entity.ModelPricingJson = JsonSerializer.Serialize(modelPricing, JsonOptions);
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.ProviderSettings.Add(entity);
        }

        entity.CurrencyCode = billing.CurrencyCode;
        if (entity.MonthlyMoneyCap.HasValue) billing.Locked = true;
        await db.SaveChangesAsync(cancellationToken);
        await billingTransaction.CommitAsync(cancellationToken);
        return ToContract(entity, provider);
    }

    public async Task<ProviderSettingsRecord> RefreshProviderSettingsModelsAsync(LlmProviderKind provider, CancellationToken cancellationToken)
    {
        await using var billingTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AcquireBillingLockAsync(cancellationToken);
        var billing = await db.BillingCurrencies.SingleAsync(cancellationToken);

        var entity = await db.ProviderSettings.FirstOrDefaultAsync(x => x.Provider == provider.ToString(), cancellationToken)
            ?? new ProviderSettingsEntity { Provider = provider.ToString() };

        var apiKey = ResolveProviderApiKey(provider, new ProviderSettingsUpsert(), entity);
        var discoveredCatalog = await providerModelDiscoveryService.DiscoverModelCatalogAsync(provider, apiKey, entity.BaseUrl, cancellationToken);
        await InitializeImportedCurrencyAsync(billing, discoveredCatalog, cancellationToken);
        var discoveredModels = discoveredCatalog.Select(model => model.Name).ToArray();
        entity.AvailableModelsJson = JsonSerializer.Serialize(discoveredModels, JsonOptions);
        var enabledModels = DeserializeProviderModels(provider, entity.EnabledModelsJson, discoveredModels);
        entity.EnabledModelsJson = JsonSerializer.Serialize(enabledModels, JsonOptions);
        var discoveredPricing = BuildDiscoveredProviderModelPricing(discoveredCatalog, discoveredModels).Where(price => price.CurrencyCode == billing.CurrencyCode).ToArray();
        var modelPricing = SelectProviderModelPricing(provider, enabledModels, MergeStoredProviderModelPricing(provider, entity.ModelPricingJson, discoveredPricing, discoveredModels), discoveredModels);
        modelPricing = modelPricing.Select(price => price.CurrencyCode == billing.CurrencyCode ? price
            : new ProviderModelPricingRecord(price.Model, null, null) { CurrencyCode = billing.CurrencyCode }).ToArray();
        entity.ImportedPricingJson = JsonSerializer.Serialize(BuildDiscoveredProviderModelPricing(discoveredCatalog, discoveredModels), JsonOptions);
        entity.ModelPricingJson = JsonSerializer.Serialize(modelPricing, JsonOptions);
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.ProviderSettings.Add(entity);
        }

        entity.CurrencyCode = billing.CurrencyCode;
        if (entity.MonthlyMoneyCap.HasValue) billing.Locked = true;
        await db.SaveChangesAsync(cancellationToken);
        await billingTransaction.CommitAsync(cancellationToken);
        return ToContract(entity, provider);
    }

    public async Task<bool> DeleteProviderSettingsAsync(LlmProviderKind provider, CancellationToken cancellationToken)
    {
        var entity = await db.ProviderSettings.FirstOrDefaultAsync(x => x.Provider == provider.ToString(), cancellationToken);
        if (entity is null)
        {
            return false;
        }

        db.ProviderSettings.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<WebSearchSettingsRecord> GetWebSearchSettingsAsync(CancellationToken cancellationToken)
    {
        var entity = await db.WebSearchSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == WebSearchSettingsKey, cancellationToken);
        return ToContract(entity);
    }

    public async Task<WebSearchRuntimeSettingsRecord> GetWebSearchRuntimeSettingsAsync(CancellationToken cancellationToken)
    {
        var entity = await db.WebSearchSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == WebSearchSettingsKey, cancellationToken);
        var provider = ParseWebSearchProvider(entity?.Provider);

        return new WebSearchRuntimeSettingsRecord(
            provider,
            !string.IsNullOrWhiteSpace(entity?.TavilyApiKeyCiphertext),
            NativeExternalTools.IsAvailable ? NormalizeNullable(entity?.ExternalToolName) : null,
            NormalizeWebSearchDepth(entity?.SearchDepth),
            NormalizeWebSearchMaxResults(entity?.MaxResults),
            entity?.IncludeAnswer ?? true,
            entity?.UpdatedAt);
    }

    public async Task<WebSearchRuntimeConnectionRecord> GetWebSearchRuntimeConnectionAsync(CancellationToken cancellationToken)
    {
        var entity = await db.WebSearchSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == WebSearchSettingsKey, cancellationToken);
        var tavilyApiKey = entity is null
            ? null
            : UnprotectPersistedSecret<WebSearchSettingsEntity>(nameof(WebSearchSettingsEntity.TavilyApiKeyCiphertext), entity.TavilyApiKeyCiphertext);

        return new WebSearchRuntimeConnectionRecord(
            ParseWebSearchProvider(entity?.Provider),
            NormalizeNullable(tavilyApiKey),
            NativeExternalTools.IsAvailable ? NormalizeNullable(entity?.ExternalToolName) : null,
            NormalizeWebSearchDepth(entity?.SearchDepth),
            NormalizeWebSearchMaxResults(entity?.MaxResults),
            entity?.IncludeAnswer ?? true,
            entity?.UpdatedAt);
    }

    public async Task<WebSearchSettingsRecord> UpsertWebSearchSettingsAsync(WebSearchSettingsUpsert upsert, CancellationToken cancellationToken)
    {
        var entity = await db.WebSearchSettings.FirstOrDefaultAsync(x => x.Key == WebSearchSettingsKey, cancellationToken)
            ?? new WebSearchSettingsEntity { Key = WebSearchSettingsKey };

        var provider = upsert.Provider;
        if (provider == WebSearchProviderKind.ExternalTool && !NativeExternalTools.IsAvailable)
            throw new SettingsValidationException(NativeExternalTools.Message);
        var externalToolName = NormalizeNullable(upsert.ExternalToolName);

        if (provider == WebSearchProviderKind.ExternalTool)
        {
            await EnsureWebSearchExternalToolAsync(externalToolName, cancellationToken);
        }
        else
        {
            externalToolName = null;
        }

        if (upsert.ClearTavilyApiKey || provider != WebSearchProviderKind.Tavily)
        {
            entity.TavilyApiKeyCiphertext = null;
        }
        else if (upsert.TavilyApiKey is not null)
        {
            entity.TavilyApiKeyCiphertext = ProtectPersistedSecret<WebSearchSettingsEntity>(nameof(WebSearchSettingsEntity.TavilyApiKeyCiphertext), NormalizeNullable(upsert.TavilyApiKey));
        }

        entity.Provider = provider.ToString();
        entity.ExternalToolName = externalToolName;
        entity.SearchDepth = NormalizeWebSearchDepth(upsert.SearchDepth);
        entity.MaxResults = NormalizeWebSearchMaxResults(upsert.MaxResults);
        entity.IncludeAnswer = upsert.IncludeAnswer ?? true;
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.WebSearchSettings.Add(entity);
        }

        await db.SaveChangesAsync(cancellationToken);
        return ToContract(entity);
    }

    public async Task<IReadOnlyList<TelegramChannelSettingsRecord>> ListTelegramChannelsAsync(CancellationToken cancellationToken)
    {
        var entities = await db.TelegramChannels.AsNoTracking().OrderBy(x => x.ChannelId).ToListAsync(cancellationToken);
        var result = new List<TelegramChannelSettingsRecord>(entities.Count);
        foreach (var entity in entities)
        {
            result.Add(await ToTelegramContractAsync(entity, cancellationToken));
        }

        return result;
    }

    public async Task<TelegramChannelSettingsRecord?> GetTelegramChannelAsync(string channelId, CancellationToken cancellationToken)
    {
        var normalizedChannelId = NormalizeChannelId(channelId);
        var entity = await db.TelegramChannels.AsNoTracking().FirstOrDefaultAsync(x => x.ChannelId == normalizedChannelId, cancellationToken);
        return entity is null ? null : await ToTelegramContractAsync(entity, cancellationToken);
    }

    public async Task<TelegramChannelSettingsRecord> UpsertTelegramChannelAsync(string channelId, TelegramChannelSettingsUpsert upsert, CancellationToken cancellationToken)
    {
        var normalizedChannelId = NormalizeChannelId(channelId);
        var entity = await db.TelegramChannels.FirstOrDefaultAsync(x => x.ChannelId == normalizedChannelId, cancellationToken)
            ?? new TelegramChannelSettingsEntity { ChannelId = normalizedChannelId };

        entity.DisplayName = NormalizeValue(upsert.DisplayName, nameof(upsert.DisplayName));
        entity.Enabled = upsert.Enabled;
        if (upsert.ClearBotToken)
        {
            entity.BotTokenCiphertext = null;
        }
        else if (upsert.BotToken is not null)
        {
            var normalizedBotToken = NormalizeNullable(upsert.BotToken);
            entity.BotTokenCiphertext = ProtectPersistedSecret<TelegramChannelSettingsEntity>(nameof(TelegramChannelSettingsEntity.BotTokenCiphertext), normalizedBotToken);
        }

        var normalizedAllowedUsers = await NormalizeTelegramAllowedUsersAsync(normalizedChannelId, upsert.AllowedUsers, upsert.AssignedAgentIdSpecified ? upsert.AssignedAgentId : null, upsert.AssignedAgentIdSpecified, cancellationToken);
        entity.PollingEnabled = upsert.PollingEnabled;
        entity.ParseMode = NormalizeNullable(upsert.ParseMode);
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.TelegramChannels.Add(entity);
        }

        if (upsert.AllowedUsers is not null)
        {
            var existingAllowedUsers = await db.TelegramChannelAllowedUsers
                .Where(x => x.ChannelId == normalizedChannelId)
                .ToListAsync(cancellationToken);
            db.TelegramChannelAllowedUsers.RemoveRange(existingAllowedUsers);
            foreach (var allowedUser in normalizedAllowedUsers)
            {
                db.TelegramChannelAllowedUsers.Add(new TelegramChannelAllowedUserEntity
                {
                    ChannelId = normalizedChannelId,
                    UserId = allowedUser.UserId,
                    ChatId = allowedUser.ChatId,
                    UpdatedAt = entity.UpdatedAt
                });
            }
        }

        if (upsert.AssignedAgentIdSpecified)
        {
            await ReplaceTelegramChannelAgentBindingAsync(normalizedChannelId, upsert.AssignedAgentId, entity.UpdatedAt, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
        return await ToTelegramContractAsync(entity, cancellationToken);
    }

    public async Task<bool> DeleteTelegramChannelAsync(string channelId, CancellationToken cancellationToken)
    {
        var normalizedChannelId = NormalizeChannelId(channelId);
        var entity = await db.TelegramChannels.FirstOrDefaultAsync(x => x.ChannelId == normalizedChannelId, cancellationToken);
        if (entity is null)
        {
            return false;
        }

        db.TelegramChannels.Remove(entity);
        var allowedUsers = await db.TelegramChannelAllowedUsers
            .Where(x => x.ChannelId == normalizedChannelId)
            .ToListAsync(cancellationToken);
        if (allowedUsers.Count > 0)
        {
            db.TelegramChannelAllowedUsers.RemoveRange(allowedUsers);
        }
        var bindings = await db.AgentChannelBindings
            .Where(x => x.ChannelKind == SettingsChannelKind.Telegram.ToString() && x.ChannelId == normalizedChannelId)
            .ToListAsync(cancellationToken);
        if (bindings.Count > 0)
        {
            db.AgentChannelBindings.RemoveRange(bindings);
        }

        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<AgentChannelBindingRecord>> ListAgentChannelBindingsAsync(string agentId, CancellationToken cancellationToken)
    {
        var normalizedAgentId = NormalizeAgentId(agentId);
        var entities = await db.AgentChannelBindings.AsNoTracking()
            .Where(x => x.AgentId == normalizedAgentId)
            .OrderBy(x => x.ChannelKind)
            .ToListAsync(cancellationToken);
        return entities.Select(ToContract).ToArray();
    }

    public async Task<AgentChannelBindingRecord?> GetAgentChannelBindingAsync(string agentId, SettingsChannelKind channelKind, CancellationToken cancellationToken)
    {
        var normalizedAgentId = NormalizeAgentId(agentId);
        var entity = await db.AgentChannelBindings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.AgentId == normalizedAgentId && x.ChannelKind == channelKind.ToString(), cancellationToken);
        return entity is null ? null : ToContract(entity);
    }

    public async Task<AgentChannelBindingRecord?> UpsertAgentChannelBindingAsync(string agentId, SettingsChannelKind channelKind, AgentChannelBindingUpsert upsert, CancellationToken cancellationToken)
    {
        var normalizedAgentId = NormalizeAgentId(agentId);
        if (!await db.Agents.AnyAsync(x => x.AgentId == normalizedAgentId, cancellationToken))
        {
            return null;
        }

        var normalizedChannelId = NormalizeChannelId(upsert.ChannelId);
        await EnsureChannelExistsAsync(channelKind, normalizedChannelId, cancellationToken);

        if (channelKind == SettingsChannelKind.Telegram)
        {
            var conflictingBindings = await db.AgentChannelBindings
                .Where(x => x.ChannelKind == SettingsChannelKind.Telegram.ToString()
                    && x.ChannelId == normalizedChannelId
                    && x.AgentId != normalizedAgentId)
                .ToListAsync(cancellationToken);
            if (conflictingBindings.Count > 0)
            {
                db.AgentChannelBindings.RemoveRange(conflictingBindings);
            }
        }

        var entity = await db.AgentChannelBindings.FirstOrDefaultAsync(
            x => x.AgentId == normalizedAgentId && x.ChannelKind == channelKind.ToString(), cancellationToken)
            ?? new AgentChannelBindingEntity { AgentId = normalizedAgentId, ChannelKind = channelKind.ToString() };

        entity.ChannelId = normalizedChannelId;
        entity.Enabled = upsert.Enabled;
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.AgentChannelBindings.Add(entity);
        }

        await db.SaveChangesAsync(cancellationToken);
        return ToContract(entity);
    }

    public async Task<bool> DeleteAgentChannelBindingAsync(string agentId, SettingsChannelKind channelKind, CancellationToken cancellationToken)
    {
        var normalizedAgentId = NormalizeAgentId(agentId);
        var entity = await db.AgentChannelBindings.FirstOrDefaultAsync(
            x => x.AgentId == normalizedAgentId && x.ChannelKind == channelKind.ToString(), cancellationToken);
        if (entity is null)
        {
            return false;
        }

        db.AgentChannelBindings.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<TelegramAgentRuntimeBindingRecord?> GetTelegramRuntimeBindingAsync(string agentId, CancellationToken cancellationToken)
    {
        var normalizedAgentId = NormalizeAgentId(agentId);
        var binding = await db.AgentChannelBindings.AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.AgentId == normalizedAgentId
                    && x.ChannelKind == SettingsChannelKind.Telegram.ToString()
                    && x.Enabled,
                cancellationToken);
        if (binding is null)
        {
            return null;
        }

        var channel = await db.TelegramChannels.AsNoTracking().FirstOrDefaultAsync(x => x.ChannelId == binding.ChannelId, cancellationToken);
        if (channel is null || !channel.Enabled)
        {
            return null;
        }

        var botToken = UnprotectPersistedSecret<TelegramChannelSettingsEntity>(nameof(TelegramChannelSettingsEntity.BotTokenCiphertext), channel.BotTokenCiphertext);
        if (string.IsNullOrWhiteSpace(botToken))
        {
            return null;
        }

        var allowedUsers = await GetTelegramAllowedUserRecordsAsync(channel.ChannelId, cancellationToken);

        return new TelegramAgentRuntimeBindingRecord(
            normalizedAgentId,
            channel.ChannelId,
            true,
            botToken,
            channel.PollingEnabled,
            string.IsNullOrWhiteSpace(channel.ParseMode) ? "Markdown" : channel.ParseMode.Trim(),
            binding.UpdatedAt > channel.UpdatedAt ? binding.UpdatedAt : channel.UpdatedAt,
            allowedUsers);
    }

    public async Task<TelegramChannelRuntimeRecord?> GetTelegramChannelRuntimeAsync(string channelId, CancellationToken cancellationToken)
    {
        var normalizedChannelId = NormalizeChannelId(channelId);
        var channel = await db.TelegramChannels.AsNoTracking().FirstOrDefaultAsync(x => x.ChannelId == normalizedChannelId, cancellationToken);
        if (channel is null || !channel.Enabled)
        {
            return null;
        }

        var botToken = UnprotectPersistedSecret<TelegramChannelSettingsEntity>(nameof(TelegramChannelSettingsEntity.BotTokenCiphertext), channel.BotTokenCiphertext);
        if (string.IsNullOrWhiteSpace(botToken))
        {
            return null;
        }

        var binding = await db.AgentChannelBindings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.ChannelKind == SettingsChannelKind.Telegram.ToString() && x.ChannelId == normalizedChannelId && x.Enabled, cancellationToken);
        var allowedUsers = await GetTelegramAllowedUserRecordsAsync(channel.ChannelId, cancellationToken);

        return new TelegramChannelRuntimeRecord(
            channel.ChannelId,
            true,
            botToken,
            string.IsNullOrWhiteSpace(channel.ParseMode) ? "Markdown" : channel.ParseMode.Trim(),
            channel.UpdatedAt,
            binding?.AgentId,
            allowedUsers);
    }

    public async Task<IReadOnlyList<ScheduledTelegramDeliveryTargetRecord>> ListScheduledTelegramDeliveryTargetsAsync(string ownerUserId, CancellationToken cancellationToken)
    {
        var normalizedOwnerUserId = NormalizeNullable(ownerUserId);
        if (normalizedOwnerUserId is null)
        {
            return [];
        }

        var allowedRows = await db.TelegramChannelAllowedUsers.AsNoTracking()
            .Where(x => x.UserId == normalizedOwnerUserId)
            .OrderBy(x => x.ChannelId)
            .ToListAsync(cancellationToken);

        var result = new List<ScheduledTelegramDeliveryTargetRecord>(allowedRows.Count);
        foreach (var allowedRow in allowedRows)
        {
            var runtime = await GetTelegramChannelRuntimeAsync(allowedRow.ChannelId, cancellationToken);
            if (runtime is null || allowedRow.ChatId == 0)
            {
                continue;
            }

            result.Add(new ScheduledTelegramDeliveryTargetRecord(runtime.ChannelId, allowedRow.ChatId, runtime.ParseMode, runtime.UpdatedAt));
        }

        return result;
    }

    // -- EMAIL STORE --

    public async Task<IReadOnlyList<EmailAccountSettingsRecord>> ListEmailAccountsAsync(CancellationToken cancellationToken)
    {
        var entities = await db.EmailAccounts.AsNoTracking().OrderBy(x => x.AccountId).ToListAsync(cancellationToken);
        return entities.Select(ToContract).ToArray();
    }

    public async Task<EmailAccountSettingsRecord?> GetEmailAccountAsync(string accountId, CancellationToken cancellationToken)
    {
        var normalized = NormalizeChannelId(accountId);
        var entity = await db.EmailAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.AccountId == normalized, cancellationToken);
        return entity is null ? null : ToContract(entity);
    }

    public async Task<EmailAccountSettingsRecord> UpsertEmailAccountAsync(string accountId, EmailAccountSettingsUpsert upsert, CancellationToken cancellationToken)
    {
        var normalized = NormalizeChannelId(accountId);
        var entity = await db.EmailAccounts.FirstOrDefaultAsync(x => x.AccountId == normalized, cancellationToken)
            ?? new EmailAccountSettingsEntity { AccountId = normalized };

        entity.DisplayName = NormalizeValue(upsert.DisplayName, nameof(upsert.DisplayName));
        entity.Enabled = upsert.Enabled;
        entity.ImapHost = NormalizeValue(upsert.ImapHost, nameof(upsert.ImapHost));
        if (upsert.ImapPort <= 0 || upsert.ImapPort > 65535)
        {
            throw new SettingsValidationException("imapPort must be between 1 and 65535.");
        }
        entity.ImapPort = upsert.ImapPort;
        entity.ImapUseSsl = upsert.ImapUseSsl;
        entity.ImapUsername = NormalizeValue(upsert.ImapUsername, nameof(upsert.ImapUsername));
        if (upsert.ClearImapPassword)
        {
            entity.ImapPasswordCiphertext = null;
        }
        else if (upsert.ImapPassword is not null)
        {
            var normalizedPwd = NormalizeNullable(upsert.ImapPassword);
            entity.ImapPasswordCiphertext = ProtectPersistedSecret<EmailAccountSettingsEntity>(nameof(EmailAccountSettingsEntity.ImapPasswordCiphertext), normalizedPwd);
        }
        else if (!string.IsNullOrWhiteSpace(entity.ImapPasswordCiphertext)
                 && UnprotectPersistedSecret<EmailAccountSettingsEntity>(nameof(EmailAccountSettingsEntity.ImapPasswordCiphertext), entity.ImapPasswordCiphertext) is null)
        {
            throw new SettingsValidationException(
                "The stored IMAP password can no longer be decrypted (data-protection keyring changed). " +
                "Please re-enter the IMAP password and save again.");
        }

        entity.SmtpHost = NormalizeValue(upsert.SmtpHost, nameof(upsert.SmtpHost));
        if (upsert.SmtpPort <= 0 || upsert.SmtpPort > 65535)
        {
            throw new SettingsValidationException("smtpPort must be between 1 and 65535.");
        }
        entity.SmtpPort = upsert.SmtpPort;
        var smtpSecurity = NormalizeValue(upsert.SmtpSecurity, nameof(upsert.SmtpSecurity));
        if (smtpSecurity is not ("None" or "Auto" or "SslOnConnect" or "StartTls" or "StartTlsWhenAvailable"))
        {
            throw new SettingsValidationException("smtpSecurity must be one of: None, Auto, SslOnConnect, StartTls, StartTlsWhenAvailable.");
        }
        entity.SmtpSecurity = smtpSecurity;
        entity.SmtpUsername = NormalizeValue(upsert.SmtpUsername, nameof(upsert.SmtpUsername));
        if (upsert.ClearSmtpPassword)
        {
            entity.SmtpPasswordCiphertext = null;
        }
        else if (upsert.SmtpPassword is not null)
        {
            var normalizedPwd = NormalizeNullable(upsert.SmtpPassword);
            entity.SmtpPasswordCiphertext = ProtectPersistedSecret<EmailAccountSettingsEntity>(nameof(EmailAccountSettingsEntity.SmtpPasswordCiphertext), normalizedPwd);
        }
        else if (!string.IsNullOrWhiteSpace(entity.SmtpPasswordCiphertext)
                 && UnprotectPersistedSecret<EmailAccountSettingsEntity>(nameof(EmailAccountSettingsEntity.SmtpPasswordCiphertext), entity.SmtpPasswordCiphertext) is null)
        {
            throw new SettingsValidationException(
                "The stored SMTP password can no longer be decrypted (data-protection keyring changed). " +
                "Please re-enter the SMTP password and save again.");
        }

        entity.FromAddress = NormalizeValue(upsert.FromAddress, nameof(upsert.FromAddress));
        if (upsert.OwnerUserIdSpecified)
        {
            entity.OwnerUserId = string.IsNullOrWhiteSpace(upsert.OwnerUserId) ? null : upsert.OwnerUserId.Trim();
        }
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.EmailAccounts.Add(entity);
        }

        await db.SaveChangesAsync(cancellationToken);
        return ToContract(entity);
    }

    public async Task<bool> DeleteEmailAccountAsync(string accountId, CancellationToken cancellationToken)
    {
        var normalized = NormalizeChannelId(accountId);
        var entity = await db.EmailAccounts.FirstOrDefaultAsync(x => x.AccountId == normalized, cancellationToken);
        if (entity is null)
        {
            return false;
        }

        db.EmailAccounts.Remove(entity);
        // Cascade deletes take care of EmailAccountPollingStates and EmailRoutingRules (FK cascade).
        // Also clean up the legacy per-agent extras rows that still reference this account via AgentChannelBindings.
        var bindings = await db.AgentChannelBindings
            .Where(x => x.ChannelKind == SettingsChannelKind.Email.ToString() && x.ChannelId == normalized)
            .ToListAsync(cancellationToken);
        if (bindings.Count > 0)
        {
            db.AgentChannelBindings.RemoveRange(bindings);
            var agentIds = bindings.Select(b => b.AgentId).ToList();
            var extras = await db.AgentEmailBindingExtras.Where(x => agentIds.Contains(x.AgentId)).ToListAsync(cancellationToken);
            if (extras.Count > 0)
            {
                db.AgentEmailBindingExtras.RemoveRange(extras);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    // -- EMAIL POLLING STATE --

    public async Task<EmailAccountPollingRecord?> GetEmailAccountPollingAsync(string accountId, CancellationToken cancellationToken)
    {
        var normalized = NormalizeChannelId(accountId);
        var entity = await db.EmailAccountPollingStates.AsNoTracking().FirstOrDefaultAsync(x => x.AccountId == normalized, cancellationToken);
        return entity is null ? null : ToPollingRecord(entity);
    }

    public async Task<EmailAccountPollingRecord?> UpsertEmailAccountPollingAsync(string accountId, EmailAccountPollingUpsert upsert, CancellationToken cancellationToken)
    {
        var normalized = NormalizeChannelId(accountId);
        if (!await db.EmailAccounts.AnyAsync(x => x.AccountId == normalized, cancellationToken))
        {
            return null;
        }

        var folder = NormalizeValue(upsert.Folder, nameof(upsert.Folder));
        var interval = upsert.PollingIntervalSeconds <= 0 ? 300 : Math.Clamp(upsert.PollingIntervalSeconds, 30, 86400);

        var entity = await db.EmailAccountPollingStates.FirstOrDefaultAsync(x => x.AccountId == normalized, cancellationToken)
            ?? new EmailAccountPollingStateEntity { AccountId = normalized };

        entity.Folder = folder;
        entity.PollingIntervalSeconds = interval;
        entity.Enabled = upsert.Enabled;
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.EmailAccountPollingStates.Add(entity);
        }

        await db.SaveChangesAsync(cancellationToken);
        return ToPollingRecord(entity);
    }

    public async Task AdvanceEmailAccountLastSeenUidAsync(string accountId, uint uid, CancellationToken cancellationToken)
    {
        var normalized = NormalizeChannelId(accountId);
        var entity = await db.EmailAccountPollingStates.FirstOrDefaultAsync(x => x.AccountId == normalized, cancellationToken);
        if (entity is null)
        {
            return;
        }
        if (entity.LastSeenImapUid is null || uid > entity.LastSeenImapUid)
        {
            entity.LastSeenImapUid = uid;
            entity.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    // -- EMAIL ROUTING RULES --

    public async Task<IReadOnlyList<EmailRoutingRuleRecord>> ListEmailRulesAsync(string accountId, CancellationToken cancellationToken)
    {
        var normalized = NormalizeChannelId(accountId);
        var rules = await db.EmailRoutingRules.AsNoTracking()
            .Where(x => x.AccountId == normalized)
            .OrderBy(x => x.Priority)
            .ThenBy(x => x.RuleId)
            .ToListAsync(cancellationToken);
        return rules.Select(ToRuleRecord).ToArray();
    }

    public async Task<IReadOnlyList<EmailRoutingRuleRecord>> ListEmailRulesForAgentAsync(string agentId, CancellationToken cancellationToken)
    {
        var normalized = NormalizeAgentId(agentId);
        var rules = await db.EmailRoutingRules.AsNoTracking()
            .Where(x => x.TargetAgentId == normalized)
            .OrderBy(x => x.AccountId)
            .ThenBy(x => x.Priority)
            .ToListAsync(cancellationToken);
        return rules.Select(ToRuleRecord).ToArray();
    }

    public async Task<EmailRoutingRuleRecord?> GetEmailRuleAsync(string accountId, string ruleId, CancellationToken cancellationToken)
    {
        var normalizedAccount = NormalizeChannelId(accountId);
        var rule = await db.EmailRoutingRules.AsNoTracking().FirstOrDefaultAsync(x => x.AccountId == normalizedAccount && x.RuleId == ruleId, cancellationToken);
        return rule is null ? null : ToRuleRecord(rule);
    }

    public async Task<EmailRoutingRuleRecord?> CreateEmailRuleAsync(string accountId, EmailRoutingRuleUpsert upsert, CancellationToken cancellationToken)
    {
        var normalizedAccount = NormalizeChannelId(accountId);
        if (!await db.EmailAccounts.AnyAsync(x => x.AccountId == normalizedAccount, cancellationToken))
        {
            return null;
        }
        var normalizedAgent = NormalizeAgentId(upsert.TargetAgentId);
        if (!await db.Agents.AnyAsync(x => x.AgentId == normalizedAgent, cancellationToken))
        {
            throw new SettingsValidationException($"target agent '{normalizedAgent}' does not exist.");
        }

        var entity = new EmailRoutingRuleEntity
        {
            RuleId = Guid.NewGuid().ToString("N"),
            AccountId = normalizedAccount,
            TargetAgentId = normalizedAgent,
            Priority = upsert.Priority,
            MatchFolder = NormalizeOptional(upsert.MatchFolder),
            MatchFromContains = NormalizeOptional(upsert.MatchFromContains),
            MatchToContains = NormalizeOptional(upsert.MatchToContains),
            MatchSubjectContains = NormalizeOptional(upsert.MatchSubjectContains),
            Enabled = upsert.Enabled,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.EmailRoutingRules.Add(entity);
        await db.SaveChangesAsync(cancellationToken);
        return ToRuleRecord(entity);
    }

    public async Task<EmailRoutingRuleRecord?> UpdateEmailRuleAsync(string accountId, string ruleId, EmailRoutingRuleUpsert upsert, CancellationToken cancellationToken)
    {
        var normalizedAccount = NormalizeChannelId(accountId);
        var entity = await db.EmailRoutingRules.FirstOrDefaultAsync(x => x.AccountId == normalizedAccount && x.RuleId == ruleId, cancellationToken);
        if (entity is null) return null;

        var normalizedAgent = NormalizeAgentId(upsert.TargetAgentId);
        if (!await db.Agents.AnyAsync(x => x.AgentId == normalizedAgent, cancellationToken))
        {
            throw new SettingsValidationException($"target agent '{normalizedAgent}' does not exist.");
        }

        entity.TargetAgentId = normalizedAgent;
        entity.Priority = upsert.Priority;
        entity.MatchFolder = NormalizeOptional(upsert.MatchFolder);
        entity.MatchFromContains = NormalizeOptional(upsert.MatchFromContains);
        entity.MatchToContains = NormalizeOptional(upsert.MatchToContains);
        entity.MatchSubjectContains = NormalizeOptional(upsert.MatchSubjectContains);
        entity.Enabled = upsert.Enabled;
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        await db.SaveChangesAsync(cancellationToken);
        return ToRuleRecord(entity);
    }

    public async Task<bool> DeleteEmailRuleAsync(string accountId, string ruleId, CancellationToken cancellationToken)
    {
        var normalizedAccount = NormalizeChannelId(accountId);
        var entity = await db.EmailRoutingRules.FirstOrDefaultAsync(x => x.AccountId == normalizedAccount && x.RuleId == ruleId, cancellationToken);
        if (entity is null) return false;
        db.EmailRoutingRules.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> ReorderEmailRulesAsync(string accountId, IReadOnlyList<string> orderedRuleIds, CancellationToken cancellationToken)
    {
        var normalizedAccount = NormalizeChannelId(accountId);
        var rules = await db.EmailRoutingRules.Where(x => x.AccountId == normalizedAccount).ToListAsync(cancellationToken);
        if (rules.Count == 0) return false;
        var byId = rules.ToDictionary(x => x.RuleId);
        var priority = 10;
        foreach (var id in orderedRuleIds)
        {
            if (byId.TryGetValue(id, out var rule))
            {
                rule.Priority = priority;
                rule.UpdatedAt = DateTimeOffset.UtcNow;
                priority += 10;
            }
        }
        // Any rule not mentioned keeps its old priority but is pushed to the back to preserve determinism.
        foreach (var rule in rules.Where(r => !orderedRuleIds.Contains(r.RuleId)))
        {
            rule.Priority = priority;
            rule.UpdatedAt = DateTimeOffset.UtcNow;
            priority += 10;
        }
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<AgentEmailAccountSummary>> ListAgentEmailAccountsAsync(string agentId, CancellationToken cancellationToken)
    {
        var normalized = NormalizeAgentId(agentId);
        var ruleAccountIds = await db.EmailRoutingRules.AsNoTracking()
            .Where(x => x.TargetAgentId == normalized)
            .Select(x => new { x.AccountId, x.Enabled })
            .ToListAsync(cancellationToken);
        if (ruleAccountIds.Count == 0) return Array.Empty<AgentEmailAccountSummary>();

        var accountIds = ruleAccountIds.Select(x => x.AccountId).Distinct().ToList();
        var accounts = await db.EmailAccounts.AsNoTracking().Where(x => accountIds.Contains(x.AccountId)).ToListAsync(cancellationToken);
        var pollingStates = await db.EmailAccountPollingStates.AsNoTracking().Where(x => accountIds.Contains(x.AccountId)).ToListAsync(cancellationToken);
        var pollingLookup = pollingStates.ToDictionary(x => x.AccountId, StringComparer.OrdinalIgnoreCase);

        return accounts
            .OrderBy(a => a.AccountId)
            .Select(a => new AgentEmailAccountSummary(
                a.AccountId,
                a.DisplayName,
                a.FromAddress,
                pollingLookup.TryGetValue(a.AccountId, out var p) ? p.Folder : "INBOX",
                a.Enabled,
                ruleAccountIds.Any(r => string.Equals(r.AccountId, a.AccountId, StringComparison.OrdinalIgnoreCase) && r.Enabled)))
            .ToArray();
    }

    // -- EMAIL RUNTIME (internal, decrypted) --

    public async Task<EmailAccountRuntimeRecord?> GetEmailAccountRuntimeAsync(string accountId, CancellationToken cancellationToken)
    {
        var normalized = NormalizeChannelId(accountId);
        var account = await db.EmailAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.AccountId == normalized, cancellationToken);
        if (account is null || !account.Enabled) return null;
        var imapPwd = UnprotectPersistedSecret<EmailAccountSettingsEntity>(nameof(EmailAccountSettingsEntity.ImapPasswordCiphertext), account.ImapPasswordCiphertext);
        var smtpPwd = UnprotectPersistedSecret<EmailAccountSettingsEntity>(nameof(EmailAccountSettingsEntity.SmtpPasswordCiphertext), account.SmtpPasswordCiphertext);

        var hasImapConfiguration = !string.IsNullOrWhiteSpace(account.ImapHost)
            && !string.IsNullOrWhiteSpace(account.ImapUsername)
            && !string.IsNullOrWhiteSpace(imapPwd);
        var hasSmtpConfiguration = !string.IsNullOrWhiteSpace(account.SmtpHost)
            && !string.IsNullOrWhiteSpace(account.FromAddress);
        if (!hasImapConfiguration && !hasSmtpConfiguration) return null;

        var polling = await db.EmailAccountPollingStates.AsNoTracking().FirstOrDefaultAsync(x => x.AccountId == normalized, cancellationToken);
        var rules = await db.EmailRoutingRules.AsNoTracking()
            .Where(x => x.AccountId == normalized && x.Enabled)
            .OrderBy(x => x.Priority)
            .ThenBy(x => x.RuleId)
            .ToListAsync(cancellationToken);

        var updated = account.UpdatedAt;
        if (polling is not null && polling.UpdatedAt > updated) updated = polling.UpdatedAt;

        return new EmailAccountRuntimeRecord(
            account.AccountId,
            account.Enabled,
            account.DisplayName,
            account.ImapHost,
            account.ImapPort,
            account.ImapUseSsl,
            account.ImapUsername,
            hasImapConfiguration ? imapPwd! : string.Empty,
            account.SmtpHost,
            account.SmtpPort,
            account.SmtpSecurity,
            account.SmtpUsername,
            smtpPwd ?? string.Empty,
            account.FromAddress,
            polling?.Folder ?? "INBOX",
            polling?.PollingIntervalSeconds ?? 300,
            polling?.LastSeenImapUid,
            rules.Select(ToRuleRecord).ToArray(),
            updated);
    }

    public async Task<EmailAccountRuntimeRecord?> GetEmailAccountRuntimeForAgentAsync(string agentId, string accountId, CancellationToken cancellationToken)
    {
        var normalizedAgent = NormalizeAgentId(agentId);
        var normalizedAccount = NormalizeChannelId(accountId);
        var hasEnabledRule = await db.EmailRoutingRules.AsNoTracking()
            .AnyAsync(x => x.AccountId == normalizedAccount && x.TargetAgentId == normalizedAgent && x.Enabled, cancellationToken);
        if (!hasEnabledRule) return null;
        return await GetEmailAccountRuntimeAsync(normalizedAccount, cancellationToken);
    }

    public async Task<IReadOnlyList<EmailAccountRuntimeRecord>> ListEnabledEmailAccountRuntimesAsync(CancellationToken cancellationToken)
    {
        var accounts = await db.EmailAccounts.AsNoTracking().Where(x => x.Enabled).ToListAsync(cancellationToken);
        var result = new List<EmailAccountRuntimeRecord>();
        foreach (var account in accounts)
        {
            var runtime = await GetEmailAccountRuntimeAsync(account.AccountId, cancellationToken);
            if (runtime is null || !runtime.Enabled || runtime.EnabledRules.Count == 0) continue;
            // Background polling must be explicitly enabled on the polling state.
            var polling = await db.EmailAccountPollingStates.AsNoTracking()
                .FirstOrDefaultAsync(x => x.AccountId == account.AccountId, cancellationToken);
            if (polling is null || !polling.Enabled) continue;
            result.Add(runtime);
        }
        return result;
    }

    public async Task<IReadOnlyList<ScheduledEmailDeliveryTargetRecord>> ListScheduledEmailDeliveryTargetsAsync(string ownerUserId, CancellationToken cancellationToken)
    {
        var normalizedOwnerUserId = NormalizeNullable(ownerUserId);
        if (normalizedOwnerUserId is null)
        {
            return [];
        }

        var accounts = await db.EmailAccounts.AsNoTracking()
            .Where(x => x.Enabled && x.OwnerUserId == normalizedOwnerUserId)
            .OrderBy(x => x.AccountId)
            .ToListAsync(cancellationToken);

        var result = new List<ScheduledEmailDeliveryTargetRecord>(accounts.Count);
        foreach (var account in accounts)
        {
            var runtime = await GetEmailAccountRuntimeAsync(account.AccountId, cancellationToken);
            if (runtime is null)
            {
                continue;
            }

            var toAddress = NormalizeNullable(runtime.FromAddress) ?? NormalizeNullable(runtime.SmtpUsername);
            if (toAddress is null)
            {
                continue;
            }

            result.Add(new ScheduledEmailDeliveryTargetRecord(runtime.AccountId, toAddress, runtime.UpdatedAt));
        }

        return result;
    }

    // -- Legacy binding migration --

    public async Task MigrateLegacyEmailBindingsAsync(CancellationToken cancellationToken)
    {
        // The legacy table only exists in databases upgraded from an older schema.
        // Skip silently on fresh installs where it was never created.
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }
        await using (var check = connection.CreateCommand())
        {
            // Cast to text: Npgsql cannot read a bare regclass OID via ExecuteScalar (returns null when absent).
            check.CommandText = "SELECT to_regclass('public.\"AgentEmailBindingExtras\"')::text;";
            var exists = await check.ExecuteScalarAsync(cancellationToken);
            if (exists is null or DBNull) return;
        }

        var extras = await db.AgentEmailBindingExtras.ToListAsync(cancellationToken);
        if (extras.Count == 0) return;

        // Map each legacy extras row to an account via AgentChannelBindings(ChannelKind=Email).
        var bindings = await db.AgentChannelBindings
            .Where(x => x.ChannelKind == SettingsChannelKind.Email.ToString())
            .ToListAsync(cancellationToken);
        var bindingByAgent = bindings.ToDictionary(x => x.AgentId, StringComparer.OrdinalIgnoreCase);

        foreach (var extra in extras)
        {
            if (!bindingByAgent.TryGetValue(extra.AgentId, out var binding)) continue;
            var accountId = binding.ChannelId;
            if (string.IsNullOrWhiteSpace(accountId)) continue;
            if (!await db.EmailAccounts.AnyAsync(x => x.AccountId == accountId, cancellationToken)) continue;

            // 1) Ensure per-account polling state. First writer wins; take the max UID to avoid re-delivering.
            var polling = await db.EmailAccountPollingStates.FirstOrDefaultAsync(x => x.AccountId == accountId, cancellationToken);
            if (polling is null)
            {
                polling = new EmailAccountPollingStateEntity
                {
                    AccountId = accountId,
                    Folder = string.IsNullOrWhiteSpace(extra.Folder) ? "INBOX" : extra.Folder,
                    PollingIntervalSeconds = extra.PollingIntervalSeconds > 0 ? extra.PollingIntervalSeconds : 300,
                    LastSeenImapUid = extra.LastSeenImapUid,
                    Enabled = binding.Enabled,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                db.EmailAccountPollingStates.Add(polling);
            }
            else if (extra.LastSeenImapUid is { } uid && (polling.LastSeenImapUid is null || uid > polling.LastSeenImapUid))
            {
                polling.LastSeenImapUid = uid;
                polling.UpdatedAt = DateTimeOffset.UtcNow;
            }

            // 2) Ensure a catch-all rule for this (account, agent) if none exists yet.
            var exists = await db.EmailRoutingRules.AnyAsync(
                x => x.AccountId == accountId && x.TargetAgentId == extra.AgentId, cancellationToken);
            if (!exists)
            {
                db.EmailRoutingRules.Add(new EmailRoutingRuleEntity
                {
                    RuleId = Guid.NewGuid().ToString("N"),
                    AccountId = accountId,
                    TargetAgentId = extra.AgentId,
                    Priority = 100,
                    MatchFolder = null,
                    MatchFromContains = null,
                    MatchToContains = null,
                    MatchSubjectContains = null,
                    Enabled = binding.Enabled,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
            }
        }

        // Remove legacy rows now that they have been converted.
        db.AgentEmailBindingExtras.RemoveRange(extras);
        var emailBindings = bindings.ToList();
        if (emailBindings.Count > 0)
        {
            db.AgentChannelBindings.RemoveRange(emailBindings);
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static EmailAccountPollingRecord ToPollingRecord(EmailAccountPollingStateEntity entity)
        => new(entity.AccountId, entity.Folder, entity.PollingIntervalSeconds, entity.LastSeenImapUid, entity.Enabled, entity.UpdatedAt);

    private static EmailRoutingRuleRecord ToRuleRecord(EmailRoutingRuleEntity entity)
        => new(
            entity.RuleId,
            entity.AccountId,
            entity.Priority,
            entity.MatchFolder,
            entity.MatchFromContains,
            entity.MatchToContains,
            entity.MatchSubjectContains,
            entity.TargetAgentId,
            entity.Enabled,
            entity.UpdatedAt);

    private EmailAccountSettingsRecord ToContract(EmailAccountSettingsEntity entity)
    {
        var imapPwd = UnprotectPersistedSecret<EmailAccountSettingsEntity>(nameof(EmailAccountSettingsEntity.ImapPasswordCiphertext), entity.ImapPasswordCiphertext);
        var smtpPwd = UnprotectPersistedSecret<EmailAccountSettingsEntity>(nameof(EmailAccountSettingsEntity.SmtpPasswordCiphertext), entity.SmtpPasswordCiphertext);
        return new EmailAccountSettingsRecord(
            entity.AccountId,
            entity.DisplayName,
            entity.Enabled,
            entity.ImapHost,
            entity.ImapPort,
            entity.ImapUseSsl,
            entity.ImapUsername,
            !string.IsNullOrWhiteSpace(imapPwd),
            entity.SmtpHost,
            entity.SmtpPort,
            entity.SmtpSecurity,
            entity.SmtpUsername,
            !string.IsNullOrWhiteSpace(smtpPwd),
            entity.FromAddress,
                entity.UpdatedAt,
                entity.OwnerUserId);
    }

    public async Task MigrateLegacyTelegramConfigurationAsync(CancellationToken cancellationToken)
    {
        if (!await HasLegacyAgentTelegramColumnAsync(cancellationToken))
        {
            return;
        }

        var rows = new List<LegacyTelegramRow>();
        // GetDbConnection() returns the DbContext-owned connection; it must NOT be disposed here.
        var connection = db.Database.GetDbConnection();
        {
            if (connection.State != System.Data.ConnectionState.Open)
            {
                await connection.OpenAsync(cancellationToken);
            }

            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT \"AgentId\", \"DisplayName\", \"TelegramJson\" FROM \"Agents\" WHERE \"TelegramJson\" IS NOT NULL AND TRIM(\"TelegramJson\") <> '' AND LOWER(TRIM(\"TelegramJson\")) <> 'null';";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new LegacyTelegramRow(
                    reader.GetString(0),
                    reader.IsDBNull(1) ? reader.GetString(0) : reader.GetString(1),
                    reader.GetString(2)));
            }
        }

        if (rows.Count == 0)
        {
            return;
        }

        var changed = false;
        foreach (var row in rows)
        {
            LegacyAgentTelegramConfiguration? legacy;
            try
            {
                legacy = JsonSerializer.Deserialize<LegacyAgentTelegramConfiguration>(row.TelegramJson, JsonOptions);
            }
            catch
            {
                continue;
            }

            if (!HasLegacyTelegramConfiguration(legacy))
            {
                continue;
            }

            changed |= await ImportLegacyTelegramConfigurationAsync(row.AgentId, row.DisplayName, legacy!, cancellationToken);
        }

        if (changed)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<bool> ImportLegacyTelegramConfigurationAsync(string agentId, string displayName, LegacyAgentTelegramConfiguration legacy, CancellationToken cancellationToken)
    {
        if (!HasLegacyTelegramConfiguration(legacy))
        {
            return false;
        }

        var normalizedAgentId = NormalizeAgentId(agentId);
        var hasBinding = await db.AgentChannelBindings.AnyAsync(
            x => x.AgentId == normalizedAgentId && x.ChannelKind == SettingsChannelKind.Telegram.ToString(),
            cancellationToken);
        if (hasBinding)
        {
            return false;
        }

        var channelId = BuildLegacyTelegramChannelId(normalizedAgentId);
        var channel = await db.TelegramChannels.FirstOrDefaultAsync(x => x.ChannelId == channelId, cancellationToken);
        var changed = false;
        if (channel is null)
        {
            channel = new TelegramChannelSettingsEntity
            {
                ChannelId = channelId,
                DisplayName = $"{displayName} Telegram",
                Enabled = legacy.Enabled,
                PollingEnabled = legacy.PollingEnabled,
                ParseMode = NormalizeNullable(legacy.ParseMode),
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            var normalizedBotToken = NormalizeNullable(legacy.BotToken);
            if (!string.IsNullOrWhiteSpace(normalizedBotToken))
            {
                channel.BotTokenCiphertext = ProtectPersistedSecret<TelegramChannelSettingsEntity>(nameof(TelegramChannelSettingsEntity.BotTokenCiphertext), normalizedBotToken);
            }

            db.TelegramChannels.Add(channel);
            changed = true;
        }

        var existingChatIds = await db.TelegramChannelAllowedUsers.AsNoTracking()
            .Where(x => x.ChannelId == channelId)
            .Select(x => x.ChatId)
            .ToListAsync(cancellationToken);
        var existingChatIdSet = existingChatIds.ToHashSet();
        foreach (var chatId in legacy.AllowedChatIds.Where(x => x != 0).Distinct())
        {
            if (!existingChatIdSet.Add(chatId))
            {
                continue;
            }

            db.TelegramChannelAllowedUsers.Add(new TelegramChannelAllowedUserEntity
            {
                ChannelId = channelId,
                UserId = chatId.ToString(CultureInfo.InvariantCulture),
                ChatId = chatId,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            changed = true;
        }

        db.AgentChannelBindings.Add(new AgentChannelBindingEntity
        {
            AgentId = normalizedAgentId,
            ChannelKind = SettingsChannelKind.Telegram.ToString(),
            ChannelId = channelId,
            Enabled = legacy.Enabled,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        changed = true;

        if (changed)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return changed;
    }

    public async Task<bool> DeleteAgentAsync(string agentId, CancellationToken cancellationToken)
    {
        var normalizedId = NormalizeAgentId(agentId);
        var entity = await db.Agents.FirstOrDefaultAsync(x => x.AgentId == normalizedId, cancellationToken);
        if (entity is null)
        {
            return false;
        }

        var ownedSkills = await db.Skills.Where(x => x.OwnerAgentId == normalizedId).ToListAsync(cancellationToken);
        if (ownedSkills.Count > 0)
        {
            db.Skills.RemoveRange(ownedSkills);
        }

        var restrictedTools = await FindToolsRestrictedToAgentAsync(normalizedId, cancellationToken);
        if (restrictedTools.Length > 0)
        {
            throw new SettingsValidationException($"Agent '{normalizedId}' is still referenced by tool allowed-agent restriction(s): {string.Join(", ", restrictedTools)}.");
        }

        await RemoveAgentFromDelegationAllowlistsAsync(normalizedId, cancellationToken);

        db.Agents.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);
        await RemoveSkillFromAllAgentsAsync(ownedSkills.Select(x => x.Name).ToArray(), cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<AgentDocumentRecord>> ListAgentDocumentsAsync(string agentId, CancellationToken cancellationToken)
    {
        var normalizedId = NormalizeAgentId(agentId);
        return await db.AgentDocuments
            .AsNoTracking()
            .Where(x => x.AgentId == normalizedId && x.DocumentType != AgentDocumentType.Jobs.ToString())
            .OrderBy(x => x.DocumentType)
            .Select(x => ToContract(x))
            .ToListAsync(cancellationToken);
    }

    public async Task<AgentDocumentRecord?> GetAgentDocumentAsync(string agentId, AgentDocumentType documentType, CancellationToken cancellationToken)
    {
        if (documentType == AgentDocumentType.Jobs)
        {
            return null;
        }

        var normalizedId = NormalizeAgentId(agentId);
        var entity = await db.AgentDocuments.AsNoTracking().FirstOrDefaultAsync(
            x => x.AgentId == normalizedId && x.DocumentType == documentType.ToString(), cancellationToken);
        return entity is null ? null : ToContract(entity);
    }

    public async Task<AgentDocumentRecord?> UpsertAgentDocumentAsync(string agentId, AgentDocumentType documentType, AgentDocumentUpsert upsert, CancellationToken cancellationToken)
    {
        var normalizedId = NormalizeAgentId(agentId);
        if (!await db.Agents.AnyAsync(x => x.AgentId == normalizedId, cancellationToken))
        {
            return null;
        }

        if (documentType == AgentDocumentType.Jobs)
        {
            return null;
        }

        var contentText = upsert.ContentText?.Trim() ?? string.Empty;

        var entity = await db.AgentDocuments.FirstOrDefaultAsync(
            x => x.AgentId == normalizedId && x.DocumentType == documentType.ToString(), cancellationToken);
        entity ??= new AgentDocumentEntity
        {
            AgentId = normalizedId,
            DocumentType = documentType.ToString(),
            Version = 0
        };

        entity.ContentFormat = ResolveContentFormat(documentType, upsert.ContentFormat);
        entity.ContentText = contentText;
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        entity.Version += 1;
        entity.ETag = CreateETag(entity.ContentText, entity.Version);

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.AgentDocuments.Add(entity);
        }

        await db.SaveChangesAsync(cancellationToken);
        return ToContract(entity);
    }

    public async Task<bool> DeleteAgentDocumentAsync(string agentId, AgentDocumentType documentType, CancellationToken cancellationToken)
    {
        if (documentType == AgentDocumentType.Jobs)
        {
            return false;
        }

        var normalizedId = NormalizeAgentId(agentId);
        var entity = await db.AgentDocuments.FirstOrDefaultAsync(
            x => x.AgentId == normalizedId && x.DocumentType == documentType.ToString(), cancellationToken);
        if (entity is null)
        {
            return false;
        }

        db.AgentDocuments.Remove(entity);

        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<SettingsJobRecord>> ListJobsAsync(string? agentId, string? creatorUserId, CancellationToken cancellationToken)
    {
        var query = db.Jobs.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(agentId))
        {
            query = query.Where(x => x.AgentId == NormalizeAgentId(agentId));
        }

        if (!string.IsNullOrWhiteSpace(creatorUserId))
        {
            query = query.Where(x => x.CreatorUserId == NormalizeNullable(creatorUserId));
        }

        var items = await query.OrderBy(x => x.AgentId).ThenBy(x => x.JobId).ToListAsync(cancellationToken);
        return items.Select(ToContract).ToArray();
    }

    public async Task<DeletionImpact?> GetSkillDeletionImpactAsync(
        string name,
        string? viewerUserId,
        bool includeAllReferences,
        CancellationToken cancellationToken)
    {
        var normalizedName = NormalizeValue(name, nameof(name));
        if (!await db.Skills.AsNoTracking().AnyAsync(x => x.Name == normalizedName, cancellationToken))
        {
            return null;
        }

        var agents = await db.Agents.AsNoTracking().OrderBy(x => x.DisplayName).ThenBy(x => x.AgentId).ToListAsync(cancellationToken);
        var referencingAgents = agents
            .Where(agent => DeserializeList(agent.SkillAllowlistJson).Contains(normalizedName, StringComparer.OrdinalIgnoreCase))
            .ToArray();
        var visibleAgentIds = includeAllReferences
            ? null
            : await GetVisibleAgentIdsAsync(viewerUserId, cancellationToken);
        var references = referencingAgents
            .Where(agent => visibleAgentIds is null || visibleAgentIds.Contains(agent.AgentId))
            .Select(agent => new DeletionReference(
                DeletionReferenceKinds.AgentSkillApproval,
                agent.AgentId,
                agent.DisplayName,
                Detail: "Agent skill approval"))
            .ToArray();

        return new DeletionImpact(
            DeletionResourceTypes.Skill,
            normalizedName,
            references,
            referencingAgents.Length - references.Length);
    }

    public async Task<DeletionImpact> GetJobDeletionImpactAsync(
        string agentId,
        string jobId,
        CancellationToken cancellationToken)
    {
        var normalizedAgentId = NormalizeAgentId(agentId);
        var normalizedJobId = NormalizeValue(jobId, nameof(jobId));
        return new DeletionImpact(
            DeletionResourceTypes.Job,
            $"{normalizedAgentId}:{normalizedJobId}",
            []);
    }

    public async Task<DeletionImpact> GetWorkflowDeletionImpactAsync(
        string templateId,
        string? viewerUserId,
        bool includeAllReferences,
        CancellationToken cancellationToken)
    {
        var normalizedTemplateId = NormalizeValue(templateId, nameof(templateId));
        var jobs = await db.Jobs.AsNoTracking()
            .Where(job => job.ExecutionMode == nameof(JobExecutionMode.DelegationTemplate)
                && job.DelegationTemplateId == normalizedTemplateId)
            .OrderBy(job => job.Name)
            .ThenBy(job => job.AgentId)
            .ThenBy(job => job.JobId)
            .ToListAsync(cancellationToken);
        var agentIds = jobs.Select(job => job.AgentId).Distinct().ToArray();
        var agentNames = agentIds.Length == 0
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : await db.Agents.AsNoTracking()
                .Where(agent => agentIds.Contains(agent.AgentId))
                .ToDictionaryAsync(agent => agent.AgentId, agent => agent.DisplayName, StringComparer.OrdinalIgnoreCase, cancellationToken);
        var normalizedViewerUserId = NormalizeNullable(viewerUserId);
        var visibleJobs = includeAllReferences
            ? jobs
            : jobs.Where(job => normalizedViewerUserId is not null
                && string.Equals(job.CreatorUserId, normalizedViewerUserId, StringComparison.Ordinal)).ToList();
        var references = visibleJobs.Select(job => new DeletionReference(
            DeletionReferenceKinds.ScheduledJobWorkflow,
            job.JobId,
            job.Name,
            job.AgentId,
            agentNames.GetValueOrDefault(job.AgentId, job.AgentId),
            job.Enabled ? "Active scheduled job" : "Paused scheduled job")).ToArray();

        return new DeletionImpact(
            DeletionResourceTypes.Workflow,
            normalizedTemplateId,
            references,
            jobs.Count - references.Length);
    }

    private async Task<HashSet<string>> GetVisibleAgentIdsAsync(string? viewerUserId, CancellationToken cancellationToken)
    {
        var normalizedViewerUserId = NormalizeNullable(viewerUserId);
        if (normalizedViewerUserId is null)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var agentIds = await db.UserAgentAssignments.AsNoTracking()
            .Where(assignment => assignment.UserId == normalizedViewerUserId)
            .Select(assignment => assignment.AgentId)
            .ToListAsync(cancellationToken);
        return agentIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<SettingsJobRecord?> GetJobAsync(string agentId, string jobId, CancellationToken cancellationToken)
    {
        var entity = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(
            x => x.AgentId == NormalizeAgentId(agentId) && x.JobId == NormalizeValue(jobId, nameof(jobId)), cancellationToken);
        return entity is null ? null : ToContract(entity);
    }

    public async Task<SettingsJobRecord> CreateJobAsync(SettingsJobCreate request, CancellationToken cancellationToken)
    {
        var normalizedAgentId = NormalizeAgentId(request.AgentId);
        var normalizedJobId = NormalizeValue(request.JobId, nameof(request.JobId));
        if (!await db.Agents.AnyAsync(x => x.AgentId == normalizedAgentId, cancellationToken))
        {
            throw new SettingsValidationException($"Agent '{normalizedAgentId}' was not found.");
        }

        var exists = await db.Jobs.AnyAsync(x => x.AgentId == normalizedAgentId && x.JobId == normalizedJobId, cancellationToken);
        if (exists)
        {
            throw new SettingsConflictException($"Job '{normalizedJobId}' already exists for agent '{normalizedAgentId}'.");
        }

        var normalizedExecutionMode = NormalizeJobExecutionMode(request.ExecutionMode);
        var normalizedDelegationTemplateId = NormalizeNullable(request.DelegationTemplateId);
        ValidateSettingsJob(normalizedJobId, request.Name, request.Description, request.Schedule, request.Message, request.TimeZone, normalizedExecutionMode, normalizedDelegationTemplateId);

        var entity = new JobEntity
        {
            AgentId = normalizedAgentId,
            JobId = normalizedJobId,
            Name = request.Name.Trim(),
            Description = request.Description.Trim(),
            Schedule = request.Schedule.Trim(),
            Message = normalizedExecutionMode == JobExecutionMode.Message ? request.Message.Trim() : string.Empty,
            Enabled = request.Enabled,
            TimeZone = NormalizeNullable(request.TimeZone),
            CreatorUserId = NormalizeNullable(request.CreatorUserId),
            ExecutionMode = normalizedExecutionMode.ToString(),
            DelegationTemplateId = normalizedDelegationTemplateId,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        db.Jobs.Add(entity);
        await db.SaveChangesAsync(cancellationToken);
        return ToContract(entity);
    }

    public async Task<SettingsJobRecord?> UpsertJobAsync(string agentId, string jobId, SettingsJobUpsert request, CancellationToken cancellationToken)
    {
        var normalizedAgentId = NormalizeAgentId(agentId);
        var normalizedJobId = NormalizeValue(jobId, nameof(jobId));
        if (!await db.Agents.AnyAsync(x => x.AgentId == normalizedAgentId, cancellationToken))
        {
            return null;
        }

        var normalizedExecutionMode = NormalizeJobExecutionMode(request.ExecutionMode);
        var normalizedDelegationTemplateId = NormalizeNullable(request.DelegationTemplateId);
        ValidateSettingsJob(normalizedJobId, request.Name, request.Description, request.Schedule, request.Message, request.TimeZone, normalizedExecutionMode, normalizedDelegationTemplateId);

        var entity = await db.Jobs.FirstOrDefaultAsync(x => x.AgentId == normalizedAgentId && x.JobId == normalizedJobId, cancellationToken);
        entity ??= new JobEntity { AgentId = normalizedAgentId, JobId = normalizedJobId };
        entity.Name = request.Name.Trim();
        entity.Description = request.Description.Trim();
        entity.Schedule = request.Schedule.Trim();
        entity.Message = normalizedExecutionMode == JobExecutionMode.Message ? request.Message.Trim() : string.Empty;
        entity.Enabled = request.Enabled;
        entity.TimeZone = NormalizeNullable(request.TimeZone);
        entity.ExecutionMode = normalizedExecutionMode.ToString();
        entity.DelegationTemplateId = normalizedDelegationTemplateId;
        if (string.IsNullOrWhiteSpace(entity.CreatorUserId))
        {
            entity.CreatorUserId = NormalizeNullable(request.CreatorUserId);
        }
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.Jobs.Add(entity);
        }

        await db.SaveChangesAsync(cancellationToken);
        return ToContract(entity);
    }

    public async Task<bool> DeleteJobAsync(string agentId, string jobId, CancellationToken cancellationToken)
    {
        var normalizedAgentId = NormalizeAgentId(agentId);
        var normalizedJobId = NormalizeValue(jobId, nameof(jobId));
        var entity = await db.Jobs.FirstOrDefaultAsync(x => x.AgentId == normalizedAgentId && x.JobId == normalizedJobId, cancellationToken);
        if (entity is null)
        {
            return false;
        }

        db.Jobs.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<SkillRecord>> ListSkillsAsync(string? ownerUserId, string? visibleToUserId, CancellationToken cancellationToken)
    {
        var query = db.Skills.AsNoTracking().Where(x => x.OwnerAgentId == null);
        if (!string.IsNullOrWhiteSpace(ownerUserId))
        {
            query = query.Where(x => x.OwnerUserId == NormalizeValue(ownerUserId, nameof(ownerUserId)));
        }
        if (!string.IsNullOrWhiteSpace(visibleToUserId))
        {
            var normalizedUserId = NormalizeValue(visibleToUserId, nameof(visibleToUserId));
            query = query.Where(x => x.OwnerUserId == normalizedUserId || x.Availability == nameof(SkillAvailability.Global));
        }

        var items = await query.OrderBy(x => x.Name).ToListAsync(cancellationToken);
        return items.Select(ToContract).ToArray();
    }

    public async Task<SkillRecord?> GetSkillAsync(string name, CancellationToken cancellationToken)
    {
        var entity = await db.Skills.AsNoTracking().FirstOrDefaultAsync(x => x.Name == NormalizeValue(name, nameof(name)), cancellationToken);
        if (entity?.OwnerAgentId is not null)
        {
            return null;
        }

        return entity is null ? null : ToContract(entity);
    }

    public async Task<SkillRecord> CreateSkillAsync(SkillCreate request, string? callerUserId, bool isAdmin, CancellationToken cancellationToken)
    {
        var effectiveOwnerAgentId = (string?)null;
        var effectiveOwnerUserId = isAdmin
            ? request.OwnerUserId ?? NormalizeNullable(callerUserId)
            : NormalizeRequiredCallerUserId(callerUserId);
        var normalized = await NormalizeSkillRequestAsync(
            request.Name,
            request.Description,
            request.Markdown,
            effectiveOwnerAgentId,
            effectiveOwnerUserId,
            request.ShortName,
            request.Synonyms,
            request.Availability,
            request.Editability,
            request.AgentAllowance,
            request.SkillType,
            cancellationToken);

        if (await db.Skills.AnyAsync(x => x.Name == normalized.Name, cancellationToken))
        {
            throw new SettingsConflictException($"Skill '{normalized.Name}' already exists.");
        }

        var entity = new SkillEntity
        {
            Name = normalized.Name,
            Description = normalized.Description,
            Markdown = normalized.Markdown,
            OwnerAgentId = normalized.OwnerAgentId,
            OwnerUserId = normalized.OwnerUserId,
            ShortName = normalized.ShortName,
            SynonymsJson = SerializeStringList(normalized.Synonyms),
            Availability = normalized.Availability.ToString(),
            Editability = normalized.Editability.ToString(),
            AgentAllowance = normalized.AgentAllowance.ToString(),
            SkillType = normalized.SkillType.ToString(),
            UpdatedAt = DateTimeOffset.UtcNow
        };

        db.Skills.Add(entity);
        await db.SaveChangesAsync(cancellationToken);
        return ToContract(entity);
    }

    public async Task<SkillRecord?> CreateSkillForAgentAsync(
        string agentId,
        SkillCreate request,
        string callerUserId,
        CancellationToken cancellationToken)
    {
        var normalizedAgentId = NormalizeAgentId(agentId);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await db.Agents.AnyAsync(x => x.AgentId == normalizedAgentId, cancellationToken))
        {
            return null;
        }

        var skill = await CreateSkillAsync(request, callerUserId, isAdmin: false, cancellationToken);
        if (skill.AgentAllowance == SkillAgentAllowance.AllowanceRequired)
        {
            await EnsureSkillAllowlistedAsync(normalizedAgentId, skill.Name, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return skill;
    }

    public async Task<SkillRecord?> UpsertSkillAsync(string name, SkillUpsert request, string? callerUserId, bool isAdmin, CancellationToken cancellationToken)
    {
        var existing = await db.Skills.FirstOrDefaultAsync(x => x.Name == NormalizeValue(name, nameof(name)), cancellationToken);
        var existingContract = existing is null ? null : ToContract(existing);
        EnsureCanMutateSkill(existingContract, callerUserId, isAdmin);

        var globalContentOnlyEdit = existingContract is not null
            && !isAdmin
            && existingContract.Availability == SkillAvailability.Global
            && existingContract.Editability == SkillEditability.Global
            && !string.Equals(existingContract.OwnerUserId, callerUserId, StringComparison.Ordinal);
        if (globalContentOnlyEdit)
        {
            var globalSkill = existingContract!;
            var changesPolicy = (request.OwnerUserId is not null && request.OwnerUserId != globalSkill.OwnerUserId)
                || (request.OwnerAgentId is not null && request.OwnerAgentId != globalSkill.OwnerAgentId)
                || (request.ShortName is not null && request.ShortName != globalSkill.ShortName)
                || request.Synonyms is not null
                || (request.Availability is not null && request.Availability != globalSkill.Availability)
                || (request.Editability is not null && request.Editability != globalSkill.Editability)
                || (request.AgentAllowance is not null && request.AgentAllowance != globalSkill.AgentAllowance)
                || (request.SkillType is not null && request.SkillType != globalSkill.SkillType);
            if (changesPolicy)
            {
                throw new SettingsForbiddenException($"Skill '{globalSkill.Name}' permits global content edits only; ownership, visibility, editability, and sharing policy are owner/admin operations.");
            }
        }

        var ownerAgentId = (string?)null;
        var ownerUserId = isAdmin ? request.OwnerUserId ?? existing?.OwnerUserId : existing?.OwnerUserId ?? NormalizeRequiredCallerUserId(callerUserId);
        var shortName = request.ShortName ?? existing?.ShortName;
        var synonyms = request.Synonyms ?? (existing is null ? null : DeserializeStringList(existing.SynonymsJson));
        var availability = request.Availability ?? (existing is null ? SkillAvailability.User : ParseEnumOrDefault(existing.Availability, SkillAvailability.User));
        var editability = request.Editability ?? (existing is null ? SkillEditability.User : ParseEnumOrDefault(existing.Editability, SkillEditability.User));
        var agentAllowance = request.AgentAllowance ?? (existing is null ? SkillAgentAllowance.AlwaysAllowed : ParseEnumOrDefault(existing.AgentAllowance, SkillAgentAllowance.AlwaysAllowed));
        var skillType = request.SkillType ?? (existing is null ? SkillType.AgentSkill : ParseEnumOrDefault(existing.SkillType, SkillType.AgentSkill));
        var normalized = await NormalizeSkillRequestAsync(
            name,
            request.Description,
            request.Markdown,
            ownerAgentId,
            ownerUserId,
            shortName,
            synonyms,
            availability,
            editability,
            agentAllowance,
            skillType,
            cancellationToken);

        existing ??= new SkillEntity { Name = normalized.Name };
        existing.Description = normalized.Description;
        existing.Markdown = normalized.Markdown;
        existing.OwnerAgentId = normalized.OwnerAgentId;
        existing.OwnerUserId = normalized.OwnerUserId;
        existing.ShortName = normalized.ShortName;
        existing.SynonymsJson = SerializeStringList(normalized.Synonyms);
        existing.Availability = normalized.Availability.ToString();
        existing.Editability = normalized.Editability.ToString();
        existing.AgentAllowance = normalized.AgentAllowance.ToString();
        existing.SkillType = normalized.SkillType.ToString();
        existing.UpdatedAt = DateTimeOffset.UtcNow;

        if (db.Entry(existing).State == EntityState.Detached)
        {
            db.Skills.Add(existing);
        }

        await db.SaveChangesAsync(cancellationToken);
        return ToContract(existing);
    }

    public async Task<SkillRecord?> UpsertSkillForAgentAsync(
        string agentId,
        string name,
        SkillUpsert request,
        string callerUserId,
        CancellationToken cancellationToken)
    {
        var normalizedAgentId = NormalizeAgentId(agentId);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await db.Agents.AnyAsync(x => x.AgentId == normalizedAgentId, cancellationToken))
        {
            return null;
        }

        var skill = await UpsertSkillAsync(name, request, callerUserId, isAdmin: false, cancellationToken);
        if (skill?.AgentAllowance == SkillAgentAllowance.AllowanceRequired)
        {
            await EnsureSkillAllowlistedAsync(normalizedAgentId, skill.Name, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return skill;
    }

    public async Task<bool> DeleteSkillAsync(string name, string? callerUserId, bool isAdmin, CancellationToken cancellationToken)
    {
        var normalizedName = NormalizeValue(name, nameof(name));
        var entity = await db.Skills.FirstOrDefaultAsync(x => x.Name == normalizedName, cancellationToken);
        if (entity is null)
        {
            return false;
        }

        var existing = ToContract(entity);
        if (!isAdmin && !string.Equals(existing.OwnerUserId, callerUserId, StringComparison.Ordinal))
        {
            throw new SettingsForbiddenException($"Skill '{existing.Name}' can be deleted only by its owner or an administrator.");
        }

        db.Skills.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);
        await RemoveSkillFromAllAgentsAsync([normalizedName], cancellationToken);
        return true;
    }

    public async Task<bool?> DeleteSkillForAgentAsync(
        string agentId,
        string name,
        string callerUserId,
        CancellationToken cancellationToken)
    {
        var normalizedAgentId = NormalizeAgentId(agentId);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await db.Agents.AnyAsync(x => x.AgentId == normalizedAgentId, cancellationToken))
        {
            return null;
        }

        var deleted = await DeleteSkillAsync(name, callerUserId, isAdmin: false, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return deleted;
    }

    public async Task<IReadOnlyList<ToolRecord>> ListToolsAsync(CancellationToken cancellationToken)
    {
        var merged = BuiltInToolCatalog.CreateDictionary()
            .ToDictionary(entry => entry.Key, entry => ToBuiltInContract(entry.Value), StringComparer.OrdinalIgnoreCase);

        foreach (var definition in NativeExternalTools.IsAvailable ? signedTools.Definitions : [])
        {
            var package = signedTools.ManagedPackages.FirstOrDefault(item =>
                string.Equals(item.Name, definition.Name, StringComparison.OrdinalIgnoreCase));
            merged[definition.Name] = new ToolRecord(
                definition.Name,
                definition,
                SerializeToolDefinition(definition),
                DateTimeOffset.MinValue,
                "signed-bundle",
                false,
                "external",
                package?.Revision,
                package?.SignerName,
                package?.SignerFingerprint,
                package is null || signedTools.IsExecutable(definition.Name),
                package?.InstalledAt);
        }

        foreach (var tool in await ListMcpToolRecordsAsync(cancellationToken))
            merged.TryAdd(tool.Name, tool);
        return merged.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<ToolRecord?> GetToolAsync(string name, CancellationToken cancellationToken)
    {
        var normalizedName = NormalizeValue(name, nameof(name));
        var mcpTool = (await ListMcpToolRecordsAsync(cancellationToken))
            .FirstOrDefault(x => string.Equals(x.Name, normalizedName, StringComparison.OrdinalIgnoreCase));
        if (mcpTool is not null) return mcpTool;
        if (BuiltInToolCatalog.CreateDictionary().TryGetValue(normalizedName, out var builtIn))
        {
            return ToBuiltInContract(builtIn);
        }

        if (!NativeExternalTools.IsAvailable) return null;

        var signed = signedTools.Find(normalizedName);
        var package = signedTools.ManagedPackages.FirstOrDefault(item =>
            string.Equals(item.Name, normalizedName, StringComparison.OrdinalIgnoreCase));
        return signed is null
            ? null
            : new ToolRecord(signed.Name, signed, SerializeToolDefinition(signed), DateTimeOffset.MinValue,
                "signed-bundle", false, "external", package?.Revision, package?.SignerName,
                package?.SignerFingerprint, package is null || signedTools.IsExecutable(signed.Name),
                package?.InstalledAt);
    }

    public async Task<ExternalToolRuntimeConfigRecord?> GetExternalToolRuntimeConfigAsync(string name, CancellationToken cancellationToken)
    {
        var tool = await GetToolAsync(name, cancellationToken);
        if (tool is null)
        {
            return null;
        }

        var schema = GetRequiredRuntimeConfigSchema(tool.Definition);
        var entity = await db.ExternalToolRuntimeConfigs.AsNoTracking().FirstOrDefaultAsync(x => x.ToolName == tool.Name, cancellationToken);
        var values = DeserializeStringDictionary(entity?.ValuesJson);
        var secretValues = DeserializeProtectedStringDictionary<ExternalToolRuntimeConfigEntity>(nameof(ExternalToolRuntimeConfigEntity.SecretValuesCiphertext), entity?.SecretValuesCiphertext);

        var projectedValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var secretKeys = new List<string>();
        var secretPreviews = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var field in schema)
        {
            if (field.Type == ExternalToolRuntimeConfigFieldType.Secret)
            {
                if (secretValues.TryGetValue(field.TargetEnvironmentVariable, out var secretValue) && !string.IsNullOrWhiteSpace(secretValue))
                {
                    secretKeys.Add(field.Key);
                    var preview = MaskSecret(secretValue);
                    if (!string.IsNullOrWhiteSpace(preview))
                    {
                        secretPreviews[field.Key] = preview;
                    }
                }

                continue;
            }

            if (values.TryGetValue(field.TargetEnvironmentVariable, out var value))
            {
                projectedValues[field.Key] = value;
            }
        }

        return new ExternalToolRuntimeConfigRecord(tool.Name, projectedValues, secretKeys, secretPreviews, entity?.UpdatedAt);
    }

    public async Task<ExternalToolRuntimeConfigRecord> UpsertExternalToolRuntimeConfigAsync(string name, ExternalToolRuntimeConfigUpsert upsert, CancellationToken cancellationToken)
    {
        NativeExternalTools.RequireAvailable();
        var tool = await GetToolAsync(name, cancellationToken)
            ?? throw new SettingsValidationException($"Tool '{name}' does not exist.");
        var schema = GetRequiredRuntimeConfigSchema(tool.Definition);
        var fieldsByKey = schema.ToDictionary(field => field.Key, StringComparer.OrdinalIgnoreCase);
        var entity = await db.ExternalToolRuntimeConfigs.FirstOrDefaultAsync(x => x.ToolName == tool.Name, cancellationToken)
            ?? new ExternalToolRuntimeConfigEntity { ToolName = tool.Name };

        var values = new Dictionary<string, string>(DeserializeStringDictionary(entity.ValuesJson), StringComparer.OrdinalIgnoreCase);
        var secretValues = new Dictionary<string, string>(DeserializeProtectedStringDictionary<ExternalToolRuntimeConfigEntity>(nameof(ExternalToolRuntimeConfigEntity.SecretValuesCiphertext), entity.SecretValuesCiphertext), StringComparer.OrdinalIgnoreCase);

        foreach (var entry in upsert.Values ?? new Dictionary<string, string>())
        {
            if (!fieldsByKey.TryGetValue(entry.Key, out var field))
            {
                throw new SettingsValidationException($"Unknown external tool runtime field '{entry.Key}'.");
            }

            if (field.Type == ExternalToolRuntimeConfigFieldType.Secret)
            {
                throw new SettingsValidationException($"Field '{entry.Key}' must be set through secretValues.");
            }

            var normalizedValue = NormalizeExternalToolRuntimeFieldValue(field, entry.Value, allowNull: true);
            if (normalizedValue is null)
            {
                values.Remove(field.TargetEnvironmentVariable);
            }
            else
            {
                values[field.TargetEnvironmentVariable] = normalizedValue;
            }
        }

        foreach (var secretKey in upsert.ClearSecretKeys ?? Array.Empty<string>())
        {
            if (!fieldsByKey.TryGetValue(secretKey, out var field))
            {
                throw new SettingsValidationException($"Unknown external tool secret field '{secretKey}'.");
            }

            if (field.Type != ExternalToolRuntimeConfigFieldType.Secret)
            {
                throw new SettingsValidationException($"Field '{secretKey}' is not a secret field.");
            }

            secretValues.Remove(field.TargetEnvironmentVariable);
        }

        foreach (var entry in upsert.SecretValues ?? new Dictionary<string, string>())
        {
            if (!fieldsByKey.TryGetValue(entry.Key, out var field))
            {
                throw new SettingsValidationException($"Unknown external tool secret field '{entry.Key}'.");
            }

            if (field.Type != ExternalToolRuntimeConfigFieldType.Secret)
            {
                throw new SettingsValidationException($"Field '{entry.Key}' is not a secret field.");
            }

            var normalizedValue = NormalizeExternalToolRuntimeFieldValue(field, entry.Value, allowNull: true);
            if (normalizedValue is null)
            {
                secretValues.Remove(field.TargetEnvironmentVariable);
            }
            else
            {
                secretValues[field.TargetEnvironmentVariable] = normalizedValue;
            }
        }

        foreach (var field in schema.Where(field => field.Required))
        {
            var configuredValue = field.Type == ExternalToolRuntimeConfigFieldType.Secret
                ? secretValues.GetValueOrDefault(field.TargetEnvironmentVariable)
                : values.GetValueOrDefault(field.TargetEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(configuredValue) && string.IsNullOrWhiteSpace(field.DefaultValue))
            {
                throw new SettingsValidationException($"Field '{field.Label}' is required.");
            }
        }

        entity.ValuesJson = SerializeStringDictionary(values);
        entity.SecretValuesCiphertext = ProtectStringDictionary<ExternalToolRuntimeConfigEntity>(nameof(ExternalToolRuntimeConfigEntity.SecretValuesCiphertext), secretValues);
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.ExternalToolRuntimeConfigs.Add(entity);
        }

        await db.SaveChangesAsync(cancellationToken);
        return await GetExternalToolRuntimeConfigAsync(tool.Name, cancellationToken)
            ?? throw new SettingsValidationException($"Runtime configuration for tool '{tool.Name}' could not be read after saving.");
    }

    public async Task ReconcileExternalToolRuntimeConfigAsync(
        string name, ToolDefinition? previous, ToolDefinition current, CancellationToken cancellationToken)
    {
        var entity = await db.ExternalToolRuntimeConfigs.FirstOrDefaultAsync(x => x.ToolName == name, cancellationToken);
        if (entity is null || previous is null) return;
        var retained = (previous.RuntimeConfigSchema ?? [])
            .Join(current.RuntimeConfigSchema ?? [], old => old.Key, next => next.Key,
                (old, next) => (old, next), StringComparer.OrdinalIgnoreCase)
            .Where(x => x.old.Type == x.next.Type
                && string.Equals(x.old.TargetEnvironmentVariable, x.next.TargetEnvironmentVariable, StringComparison.Ordinal))
            .Select(x => x.old.TargetEnvironmentVariable)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var values = DeserializeStringDictionary(entity.ValuesJson)
            .Where(x => retained.Contains(x.Key))
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        var secrets = DeserializeProtectedStringDictionary<ExternalToolRuntimeConfigEntity>(
                nameof(ExternalToolRuntimeConfigEntity.SecretValuesCiphertext), entity.SecretValuesCiphertext)
            .Where(x => retained.Contains(x.Key))
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        entity.ValuesJson = SerializeStringDictionary(values);
        entity.SecretValuesCiphertext = ProtectStringDictionary<ExternalToolRuntimeConfigEntity>(
            nameof(ExternalToolRuntimeConfigEntity.SecretValuesCiphertext), secrets);
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<ToolRunnerExecutionBundle?> GetToolRunnerExecutionBundleAsync(
        ToolRunnerExecutionBundleRequest request,
        CancellationToken cancellationToken)
    {
        NativeExternalTools.RequireAvailable();
        var normalizedName = NormalizeValue(request.ToolName, nameof(request.ToolName));
        var definition = signedTools.Find(normalizedName);
        if (definition is null)
        {
            return null;
        }
        if (!signedTools.IsExecutable(normalizedName))
            throw new SettingsConflictException("tool_disabled_or_signer_revoked");

        var actualDigest = ToolRunnerDefinitionDigest.Compute(definition);
        if (!string.Equals(actualDigest, request.DefinitionDigest?.Trim(), StringComparison.Ordinal))
        {
            throw new SettingsConflictException("tool_definition_changed");
        }

        // The signed definition is authoritative. Only runtime values come from
        // Settings, and their single row is read after the digest check.
        var runtimeConfig = await db.ExternalToolRuntimeConfigs.AsNoTracking()
            .FirstOrDefaultAsync(x => x.ToolName == definition.Name, cancellationToken);
        var values = DeserializeStringDictionary(runtimeConfig?.ValuesJson);
        var secretValues = DeserializeProtectedStringDictionary<ExternalToolRuntimeConfigEntity>(
            nameof(ExternalToolRuntimeConfigEntity.SecretValuesCiphertext),
            runtimeConfig?.SecretValuesCiphertext);
        var environmentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var field in definition.RuntimeConfigSchema ?? [])
        {
            var configuredValue = field.Type == ExternalToolRuntimeConfigFieldType.Secret
                ? secretValues.GetValueOrDefault(field.TargetEnvironmentVariable)
                : values.GetValueOrDefault(field.TargetEnvironmentVariable);
            var finalValue = string.IsNullOrWhiteSpace(configuredValue) ? field.DefaultValue : configuredValue;
            if (!string.IsNullOrWhiteSpace(finalValue))
            {
                environmentVariables[field.TargetEnvironmentVariable] = finalValue;
            }
        }

        return new ToolRunnerExecutionBundle(
            definition.Name,
            actualDigest,
            definition,
            environmentVariables,
            DateTimeOffset.MinValue,
            runtimeConfig?.UpdatedAt,
            signedTools.GetConstraints(normalizedName),
            signedTools.GetManagedRevision(normalizedName));
    }

    public async Task<ToolRecord> CreateToolAsync(ToolCreate request, CancellationToken cancellationToken)
    {
        throw new SettingsForbiddenException("Tool definitions are read-only and must be installed as a signed bundle.");
#pragma warning disable CS0162
        var normalizedName = NormalizeValue(request.Definition.Name, nameof(request.Definition.Name));
        var definition = NormalizeToolDefinitionReferences(request.Definition with { Name = normalizedName });
        EnsureToolDefinitionCanBePersisted(definition);
        await ValidateToolDefinitionReferencesAsync(definition, cancellationToken);
        if (await db.Tools.AnyAsync(x => x.Name == normalizedName, cancellationToken))
        {
            throw new SettingsConflictException($"Tool '{normalizedName}' already exists.");
        }

        var entity = new ToolEntity
        {
            Name = normalizedName,
            DefinitionJson = SerializeToolDefinition(definition),
            UpdatedAt = DateTimeOffset.UtcNow
        };

        db.Tools.Add(entity);
        await db.SaveChangesAsync(cancellationToken);
        return ToContract(entity);
#pragma warning restore CS0162
    }

    public async Task<ToolRecord?> UpsertToolAsync(string name, ToolUpsert request, CancellationToken cancellationToken)
    {
        throw new SettingsForbiddenException("Tool definitions are read-only and must be installed as a signed bundle.");
#pragma warning disable CS0162
        var normalizedName = NormalizeValue(name, nameof(name));
        var definition = NormalizeToolDefinitionReferences(request.Definition with { Name = normalizedName });
        EnsureToolDefinitionCanBePersisted(definition);
        await ValidateToolDefinitionReferencesAsync(definition, cancellationToken);
        var entity = await db.Tools.FirstOrDefaultAsync(x => x.Name == normalizedName, cancellationToken)
            ?? new ToolEntity { Name = normalizedName };
        entity.DefinitionJson = SerializeToolDefinition(definition);
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.Tools.Add(entity);
        }

        await db.SaveChangesAsync(cancellationToken);
        return ToContract(entity);
#pragma warning restore CS0162
    }

    public async Task<bool> DeleteToolAsync(string name, CancellationToken cancellationToken)
    {
        NativeExternalTools.RequireAvailable();
        var normalizedName = NormalizeValue(name, nameof(name));
        if (BuiltInToolCatalog.CreateDictionary().ContainsKey(normalizedName))
        {
            throw new SettingsValidationException($"Built-in tool '{normalizedName}' is read-only.");
        }

        var managed = signedTools.ManagedPackages.FirstOrDefault(x =>
            string.Equals(x.Name, normalizedName, StringComparison.OrdinalIgnoreCase));
        if (managed is not null)
        {
            var dependencies = await GetToolDependenciesAsync(normalizedName, cancellationToken);
            if (dependencies.AgentAllowlist.Count > 0 || dependencies.WebSearch)
                throw new SettingsValidationException($"Tool '{normalizedName}' still has agent or web search dependencies.");
            if (packageManager is null) throw new SettingsValidationException("Tool package management is unavailable.");
            await packageManager.SetEnabledAsync(normalizedName, false, managed.Revision, cancellationToken);
            var runtime = await db.ExternalToolRuntimeConfigs.FirstOrDefaultAsync(x => x.ToolName == normalizedName, cancellationToken);
            if (runtime is not null) db.ExternalToolRuntimeConfigs.Remove(runtime);
            await db.SaveChangesAsync(cancellationToken);
            await packageManager.DeleteAsync(normalizedName, cancellationToken);
            return true;
        }
        var entity = await db.Tools.FirstOrDefaultAsync(x => x.Name == normalizedName, cancellationToken);
        if (entity is null)
        {
            return false;
        }

        var referencingAgents = await FindAgentsAndPatternsReferencingToolAsync(normalizedName, cancellationToken);
        if (referencingAgents.Count > 0)
        {
            var detail = string.Join("; ", referencingAgents
                .Select(reference => ToolAllowlistPattern.IsPattern(reference.Entry)
                    ? $"{reference.AgentId} (pattern '{reference.Entry}')"
                    : $"{reference.AgentId}"));
            throw new SettingsValidationException($"Tool '{normalizedName}' is still allowlisted by agent(s): {detail}.");
        }

        db.Tools.Remove(entity);
        var runtimeConfig = await db.ExternalToolRuntimeConfigs.FirstOrDefaultAsync(x => x.ToolName == normalizedName, cancellationToken);
        if (runtimeConfig is not null)
        {
            db.ExternalToolRuntimeConfigs.Remove(runtimeConfig);
        }
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<ToolDependencies> GetToolDependenciesAsync(string name, CancellationToken cancellationToken)
    {
        var references = await FindAgentsAndPatternsReferencingToolAsync(name, cancellationToken);
        var search = await GetWebSearchSettingsAsync(cancellationToken);
        return new ToolDependencies(references.Select(x => new ToolDependencyAgent(x.AgentId, x.Entry)).ToArray(),
            string.Equals(search.Provider.ToString(), "ExternalTool", StringComparison.OrdinalIgnoreCase)
            && string.Equals(search.ExternalToolName, name, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IReadOnlyList<ToolRecord>> ListPersistedToolsAsync(CancellationToken cancellationToken)
    {
        var items = await db.Tools.AsNoTracking().OrderBy(x => x.Name).ToListAsync(cancellationToken);
        return items.Select(ToContract).ToArray();
    }

    public async Task<IReadOnlyList<McpServerRecord>> ListMcpServersAsync(CancellationToken cancellationToken)
    {
        var items = await db.McpServers.AsNoTracking().OrderBy(x => x.ServerId).ToListAsync(cancellationToken);
        return items.Select(ToContract).ToArray();
    }

    public async Task<ToolRecord[]> ResolveAllowedToolsAsync(IReadOnlyList<string> toolAllowlist, CancellationToken cancellationToken)
    {
        if (toolAllowlist.Count == 0)
        {
            return [];
        }

        var allTools = await ListToolsAsync(cancellationToken);
        var expanded = ToolAllowlistPattern.Expand(toolAllowlist, allTools.Select(tool => tool.Name));
        if (expanded.Count == 0)
        {
            return [];
        }

        return allTools
            .Where(tool => expanded.Contains(tool.Name, StringComparer.OrdinalIgnoreCase))
            .OrderBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<McpServerRecord?> GetMcpServerAsync(string serverId, CancellationToken cancellationToken)
    {
        var normalizedServerId = NormalizeMcpServerId(serverId);
        var entity = await db.McpServers.AsNoTracking().FirstOrDefaultAsync(x => x.ServerId == normalizedServerId, cancellationToken);
        return entity is null ? null : ToContract(entity);
    }

    public async Task<McpServerRecord> UpsertMcpServerAsync(string serverId, McpServerUpsert upsert, CancellationToken cancellationToken)
    {
        var normalizedServerId = NormalizeMcpServerId(serverId);
        var normalizedTransport = NormalizeMcpTransport(upsert.Transport);
        var entity = await db.McpServers.FirstOrDefaultAsync(x => x.ServerId == normalizedServerId, cancellationToken)
            ?? new McpServerEntity { ServerId = normalizedServerId };

        var newUrl = normalizedTransport == "stdio" ? null : NormalizeMcpUrl(upsert.Url);
        if (entity.Transport != normalizedTransport || entity.Url != newUrl)
            entity.ToolsJson = "[]";

        entity.DisplayName = NormalizeValue(upsert.DisplayName, nameof(upsert.DisplayName));
        entity.Description = NormalizeNullable(upsert.Description) ?? string.Empty;
        var values = new Dictionary<string, string>(
            NormalizeEnvironmentVariables(upsert.Values),
            StringComparer.OrdinalIgnoreCase);
        var secretValues = new Dictionary<string, string>(
            DeserializeProtectedStringDictionary<McpServerEntity>(
                nameof(McpServerEntity.SecretValuesCiphertext),
                entity.SecretValuesCiphertext),
            StringComparer.OrdinalIgnoreCase);
        foreach (var key in upsert.ClearSecretKeys ?? [])
        {
            secretValues.Remove(key.Trim());
        }
        foreach (var pair in NormalizeEnvironmentVariables(upsert.SecretValues))
        {
            if (values.ContainsKey(pair.Key))
            {
                throw new SettingsValidationException($"MCP key '{pair.Key}' cannot be both public and secret.");
            }
            secretValues[pair.Key] = pair.Value;
        }
        if (secretValues.Keys.Any(values.ContainsKey))
        {
            throw new SettingsValidationException("MCP public and secret keys must be disjoint.");
        }

        entity.Enabled = upsert.Enabled;
        entity.Transport = normalizedTransport;
        entity.Command = normalizedTransport == "stdio"
            ? NormalizeValue(upsert.Command, nameof(upsert.Command))
            : null;
        entity.Url = normalizedTransport == "stdio"
            ? null
            : NormalizeMcpUrl(upsert.Url);
        entity.ArgumentsJson = SerializeStringList(normalizedTransport == "stdio" ? upsert.Arguments : []);
        entity.EnvironmentVariablesJson = SerializeStringDictionary(values);
        entity.SecretValuesCiphertext = ProtectStringDictionary<McpServerEntity>(
            nameof(McpServerEntity.SecretValuesCiphertext),
            secretValues);
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        if (db.Entry(entity).State == EntityState.Detached)
        {
            db.McpServers.Add(entity);
        }

        await SaveMcpChangesAsync(cancellationToken);
        return ToContract(entity);
    }

    public async Task<int> QuarantineLegacyMcpConfigurationAsync(CancellationToken cancellationToken)
    {
        var entities = await db.McpServers.ToListAsync(cancellationToken);
        var changed = 0;
        foreach (var entity in entities)
        {
            var legacyValues = DeserializeStringDictionary(entity.EnvironmentVariablesJson);
            if (legacyValues.Count == 0 || entity.LegacyConfigurationQuarantineCiphertext is not null)
            {
                continue;
            }
            entity.LegacyConfigurationQuarantineCiphertext = ProtectPersistedSecret<McpServerEntity>(nameof(McpServerEntity.LegacyConfigurationQuarantineCiphertext),
                entity.EnvironmentVariablesJson,
                $"{nameof(McpServerEntity)}.{nameof(McpServerEntity.LegacyConfigurationQuarantineCiphertext)}");
            entity.EnvironmentVariablesJson = "{}";
            entity.SecretValuesCiphertext = null;
            entity.Enabled = false;
            entity.UpdatedAt = DateTimeOffset.UtcNow;
            changed++;
        }
        if (changed > 0) await db.SaveChangesAsync(cancellationToken);
        return changed;
    }

    public async Task<bool> DeleteMcpServerAsync(string serverId, CancellationToken cancellationToken)
    {
        var normalizedServerId = NormalizeMcpServerId(serverId);
        var entity = await db.McpServers.FirstOrDefaultAsync(x => x.ServerId == normalizedServerId, cancellationToken);
        if (entity is null)
        {
            return false;
        }

        db.McpServers.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<int> DeleteBuiltInToolRecordsAsync(CancellationToken cancellationToken)
    {
        var builtInNames = BuiltInToolCatalog.All.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entities = await db.Tools.Where(x => builtInNames.Contains(x.Name)).ToListAsync(cancellationToken);
        if (entities.Count == 0)
        {
            return 0;
        }

        db.Tools.RemoveRange(entities);
        await db.SaveChangesAsync(cancellationToken);
        return entities.Count;
    }

    public async Task<AgentRuntimeSettingsDocument?> GetRuntimeAsync(string agentId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var agent = await GetAgentAsync(agentId, cancellationToken);
        if (agent is null)
        {
            return null;
        }

        var workspace = await GetWorkspaceAgentSettingsAsync(cancellationToken);
        var markdown = await GetAgentDocumentAsync(agentId, AgentDocumentType.Markdown, cancellationToken);

        var jobs = await ListJobsAsync(agentId, creatorUserId: null, cancellationToken);
        var skillApprovals = agent.SkillAllowlist ?? [];
        var allowedSkills = await db.Skills.AsNoTracking()
            .Where(x => x.Availability == nameof(SkillAvailability.Global)
                && (x.AgentAllowance == nameof(SkillAgentAllowance.AlwaysAllowed) || skillApprovals.Contains(x.Name)))
            .OrderBy(x => x.Name)
            .Select(x => ToContract(x))
            .ToListAsync(cancellationToken);
        var allowedTools = agent.ToolAllowlist?.Count > 0
            ? await ResolveAllowedToolsAsync(agent.ToolAllowlist, cancellationToken)
            : [];

        var delegationTargetIds = (agent.DelegationAllowlist ?? [])
            .Where(targetAgentId => !string.IsNullOrWhiteSpace(targetAgentId))
            .Select(targetAgentId => targetAgentId.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var delegationTargetRows = delegationTargetIds.Length == 0
            ? []
            : await db.Agents.AsNoTracking()
                .Where(x => delegationTargetIds.Contains(x.AgentId))
                .Select(x => new DelegationTargetSummary(x.AgentId, x.DisplayName, x.Description))
                .ToListAsync(cancellationToken);
        var delegationTargetsById = delegationTargetRows
            .ToDictionary(x => x.AgentId, StringComparer.OrdinalIgnoreCase);
        var delegationTargets = delegationTargetIds
            .Where(delegationTargetsById.ContainsKey)
            .Select(targetAgentId => delegationTargetsById[targetAgentId])
            .ToArray();

        var runtime = new AgentRuntimeSettingsDocument(
            agent,
            workspace,
            markdown,
            jobs,
            allowedSkills,
            allowedTools)
        {
            DelegationTargets = delegationTargets
        };

        await transaction.CommitAsync(cancellationToken);
        return runtime;
    }

    public async Task<int> ReplaceJobsAsync(string agentId, IReadOnlyList<AgentJobDocumentEntry> jobs, bool preserveExistingCreatorUserIds, CancellationToken cancellationToken)
    {
        ValidateJobDocument(agentId, jobs);

        var existing = await db.Jobs.Where(x => x.AgentId == agentId).ToListAsync(cancellationToken);
        var existingCreators = existing
            .Where(x => !string.IsNullOrWhiteSpace(x.CreatorUserId))
            .ToDictionary(x => x.JobId, x => x.CreatorUserId, StringComparer.OrdinalIgnoreCase);
        if (existing.Count > 0)
        {
            db.Jobs.RemoveRange(existing);
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var job in jobs)
        {
            db.Jobs.Add(new JobEntity
            {
                AgentId = agentId,
                JobId = job.JobId,
                Name = job.Name,
                Description = job.Description,
                Schedule = job.Schedule,
                Message = job.Message,
                Enabled = job.Enabled,
                TimeZone = NormalizeNullable(job.TimeZone),
                CreatorUserId = NormalizeNullable(job.CreatorUserId)
                    ?? (preserveExistingCreatorUserIds && existingCreators.TryGetValue(job.JobId, out var creatorUserId) ? creatorUserId : null),
                ExecutionMode = NormalizeJobExecutionMode(job.ExecutionMode).ToString(),
                DelegationTemplateId = NormalizeNullable(job.DelegationTemplateId),
                UpdatedAt = now
            });
        }

        var jobsDocument = await db.AgentDocuments.FirstOrDefaultAsync(
            x => x.AgentId == agentId && x.DocumentType == AgentDocumentType.Jobs.ToString(), cancellationToken);
        if (jobsDocument is not null)
        {
            db.AgentDocuments.Remove(jobsDocument);
        }

        await db.SaveChangesAsync(cancellationToken);

        return jobs.Count;
    }

    private async Task EnsureSkillAllowlistedAsync(string agentId, string skillName, CancellationToken cancellationToken)
    {
        var agent = await db.Agents.FirstOrDefaultAsync(x => x.AgentId == agentId, cancellationToken);
        if (agent is null)
        {
            throw new SettingsValidationException($"Agent '{agentId}' does not exist.");
        }

        var existing = DeserializeList(agent.SkillAllowlistJson);
        if (existing.Contains(skillName, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var updated = existing.Append(skillName).ToArray();
        agent.SkillAllowlistJson = SerializeList(updated);
        agent.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task RemoveSkillFromAllAgentsAsync(IReadOnlyCollection<string> skillNames, CancellationToken cancellationToken)
    {
        if (skillNames.Count == 0)
        {
            return;
        }

        var normalized = skillNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var agents = await db.Agents.ToListAsync(cancellationToken);
        var changed = false;
        foreach (var agent in agents)
        {
            var existing = DeserializeList(agent.SkillAllowlistJson);
            var updated = existing.Where(x => !normalized.Contains(x)).ToArray();
            if (updated.Length == existing.Count)
            {
                continue;
            }

            agent.SkillAllowlistJson = SerializeList(updated);
            agent.UpdatedAt = DateTimeOffset.UtcNow;
            changed = true;
        }

        if (changed)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private static void ValidateJobDocument(string agentId, IReadOnlyList<AgentJobDocumentEntry> jobs)
    {
        var rendered = JobDocumentParser.RenderJobsDocument(jobs);
        if (!JobDocumentParser.TryParseStructuredJobsDocument(agentId, rendered, out _, out var issues))
        {
            throw new SettingsValidationException(string.Join(' ', issues.Select(x => x.Message)));
        }
    }

    private static void ValidateSettingsJob(
        string jobId,
        string name,
        string description,
        string schedule,
        string message,
        string? timeZone,
        JobExecutionMode executionMode,
        string? delegationTemplateId)
    {
        if (string.IsNullOrWhiteSpace(jobId)
            || string.IsNullOrWhiteSpace(name)
            || string.IsNullOrWhiteSpace(description)
            || string.IsNullOrWhiteSpace(schedule))
        {
            throw new SettingsValidationException("Job ID, name, description, and schedule are required.");
        }

        if (executionMode == JobExecutionMode.Message && string.IsNullOrWhiteSpace(message))
        {
            throw new SettingsValidationException("Message jobs require a message.");
        }

        if (executionMode == JobExecutionMode.DelegationTemplate && string.IsNullOrWhiteSpace(delegationTemplateId))
        {
            throw new SettingsValidationException("Delegated jobs require a workflow template.");
        }

        try
        {
            CronExpression.Parse(schedule.Trim(), CronFormat.Standard);
        }
        catch (Exception ex)
        {
            throw new SettingsValidationException($"Job '{jobId}' has an invalid cron schedule '{schedule}': {ex.Message}");
        }

        try
        {
            JobScheduleTimeZone.Resolve(timeZone?.Trim());
        }
        catch (ArgumentException ex)
        {
            throw new SettingsValidationException($"Job '{jobId}' has an invalid time zone '{timeZone}': {ex.Message}");
        }
    }

    private static JobExecutionMode NormalizeJobExecutionMode(JobExecutionMode executionMode)
    {
        return Enum.IsDefined(executionMode) ? executionMode : JobExecutionMode.Message;
    }

    private async Task<AgentConfigurationUpsert> ValidateAgentReferencesAsync(string agentId, AgentConfigurationUpsert upsert, CancellationToken cancellationToken)
    {
        var toolAllowlist = NormalizeReferenceList(upsert.ToolAllowlist);
        var skillAllowlist = NormalizeReferenceList(upsert.SkillAllowlist);

        var resolvedToolAllowlist = await EnsureToolsExistAsync(toolAllowlist, cancellationToken);
        // Preserve dormant references on existing agents without making them executable.
        var existing = await db.Agents.AsNoTracking().FirstOrDefaultAsync(x => x.AgentId == agentId, cancellationToken);
        if (!NativeExternalTools.IsAvailable && existing is not null)
        {
            var currentNames = (await ListToolsAsync(cancellationToken)).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var dormant = DeserializeList(existing.ToolAllowlistJson)
                .Where(name => !ToolAllowlistPattern.IsPattern(name) && !currentNames.Contains(name));
            resolvedToolAllowlist = resolvedToolAllowlist.Concat(dormant).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        var resolvedSkillAllowlist = await EnsureSkillsExistAsync(skillAllowlist, cancellationToken);
        await EnsureAllowedRiskLevelCoversAllowlistAsync(resolvedToolAllowlist, upsert.AllowedToolRiskLevels, cancellationToken);
        var delegationAllowlist = NormalizeReferenceList(upsert.DelegationAllowlist);
        await EnsureDelegationTargetsExistAsync(agentId, delegationAllowlist, cancellationToken);
        EnsureDelegationToolDependencies(delegationAllowlist, resolvedToolAllowlist);
        ValidateRiskLevels(upsert.AllowedToolRiskLevels, nameof(upsert.AllowedToolRiskLevels));

        if (resolvedToolAllowlist.SequenceEqual(toolAllowlist, StringComparer.OrdinalIgnoreCase)
            && resolvedSkillAllowlist.Count == skillAllowlist.Count)
        {
            return upsert;
        }

        return upsert with
        {
            ToolAllowlist = resolvedToolAllowlist,
            SkillAllowlist = resolvedSkillAllowlist
        };
    }

    private static readonly IReadOnlyList<string> RequiredDelegationTools = new[]
    {
        "agent_delegate",
        "agent_delegation_status",
        "agent_delegation_plan",
        "agent_delegation_plan_append",
        "agent_delegation_plan_status",
    };

    private static void EnsureDelegationToolDependencies(IReadOnlyList<string>? delegationAllowlist, IReadOnlyList<string> toolNames)
    {
        if (delegationAllowlist is null || delegationAllowlist.Count == 0)
        {
            return;
        }

        var missing = RequiredDelegationTools
            .Where(tool => !ToolAllowlistPattern.Matches(tool, toolNames))
            .ToArray();

        if (missing.Length == 0)
        {
            return;
        }

        throw new SettingsValidationException(
            "Agents with delegation allowlist entries must include all agent delegation tools in toolAllowlist "
            + "(directly or via a wildcard pattern such as 'agent_*' or '*') so Route can expose the delegation surface. "
            + $"Missing: {string.Join(", ", missing)}.");
    }

    private async Task<IReadOnlyList<string>> EnsureToolsExistAsync(IReadOnlyList<string> toolNames, CancellationToken cancellationToken)
    {
        if (toolNames.Count == 0)
        {
            return toolNames;
        }

        var builtIns = BuiltInToolCatalog.CreateDictionary();
        var persisted = await db.Tools
            .AsNoTracking()
            .Where(x => toolNames.Contains(x.Name))
            .Select(x => x.Name)
            .ToListAsync(cancellationToken);
        var known = persisted.ToHashSet(StringComparer.OrdinalIgnoreCase);
        known.UnionWith(builtIns.Keys);
        // Signed packages have no legacy Tools row; verify their catalog before retaining grants.
        known.UnionWith(signedTools.Definitions.Select(tool => tool.Name));
        known.UnionWith((await ListMcpToolRecordsAsync(cancellationToken)).Select(x => x.Name));

        var result = new List<string>(toolNames.Count);
        foreach (var name in toolNames)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var trimmed = name.Trim();
            if (ToolAllowlistPattern.IsPattern(trimmed))
            {
                if (!ToolAllowlistPattern.IsValidPattern(trimmed, out var error))
                {
                    throw new SettingsValidationException($"Tool allowlist pattern '{trimmed}' is invalid: {error}");
                }

                result.Add(trimmed);
                continue;
            }

            if (known.Contains(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result.ToArray();
    }

    private async Task<IReadOnlyList<string>> EnsureSkillsExistAsync(IReadOnlyList<string> skillNames, CancellationToken cancellationToken)
    {
        if (skillNames.Count == 0)
        {
            return skillNames;
        }

        var known = await db.Skills
            .AsNoTracking()
            .Where(x => skillNames.Contains(x.Name))
            .Select(x => x.Name)
            .ToListAsync(cancellationToken);
        var knownSet = known.ToHashSet(StringComparer.OrdinalIgnoreCase);

        return skillNames.Where(name => knownSet.Contains(name)).ToArray();
    }

    private async Task EnsureDelegationTargetsExistAsync(string sourceAgentId, IReadOnlyList<string>? delegationAllowlist, CancellationToken cancellationToken)
    {
        var targets = NormalizeReferenceList(delegationAllowlist)
            .Select(NormalizeAgentId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (targets.Length == 0)
        {
            return;
        }

        var selfReferences = targets.Where(target => string.Equals(target, sourceAgentId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (selfReferences.Length > 0)
        {
            throw new SettingsValidationException($"Agent '{sourceAgentId}' cannot delegate to itself.");
        }

        var known = await db.Agents
            .AsNoTracking()
            .Where(x => targets.Contains(x.AgentId))
            .Select(x => x.AgentId)
            .ToListAsync(cancellationToken);
        var knownSet = known.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = targets.Where(target => !knownSet.Contains(target)).ToArray();
        if (missing.Length > 0)
        {
            throw new SettingsValidationException($"Unknown delegation target agent(s): {string.Join(", ", missing)}.");
        }
    }

    private async Task ValidateToolDefinitionReferencesAsync(ToolDefinition definition, CancellationToken cancellationToken)
    {
        _ = NormalizeRiskLevel(definition.RiskLevel, nameof(definition.RiskLevel));

        var allowedAgents = NormalizeReferenceList(definition.AllowedAgents)
            .Select(NormalizeAgentId)
            .ToArray();
        if (allowedAgents.Length == 0)
        {
            return;
        }

        var known = await db.Agents
            .AsNoTracking()
            .Where(x => allowedAgents.Contains(x.AgentId))
            .Select(x => x.AgentId)
            .ToListAsync(cancellationToken);
        var knownSet = known.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = allowedAgents.Where(agentId => !knownSet.Contains(agentId)).ToArray();
        if (missing.Length > 0)
        {
            throw new SettingsValidationException($"Tool '{definition.Name}' references unknown allowed agent(s): {string.Join(", ", missing)}.");
        }
    }

    private async Task<string[]> FindAgentsReferencingToolAsync(string toolName, CancellationToken cancellationToken)
    {
        var agents = await db.Agents.AsNoTracking().ToListAsync(cancellationToken);
        return agents
            .Where(agent => DeserializeList(agent.ToolAllowlistJson).Contains(toolName, StringComparer.OrdinalIgnoreCase))
            .Select(agent => agent.AgentId)
            .OrderBy(agentId => agentId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task<IReadOnlyList<ToolAllowlistReference>> FindAgentsAndPatternsReferencingToolAsync(string toolName, CancellationToken cancellationToken)
    {
        var agents = await db.Agents.AsNoTracking().ToListAsync(cancellationToken);
        var references = new List<ToolAllowlistReference>();
        foreach (var agent in agents)
        {
            var entries = DeserializeList(agent.ToolAllowlistJson);
            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry))
                {
                    continue;
                }

                var trimmed = entry.Trim();
                if (!ToolAllowlistPattern.Matches(toolName, trimmed))
                {
                    continue;
                }

                references.Add(new ToolAllowlistReference(agent.AgentId, trimmed));
            }
        }

        return references
            .OrderBy(reference => reference.AgentId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(reference => reference.Entry, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public readonly record struct ToolAllowlistReference(string AgentId, string Entry);

    private async Task<string[]> FindToolsRestrictedToAgentAsync(string agentId, CancellationToken cancellationToken)
    {
        var tools = await db.Tools.AsNoTracking().ToListAsync(cancellationToken);
        return tools
            .Select(tool => JsonSerializer.Deserialize<ToolDefinition>(tool.DefinitionJson, JsonOptions)
                ?? throw new SettingsValidationException($"Stored tool '{tool.Name}' is invalid."))
            .Where(tool => NormalizeReferenceList(tool.AllowedAgents)
                .Select(NormalizeAgentId)
                .Contains(agentId, StringComparer.OrdinalIgnoreCase))
            .Select(tool => tool.Name)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task EnsureUniqueAgentDisplayNameAsync(string displayName, IEnumerable<string?> excludedAgentIds, CancellationToken cancellationToken)
    {
        var normalizedDisplayName = displayName.Trim();
        if (string.IsNullOrWhiteSpace(normalizedDisplayName))
        {
            return;
        }

        var excluded = excludedAgentIds
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => NormalizeAgentId(value!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var duplicateExists = await db.Agents
            .AsNoTracking()
            .Where(agent => !excluded.Contains(agent.AgentId))
            .AnyAsync(agent => agent.DisplayName.Trim().ToLower() == normalizedDisplayName.ToLower(), cancellationToken);

        if (duplicateExists)
        {
            throw new SettingsConflictException($"Agent name '{normalizedDisplayName}' already exists.");
        }
    }

    private async Task ReassignAgentReferencesAsync(string previousAgentId, string nextAgentId, DateTimeOffset updatedAt, CancellationToken cancellationToken)
    {
        var avatars = await db.AgentAvatars.Where(entry => entry.AgentId == previousAgentId).ToListAsync(cancellationToken);
        foreach (var avatar in avatars)
        {
            avatar.AgentId = nextAgentId;
            avatar.UpdatedAt = updatedAt;
        }

        var documents = await db.AgentDocuments.Where(entry => entry.AgentId == previousAgentId).ToListAsync(cancellationToken);
        foreach (var document in documents)
        {
            document.AgentId = nextAgentId;
            document.UpdatedAt = updatedAt;
        }

        var channelBindings = await db.AgentChannelBindings.Where(entry => entry.AgentId == previousAgentId).ToListAsync(cancellationToken);
        foreach (var binding in channelBindings)
        {
            binding.AgentId = nextAgentId;
            binding.UpdatedAt = updatedAt;
        }

        var emailBindingExtras = await db.AgentEmailBindingExtras.Where(entry => entry.AgentId == previousAgentId).ToListAsync(cancellationToken);
        foreach (var extras in emailBindingExtras)
        {
            extras.AgentId = nextAgentId;
        }

        var jobs = await db.Jobs.Where(entry => entry.AgentId == previousAgentId).ToListAsync(cancellationToken);
        foreach (var job in jobs)
        {
            job.AgentId = nextAgentId;
            job.UpdatedAt = updatedAt;
        }

        var userAssignments = await db.UserAgentAssignments.Where(entry => entry.AgentId == previousAgentId).ToListAsync(cancellationToken);
        foreach (var assignment in userAssignments)
        {
            assignment.AgentId = nextAgentId;
            assignment.UpdatedAt = updatedAt;
        }

        var userMemoryDocuments = await db.UserAgentMemoryDocuments.Where(entry => entry.AgentId == previousAgentId).ToListAsync(cancellationToken);
        foreach (var memory in userMemoryDocuments)
        {
            memory.AgentId = nextAgentId;
            memory.UpdatedAt = updatedAt;
        }

        var ownedSkills = await db.Skills.Where(entry => entry.OwnerAgentId == previousAgentId).ToListAsync(cancellationToken);
        foreach (var skill in ownedSkills)
        {
            skill.OwnerAgentId = nextAgentId;
            skill.UpdatedAt = updatedAt;
        }

        var emailRoutingRules = await db.EmailRoutingRules.Where(entry => entry.TargetAgentId == previousAgentId).ToListAsync(cancellationToken);
        foreach (var rule in emailRoutingRules)
        {
            rule.TargetAgentId = nextAgentId;
            rule.UpdatedAt = updatedAt;
        }

        var delegationRefs = await db.Agents.Where(agent => agent.AgentId != previousAgentId).ToListAsync(cancellationToken);
        foreach (var agent in delegationRefs)
        {
            var current = DeserializeList(agent.DelegationAllowlistJson);
            if (!current.Contains(previousAgentId, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            agent.DelegationAllowlistJson = SerializeList(current.Select(target => string.Equals(target, previousAgentId, StringComparison.OrdinalIgnoreCase) ? nextAgentId : target));
            agent.UpdatedAt = updatedAt;
        }

        var tools = await db.Tools.ToListAsync(cancellationToken);
        foreach (var tool in tools)
        {
            var definition = JsonSerializer.Deserialize<ToolDefinition>(tool.DefinitionJson, JsonOptions)
                ?? throw new SettingsValidationException($"Stored tool '{tool.Name}' is invalid.");
            var allowedAgents = NormalizeReferenceList(definition.AllowedAgents).Select(NormalizeAgentId).ToArray();
            if (!allowedAgents.Contains(previousAgentId, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var updatedDefinition = NormalizeToolDefinitionReferences(definition with
            {
                AllowedAgents = allowedAgents.Select(agentId => string.Equals(agentId, previousAgentId, StringComparison.OrdinalIgnoreCase) ? nextAgentId : agentId).ToArray()
            });
            tool.DefinitionJson = JsonSerializer.Serialize(updatedDefinition, JsonOptions);
            tool.UpdatedAt = updatedAt;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task RemoveAgentFromDelegationAllowlistsAsync(string agentId, CancellationToken cancellationToken)
    {
        var agents = await db.Agents.Where(agent => agent.AgentId != agentId).ToListAsync(cancellationToken);
        foreach (var agent in agents)
        {
            var current = DeserializeList(agent.DelegationAllowlistJson);
            if (!current.Contains(agentId, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            agent.DelegationAllowlistJson = SerializeList(current.Where(target => !string.Equals(target, agentId, StringComparison.OrdinalIgnoreCase)));
            agent.UpdatedAt = DateTimeOffset.UtcNow;
        }
    }

    private static ToolDefinition NormalizeToolDefinitionReferences(ToolDefinition definition)
    {
        var allowedAgents = definition.AllowedAgents is null
            ? null
            : NormalizeReferenceList(definition.AllowedAgents).Select(NormalizeAgentId).ToArray();
        var allowedChannels = definition.AllowedChannels?
            .Distinct()
            .OrderBy(channel => channel.ToString(), StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var runtimeConfigSchema = NormalizeExternalToolRuntimeConfigSchema(definition.RuntimeConfigSchema);

        return definition with
        {
            AllowedAgents = allowedAgents,
            RiskLevel = NormalizeRiskLevel(definition.RiskLevel, nameof(definition.RiskLevel)),
            AllowedChannels = allowedChannels,
            RuntimeConfigSchema = runtimeConfigSchema
        };
    }

    private static IReadOnlyList<ExternalToolRuntimeConfigField>? NormalizeExternalToolRuntimeConfigSchema(IReadOnlyList<ExternalToolRuntimeConfigField>? schema)
    {
        if (schema is null || schema.Count == 0)
        {
            return null;
        }

        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<ExternalToolRuntimeConfigField>(schema.Count);

        foreach (var field in schema)
        {
            var key = NormalizeValue(field.Key, nameof(field.Key));
            var label = NormalizeValue(field.Label, nameof(field.Label));
            var target = NormalizeValue(field.TargetEnvironmentVariable, nameof(field.TargetEnvironmentVariable));

            if (!seenKeys.Add(key))
            {
                throw new SettingsValidationException($"External tool runtime config field key '{key}' is duplicated.");
            }

            if (!IsValidEnvironmentVariableName(target))
            {
                throw new SettingsValidationException($"External tool runtime config target '{target}' is not a valid environment variable name.");
            }

            if (IsReservedExternalToolEnvironmentVariable(target))
            {
                throw new SettingsValidationException($"External tool runtime config target '{target}' is reserved.");
            }

            if (!seenTargets.Add(target))
            {
                throw new SettingsValidationException($"External tool runtime config target '{target}' is duplicated.");
            }

            var options = field.Options?
                .Select(option => new ExternalToolRuntimeConfigOption(NormalizeValue(option.Value, nameof(option.Value)), NormalizeValue(option.Label, nameof(option.Label))))
                .DistinctBy(option => option.Value, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (field.Type == ExternalToolRuntimeConfigFieldType.Select && (options is null || options.Length == 0))
            {
                throw new SettingsValidationException($"External tool runtime config field '{key}' must define options for Select type.");
            }

            var normalizedField = field with
            {
                Key = key,
                Label = label,
                TargetEnvironmentVariable = target,
                Description = NormalizeNullable(field.Description),
                Options = options,
                DefaultValue = NormalizeExternalToolRuntimeFieldValue(field with { Key = key, Label = label, TargetEnvironmentVariable = target, Options = options }, field.DefaultValue, allowNull: true)
            };

            if (normalizedField.Type == ExternalToolRuntimeConfigFieldType.Secret && !string.IsNullOrWhiteSpace(normalizedField.DefaultValue))
            {
                throw new SettingsValidationException($"External tool runtime config field '{key}' cannot define a default secret value.");
            }

            normalized.Add(normalizedField);
        }

        return normalized;
    }

    private static string? NormalizeExternalToolRuntimeFieldValue(ExternalToolRuntimeConfigField field, string? value, bool allowNull)
    {
        var normalized = NormalizeNullable(value);
        if (normalized is null)
        {
            if (allowNull)
            {
                return null;
            }

            throw new SettingsValidationException($"Field '{field.Label}' is required.");
        }

        return field.Type switch
        {
            ExternalToolRuntimeConfigFieldType.String or ExternalToolRuntimeConfigFieldType.Secret => normalized,
            ExternalToolRuntimeConfigFieldType.Number => double.TryParse(normalized, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var parsedNumber)
                ? parsedNumber.ToString(CultureInfo.InvariantCulture)
                : throw new SettingsValidationException($"Field '{field.Label}' must be a valid number."),
            ExternalToolRuntimeConfigFieldType.Boolean => bool.TryParse(normalized, out var parsedBool)
                ? parsedBool ? bool.TrueString.ToLowerInvariant() : bool.FalseString.ToLowerInvariant()
                : throw new SettingsValidationException($"Field '{field.Label}' must be true or false."),
            ExternalToolRuntimeConfigFieldType.Select => field.Options?.Any(option => string.Equals(option.Value, normalized, StringComparison.OrdinalIgnoreCase)) == true
                ? normalized
                : throw new SettingsValidationException($"Field '{field.Label}' must be one of the configured options."),
            _ => throw new SettingsValidationException($"Unsupported runtime field type '{field.Type}'.")
        };
    }

    private static bool IsReservedExternalToolEnvironmentVariable(string name)
    {
        return ReservedExternalToolEnvironmentVariables.Contains(name)
            || name.StartsWith("OPENPARROT_", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidEnvironmentVariableName(string? name)
    {
        return !string.IsNullOrWhiteSpace(name) && EnvironmentVariableNameRegex.IsMatch(name);
    }

    private static IReadOnlyList<ExternalToolRuntimeConfigField> GetRequiredRuntimeConfigSchema(ToolDefinition definition)
    {
        if (!definition.IsExternal())
        {
            throw new SettingsValidationException($"Tool '{definition.Name}' is not an external tool.");
        }

        if (definition.RuntimeConfigSchema is null || definition.RuntimeConfigSchema.Count == 0)
        {
            throw new SettingsValidationException($"Tool '{definition.Name}' does not declare runtime configuration fields.");
        }

        return definition.RuntimeConfigSchema;
    }

    private string? ProtectStringDictionary<TEntity>(string propertyName, IReadOnlyDictionary<string, string> values)
    {
        if (values.Count == 0)
        {
            return null;
        }

        return ProtectPersistedSecret<TEntity>(propertyName, SerializeStringDictionary(values));
    }

    private IReadOnlyDictionary<string, string> DeserializeProtectedStringDictionary<TEntity>(string propertyName, string? protectedValue)
    {
        var json = UnprotectPersistedSecret<TEntity>(propertyName, protectedValue);
        return DeserializeStringDictionary(json);
    }

    private static void ValidateRiskLevels(IReadOnlyList<string>? values, string fieldName)
    {
        var invalid = NormalizeReferenceList(values)
            .Where(value => !KnownToolRiskLevels.Contains(value))
            .ToArray();
        if (invalid.Length > 0)
        {
            throw new SettingsValidationException($"{fieldName} must contain only known risk levels: {string.Join(", ", KnownToolRiskLevels.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}. Unknown value(s): {string.Join(", ", invalid)}.");
        }
    }

    private async Task EnsureAllowedRiskLevelCoversAllowlistAsync(
        IReadOnlyList<string> toolAllowlist,
        IReadOnlyList<string>? allowedRiskLevels,
        CancellationToken cancellationToken)
    {
        if (toolAllowlist.Count == 0)
        {
            return;
        }

        var normalizedAllowed = NormalizeReferenceList(allowedRiskLevels);
        if (normalizedAllowed.Count == 0)
        {
            return;
        }

        var allowedTools = await ResolveAllowedToolsAsync(toolAllowlist, cancellationToken);
        if (allowedTools.Length == 0)
        {
            return;
        }

        var required = ToolRiskLevel.Max(allowedTools.Select(tool => tool.Definition.RiskLevel));
        if (required is null)
        {
            return;
        }

        var cap = MaxAllowedRiskLevel(normalizedAllowed);
        if (ToolRiskLevel.Covers(cap, required))
        {
            return;
        }

        var offending = allowedTools
            .Select(tool => tool.Definition)
            .Where(def => !ToolRiskLevel.Covers(cap, def.RiskLevel))
            .Select(def => $"{def.Name} (risk '{def.RiskLevel}')")
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        throw new SettingsValidationException(
            $"allowedToolRiskLevels is too low for toolAllowlist. Tool(s) require risk '{required}' (e.g. {offending ?? "n/a"}). Increase allowedToolRiskLevels to include '{required}' or remove the tool from toolAllowlist.");
    }

    private static string? MaxAllowedRiskLevel(IReadOnlyList<string> allowedRiskLevels)
    {
        return ToolRiskLevel.Max(allowedRiskLevels);
    }

    private static string? NormalizeRiskLevel(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim().ToLowerInvariant();
        if (!KnownToolRiskLevels.Contains(normalized))
        {
            throw new SettingsValidationException($"{fieldName} must be one of: {string.Join(", ", KnownToolRiskLevels.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}.");
        }

        return normalized;
    }

    private static IReadOnlyList<string> NormalizeReferenceList(IEnumerable<string>? values)
        => values?
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray()
            ?? [];

    private static string SerializeToolDefinition(ToolDefinition definition) => JsonSerializer.Serialize(definition, JsonOptions);

    private static void EnsureToolDefinitionCanBePersisted(ToolDefinition definition)
    {
        if (!definition.IsExternal())
        {
            throw new SettingsValidationException("Only external tools may be stored in Settings. Built-in tools must be defined in BuiltInToolCatalog.");
        }

        if (BuiltInToolCatalog.CreateDictionary().ContainsKey(definition.Name))
        {
            throw new SettingsValidationException($"Tool '{definition.Name}' is a built-in tool and cannot be stored in Settings.");
        }
    }

    private static string SerializeLongList(IEnumerable<long>? values)
    {
        var normalized = values?
            .Distinct()
            .OrderBy(x => x)
            .ToArray()
            ?? [];
        return JsonSerializer.Serialize(normalized, JsonOptions);
    }

    private static IReadOnlyList<long> DeserializeLongList(string json)
    {
        return JsonSerializer.Deserialize<long[]>(json, JsonOptions) ?? [];
    }

    private static string SerializeList(IEnumerable<string>? values)
    {
        var normalized = values?
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray()
            ?? [];
        return JsonSerializer.Serialize(normalized, JsonOptions);
    }

    private static IReadOnlyList<string> DeserializeList(string json)
    {
        return JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [];
    }

    private static WorkspaceAgentSettingsRecord EmptyWorkspaceAgentSettings()
    {
        return new WorkspaceAgentSettingsRecord(string.Empty, DateTimeOffset.MinValue);
    }

    private static ChatHistorySettingsRecord EmptyChatHistorySettings()
    {
        return new ChatHistorySettingsRecord(true, DefaultChatHistoryWarningInputTokenThreshold, DateTimeOffset.MinValue);
    }

    private static string NormalizeUserId(string userId)
    {
        var normalized = NormalizeValue(userId, nameof(userId));
        if (normalized.Length > 64)
        {
            throw new SettingsValidationException("userId must be 64 characters or fewer.");
        }

        return normalized;
    }

    private static string AppendMemoryContent(string existingContent, string incomingContent)
    {
        if (string.IsNullOrWhiteSpace(existingContent))
        {
            return incomingContent;
        }

        if (string.IsNullOrWhiteSpace(incomingContent))
        {
            return existingContent;
        }

        return string.Concat(existingContent.TrimEnd(), Environment.NewLine, Environment.NewLine, incomingContent);
    }

    private static AgentConfigurationSummary ToSummary(AgentEntity entity, DateTimeOffset? avatarUpdatedAt)
    {
        return new AgentConfigurationSummary(entity.AgentId, entity.DisplayName, entity.Description, ParseProvider(entity.Provider), entity.Model, entity.UpdatedAt)
        {
            AvatarUpdatedAt = avatarUpdatedAt,
            DelegationAllowlist = DeserializeList(entity.DelegationAllowlistJson),
            Kind = ParseAgentKind(entity.Kind),
            OwnerUserId = entity.OwnerUserId
        };
    }

    private static AgentConfiguration ToContract(AgentEntity entity, DateTimeOffset? avatarUpdatedAt)
    {
        return new AgentConfiguration(
            entity.AgentId,
            entity.DisplayName,
            entity.Description,
            ParseProvider(entity.Provider),
            entity.Model,
            entity.UpdatedAt,
            DeserializeList(entity.ToolAllowlistJson),
            entity.MaxToolIterations,
            DeserializeList(entity.AllowedToolRiskLevelsJson))
        {
            SecondaryProvider = string.IsNullOrWhiteSpace(entity.SecondaryProvider) ? null : ParseProvider(entity.SecondaryProvider),
            SecondaryModel = string.IsNullOrWhiteSpace(entity.SecondaryModel) ? null : entity.SecondaryModel,
            AvatarUpdatedAt = avatarUpdatedAt,
            SkillAllowlist = DeserializeList(entity.SkillAllowlistJson),
            DelegationAllowlist = DeserializeList(entity.DelegationAllowlistJson),
            Kind = ParseAgentKind(entity.Kind),
            OwnerUserId = entity.OwnerUserId
        };
    }

    private static AgentKind ParseAgentKind(string? value)
    {
        return Enum.TryParse<AgentKind>(value, ignoreCase: true, out var parsed)
            ? parsed
            : AgentKind.UserAgent;
    }

    private static WorkspaceAgentSettingsRecord ToContract(WorkspaceSettingsEntity entity)
    {
        return new WorkspaceAgentSettingsRecord(entity.GlobalInstructions, entity.UpdatedAt);
    }

    private static ChatHistorySettingsRecord ToChatHistoryContract(WorkspaceSettingsEntity entity)
    {
        var threshold = entity.ChatHistoryWarningInputTokenThreshold <= 0
            ? DefaultChatHistoryWarningInputTokenThreshold
            : entity.ChatHistoryWarningInputTokenThreshold;
        return new ChatHistorySettingsRecord(entity.ChatHistoryWarningEnabled, threshold, entity.UpdatedAt);
    }

    private static AgentDocumentRecord ToContract(AgentDocumentEntity entity)
    {
        return new AgentDocumentRecord(entity.AgentId, Enum.Parse<AgentDocumentType>(entity.DocumentType), entity.ContentFormat, entity.ContentText, entity.UpdatedAt, entity.Version, entity.ETag);
    }

    private static SettingsJobRecord ToContract(JobEntity entity)
    {
        var executionMode = Enum.TryParse<JobExecutionMode>(entity.ExecutionMode, ignoreCase: true, out var parsedExecutionMode)
            ? parsedExecutionMode
            : JobExecutionMode.Message;
        return new SettingsJobRecord(
            entity.AgentId,
            entity.JobId,
            entity.Name,
            entity.Description,
            entity.Schedule,
            entity.Message,
            entity.Enabled,
            entity.TimeZone,
            entity.UpdatedAt,
            entity.CreatorUserId,
            executionMode,
            entity.DelegationTemplateId);
    }

    private static SkillRecord ToContract(SkillEntity entity)
    {
        return new SkillRecord(
            entity.Name,
            entity.Description,
            entity.Markdown,
            entity.UpdatedAt,
            entity.OwnerAgentId,
            entity.OwnerUserId,
            entity.ShortName,
            DeserializeStringList(entity.SynonymsJson),
            ParseEnumOrDefault(entity.Availability, SkillAvailability.User),
            ParseEnumOrDefault(entity.Editability, SkillEditability.User),
            ParseEnumOrDefault(entity.AgentAllowance, SkillAgentAllowance.AlwaysAllowed),
            ParseEnumOrDefault(entity.SkillType, SkillType.AgentSkill));
    }

    private static ToolRecord ToContract(ToolEntity entity)
    {
        var definition = JsonSerializer.Deserialize<ToolDefinition>(entity.DefinitionJson, JsonOptions)
            ?? throw new SettingsValidationException($"Stored tool '{entity.Name}' is invalid.");
        return new ToolRecord(entity.Name, definition, entity.DefinitionJson, entity.UpdatedAt, "settings", true);
    }

    private static ToolRecord ToBuiltInContract(ToolDefinition definition)
    {
        return new ToolRecord(
            definition.Name,
            definition,
            SerializeToolDefinition(definition),
            DateTimeOffset.MinValue,
            "builtin",
            false);
    }

    private McpServerRecord ToContract(McpServerEntity entity)
    {
        var secrets = DeserializeProtectedStringDictionary<McpServerEntity>(
            nameof(McpServerEntity.SecretValuesCiphertext),
            entity.SecretValuesCiphertext);
        return new McpServerRecord(
            entity.ServerId,
            entity.DisplayName,
            entity.Description,
            entity.Enabled,
            entity.Transport,
            entity.Command,
            DeserializeStringList(entity.ArgumentsJson),
            entity.Url,
            DeserializeStringDictionary(entity.EnvironmentVariablesJson),
            secrets.Keys.OrderBy(static key => key, StringComparer.OrdinalIgnoreCase).ToArray(),
            secrets.ToDictionary(static pair => pair.Key, static pair => MaskSecret(pair.Value) ?? "****", StringComparer.OrdinalIgnoreCase),
            entity.UpdatedAt);
    }

    private ProviderSettingsRecord ToContract(ProviderSettingsEntity? entity, LlmProviderKind provider)
    {
        EnsureStoredProviderSettingsAreTrusted(entity, provider);
        var availableModels = entity is null
            ? LlmProviderCatalog.GetModels(provider)
            : DeserializeAvailableProviderModels(provider, entity.AvailableModelsJson);
        var enabledModels = entity is null
            ? []
            : DeserializeProviderModels(provider, entity.EnabledModelsJson, availableModels);
        var modelPricing = entity is null
            ? []
            : SelectProviderModelPricing(provider, enabledModels, DeserializeProviderModelPricing(provider, entity.ModelPricingJson, availableModels), availableModels);
        modelPricing = modelPricing.Select(price => price.CurrencyCode == (entity?.CurrencyCode ?? "USD") ? price
            : new ProviderModelPricingRecord(price.Model, null, null) { CurrencyCode = entity?.CurrencyCode ?? "USD" }).ToArray();
        var apiKeyState = GetProviderCredentialState(entity, provider);
        var apiKey = apiKeyState == ProviderCredentialState.Present
            ? UnprotectBoundProviderCredential(entity!, provider)
            : null;

        return new ProviderSettingsRecord(
            provider,
            !string.IsNullOrWhiteSpace(apiKey),
            MaskSecret(apiKey),
            availableModels,
            enabledModels,
            modelPricing,
            entity?.BaseUrl,
            entity?.MonthlyMoneyCap,
            entity?.MonthlyTokenCap,
            entity?.UpdatedAt)
        {
            CurrencyCode = entity?.CurrencyCode ?? db.BillingCurrencies.AsNoTracking().Select(x => x.CurrencyCode).Single(),
            ImportedModelPricing = entity is null ? [] : DeserializeStoredProviderModelPricingRaw(entity.ImportedPricingJson),
            CurrencyLocked = db.BillingCurrencies.AsNoTracking().Select(x => x.Locked).Single(),
            ApiKeyState = apiKeyState
        };
    }

    private WebSearchSettingsRecord ToContract(WebSearchSettingsEntity? entity)
    {
        var tavilyApiKey = entity is null
            ? null
            : UnprotectPersistedSecret<WebSearchSettingsEntity>(nameof(WebSearchSettingsEntity.TavilyApiKeyCiphertext), entity.TavilyApiKeyCiphertext);

        return new WebSearchSettingsRecord(
            ParseWebSearchProvider(entity?.Provider),
            !string.IsNullOrWhiteSpace(tavilyApiKey),
            MaskSecret(tavilyApiKey),
            NativeExternalTools.IsAvailable ? NormalizeNullable(entity?.ExternalToolName) : null,
            NormalizeWebSearchDepth(entity?.SearchDepth),
            NormalizeWebSearchMaxResults(entity?.MaxResults),
            entity?.IncludeAnswer ?? true,
            entity?.UpdatedAt);
    }

    private string? ResolveProviderApiKey(LlmProviderKind provider, ProviderSettingsUpsert upsert, ProviderSettingsEntity entity)
    {
        EnsureStoredProviderSettingsAreTrusted(entity, provider);

        if (upsert.ClearApiKey)
        {
            return null;
        }

        if (upsert.ApiKey is not null)
        {
            return NormalizeNullable(upsert.ApiKey);
        }

        var credentialState = GetProviderCredentialState(entity, provider);
        if (credentialState == ProviderCredentialState.ReentryRequired)
        {
            throw new SettingsValidationException(
                $"The stored API key for provider '{provider}' must be re-entered before it can be used.");
        }

        return credentialState == ProviderCredentialState.Present
            ? UnprotectBoundProviderCredential(entity, provider)
            : null;
    }

    private ProviderCredentialState GetProviderCredentialState(ProviderSettingsEntity? entity, LlmProviderKind provider)
    {
        if (string.IsNullOrWhiteSpace(entity?.ApiKeyCiphertext))
        {
            return ProviderCredentialState.Missing;
        }

        if (!entity.ApiKeyCiphertext.StartsWith(ProviderCredentialEnvelopePrefix, StringComparison.Ordinal))
        {
            return ProviderCredentialState.ReentryRequired;
        }

        return string.IsNullOrWhiteSpace(UnprotectBoundProviderCredential(entity, provider))
            ? ProviderCredentialState.ReentryRequired
            : ProviderCredentialState.Present;
    }

    private string ProtectBoundProviderCredential(LlmProviderKind provider, string? configuredBaseUrl, string apiKey)
    {
        var purpose = GetProviderCredentialPurpose(provider, configuredBaseUrl);
        var protectedValue = ProtectPersistedSecret<ProviderSettingsEntity>(
            nameof(ProviderSettingsEntity.ApiKeyCiphertext),
            apiKey,
            purpose);
        return $"{ProviderCredentialEnvelopePrefix}{protectedValue}";
    }

    private string? UnprotectBoundProviderCredential(ProviderSettingsEntity entity, LlmProviderKind provider)
    {
        if (string.IsNullOrWhiteSpace(entity.ApiKeyCiphertext)
            || !entity.ApiKeyCiphertext.StartsWith(ProviderCredentialEnvelopePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var protectedValue = entity.ApiKeyCiphertext[ProviderCredentialEnvelopePrefix.Length..];
        return UnprotectPersistedSecret<ProviderSettingsEntity>(
            nameof(ProviderSettingsEntity.ApiKeyCiphertext),
            protectedValue,
            GetProviderCredentialPurpose(provider, entity.BaseUrl));
    }

    private string GetProviderCredentialPurpose(LlmProviderKind provider, string? configuredBaseUrl)
    {
        var baseUrl = ProviderOriginPolicy.ResolveEffectiveBaseUrl(provider, configuredBaseUrl, config);
        return $"provider-api-key|{provider}|{ProviderOriginPolicy.GetCanonicalOrigin(baseUrl)}";
    }

    private void EnsureProviderCredentialTransport(LlmProviderKind provider, string? configuredBaseUrl, bool hasCredential)
    {
        try
        {
            ProviderOriginPolicy.EnsureCredentialTransport(provider, configuredBaseUrl, hasCredential, config);
        }
        catch (ProviderOriginPolicyException ex)
        {
            throw new SettingsValidationException(ex.Message);
        }
    }

    private void EnsureStoredProviderSettingsAreTrusted(ProviderSettingsEntity? entity, LlmProviderKind provider)
    {
        if (entity is null)
        {
            return;
        }

        try
        {
            providerModelDiscoveryService.EnsureBaseUrlAllowed(provider, entity.BaseUrl);
        }
        catch (SettingsValidationException)
        {
            // Do not echo the retained URL. A legacy URL may itself contain
            // sensitive path/query data, and callers only need enough detail to
            // replace or delete the quarantined row.
            throw new SettingsValidationException(
                $"Stored provider settings for '{provider}' are quarantined because their configured origin is not trusted. Replace the BaseUrl with an approved origin or delete the provider settings.");
        }
    }

    private static WebSearchProviderKind ParseWebSearchProvider(string? value)
    {
        if (!Enum.TryParse<WebSearchProviderKind>(value, ignoreCase: true, out var provider))
            return WebSearchProviderKind.Disabled;
        return !NativeExternalTools.IsAvailable && provider == WebSearchProviderKind.ExternalTool
            ? WebSearchProviderKind.Disabled
            : provider;
    }

    private static string NormalizeWebSearchDepth(string? value)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? "basic" : value.Trim().ToLowerInvariant();
        if (!WebSearchDepths.Contains(normalized))
        {
            throw new SettingsValidationException($"SearchDepth must be one of: {string.Join(", ", WebSearchDepths.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}.");
        }

        return normalized;
    }

    private static int NormalizeWebSearchMaxResults(int? value)
    {
        var normalized = value ?? 5;
        if (normalized is < 1 or > 20)
        {
            throw new SettingsValidationException("MaxResults must be between 1 and 20.");
        }

        return normalized;
    }

    private async Task EnsureWebSearchExternalToolAsync(string? toolName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            throw new SettingsValidationException("ExternalToolName is required when Provider is ExternalTool.");
        }

        if (!toolName.StartsWith("web_search_", StringComparison.OrdinalIgnoreCase))
        {
            throw new SettingsValidationException("External web search tool names must start with 'web_search_'.");
        }

        var entity = await db.Tools.AsNoTracking().FirstOrDefaultAsync(x => x.Name == toolName, cancellationToken);
        if (entity is null)
        {
            throw new SettingsValidationException($"External web search tool '{toolName}' is not stored in Settings.");
        }

        var definition = JsonSerializer.Deserialize<ToolDefinition>(entity.DefinitionJson, JsonOptions)
            ?? throw new SettingsValidationException($"Stored tool '{toolName}' is invalid.");

        if (!definition.IsExternal())
        {
            throw new SettingsValidationException($"Tool '{toolName}' must be an external tool.");
        }

        var schema = definition.GetRequiredParametersSchema();
        using var document = JsonDocument.Parse(schema);
        if (!document.RootElement.TryGetProperty("properties", out var properties)
            || !properties.TryGetProperty("query", out _))
        {
            throw new SettingsValidationException($"External web search tool '{toolName}' must accept a 'query' argument.");
        }
    }

    private static decimal? NormalizeBudgetAmount(decimal? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value.Value < 0)
        {
            throw new SettingsValidationException("MonthlyMoneyCap must be zero or greater.");
        }

        return decimal.Round(value.Value, 6, MidpointRounding.AwayFromZero);
    }

    private static long? NormalizeBudgetTokens(long? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value.Value < 0)
        {
            throw new SettingsValidationException("MonthlyTokenCap must be zero or greater.");
        }

        return value.Value;
    }

    private async Task<TelegramChannelSettingsRecord> ToTelegramContractAsync(TelegramChannelSettingsEntity entity, CancellationToken cancellationToken)
    {
        var botToken = UnprotectPersistedSecret<TelegramChannelSettingsEntity>(nameof(TelegramChannelSettingsEntity.BotTokenCiphertext), entity.BotTokenCiphertext);
        var binding = await db.AgentChannelBindings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.ChannelKind == SettingsChannelKind.Telegram.ToString() && x.ChannelId == entity.ChannelId, cancellationToken);
        AgentEntity? assignedAgent = null;
        if (binding is not null)
        {
            assignedAgent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(x => x.AgentId == binding.AgentId, cancellationToken);
        }

        var allowedUsers = await GetTelegramAllowedUserRecordsAsync(entity.ChannelId, cancellationToken);

        return new TelegramChannelSettingsRecord(
            entity.ChannelId,
            entity.DisplayName,
            entity.Enabled,
            !string.IsNullOrWhiteSpace(botToken),
            MaskSecret(botToken),
            entity.PollingEnabled,
            entity.ParseMode,
            entity.UpdatedAt,
            binding?.AgentId,
            assignedAgent?.DisplayName,
            allowedUsers);
    }

    private async Task<IReadOnlyList<TelegramChannelAllowedUserRecord>> GetTelegramAllowedUserRecordsAsync(string channelId, CancellationToken cancellationToken)
    {
        var rows = await db.TelegramChannelAllowedUsers.AsNoTracking()
            .Where(x => x.ChannelId == channelId)
            .OrderBy(x => x.UserId)
            .ThenBy(x => x.ChatId)
            .ToListAsync(cancellationToken);

        return rows.Select(row => new TelegramChannelAllowedUserRecord(row.UserId, row.ChatId, row.UpdatedAt)).ToArray();
    }

    private async Task<IReadOnlyList<TelegramChannelAllowedUserUpsert>> NormalizeTelegramAllowedUsersAsync(
        string channelId,
        IReadOnlyList<TelegramChannelAllowedUserUpsert>? allowedUsers,
        string? requestedAssignedAgentId,
        bool assignedAgentSpecified,
        CancellationToken cancellationToken)
    {
        if (allowedUsers is null)
        {
            return [];
        }

        var assignedAgentId = assignedAgentSpecified
            ? NormalizeNullable(requestedAssignedAgentId)
            : await GetAssignedTelegramAgentIdAsync(channelId, cancellationToken);

        if (assignedAgentId is not null && !await db.Agents.AnyAsync(x => x.AgentId == assignedAgentId, cancellationToken))
        {
            throw new SettingsValidationException($"Assigned agent '{assignedAgentId}' was not found.");
        }

        var result = new List<TelegramChannelAllowedUserUpsert>(allowedUsers.Count);
        var seenChatIds = new HashSet<long>();
        foreach (var row in allowedUsers)
        {
            var userId = NormalizeUserId(row.UserId);
            if (row.ChatId == 0)
            {
                throw new SettingsValidationException("Telegram chat IDs must be non-zero numbers.");
            }

            if (!seenChatIds.Add(row.ChatId))
            {
                throw new SettingsValidationException($"Telegram chat ID '{row.ChatId}' is already assigned in this channel.");
            }

            if (assignedAgentId is not null)
            {
                var hasAssignment = await db.UserAgentAssignments.AsNoTracking()
                    .AnyAsync(x => x.UserId == userId && x.AgentId == assignedAgentId, cancellationToken);
                if (!hasAssignment)
                {
                    throw new SettingsValidationException($"User '{userId}' is not assigned to agent '{assignedAgentId}'.");
                }
            }

            result.Add(new TelegramChannelAllowedUserUpsert(userId, row.ChatId));
        }

        return result;
    }

    private async Task<string?> GetAssignedTelegramAgentIdAsync(string channelId, CancellationToken cancellationToken)
    {
        return await db.AgentChannelBindings.AsNoTracking()
            .Where(x => x.ChannelKind == SettingsChannelKind.Telegram.ToString() && x.ChannelId == channelId)
            .Select(x => x.AgentId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task ReplaceTelegramChannelAgentBindingAsync(string channelId, string? assignedAgentId, DateTimeOffset updatedAt, CancellationToken cancellationToken)
    {
        var normalizedAssignedAgentId = NormalizeNullable(assignedAgentId);
        if (normalizedAssignedAgentId is not null && !await db.Agents.AnyAsync(x => x.AgentId == normalizedAssignedAgentId, cancellationToken))
        {
            throw new SettingsValidationException($"Assigned agent '{normalizedAssignedAgentId}' was not found.");
        }

        var existingForChannel = await db.AgentChannelBindings
            .Where(x => x.ChannelKind == SettingsChannelKind.Telegram.ToString() && x.ChannelId == channelId)
            .ToListAsync(cancellationToken);

        if (normalizedAssignedAgentId is null)
        {
            db.AgentChannelBindings.RemoveRange(existingForChannel);
            return;
        }

        foreach (var binding in existingForChannel.Where(x => x.AgentId != normalizedAssignedAgentId))
        {
            db.AgentChannelBindings.Remove(binding);
        }

        var existingForAgent = await db.AgentChannelBindings
            .FirstOrDefaultAsync(x => x.ChannelKind == SettingsChannelKind.Telegram.ToString() && x.AgentId == normalizedAssignedAgentId, cancellationToken);
        if (existingForAgent is null)
        {
            db.AgentChannelBindings.Add(new AgentChannelBindingEntity
            {
                AgentId = normalizedAssignedAgentId,
                ChannelKind = SettingsChannelKind.Telegram.ToString(),
                ChannelId = channelId,
                Enabled = true,
                UpdatedAt = updatedAt
            });
            return;
        }

        existingForAgent.ChannelId = channelId;
        existingForAgent.Enabled = true;
        existingForAgent.UpdatedAt = updatedAt;
    }

    private string? ProtectPersistedSecret<TEntity>(string propertyName, string? value, string? purpose = null)
    {
        SettingsSecurityInventory.AssertProtectionClass(typeof(TEntity), propertyName, SettingsFieldProtectionClass.SecretProtected);
        return value is null ? null : secretProtector.Protect(value, purpose);
    }

    private string? UnprotectPersistedSecret<TEntity>(string propertyName, string? protectedValue, string? purpose = null)
    {
        SettingsSecurityInventory.AssertProtectionClass(typeof(TEntity), propertyName, SettingsFieldProtectionClass.SecretProtected);
        return secretProtector.Unprotect(protectedValue, purpose);
    }

    private static AgentChannelBindingRecord ToContract(AgentChannelBindingEntity entity)
    {
        return new AgentChannelBindingRecord(
            entity.AgentId,
            Enum.Parse<SettingsChannelKind>(entity.ChannelKind),
            entity.ChannelId,
            entity.Enabled,
            entity.UpdatedAt);
    }

    private async Task<(string Name, string Description, string Markdown, string? OwnerAgentId, string? OwnerUserId, string? ShortName, IReadOnlyList<string> Synonyms, SkillAvailability Availability, SkillEditability Editability, SkillAgentAllowance AgentAllowance, SkillType SkillType)> NormalizeSkillRequestAsync(
        string name,
        string description,
        string markdown,
        string? ownerAgentId,
        string? ownerUserId,
        string? shortName,
        IReadOnlyList<string>? synonyms,
        SkillAvailability availability,
        SkillEditability editability,
        SkillAgentAllowance agentAllowance,
        SkillType skillType,
        CancellationToken cancellationToken)
    {
        var normalizedName = NormalizeValue(name, nameof(name));
        var normalizedDescription = NormalizeValue(description, nameof(description));
        var normalizedMarkdown = markdown?.Trim() ?? string.Empty;
        var normalizedOwnerAgent = NormalizeNullable(ownerAgentId);
        var normalizedOwnerUser = NormalizeNullable(ownerUserId);
        var normalizedShortName = NormalizeNullable(shortName);
        var normalizedSynonyms = NormalizeSkillSynonyms(synonyms);
        var normalizedAvailability = NormalizeEnum(availability, nameof(availability));
        var normalizedEditability = NormalizeEnum(editability, nameof(editability));
        var normalizedAgentAllowance = NormalizeEnum(agentAllowance, nameof(agentAllowance));
        var normalizedSkillType = NormalizeEnum(skillType, nameof(skillType));

        if (normalizedOwnerAgent is not null && normalizedOwnerUser is not null)
        {
            throw new SettingsValidationException("A skill may be owned by an agent or a user, but not both.");
        }

        if (normalizedOwnerAgent is not null)
        {
            throw new SettingsValidationException("Agent-owned skills are no longer supported.");
        }
        else if (normalizedOwnerUser is not null)
        {
            normalizedOwnerUser = NormalizeValue(normalizedOwnerUser, nameof(ownerUserId));
            if (!string.IsNullOrWhiteSpace(normalizedShortName))
            {
                throw new SettingsValidationException("shortName is no longer supported for skills.");
            }

            normalizedName = SkillWorkspacePathNaming.CreateGlobalSkillSlug(normalizedName);
        }
        else if (!string.IsNullOrWhiteSpace(normalizedShortName))
        {
            throw new SettingsValidationException("shortName is no longer supported for skills.");
        }
        else
        {
            normalizedName = SkillWorkspacePathNaming.CreateGlobalSkillSlug(normalizedName);
        }

        await EnsureSkillSynonymsAreUniqueAsync(normalizedName, normalizedShortName, normalizedSynonyms, cancellationToken);

        return (normalizedName, normalizedDescription, normalizedMarkdown, normalizedOwnerAgent, normalizedOwnerUser, normalizedShortName, normalizedSynonyms, normalizedAvailability, normalizedEditability, normalizedAgentAllowance, normalizedSkillType);
    }

    private static string NormalizeRequiredCallerUserId(string? callerUserId)
    {
        if (string.IsNullOrWhiteSpace(callerUserId))
        {
            throw new SettingsValidationException("A signed-in user is required for user-owned skills.");
        }

        return callerUserId.Trim();
    }

    private static void EnsureCanMutateSkill(SkillRecord? existing, string? callerUserId, bool isAdmin)
    {
        if (existing is null || isAdmin)
        {
            return;
        }

        var normalizedCallerUserId = NormalizeRequiredCallerUserId(callerUserId);
        if (existing.Editability == SkillEditability.Global && existing.Availability == SkillAvailability.Global)
        {
            return;
        }

        if (string.Equals(existing.OwnerUserId, normalizedCallerUserId, StringComparison.Ordinal))
        {
            return;
        }

        throw new SettingsForbiddenException($"Skill '{existing.Name}' cannot be modified by this user.");
    }

    private static TEnum NormalizeEnum<TEnum>(TEnum value, string fieldName)
        where TEnum : struct, Enum
    {
        if (Enum.IsDefined(typeof(TEnum), value))
        {
            return value;
        }

        throw new SettingsValidationException($"{fieldName} is invalid.");
    }

    private static TEnum ParseEnumOrDefault<TEnum>(string? value, TEnum defaultValue)
        where TEnum : struct, Enum
    {
        return Enum.TryParse<TEnum>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(typeof(TEnum), parsed)
            ? parsed
            : defaultValue;
    }

    private async Task EnsureSkillSynonymsAreUniqueAsync(string skillName, string? shortName, IReadOnlyList<string> synonyms, CancellationToken cancellationToken)
    {
        var existingSkills = await db.Skills
            .AsNoTracking()
            .Select(x => new { x.Name, x.ShortName, x.SynonymsJson })
            .ToListAsync(cancellationToken);

        var reserved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in existingSkills)
        {
            var isSameSkill = string.Equals(existing.Name, skillName, StringComparison.OrdinalIgnoreCase);
            if (isSameSkill)
            {
                continue;
            }

            if (!string.Equals(existing.Name, skillName, StringComparison.OrdinalIgnoreCase))
            {
                reserved[existing.Name] = existing.Name;
            }

            if (!string.IsNullOrWhiteSpace(existing.ShortName))
            {
                reserved[existing.ShortName] = existing.Name;
            }

            foreach (var existingSynonym in DeserializeStringList(existing.SynonymsJson))
            {
                reserved[existingSynonym] = existing.Name;
            }
        }

        if (reserved.TryGetValue(skillName, out var skillNameConflict))
        {
            throw new SettingsConflictException($"Skill name '{skillName}' conflicts with synonym on skill '{skillNameConflict}'.");
        }

        if (!string.IsNullOrWhiteSpace(shortName)
            && reserved.TryGetValue(shortName, out var shortNameConflict))
        {
            throw new SettingsConflictException($"Skill shortName '{shortName}' conflicts with skill '{shortNameConflict}'.");
        }

        foreach (var synonym in synonyms)
        {
            if (string.Equals(synonym, skillName, StringComparison.OrdinalIgnoreCase))
            {
                throw new SettingsValidationException($"Skill synonym '{synonym}' conflicts with the canonical skill name '{skillName}'.");
            }

            if (!string.IsNullOrWhiteSpace(shortName)
                && string.Equals(synonym, shortName, StringComparison.OrdinalIgnoreCase))
            {
                throw new SettingsValidationException($"Skill synonym '{synonym}' conflicts with the shortName '{shortName}'.");
            }

            if (reserved.TryGetValue(synonym, out var conflictingSkill))
            {
                throw new SettingsConflictException($"Skill synonym '{synonym}' is already used by skill '{conflictingSkill}'.");
            }
        }
    }

    private static IReadOnlyList<string> NormalizeSkillSynonyms(IReadOnlyList<string>? synonyms)
    {
        if (synonyms is null || synonyms.Count == 0)
        {
            return [];
        }

        var normalized = new List<string>();
        foreach (var synonym in synonyms)
        {
            if (string.IsNullOrWhiteSpace(synonym))
            {
                continue;
            }

            var trimmed = synonym.Trim();
            while (trimmed.StartsWith("/", StringComparison.Ordinal))
            {
                trimmed = trimmed[1..].TrimStart();
            }

            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            var normalizedSynonym = SkillWorkspacePathNaming.CreateGlobalSkillSlug(trimmed);

            if (normalized.Any(value => string.Equals(value, normalizedSynonym, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            normalized.Add(normalizedSynonym);
        }

        return normalized;
    }

    private static string SerializeStringList(IReadOnlyList<string>? values)
    {
        return JsonSerializer.Serialize(values ?? [], JsonOptions);
    }

    private static IReadOnlyList<string> DeserializeStringList(string? json)
    {
        var parsed = JsonSerializer.Deserialize<string[]>(string.IsNullOrWhiteSpace(json) ? "[]" : json, JsonOptions) ?? [];
        return parsed
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string SerializeStringDictionary(IReadOnlyDictionary<string, string>? values)
    {
        return JsonSerializer.Serialize(values ?? new Dictionary<string, string>(), JsonOptions);
    }

    private static IReadOnlyDictionary<string, string> DeserializeStringDictionary(string? json)
    {
        var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(string.IsNullOrWhiteSpace(json) ? "{}" : json, JsonOptions) ?? [];
        return parsed
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
            .ToDictionary(entry => entry.Key.Trim(), entry => entry.Value?.Trim() ?? string.Empty, StringComparer.OrdinalIgnoreCase);
    }

    private static string ResolveContentFormat(AgentDocumentType documentType, string? contentFormat)
    {
        return NormalizeNullable(contentFormat) ?? documentType switch
        {
            AgentDocumentType.Jobs => "yaml_frontmatter_markdown",
            _ => "markdown"
        };
    }

    private static string NormalizeAgentId(string agentId)
    {
        var normalized = NormalizeValue(agentId, nameof(agentId));
        var invalidChars = Path.GetInvalidFileNameChars();
        if (normalized.Any(invalidChars.Contains))
        {
            throw new SettingsValidationException("agentId contains invalid path characters.");
        }

        return normalized;
    }

    private static string NormalizeChannelId(string channelId)
    {
        var normalized = NormalizeValue(channelId, nameof(channelId));
        if (normalized.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')))
        {
            throw new SettingsValidationException("channelId contains invalid characters.");
        }

        return normalized;
    }

    private static string NormalizeMcpServerId(string serverId)
    {
        var normalized = NormalizeValue(serverId, nameof(serverId));
        if (normalized.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')))
        {
            throw new SettingsValidationException("serverId contains invalid characters.");
        }

        return normalized;
    }

    private static string NormalizeMcpTransport(string transport)
    {
        var normalized = NormalizeValue(transport, nameof(transport));
        return normalized switch
        {
            "stdio" => normalized,
            "sse" => normalized,
            "streamableHttp" => normalized,
            _ => throw new SettingsValidationException($"Unsupported MCP transport '{normalized}'.")
        };
    }

    private static string NormalizeMcpUrl(string? url)
    {
        var normalized = NormalizeValue(url, nameof(url));
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            throw new SettingsValidationException("url must be an absolute http or https URL.");
        }

        return normalized;
    }

    private static IReadOnlyDictionary<string, string> NormalizeEnvironmentVariables(IReadOnlyDictionary<string, string>? environmentVariables)
    {
        if (environmentVariables is null || environmentVariables.Count == 0)
        {
            return new Dictionary<string, string>();
        }

        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in environmentVariables)
        {
            var key = NormalizeValue(entry.Key, nameof(environmentVariables));
            if (!(char.IsLetter(key[0]) || key[0] == '_') || key.Skip(1).Any(ch => !(char.IsLetterOrDigit(ch) || ch == '_')))
            {
                throw new SettingsValidationException($"Environment variable '{key}' is invalid.");
            }

            normalized[key] = entry.Value?.Trim() ?? string.Empty;
        }

        return normalized;
    }

    private static string NormalizeValue(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new SettingsValidationException($"{parameterName} is required.");
        }

        return value.Trim();
    }

    private static string? NormalizeNullable(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string SerializeProviderModels(LlmProviderKind provider, IReadOnlyList<string>? values, string? existingJson, IReadOnlyList<string>? availableModels = null)
    {
        var selected = values is null
            ? DeserializeProviderModels(provider, existingJson ?? "[]", availableModels)
            : NormalizeProviderModels(provider, values, availableModels);
        return JsonSerializer.Serialize(selected, JsonOptions);
    }

    private static string SerializeProviderModelPricing(LlmProviderKind provider, IReadOnlyList<ProviderModelPricingRecord>? values, string? existingJson, IReadOnlyList<string>? availableModels = null)
    {
        var selected = values is null
            ? DeserializeProviderModelPricing(provider, existingJson ?? "[]", availableModels)
            : NormalizeProviderModelPricing(provider, values, availableModels);
        return JsonSerializer.Serialize(selected, JsonOptions);
    }

    private static IReadOnlyList<string> DeserializeProviderModels(LlmProviderKind provider, string json, IReadOnlyList<string>? availableModels = null)
    {
        var stored = JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [];
        return NormalizeProviderModels(provider, stored, availableModels);
    }

    private static IReadOnlyList<ProviderModelPricingRecord> DeserializeProviderModelPricing(LlmProviderKind provider, string json, IReadOnlyList<string>? availableModels = null)
    {
        var stored = JsonSerializer.Deserialize<ProviderModelPricingRecord[]>(json, JsonOptions) ?? [];
        return NormalizeProviderModelPricing(provider, stored, availableModels);
    }

    private static IReadOnlyList<ProviderModelPricingRecord> DeserializeStoredProviderModelPricingRaw(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        return JsonSerializer.Deserialize<ProviderModelPricingRecord[]>(json, JsonOptions) ?? [];
    }

    private static IReadOnlyList<string> DeserializeAvailableProviderModels(LlmProviderKind provider, string json)
    {
        var stored = JsonSerializer.Deserialize<string[]>(json, JsonOptions) ?? [];
        if (stored.Length == 0)
        {
            return LlmProviderCatalog.GetModels(provider);
        }

        return stored
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<string> NormalizeProviderModels(LlmProviderKind provider, IEnumerable<string> models, IReadOnlyList<string>? availableModels = null)
    {
        var available = availableModels is { Count: > 0 } ? availableModels : LlmProviderCatalog.GetModels(provider);
        var normalized = models
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(model => available.FirstOrDefault(candidate => string.Equals(candidate, model.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new SettingsValidationException($"Model '{model}' is not supported for provider '{provider}'."))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return normalized;
    }

    private static IReadOnlyList<ProviderModelPricingRecord> NormalizeProviderModelPricing(LlmProviderKind provider, IEnumerable<ProviderModelPricingRecord> pricing, IReadOnlyList<string>? availableModels = null)
    {
        var available = availableModels is { Count: > 0 } ? availableModels : LlmProviderCatalog.GetModels(provider);
        var pricingByModel = pricing
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Model))
            .ToDictionary(
                entry => available.FirstOrDefault(candidate => string.Equals(candidate, entry.Model.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new SettingsValidationException($"Model '{entry.Model}' is not supported for provider '{provider}'."),
                entry => new ProviderModelPricingRecord(
                    entry.Model.Trim(),
                    NormalizeRatePerMillion(entry.InputPricePerMillionTokens),
                    NormalizeRatePerMillion(entry.OutputPricePerMillionTokens)) { CurrencyCode = BillingCurrencies.IsSupported(entry.CurrencyCode) ? entry.CurrencyCode : throw new SettingsValidationException("Unsupported price currency."), PriceSource = entry.PriceSource is "manual" or "provider" or "reference" ? entry.PriceSource : "manual" },
                StringComparer.OrdinalIgnoreCase);

        return available
            .Select(model => pricingByModel.TryGetValue(model, out var configured)
                ? configured with { Model = model }
                : CreateDefaultProviderModelPricing(provider, model))
            .ToArray();
    }

    private static IReadOnlyList<ProviderModelPricingRecord> SelectProviderModelPricing(LlmProviderKind provider, IReadOnlyList<string> enabledModels, IReadOnlyList<ProviderModelPricingRecord> pricing, IReadOnlyList<string>? availableModels = null)
    {
        if (enabledModels.Count == 0)
        {
            return [];
        }

        var normalizedEnabledModels = NormalizeProviderModels(provider, enabledModels, availableModels);
        var normalizedPricing = NormalizeProviderModelPricing(provider, pricing, availableModels);

        return normalizedEnabledModels
            .Select(model => normalizedPricing.FirstOrDefault(entry => string.Equals(entry.Model, model, StringComparison.OrdinalIgnoreCase))
                ?? CreateDefaultProviderModelPricing(provider, model))
            .ToArray();
    }

    private static IReadOnlyList<ProviderModelPricingRecord> BuildDiscoveredProviderModelPricing(
        IReadOnlyList<ProviderModelDiscoveryService.DiscoveredProviderModel> discoveredCatalog,
        IReadOnlyList<string> availableModels)
    {
        return availableModels
            .Select(model => discoveredCatalog.FirstOrDefault(entry => string.Equals(entry.Name, model, StringComparison.OrdinalIgnoreCase)))
            .Where(entry => entry is not null)
            .Select(entry => new ProviderModelPricingRecord(
                entry!.Name,
                NormalizeRatePerMillion(entry.InputPricePerMillionTokens),
                NormalizeRatePerMillion(entry.OutputPricePerMillionTokens)) { CurrencyCode = entry.CurrencyCode, PriceSource = "provider" })
            .ToArray();
    }

    private static IReadOnlyList<ProviderModelPricingRecord> MergeStoredProviderModelPricing(
        LlmProviderKind provider,
        string? storedJson,
        IReadOnlyList<ProviderModelPricingRecord> discoveredPricing,
        IReadOnlyList<string>? availableModels = null)
    {
        var available = availableModels is { Count: > 0 } ? availableModels : LlmProviderCatalog.GetModels(provider);
        var storedOverrides = DeserializeStoredProviderModelPricingRaw(storedJson);
        var normalizedDiscovered = NormalizeProviderModelPricing(provider, discoveredPricing, available);

        return available
            .Select(model =>
            {
                var stored = storedOverrides.FirstOrDefault(entry => string.Equals(entry.Model, model, StringComparison.OrdinalIgnoreCase));
                if (stored is not null && stored.PriceSource == "manual")
                {
                    return stored;
                }

                return normalizedDiscovered.FirstOrDefault(entry => string.Equals(entry.Model, model, StringComparison.OrdinalIgnoreCase))
                    ?? stored ?? CreateDefaultProviderModelPricing(provider, model);
            })
            .ToArray();
    }

    private static ProviderModelPricingRecord CreateDefaultProviderModelPricing(LlmProviderKind provider, string model)
    {
        var rates = ProviderRateCard.Resolve(provider.ToString(), model, config: null);
        if (rates is null)
        {
            return new ProviderModelPricingRecord(model, null, null);
        }

        return new ProviderModelPricingRecord(
            model,
            decimal.Round(rates.InputUsdPer1k * 1000m, 6, MidpointRounding.AwayFromZero),
            decimal.Round(rates.OutputUsdPer1k * 1000m, 6, MidpointRounding.AwayFromZero)) { PriceSource = "reference" };
    }

    private static decimal? NormalizeRatePerMillion(decimal? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value < 0)
        {
            throw new SettingsValidationException("Model pricing must be zero or greater.");
        }

        return decimal.Round(value.Value, 6, MidpointRounding.AwayFromZero);
    }

    private async Task EnsureChannelExistsAsync(SettingsChannelKind channelKind, string channelId, CancellationToken cancellationToken)
    {
        var exists = channelKind switch
        {
            SettingsChannelKind.Telegram => await db.TelegramChannels.AnyAsync(x => x.ChannelId == channelId, cancellationToken),
            SettingsChannelKind.Email => await db.EmailAccounts.AnyAsync(x => x.AccountId == channelId, cancellationToken),
            _ => false
        };

        if (!exists)
        {
            throw new SettingsValidationException($"Channel '{channelId}' for '{channelKind}' was not found.");
        }
    }

    private static string? MaskSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length <= 4)
        {
            return new string('*', trimmed.Length);
        }

        return $"{new string('*', trimmed.Length - 4)}{trimmed[^4..]}";
    }

    private static string CreateETag(string contentText, int version)
    {
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{version}:{contentText}")))[..16];
    }

    private static LlmProviderKind ParseProvider(string value)
    {
        return Enum.TryParse<LlmProviderKind>(value, ignoreCase: true, out var parsed)
            ? parsed
            : LlmProviderKind.OpenAI;
    }

    private async Task<string> NormalizeProviderModelAsync(LlmProviderKind provider, string? model, CancellationToken cancellationToken)
    {
        var normalized = model?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new SettingsValidationException($"Model is required for provider '{provider}'.");
        }

        var providerEntity = await db.ProviderSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Provider == provider.ToString(), cancellationToken);

        if (providerEntity is null)
        {
            try
            {
                return LlmProviderCatalog.NormalizeModel(provider, normalized);
            }
            catch (InvalidOperationException ex)
            {
                throw new SettingsValidationException(ex.Message);
            }
        }

        var availableModels = DeserializeAvailableProviderModels(provider, providerEntity.AvailableModelsJson);
        var allowedModels = DeserializeProviderModels(provider, providerEntity.EnabledModelsJson, availableModels);

        if (allowedModels.Count == 0)
        {
            allowedModels = availableModels;
        }

        var match = allowedModels.FirstOrDefault(value => string.Equals(value, normalized, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            throw new SettingsValidationException($"Model '{normalized}' is not enabled for provider '{provider}'.");
        }

        return match;
    }

    private async Task<(LlmProviderKind? Provider, string? Model)> NormalizeSecondaryProviderModelAsync(
        LlmProviderKind primaryProvider,
        string primaryModel,
        LlmProviderKind? secondaryProvider,
        string? secondaryModel,
        CancellationToken cancellationToken)
    {
        var hasProvider = secondaryProvider.HasValue;
        var hasModel = !string.IsNullOrWhiteSpace(secondaryModel);
        if (hasProvider != hasModel)
        {
            throw new SettingsValidationException("Secondary provider and secondary model must be configured or cleared together.");
        }

        if (!hasProvider)
        {
            return (null, null);
        }

        var normalizedModel = await NormalizeProviderModelAsync(secondaryProvider!.Value, secondaryModel, cancellationToken);
        if (secondaryProvider.Value == primaryProvider
            && string.Equals(normalizedModel, primaryModel, StringComparison.OrdinalIgnoreCase))
        {
            throw new SettingsValidationException("Secondary provider and model must differ from the primary provider and model.");
        }

        return (secondaryProvider, normalizedModel);
    }

    private async Task<bool> HasLegacyAgentTelegramColumnAsync(CancellationToken cancellationToken)
    {
        // GetDbConnection() returns the DbContext-owned connection; it must NOT be disposed here
        // (disposing it poisons the shared context for every subsequent startup migration step).
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT 1 FROM information_schema.columns " +
            "WHERE table_schema = 'public' AND table_name = 'Agents' AND column_name = 'TelegramJson' LIMIT 1;";
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is not null and not DBNull;
    }

    private static bool HasLegacyTelegramConfiguration(LegacyAgentTelegramConfiguration? legacy)
    {
        return legacy is not null
            && (legacy.Enabled
                || !string.IsNullOrWhiteSpace(legacy.BotToken)
                || legacy.AllowedChatIds is { Count: > 0 }
                || legacy.PollingEnabled
                || !string.IsNullOrWhiteSpace(legacy.ParseMode));
    }

    private static string BuildLegacyTelegramChannelId(string agentId) => $"legacy-{agentId}-telegram";

    private sealed record LegacyTelegramRow(string AgentId, string DisplayName, string TelegramJson);
}

public sealed class SettingsValidationException(string message) : Exception(message);

public sealed class SettingsConflictException(string message) : Exception(message);

public sealed class SettingsForbiddenException(string message) : Exception(message);
